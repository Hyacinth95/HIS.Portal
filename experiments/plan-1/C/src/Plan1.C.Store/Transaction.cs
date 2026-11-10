using System.Text;

namespace Plan1.C.Store;

public sealed class FaultPlan
{
    public required string Stage { get; init; }
    public required string Directory { get; init; }
    public int WaitSeconds { get; init; } = 120;
}

/// <summary>
/// Fault-injection rendezvous used by the real child process. When the configured stage is
/// reached, the child writes a readiness marker, prints it on stdout, and blocks. The parent then
/// terminates it externally. The child never exits gracefully at a fault point.
/// </summary>
public static class FaultGate
{
    public static void Reach(FaultPlan? plan, string stage, IReadOnlyDictionary<string, object?> marker)
    {
        if (plan is null || !string.Equals(plan.Stage, stage, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Directory.CreateDirectory(plan.Directory);
        var payload = new Dictionary<string, object?>(marker, StringComparer.Ordinal)
        {
            ["stage"] = stage,
            ["pid"] = Environment.ProcessId,
            ["timestampUtc"] = Clock.NowUtc(),
        };

        var path = Path.Combine(plan.Directory, "fault-ready.json");
        DurableFile.WriteAllText(path, JsonDefaults.Serialize(payload));
        Console.Out.WriteLine("FAULT-READY " + JsonDefaults.Serialize(payload, indented: false));
        Console.Out.Flush();

        var deadline = DateTime.UtcNow.AddSeconds(plan.WaitSeconds);
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(50);
        }

        Console.Error.WriteLine("fault point timed out without external termination");
        Environment.Exit(91);
    }
}

public static class Plan1ExitCodes
{
    public const int Success = 0;
    public const int HealthFailedAborted = 12;
    public const int LockBusy = 21;
    public const int RecoveryBusy = 22;
    public const int CommitBlocked = 31;
    public const int GraphGateBusy = 32;
    public const int PluginQuarantined = 33;
    public const int CorruptStore = 41;
    public const int Unhandled = 90;

    public static int ForUpdate(string outcome) => outcome switch
    {
        "committed" => Success,
        "aborted-health" => HealthFailedAborted,
        "lock-busy" => LockBusy,
        "graph-gate-busy" => GraphGateBusy,
        "commit-blocked" => CommitBlocked,
        "quarantined" => PluginQuarantined,
        "corrupt-store" => CorruptStore,
        _ => Unhandled,
    };
}

public sealed class UpdateRequest
{
    public required string StoreRoot { get; init; }
    public required string PluginId { get; init; }
    public required string Version { get; init; }
    public string Payload { get; init; } = "synthetic-payload";
    public List<string> Routes { get; init; } = new();
    public Dictionary<string, DependencyConstraint> DependsOn { get; init; } = new(StringComparer.Ordinal);
    public bool InjectHealthFailure { get; init; }
    public int LockTimeoutMs { get; init; } = 15000;
    public int GraphGateTimeoutMs { get; init; } = 15000;
    public int HoldLockMs { get; init; }
    public string? NotifyFile { get; init; }
    public string? StartFile { get; init; }
    public FaultPlan? Fault { get; init; }
    /// <summary>T10: commit the version pointer with serviceReady=false and withhold new routes.</summary>
    public bool T10Commit { get; init; }
}

/// <summary>
/// Implements the C transaction protocol:
/// intent (fsync) -> staging snapshot (fsync) -> restricted Trial -> graph gate + reverse-dependency
/// revalidation -> promote immutable snapshot -> atomic pointer replace with backup -> completion
/// (fsync) -> staging cleanup. The authoritative pointer is replaced only after a healthy trial and
/// successful revalidation; the pointer replace is the commit point.
/// </summary>
public sealed class PluginUpdater
{
    public UpdateReport Update(UpdateRequest request)
    {
        var layout = new StoreLayout(request.StoreRoot);
        var store = new PluginStore(layout);
        var report = new UpdateReport
        {
            PluginId = request.PluginId,
            Pid = Environment.ProcessId,
            RequestedVersion = request.Version,
            StartedAtUtc = Clock.NowUtc(),
        };

        var actions = report.Actions;
        var flushCount = 0;

        try
        {
            WaitForStartFile(request.StartFile);

            var lockScope = "plugin." + request.PluginId;
            var lockHandle = CrossProcessLock.TryAcquire(
                lockScope,
                layout.LockPath(request.PluginId),
                request.LockTimeoutMs,
                out var lockFailure,
                out var lockWaited);

            if (lockHandle is null)
            {
                report.Outcome = "lock-busy";
                report.ExitCode = Plan1ExitCodes.LockBusy;
                report.Reason = "PLUGIN_LOCK_BUSY";
                report.Detail = $"another writer holds the per-plugin lock; acquire failed after {lockWaited}ms ({lockFailure})";
                report.Lock = CrossProcessLock.BusyReport(lockScope, layout.LockPath(request.PluginId), (int)lockWaited, lockFailure);
                store.Events.Append(new StoreEvent
                {
                    Kind = "lock-busy",
                    PluginId = request.PluginId,
                    Reason = lockFailure,
                    Detail = report.Detail,
                });
                report.CompletedAtUtc = Clock.NowUtc();
                return report;
            }

            using (lockHandle)
            {
                report.Lock = new LockReport
                {
                    Name = lockHandle.Name,
                    LockFilePath = lockHandle.LockFilePath,
                    Acquired = true,
                    WaitedMs = lockHandle.WaitedMs,
                    Pid = Environment.ProcessId,
                };
                actions.Add($"lock:acquired name={lockHandle.Name} waitedMs={lockHandle.WaitedMs} mode={lockHandle.Mode}");

                if (request.NotifyFile is not null)
                {
                    DurableFile.WriteAllText(request.NotifyFile, JsonDefaults.Serialize(new
                    {
                        pid = Environment.ProcessId,
                        lockName = lockHandle.Name,
                        acquiredUtc = Clock.NowUtc(),
                        pluginId = request.PluginId,
                    }));
                }

                if (request.HoldLockMs > 0)
                {
                    actions.Add($"lock:hold {request.HoldLockMs}ms while another process attempts the same plugin");
                    Thread.Sleep(request.HoldLockMs);
                }

                var state = store.TryReadState(request.PluginId);
                if (state is not null && state.IsQuarantined)
                {
                    report.Outcome = "quarantined";
                    report.ExitCode = Plan1ExitCodes.PluginQuarantined;
                    report.Reason = "PLUGIN_QUARANTINED";
                    report.Detail = $"plugin state is {state.State}; reason={state.Reason}; updates refused";
                    report.AuthoritativeGeneration = state.AuthoritativeGeneration;
                    report.AuthoritativeVersion = state.AuthoritativeVersion;
                    store.Journal.Append(new JournalRecord
                    {
                        PluginId = request.PluginId,
                        TxnId = $"rejected-{Environment.ProcessId}-{DateTime.UtcNow:yyyyMMddTHHmmssfff}",
                        Event = "update-rejected",
                        Version = request.Version,
                        Reason = "PLUGIN_QUARANTINED",
                        Detail = state.Reason,
                    });
                    flushCount++;
                    report.CompletedAtUtc = Clock.NowUtc();
                    return report;
                }

                AuthoritativeState current;
                try
                {
                    current = store.ReadAuthoritative(request.PluginId);
                }
                catch (StoreCorruptionException ex)
                {
                    report.Outcome = "corrupt-store";
                    report.ExitCode = Plan1ExitCodes.CorruptStore;
                    report.Reason = ex.Code;
                    report.Detail = ex.Detail;
                    TryAppendJournal(store, new JournalRecord
                    {
                        PluginId = request.PluginId,
                        TxnId = $"rejected-{Environment.ProcessId}-{DateTime.UtcNow:yyyyMMddTHHmmssfff}",
                        Event = "update-rejected",
                        Version = request.Version,
                        Reason = ex.Code,
                        Detail = ex.Detail,
                    }, actions, ref flushCount);
                    report.CompletedAtUtc = Clock.NowUtc();
                    return report;
                }

                report.FromGeneration = current.Pointer.Generation;
                report.FromVersion = current.Pointer.Version;
                report.ToGeneration = current.Pointer.Generation + 1;
                report.AuthoritativeGeneration = current.Pointer.Generation;
                report.AuthoritativeVersion = current.Pointer.Version;
                report.TxnId = $"{request.PluginId}-g{current.Pointer.Generation + 1}-{DateTime.UtcNow:yyyyMMddTHHmmssfff}-p{Environment.ProcessId}";

                var marker = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["txnId"] = report.TxnId,
                    ["pluginId"] = request.PluginId,
                    ["fromGeneration"] = current.Pointer.Generation,
                    ["toGeneration"] = current.Pointer.Generation + 1,
                    ["fromVersion"] = current.Pointer.Version,
                    ["toVersion"] = request.Version,
                    ["storeRoot"] = layout.Root,
                };

                // 1. Intent record: durable before any candidate work.
                var intent = store.Journal.Append(new JournalRecord
                {
                    PluginId = request.PluginId,
                    TxnId = report.TxnId,
                    Event = "intent",
                    FromGeneration = current.Pointer.Generation,
                    ToGeneration = current.Pointer.Generation + 1,
                    Version = request.Version,
                    Reason = "TX_BEGIN",
                    Detail = "intent durable before staging/trial; pointer untouched",
                });
                flushCount++;
                report.Journal.Add(ReportFactory.Summarize(intent));
                actions.Add($"journal:intent seq={intent.Seq} FlushFileBuffers=true");

                FaultGate.Reach(request.Fault, "intent", marker);

                // 2. Candidate snapshot in staging (never in the authoritative snapshot directory yet).
                var candidate = new SnapshotRecord
                {
                    PluginId = request.PluginId,
                    Generation = current.Pointer.Generation + 1,
                    Version = request.Version,
                    Payload = request.Payload,
                    DependsOn = new Dictionary<string, DependencyConstraint>(request.DependsOn, StringComparer.Ordinal),
                    Routes = request.Routes.Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.Ordinal).ToList(),
                    CreatedAtUtc = Clock.NowUtc(),
                };
                candidate.ContentHash = Canonical.ComputeSnapshotContentHash(candidate);
                var stagingDir = layout.StagingTxnDir(request.PluginId, report.TxnId);
                var stagingPath = Path.Combine(stagingDir, $"gen-{candidate.Generation:D4}.json");
                DurableFile.WriteAllText(stagingPath, JsonDefaults.Serialize(candidate));
                flushCount++;
                actions.Add($"staging:write {Path.GetFileName(stagingPath)} FlushFileBuffers=true (outside snapshots/)");

                // 3. Restricted Trial (capability denials + synthetic health).
                var trial = new RestrictedTrialContext().Run(
                    report.TxnId, candidate, current.Snapshot.Routes, request.InjectHealthFailure);
                report.Trial = trial;
                actions.Add($"trial:denials={trial.Denials.Count} capabilities=[{string.Join(",", trial.Denials.Select(d => d.Capability))}]");
                actions.Add($"trial:visibleRoutesDuringTrial=[{string.Join(",", trial.VisibleRoutesDuringTrial)}] candidateVisible={trial.CandidateRouteVisibleDuringTrial}");
                actions.Add($"trial:health={trial.Healthy} probe={trial.Probe}");
                DurableFile.WriteAllText(Path.Combine(stagingDir, "trial-report.json"), JsonDefaults.Serialize(trial));
                flushCount++;
                actions.Add("staging:write trial-report.json FlushFileBuffers=true");

                var trialRecord = store.Journal.Append(new JournalRecord
                {
                    PluginId = request.PluginId,
                    TxnId = report.TxnId,
                    Event = trial.Passed ? "trial-passed" : "trial-failed",
                    FromGeneration = current.Pointer.Generation,
                    ToGeneration = candidate.Generation,
                    Version = request.Version,
                    Reason = trial.Reason,
                    Detail = trial.HealthDetail,
                    Denials = trial.Denials.ToList(),
                    VisibleRoutes = trial.VisibleRoutesDuringTrial.ToList(),
                    CandidateRoutes = trial.CandidateRoutes.ToList(),
                });
                flushCount++;
                report.Journal.Add(ReportFactory.Summarize(trialRecord));
                actions.Add($"journal:{(trial.Passed ? "trial-passed" : "trial-failed")} seq={trialRecord.Seq} FlushFileBuffers=true");

                FaultGate.Reach(request.Fault, "trial", marker);

                if (!trial.Passed)
                {
                    // 4a. Rollback path. The official pointer was never touched.
                    FaultGate.Reach(request.Fault, "rollback", marker);
                    var rollback = store.Journal.Append(new JournalRecord
                    {
                        PluginId = request.PluginId,
                        TxnId = report.TxnId,
                        Event = "rollback-started",
                        FromGeneration = current.Pointer.Generation,
                        ToGeneration = candidate.Generation,
                        Version = request.Version,
                        Reason = "TRIAL_FAILED_ROLLBACK",
                        Detail = trial.HealthDetail,
                    });
                    flushCount++;
                    report.Journal.Add(ReportFactory.Summarize(rollback));

                    var cleaned = store.CleanupStaging(request.PluginId);
                    actions.Add($"cleanup:staging removed={cleaned.Count}");

                    var aborted = store.Journal.Append(new JournalRecord
                    {
                        PluginId = request.PluginId,
                        TxnId = report.TxnId,
                        Event = "aborted",
                        FromGeneration = current.Pointer.Generation,
                        ToGeneration = candidate.Generation,
                        Version = request.Version,
                        Reason = "TRIAL_HEALTH_FAILED",
                        Detail = trial.HealthDetail,
                        Denials = trial.Denials.ToList(),
                    });
                    flushCount++;
                    report.Journal.Add(ReportFactory.Summarize(aborted));

                    store.WriteState(new PluginStateRecord
                    {
                        PluginId = request.PluginId,
                        State = "Active",
                        Reason = "ROLLBACK_AFTER_FAILED_TRIAL",
                        Detail = trial.HealthDetail,
                        SinceUtc = Clock.NowUtc(),
                        AuthoritativeGeneration = current.Pointer.Generation,
                        AuthoritativeVersion = current.Pointer.Version,
                        PointerSha256 = current.Pointer.PointerHash,
                        LastTxnId = report.TxnId,
                        LastOutcome = "aborted-health",
                    });

                    report.Outcome = "aborted-health";
                    report.ExitCode = Plan1ExitCodes.HealthFailedAborted;
                    report.Reason = trial.Reason;
                    report.Detail = "trial/health failed; official pointer unchanged at generation " + current.Pointer.Generation;
                    report.AuthoritativeGeneration = current.Pointer.Generation;
                    report.AuthoritativeVersion = current.Pointer.Version;
                    report.SnapshotFile = current.Pointer.SnapshotFile;
                    report.SnapshotFileSha256 = current.SnapshotFileSha256;
                    report.ContentHash = current.Snapshot.ContentHash;
                    report.PointerSha256 = current.Pointer.PointerHash;
                    report.DurableFlushCount = flushCount;
                    report.CompletedAtUtc = Clock.NowUtc();
                    return report;
                }

                // 4b. Cross-plugin commit gate. The gate is always acquired after the per-plugin
                // lock and before reading the dependency graph; no thread holds it while waiting
                // for a plugin lock, so the lock order is acyclic.
                var gateScope = "graph";
                var graphGate = CrossProcessLock.TryAcquire(
                    gateScope, layout.GraphLockPath, request.GraphGateTimeoutMs, out var gateFailure, out var gateWaited);
                if (graphGate is null)
                {
                    var blocked = store.Journal.Append(new JournalRecord
                    {
                        PluginId = request.PluginId,
                        TxnId = report.TxnId,
                        Event = "commit-blocked",
                        FromGeneration = current.Pointer.Generation,
                        ToGeneration = candidate.Generation,
                        Version = request.Version,
                        Reason = "GRAPH_GATE_TIMEOUT",
                        Detail = $"dependency graph gate unavailable ({gateFailure}) after {gateWaited}ms",
                    });
                    flushCount++;
                    report.Journal.Add(ReportFactory.Summarize(blocked));
                    store.CleanupStaging(request.PluginId);
                    report.Outcome = "graph-gate-busy";
                    report.ExitCode = Plan1ExitCodes.GraphGateBusy;
                    report.Reason = "GRAPH_GATE_TIMEOUT";
                    report.Detail = "dependency graph commit gate was busy; no commit";
                    report.DurableFlushCount = flushCount;
                    report.CompletedAtUtc = Clock.NowUtc();
                    return report;
                }

                using (graphGate)
                {
                    actions.Add($"graph-gate:acquired name={graphGate.Name} waitedMs={graphGate.WaitedMs}");

                    var graph = DependencyGraph.Load(layout, excluding: request.PluginId);
                    var validation = graph.ValidateCandidate(candidate, current.Snapshot);
                    report.DependencyValidation = validation;
                    actions.Add(
                        $"graph:reverseDependents=[{string.Join(",", validation.ReverseDependents.Select(d => $"{d.PluginId}@{d.Version}:compatible={d.Compatible}:healthy={d.Healthy}"))}]");

                    if (!validation.Ok)
                    {
                        var blocked = store.Journal.Append(new JournalRecord
                        {
                            PluginId = request.PluginId,
                            TxnId = report.TxnId,
                            Event = "commit-blocked",
                            FromGeneration = current.Pointer.Generation,
                            ToGeneration = candidate.Generation,
                            Version = request.Version,
                            Reason = validation.Code,
                            Detail = validation.Detail,
                        });
                        flushCount++;
                        report.Journal.Add(ReportFactory.Summarize(blocked));
                        var cleaned = store.CleanupStaging(request.PluginId);
                        actions.Add($"cleanup:staging removed={cleaned.Count}; pointer untouched");

                        report.Outcome = "commit-blocked";
                        report.ExitCode = Plan1ExitCodes.CommitBlocked;
                        report.Reason = validation.Code;
                        report.Detail = validation.Detail;
                        report.AuthoritativeGeneration = current.Pointer.Generation;
                        report.AuthoritativeVersion = current.Pointer.Version;
                        report.SnapshotFile = current.Pointer.SnapshotFile;
                        report.SnapshotFileSha256 = current.SnapshotFileSha256;
                        report.ContentHash = current.Snapshot.ContentHash;
                        report.PointerSha256 = current.Pointer.PointerHash;
                        report.DurableFlushCount = flushCount;
                        report.CompletedAtUtc = Clock.NowUtc();
                        return report;
                    }

                    // 5. Promote immutable snapshot, then atomically replace the pointer with backup.
                    var snapshotPath = store.PromoteSnapshot(request.PluginId, stagingPath, candidate.Generation);
                    actions.Add($"promote:snapshots/gen-{candidate.Generation:D4}.json (same-volume File.Move)");

                    var candidateFileSha = Hashing.Sha256File(snapshotPath);
                    var pointer = new PointerRecord
                    {
                        PluginId = request.PluginId,
                        Generation = candidate.Generation,
                        Version = candidate.Version,
                        SnapshotFile = layout.SnapshotRelativePath(candidate.Generation),
                        SnapshotContentHash = candidate.ContentHash,
                        SnapshotFileSha256 = candidateFileSha,
                        TxnId = report.TxnId,
                        CommittedAtUtc = Clock.NowUtc(),
                    };
                    store.WritePointerAtomic(request.PluginId, pointer);
                    flushCount += 2;
                    actions.Add("pointer:write active.json.next FlushFileBuffers=true");
                    actions.Add("pointer:File.Replace(active.json.next -> active.json, backup=active.json.bak, ignoreMetadataErrors:true)");

                    var replaced = store.Journal.Append(new JournalRecord
                    {
                        PluginId = request.PluginId,
                        TxnId = report.TxnId,
                        Event = "pointer-replaced",
                        FromGeneration = current.Pointer.Generation,
                        ToGeneration = candidate.Generation,
                        Version = candidate.Version,
                        Reason = "ATOMIC_POINTER_REPLACE",
                        SnapshotFile = pointer.SnapshotFile,
                        SnapshotFileSha256 = pointer.SnapshotFileSha256,
                        PointerSha256 = pointer.PointerHash,
                    });
                    flushCount++;
                    report.Journal.Add(ReportFactory.Summarize(replaced));

                    FaultGate.Reach(request.Fault, "replace", marker);

                    // 6. Post-commit: state, route activation, completion record, staging cleanup.
                    store.WriteState(new PluginStateRecord
                    {
                        PluginId = request.PluginId,
                        State = "Active",
                        Reason = "COMMITTED",
                        SinceUtc = Clock.NowUtc(),
                        AuthoritativeGeneration = candidate.Generation,
                        AuthoritativeVersion = candidate.Version,
                        PointerSha256 = pointer.PointerHash,
                        LastTxnId = report.TxnId,
                        LastOutcome = "committed",
                    });
                    actions.Add("state:Active generation=" + candidate.Generation);

                    if (request.T10Commit)
                    {
                        // T10 keeps the previously committed routes visible, but the new
                        // version's routes are withheld until T10a persists serviceReady=true
                        // and the route gate sees a ready in-process instance.
                        trial.PostCommitVisibleRoutes = current.Snapshot.Routes.ToList();
                        actions.Add(
                            $"routes:withheld=[{string.Join(",", candidate.Routes)}] T10 serviceReady=false; old routes stay=[{string.Join(",", trial.PostCommitVisibleRoutes)}]");
                    }
                    else
                    {
                        trial.PostCommitVisibleRoutes = current.Snapshot.Routes
                            .Concat(candidate.Routes)
                            .Distinct(StringComparer.Ordinal)
                            .OrderBy(r => r, StringComparer.Ordinal)
                            .ToList();
                        actions.Add($"routes:activated=[{string.Join(",", trial.PostCommitVisibleRoutes)}] only after commit");
                    }

                    var completed = store.Journal.Append(new JournalRecord
                    {
                        PluginId = request.PluginId,
                        TxnId = report.TxnId,
                        Event = "completed",
                        FromGeneration = current.Pointer.Generation,
                        ToGeneration = candidate.Generation,
                        Version = candidate.Version,
                        Reason = "TX_COMMITTED",
                        SnapshotFile = pointer.SnapshotFile,
                        SnapshotFileSha256 = pointer.SnapshotFileSha256,
                        PointerSha256 = pointer.PointerHash,
                        VisibleRoutes = trial.PostCommitVisibleRoutes.ToList(),
                    });
                    flushCount++;
                    report.Journal.Add(ReportFactory.Summarize(completed));
                    actions.Add($"journal:completed seq={completed.Seq} FlushFileBuffers=true");

                    FaultGate.Reach(request.Fault, "cleanup", marker);

                    var removed = store.CleanupStaging(request.PluginId);
                    actions.Add($"cleanup:staging removed={removed.Count}");

                    report.Outcome = "committed";
                    report.ExitCode = Plan1ExitCodes.Success;
                    report.Reason = "TX_COMMITTED";
                    report.Detail = $"committed generation {candidate.Generation} version {candidate.Version} after healthy trial and dependency revalidation";
                    report.AuthoritativeGeneration = candidate.Generation;
                    report.AuthoritativeVersion = candidate.Version;
                    report.ServiceReady = !request.T10Commit;
                    report.T10Commit = request.T10Commit;
                    report.SnapshotFile = pointer.SnapshotFile;
                    report.SnapshotFileSha256 = pointer.SnapshotFileSha256;
                    report.ContentHash = candidate.ContentHash;
                    report.PointerSha256 = pointer.PointerHash;
                    report.DurableFlushCount = flushCount;
                    report.CompletedAtUtc = Clock.NowUtc();
                    return report;
                }
            }
        }
        catch (Exception ex)
        {
            report.Outcome = "failed";
            report.ExitCode = Plan1ExitCodes.Unhandled;
            report.Error = ex.ToString();
            report.Detail = $"unhandled error: {ex.Message}";
            report.DurableFlushCount = flushCount;
            report.CompletedAtUtc = Clock.NowUtc();
            return report;
        }
        finally
        {
            if (string.IsNullOrEmpty(report.CompletedAtUtc))
            {
                report.CompletedAtUtc = Clock.NowUtc();
            }
        }
    }

    private static void TryAppendJournal(
        PluginStore store, JournalRecord record, List<string> actions, ref int flushCount)
    {
        try
        {
            var appended = store.Journal.Append(record);
            flushCount++;
            actions.Add($"journal:{appended.Event} seq={appended.Seq}");
        }
        catch (JournalCorruptException ex)
        {
            actions.Add("journal:append-failed " + ex.Message);
        }
    }

    private static void WaitForStartFile(string? startFile)
    {
        if (startFile is null)
        {
            return;
        }

        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!File.Exists(startFile))
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"start barrier file was not released: '{startFile}'");
            }

            Thread.Sleep(10);
        }
    }
}
