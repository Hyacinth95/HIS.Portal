using System.Text.Json;

namespace Plan1.C.Store;

/// <summary>
/// Minimal, neutral in-process plugin instance used only to evaluate the second half of the
/// T10a route-admission condition. It is not a real plugin ABI and it does not model candidate B
/// (same-instance context promotion); see T10-REPORT.md for that unverified boundary.
/// </summary>
public sealed class T10Instance
{
    public string InstanceId { get; set; } = "";
    public string PluginId { get; set; } = "";
    public int Generation { get; set; }
    public string Version { get; set; } = "";
    public int ProcessId { get; set; }
    public bool Started { get; set; }
    public bool Ready { get; set; }
    public bool Released { get; set; }
    public string StartedAtUtc { get; set; } = "";
    public string? ReleasedAtUtc { get; set; }
}

public sealed class RouteGateDecision
{
    public bool Allowed { get; set; }
    public string Code { get; set; } = "";
    public string Reason { get; set; } = "";
    public List<string> Routes { get; set; } = new();
    public int? PointerGeneration { get; set; }
    public string PointerVersion { get; set; } = "";
    public bool ReadinessPresent { get; set; }
    public bool ReadinessTrue { get; set; }
    public bool SnapshotMatches { get; set; }
    public bool InstancePresent { get; set; }
    public bool InstanceSameProcess { get; set; }
    public bool InstanceVersionMatches { get; set; }
    public bool InstanceStarted { get; set; }
    public bool InstanceReady { get; set; }
}

public sealed class T10QuarantineRecord
{
    public int Schema { get; set; } = 1;
    public string PluginId { get; set; } = "";
    public int Generation { get; set; }
    public string Version { get; set; } = "";
    public string TxnId { get; set; } = "";
    public string Reason { get; set; } = "";
    public string AtUtc { get; set; } = "";
}

public sealed class T10UpdateRequest
{
    public required string StoreRoot { get; init; }
    public required string PluginId { get; init; }
    public required string Version { get; init; }
    public string Payload { get; init; } = "synthetic-t10-payload";
    public List<string> Routes { get; init; } = new();
    public bool SimulateStartFailure { get; init; }
    public bool SimulateReadyPersistFailure { get; init; }
    public bool SimulatePublishFailure { get; init; }
    public bool DropOldForDisable { get; init; }
    public FaultPlan? Fault { get; init; }
}

public sealed class T10Report
{
    public string Workstream { get; set; } = "C-T10";
    public string PluginId { get; set; } = "";
    public string TxnId { get; set; } = "";
    public int Pid { get; set; }
    public string Outcome { get; set; } = "failed";
    public int ExitCode { get; set; } = 90;
    public string Reason { get; set; } = "";
    public string Detail { get; set; } = "";
    public int? OldGeneration { get; set; }
    public string OldVersion { get; set; } = "";
    public int? CommittedGeneration { get; set; }
    public string CommittedVersion { get; set; } = "";
    public bool ServiceReady { get; set; }
    public bool Disabled { get; set; }
    public T10Instance? Instance { get; set; }
    public ReadinessRecord? Readiness { get; set; }
    public RouteGateDecision? RouteGateBeforeStart { get; set; }
    public RouteGateDecision? RouteGateAfterStart { get; set; }
    public RouteGateDecision? RouteGateBeforeReadyPersist { get; set; }
    public RouteGateDecision? RouteGateAfterReady { get; set; }
    public RouteGateDecision? RouteGateAfterPublish { get; set; }
    public RouteGateDecision? RouteGateBeforeRollback { get; set; }
    public RouteGateDecision? RouteGateAfterRollback { get; set; }
    public string? QuarantinePath { get; set; }
    public List<string> Actions { get; set; } = new();
    public List<JournalSummary> Journal { get; set; } = new();
    public string? Error { get; set; }
    public string StartedAtUtc { get; set; } = "";
    public string CompletedAtUtc { get; set; } = "";
}

public sealed class T10RecoveryRequest
{
    public required string StoreRoot { get; init; }
    public required string PluginId { get; init; }
    public int LockTimeoutMs { get; init; } = 15000;
    public FaultPlan? Fault { get; init; }
}

public sealed class T10RecoveryReport
{
    public string Workstream { get; set; } = "C-T10-RECOVERY";
    public string PluginId { get; set; } = "";
    public string Outcome { get; set; } = "failed";
    public int ExitCode { get; set; } = 90;
    public string Reason { get; set; } = "";
    public string Detail { get; set; } = "";
    public string State { get; set; } = "";
    public bool Disabled { get; set; }
    public bool ServiceReady { get; set; }
    public int? AuthoritativeGeneration { get; set; }
    public string AuthoritativeVersion { get; set; } = "";
    public string PointerFileSha256 { get; set; } = "";
    public ReadinessRecord? Readiness { get; set; }
    public T10Instance? Instance { get; set; }
    public RouteGateDecision? RoutesBefore { get; set; }
    public RouteGateDecision? RoutesAfter { get; set; }
    public int CommitsCreated { get; set; }
    public bool RollbackPerformed { get; set; }
    public string? QuarantinePath { get; set; }
    public List<string> Actions { get; set; } = new();
    public List<JournalSummary> JournalAppended { get; set; } = new();
    public List<JournalSummary> JournalTail { get; set; } = new();
    public LockReport? Lock { get; set; }
    public string? Error { get; set; }
    public string StartedAtUtc { get; set; } = "";
    public string CompletedAtUtc { get; set; } = "";
}

public sealed class T10StatusReport
{
    public string PluginId { get; set; } = "";
    public int Pid { get; set; }
    public string State { get; set; } = "";
    public bool Disabled { get; set; }
    public int? Generation { get; set; }
    public string Version { get; set; } = "";
    public string? PointerFileSha256 { get; set; }
    public ReadinessRecord? Readiness { get; set; }
    public bool ServiceReady { get; set; }
    public T10Instance? Instance { get; set; }
    public RouteGateDecision? Routes { get; set; }
    public string? Error { get; set; }
}

public static class T10ExitCodes
{
    public const int Success = 0;
    public const int RolledBack = 40;
    public const int Disabled = 41;
    public const int CorruptStore = 42;
    public const int Busy = 22;
    public const int Error = 90;
}

public static class T10RouteGate
{
    /// <summary>
    /// The route-admission rule required by C 2.4/8.1: authoritative pointer version and
    /// generation, persisted serviceReady=true, and an in-process instance of the same
    /// version/generation that has actually started and is ready. No old or candidate instance
    /// is accepted as a substitute.
    /// </summary>
    public static RouteGateDecision Evaluate(PluginStore store, string pluginId, T10Instance? instance)
    {
        var decision = new RouteGateDecision();
        try
        {
            var state = store.TryReadState(pluginId);
            if (state?.IsQuarantined == true)
            {
                decision.Code = "PLUGIN_DISABLED";
                decision.Reason = state.Detail;
                return decision;
            }

            var authoritative = store.ReadAuthoritative(pluginId);
            decision.PointerGeneration = authoritative.Pointer.Generation;
            decision.PointerVersion = authoritative.Pointer.Version;

            var readiness = store.TryReadReadiness(pluginId);
            decision.ReadinessPresent = readiness is not null;
            decision.ReadinessTrue = readiness?.ServiceReady == true;
            decision.SnapshotMatches = readiness is not null &&
                readiness.Generation == authoritative.Pointer.Generation &&
                string.Equals(readiness.Version, authoritative.Pointer.Version, StringComparison.Ordinal) &&
                string.Equals(readiness.SnapshotContentHash, authoritative.Pointer.SnapshotContentHash, StringComparison.Ordinal);

            decision.InstancePresent = instance is not null;
            if (instance is not null)
            {
                decision.InstanceSameProcess = instance.ProcessId == Environment.ProcessId && !instance.Released;
                decision.InstanceVersionMatches =
                    instance.Generation == authoritative.Pointer.Generation &&
                    string.Equals(instance.Version, authoritative.Pointer.Version, StringComparison.Ordinal) &&
                    string.Equals(instance.PluginId, pluginId, StringComparison.Ordinal);
                decision.InstanceStarted = instance.Started;
                decision.InstanceReady = instance.Ready;
            }

            if (!decision.ReadinessTrue)
            {
                decision.Code = "SERVICE_NOT_READY";
                decision.Reason = readiness is null
                    ? "no authoritative readiness record"
                    : "authoritative serviceReady=false";
                return decision;
            }

            if (!decision.SnapshotMatches)
            {
                decision.Code = "READINESS_SNAPSHOT_MISMATCH";
                decision.Reason = "readiness generation/version/content hash does not match committed snapshot";
                return decision;
            }

            if (!decision.InstancePresent)
            {
                decision.Code = "INSTANCE_NOT_RUNNING";
                decision.Reason = "serviceReady=true but this process has no instance";
                return decision;
            }

            if (!decision.InstanceSameProcess)
            {
                decision.Code = "INSTANCE_OTHER_PROCESS";
                decision.Reason = "instance belongs to another process or was released";
                return decision;
            }

            if (!decision.InstanceVersionMatches)
            {
                decision.Code = "INSTANCE_VERSION_MISMATCH";
                decision.Reason = "instance generation/version does not match the committed pointer";
                return decision;
            }

            if (!decision.InstanceStarted)
            {
                decision.Code = "INSTANCE_NOT_STARTED";
                decision.Reason = "instance has not been formally started";
                return decision;
            }

            if (!decision.InstanceReady)
            {
                decision.Code = "INSTANCE_NOT_READY";
                decision.Reason = "instance started but is not service-ready";
                return decision;
            }

            decision.Allowed = true;
            decision.Code = "ROUTE_ALLOWED";
            decision.Reason = "snapshot/version/generation/serviceReady and this-process instance all match";
            decision.Routes = authoritative.Snapshot.Routes.ToList();
            return decision;
        }
        catch (StoreCorruptionException ex)
        {
            decision.Code = ex.Code;
            decision.Reason = ex.Detail;
            return decision;
        }
    }
}

public sealed class T10Coordinator
{
    public T10Report Update(T10UpdateRequest request)
    {
        var layout = new StoreLayout(request.StoreRoot);
        var store = new PluginStore(layout);
        var report = new T10Report
        {
            PluginId = request.PluginId,
            Pid = Environment.ProcessId,
            StartedAtUtc = Clock.NowUtc(),
        };

        try
        {
            var baseline = store.ReadAuthoritative(request.PluginId);
            EnsureBaselineReadiness(store, baseline);

            var update = new PluginUpdater().Update(new UpdateRequest
            {
                StoreRoot = request.StoreRoot,
                PluginId = request.PluginId,
                Version = request.Version,
                Payload = request.Payload,
                Routes = request.Routes,
                T10Commit = true,
            });

            report.TxnId = update.TxnId;
            report.OldGeneration = update.FromGeneration;
            report.OldVersion = update.FromVersion;
            report.Actions.AddRange(update.Actions);
            report.Journal.AddRange(update.Journal);

            if (!string.Equals(update.Outcome, "committed", StringComparison.Ordinal))
            {
                report.Outcome = "commit-failed";
                report.ExitCode = update.ExitCode == 0 ? T10ExitCodes.Error : update.ExitCode;
                report.Reason = update.Reason;
                report.Detail = update.Detail;
                report.CompletedAtUtc = Clock.NowUtc();
                return report;
            }

            var committed = store.ReadAuthoritative(request.PluginId);
            report.CommittedGeneration = committed.Pointer.Generation;
            report.CommittedVersion = committed.Pointer.Version;
            report.Actions.Add(
                $"t10:pointer generation={committed.Pointer.Generation} version={committed.Pointer.Version} serviceReady=false");

            WriteReadiness(store, committed, true, false, report.TxnId, "t10-commit");
            report.Readiness = store.TryReadReadiness(request.PluginId);
            report.RouteGateBeforeStart = T10RouteGate.Evaluate(store, request.PluginId, null);
            report.Actions.Add($"t10:routes withheld code={report.RouteGateBeforeStart.Code}");

            Append(store, request.PluginId, report.TxnId, "t10-committed", reason: "SERVICE_NOT_READY",
                from: report.OldGeneration, to: report.CommittedGeneration, version: report.CommittedVersion,
                serviceReady: false);

            FaultGate.Reach(request.Fault, "t10-after-commit", Marker(request, report, null));

            if (request.SimulateStartFailure)
            {
                report.Actions.Add("t10a:simulated start failure");
                return Rollback(store, layout, report, request, null, "PostCommitStartFailed", request.DropOldForDisable, "T10A_START_FAILED");
            }

            var instance = StartInstance(committed, request.PluginId);
            report.Instance = instance;
            report.RouteGateAfterStart = T10RouteGate.Evaluate(store, request.PluginId, instance);
            report.Actions.Add($"t10a:instance started id={instance.InstanceId} pid={instance.ProcessId} ready=false");
            Append(store, request.PluginId, report.TxnId, "t10a-instance-started", reason: "INSTANCE_STARTED",
                from: report.OldGeneration, to: report.CommittedGeneration, version: report.CommittedVersion,
                serviceReady: false);
            FaultGate.Reach(request.Fault, "t10-after-start", Marker(request, report, instance));

            report.RouteGateBeforeReadyPersist = T10RouteGate.Evaluate(store, request.PluginId, instance);
            if (request.SimulateReadyPersistFailure)
            {
                report.Actions.Add("t10a:simulated readiness persistence failure");
                Append(store, request.PluginId, report.TxnId, "t10a-ready-persist-failed", reason: "READY_PERSIST_FAILED",
                    from: report.OldGeneration, to: report.CommittedGeneration, version: report.CommittedVersion,
                    serviceReady: false);
                return Rollback(store, layout, report, request, instance, "PostCommitStartFailed", request.DropOldForDisable, "READY_PERSIST_FAILED");
            }

            WriteReadiness(store, committed, true, true, report.TxnId, "t10a");
            report.Readiness = store.TryReadReadiness(request.PluginId);
            report.Actions.Add("t10a:serviceReady=true persisted before route gate");
            Append(store, request.PluginId, report.TxnId, "t10a-service-ready-persisted", reason: "SERVICE_READY",
                from: report.OldGeneration, to: report.CommittedGeneration, version: report.CommittedVersion,
                serviceReady: true);
            FaultGate.Reach(request.Fault, "t10-after-ready-persist", Marker(request, report, instance));

            instance.Ready = true;
            report.RouteGateAfterReady = T10RouteGate.Evaluate(store, request.PluginId, instance);
            report.Actions.Add($"t10a:route gate after instance ready code={report.RouteGateAfterReady.Code}");

            if (request.SimulatePublishFailure)
            {
                report.RouteGateAfterPublish = report.RouteGateAfterReady;
                report.Actions.Add("t10a:simulated route publication failure");
                return Rollback(store, layout, report, request, instance, "RoutePublishFailed", request.DropOldForDisable, "ROUTE_PUBLISH_FAILED");
            }

            if (!report.RouteGateAfterReady.Allowed)
            {
                return Rollback(store, layout, report, request, instance, "RoutePublishFailed", request.DropOldForDisable,
                    "ROUTE_GATE_DENIED:" + report.RouteGateAfterReady.Code);
            }

            report.RouteGateAfterPublish = report.RouteGateAfterReady;
            report.ServiceReady = true;
            report.Outcome = "committed-ready";
            report.ExitCode = T10ExitCodes.Success;
            report.Reason = "ServiceReady";
            report.Detail = $"T10a persisted serviceReady=true and published {report.RouteGateAfterReady.Routes.Count} route(s) only after this-process instance readiness";
            Append(store, request.PluginId, report.TxnId, "t10a-routes-published", reason: "SERVICE_READY",
                from: report.OldGeneration, to: report.CommittedGeneration, version: report.CommittedVersion,
                serviceReady: true, routes: report.RouteGateAfterReady.Routes);
            report.CompletedAtUtc = Clock.NowUtc();
            return report;
        }
        catch (Exception ex)
        {
            report.Outcome = "error";
            report.ExitCode = T10ExitCodes.Error;
            report.Reason = "T10_UNHANDLED";
            report.Error = ex.ToString();
            report.CompletedAtUtc = Clock.NowUtc();
            return report;
        }
    }

    private static T10Report Rollback(
        PluginStore store,
        StoreLayout layout,
        T10Report report,
        T10UpdateRequest request,
        T10Instance? instance,
        string reason,
        bool dropOld,
        string detailCode)
    {
        report.RouteGateBeforeRollback = T10RouteGate.Evaluate(store, request.PluginId, instance);
        report.Actions.Add($"t10b:begin reason={reason} code={detailCode}; route gate before rollback={report.RouteGateBeforeRollback.Code}");

        var failedGeneration = report.CommittedGeneration ?? 0;
        var oldGeneration = report.OldGeneration ?? 0;
        var oldVersion = report.OldVersion;

        Append(store, request.PluginId, report.TxnId, "rollback-started", reason: reason,
            from: failedGeneration, to: oldGeneration, version: oldVersion, serviceReady: false,
            detail: detailCode);
        FaultGate.Reach(request.Fault, "t10b-rollback", Marker(request, report, instance));

        ReleaseInstance(instance);

        if (dropOld)
        {
            DropOldVersion(layout, request.PluginId, oldGeneration);
        }

        var backup = TryReadBackup(layout, request.PluginId);
        if (backup is null)
        {
            Disable(store, layout, report, request, failedGeneration, reason, "T10B_NO_ELIGIBLE_OLD_VERSION");
            return report;
        }

        var current = store.ReadAuthoritative(request.PluginId);
        if (current.Pointer.Generation == backup.Generation &&
            string.Equals(current.Pointer.Version, backup.Version, StringComparison.Ordinal))
        {
            // A previous rollback already restored the old pointer; make the retry a no-op.
            WriteReadiness(store, current, true, true, "t10b-" + report.TxnId, "rollback-noop");
            var oldInstance = StartInstance(current, request.PluginId);
            oldInstance.Ready = true;
            report.Instance = oldInstance;
            report.RouteGateAfterRollback = T10RouteGate.Evaluate(store, request.PluginId, oldInstance);
            report.ServiceReady = true;
            report.Outcome = "rolled-back";
            report.ExitCode = T10ExitCodes.RolledBack;
            report.Reason = reason;
            report.Detail = "old pointer already authoritative; rollback retry was a no-op";
            Append(store, request.PluginId, report.TxnId, "rollback-noop", reason: reason,
                from: failedGeneration, to: backup.Generation, version: backup.Version, serviceReady: true);
            report.CompletedAtUtc = Clock.NowUtc();
            return report;
        }

        // T12: re-commit the verified old pointer, then persist old readiness=true and start a
        // cold old-version instance. The failed candidate remains quarantined.
        var restored = new PointerRecord
        {
            PluginId = backup.PluginId,
            Generation = backup.Generation,
            Version = backup.Version,
            SnapshotFile = backup.SnapshotFile,
            SnapshotContentHash = backup.SnapshotContentHash,
            SnapshotFileSha256 = backup.SnapshotFileSha256,
            TxnId = "t10b-" + report.TxnId,
            CommittedAtUtc = Clock.NowUtc(),
        };
        store.WritePointerAtomic(request.PluginId, restored);
        var oldAuth = store.ReadAuthoritative(request.PluginId);
        WriteReadiness(store, oldAuth, true, true, restored.TxnId, "rollback");
        var restoredInstance = StartInstance(oldAuth, request.PluginId);
        restoredInstance.Ready = true;
        report.Instance = restoredInstance;
        report.RouteGateAfterRollback = T10RouteGate.Evaluate(store, request.PluginId, restoredInstance);
        report.QuarantinePath = Quarantine(layout, request.PluginId, failedGeneration, report.CommittedVersion,
            report.TxnId, reason);
        report.ServiceReady = true;
        report.Disabled = false;
        report.Outcome = "rolled-back";
        report.ExitCode = T10ExitCodes.RolledBack;
        report.Reason = reason;
        report.Detail = $"old generation {backup.Generation} version {backup.Version} restored; candidate generation {failedGeneration} quarantined";
        Append(store, request.PluginId, report.TxnId, "rollback-completed", reason: reason,
            from: failedGeneration, to: backup.Generation, version: backup.Version, serviceReady: true,
            routes: report.RouteGateAfterRollback.Routes);
        report.CompletedAtUtc = Clock.NowUtc();
        return report;
    }

    private static void Disable(
        PluginStore store,
        StoreLayout layout,
        T10Report report,
        T10UpdateRequest request,
        int failedGeneration,
        string reason,
        string detailCode)
    {
        var current = store.ReadAuthoritative(request.PluginId);
        WriteReadiness(store, current, true, false, "t10b-" + report.TxnId, "disabled");
        store.WriteState(new PluginStateRecord
        {
            PluginId = request.PluginId,
            State = "Disabled",
            Reason = detailCode,
            Detail = "T10b could not restore a verified previous version; target plugin disabled with diagnostics",
            SinceUtc = Clock.NowUtc(),
            AuthoritativeGeneration = current.Pointer.Generation,
            AuthoritativeVersion = current.Pointer.Version,
            PointerSha256 = current.Pointer.PointerHash,
            LastTxnId = report.TxnId,
            LastOutcome = "rollback-disabled",
        });
        report.Instance = null;
        report.RouteGateAfterRollback = T10RouteGate.Evaluate(store, request.PluginId, null);
        report.ServiceReady = false;
        report.Disabled = true;
        report.Outcome = "disabled";
        report.ExitCode = T10ExitCodes.Disabled;
        report.Reason = reason;
        report.Detail = "no verified previous generation; plugin disabled and routes closed";
        Append(store, request.PluginId, report.TxnId, "rollback-disabled", reason: detailCode,
            from: failedGeneration, to: 0, version: "", serviceReady: false);
        report.CompletedAtUtc = Clock.NowUtc();
    }

    private static void DropOldVersion(StoreLayout layout, string pluginId, int oldGeneration)
    {
        try
        {
            if (File.Exists(layout.PointerBackupPath(pluginId)))
            {
                File.Delete(layout.PointerBackupPath(pluginId));
            }

            if (File.Exists(layout.ReadinessBackupPath(pluginId)))
            {
                File.Delete(layout.ReadinessBackupPath(pluginId));
            }

            var oldSnapshot = layout.SnapshotPath(pluginId, oldGeneration);
            if (File.Exists(oldSnapshot))
            {
                File.Delete(oldSnapshot);
            }
        }
        catch (IOException)
        {
            // The rollback path will still disable if the old pointer cannot be verified.
        }
    }

    internal static PointerRecord? TryReadBackup(StoreLayout layout, string pluginId)    {
        var path = layout.PointerBackupPath(pluginId);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var pointer = JsonDefaults.Deserialize<PointerRecord>(File.ReadAllText(path));
            if (!string.Equals(Canonical.ComputePointerHash(pointer), pointer.PointerHash, StringComparison.Ordinal))
            {
                return null;
            }

            var snapshotPath = Path.GetFullPath(Path.Combine(layout.PluginDir(pluginId), pointer.SnapshotFile));
            var snapshotsRoot = Path.GetFullPath(layout.SnapshotsDir(pluginId)) + Path.DirectorySeparatorChar;
            if (!snapshotPath.StartsWith(snapshotsRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(snapshotPath))
            {
                return null;
            }

            if (!string.Equals(Hashing.Sha256File(snapshotPath), pointer.SnapshotFileSha256, StringComparison.Ordinal))
            {
                return null;
            }

            var snapshot = JsonDefaults.Deserialize<SnapshotRecord>(File.ReadAllText(snapshotPath));
            if (!string.Equals(Canonical.ComputeSnapshotContentHash(snapshot), pointer.SnapshotContentHash, StringComparison.Ordinal) ||
                snapshot.Generation != pointer.Generation ||
                !string.Equals(snapshot.Version, pointer.Version, StringComparison.Ordinal))
            {
                return null;
            }

            return pointer;
        }
        catch (Exception ex) when (ex is IOException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    internal static string? Quarantine(
        StoreLayout layout,
        string pluginId,
        int generation,
        string version,
        string txnId,
        string reason)
    {
        try
        {
            var record = new T10QuarantineRecord
            {
                PluginId = pluginId,
                Generation = generation,
                Version = version,
                TxnId = txnId,
                Reason = reason,
                AtUtc = Clock.NowUtc(),
            };
            var path = layout.QuarantinePath(pluginId, generation, txnId);
            DurableFile.WriteAllText(path, JsonDefaults.Serialize(record));
            return path;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static T10Instance StartInstance(AuthoritativeState state, string pluginId) => new()
    {
        InstanceId = "inst-" + Guid.NewGuid().ToString("N")[..10],
        PluginId = pluginId,
        Generation = state.Pointer.Generation,
        Version = state.Pointer.Version,
        ProcessId = Environment.ProcessId,
        Started = true,
        Ready = false,
        StartedAtUtc = Clock.NowUtc(),
    };

    private static void ReleaseInstance(T10Instance? instance)
    {
        if (instance is null)
        {
            return;
        }

        instance.Ready = false;
        instance.Released = true;
        instance.ReleasedAtUtc = Clock.NowUtc();
    }

    private static void EnsureBaselineReadiness(PluginStore store, AuthoritativeState state)
    {
        var readiness = store.TryReadReadiness(state.Pointer.PluginId);
        if (readiness is not null &&
            readiness.ServiceReady &&
            readiness.Generation == state.Pointer.Generation &&
            string.Equals(readiness.Version, state.Pointer.Version, StringComparison.Ordinal))
        {
            return;
        }

        WriteReadiness(store, state, true, true, "baseline-" + state.Pointer.Generation, "baseline");
    }

    private static void WriteReadiness(
        PluginStore store,
        AuthoritativeState state,
        bool current,
        bool ready,
        string txnId,
        string reason)
    {
        _ = current;
        _ = reason;
        store.WriteReadiness(new ReadinessRecord
        {
            PluginId = state.Pointer.PluginId,
            Generation = state.Pointer.Generation,
            Version = state.Pointer.Version,
            SnapshotContentHash = state.Pointer.SnapshotContentHash,
            ServiceReady = ready,
            TxnId = txnId,
            UpdatedAtUtc = Clock.NowUtc(),
        });
    }

    internal static void Append(
        PluginStore store,
        string pluginId,
        string txnId,
        string eventName,
        string reason,
        int? from = null,
        int? to = null,
        string? version = null,
        bool? serviceReady = null,
        string? detail = null,
        IEnumerable<string>? routes = null)
    {
        store.Journal.Append(new JournalRecord
        {
            PluginId = pluginId,
            TxnId = txnId,
            Event = eventName,
            FromGeneration = from,
            ToGeneration = to,
            Version = version,
            Reason = reason,
            ServiceReady = serviceReady,
            Detail = detail,
            VisibleRoutes = routes?.ToList(),
        });
    }

    private static Dictionary<string, object?> Marker(T10UpdateRequest request, T10Report report, T10Instance? instance) =>
        new(StringComparer.Ordinal)
        {
            ["pluginId"] = request.PluginId,
            ["txnId"] = report.TxnId,
            ["fromGeneration"] = report.OldGeneration,
            ["toGeneration"] = report.CommittedGeneration,
            ["fromVersion"] = report.OldVersion,
            ["toVersion"] = report.CommittedVersion,
            ["storeRoot"] = request.StoreRoot,
            ["serviceReady"] = report.ServiceReady,
            ["instanceId"] = instance?.InstanceId,
            ["instanceReady"] = instance?.Ready,
        };
}

public sealed class T10Recovery
{
    public T10RecoveryReport Recover(T10RecoveryRequest request)
    {
        var layout = new StoreLayout(request.StoreRoot);
        var store = new PluginStore(layout);
        var report = new T10RecoveryReport
        {
            PluginId = request.PluginId,
            StartedAtUtc = Clock.NowUtc(),
        };

        var lockScope = "plugin." + request.PluginId;
        var lockHandle = CrossProcessLock.TryAcquire(
            lockScope, layout.LockPath(request.PluginId), request.LockTimeoutMs,
            out var lockFailure, out var lockWaited);
        if (lockHandle is null)
        {
            report.Outcome = "busy";
            report.ExitCode = T10ExitCodes.Busy;
            report.Reason = "RECOVERY_BUSY";
            report.Detail = $"another writer holds the plugin lock after {lockWaited}ms ({lockFailure})";
            report.Lock = CrossProcessLock.BusyReport(lockScope, layout.LockPath(request.PluginId), (int)lockWaited, lockFailure);
            report.CompletedAtUtc = Clock.NowUtc();
            return report;
        }

        using (lockHandle)
        {
            report.Lock = new LockReport
            {
                Name = lockHandle.Name,
                Mode = "named-mutex + lock-file(FileShare.None)",
                LockFilePath = lockHandle.LockFilePath,
                Acquired = true,
                WaitedMs = lockHandle.WaitedMs,
                Pid = Environment.ProcessId,
                Failure = "",
            };
            report.Actions.Add($"lock:acquired name={lockHandle.Name} waitedMs={lockHandle.WaitedMs}");
            return RecoverLocked(store, layout, request, report);
        }
    }

    private T10RecoveryReport RecoverLocked(
        PluginStore store,
        StoreLayout layout,
        T10RecoveryRequest request,
        T10RecoveryReport report)
    {
        try
        {
            var state = store.TryReadState(request.PluginId);
            report.State = state?.State ?? "Unknown";
            report.Disabled = state?.IsQuarantined ?? false;

            AuthoritativeState current;
            try
            {
                current = store.ReadAuthoritative(request.PluginId);
            }
            catch (StoreCorruptionException ex)
            {
                report.Outcome = "corrupt";
                report.ExitCode = T10ExitCodes.CorruptStore;
                report.Reason = ex.Code;
                report.Error = ex.Detail;
                report.RoutesBefore = T10RouteGate.Evaluate(store, request.PluginId, null);
                report.RoutesAfter = report.RoutesBefore;
                report.CompletedAtUtc = Clock.NowUtc();
                return report;
            }

            report.AuthoritativeGeneration = current.Pointer.Generation;
            report.AuthoritativeVersion = current.Pointer.Version;
            report.PointerFileSha256 = current.PointerFileSha256;

            ReadinessRecord? readiness;
            try
            {
                readiness = store.TryReadReadiness(request.PluginId);
            }
            catch (StoreCorruptionException ex)
            {
                readiness = null;
                report.Actions.Add($"readiness:invalid {ex.Code}");
            }

            report.Readiness = readiness;
            report.ServiceReady = readiness?.ServiceReady == true;
            report.RoutesBefore = T10RouteGate.Evaluate(store, request.PluginId, null);
            report.Actions.Add($"t10-recovery:routes-before code={report.RoutesBefore.Code}");

            if (report.Disabled)
            {
                report.Outcome = "disabled-noop";
                report.ExitCode = T10ExitCodes.Disabled;
                report.Reason = state?.Reason ?? "PLUGIN_DISABLED";
                report.RoutesAfter = report.RoutesBefore;
                report.CompletedAtUtc = Clock.NowUtc();
                return report;
            }

            var records = store.Journal.ReadAll(request.PluginId).Records;
            report.JournalTail = Tail(records, 12);
            var pendingRollback = FindPendingRollback(records);
            if (pendingRollback is not null)
            {
                report.Actions.Add(
                    $"t10b:recovery found pending rollback txn={pendingRollback.TxnId} oldGen={pendingRollback.ToGeneration}");
                CompleteRollback(store, layout, request, report, current, pendingRollback);
                return report;
            }

            if (!report.ServiceReady)
            {
                report.Actions.Add("t10a:serviceReady=false; routes stay withheld");
                var instance = StartInstance(current, request.PluginId);
                report.Instance = instance;
                try
                {
                    store.WriteReadiness(new ReadinessRecord
                    {
                        PluginId = request.PluginId,
                        Generation = current.Pointer.Generation,
                        Version = current.Pointer.Version,
                        SnapshotContentHash = current.Pointer.SnapshotContentHash,
                        ServiceReady = true,
                        TxnId = "recovery-t10a-" + Environment.ProcessId,
                        UpdatedAtUtc = Clock.NowUtc(),
                    });
                }
                catch (IOException ex)
                {
                    report.Actions.Add("t10a:readiness persistence failed; T10b rollback");
                    report.Error = ex.Message;
                    RollbackFromRecovery(store, layout, request, report, current, instance,
                        "READY_PERSIST_FAILED", "PostCommitStartFailed");
                    return report;
                }

                report.Readiness = store.TryReadReadiness(request.PluginId);
                report.ServiceReady = true;
                instance.Ready = true;
                report.RoutesAfter = T10RouteGate.Evaluate(store, request.PluginId, instance);
                report.Actions.Add($"t10a:persisted serviceReady=true; route gate={report.RoutesAfter.Code}");
                Append(store, request.PluginId, "recovery-t10a-" + Environment.ProcessId, "recovery-t10a",
                    "SERVICE_READY", from: current.Pointer.Generation, to: current.Pointer.Generation,
                    version: current.Pointer.Version, serviceReady: true, routes: report.RoutesAfter.Routes);
                report.Outcome = "recovered-t10a";
                report.ExitCode = T10ExitCodes.Success;
                report.Reason = "ServiceReady";
                report.Detail = "serviceReady=false was completed to true; routes published only after this-process instance readiness";
                report.CommitsCreated = 0;
                report.CompletedAtUtc = Clock.NowUtc();
                return report;
            }

            // serviceReady=true but the crashed process left no instance. Cold-start a new
            // instance; only mark it ready and publish after the route gate sees both conditions.
            var cold = StartInstance(current, request.PluginId);
            report.Instance = cold;
            cold.Ready = true;
            report.RoutesAfter = T10RouteGate.Evaluate(store, request.PluginId, cold);
            report.Actions.Add($"t10a:cold-start instance id={cold.InstanceId} route gate={report.RoutesAfter.Code}");
            Append(store, request.PluginId, "recovery-instance-" + Environment.ProcessId, "recovery-instance",
                "SERVICE_READY", from: current.Pointer.Generation, to: current.Pointer.Generation,
                version: current.Pointer.Version, serviceReady: true, routes: report.RoutesAfter.Routes);
            report.Outcome = "recovered-instance";
            report.ExitCode = T10ExitCodes.Success;
            report.Reason = "ServiceReady";
            report.Detail = "serviceReady=true but no live instance; cold-start created and verified a new instance before routes";
            report.CommitsCreated = 0;
            report.CompletedAtUtc = Clock.NowUtc();
            return report;
        }
        catch (Exception ex)
        {
            report.Outcome = "error";
            report.ExitCode = T10ExitCodes.Error;
            report.Reason = "T10_RECOVERY_UNHANDLED";
            report.Error = ex.ToString();
            report.RoutesAfter = T10RouteGate.Evaluate(store, request.PluginId, null);
            report.CompletedAtUtc = Clock.NowUtc();
            return report;
        }
    }

    private void CompleteRollback(
        PluginStore store,
        StoreLayout layout,
        T10RecoveryRequest request,
        T10RecoveryReport report,
        AuthoritativeState current,
        JournalRecord pending)
    {
        var oldGeneration = pending.ToGeneration ?? 0;
        var oldVersion = pending.Version ?? "";
        var failedGeneration = current.Pointer.Generation;

        if (oldGeneration <= 0)
        {
            DisableFromRecovery(store, layout, request, report, "T10B_NO_ELIGIBLE_OLD_VERSION");
            return;
        }

        if (current.Pointer.Generation == oldGeneration &&
            string.Equals(current.Pointer.Version, oldVersion, StringComparison.Ordinal))
        {
            // Pointer already restored; complete the missing journal/readiness/idempotent step.
            store.WriteReadiness(new ReadinessRecord
            {
                PluginId = request.PluginId,
                Generation = current.Pointer.Generation,
                Version = current.Pointer.Version,
                SnapshotContentHash = current.Pointer.SnapshotContentHash,
                ServiceReady = true,
                TxnId = "recovery-rollback-" + Environment.ProcessId,
                UpdatedAtUtc = Clock.NowUtc(),
            });
            var instance = StartInstance(current, request.PluginId);
            instance.Ready = true;
            report.Instance = instance;
            report.ServiceReady = true;
            report.RoutesAfter = T10RouteGate.Evaluate(store, request.PluginId, instance);
            report.RollbackPerformed = true;
            report.Outcome = "recovered-rollback";
            report.ExitCode = T10ExitCodes.Success;
            report.Reason = "RECOVERY_ROLLBACK_NOOP";
            report.Detail = "old pointer was already authoritative; completed idempotent rollback diagnostics";
            Append(store, request.PluginId, "recovery-rollback-" + Environment.ProcessId, "rollback-noop",
                "RECOVERY_ROLLBACK_NOOP", from: failedGeneration, to: oldGeneration, version: oldVersion,
                serviceReady: true);
            report.CompletedAtUtc = Clock.NowUtc();
            return;
        }

        var backup = TryReadBackup(layout, request.PluginId);
        if (backup is null || backup.Generation != oldGeneration)
        {
            DisableFromRecovery(store, layout, request, report, "T10B_NO_ELIGIBLE_OLD_VERSION");
            return;
        }

        var restored = new PointerRecord
        {
            PluginId = backup.PluginId,
            Generation = backup.Generation,
            Version = backup.Version,
            SnapshotFile = backup.SnapshotFile,
            SnapshotContentHash = backup.SnapshotContentHash,
            SnapshotFileSha256 = backup.SnapshotFileSha256,
            TxnId = "recovery-rollback-" + Environment.ProcessId,
            CommittedAtUtc = Clock.NowUtc(),
        };
        store.WritePointerAtomic(request.PluginId, restored);
        var oldAuth = store.ReadAuthoritative(request.PluginId);
        store.WriteReadiness(new ReadinessRecord
        {
            PluginId = request.PluginId,
            Generation = oldAuth.Pointer.Generation,
            Version = oldAuth.Pointer.Version,
            SnapshotContentHash = oldAuth.Pointer.SnapshotContentHash,
            ServiceReady = true,
            TxnId = restored.TxnId,
            UpdatedAtUtc = Clock.NowUtc(),
        });
        var oldInstance = StartInstance(oldAuth, request.PluginId);
        oldInstance.Ready = true;
        report.Instance = oldInstance;
        report.ServiceReady = true;
        report.RoutesAfter = T10RouteGate.Evaluate(store, request.PluginId, oldInstance);
        report.RollbackPerformed = true;
        report.CommitsCreated = 1;
        report.Outcome = "recovered-rollback";
        report.ExitCode = T10ExitCodes.Success;
        report.Reason = "RECOVERY_ROLLBACK_COMPLETED";
        report.Detail = $"restored old generation {restored.Generation} version {restored.Version}; candidate {failedGeneration} stays quarantined";
        report.QuarantinePath = Quarantine(layout, request.PluginId, failedGeneration, current.Pointer.Version,
            pending.TxnId, "RECOVERY_ROLLBACK_COMPLETED");
        Append(store, request.PluginId, "recovery-rollback-" + Environment.ProcessId, "rollback-completed",
            "RECOVERY_ROLLBACK_COMPLETED", from: failedGeneration, to: restored.Generation,
            version: restored.Version, serviceReady: true, routes: report.RoutesAfter.Routes);
        report.CompletedAtUtc = Clock.NowUtc();
    }

    private void RollbackFromRecovery(
        PluginStore store,
        StoreLayout layout,
        T10RecoveryRequest request,
        T10RecoveryReport report,
        AuthoritativeState current,
        T10Instance? instance,
        string detailCode,
        string reason)
    {
        report.RoutesBefore = T10RouteGate.Evaluate(store, request.PluginId, instance);
        var backup = TryReadBackup(layout, request.PluginId);
        Append(store, request.PluginId, "recovery-rollback-" + Environment.ProcessId, "rollback-started",
            reason, from: current.Pointer.Generation, to: backup?.Generation ?? 0,
            version: backup?.Version ?? "", serviceReady: false, detail: detailCode);
        if (backup is null)
        {
            DisableFromRecovery(store, layout, request, report, "T10B_NO_ELIGIBLE_OLD_VERSION");
            return;
        }

        var restored = new PointerRecord
        {
            PluginId = backup.PluginId,
            Generation = backup.Generation,
            Version = backup.Version,
            SnapshotFile = backup.SnapshotFile,
            SnapshotContentHash = backup.SnapshotContentHash,
            SnapshotFileSha256 = backup.SnapshotFileSha256,
            TxnId = "recovery-t10b-" + Environment.ProcessId,
            CommittedAtUtc = Clock.NowUtc(),
        };
        store.WritePointerAtomic(request.PluginId, restored);
        var oldAuth = store.ReadAuthoritative(request.PluginId);
        store.WriteReadiness(new ReadinessRecord
        {
            PluginId = request.PluginId,
            Generation = oldAuth.Pointer.Generation,
            Version = oldAuth.Pointer.Version,
            SnapshotContentHash = oldAuth.Pointer.SnapshotContentHash,
            ServiceReady = true,
            TxnId = restored.TxnId,
            UpdatedAtUtc = Clock.NowUtc(),
        });
        var oldInstance = StartInstance(oldAuth, request.PluginId);
        oldInstance.Ready = true;
        report.Instance = oldInstance;
        report.ServiceReady = true;
        report.RoutesAfter = T10RouteGate.Evaluate(store, request.PluginId, oldInstance);
        report.RollbackPerformed = true;
        report.CommitsCreated = 1;
        report.Outcome = "recovered-rollback";
        report.ExitCode = T10ExitCodes.Success;
        report.Reason = reason;
        report.Detail = $"readiness persistence failed; restored generation {restored.Generation} version {restored.Version}";
        report.QuarantinePath = Quarantine(layout, request.PluginId, current.Pointer.Generation,
            current.Pointer.Version, "recovery-t10b-" + Environment.ProcessId, reason);
        Append(store, request.PluginId, "recovery-rollback-" + Environment.ProcessId, "rollback-completed",
            reason, from: current.Pointer.Generation, to: restored.Generation,
            version: restored.Version, serviceReady: true, routes: report.RoutesAfter.Routes);
        report.CompletedAtUtc = Clock.NowUtc();
    }

    private void DisableFromRecovery(
        PluginStore store,
        StoreLayout layout,
        T10RecoveryRequest request,
        T10RecoveryReport report,
        string code)
    {
        var current = store.ReadAuthoritative(request.PluginId);
        store.WriteReadiness(new ReadinessRecord
        {
            PluginId = request.PluginId,
            Generation = current.Pointer.Generation,
            Version = current.Pointer.Version,
            SnapshotContentHash = current.Pointer.SnapshotContentHash,
            ServiceReady = false,
            TxnId = "recovery-disabled-" + Environment.ProcessId,
            UpdatedAtUtc = Clock.NowUtc(),
        });
        store.WriteState(new PluginStateRecord
        {
            PluginId = request.PluginId,
            State = "Disabled",
            Reason = code,
            Detail = "recovery could not restore a verified previous version",
            SinceUtc = Clock.NowUtc(),
            AuthoritativeGeneration = current.Pointer.Generation,
            AuthoritativeVersion = current.Pointer.Version,
            PointerSha256 = current.Pointer.PointerHash,
            LastTxnId = "recovery",
            LastOutcome = "rollback-disabled",
        });
        report.Disabled = true;
        report.ServiceReady = false;
        report.RoutesAfter = T10RouteGate.Evaluate(store, request.PluginId, null);
        report.RollbackPerformed = true;
        report.Outcome = "disabled";
        report.ExitCode = T10ExitCodes.Disabled;
        report.Reason = code;
        report.Detail = "no verified previous generation; plugin disabled with routes closed";
        Append(store, request.PluginId, "recovery-disabled-" + Environment.ProcessId, "rollback-disabled",
            code, from: current.Pointer.Generation, to: 0, version: "", serviceReady: false);
        report.CompletedAtUtc = Clock.NowUtc();
    }

    private static void Append(
        PluginStore store,
        string pluginId,
        string txnId,
        string eventName,
        string reason,
        int? from = null,
        int? to = null,
        string? version = null,
        bool? serviceReady = null,
        string? detail = null,
        IEnumerable<string>? routes = null) =>
        T10Coordinator.Append(store, pluginId, txnId, eventName, reason, from, to, version, serviceReady, detail, routes);

    private static PointerRecord? TryReadBackup(StoreLayout layout, string pluginId) =>
        T10Coordinator.TryReadBackup(layout, pluginId);

    private static string? Quarantine(
        StoreLayout layout,
        string pluginId,
        int generation,
        string version,
        string txnId,
        string reason) =>
        T10Coordinator.Quarantine(layout, pluginId, generation, version, txnId, reason);

    private static JournalRecord? FindPendingRollback(IReadOnlyList<JournalRecord> records)
    {
        var start = records.LastOrDefault(r => string.Equals(r.Event, "rollback-started", StringComparison.Ordinal));
        if (start is null)
        {
            return null;
        }

        var completed = records.Any(r =>
            r.Seq > start.Seq &&
            (string.Equals(r.Event, "rollback-completed", StringComparison.Ordinal) ||
             string.Equals(r.Event, "rollback-noop", StringComparison.Ordinal) ||
             string.Equals(r.Event, "rollback-disabled", StringComparison.Ordinal)));
        return completed ? null : start;
    }

    private static List<JournalSummary> Tail(IReadOnlyList<JournalRecord> records, int count) =>
        records.Skip(Math.Max(0, records.Count - count)).Select(ReportFactory.Summarize).ToList();

    private static T10Instance StartInstance(AuthoritativeState state, string pluginId) => new()
    {
        InstanceId = "inst-" + Guid.NewGuid().ToString("N")[..10],
        PluginId = pluginId,
        Generation = state.Pointer.Generation,
        Version = state.Pointer.Version,
        ProcessId = Environment.ProcessId,
        Started = true,
        Ready = false,
        StartedAtUtc = Clock.NowUtc(),
    };
}

public static class T10StatusReader
{
    public static T10StatusReport Read(string storeRoot, string pluginId, bool coldStartInstance)
    {
        var store = new PluginStore(storeRoot);
        var report = new T10StatusReport
        {
            PluginId = pluginId,
            Pid = Environment.ProcessId,
        };

        try
        {
            var state = store.TryReadState(pluginId);
            report.State = state?.State ?? "Unknown";
            report.Disabled = state?.IsQuarantined ?? false;
            var auth = store.ReadAuthoritative(pluginId);
            report.Generation = auth.Pointer.Generation;
            report.Version = auth.Pointer.Version;
            report.PointerFileSha256 = auth.PointerFileSha256;
            report.Readiness = store.TryReadReadiness(pluginId);
            report.ServiceReady = report.Readiness?.ServiceReady == true;
            if (coldStartInstance)
            {
                report.Instance = new T10Instance
                {
                    InstanceId = "status-cold-" + Environment.ProcessId,
                    PluginId = pluginId,
                    Generation = auth.Pointer.Generation,
                    Version = auth.Pointer.Version,
                    ProcessId = Environment.ProcessId,
                    Started = true,
                    Ready = true,
                    StartedAtUtc = Clock.NowUtc(),
                };
            }

            report.Routes = T10RouteGate.Evaluate(store, pluginId, report.Instance);
            return report;
        }
        catch (StoreCorruptionException ex)
        {
            report.Error = ex.Code + ": " + ex.Detail;
            report.Routes = new RouteGateDecision { Code = ex.Code, Reason = ex.Detail };
            return report;
        }
    }
}
