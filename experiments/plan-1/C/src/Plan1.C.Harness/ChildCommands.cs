using Plan1.C.Store;

namespace Plan1.C.Harness;

/// <summary>Subcommands executed inside the child process. Every scenario spawns a real child of
/// this executable; the harness parent never runs the transaction in-process.</summary>
public static class ChildCommands
{
    public static int Update(string[] args)
    {
        var options = Options.Parse(args, 1);
        var faultStage = options.Get("fault");
        var request = new UpdateRequest
        {
            StoreRoot = options.Require("store"),
            PluginId = options.Require("plugin"),
            Version = options.Require("version"),
            Payload = options.Get("payload") ?? "synthetic-payload",
            Routes = options.GetCsv("routes"),
            DependsOn = ParseDependencySpecs(options.Multi("dep")),
            InjectHealthFailure = options.GetBool("health-fail"),
            LockTimeoutMs = options.GetInt("lock-timeout-ms", 15000),
            GraphGateTimeoutMs = options.GetInt("graph-gate-timeout-ms", 15000),
            HoldLockMs = options.GetInt("hold-lock-ms", 0),
            NotifyFile = options.Get("notify-file"),
            StartFile = options.Get("start-file"),
            Fault = string.IsNullOrEmpty(faultStage)
                ? null
                : new FaultPlan
                {
                    Stage = faultStage,
                    Directory = options.Require("fault-dir"),
                    WaitSeconds = options.GetInt("fault-wait-seconds", 120),
                },
        };

        var report = new PluginUpdater().Update(request);
        report.ExitCode = Plan1ExitCodes.ForUpdate(report.Outcome);

        if (options.Get("report") is { Length: > 0 } reportPath)
        {
            DurableFile.WriteAllText(reportPath, JsonDefaults.Serialize(report));
        }

        Console.WriteLine(
            $"RESULT outcome={report.Outcome} exitCode={report.ExitCode} plugin={report.PluginId} " +
            $"from={report.FromVersion} gen={report.AuthoritativeGeneration} version={report.AuthoritativeVersion} " +
            $"txn={report.TxnId} reason={report.Reason}");
        return report.ExitCode;
    }

    public static int Recover(string[] args)
    {
        var options = Options.Parse(args, 1);
        var request = new RecoveryRequest
        {
            StoreRoot = options.Require("store"),
            PluginId = options.Require("plugin"),
            LockTimeoutMs = options.GetInt("lock-timeout-ms", 15000),
        };

        var report = new PluginRecovery().Recover(request);
        if (options.Get("report") is { Length: > 0 } reportPath)
        {
            DurableFile.WriteAllText(reportPath, JsonDefaults.Serialize(report));
        }

        Console.WriteLine(
            $"RECOVER outcome={report.Outcome} reason={report.Reason} gen={report.AuthoritativeGeneration} " +
            $"version={report.AuthoritativeVersion} disabled={report.Disabled} pid={report.Lock?.Pid}");
        return string.Equals(report.Outcome, "busy", StringComparison.Ordinal)
            ? Plan1ExitCodes.RecoveryBusy
            : 0;
    }

    public static int Status(string[] args)
    {
        var options = Options.Parse(args, 1);
        var store = new PluginStore(options.Require("store"));
        var pluginId = options.Require("plugin");
        var state = store.TryReadState(pluginId);
        var payload = new Dictionary<string, object?>
        {
            ["pluginId"] = pluginId,
            ["pid"] = Environment.ProcessId,
            ["state"] = state?.State ?? "Unknown",
            ["stateReason"] = state?.Reason ?? "",
            ["disabled"] = state?.IsQuarantined ?? false,
            ["visibleRoutes"] = new List<string>(),
        };

        try
        {
            var authoritative = store.ReadAuthoritative(pluginId);
            payload["authoritativeGeneration"] = authoritative.Pointer.Generation;
            payload["authoritativeVersion"] = authoritative.Pointer.Version;
            payload["pointerFileSha256"] = authoritative.PointerFileSha256;
            payload["snapshotFileSha256"] = authoritative.SnapshotFileSha256;
            payload["contentHash"] = authoritative.Snapshot.ContentHash;
            if (state is null || !state.IsQuarantined)
            {
                payload["visibleRoutes"] = authoritative.Snapshot.Routes;
            }
        }
        catch (StoreCorruptionException ex)
        {
            payload["corruption"] = ex.Code;
            payload["corruptionDetail"] = ex.Detail;
        }

        var json = JsonDefaults.Serialize(payload);
        if (options.Get("report") is { Length: > 0 } reportPath)
        {
            DurableFile.WriteAllText(reportPath, json);
        }

        Console.WriteLine(json);
        return 0;
    }

    public static int Probe(string[] args)
    {
        var options = Options.Parse(args, 1);
        var labRoot = options.Get("lab-root") ?? @"D:\HIS.Portal-Plan1-Lab";
        var storeRoot = options.Get("store") ?? Path.Combine(labRoot, "C", "store");
        var evidenceRoot = options.Get("evidence-root") ?? Path.Combine(labRoot, "C", "evidence");
        var report = EnvironmentProbe.Capture(storeRoot, evidenceRoot, labRoot);
        var json = JsonDefaults.Serialize(report);
        if (options.Get("report") is { Length: > 0 } reportPath)
        {
            DurableFile.WriteAllText(reportPath, json);
        }

        Console.WriteLine(json);
        return 0;
    }

    public static int Init(string[] args)
    {
        var options = Options.Parse(args, 1);
        var storeRoot = options.Require("store");
        var store = new PluginStore(storeRoot);
        store.Seed(
            "synthetic.alpha", "1.0.0", "alpha-baseline",
            new[] { "/synthetic/alpha/patients" }, null);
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
        Console.WriteLine($"INIT baseline seeded at {Path.GetFullPath(storeRoot)}");
        return 0;
    }

    public static int T10Update(string[] args)
    {
        var options = Options.Parse(args, 1);
        var faultStage = options.Get("fault");
        var request = new T10UpdateRequest
        {
            StoreRoot = options.Require("store"),
            PluginId = options.Require("plugin"),
            Version = options.Require("version"),
            Payload = options.Get("payload") ?? "synthetic-t10-payload",
            Routes = options.GetCsv("routes"),
            SimulateStartFailure = options.GetBool("t10b-start-fail"),
            SimulateReadyPersistFailure = options.GetBool("t10b-ready-persist-fail"),
            SimulatePublishFailure = options.GetBool("t10b-publish-fail"),
            DropOldForDisable = options.GetBool("t10b-drop-old"),
            Fault = string.IsNullOrEmpty(faultStage)
                ? null
                : new FaultPlan
                {
                    Stage = faultStage,
                    Directory = options.Require("fault-dir"),
                    WaitSeconds = options.GetInt("fault-wait-seconds", 120),
                },
        };

        var report = new T10Coordinator().Update(request);
        if (options.Get("report") is { Length: > 0 } reportPath)
        {
            DurableFile.WriteAllText(reportPath, JsonDefaults.Serialize(report));
        }

        Console.WriteLine(
            $"T10-RESULT outcome={report.Outcome} exitCode={report.ExitCode} plugin={report.PluginId} " +
            $"old={report.OldVersion} gen={report.CommittedGeneration} version={report.CommittedVersion} " +
            $"serviceReady={report.ServiceReady} disabled={report.Disabled} txn={report.TxnId} reason={report.Reason}");
        return report.ExitCode;
    }

    public static int T10Recover(string[] args)
    {
        var options = Options.Parse(args, 1);
        var faultStage = options.Get("fault");
        var request = new T10RecoveryRequest
        {
            StoreRoot = options.Require("store"),
            PluginId = options.Require("plugin"),
            LockTimeoutMs = options.GetInt("lock-timeout-ms", 15000),
            Fault = string.IsNullOrEmpty(faultStage)
                ? null
                : new FaultPlan
                {
                    Stage = faultStage,
                    Directory = options.Require("fault-dir"),
                    WaitSeconds = options.GetInt("fault-wait-seconds", 120),
                },
        };

        var report = new T10Recovery().Recover(request);
        if (options.Get("report") is { Length: > 0 } reportPath)
        {
            DurableFile.WriteAllText(reportPath, JsonDefaults.Serialize(report));
        }

        Console.WriteLine(
            $"T10-RECOVER outcome={report.Outcome} exitCode={report.ExitCode} reason={report.Reason} " +
            $"gen={report.AuthoritativeGeneration} version={report.AuthoritativeVersion} " +
            $"serviceReady={report.ServiceReady} disabled={report.Disabled} routes={report.RoutesAfter?.Code}");
        return report.ExitCode;
    }

    public static int T10Status(string[] args)
    {
        var options = Options.Parse(args, 1);
        var report = T10StatusReader.Read(
            options.Require("store"),
            options.Require("plugin"),
            options.GetBool("cold-start"));
        if (options.Get("report") is { Length: > 0 } reportPath)
        {
            DurableFile.WriteAllText(reportPath, JsonDefaults.Serialize(report));
        }

        Console.WriteLine(
            $"T10-STATUS gen={report.Generation} version={report.Version} serviceReady={report.ServiceReady} " +
            $"instance={(report.Instance is null ? "none" : report.Instance.InstanceId)} " +
            $"routes={report.Routes?.Code} allowed={report.Routes?.Allowed} disabled={report.Disabled}");
        return 0;
    }

    private static Dictionary<string, DependencyConstraint> ParseDependencySpecs(IEnumerable<string> specs)
    {
        var result = new Dictionary<string, DependencyConstraint>(StringComparer.Ordinal);
        foreach (var spec in specs)
        {
            var parts = spec.Split(':');
            if (parts.Length != 3)
            {
                throw new ArgumentException($"--dep expects plugin:majors:minVersion, got '{spec}'");
            }

            var majors = parts[1]
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(int.Parse)
                .ToList();
            result[parts[0]] = new DependencyConstraint
            {
                CompatibleMajors = majors,
                MinVersion = parts[2],
            };
        }

        return result;
    }
}
