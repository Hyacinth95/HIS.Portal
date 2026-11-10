namespace Plan1.C.Store;

public sealed class RecoveryRequest
{
    public required string StoreRoot { get; init; }
    public required string PluginId { get; init; }
    public int LockTimeoutMs { get; init; } = 15000;
}

/// <summary>
/// Recovery is a read-validate-decide procedure guarded by the same per-plugin writer lock.
/// It never rewrites the authoritative pointer on its own:
///  - no pending transaction            -> no-op (authoritative = pointer generation)
///  - pending intent, pointer already at target generation -> the atomic replace committed;
///    append recovery-completed and adopt it
///  - pending intent, pointer still at source generation   -> incomplete; append recovery-aborted
///    and keep the previous committed generation authoritative
///  - pointer/snapshot/journal fails hash verification     -> mark plugin Disabled (quarantined);
///    the backup pointer is reported but is never used automatically.
/// Every write is idempotent with respect to the authoritative generation, so running recovery a
/// second time appends only an audit no-op record and never a second commit.
/// </summary>
public sealed class PluginRecovery
{
    public RecoveryReport Recover(RecoveryRequest request)
    {
        var layout = new StoreLayout(request.StoreRoot);
        var store = new PluginStore(layout);
        var report = new RecoveryReport
        {
            PluginId = request.PluginId,
            StartedAtUtc = Clock.NowUtc(),
        };

        var lockScope = "plugin." + request.PluginId;
        var lockHandle = CrossProcessLock.TryAcquire(
            lockScope, layout.LockPath(request.PluginId), request.LockTimeoutMs, out var lockFailure, out var lockWaited);

        if (lockHandle is null)
        {
            report.Outcome = "busy";
            report.Reason = "RECOVERY_BUSY";
            report.Detail = $"another writer holds the plugin lock; recovery refused after {lockWaited}ms ({lockFailure})";
            report.Lock = CrossProcessLock.BusyReport(lockScope, layout.LockPath(request.PluginId), (int)lockWaited, lockFailure);
            report.Actions.Add("recovery:rejected without reading or writing the store");
            report.GraphValid = true;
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
            report.Actions.Add($"lock:acquired name={lockHandle.Name} waitedMs={lockHandle.WaitedMs}");

            try
            {
                return RecoverLocked(store, layout, request.PluginId, report);
            }
            catch (Exception ex)
            {
                report.Outcome = "failed";
                report.Error = ex.ToString();
                report.Reason = "RECOVERY_ERROR";
                report.Detail = ex.Message;
                report.CompletedAtUtc = Clock.NowUtc();
                return report;
            }
        }
    }

    private RecoveryReport RecoverLocked(
        PluginStore store, StoreLayout layout, string pluginId, RecoveryReport report)
    {
        layout.EnsurePluginDirectories(pluginId);

        var state = store.TryReadState(pluginId);
        if (state is not null && state.IsQuarantined)
        {
            var cleaned = store.CleanupStaging(pluginId);
            report.Outcome = "quarantined-noop";
            report.EnabledState(state, cleaned);
            report.Reason = state.Reason;
            report.Detail = state.Detail;
            report.Actions.Add("recovery:plugin already Disabled/Quarantined; no commit and no pointer change");
            report.JournalTail = Tail(store, pluginId);
            report.CompletedAtUtc = Clock.NowUtc();
            return report;
        }

        AuthoritativeState current;
        try
        {
            current = store.ReadAuthoritative(pluginId);
        }
        catch (StoreCorruptionException ex)
        {
            var pointerPath = layout.PointerPath(pluginId);
            var pointerSha = File.Exists(pointerPath) ? Hashing.Sha256File(pointerPath) : "";
            var declared = TryReadDeclaredPointer(layout, pluginId);
            return Quarantine(
                store, layout, pluginId, report, ex.Code, ex.Detail, pointerSha,
                declared?.Generation, declared?.Version, declared?.SnapshotFile);
        }

        JournalReadResult journal;
        try
        {
            journal = store.Journal.ReadAll(pluginId);
        }
        catch (JournalCorruptException ex)
        {
            return Quarantine(
                store, layout, pluginId, report, "JOURNAL_CORRUPT", ex.Detail,
                current.PointerFileSha256, current.Pointer.Generation, current.Pointer.Version, current.Pointer.SnapshotFile);
        }

        report.AuthoritativeVerified = true;
        report.AuthoritativeGeneration = current.Pointer.Generation;
        report.AuthoritativeVersion = current.Pointer.Version;
        report.SnapshotFile = current.Pointer.SnapshotFile;
        report.PointerHash = current.Pointer.PointerHash;
        report.ContentHash = current.Snapshot.ContentHash;
        report.PointerFileSha256 = current.PointerFileSha256;
        report.SnapshotFileSha256 = current.SnapshotFileSha256;
        report.BackupAvailable = File.Exists(layout.PointerBackupPath(pluginId));
        report.BackupUsed = false;
        report.Actions.Add($"verify:pointer sha256={current.PointerFileSha256}");
        report.Actions.Add($"verify:snapshot sha256={current.SnapshotFileSha256} contentHash={current.Snapshot.ContentHash}");
        report.Actions.Add($"verify:authoritative generation={current.Pointer.Generation} version={current.Pointer.Version}");

        var pending = JournalAnalyzer.PendingTransactions(journal.Records);
        report.PendingTransactions = pending.Count;

        var outcome = "noop";
        var lastTxn = "";
        foreach (var transaction in pending)
        {
            lastTxn = transaction.TxnId;
            var pointerAtTarget = current.Pointer.Generation == transaction.ToGeneration;
            if (pointerAtTarget)
            {
                var versionMatches = string.IsNullOrEmpty(transaction.Version) ||
                                     string.Equals(current.Pointer.Version, transaction.Version, StringComparison.Ordinal);
                if (!versionMatches)
                {
                    return Quarantine(
                        store, layout, pluginId, report, "TXN_POINTER_INCONSISTENT",
                        $"pending txn {transaction.TxnId} targets generation {transaction.ToGeneration} " +
                        $"version {transaction.Version} but the pointer has version {current.Pointer.Version}",
                        current.PointerFileSha256, current.Pointer.Generation, current.Pointer.Version, current.Pointer.SnapshotFile);
                }

                var recovered = store.Journal.Append(new JournalRecord
                {
                    PluginId = pluginId,
                    TxnId = transaction.TxnId,
                    Event = "recovery-completed",
                    FromGeneration = transaction.FromGeneration,
                    ToGeneration = transaction.ToGeneration,
                    Version = current.Pointer.Version,
                    Reason = "RECOVERED_COMMIT",
                    Detail = "pointer replace already committed a verified generation before completion record; adopted without a new commit",
                    SnapshotFile = current.Pointer.SnapshotFile,
                    SnapshotFileSha256 = current.PointerFileSha256,
                    PointerSha256 = current.Pointer.PointerHash,
                });
                report.JournalAppended.Add(ReportFactory.Summarize(recovered));
                report.Actions.Add(
                    $"journal:recovery-completed seq={recovered.Seq} reason=RECOVERED_COMMIT (pointer gen {current.Pointer.Generation} validated)");
                outcome = "recovered-commit";
            }
            else
            {
                var recovered = store.Journal.Append(new JournalRecord
                {
                    PluginId = pluginId,
                    TxnId = transaction.TxnId,
                    Event = "recovery-aborted",
                    FromGeneration = transaction.FromGeneration,
                    ToGeneration = transaction.ToGeneration,
                    Version = transaction.Version,
                    Reason = "RECOVERED_INCOMPLETE",
                    Detail = $"pointer generation {current.Pointer.Generation} != txn target {transaction.ToGeneration}; candidate never became authoritative",
                });
                report.JournalAppended.Add(ReportFactory.Summarize(recovered));
                report.Actions.Add(
                    $"journal:recovery-aborted seq={recovered.Seq} reason=RECOVERED_INCOMPLETE (authoritative stays gen {current.Pointer.Generation})");
                outcome = "recovered-abort";
            }
        }

        if (pending.Count == 0)
        {
            var noop = store.Journal.Append(new JournalRecord
            {
                PluginId = pluginId,
                TxnId = "-",
                Event = "recovery-noop",
                FromGeneration = current.Pointer.Generation,
                ToGeneration = current.Pointer.Generation,
                Version = current.Pointer.Version,
                Reason = "NO_PENDING_TRANSACTION",
                Detail = journal.TruncatedTail
                    ? "torn final journal line ignored; authoritative generation verified"
                    : "authoritative generation verified; nothing to recover",
            });
            report.JournalAppended.Add(ReportFactory.Summarize(noop));
            report.Actions.Add($"journal:recovery-noop seq={noop.Seq}");
            if (journal.TruncatedTail)
            {
                report.Actions.Add("journal:torn final line ignored (not authoritative)");
            }
        }

        report.StagingCleaned = store.CleanupStaging(pluginId);
        report.OrphanSnapshotsRemoved = store.CleanupOrphanSnapshots(pluginId, current.Pointer.Generation);
        if (report.StagingCleaned.Count > 0)
        {
            report.Actions.Add($"cleanup:staging removed={string.Join(",", report.StagingCleaned)}");
        }

        if (report.OrphanSnapshotsRemoved.Count > 0)
        {
            report.Actions.Add($"cleanup:orphan-snapshots removed={string.Join(",", report.OrphanSnapshotsRemoved)}");
        }

        var after = store.ReadAuthoritative(pluginId);
        store.WriteState(new PluginStateRecord
        {
            PluginId = pluginId,
            State = "Active",
            Reason = outcome switch
            {
                "recovered-commit" => "RECOVERED_COMMIT",
                "recovered-abort" => "RECOVERED_INCOMPLETE",
                _ => "RECOVERY_VERIFIED",
            },
            Detail = "generation " + after.Pointer.Generation + " verified by recovery",
            SinceUtc = Clock.NowUtc(),
            AuthoritativeGeneration = after.Pointer.Generation,
            AuthoritativeVersion = after.Pointer.Version,
            PointerSha256 = after.Pointer.PointerHash,
            LastTxnId = lastTxn,
            LastOutcome = outcome,
        });

        var graph = DependencyGraph.Load(layout);
        var graphIssues = graph.CheckAllSatisfied().Concat(graph.LoadIssues).ToList();

        report.Outcome = outcome;
        report.Reason = outcome switch
        {
            "recovered-commit" => "RECOVERED_COMMIT",
            "recovered-abort" => "RECOVERED_INCOMPLETE",
            _ => "NO_PENDING_TRANSACTION",
        };
        report.State = "Active";
        report.Disabled = false;
        report.AuthoritativeGeneration = after.Pointer.Generation;
        report.AuthoritativeVersion = after.Pointer.Version;
        report.SnapshotFile = after.Pointer.SnapshotFile;
        report.PointerHash = after.Pointer.PointerHash;
        report.ContentHash = after.Snapshot.ContentHash;
        report.PointerFileSha256 = after.PointerFileSha256;
        report.SnapshotFileSha256 = after.SnapshotFileSha256;
        report.BackupUsed = false;
        report.GraphValid = graphIssues.Count == 0;
        report.GraphIssues = graphIssues;
        report.VisibleRoutes = after.Snapshot.Routes.ToList();
        report.CommitsCreated = 0;
        report.JournalTail = Tail(store, pluginId);
        report.CompletedAtUtc = Clock.NowUtc();
        return report;
    }

    private static RecoveryReport Quarantine(
        PluginStore store,
        StoreLayout layout,
        string pluginId,
        RecoveryReport report,
        string code,
        string detail,
        string pointerFileSha,
        int? declaredGeneration,
        string? declaredVersion,
        string? snapshotFile)
    {
        var pointerPath = layout.PointerPath(pluginId);
        var backupPath = layout.PointerBackupPath(pluginId);
        var state = new PluginStateRecord
        {
            PluginId = pluginId,
            State = "Disabled",
            Reason = code,
            Detail = "quarantined: " + detail,
            SinceUtc = Clock.NowUtc(),
            AuthoritativeGeneration = declaredGeneration ?? 0,
            AuthoritativeVersion = declaredVersion ?? "",
            PointerSha256 = pointerFileSha,
            LastTxnId = "",
            LastOutcome = "quarantined",
        };

        store.WriteState(state);
        report.Actions.Add($"quarantine:state=Disabled reason={code}");

        try
        {
            var record = store.Journal.Append(new JournalRecord
            {
                PluginId = pluginId,
                TxnId = "-",
                Event = "quarantined",
                FromGeneration = declaredGeneration,
                ToGeneration = declaredGeneration,
                Version = declaredVersion,
                Reason = code,
                Detail = detail,
                SnapshotFile = snapshotFile,
            });
            report.JournalAppended.Add(ReportFactory.Summarize(record));
            report.Actions.Add($"journal:quarantined seq={record.Seq}");
        }
        catch (JournalCorruptException ex)
        {
            store.Events.Append(new StoreEvent
            {
                Kind = "quarantine-journal-failed",
                PluginId = pluginId,
                Reason = code,
                Detail = ex.Detail,
            });
            report.Actions.Add("journal:quarantined append failed (journal corrupt); state file is authoritative for the disabled flag");
        }

        report.Outcome = "quarantined";
        report.Reason = code;
        report.Detail = detail;
        report.State = "Disabled";
        report.Disabled = true;
        report.AuthoritativeVerified = false;
        report.AuthoritativeGeneration = declaredGeneration;
        report.AuthoritativeVersion = declaredVersion ?? "";
        report.SnapshotFile = snapshotFile ?? "";
        report.PointerFileSha256 = pointerFileSha;
        report.BackupAvailable = File.Exists(backupPath);
        report.BackupUsed = false;
        report.GraphValid = false;
        report.VisibleRoutes = new List<string>();
        report.StagingCleaned = store.CleanupStaging(pluginId);
        report.CommitsCreated = 0;
        report.Actions.Add("quarantine:authoritative pointer and snapshot left byte-for-byte untouched");
        report.Actions.Add($"quarantine:backup available={report.BackupAvailable} used=false (no silent fallback)");
        report.JournalTail = Tail(store, pluginId);
        report.CompletedAtUtc = Clock.NowUtc();
        return report;
    }

    private static PointerRecord? TryReadDeclaredPointer(StoreLayout layout, string pluginId)
    {
        try
        {
            var path = layout.PointerPath(pluginId);
            return File.Exists(path) ? JsonDefaults.Deserialize<PointerRecord>(File.ReadAllText(path)) : null;
        }
        catch
        {
            return null;
        }
    }

    private static List<JournalSummary> Tail(PluginStore store, string pluginId)
    {
        try
        {
            var records = store.Journal.ReadAll(pluginId).Records;
            return records.Skip(Math.Max(0, records.Count - 12)).Select(ReportFactory.Summarize).ToList();
        }
        catch (JournalCorruptException)
        {
            return new List<JournalSummary>();
        }
    }
}

internal static class RecoveryReportExtensions
{
    public static void EnabledState(this RecoveryReport report, PluginStateRecord state, List<string> cleaned)
    {
        report.State = state.State;
        report.Disabled = state.IsQuarantined;
        report.AuthoritativeVerified = false;
        report.AuthoritativeGeneration = state.AuthoritativeGeneration == 0 ? null : state.AuthoritativeGeneration;
        report.AuthoritativeVersion = state.AuthoritativeVersion;
        report.PointerFileSha256 = state.PointerSha256;
        report.BackupAvailable = state.PointerSha256.Length > 0;
        report.BackupUsed = false;
        report.VisibleRoutes = new List<string>();
        report.StagingCleaned = cleaned;
        report.CommitsCreated = 0;
        report.GraphValid = false;
        report.Actions.Add("recovery:no-op because the plugin is already quarantined");
    }
}
