using System.Globalization;
using System.Text.Json;
using Plan1.C.Store;

namespace Plan1.C.Harness;

public sealed class T10FaultOutcome
{
    public int Pid { get; init; }
    public int ExitCode { get; init; }
    public FaultMarker? Marker { get; init; }
    public string LogPath { get; init; } = "";
    public bool KilledExternally { get; init; }
}

/// <summary>
/// Minimal T10/T10a/T10b scenarios. Each scenario uses real child processes; the parent only
/// orchestrates, observes persisted state and evaluates the same route gate the host uses.
/// </summary>
public sealed class T10ScenarioRunner
{
    public static readonly string[] Limitations =
    {
        "Real child-process termination (Process.Kill -> TerminateProcess) was tested; sudden power loss / disk-cache loss was NOT tested.",
        "The minimal T10 simulation stores serviceReady in a separately hash-verified readiness sidecar instead of rewriting the immutable version snapshot. It is not a formal snapshot ABI.",
        "Candidate B (same-instance context promotion) is NOT modeled. After a crash there is no original instance; recovery uses a neutral cold-start instance (candidate-A-like) and marks it ready before routes. The formal A/B ABI remains undecided.",
        "T10b startup, readiness-persistence and publish failures are explicit injected flags, not real OS I/O/ACL faults. The no-old-version branch drops retained files rather than performing a first install.",
        "The route gate and instance are synthetic in-process objects. No real plugin, menu, HTTP route, ACL, AppContainer or separate-process isolation was exercised.",
        "Synthetic plugin alpha and synthetic routes only; no production services, PKI, configuration, patient data or production certificate store were touched.",
    };

    private readonly HarnessContext _ctx;
    private readonly string _logPath;
    private readonly object _logLock = new();

    public T10ScenarioRunner(HarnessContext context)
    {
        _ctx = context;
        Directory.CreateDirectory(context.EvidenceRoot);
        _logPath = Path.Combine(context.EvidenceRoot, "t10-run.log");
    }

    public IReadOnlyList<CheckResult> RunAll()
    {
        var checks = new List<CheckResult>();
        var plan = new (string Id, string Title, Func<CheckResult> Run)[]
        {
            ("T10-N1", "T10/T10a normal success: serviceReady=false commits first, true is persisted before routes, cold-start is still required", T10NormalSuccess),
            ("T10-C1", "T10 committed, process killed before start: serviceReady=false never routes; recovery completes T10a", T10CommitBeforeStart),
            ("T10-C2", "T10a started, killed before ready persistence: routes stay closed; recovery completes T10a", T10StartBeforeReadyPersist),
            ("T10-C3", "T10a ready persisted, killed before instance ready: serviceReady=true still cannot route without this-process instance", T10ReadyPersistBeforeInstance),
            ("T10-B1", "T10b startup failure: old version restored, candidate quarantined, new route never visible", T10BStartupFailure),
            ("T10-B2", "T10b readiness-persistence failure: old version restored, no new route", T10BReadyPersistFailure),
            ("T10-B3", "T10b route-publish failure: closed target route and restored old version", T10BPublishFailure),
            ("T10-B4", "T10b interrupted during rollback: recovery completes rollback idempotently", T10BRollbackInterrupted),
            ("T10-B5", "T10b with no eligible old version: plugin disabled, routes closed, repeat recovery no-op", T10BNoOldDisabled),
        };

        foreach (var (id, title, run) in plan)
        {
            CheckResult check;
            try
            {
                check = run();
            }
            catch (Exception ex)
            {
                check = new CheckResult(id, title);
                check.Fail("scenario threw " + ex.GetType().Name + ": " + ex.Message);
                check.Complete();
            }

            checks.Add(check);
            Log($"{id} {check.Status}: {check.Detail}");
        }

        return checks;
    }

    private CheckResult T10NormalSuccess()
    {
        var scenario = new Scenario(_ctx, "T10-N1",
            "T10/T10a normal success: serviceReady=false commits first, true is persisted before routes, cold-start is still required",
            "T10-N1-normal-success");
        var store = NewStore(scenario);
        var run = RunChild(scenario, "t10", "t10-update", "--store", store, "--plugin", "synthetic.alpha",
            "--version", "1.1.0", "--routes", "/synthetic/alpha/patients,/synthetic/alpha/t10",
            "--report", scenario.File("update.json"));
        scenario.Check.Require(run.ExitCode == 0, "normal T10/T10a child exit 0", run.ExitCode.ToString());
        var report = Read<T10Report>(scenario.File("update.json"));
        scenario.Check.Evidence["updateReport"] = report;
        scenario.Check.Require(report?.Outcome == "committed-ready", "T10a outcome committed-ready", report?.Outcome);
        scenario.Check.Require(report?.ServiceReady == true, "serviceReady=true persisted", report?.ServiceReady.ToString());
        scenario.Check.Require(report?.RouteGateBeforeStart?.Allowed == false,
            "T10 commit itself did not expose the new route", report?.RouteGateBeforeStart?.Code);
        scenario.Check.Require(report?.RouteGateBeforeReadyPersist?.Allowed == false,
            "started instance without persisted readiness did not route", report?.RouteGateBeforeReadyPersist?.Code);
        scenario.Check.Require(report?.RouteGateAfterReady?.Allowed == true &&
            report.RouteGateAfterReady.Routes.Contains("/synthetic/alpha/t10"),
            "new route allowed only after persisted readiness + this-process instance", report?.RouteGateAfterReady?.Code);

        var pointer = Verify(scenario.Check, store, "synthetic.alpha", 2, "1.1.0", "after-normal");
        var pointerSha = pointer?.PointerFileSha256 ?? "";
        var noInstance = T10StatusReader.Read(store, "synthetic.alpha", coldStartInstance: false);
        scenario.Check.Require(noInstance.Routes?.Allowed == false && noInstance.Routes?.Code == "INSTANCE_NOT_RUNNING",
            "after the original process exits, no instance means no route even though serviceReady=true", noInstance.Routes?.Code);
        var cold = T10StatusReader.Read(store, "synthetic.alpha", coldStartInstance: true);
        scenario.Check.Require(cold.Routes?.Allowed == true, "a fresh same-version instance can route after cold start", cold.Routes?.Code);

        var recovery = Recover(scenario, "recovery", store);
        var rec = Read<T10RecoveryReport>(scenario.File("recovery.json"));
        scenario.Check.Evidence["recovery"] = rec;
        scenario.Check.Require(recovery.ExitCode == 0 && rec?.Outcome == "recovered-instance",
            "post-success recovery cold-starts an instance without a new commit", rec?.Outcome);
        scenario.Check.Require(rec?.CommitsCreated == 0, "post-success recovery creates no commit", rec?.CommitsCreated.ToString());
        scenario.Check.Require(rec?.RoutesAfter?.Routes.Contains("/synthetic/alpha/t10") == true,
            "recovered instance serves the committed new route", string.Join(",", rec?.RoutesAfter?.Routes ?? new List<string>()));
        var after = Verify(scenario.Check, store, "synthetic.alpha", 2, "1.1.0", "after-normal-recovery");
        scenario.Check.Require(after?.PointerFileSha256 == pointerSha, "recovery leaves new pointer unchanged", after?.PointerFileSha256 ?? "missing");

        scenario.Check.Complete("normal T10a success; readiness persisted before route; process exit removed instance; cold start required; recovery no-op commit");
        WriteManifest(scenario, store);
        return scenario.Check;
    }

    private CheckResult T10CommitBeforeStart()
    {
        var scenario = new Scenario(_ctx, "T10-C1",
            "T10 committed, process killed before start: serviceReady=false never routes; recovery completes T10a",
            "T10-C1-commit-before-start");
        var store = NewStore(scenario);
        var fault = RunFault(scenario, "t10", "t10-after-commit",
            "t10-update", "--store", store, "--plugin", "synthetic.alpha", "--version", "1.1.0",
            "--payload", "alpha-t10", "--routes", "/synthetic/alpha/patients,/synthetic/alpha/t10",
            "--report", scenario.File("update.json"));

        RequireFault(scenario, fault, "t10-after-commit");
        var before = T10StatusReader.Read(store, "synthetic.alpha", coldStartInstance: false);
        scenario.Check.Evidence["afterKill.status"] = before;
        scenario.Check.Require(before.Generation == 2, "T10 committed generation 2 before the kill", before.Generation?.ToString() ?? "null");
        scenario.Check.Require(before.ServiceReady == false, "serviceReady=false persisted before T10a", before.ServiceReady.ToString());
        scenario.Check.Require(before.Routes?.Allowed == false && before.Routes?.Code == "SERVICE_NOT_READY",
            "route gate denies while serviceReady=false", before.Routes?.Code);

        var recovery = Recover(scenario, "recovery-1", store);
        scenario.Check.Require(recovery.ExitCode == 0, "recovery child exit 0", recovery.ExitCode.ToString());
        var report = Read<T10RecoveryReport>(scenario.File("recovery-1.json"));
        scenario.Check.Evidence["recovery1"] = report;
        scenario.Check.Require(report?.Outcome == "recovered-t10a", "recovery completed T10a", report?.Outcome);
        scenario.Check.Require(report?.ServiceReady == true, "recovery persisted serviceReady=true", report?.ServiceReady.ToString());
        scenario.Check.Require(report?.RoutesAfter?.Allowed == true, "route gate allows only after recovery instance ready", report?.RoutesAfter?.Code);
        scenario.Check.Require(report?.RoutesAfter?.Routes.Contains("/synthetic/alpha/t10") == true,
            "new route visible after successful T10a", string.Join(",", report?.RoutesAfter?.Routes ?? new List<string>()));
        scenario.Check.Require(report?.CommitsCreated == 0, "T10a persisted readiness without a second version commit", report?.CommitsCreated.ToString());

        var pointerAfter = Verify(scenario.Check, store, "synthetic.alpha", 2, "1.1.0", "after-recovery");
        var pointerSha = pointerAfter?.PointerFileSha256 ?? "";
        var noInstance = T10StatusReader.Read(store, "synthetic.alpha", coldStartInstance: false);
        scenario.Check.Require(noInstance.Routes?.Allowed == false && noInstance.Routes?.Code == "INSTANCE_NOT_RUNNING",
            "after recovery process exits, serviceReady=true alone is not enough; no instance means no route", noInstance.Routes?.Code);
        var cold = T10StatusReader.Read(store, "synthetic.alpha", coldStartInstance: true);
        scenario.Check.Require(cold.Routes?.Allowed == true, "a new same-version process instance can route only after cold start", cold.Routes?.Code);

        var recovery2 = Recover(scenario, "recovery-2", store);
        var report2 = Read<T10RecoveryReport>(scenario.File("recovery-2.json"));
        scenario.Check.Evidence["recovery2"] = report2;
        scenario.Check.Require(recovery2.ExitCode == 0, "second recovery exit 0", recovery2.ExitCode.ToString());
        scenario.Check.Require(report2?.Outcome is "recovered-instance" or "noop", "second recovery is idempotent/no new commit", report2?.Outcome);
        scenario.Check.Require(report2?.CommitsCreated == 0, "second recovery creates no commit", report2?.CommitsCreated.ToString());
        var pointer2 = Verify(scenario.Check, store, "synthetic.alpha", 2, "1.1.0", "after-recovery-2");
        scenario.Check.Require(pointer2?.PointerFileSha256 == pointerSha, "second recovery leaves pointer bytes unchanged", pointer2?.PointerFileSha256 ?? "missing");

        scenario.Check.Complete("killed before start; serviceReady=false denied; T10a persisted true; new route only with ready cold instance; second recovery no-op");
        WriteManifest(scenario, store);
        return scenario.Check;
    }

    private CheckResult T10StartBeforeReadyPersist()
    {
        var scenario = new Scenario(_ctx, "T10-C2",
            "T10a started, killed before ready persistence: routes stay closed; recovery completes T10a",
            "T10-C2-start-before-ready-persist");
        var store = NewStore(scenario);
        var fault = RunFault(scenario, "t10", "t10-after-start",
            "t10-update", "--store", store, "--plugin", "synthetic.alpha", "--version", "1.1.0",
            "--routes", "/synthetic/alpha/patients,/synthetic/alpha/t10",
            "--report", scenario.File("update.json"));

        RequireFault(scenario, fault, "t10-after-start");
        var before = T10StatusReader.Read(store, "synthetic.alpha", coldStartInstance: false);
        scenario.Check.Evidence["afterKill.status"] = before;
        scenario.Check.Require(before.Generation == 2 && before.ServiceReady == false,
            "instance had started but serviceReady remained false", $"gen={before.Generation} ready={before.ServiceReady}");
        scenario.Check.Require(before.Routes?.Allowed == false && before.Routes?.Code == "SERVICE_NOT_READY",
            "route gate denies before readiness persistence", before.Routes?.Code);

        var recovery = Recover(scenario, "recovery-1", store);
        var report = Read<T10RecoveryReport>(scenario.File("recovery-1.json"));
        scenario.Check.Require(recovery.ExitCode == 0, "recovery exit 0", recovery.ExitCode.ToString());
        scenario.Check.Require(report?.Outcome == "recovered-t10a" && report.ServiceReady,
            "recovery completes T10a", report?.Outcome);
        scenario.Check.Require(report?.RoutesAfter?.Allowed == true &&
            report.RoutesAfter.Routes.Contains("/synthetic/alpha/t10"),
            "new route visible only after persisted readiness + instance", report?.RoutesAfter?.Code);

        scenario.Check.Complete("kill after instance start/before ready persistence; routes stayed closed; recovery completed T10a");
        WriteManifest(scenario, store);
        return scenario.Check;
    }

    private CheckResult T10ReadyPersistBeforeInstance()
    {
        var scenario = new Scenario(_ctx, "T10-C3",
            "T10a ready persisted, killed before instance ready: serviceReady=true still cannot route without this-process instance",
            "T10-C3-ready-persisted-no-instance");
        var store = NewStore(scenario);
        var fault = RunFault(scenario, "t10", "t10-after-ready-persist",
            "t10-update", "--store", store, "--plugin", "synthetic.alpha", "--version", "1.1.0",
            "--routes", "/synthetic/alpha/patients,/synthetic/alpha/t10",
            "--report", scenario.File("update.json"));

        RequireFault(scenario, fault, "t10-after-ready-persist");
        var before = T10StatusReader.Read(store, "synthetic.alpha", coldStartInstance: false);
        scenario.Check.Evidence["afterKill.status"] = before;
        scenario.Check.Require(before.Generation == 2 && before.ServiceReady == true,
            "serviceReady=true was durable before the kill", $"gen={before.Generation} ready={before.ServiceReady}");
        scenario.Check.Require(before.Routes?.Allowed == false && before.Routes?.Code == "INSTANCE_NOT_RUNNING",
            "serviceReady=true alone does not route without an instance", before.Routes?.Code);

        var recovery = Recover(scenario, "recovery-1", store);
        var report = Read<T10RecoveryReport>(scenario.File("recovery-1.json"));
        scenario.Check.Evidence["recovery1"] = report;
        scenario.Check.Require(recovery.ExitCode == 0, "recovery exit 0", recovery.ExitCode.ToString());
        scenario.Check.Require(report?.Outcome == "recovered-instance", "recovery cold-started a new instance", report?.Outcome);
        scenario.Check.Require(report?.RoutesAfter?.Allowed == true &&
            report.RoutesAfter.Routes.Contains("/synthetic/alpha/t10"),
            "route gate allows after cold instance is ready", report?.RoutesAfter?.Code);
        scenario.Check.Require(report?.Instance?.Ready == true, "reported instance is ready", report?.Instance?.Ready.ToString());

        scenario.Check.Complete("ready persisted before kill; no instance => closed; recovery created/verified a new process instance before routes");
        WriteManifest(scenario, store);
        return scenario.Check;
    }

    private CheckResult T10BStartupFailure()
    {
        var scenario = new Scenario(_ctx, "T10-B1",
            "T10b startup failure: old version restored, candidate quarantined, new route never visible",
            "T10-B1-start-failure");
        var store = NewStore(scenario);
        var run = RunChild(scenario, "t10b", "t10-update", "--store", store, "--plugin", "synthetic.alpha",
            "--version", "1.1.0", "--routes", "/synthetic/alpha/patients,/synthetic/alpha/t10",
            "--t10b-start-fail", "--report", scenario.File("update.json"));
        scenario.Check.Require(run.ExitCode == T10ExitCodes.RolledBack, "T10b exit 40 rolled-back", run.ExitCode.ToString());
        var report = Read<T10Report>(scenario.File("update.json"));
        scenario.Check.Require(report?.Outcome == "rolled-back", "T10b outcome rolled-back", report?.Outcome);
        scenario.Check.Require(report?.RouteGateBeforeStart?.Allowed == false, "T10 commit did not expose new route before start", report?.RouteGateBeforeStart?.Code);

        var after = Verify(scenario.Check, store, "synthetic.alpha", 1, "1.0.0", "after-rollback");
        scenario.Check.Require(after?.Pointer.Generation == 1, "old generation restored", after?.Pointer.Generation.ToString() ?? "null");
        var status = T10StatusReader.Read(store, "synthetic.alpha", coldStartInstance: true);
        scenario.Check.Evidence["oldStatus"] = status;
        scenario.Check.Require(status.Routes?.Allowed == true, "old version serves routes after rollback", status.Routes?.Code);
        scenario.Check.Require(status.Routes?.Routes.Contains("/synthetic/alpha/t10") == false,
            "failed candidate route is not visible", string.Join(",", status.Routes?.Routes ?? new List<string>()));
        scenario.Check.Require(!string.IsNullOrEmpty(report?.QuarantinePath) && File.Exists(report.QuarantinePath),
            "candidate quarantine record written", report?.QuarantinePath);

        var recovery = Recover(scenario, "recovery", store);
        var rec = Read<T10RecoveryReport>(scenario.File("recovery.json"));
        scenario.Check.Require(recovery.ExitCode == 0 && rec?.CommitsCreated == 0,
            "recovery after completed rollback is idempotent", rec?.Detail);
        scenario.Check.Require(rec?.RoutesAfter?.Routes.Contains("/synthetic/alpha/t10") == false,
            "recovery does not resurrect failed candidate route", string.Join(",", rec?.RoutesAfter?.Routes ?? new List<string>()));

        scenario.Check.Complete("startup failure -> old gen1 restored, candidate quarantined, new route closed, repeat recovery no-op");
        WriteManifest(scenario, store);
        return scenario.Check;
    }

    private CheckResult T10BReadyPersistFailure()
    {
        var scenario = new Scenario(_ctx, "T10-B2",
            "T10b readiness-persistence failure: old version restored, no new route",
            "T10-B2-ready-persist-failure");
        var store = NewStore(scenario);
        var run = RunChild(scenario, "t10b", "t10-update", "--store", store, "--plugin", "synthetic.alpha",
            "--version", "1.1.0", "--routes", "/synthetic/alpha/patients,/synthetic/alpha/t10",
            "--t10b-ready-persist-fail", "--report", scenario.File("update.json"));
        scenario.Check.Require(run.ExitCode == T10ExitCodes.RolledBack, "T10b exit 40 rolled-back", run.ExitCode.ToString());
        var report = Read<T10Report>(scenario.File("update.json"));
        scenario.Check.Require(report?.Outcome == "rolled-back", "readiness persistence failure rolled back", report?.Outcome);
        scenario.Check.Require(report?.RouteGateBeforeReadyPersist?.Allowed == false,
            "instance started but serviceReady=false kept route closed", report?.RouteGateBeforeReadyPersist?.Code);

        var status = T10StatusReader.Read(store, "synthetic.alpha", coldStartInstance: true);
        scenario.Check.Require(status.Generation == 1, "old generation authoritative after rollback", status.Generation?.ToString() ?? "null");
        scenario.Check.Require(status.Routes?.Routes.Contains("/synthetic/alpha/t10") == false,
            "failed candidate route absent", string.Join(",", status.Routes?.Routes ?? new List<string>()));
        scenario.Check.Require(status.Routes?.Allowed == true, "old route remains serviceable", status.Routes?.Code);

        scenario.Check.Complete("readiness persistence failure -> T10b old version, candidate route never public");
        WriteManifest(scenario, store);
        return scenario.Check;
    }

    private CheckResult T10BPublishFailure()
    {
        var scenario = new Scenario(_ctx, "T10-B3",
            "T10b route-publish failure: closed target route and restored old version",
            "T10-B3-publish-failure");
        var store = NewStore(scenario);
        var run = RunChild(scenario, "t10b", "t10-update", "--store", store, "--plugin", "synthetic.alpha",
            "--version", "1.1.0", "--routes", "/synthetic/alpha/patients,/synthetic/alpha/t10",
            "--t10b-publish-fail", "--report", scenario.File("update.json"));
        scenario.Check.Require(run.ExitCode == T10ExitCodes.RolledBack, "T10b exit 40 rolled-back", run.ExitCode.ToString());
        var report = Read<T10Report>(scenario.File("update.json"));
        scenario.Check.Require(report?.Outcome == "rolled-back", "publish failure rolled back", report?.Outcome);
        scenario.Check.Require(report?.RouteGateAfterReady?.Allowed == true,
            "route gate had allowed before simulated publish failure (then T10b closed it)", report?.RouteGateAfterReady?.Code);
        scenario.Check.Require(report?.RouteGateAfterRollback?.Allowed == true &&
            report.RouteGateAfterRollback.Routes.Contains("/synthetic/alpha/t10") == false,
            "after rollback only old route is visible", string.Join(",", report?.RouteGateAfterRollback?.Routes ?? new List<string>()));

        scenario.Check.Complete("route publication failed after ready; T10b closed new entry and restored old route");
        WriteManifest(scenario, store);
        return scenario.Check;
    }

    private CheckResult T10BRollbackInterrupted()
    {
        var scenario = new Scenario(_ctx, "T10-B4",
            "T10b interrupted during rollback: recovery completes rollback idempotently",
            "T10-B4-rollback-interrupted");
        var store = NewStore(scenario);
        var fault = RunFault(scenario, "t10b", "t10b-rollback",
            "t10-update", "--store", store, "--plugin", "synthetic.alpha", "--version", "1.1.0",
            "--routes", "/synthetic/alpha/patients,/synthetic/alpha/t10",
            "--t10b-start-fail", "--report", scenario.File("update.json"));

        RequireFault(scenario, fault, "t10b-rollback");
        var during = T10StatusReader.Read(store, "synthetic.alpha", coldStartInstance: true);
        scenario.Check.Evidence["duringRollback"] = during;
        scenario.Check.Require(during.Routes?.Allowed == false, "routes closed during interrupted rollback", during.Routes?.Code);
        scenario.Check.Require(File.Exists(Path.Combine(store, "plugins", "synthetic.alpha", "active.json.bak")),
            "old pointer backup exists for recovery");

        var recovery = Recover(scenario, "recovery-1", store);
        var report = Read<T10RecoveryReport>(scenario.File("recovery-1.json"));
        scenario.Check.Require(recovery.ExitCode == 0, "recovery exit 0", recovery.ExitCode.ToString());
        scenario.Check.Require(report?.Outcome == "recovered-rollback", "recovery completed pending rollback", report?.Outcome);
        scenario.Check.Require(report?.ServiceReady == true && report.RoutesAfter?.Allowed == true,
            "old version restored and serviceable", report?.RoutesAfter?.Code);
        scenario.Check.Require(report?.RoutesAfter?.Routes.Contains("/synthetic/alpha/t10") == false,
            "failed candidate route remains absent", string.Join(",", report?.RoutesAfter?.Routes ?? new List<string>()));
        var after = Verify(scenario.Check, store, "synthetic.alpha", 1, "1.0.0", "after-recovery");
        var sha = after?.PointerFileSha256 ?? "";

        var recovery2 = Recover(scenario, "recovery-2", store);
        var report2 = Read<T10RecoveryReport>(scenario.File("recovery-2.json"));
        scenario.Check.Require(recovery2.ExitCode == 0 && report2?.CommitsCreated == 0,
            "second recovery is idempotent/no second commit", report2?.Detail);
        var after2 = Verify(scenario.Check, store, "synthetic.alpha", 1, "1.0.0", "after-recovery-2");
        scenario.Check.Require(after2?.PointerFileSha256 == sha, "pointer bytes unchanged after repeat recovery", after2?.PointerFileSha256 ?? "missing");

        scenario.Check.Complete("killed inside T10b rollback; recovery completed old-version restore; repeat recovery no-op");
        WriteManifest(scenario, store);
        return scenario.Check;
    }

    private CheckResult T10BNoOldDisabled()
    {
        var scenario = new Scenario(_ctx, "T10-B5",
            "T10b with no eligible old version: plugin disabled, routes closed, repeat recovery no-op",
            "T10-B5-no-old-disabled");
        var store = NewStore(scenario);
        var run = RunChild(scenario, "t10b", "t10-update", "--store", store, "--plugin", "synthetic.alpha",
            "--version", "1.1.0", "--routes", "/synthetic/alpha/patients,/synthetic/alpha/t10",
            "--t10b-start-fail", "--t10b-drop-old", "--report", scenario.File("update.json"));
        scenario.Check.Require(run.ExitCode == T10ExitCodes.Disabled, "T10b exit 41 disabled", run.ExitCode.ToString());
        var report = Read<T10Report>(scenario.File("update.json"));
        scenario.Check.Require(report?.Outcome == "disabled" && report.Disabled,
            "no eligible old version disables target", report?.Outcome);
        var status = T10StatusReader.Read(store, "synthetic.alpha", coldStartInstance: true);
        scenario.Check.Evidence["disabledStatus"] = status;
        scenario.Check.Require(status.Disabled, "state is Disabled", status.State);
        scenario.Check.Require(status.Routes?.Allowed == false, "no route while disabled", status.Routes?.Code);

        var recovery = Recover(scenario, "recovery", store);
        var rec = Read<T10RecoveryReport>(scenario.File("recovery.json"));
        scenario.Check.Require(recovery.ExitCode == T10ExitCodes.Disabled, "recovery remains disabled", recovery.ExitCode.ToString());
        scenario.Check.Require(rec?.Outcome == "disabled-noop", "repeat recovery is disabled no-op", rec?.Outcome);
        scenario.Check.Require(rec?.CommitsCreated == 0, "disabled recovery creates no commit", rec?.CommitsCreated.ToString());

        scenario.Check.Complete("no old version -> T10b disabled target with diagnostics; repeated recovery no-op");
        WriteManifest(scenario, store);
        return scenario.Check;
    }

    private string NewStore(Scenario scenario)
    {
        ResetDirectory(scenario.StoreRoot);
        var store = new PluginStore(scenario.StoreRoot);
        store.Seed(
            "synthetic.alpha", "1.0.0", "alpha-baseline",
            new[] { "/synthetic/alpha/patients" });
        store.Seed(
            "synthetic.beta", "1.0.0", "beta-baseline",
            new[] { "/synthetic/beta/orders" },
            new Dictionary<string, DependencyConstraint>(StringComparer.Ordinal)
            {
                ["synthetic.alpha"] = new DependencyConstraint
                {
                    CompatibleMajors = new List<int> { 1 },
                    MinVersion = "1.0.0",
                },
            });
        return scenario.StoreRoot;
    }

    private void ResetDirectory(string path)
    {
        var full = Path.GetFullPath(path);
        var guard = Path.GetFullPath(Path.Combine(_ctx.LabRoot, "C")) + Path.DirectorySeparatorChar;
        if (!(full + Path.DirectorySeparatorChar).StartsWith(guard, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"refusing to delete outside the D: lab area: '{full}'");
        }

        if (Directory.Exists(full))
        {
            Directory.Delete(full, recursive: true);
        }

        Directory.CreateDirectory(full);
    }

    private ChildRun RunChild(Scenario scenario, string label, params string[] args)
    {
        var logPath = scenario.File(label + ".console.log");
        using var child = ChildProcess.Start(_ctx, args, logPath);
        var exited = child.WaitForExit(_ctx.ChildTimeoutMs);
        var exitCode = exited ? child.ExitCode : child.KillAndWait(15000);
        scenario.Check.Pids.Add(child.Pid);
        scenario.Check.ExitCodes.Add(exitCode);
        Log($"{label}: pid={child.Pid} exit={exitCode} log={logPath}");
        return new ChildRun { Pid = child.Pid, ExitCode = exitCode, LogPath = logPath };
    }

    private T10FaultOutcome RunFault(Scenario scenario, string label, string stage, params string[] args)
    {
        var faultDirectory = scenario.File(label + "-fault");
        Directory.CreateDirectory(faultDirectory);
        var readyFile = Path.Combine(faultDirectory, "fault-ready.json");
        if (File.Exists(readyFile))
        {
            File.Delete(readyFile);
        }

        var fullArgs = new List<string>(args)
        {
            "--fault", stage,
            "--fault-dir", faultDirectory,
        };

        var logPath = scenario.File(label + ".console.log");
        using var child = ChildProcess.Start(_ctx, fullArgs.ToArray(), logPath);
        FaultMarker? marker = null;
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(readyFile))
            {
                try
                {
                    marker = JsonDefaults.Deserialize<FaultMarker>(File.ReadAllText(readyFile));
                }
                catch (JsonException)
                {
                    marker = null;
                }
                catch (IOException)
                {
                    marker = null;
                }

                if (marker is not null)
                {
                    break;
                }
            }

            if (child.HasExited)
            {
                break;
            }

            Thread.Sleep(25);
        }

        if (marker is null)
        {
            var earlyExit = child.HasExited ? child.ExitCode : child.KillAndWait(15000);
            scenario.Check.Pids.Add(child.Pid);
            scenario.Check.ExitCodes.Add(earlyExit);
            scenario.Check.Require(false, $"{label}: child never signalled fault stage '{stage}'",
                $"exited={child.HasExited} exit={earlyExit} log={logPath}");
            return new T10FaultOutcome { Pid = child.Pid, ExitCode = earlyExit, Marker = null, LogPath = logPath };
        }

        var killedExit = child.KillAndWait(15000);
        scenario.Check.Pids.Add(child.Pid);
        scenario.Check.ExitCodes.Add(killedExit);
        scenario.Check.Require(killedExit != 0, $"{label}: externally killed child did not exit 0", "exit=" + killedExit);
        Log($"{label}: pid={child.Pid} killed at {stage} exit={killedExit} marker={JsonDefaults.Serialize(marker, indented: false)}");
        return new T10FaultOutcome
        {
            Pid = child.Pid,
            ExitCode = killedExit,
            Marker = marker,
            LogPath = logPath,
            KilledExternally = true,
        };
    }

    private ChildRun Recover(Scenario scenario, string label, string store)
    {
        return RunChild(scenario, label,
            "t10-recover", "--store", store, "--plugin", "synthetic.alpha",
            "--report", scenario.File(label + ".json"));
    }

    private static void RequireFault(Scenario scenario, T10FaultOutcome fault, string stage)
    {
        scenario.Check.Require(fault.KilledExternally, "child was terminated externally at the fault point");
        scenario.Check.Require(fault.Marker?.Stage == stage, $"fault marker is {stage}", fault.Marker?.Stage);
    }

    private static T? Read<T>(string path) where T : class
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonDefaults.Deserialize<T>(File.ReadAllText(path));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AuthoritativeState? Verify(CheckResult check, string storeRoot, string pluginId,
        int generation, string version, string label)
    {
        try
        {
            var state = new PluginStore(storeRoot).ReadAuthoritative(pluginId);
            check.AuthoritativeVersion = $"{state.Pointer.Version} (gen {state.Pointer.Generation})";
            check.Require(state.Pointer.Generation == generation,
                $"{label}: authoritative generation {generation}", state.Pointer.Generation.ToString(CultureInfo.InvariantCulture));
            check.Require(state.Pointer.Version == version,
                $"{label}: authoritative version {version}", state.Pointer.Version);
            check.Hash(label + ".pointerFile", Path.Combine(storeRoot, "plugins", pluginId, "active.json"));
            return state;
        }
        catch (StoreCorruptionException ex)
        {
            check.Fail($"{label}: authoritative state unreadable: {ex.Code}: {ex.Detail}");
            return null;
        }
    }

    private void WriteManifest(Scenario scenario, string store)
    {
        try
        {
            var manifest = Directory.GetFiles(scenario.Dir, "*", SearchOption.AllDirectories)
                .OrderBy(p => p, StringComparer.Ordinal)
                .Select(path =>
                {
                    var info = new FileInfo(path);
                    return new Dictionary<string, object?>
                    {
                        ["path"] = Path.GetRelativePath(scenario.Dir, path).Replace('\\', '/'),
                        ["size"] = info.Length,
                        ["sha256"] = Hashing.Sha256File(path),
                    };
                })
                .ToList();
            DurableFile.WriteAllText(scenario.File("manifest.json"), JsonDefaults.Serialize(manifest));

            // Embed the small per-scenario JSON reports (update/recovery/fault/status) so the
            // machine result is self-contained; the full store and manifests remain on disk.
            var reports = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var path in Directory.GetFiles(scenario.Dir, "*.json", SearchOption.TopDirectoryOnly)
                         .OrderBy(p => p, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(path);
                if (string.Equals(name, "manifest.json", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "fault-ready.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(path));
                    reports[name] = document.RootElement.Clone();
                }
                catch (JsonException)
                {
                    // A half-written report is left visible on disk but not embedded.
                }
            }

            scenario.Check.Evidence["reports"] = reports;
            scenario.Check.Evidence["journalTail"] = scenario.Check.JournalTail;
            try
            {
                var records = new PluginStore(store).Journal.ReadAll("synthetic.alpha").Records;
                scenario.Check.JournalTail = records
                    .Skip(Math.Max(0, records.Count - 12))
                    .Select(record => (object?)new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["seq"] = record.Seq,
                        ["event"] = record.Event,
                        ["txnId"] = record.TxnId,
                        ["reason"] = record.Reason,
                        ["from"] = record.FromGeneration,
                        ["to"] = record.ToGeneration,
                        ["version"] = record.Version,
                        ["serviceReady"] = record.ServiceReady,
                    })
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException or JournalCorruptException)
            {
                scenario.Check.Note("journal tail unavailable: " + ex.Message);
            }
        }
        catch (IOException)
        {
            // Evidence writing must not fail the scenario.
        }
    }

    private void Log(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}] {message}";
        Console.WriteLine(line);
        lock (_logLock)
        {
            File.AppendAllText(_logPath, line + Environment.NewLine);
        }
    }
}
