using System.Globalization;
using System.Text;
using System.Text.Json;
using Plan1.C.Store;

namespace Plan1.C.Harness;

public sealed partial class ScenarioRunner
{
    public IReadOnlyList<CheckResult> RunAll()
    {
        var plan = new (string Id, string Title, Func<CheckResult> Run)[]
        {
            ("C1", "Environment: same-volume NTFS store on D:", C1_Environment),
            ("C2", "Protocol: healthy upgrade commits after Trial, fsync and atomic pointer replace", C2_BaselineCommit),
            ("C3", "Trial capability gate: five denials recorded, candidate routes invisible", C3_CapabilityDenials),
            ("C4", "Fault 1: kill after intent, before Trial -> previous generation stays authoritative", C4_FaultAfterIntent),
            ("C5", "Fault 2: kill after Trial, before snapshot/pointer replace -> previous generation", C5_FaultAfterTrial),
            ("C6", "Fault 3: kill after pointer replace, before completion -> committed generation adopted", C6_FaultAfterReplace),
            ("C7", "Fault 4: kill during rollback after failed health -> previous generation", C7_FaultDuringRollback),
            ("C8", "Fault 5: kill after completion, before cleanup -> recovery is a no-op", C8_FaultAfterCompletion),
            ("C9", "Trial health failure leaves the official pointer byte-identical", C9_HealthFailure),
            ("C10", "Corrupted authoritative snapshot -> Disabled on recovery, no silent fallback", C10_CorruptSnapshot),
            ("C11", "Corrupted authoritative pointer (hash mismatch / malformed) -> Disabled", C11_CorruptPointer),
            ("C12", "Two processes update the same plugin: one commits, the loser is busy", C12_SamePluginConcurrency),
            ("C13", "Reverse dependency revalidation blocks or allows the A upgrade per policy", C13_ReverseDependency),
            ("C14", "Concurrent upgrades of dependent plugins leave a consistent graph", C14_CrossPluginConcurrency),
            ("C15", "Recovery while a writer holds the lock is rejected as busy", C15_RecoveryWhileWriting),
            ("C16", "Repeated recovery is idempotent and never creates a second commit", C16_IdempotentRecovery),
        };

        var results = new List<CheckResult>();
        foreach (var (id, title, run) in plan)
        {
            Log($"== {id} {title}");
            CheckResult check;
            try
            {
                check = run();
            }
            catch (Exception ex)
            {
                check = new CheckResult(id, title);
                check.Fail("scenario threw " + ex.GetType().Name + ": " + ex.Message);
                check.Note(ex.ToString());
            }

            check.Complete(check.Detail.Length > 0 && check.Status == "PASS" ? check.Detail : null);
            results.Add(check);
            Log($"== {check.Id} {check.Status}: {check.Detail}");
            foreach (var failure in check.Failures)
            {
                Log("   FAILURE: " + failure);
            }
        }

        return results;
    }

    private CheckResult C1_Environment()
    {
        var scenario = new Scenario(_ctx, "C1", "Environment: same-volume NTFS store on D:", "C1-environment");
        var environment = EnvironmentProbe.Capture(_ctx.CanonicalStore, _ctx.EvidenceRoot, _ctx.LabRoot);
        scenario.Check.Evidence["environment"] = environment;
        scenario.Check.Evidence["dotnetSdk"] = _ctx.DotnetSdk;
        scenario.Check.Evidence["dotnetExe"] = _ctx.DotnetExe;
        scenario.Check.Evidence["canonicalStore"] = _ctx.CanonicalStore;

        scenario.Check.Require(
            environment.StoreFileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase),
            "store filesystem is NTFS",
            environment.StoreFileSystem);
        scenario.Check.Require(
            environment.StoreVolume.Equals("D:", StringComparison.OrdinalIgnoreCase),
            "store volume is D:",
            environment.StoreVolume);
        scenario.Check.Require(environment.StoreUnderLabRoot, "store is under the D: lab root", environment.StoreRoot);
        scenario.Check.Require(
            environment.StoreAndStagingSameVolume,
            "pointer, snapshots and staging resolve to one volume",
            environment.StoreVolumeRoot);
        scenario.Check.Require(
            environment.StoreAndEvidenceRootSameVolume,
            "evidence root shares the store volume",
            environment.EvidenceRoot);
        scenario.Check.Require(environment.AllDataPathsAvoidF, "no store/evidence data path is on F:", "F: avoided");
        scenario.Check.Require(environment.LabRootOnD, "lab root is on D:", environment.LabRoot);
        scenario.Check.Require(!string.IsNullOrWhiteSpace(_ctx.DotnetSdk), "dotnet SDK version captured", _ctx.DotnetSdk);
        scenario.Check.Require(Directory.Exists(_ctx.EvidenceRoot), "evidence root exists", _ctx.EvidenceRoot);

        scenario.Check.Complete(
            $"NTFS same-volume store at {environment.StoreRoot} (volume {environment.StoreVolumeRoot}, " +
            $"serial {environment.StoreVolumeSerial}); dotnet {_ctx.DotnetSdk}");
        WriteScenarioManifest(scenario);
        return scenario.Check;
    }

    private CheckResult C2_BaselineCommit()
    {
        var scenario = new Scenario(
            _ctx, "C2",
            "Protocol: healthy upgrade commits after Trial, fsync and atomic pointer replace",
            "C2-baseline-commit");
        var storeRoot = EnsureBaseline(_ctx.CanonicalStore);

        var baseline = new PluginStore(storeRoot).ReadAuthoritative("synthetic.alpha");
        scenario.Check.Hashes["baseline.pointerFile"] = baseline.PointerFileSha256;
        scenario.Check.Hashes["baseline.snapshotFile"] = baseline.SnapshotFileSha256;
        scenario.Check.Evidence["baselineVersion"] = baseline.Pointer.Version + " gen " + baseline.Pointer.Generation;

        var (run, report) = Update(
            scenario, "update-alpha", storeRoot, "synthetic.alpha", "1.1.0",
            "--payload", "alpha-1.1.0",
            "--routes", "/synthetic/alpha/patients,/synthetic/alpha/reports");

        scenario.Check.Require(run.ExitCode == 0, "update child exit code 0", "exit=" + run.ExitCode);
        scenario.Check.Require(report is not null, "update report written");
        if (report is not null)
        {
            scenario.Check.Require(report.Outcome == "committed", "update outcome committed", report.Outcome);
            scenario.Check.Require(report.DurableFlushCount >= 6, "durable flush calls recorded", report.DurableFlushCount.ToString(CultureInfo.InvariantCulture));
            scenario.Check.Evidence["durableFlushCount"] = report.DurableFlushCount;
            scenario.Check.Evidence["actions"] = report.Actions;
        }

        var authoritative = VerifyAuthoritative(
            scenario.Check, storeRoot, "synthetic.alpha", 2, "1.1.0", "after-commit");
        if (authoritative is not null)
        {
            scenario.Check.Evidence["committedSnapshotFile"] = authoritative.Pointer.SnapshotFile;
            scenario.Check.Require(
                authoritative.Snapshot.Routes.Contains("/synthetic/alpha/reports", StringComparer.Ordinal),
                "new route present in the committed snapshot",
                string.Join(",", authoritative.Snapshot.Routes));
        }

        var records = JournalTail(scenario.Check, storeRoot, "synthetic.alpha");
        var txnId = report?.TxnId ?? "";
        var intent = records.FirstOrDefault(r => r.Event == "intent" && r.TxnId == txnId);
        var trialPassed = records.FirstOrDefault(r => r.Event == "trial-passed" && r.TxnId == txnId);
        var pointerReplaced = records.FirstOrDefault(r => r.Event == "pointer-replaced" && r.TxnId == txnId);
        var completed = records.FirstOrDefault(r => r.Event == "completed" && r.TxnId == txnId);

        scenario.Check.Require(
            intent is not null && trialPassed is not null && pointerReplaced is not null && completed is not null,
            "journal has intent, trial-passed, pointer-replaced and completed for the transaction",
            string.Join(",", records.Select(r => r.Event)));
        if (intent is not null && trialPassed is not null && pointerReplaced is not null && completed is not null)
        {
            scenario.Check.Require(
                intent.Seq < trialPassed.Seq && trialPassed.Seq < pointerReplaced.Seq && pointerReplaced.Seq < completed.Seq,
                "journal order intent < trial-passed < pointer-replaced < completed",
                $"{intent.Seq},{trialPassed.Seq},{pointerReplaced.Seq},{completed.Seq}");
            scenario.Check.Evidence["journalOrder"] = new[] { intent.Seq, trialPassed.Seq, pointerReplaced.Seq, completed.Seq };
        }

        var trial = report?.Trial;
        scenario.Check.Require(trial is not null, "trial report present");
        if (trial is not null)
        {
            scenario.Check.Require(trial.Denials.Count == 5, "five capability denials recorded", trial.Denials.Count.ToString(CultureInfo.InvariantCulture));
            scenario.Check.Require(trial.AllCapabilitiesDenied, "all five capabilities denied");
            scenario.Check.Require(trial.Healthy, "trial health probe healthy", trial.HealthDetail);
            scenario.Check.Require(!trial.CandidateRouteVisibleDuringTrial, "candidate route invisible during trial");
            scenario.Check.Require(
                !trial.VisibleRoutesDuringTrial.Contains("/synthetic/alpha/reports", StringComparer.Ordinal),
                "candidate route absent from visible routes during trial",
                string.Join(",", trial.VisibleRoutesDuringTrial));
            scenario.Check.Require(
                trial.PostCommitVisibleRoutes.Contains("/synthetic/alpha/reports", StringComparer.Ordinal),
                "candidate route visible only after commit",
                string.Join(",", trial.PostCommitVisibleRoutes));
            scenario.Check.Evidence["denials"] = trial.Denials;
        }

        var layout = new StoreLayout(storeRoot);
        var backupPath = layout.PointerBackupPath("synthetic.alpha");
        scenario.Check.Require(File.Exists(backupPath), "previous pointer preserved as active.json.bak", backupPath);
        if (File.Exists(backupPath))
        {
            var backup = JsonDefaults.Deserialize<PointerRecord>(File.ReadAllText(backupPath));
            scenario.Check.Require(
                backup.Generation == 1 && backup.Version == "1.0.0",
                "backup is the previously committed pointer (gen 1, 1.0.0)",
                $"{backup.Version} gen {backup.Generation}");
            scenario.Check.Require(
                Canonical.ComputePointerHash(backup) == backup.PointerHash,
                "backup pointer hash verifies",
                backup.PointerHash);
            scenario.Check.Hash("backup.pointerFile", backupPath);
        }

        scenario.Check.Require(StagingFileCount(storeRoot, "synthetic.alpha") == 0, "staging cleaned after commit",
            StagingFileCount(storeRoot, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));
        scenario.Check.Require(SnapshotCount(storeRoot, "synthetic.alpha") == 2, "two immutable generations exist",
            SnapshotCount(storeRoot, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));

        var state = ReadState(storeRoot, "synthetic.alpha");
        scenario.Check.Require(state?.State == "Active", "plugin state Active", state?.State ?? "missing");
        scenario.Check.Require(state?.LastOutcome == "committed", "plugin last outcome committed", state?.LastOutcome ?? "missing");

        RequireJournalConsistency(scenario.Check, storeRoot, "synthetic.alpha", "after-commit");

        scenario.Check.Complete(
            $"alpha 1.0.0 gen1 -> 1.1.0 gen2; pointer {authoritative?.PointerFileSha256}; " +
            $"backup {scenario.Check.Hashes.GetValueOrDefault("backup.pointerFile")}; 5/5 capability denials");
        WriteScenarioManifest(scenario, storeRoot);
        return scenario.Check;
    }

    private CheckResult C3_CapabilityDenials()
    {
        var scenario = new Scenario(_ctx, "C3", "Trial capability gate: five denials recorded, candidate routes invisible", "C3-capability-trial");
        var storeRoot = EnsureBaseline(scenario.StoreRoot);

        var (run, report) = Update(
            scenario, "update-beta", storeRoot, "synthetic.beta", "1.1.0",
            "--payload", "beta-1.1.0",
            "--routes", "/synthetic/beta/orders,/synthetic/beta/lab",
            "--dep", "synthetic.alpha:1:1.0.0");

        scenario.Check.Require(run.ExitCode == 0, "update child exit 0", "exit=" + run.ExitCode);
        var trial = report?.Trial;
        scenario.Check.Require(trial is not null, "trial evidence present");
        if (trial is not null)
        {
            var capabilities = trial.Denials.Select(d => d.Capability).OrderBy(c => c, StringComparer.Ordinal).ToList();
            var expected = new[] { "BackgroundTask", "EventPublish", "HostWrite", "Notification", "PublishRoute" };
            scenario.Check.Require(capabilities.SequenceEqual(expected, StringComparer.Ordinal),
                "denials cover host write, event publish, notification, background task and route publish",
                string.Join(",", capabilities));
            scenario.Check.Require(trial.Denials.All(d => d.Code == "CAPABILITY_DENIED_TRIAL"),
                "every denial uses CAPABILITY_DENIED_TRIAL", string.Join(",", trial.Denials.Select(d => d.Code)));
            scenario.Check.Require(trial.Denials.All(d => !string.IsNullOrWhiteSpace(d.Operation)),
                "every denial records the attempted operation");
            scenario.Check.Require(trial.Denials.All(d => d.TxnId == report?.TxnId),
                "denials attributed to the transaction", trial.TxnId);
            scenario.Check.Require(!trial.CandidateRouteVisibleDuringTrial, "candidate route table invisible during trial");
            scenario.Check.Require(
                trial.VisibleRoutesDuringTrial.SequenceEqual(new[] { "/synthetic/beta/orders" }, StringComparer.Ordinal),
                "only committed routes visible during trial",
                string.Join(",", trial.VisibleRoutesDuringTrial));
            scenario.Check.Require(
                trial.PostCommitVisibleRoutes.Contains("/synthetic/beta/lab", StringComparer.Ordinal),
                "candidate route becomes visible after commit",
                string.Join(",", trial.PostCommitVisibleRoutes));
            scenario.Check.Evidence["denials"] = trial.Denials;
            scenario.Check.Evidence["visibleRoutesDuringTrial"] = trial.VisibleRoutesDuringTrial;
            scenario.Check.Evidence["postCommitVisibleRoutes"] = trial.PostCommitVisibleRoutes;
        }

        var records = JournalTail(scenario.Check, storeRoot, "synthetic.beta");
        var trialRecord = records.FirstOrDefault(r => r.Event == "trial-passed");
        scenario.Check.Require(trialRecord?.Denials?.Count == 5, "journal trial-passed record carries five denials",
            (trialRecord?.Denials?.Count ?? 0).ToString(CultureInfo.InvariantCulture));
        scenario.Check.Require(
            trialRecord?.VisibleRoutes is not null &&
            !trialRecord.VisibleRoutes.Contains("/synthetic/beta/lab", StringComparer.Ordinal),
            "journal records candidate route as invisible during trial");

        VerifyAuthoritative(scenario.Check, storeRoot, "synthetic.beta", 2, "1.1.0", "after-commit");
        RequireJournalConsistency(scenario.Check, storeRoot, "synthetic.beta", "after-commit");

        scenario.Check.Complete("5/5 capability denials persisted; candidate route invisible during Trial and visible only after commit");
        WriteScenarioManifest(scenario);
        return scenario.Check;
    }

    private CheckResult C4_FaultAfterIntent()
    {
        var scenario = new Scenario(
            _ctx, "C4", "Fault 1: kill after intent, before Trial -> previous generation stays authoritative",
            "C4-fault-after-intent");
        var storeRoot = EnsureBaseline(scenario.StoreRoot);
        var baseline = new PluginStore(storeRoot).ReadAuthoritative("synthetic.alpha");
        scenario.Check.Hashes["baseline.pointerFile"] = baseline.PointerFileSha256;

        var fault = RunFault(
            scenario, "child", "intent",
            "update", "--store", storeRoot, "--plugin", "synthetic.alpha", "--version", "1.1.0",
            "--payload", "alpha-1.1.0",
            "--routes", "/synthetic/alpha/patients,/synthetic/alpha/reports",
            "--report", scenario.File("update.json"));

        RecordFaultEvidence(scenario, fault);
        scenario.Check.Require(fault.KilledExternally, "child was terminated externally at the fault point");
        scenario.Check.Require(fault.Marker is { FromGeneration: 1, ToGeneration: 2 },
            "fault marker records a generation 1 -> 2 transaction",
            fault.Marker is null ? "missing marker" : $"{fault.Marker.FromGeneration}->{fault.Marker.ToGeneration}");

        var txnId = fault.Marker?.TxnId ?? "";
        var records = JournalTail(scenario.Check, storeRoot, "synthetic.alpha");
        scenario.Check.Require(records.Any(r => r.Event == "intent" && r.TxnId == txnId),
            "intent record survived the kill", "txn=" + txnId);
        scenario.Check.Require(!records.Any(r => r.Event == "trial-passed"), "Trial never ran");
        scenario.Check.Require(CountEvent(storeRoot, "synthetic.alpha", "completed") == 1,
            "only the seed completion record exists",
            CountEvent(storeRoot, "synthetic.alpha", "completed").ToString(CultureInfo.InvariantCulture));

        var afterKill = VerifyAuthoritative(scenario.Check, storeRoot, "synthetic.alpha", 1, "1.0.0", "after-kill");
        scenario.Check.Require(
            afterKill is not null && afterKill.PointerFileSha256 == baseline.PointerFileSha256,
            "pointer bytes unchanged by the kill", afterKill?.PointerFileSha256 ?? "unreadable");
        scenario.Check.Require(SnapshotCount(storeRoot, "synthetic.alpha") == 1,
            "candidate never promoted to snapshots/", SnapshotCount(storeRoot, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));
        scenario.Check.Require(StagingFileCount(storeRoot, "synthetic.alpha") == 0,
            "no staging artifacts at this stage", StagingFileCount(storeRoot, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));

        var (rec1Run, rec1) = Recover(scenario, "recovery-1", storeRoot, "synthetic.alpha");
        scenario.Check.Require(rec1Run.ExitCode == 0, "recovery child exit 0", "exit=" + rec1Run.ExitCode);
        scenario.Check.Require(rec1 is not null, "recovery report written");
        if (rec1 is not null)
        {
            scenario.Check.Require(rec1.Outcome == "recovered-abort", "recovery outcome recovered-abort", rec1.Outcome);
            scenario.Check.Require(rec1.Reason == "RECOVERED_INCOMPLETE", "recovery reason RECOVERED_INCOMPLETE", rec1.Reason);
            scenario.Check.Require(rec1.AuthoritativeGeneration == 1 && rec1.AuthoritativeVersion == "1.0.0",
                "previous committed generation remains authoritative",
                $"{rec1.AuthoritativeVersion} gen {rec1.AuthoritativeGeneration}");
            scenario.Check.Require(rec1.PointerFileSha256 == baseline.PointerFileSha256,
                "recovery did not rewrite the pointer", rec1.PointerFileSha256);
            scenario.Check.Require(rec1.JournalAppended.Any(j => j.Event == "recovery-aborted"),
                "recovery-aborted appended to the journal",
                string.Join(",", rec1.JournalAppended.Select(j => j.Event)));
            scenario.Check.Require(!rec1.VisibleRoutes.Any(r => r.Contains("reports", StringComparison.Ordinal)),
                "candidate route not visible after recovery", string.Join(",", rec1.VisibleRoutes));
            scenario.Check.Evidence["recovery1"] = rec1;
        }

        var (rec2Run, rec2) = Recover(scenario, "recovery-2", storeRoot, "synthetic.alpha");
        scenario.Check.Require(rec2Run.ExitCode == 0, "second recovery child exit 0", "exit=" + rec2Run.ExitCode);
        if (rec2 is not null)
        {
            scenario.Check.Require(rec2.Outcome == "noop", "second recovery is a no-op", rec2.Outcome);
            scenario.Check.Require(rec2.AuthoritativeGeneration == 1, "second recovery keeps generation 1", rec2.AuthoritativeGeneration?.ToString() ?? "null");
            scenario.Check.Require(rec2.PointerFileSha256 == baseline.PointerFileSha256,
                "second recovery leaves pointer bytes unchanged", rec2.PointerFileSha256);
            scenario.Check.Require(rec2.CommitsCreated == 0, "second recovery creates no commit", rec2.CommitsCreated.ToString(CultureInfo.InvariantCulture));
            scenario.Check.Evidence["recovery2"] = rec2;
        }

        scenario.Check.Require(CountEvent(storeRoot, "synthetic.alpha", "intent", txnId) == 1,
            "single intent for the killed transaction: no second commit was created",
            CountEvent(storeRoot, "synthetic.alpha", "intent", txnId).ToString(CultureInfo.InvariantCulture));
        scenario.Check.Require(StagingFileCount(storeRoot, "synthetic.alpha") == 0, "recovery cleaned staging",
            StagingFileCount(storeRoot, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));
        RequireJournalConsistency(scenario.Check, storeRoot, "synthetic.alpha", "final");

        scenario.Check.Complete(
            $"killed pid {fault.Pid} exit {fault.ExitCode} after intent; recovery kept alpha 1.0.0 gen1; " +
            $"pointer {baseline.PointerFileSha256}; second recovery no-op");
        WriteScenarioManifest(scenario);
        return scenario.Check;
    }

    private CheckResult C5_FaultAfterTrial()
    {
        var scenario = new Scenario(
            _ctx, "C5", "Fault 2: kill after Trial, before snapshot/pointer replace -> previous generation",
            "C5-fault-after-trial");
        var storeRoot = EnsureBaseline(scenario.StoreRoot);
        var baseline = new PluginStore(storeRoot).ReadAuthoritative("synthetic.alpha");
        scenario.Check.Hashes["baseline.pointerFile"] = baseline.PointerFileSha256;

        var fault = RunFault(
            scenario, "child", "trial",
            "update", "--store", storeRoot, "--plugin", "synthetic.alpha", "--version", "1.1.0",
            "--payload", "alpha-1.1.0",
            "--routes", "/synthetic/alpha/patients,/synthetic/alpha/reports",
            "--report", scenario.File("update.json"));

        RecordFaultEvidence(scenario, fault);
        scenario.Check.Require(fault.KilledExternally, "child was terminated externally after Trial");

        var txnId = fault.Marker?.TxnId ?? "";
        var records = JournalTail(scenario.Check, storeRoot, "synthetic.alpha");
        scenario.Check.Require(records.Any(r => r.Event == "intent" && r.TxnId == txnId), "intent record present");
        var trialRecord = records.FirstOrDefault(r => r.Event == "trial-passed" && r.TxnId == txnId);
        scenario.Check.Require(trialRecord is not null, "trial-passed record durable before the kill");
        scenario.Check.Require(trialRecord?.Denials?.Count == 5, "trial-passed record carries five denials",
            (trialRecord?.Denials?.Count ?? 0).ToString(CultureInfo.InvariantCulture));
        scenario.Check.Require(!records.Any(r => r.Event == "pointer-replaced" && r.TxnId == txnId),
            "pointer replace never happened");
        scenario.Check.Require(StagingFileCount(storeRoot, "synthetic.alpha") >= 2,
            "candidate snapshot and trial evidence are stranded in staging",
            StagingFileCount(storeRoot, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));

        var afterKill = VerifyAuthoritative(scenario.Check, storeRoot, "synthetic.alpha", 1, "1.0.0", "after-kill");
        scenario.Check.Require(afterKill is not null && afterKill.PointerFileSha256 == baseline.PointerFileSha256,
            "pointer bytes unchanged by the kill", afterKill?.PointerFileSha256 ?? "unreadable");
        scenario.Check.Require(SnapshotCount(storeRoot, "synthetic.alpha") == 1,
            "candidate still only in staging", SnapshotCount(storeRoot, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));

        var (rec1Run, rec1) = Recover(scenario, "recovery-1", storeRoot, "synthetic.alpha");
        scenario.Check.Require(rec1Run.ExitCode == 0, "recovery child exit 0", "exit=" + rec1Run.ExitCode);
        if (rec1 is not null)
        {
            scenario.Check.Require(rec1.Outcome == "recovered-abort", "recovery outcome recovered-abort", rec1.Outcome);
            scenario.Check.Require(rec1.AuthoritativeGeneration == 1 && rec1.AuthoritativeVersion == "1.0.0",
                "previous generation remains authoritative", $"{rec1.AuthoritativeVersion} gen {rec1.AuthoritativeGeneration}");
            scenario.Check.Require(rec1.PointerFileSha256 == baseline.PointerFileSha256,
                "recovery did not rewrite the pointer", rec1.PointerFileSha256);
            scenario.Check.Require(rec1.StagingCleaned.Count >= 2, "recovery removed the stranded staging artifacts",
                string.Join(",", rec1.StagingCleaned));
            scenario.Check.Require(!rec1.VisibleRoutes.Any(r => r.Contains("reports", StringComparison.Ordinal)),
                "candidate route never visible", string.Join(",", rec1.VisibleRoutes));
            scenario.Check.Evidence["recovery1"] = rec1;
        }

        var (_, rec2) = Recover(scenario, "recovery-2", storeRoot, "synthetic.alpha");
        scenario.Check.Require(rec2?.Outcome == "noop", "second recovery is a no-op", rec2?.Outcome ?? "missing");
        scenario.Check.Require(rec2?.PointerFileSha256 == baseline.PointerFileSha256,
            "second recovery leaves pointer bytes unchanged", rec2?.PointerFileSha256 ?? "missing");
        scenario.Check.Require(SnapshotCount(storeRoot, "synthetic.alpha") == 1, "no snapshot was ever promoted",
            SnapshotCount(storeRoot, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));
        RequireJournalConsistency(scenario.Check, storeRoot, "synthetic.alpha", "final");

        scenario.Check.Complete(
            $"killed pid {fault.Pid} exit {fault.ExitCode} after Trial; alpha stayed 1.0.0 gen1; " +
            $"staging cleaned by recovery; pointer {baseline.PointerFileSha256}");
        WriteScenarioManifest(scenario);
        return scenario.Check;
    }

    private CheckResult C6_FaultAfterReplace()
    {
        var scenario = new Scenario(
            _ctx, "C6", "Fault 3: kill after pointer replace, before completion -> committed generation adopted",
            "C6-fault-after-replace");
        var storeRoot = EnsureBaseline(scenario.StoreRoot);

        var fault = RunFault(
            scenario, "child", "replace",
            "update", "--store", storeRoot, "--plugin", "synthetic.alpha", "--version", "1.1.0",
            "--payload", "alpha-1.1.0",
            "--routes", "/synthetic/alpha/patients,/synthetic/alpha/reports",
            "--report", scenario.File("update.json"));

        RecordFaultEvidence(scenario, fault);
        scenario.Check.Require(fault.KilledExternally, "child was terminated externally after the pointer replace");

        var txnId = fault.Marker?.TxnId ?? "";
        var records = JournalTail(scenario.Check, storeRoot, "synthetic.alpha");
        scenario.Check.Require(records.Any(r => r.Event == "pointer-replaced" && r.TxnId == txnId),
            "pointer-replaced record present");
        scenario.Check.Require(CountEvent(storeRoot, "synthetic.alpha", "completed", txnId) == 0,
            "completion record was never written");
        scenario.Check.Require(StagingFileCount(storeRoot, "synthetic.alpha") >= 1,
            "staging artifacts survived the kill", StagingFileCount(storeRoot, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));

        var afterKill = VerifyAuthoritative(scenario.Check, storeRoot, "synthetic.alpha", 2, "1.1.0", "after-kill");
        scenario.Check.Require(SnapshotCount(storeRoot, "synthetic.alpha") == 2, "new immutable snapshot exists",
            SnapshotCount(storeRoot, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));
        var pointerShaAtCommit = afterKill?.PointerFileSha256 ?? "";

        var (rec1Run, rec1) = Recover(scenario, "recovery-1", storeRoot, "synthetic.alpha");
        scenario.Check.Require(rec1Run.ExitCode == 0, "recovery child exit 0", "exit=" + rec1Run.ExitCode);
        if (rec1 is not null)
        {
            scenario.Check.Require(rec1.Outcome == "recovered-commit", "recovery outcome recovered-commit", rec1.Outcome);
            scenario.Check.Require(rec1.Reason == "RECOVERED_COMMIT", "recovery reason RECOVERED_COMMIT", rec1.Reason);
            scenario.Check.Require(rec1.AuthoritativeGeneration == 2 && rec1.AuthoritativeVersion == "1.1.0",
                "committed generation becomes authoritative", $"{rec1.AuthoritativeVersion} gen {rec1.AuthoritativeGeneration}");
            scenario.Check.Require(rec1.PointerFileSha256 == pointerShaAtCommit,
                "recovery did not rewrite the committed pointer", rec1.PointerFileSha256);
            scenario.Check.Require(rec1.JournalAppended.Any(j => j.Event == "recovery-completed"),
                "recovery-completed appended", string.Join(",", rec1.JournalAppended.Select(j => j.Event)));
            scenario.Check.Require(rec1.VisibleRoutes.Contains("/synthetic/alpha/reports", StringComparer.Ordinal),
                "new route visible after recovery of the committed generation",
                string.Join(",", rec1.VisibleRoutes));
            scenario.Check.Require(rec1.StagingCleaned.Count >= 1, "leftover staging cleaned", string.Join(",", rec1.StagingCleaned));
            scenario.Check.Evidence["recovery1"] = rec1;
        }

        var (_, rec2) = Recover(scenario, "recovery-2", storeRoot, "synthetic.alpha");
        scenario.Check.Require(rec2?.Outcome == "noop", "second recovery is a no-op", rec2?.Outcome ?? "missing");
        scenario.Check.Require(rec2?.AuthoritativeGeneration == 2, "second recovery keeps generation 2", rec2?.AuthoritativeGeneration?.ToString() ?? "null");
        scenario.Check.Require(rec2?.PointerFileSha256 == pointerShaAtCommit,
            "second recovery leaves pointer bytes unchanged", rec2?.PointerFileSha256 ?? "missing");
        scenario.Check.Require(CountEvent(storeRoot, "synthetic.alpha", "pointer-replaced", txnId) == 1,
            "exactly one pointer replace (no double commit)",
            CountEvent(storeRoot, "synthetic.alpha", "pointer-replaced", txnId).ToString(CultureInfo.InvariantCulture));
        var state = ReadState(storeRoot, "synthetic.alpha");
        scenario.Check.Require(state?.State == "Active" && state?.AuthoritativeGeneration == 2,
            "plugin state Active at generation 2", $"{state?.State} gen {state?.AuthoritativeGeneration}");
        RequireJournalConsistency(scenario.Check, storeRoot, "synthetic.alpha", "final");

        scenario.Check.Complete(
            $"killed pid {fault.Pid} exit {fault.ExitCode} after pointer replace; recovery adopted alpha 1.1.0 gen2 " +
            $"and appended recovery-completed; pointer {pointerShaAtCommit}");
        WriteScenarioManifest(scenario);
        return scenario.Check;
    }

    private CheckResult C7_FaultDuringRollback()
    {
        var scenario = new Scenario(
            _ctx, "C7", "Fault 4: kill during rollback after failed health -> previous generation",
            "C7-fault-during-rollback");
        var storeRoot = EnsureBaseline(scenario.StoreRoot);
        var baseline = new PluginStore(storeRoot).ReadAuthoritative("synthetic.alpha");
        scenario.Check.Hashes["baseline.pointerFile"] = baseline.PointerFileSha256;

        var fault = RunFault(
            scenario, "child", "rollback",
            "update", "--store", storeRoot, "--plugin", "synthetic.alpha", "--version", "1.1.0",
            "--payload", "alpha-1.1.0",
            "--routes", "/synthetic/alpha/patients,/synthetic/alpha/reports",
            "--health-fail",
            "--report", scenario.File("update.json"));

        RecordFaultEvidence(scenario, fault);
        scenario.Check.Require(fault.KilledExternally, "child was terminated externally inside the rollback path");
        scenario.Check.Require(fault.Marker?.Stage == "rollback", "readiness marker is the rollback stage", fault.Marker?.Stage ?? "missing");

        var txnId = fault.Marker?.TxnId ?? "";
        var records = JournalTail(scenario.Check, storeRoot, "synthetic.alpha");
        var trialFailed = records.FirstOrDefault(r => r.Event == "trial-failed" && r.TxnId == txnId);
        scenario.Check.Require(trialFailed is not null, "trial-failed record durable before the kill");
        scenario.Check.Require(trialFailed?.Reason == "TRIAL_HEALTH_FAILED", "trial failure reason", trialFailed?.Reason ?? "missing");
        scenario.Check.Require(CountEvent(storeRoot, "synthetic.alpha", "aborted", txnId) == 0,
            "abort record was never written (killed mid-rollback)");
        scenario.Check.Require(StagingFileCount(storeRoot, "synthetic.alpha") >= 2,
            "staged candidate still present at rollback kill",
            StagingFileCount(storeRoot, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));

        var afterKill = VerifyAuthoritative(scenario.Check, storeRoot, "synthetic.alpha", 1, "1.0.0", "after-kill");
        scenario.Check.Require(afterKill is not null && afterKill.PointerFileSha256 == baseline.PointerFileSha256,
            "official pointer untouched by failed trial and kill", afterKill?.PointerFileSha256 ?? "unreadable");
        scenario.Check.Require(SnapshotCount(storeRoot, "synthetic.alpha") == 1, "no candidate generation was promoted",
            SnapshotCount(storeRoot, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));

        var (rec1Run, rec1) = Recover(scenario, "recovery-1", storeRoot, "synthetic.alpha");
        scenario.Check.Require(rec1Run.ExitCode == 0, "recovery child exit 0", "exit=" + rec1Run.ExitCode);
        if (rec1 is not null)
        {
            scenario.Check.Require(rec1.Outcome == "recovered-abort", "recovery outcome recovered-abort", rec1.Outcome);
            scenario.Check.Require(rec1.AuthoritativeGeneration == 1 && rec1.AuthoritativeVersion == "1.0.0",
                "previous generation remains authoritative", $"{rec1.AuthoritativeVersion} gen {rec1.AuthoritativeGeneration}");
            scenario.Check.Require(rec1.PointerFileSha256 == baseline.PointerFileSha256,
                "pointer bytes unchanged", rec1.PointerFileSha256);
            scenario.Check.Require(rec1.StagingCleaned.Count >= 2, "staging cleaned", string.Join(",", rec1.StagingCleaned));
            scenario.Check.Require(!rec1.VisibleRoutes.Any(r => r.Contains("reports", StringComparison.Ordinal)),
                "candidate route never visible", string.Join(",", rec1.VisibleRoutes));
            scenario.Check.Evidence["recovery1"] = rec1;
        }

        var (_, rec2) = Recover(scenario, "recovery-2", storeRoot, "synthetic.alpha");
        scenario.Check.Require(rec2?.Outcome == "noop", "second recovery is a no-op", rec2?.Outcome ?? "missing");
        scenario.Check.Require(rec2?.PointerFileSha256 == baseline.PointerFileSha256,
            "second recovery leaves pointer bytes unchanged", rec2?.PointerFileSha256 ?? "missing");
        RequireJournalConsistency(scenario.Check, storeRoot, "synthetic.alpha", "final");

        scenario.Check.Complete(
            $"killed pid {fault.Pid} exit {fault.ExitCode} during rollback; alpha stayed 1.0.0 gen1; " +
            $"recovery-aborted appended; pointer {baseline.PointerFileSha256}");
        WriteScenarioManifest(scenario);
        return scenario.Check;
    }

    private CheckResult C8_FaultAfterCompletion()
    {
        var scenario = new Scenario(
            _ctx, "C8", "Fault 5: kill after completion, before cleanup -> recovery is a no-op",
            "C8-fault-after-completion");
        var storeRoot = EnsureBaseline(scenario.StoreRoot);

        var fault = RunFault(
            scenario, "child", "cleanup",
            "update", "--store", storeRoot, "--plugin", "synthetic.alpha", "--version", "1.1.0",
            "--payload", "alpha-1.1.0",
            "--routes", "/synthetic/alpha/patients,/synthetic/alpha/reports",
            "--report", scenario.File("update.json"));

        RecordFaultEvidence(scenario, fault);
        scenario.Check.Require(fault.KilledExternally, "child was terminated externally after the completion record");

        var txnId = fault.Marker?.TxnId ?? "";
        var records = JournalTail(scenario.Check, storeRoot, "synthetic.alpha");
        scenario.Check.Require(CountEvent(storeRoot, "synthetic.alpha", "completed", txnId) == 1,
            "completion record exists before cleanup", CountEvent(storeRoot, "synthetic.alpha", "completed", txnId).ToString(CultureInfo.InvariantCulture));
        scenario.Check.Require(StagingFileCount(storeRoot, "synthetic.alpha") >= 1,
            "leftover staging artifacts present at the kill",
            StagingFileCount(storeRoot, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));

        var afterKill = VerifyAuthoritative(scenario.Check, storeRoot, "synthetic.alpha", 2, "1.1.0", "after-kill");
        var pointerSha = afterKill?.PointerFileSha256 ?? "";

        var (rec1Run, rec1) = Recover(scenario, "recovery-1", storeRoot, "synthetic.alpha");
        scenario.Check.Require(rec1Run.ExitCode == 0, "recovery child exit 0", "exit=" + rec1Run.ExitCode);
        if (rec1 is not null)
        {
            scenario.Check.Require(rec1.Outcome == "noop", "completed transaction needs no recovery", rec1.Outcome);
            scenario.Check.Require(rec1.AuthoritativeGeneration == 2 && rec1.AuthoritativeVersion == "1.1.0",
                "committed generation remains authoritative", $"{rec1.AuthoritativeVersion} gen {rec1.AuthoritativeGeneration}");
            scenario.Check.Require(rec1.PointerFileSha256 == pointerSha, "pointer bytes unchanged", rec1.PointerFileSha256);
            scenario.Check.Require(rec1.StagingCleaned.Count >= 1, "leftover staging cleaned", string.Join(",", rec1.StagingCleaned));
            scenario.Check.Require(rec1.CommitsCreated == 0, "recovery created no commit", rec1.CommitsCreated.ToString(CultureInfo.InvariantCulture));
            scenario.Check.Evidence["recovery1"] = rec1;
        }

        var (_, rec2) = Recover(scenario, "recovery-2", storeRoot, "synthetic.alpha");
        scenario.Check.Require(rec2?.Outcome == "noop", "second recovery is also a no-op", rec2?.Outcome ?? "missing");
        scenario.Check.Require(CountEvent(storeRoot, "synthetic.alpha", "intent", txnId) == 1, "no extra intent record for the completed transaction",
            CountEvent(storeRoot, "synthetic.alpha", "intent", txnId).ToString(CultureInfo.InvariantCulture));
        RequireJournalConsistency(scenario.Check, storeRoot, "synthetic.alpha", "final");

        scenario.Check.Complete(
            $"killed pid {fault.Pid} exit {fault.ExitCode} after completion; alpha 1.1.0 gen2 authoritative; " +
            $"recovery was a no-op and only cleaned staging; pointer {pointerSha}");
        WriteScenarioManifest(scenario);
        return scenario.Check;
    }

    private CheckResult C9_HealthFailure()
    {
        var scenario = new Scenario(
            _ctx, "C9", "Trial health failure leaves the official pointer byte-identical",
            "C9-health-failure");
        var storeRoot = EnsureBaseline(scenario.StoreRoot);
        var baseline = new PluginStore(storeRoot).ReadAuthoritative("synthetic.alpha");
        scenario.Check.Hashes["baseline.pointerFile"] = baseline.PointerFileSha256;

        var (run, report) = Update(
            scenario, "update-alpha", storeRoot, "synthetic.alpha", "1.1.0",
            "--payload", "alpha-1.1.0",
            "--routes", "/synthetic/alpha/patients,/synthetic/alpha/reports",
            "--health-fail");

        scenario.Check.Require(run.ExitCode == 12, "child exit code 12 (health failed, aborted)", "exit=" + run.ExitCode);
        scenario.Check.Require(report?.Outcome == "aborted-health", "update outcome aborted-health", report?.Outcome ?? "missing");
        if (report is not null)
        {
            scenario.Check.Require(report.Trial?.Healthy == false, "trial reported unhealthy", report.Trial?.HealthDetail ?? "missing");
            scenario.Check.Require(report.Trial?.Denials.Count == 5, "five capability denials still recorded",
                (report.Trial?.Denials.Count ?? 0).ToString(CultureInfo.InvariantCulture));
            scenario.Check.Evidence["trial"] = report.Trial;
        }

        var authoritative = VerifyAuthoritative(scenario.Check, storeRoot, "synthetic.alpha", 1, "1.0.0", "after-abort");
        scenario.Check.Require(authoritative is not null && authoritative.PointerFileSha256 == baseline.PointerFileSha256,
            "official pointer byte-identical after failed health", authoritative?.PointerFileSha256 ?? "unreadable");
        scenario.Check.Require(SnapshotCount(storeRoot, "synthetic.alpha") == 1, "no candidate snapshot promoted",
            SnapshotCount(storeRoot, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));
        scenario.Check.Require(StagingFileCount(storeRoot, "synthetic.alpha") == 0, "staging cleaned by rollback",
            StagingFileCount(storeRoot, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));

        var records = JournalTail(scenario.Check, storeRoot, "synthetic.alpha");
        var txnId = report?.TxnId ?? "";
        scenario.Check.Require(records.Any(r => r.Event == "trial-failed" && r.TxnId == txnId), "trial-failed recorded");
        scenario.Check.Require(records.Any(r => r.Event == "aborted" && r.TxnId == txnId), "aborted recorded");
        var state = ReadState(storeRoot, "synthetic.alpha");
        scenario.Check.Require(state?.LastOutcome == "aborted-health", "state records the aborted outcome", state?.LastOutcome ?? "missing");
        RequireJournalConsistency(scenario.Check, storeRoot, "synthetic.alpha", "final");

        scenario.Check.Complete(
            $"forced unhealthy trial: exit {run.ExitCode}; alpha stayed 1.0.0 gen1; pointer bytes unchanged " +
            $"({baseline.PointerFileSha256}); rollback left no staging");
        WriteScenarioManifest(scenario);
        return scenario.Check;
    }

    private CheckResult C10_CorruptSnapshot()
    {
        var scenario = new Scenario(
            _ctx, "C10", "Corrupted authoritative snapshot -> Disabled on recovery, no silent fallback",
            "C10-corrupt-snapshot");
        var storeRoot = EnsureBaseline(scenario.StoreRoot);

        var (commitRun, commitReport) = Update(
            scenario, "commit-alpha", storeRoot, "synthetic.alpha", "1.1.0",
            "--payload", "alpha-1.1.0",
            "--routes", "/synthetic/alpha/patients,/synthetic/alpha/reports");
        scenario.Check.Require(commitRun.ExitCode == 0, "setup commit succeeded", "exit=" + commitRun.ExitCode);

        var layout = new StoreLayout(storeRoot);
        var snapshotPath = layout.SnapshotPath("synthetic.alpha", 2);
        var pointerPath = layout.PointerPath("synthetic.alpha");
        scenario.Check.Require(File.Exists(snapshotPath), "setup snapshot exists", snapshotPath);
        scenario.Check.Hash("beforeTamper.pointer", pointerPath);
        scenario.Check.Hash("beforeTamper.snapshot", snapshotPath);
        var pointerShaBefore = Hashing.Sha256File(pointerPath);

        var snapshot = JsonDefaults.Deserialize<SnapshotRecord>(File.ReadAllText(snapshotPath));
        snapshot.Payload = "TAMPERED-SNAPSHOT-PAYLOAD";
        File.WriteAllText(snapshotPath, JsonDefaults.Serialize(snapshot));
        scenario.Check.Hash("afterTamper.snapshot", snapshotPath);
        scenario.Check.Evidence["tamper"] = "mutated snapshot payload without updating contentHash";

        var (recRun, rec) = Recover(scenario, "recovery-1", storeRoot, "synthetic.alpha");
        scenario.Check.Require(recRun.ExitCode == 0, "recovery child exit 0", "exit=" + recRun.ExitCode);
        if (rec is not null)
        {
            scenario.Check.Require(rec.Outcome == "quarantined", "recovery quarantines the plugin", rec.Outcome);
            scenario.Check.Require(rec.Reason == "SNAPSHOT_FILE_HASH_MISMATCH", "quarantine reason is the snapshot hash mismatch", rec.Reason);
            scenario.Check.Require(rec.Disabled, "plugin marked disabled");
            scenario.Check.Require(rec.State == "Disabled", "state file says Disabled", rec.State);
            scenario.Check.Require(rec.PointerFileSha256 == pointerShaBefore, "pointer left byte-identical", rec.PointerFileSha256);
            scenario.Check.Require(rec.BackupAvailable, "verified backup pointer exists");
            scenario.Check.Require(!rec.BackupUsed, "backup was NOT used automatically (no silent fallback)");
            scenario.Check.Require(rec.VisibleRoutes.Count == 0, "no routes visible while disabled", string.Join(",", rec.VisibleRoutes));
            scenario.Check.Require(rec.CommitsCreated == 0, "no commit created", rec.CommitsCreated.ToString(CultureInfo.InvariantCulture));
            scenario.Check.Evidence["recovery1"] = rec;
        }

        var state = ReadState(storeRoot, "synthetic.alpha");
        scenario.Check.Require(state?.State == "Disabled", "state.json records Disabled", state?.State ?? "missing");
        scenario.Check.Require(state?.Reason == "SNAPSHOT_FILE_HASH_MISMATCH", "state reason recorded", state?.Reason ?? "missing");

        var (_, rec2) = Recover(scenario, "recovery-2", storeRoot, "synthetic.alpha");
        scenario.Check.Require(rec2?.Outcome == "quarantined-noop", "second recovery keeps quarantine", rec2?.Outcome ?? "missing");
        scenario.Check.Require(rec2?.PointerFileSha256 == pointerShaBefore, "second recovery leaves pointer unchanged",
            rec2?.PointerFileSha256 ?? "missing");

        var (rejectedRun, rejectedReport) = Update(
            scenario, "update-after-quarantine", storeRoot, "synthetic.alpha", "1.3.0",
            "--payload", "alpha-1.3.0", "--routes", "/synthetic/alpha/patients");
        scenario.Check.Require(rejectedRun.ExitCode == 33, "update after quarantine refused with exit 33", "exit=" + rejectedRun.ExitCode);
        scenario.Check.Require(rejectedReport?.Outcome == "quarantined", "update outcome quarantined", rejectedReport?.Outcome ?? "missing");
        scenario.Check.Require(SnapshotCount(storeRoot, "synthetic.alpha") == 2, "no new snapshot was created",
            SnapshotCount(storeRoot, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));
        scenario.Check.Hash("final.pointer", pointerPath);

        scenario.Check.Complete(
            $"tampered gen2 snapshot -> recovery disabled the plugin ({rec?.Reason}); pointer " +
            $"{pointerShaBefore} untouched; backup present but unused; update refused (exit 33)");
        WriteScenarioManifest(scenario);
        return scenario.Check;
    }

    private CheckResult C11_CorruptPointer()
    {
        var scenario = new Scenario(
            _ctx, "C11", "Corrupted authoritative pointer (hash mismatch / malformed) -> Disabled",
            "C11-corrupt-pointer");

        var pointerHashStore = NewStore(scenario, "case-hash-mismatch");
        var commitA = Update(
            scenario, "commit-hash", pointerHashStore, "synthetic.alpha", "1.1.0",
            "--payload", "alpha-1.1.0", "--routes", "/synthetic/alpha/patients,/synthetic/alpha/reports");
        scenario.Check.Require(commitA.Run.ExitCode == 0, "hash-mismatch case: setup commit succeeded", "exit=" + commitA.Run.ExitCode);
        var layoutA = new StoreLayout(pointerHashStore);
        var pointerA = layoutA.PointerPath("synthetic.alpha");
        scenario.Check.Hash("caseHash.beforeTamper.pointer", pointerA);

        var parsedA = JsonDefaults.Deserialize<PointerRecord>(File.ReadAllText(pointerA));
        parsedA.Generation = 99;
        File.WriteAllText(pointerA, JsonDefaults.Serialize(parsedA));
        var pointerShaA = Hashing.Sha256File(pointerA);
        scenario.Check.Hash("caseHash.afterTamper.pointer", pointerA);

        var (runA, recA) = Recover(scenario, "recovery-hash", pointerHashStore, "synthetic.alpha");
        scenario.Check.Require(runA.ExitCode == 0, "hash-mismatch recovery exit 0", "exit=" + runA.ExitCode);
        if (recA is not null)
        {
            scenario.Check.Require(recA.Outcome == "quarantined", "hash-mismatch pointer quarantined", recA.Outcome);
            scenario.Check.Require(recA.Reason == "POINTER_HASH_MISMATCH", "reason POINTER_HASH_MISMATCH", recA.Reason);
            scenario.Check.Require(recA.Disabled && recA.State == "Disabled", "plugin disabled by state file", recA.State);
            scenario.Check.Require(recA.PointerFileSha256 == pointerShaA, "tampered pointer bytes left untouched by recovery", recA.PointerFileSha256);
            scenario.Check.Require(Hashing.Sha256File(pointerA) == pointerShaA, "pointer file hash still unchanged after recovery");
            scenario.Check.Require(recA.BackupAvailable && !recA.BackupUsed, "backup present but not used");
            scenario.Check.Evidence["hashMismatch"] = recA;
        }

        var malformedStore = NewStore(scenario, "case-malformed");
        var commitB = Update(
            scenario, "commit-malformed", malformedStore, "synthetic.alpha", "1.1.0",
            "--payload", "alpha-1.1.0", "--routes", "/synthetic/alpha/patients,/synthetic/alpha/reports");
        scenario.Check.Require(commitB.Run.ExitCode == 0, "malformed case: setup commit succeeded", "exit=" + commitB.Run.ExitCode);
        var layoutB = new StoreLayout(malformedStore);
        var pointerB = layoutB.PointerPath("synthetic.alpha");
        File.WriteAllText(pointerB, "{ \"schema\": 1, \"pluginId\": \"synthetic.alpha\", ");
        var malformedSha = Hashing.Sha256File(pointerB);

        var (runB, recB) = Recover(scenario, "recovery-malformed", malformedStore, "synthetic.alpha");
        scenario.Check.Require(runB.ExitCode == 0, "malformed-pointer recovery exit 0", "exit=" + runB.ExitCode);
        if (recB is not null)
        {
            scenario.Check.Require(recB.Outcome == "quarantined", "malformed pointer quarantined", recB.Outcome);
            scenario.Check.Require(recB.Reason == "POINTER_MALFORMED", "reason POINTER_MALFORMED", recB.Reason);
            scenario.Check.Require(recB.Disabled, "plugin disabled");
            scenario.Check.Require(recB.PointerFileSha256 == malformedSha, "malformed pointer bytes left untouched", recB.PointerFileSha256);
            scenario.Check.Require(recB.BackupAvailable && !recB.BackupUsed, "backup present but not used");
            scenario.Check.Evidence["malformed"] = recB;
        }

        var (_, recB2) = Recover(scenario, "recovery-malformed-2", malformedStore, "synthetic.alpha");
        scenario.Check.Require(recB2?.Outcome == "quarantined-noop", "second recovery keeps quarantine", recB2?.Outcome ?? "missing");

        scenario.Check.AuthoritativeVersion = "synthetic.alpha=UNVERIFIED (Disabled via pointer corruption)";
        scenario.Check.Complete(
            "pointer hash mismatch -> Disabled/POINTER_HASH_MISMATCH; malformed pointer -> Disabled/POINTER_MALFORMED; " +
            "no backup fallback; pointer bytes untouched by recovery");
        WriteScenarioManifest(scenario);
        return scenario.Check;
    }

    private CheckResult C12_SamePluginConcurrency()
    {
        var scenario = new Scenario(
            _ctx, "C12", "Two processes update the same plugin: one commits, the loser is busy",
            "C12-same-plugin-race");
        var storeRoot = EnsureBaseline(scenario.StoreRoot);
        var notifyPath = scenario.File("lock-held.json");

        var firstArgs = new List<string>
        {
            "update", "--store", storeRoot, "--plugin", "synthetic.alpha", "--version", "1.1.0",
            "--payload", "alpha-1.1.0", "--routes", "/synthetic/alpha/patients",
            "--hold-lock-ms", "2000",
            "--notify-file", notifyPath,
            "--report", scenario.File("update-1.json"),
        };

        using var first = ChildProcess.Start(_ctx, firstArgs, scenario.File("update-1.console.log"));
        var signalled = WaitForFile(notifyPath, 30000, first);
        scenario.Check.Require(signalled, "first writer announced lock acquisition before the second starts", notifyPath);

        var (secondRun, secondReport) = Update(
            scenario, "update-2", storeRoot, "synthetic.alpha", "1.2.0",
            "--payload", "alpha-1.2.0",
            "--routes", "/synthetic/alpha/patients,/synthetic/alpha/second",
            "--lock-timeout-ms", "500");

        var firstExited = first.WaitForExit(60000);
        int firstExit;
        if (!firstExited)
        {
            firstExit = first.KillAndWait(15000);
            scenario.Check.Require(false, "first writer did not finish in time", "killed with exit " + firstExit);
        }
        else
        {
            firstExit = first.ExitCode;
        }

        scenario.Check.Pids.Insert(0, first.Pid);
        scenario.Check.ExitCodes.Insert(0, firstExit);
        scenario.Check.Evidence["firstWriterPid"] = first.Pid;
        scenario.Check.Evidence["firstWriterExitCode"] = firstExit;
        scenario.Check.Evidence["secondWriterPid"] = secondRun.Pid;
        scenario.Check.Evidence["secondWriterExitCode"] = secondRun.ExitCode;
        Log($"same-plugin race: first pid={first.Pid} exit={firstExit}; second pid={secondRun.Pid} exit={secondRun.ExitCode}");

        var firstReport = ReadReport<UpdateReport>(scenario.File("update-1.json"));
        scenario.Check.Require(firstExit == 0, "first writer committed", "exit=" + firstExit);
        scenario.Check.Require(firstReport?.Outcome == "committed", "first writer outcome committed", firstReport?.Outcome ?? "missing");

        scenario.Check.Require(secondRun.ExitCode == 21, "second writer exit code 21 (lock busy)", "exit=" + secondRun.ExitCode);
        scenario.Check.Require(secondReport?.Outcome == "lock-busy", "second writer outcome lock-busy", secondReport?.Outcome ?? "missing");
        scenario.Check.Require(secondReport?.Lock?.Acquired == false, "second writer did not acquire the lock");
        scenario.Check.Require(
            secondReport?.Lock?.Failure == "mutex-wait-timeout" ||
            secondReport?.Lock?.Failure == "lockfile-sharing-violation",
            "second writer recorded an OS lock failure", secondReport?.Lock?.Failure ?? "missing");
        scenario.Check.Evidence["secondWriterLock"] = secondReport?.Lock;

        var authoritative = VerifyAuthoritative(scenario.Check, storeRoot, "synthetic.alpha", 2, "1.1.0", "after-race");
        scenario.Check.Require(authoritative is not null, "single authoritative pointer after the race");
        scenario.Check.Require(SnapshotCount(storeRoot, "synthetic.alpha") == 2, "only the winner's generation exists",
            SnapshotCount(storeRoot, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));
        var raceTxnId = firstReport?.TxnId ?? "";
        scenario.Check.Require(!string.IsNullOrEmpty(raceTxnId), "first writer reported a transaction id", raceTxnId);
        scenario.Check.Require(CountEvent(storeRoot, "synthetic.alpha", "intent", raceTxnId) == 1, "exactly one intent record for the race transaction",
            CountEvent(storeRoot, "synthetic.alpha", "intent", raceTxnId).ToString(CultureInfo.InvariantCulture));
        scenario.Check.Require(CountEvent(storeRoot, "synthetic.alpha", "completed", raceTxnId) == 1, "exactly one completion record for the race transaction",
            CountEvent(storeRoot, "synthetic.alpha", "completed", raceTxnId).ToString(CultureInfo.InvariantCulture));
        scenario.Check.Require(
            !File.Exists(new StoreLayout(storeRoot).SnapshotPath("synthetic.alpha", 3)),
            "winner's 1.2.0 candidate was never committed",
            "gen-0003 exists");

        var eventsPath = new StoreLayout(storeRoot).EventsPath;
        var events = File.Exists(eventsPath) ? File.ReadAllText(eventsPath) : "";
        scenario.Check.Require(events.Contains("lock-busy", StringComparison.Ordinal),
            "coordination log records the lock-busy outcome", eventsPath);
        scenario.Check.Evidence["eventsTail"] = events.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(4).ToList();

        RequireJournalConsistency(scenario.Check, storeRoot, "synthetic.alpha", "final");
        scenario.Check.Complete(
            $"first pid {first.Pid} exit {firstExit} committed alpha 1.1.0 gen2; second pid {secondRun.Pid} exit " +
            $"{secondRun.ExitCode} lock-busy ({secondReport?.Lock?.Failure}); single pointer {authoritative?.PointerFileSha256}");
        WriteScenarioManifest(scenario);
        return scenario.Check;
    }

    private CheckResult C13_ReverseDependency()
    {
        var scenario = new Scenario(
            _ctx, "C13", "Reverse dependency revalidation blocks or allows the A upgrade per policy",
            "C13-reverse-dependency");

        // (a) Incompatible dependent: alpha 2.0.0 must be blocked because beta 1.0.0 accepts only alpha major 1.
        var storeA = NewStore(scenario, "incompatible");
        var blocked = Update(
            scenario, "blocked-alpha-2.0.0", storeA, "synthetic.alpha", "2.0.0",
            "--payload", "alpha-2.0.0",
            "--routes", "/synthetic/alpha/patients,/synthetic/alpha/v2");
        scenario.Check.Require(blocked.Run.ExitCode == 31, "(a) incompatible upgrade exit 31", "exit=" + blocked.Run.ExitCode);
        scenario.Check.Require(blocked.Report?.Outcome == "commit-blocked", "(a) outcome commit-blocked", blocked.Report?.Outcome ?? "missing");
        scenario.Check.Require(blocked.Report?.Reason == "DEPENDENT_INCOMPATIBLE", "(a) reason DEPENDENT_INCOMPATIBLE", blocked.Report?.Reason ?? "missing");
        scenario.Check.Require(
            blocked.Report?.DependencyValidation?.ReverseDependents.Count == 1 &&
            blocked.Report.DependencyValidation.ReverseDependents[0].PluginId == "synthetic.beta" &&
            !blocked.Report.DependencyValidation.ReverseDependents[0].Compatible,
            "(a) beta revalidation reported incompatible",
            JsonDefaults.Serialize(blocked.Report?.DependencyValidation?.ReverseDependents, indented: false));
        VerifyAuthoritative(scenario.Check, storeA, "synthetic.alpha", 1, "1.0.0", "(a)-alpha");
        VerifyAuthoritative(scenario.Check, storeA, "synthetic.beta", 1, "1.0.0", "(a)-beta");
        scenario.Check.Require(SnapshotCount(storeA, "synthetic.alpha") == 1, "(a) no candidate snapshot promoted",
            SnapshotCount(storeA, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));
        scenario.Check.Require(StagingFileCount(storeA, "synthetic.alpha") == 0, "(a) staging cleaned after block",
            StagingFileCount(storeA, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));
        var blockedRecords = JournalTail(scenario.Check, storeA, "synthetic.alpha");
        scenario.Check.Require(blockedRecords.Any(r => r.Event == "commit-blocked" && r.Reason == "DEPENDENT_INCOMPATIBLE"),
            "(a) journal records the dependency block");
        RequireJournalConsistency(scenario.Check, storeA, "synthetic.alpha", "(a)-journal");
        scenario.Check.Evidence["incompatibleBlock"] = blocked.Report?.DependencyValidation;

        // (b) Healthy dependent but compatible candidate: beta 1.0.0 payload contains DEPENDENT_UNHEALTHY.
        var storeB = NewStore(scenario, "dependent-unhealthy", betaPayload: "beta-baseline-DEPENDENT_UNHEALTHY");
        var unhealthy = Update(
            scenario, "blocked-alpha-1.1.0", storeB, "synthetic.alpha", "1.1.0",
            "--payload", "alpha-1.1.0",
            "--routes", "/synthetic/alpha/patients,/synthetic/alpha/reports");
        scenario.Check.Require(unhealthy.Run.ExitCode == 31, "(b) dependent health failure exit 31", "exit=" + unhealthy.Run.ExitCode);
        scenario.Check.Require(unhealthy.Report?.Reason == "DEPENDENT_UNHEALTHY", "(b) reason DEPENDENT_UNHEALTHY", unhealthy.Report?.Reason ?? "missing");
        scenario.Check.Require(
            unhealthy.Report?.DependencyValidation?.ReverseDependents.FirstOrDefault()?.Healthy == false,
            "(b) revalidation reports the dependent unhealthy",
            JsonDefaults.Serialize(unhealthy.Report?.DependencyValidation?.ReverseDependents, indented: false));
        VerifyAuthoritative(scenario.Check, storeB, "synthetic.alpha", 1, "1.0.0", "(b)-alpha");
        scenario.Check.Evidence["dependentUnhealthy"] = unhealthy.Report?.DependencyValidation;

        // (c) Sequential policy resolution: upgrade beta first (accepts alpha 1.x and 2.x), then alpha 2.0.0 commits.
        var allowBeta = Update(
            scenario, "beta-2.0.0", storeA, "synthetic.beta", "2.0.0",
            "--payload", "beta-2.0.0",
            "--routes", "/synthetic/beta/orders,/synthetic/beta/lab",
            "--dep", "synthetic.alpha:1,2:1.0.0");
        scenario.Check.Require(allowBeta.Run.ExitCode == 0, "(c) beta 2.0.0 committed", "exit=" + allowBeta.Run.ExitCode);
        var allowAlpha = Update(
            scenario, "alpha-2.0.0-after-beta", storeA, "synthetic.alpha", "2.0.0",
            "--payload", "alpha-2.0.0",
            "--routes", "/synthetic/alpha/patients,/synthetic/alpha/v2");
        scenario.Check.Require(allowAlpha.Run.ExitCode == 0, "(c) alpha 2.0.0 committed after beta upgrade", "exit=" + allowAlpha.Run.ExitCode);

        var alphaAuth = VerifyAuthoritative(scenario.Check, storeA, "synthetic.alpha", 2, "2.0.0", "(c)-alpha");
        var betaAuth = VerifyAuthoritative(scenario.Check, storeA, "synthetic.beta", 2, "2.0.0", "(c)-beta");
        scenario.Check.AuthoritativeVersion =
            $"synthetic.alpha={alphaAuth?.Pointer.Version} gen {alphaAuth?.Pointer.Generation}; " +
            $"synthetic.beta={betaAuth?.Pointer.Version} gen {betaAuth?.Pointer.Generation}";
        scenario.Check.Evidence["finalGenerations"] = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["synthetic.alpha"] = new { version = alphaAuth?.Pointer.Version, generation = alphaAuth?.Pointer.Generation },
            ["synthetic.beta"] = new { version = betaAuth?.Pointer.Version, generation = betaAuth?.Pointer.Generation },
        };

        var graph = DependencyGraph.Load(new StoreLayout(storeA));
        var graphIssues = graph.CheckAllSatisfied().Concat(graph.LoadIssues).ToList();
        scenario.Check.Require(graphIssues.Count == 0, "(c) committed dependency graph is satisfied",
            string.Join(" | ", graphIssues));
        RequireJournalConsistency(scenario.Check, storeA, "synthetic.alpha", "(c)-alpha-journal");
        RequireJournalConsistency(scenario.Check, storeA, "synthetic.beta", "(c)-beta-journal");

        scenario.Check.Complete(
            "(a) alpha 2.0.0 blocked (beta incompatible, stayed 1.0.0 gen1); (b) alpha 1.1.0 blocked " +
            "(dependent health failed); (c) after beta 2.0.0 commit, alpha 2.0.0 committed: " +
            scenario.Check.AuthoritativeVersion);
        WriteScenarioManifest(scenario);
        return scenario.Check;
    }

    private CheckResult C14_CrossPluginConcurrency()
    {
        var scenario = new Scenario(
            _ctx, "C14", "Concurrent upgrades of dependent plugins leave a consistent graph",
            "C14-cross-plugin-race");
        var storeRoot = EnsureBaseline(scenario.StoreRoot);
        var barrier = scenario.File("go.barrier");
        if (File.Exists(barrier))
        {
            File.Delete(barrier);
        }

        var alphaArgs = new List<string>
        {
            "update", "--store", storeRoot, "--plugin", "synthetic.alpha", "--version", "2.0.0",
            "--payload", "alpha-2.0.0", "--routes", "/synthetic/alpha/patients,/synthetic/alpha/v2",
            "--start-file", barrier,
            "--report", scenario.File("update-alpha.json"),
        };
        var betaArgs = new List<string>
        {
            "update", "--store", storeRoot, "--plugin", "synthetic.beta", "--version", "2.0.0",
            "--payload", "beta-2.0.0", "--routes", "/synthetic/beta/orders,/synthetic/beta/lab",
            "--dep", "synthetic.alpha:1,2:1.0.0",
            "--start-file", barrier,
            "--report", scenario.File("update-beta.json"),
        };

        using var alphaChild = ChildProcess.Start(_ctx, alphaArgs, scenario.File("update-alpha.console.log"));
        using var betaChild = ChildProcess.Start(_ctx, betaArgs, scenario.File("update-beta.console.log"));
        Thread.Sleep(500);
        File.WriteAllText(barrier, Clock.NowUtc());
        Log($"cross-plugin race released: alpha pid={alphaChild.Pid}, beta pid={betaChild.Pid}");

        int ExitOf(ChildProcess child, string label)
        {
            if (!child.WaitForExit(90000))
            {
                var killed = child.KillAndWait(15000);
                scenario.Check.Require(false, $"{label} child timed out and was killed", "exit=" + killed);
                return killed;
            }

            return child.ExitCode;
        }

        var alphaExit = ExitOf(alphaChild, "alpha");
        var betaExit = ExitOf(betaChild, "beta");
        scenario.Check.Pids.Add(alphaChild.Pid);
        scenario.Check.Pids.Add(betaChild.Pid);
        scenario.Check.ExitCodes.Add(alphaExit);
        scenario.Check.ExitCodes.Add(betaExit);
        scenario.Check.Evidence["alphaPid"] = alphaChild.Pid;
        scenario.Check.Evidence["alphaExitCode"] = alphaExit;
        scenario.Check.Evidence["betaPid"] = betaChild.Pid;
        scenario.Check.Evidence["betaExitCode"] = betaExit;

        var alphaReport = ReadReport<UpdateReport>(scenario.File("update-alpha.json"));
        var betaReport = ReadReport<UpdateReport>(scenario.File("update-beta.json"));
        scenario.Check.Evidence["alphaOutcome"] = alphaReport?.Outcome ?? "missing";
        scenario.Check.Evidence["betaOutcome"] = betaReport?.Outcome ?? "missing";

        scenario.Check.Require(betaReport?.Outcome == "committed", "beta 2.0.0 committed", betaReport?.Outcome ?? "missing");
        scenario.Check.Require(
            alphaReport?.Outcome is "committed" or "commit-blocked",
            "alpha either committed or was explicitly blocked by reverse-dependency policy",
            alphaReport?.Outcome ?? "missing");

        var graphBefore = DependencyGraph.Load(new StoreLayout(storeRoot));
        var issuesBefore = graphBefore.CheckAllSatisfied().Concat(graphBefore.LoadIssues).ToList();
        scenario.Check.Require(issuesBefore.Count == 0, "graph is consistent immediately after both processes",
            string.Join(" | ", issuesBefore));

        var alphaAfter = VerifyReadable(scenario.Check, storeRoot, "synthetic.alpha", "race-alpha");
        var betaAfter = VerifyReadable(scenario.Check, storeRoot, "synthetic.beta", "race-beta");
        scenario.Check.Require(betaAfter?.Pointer.Version == "2.0.0", "beta authoritative 2.0.0", betaAfter?.Pointer.Version ?? "missing");

        if (alphaAfter?.Pointer.Version != "2.0.0")
        {
            scenario.Check.Require(alphaReport?.Outcome == "commit-blocked",
                "alpha not committed only because it was explicitly blocked", alphaReport?.Outcome ?? "missing");
            var retry = Update(
                scenario, "alpha-retry", storeRoot, "synthetic.alpha", "2.0.0",
                "--payload", "alpha-2.0.0",
                "--routes", "/synthetic/alpha/patients,/synthetic/alpha/v2");
            scenario.Check.Require(retry.Run.ExitCode == 0, "retry of alpha 2.0.0 commits after beta upgrade",
                "exit=" + retry.Run.ExitCode);
            scenario.Check.Evidence["alphaRetryExitCode"] = retry.Run.ExitCode;
            alphaAfter = VerifyAuthoritative(scenario.Check, storeRoot, "synthetic.alpha", 2, "2.0.0", "after-retry");
        }
        else
        {
            VerifyAuthoritative(scenario.Check, storeRoot, "synthetic.alpha", 2, "2.0.0", "race-alpha-final");
        }

        betaAfter = VerifyReadable(scenario.Check, storeRoot, "synthetic.beta", "final-beta");
        scenario.Check.AuthoritativeVersion =
            $"synthetic.alpha={alphaAfter?.Pointer.Version} gen {alphaAfter?.Pointer.Generation}; " +
            $"synthetic.beta={betaAfter?.Pointer.Version} gen {betaAfter?.Pointer.Generation}";
        scenario.Check.Evidence["finalGenerations"] = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["synthetic.alpha"] = new { version = alphaAfter?.Pointer.Version, generation = alphaAfter?.Pointer.Generation },
            ["synthetic.beta"] = new { version = betaAfter?.Pointer.Version, generation = betaAfter?.Pointer.Generation },
        };

        var graphAfter = DependencyGraph.Load(new StoreLayout(storeRoot));
        var issuesAfter = graphAfter.CheckAllSatisfied().Concat(graphAfter.LoadIssues).ToList();
        scenario.Check.Require(issuesAfter.Count == 0, "final committed dependency graph is satisfied",
            string.Join(" | ", issuesAfter));
        scenario.Check.Evidence["graphIssues"] = issuesAfter;
        RequireJournalConsistency(scenario.Check, storeRoot, "synthetic.alpha", "final-alpha");
        RequireJournalConsistency(scenario.Check, storeRoot, "synthetic.beta", "final-beta");

        scenario.Check.Complete(
            $"alpha pid {alphaChild.Pid} exit {alphaExit} ({alphaReport?.Outcome}); beta pid {betaChild.Pid} exit " +
            $"{betaExit} ({betaReport?.Outcome}); final " + scenario.Check.AuthoritativeVersion +
            "; graph satisfied");
        WriteScenarioManifest(scenario);
        return scenario.Check;
    }

    private CheckResult C15_RecoveryWhileWriting()
    {
        var scenario = new Scenario(
            _ctx, "C15", "Recovery while a writer holds the lock is rejected as busy",
            "C15-recovery-busy");
        var storeRoot = EnsureBaseline(scenario.StoreRoot);
        var notifyPath = scenario.File("lock-held.json");

        var writerArgs = new List<string>
        {
            "update", "--store", storeRoot, "--plugin", "synthetic.alpha", "--version", "1.1.0",
            "--payload", "alpha-1.1.0", "--routes", "/synthetic/alpha/patients",
            "--hold-lock-ms", "2500",
            "--notify-file", notifyPath,
            "--report", scenario.File("update.json"),
        };

        using var writer = ChildProcess.Start(_ctx, writerArgs, scenario.File("update.console.log"));
        var signalled = WaitForFile(notifyPath, 30000, writer);
        scenario.Check.Require(signalled, "writer announced lock acquisition", notifyPath);

        var pointerPath = new StoreLayout(storeRoot).PointerPath("synthetic.alpha");
        var pointerShaBefore = File.Exists(pointerPath) ? Hashing.Sha256File(pointerPath) : "";
        var statePath = new StoreLayout(storeRoot).StatePath("synthetic.alpha");
        var stateShaBefore = File.Exists(statePath) ? Hashing.Sha256File(statePath) : "";
        var intentsBefore = CountEvent(storeRoot, "synthetic.alpha", "intent");

        var (busyRun, busyReport) = Recover(scenario, "recovery-busy", storeRoot, "synthetic.alpha", 400);
        scenario.Check.Require(busyRun.ExitCode == 22, "recovery exit 22 (busy)", "exit=" + busyRun.ExitCode);
        scenario.Check.Require(busyReport?.Outcome == "busy", "recovery outcome busy", busyReport?.Outcome ?? "missing");
        scenario.Check.Require(busyReport?.Reason == "RECOVERY_BUSY", "recovery reason RECOVERY_BUSY", busyReport?.Reason ?? "missing");
        scenario.Check.Require(busyReport?.Lock?.Acquired == false, "recovery never acquired the lock");
        scenario.Check.Require(busyReport?.Lock?.Failure == "mutex-wait-timeout" || busyReport?.Lock?.Failure == "lockfile-sharing-violation",
            "busy failure is an OS lock timeout", busyReport?.Lock?.Failure ?? "missing");
        scenario.Check.Require(Hashing.Sha256File(pointerPath) == pointerShaBefore,
            "pointer bytes unchanged while recovery was rejected", Hashing.Sha256File(pointerPath));
        scenario.Check.Require(File.Exists(statePath) && Hashing.Sha256File(statePath) == stateShaBefore,
            "state file unchanged while recovery was rejected");
        scenario.Check.Require(CountEvent(storeRoot, "synthetic.alpha", "intent") == intentsBefore,
            "journal intent count unchanged while recovery was rejected",
            CountEvent(storeRoot, "synthetic.alpha", "intent").ToString(CultureInfo.InvariantCulture));
        scenario.Check.Evidence["busyRecovery"] = busyReport;

        var writerExited = writer.WaitForExit(60000);
        int writerExit;
        if (!writerExited)
        {
            writerExit = writer.KillAndWait(15000);
            scenario.Check.Require(false, "writer did not finish in time", "exit=" + writerExit);
        }
        else
        {
            writerExit = writer.ExitCode;
        }

        scenario.Check.Pids.Insert(0, writer.Pid);
        scenario.Check.ExitCodes.Insert(0, writerExit);
        scenario.Check.Evidence["writerPid"] = writer.Pid;
        scenario.Check.Evidence["writerExitCode"] = writerExit;
        scenario.Check.Require(writerExit == 0, "writer committed after the rejected recovery", "exit=" + writerExit);

        var (afterRun, afterReport) = Recover(scenario, "recovery-after", storeRoot, "synthetic.alpha");
        scenario.Check.Require(afterRun.ExitCode == 0, "recovery after writer exit succeeds", "exit=" + afterRun.ExitCode);
        scenario.Check.Require(afterReport?.Outcome == "noop", "post-writer recovery is a no-op", afterReport?.Outcome ?? "missing");
        VerifyAuthoritative(scenario.Check, storeRoot, "synthetic.alpha", 2, "1.1.0", "after-writer");
        RequireJournalConsistency(scenario.Check, storeRoot, "synthetic.alpha", "final");

        scenario.Check.Complete(
            $"writer pid {writer.Pid} held the lock; recovery pid {busyRun.Pid} exit {busyRun.ExitCode} " +
            $"({busyReport?.Lock?.Failure}) left pointer {pointerShaBefore} untouched; after writer exit {writerExit} " +
            "recovery was a no-op at gen2");
        WriteScenarioManifest(scenario);
        return scenario.Check;
    }

    private CheckResult C16_IdempotentRecovery()
    {
        var scenario = new Scenario(
            _ctx, "C16", "Repeated recovery is idempotent and never creates a second commit",
            "C16-idempotent-recovery");
        var storeRoot = EnsureBaseline(scenario.StoreRoot);

        var (commitRun, commitReport) = Update(
            scenario, "commit-alpha", storeRoot, "synthetic.alpha", "1.1.0",
            "--payload", "alpha-1.1.0",
            "--routes", "/synthetic/alpha/patients,/synthetic/alpha/reports");
        scenario.Check.Require(commitRun.ExitCode == 0, "setup commit exit 0", "exit=" + commitRun.ExitCode);

        var layout = new StoreLayout(storeRoot);
        var pointerPath = layout.PointerPath("synthetic.alpha");
        var intentCount = CountEvent(storeRoot, "synthetic.alpha", "intent");
        var completedCount = CountEvent(storeRoot, "synthetic.alpha", "completed");
        var snapshotCount = SnapshotCount(storeRoot, "synthetic.alpha");

        var outcomes = new List<string>();
        string? baselinePointerSha = null;
        for (var i = 1; i <= 3; i++)
        {
            var (run, report) = Recover(scenario, $"recovery-{i}", storeRoot, "synthetic.alpha");
            scenario.Check.Require(run.ExitCode == 0, $"recovery #{i} exit 0", "exit=" + run.ExitCode);
            outcomes.Add(report?.Outcome ?? "missing");
            scenario.Check.Require(report?.Outcome == "noop", $"recovery #{i} is a no-op", report?.Outcome ?? "missing");
            scenario.Check.Require(report?.CommitsCreated == 0, $"recovery #{i} creates no commit",
                report?.CommitsCreated.ToString(CultureInfo.InvariantCulture) ?? "missing");

            // The recovery report records the pointer hash it verified at the start and the hash
            // of the pointer that is still authoritative at the end. If recovery rewrote the
            // pointer, these differ. This is a stronger check than comparing against a hash read
            // in the harness immediately after the child process exited.
            var verifyAction = report?.Actions.FirstOrDefault(a =>
                a.StartsWith("verify:pointer sha256=", StringComparison.Ordinal));
            var verifiedSha = verifyAction is null ? null : verifyAction["verify:pointer sha256=".Length..];
            scenario.Check.Require(verifiedSha is not null && report!.PointerFileSha256 == verifiedSha,
                $"recovery #{i} did not rewrite the pointer",
                $"verified={verifiedSha ?? "missing"}, final={report?.PointerFileSha256 ?? "missing"}");
            scenario.Check.Require(!(report?.Actions.Any(a => a.StartsWith("pointer:", StringComparison.Ordinal)) ?? false),
                $"recovery #{i} performed no pointer write",
                string.Join(",", report?.Actions ?? []));

            baselinePointerSha ??= report?.PointerFileSha256;
            scenario.Check.Require(report?.PointerFileSha256 == baselinePointerSha,
                $"recovery #{i} keeps the same pointer bytes as recovery #1",
                report?.PointerFileSha256 ?? "missing");
            scenario.Check.Evidence[$"recovery{i}"] = report;
        }

        scenario.Check.Hashes["beforeRecovery.pointer"] = baselinePointerSha ?? "";

        var final = VerifyAuthoritative(scenario.Check, storeRoot, "synthetic.alpha", 2, "1.1.0", "final");
        scenario.Check.Require(final?.PointerFileSha256 == baselinePointerSha, "final pointer equals pre-recovery pointer",
            final?.PointerFileSha256 ?? "missing");        scenario.Check.Require(CountEvent(storeRoot, "synthetic.alpha", "intent") == intentCount,
            "intent count unchanged (no second commit)",
            CountEvent(storeRoot, "synthetic.alpha", "intent").ToString(CultureInfo.InvariantCulture));
        scenario.Check.Require(CountEvent(storeRoot, "synthetic.alpha", "completed") == completedCount,
            "completion count unchanged", CountEvent(storeRoot, "synthetic.alpha", "completed").ToString(CultureInfo.InvariantCulture));
        scenario.Check.Require(SnapshotCount(storeRoot, "synthetic.alpha") == snapshotCount,
            "snapshot count unchanged", SnapshotCount(storeRoot, "synthetic.alpha").ToString(CultureInfo.InvariantCulture));
        scenario.Check.Require(CountEvent(storeRoot, "synthetic.alpha", "pointer-replaced") == 1,
            "exactly one pointer replace in the journal",
            CountEvent(storeRoot, "synthetic.alpha", "pointer-replaced").ToString(CultureInfo.InvariantCulture));
        scenario.Check.Evidence["recoveryOutcomes"] = outcomes;
        scenario.Check.Evidence["intentCount"] = intentCount;
        scenario.Check.Evidence["completedCount"] = completedCount;
        RequireJournalConsistency(scenario.Check, storeRoot, "synthetic.alpha", "final");

        scenario.Check.Complete(
            $"three recoveries returned [{string.Join(",", outcomes)}]; generation 2, pointer {baselinePointerSha}, " +
            $"intent={intentCount}, completed={completedCount}, snapshots={snapshotCount} all unchanged");
        WriteScenarioManifest(scenario);
        return scenario.Check;
    }

    private static void RecordFaultEvidence(Scenario scenario, FaultOutcome fault)
    {
        scenario.Check.Evidence["faultStage"] = fault.Marker?.Stage ?? "missing";
        scenario.Check.Evidence["childPid"] = fault.Pid;
        scenario.Check.Evidence["childExitCode"] = fault.ExitCode;
        scenario.Check.Evidence["killedExternally"] = fault.KilledExternally;
        scenario.Check.Evidence["killApi"] = fault.KillApi;
        scenario.Check.Evidence["marker"] = fault.Marker;
        scenario.Check.Evidence["childLog"] = fault.LogPath;
    }
}
