using System.Globalization;
using System.Text.Json;
using Plan1.C.Store;

namespace Plan1.C.Harness;

public sealed class Scenario
{
    public Scenario(HarnessContext context, string id, string title, string folder)
    {
        Check = new CheckResult(id, title);
        Dir = Path.Combine(context.EvidenceRoot, folder);
        Directory.CreateDirectory(Dir);
        StoreRoot = Path.Combine(Dir, "store");
    }

    public CheckResult Check { get; }
    public string Dir { get; }
    public string StoreRoot { get; }
    public List<string> ExtraManifestRoots { get; } = new();

    public string File(string name) => Path.Combine(Dir, name);
}

public sealed partial class ScenarioRunner
{
    private readonly HarnessContext _ctx;
    private readonly string _logPath;
    private readonly object _logLock = new();

    public ScenarioRunner(HarnessContext context)
    {
        _ctx = context;
        Directory.CreateDirectory(context.EvidenceRoot);
        _logPath = Path.Combine(context.EvidenceRoot, "run.log");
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

    private static void SeedBaseline(string storeRoot, string betaPayload = "beta-baseline")
    {
        var store = new PluginStore(storeRoot);
        store.Seed(
            "synthetic.alpha",
            "1.0.0",
            "alpha-baseline",
            new[] { "/synthetic/alpha/patients" });
        store.Seed(
            "synthetic.beta",
            "1.0.0",
            betaPayload,
            new[] { "/synthetic/beta/orders" },
            new Dictionary<string, DependencyConstraint>(StringComparer.Ordinal)
            {
                ["synthetic.alpha"] = new DependencyConstraint
                {
                    CompatibleMajors = new List<int> { 1 },
                    MinVersion = "1.0.0",
                },
            });
    }

    private string EnsureBaseline(string storeRoot, string betaPayload = "beta-baseline")
    {
        ResetDirectory(storeRoot);
        SeedBaseline(storeRoot, betaPayload);
        return storeRoot;
    }

    private string NewStore(Scenario scenario, string name, string betaPayload = "beta-baseline")
    {
        var directory = Path.Combine(scenario.Dir, name);
        ResetDirectory(directory);
        var store = Path.Combine(directory, "store");
        SeedBaseline(store, betaPayload);
        return store;
    }

    private ChildRun RunChild(Scenario scenario, string label, params string[] args)
    {
        var logPath = scenario.File(label + ".console.log");
        using var child = ChildProcess.Start(_ctx, args, logPath);
        var started = DateTime.UtcNow;
        var exited = child.WaitForExit(_ctx.ChildTimeoutMs);
        int exitCode;
        if (!exited)
        {
            exitCode = child.KillAndWait(15000);
            scenario.Check.Require(false, $"{label}: child exceeded {_ctx.ChildTimeoutMs}ms and was killed", "exit=" + exitCode);
        }
        else
        {
            exitCode = child.ExitCode;
        }

        scenario.Check.Pids.Add(child.Pid);
        scenario.Check.ExitCodes.Add(exitCode);
        Log($"{label}: pid={child.Pid} exit={exitCode} log={logPath}");
        return new ChildRun
        {
            Pid = child.Pid,
            ExitCode = exitCode,
            LogPath = logPath,
            Duration = DateTime.UtcNow - started,
        };
    }

    private FaultOutcome RunFault(Scenario scenario, string label, string stage, params string[] args)
    {
        var expectedStage = stage;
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
        using var child = ChildProcess.Start(_ctx, fullArgs, logPath);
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
                    // The child writes the readiness file with FileShare.None; the parent can
                    // observe a transient sharing violation. Retry until the write completes.
                    marker = null;
                }
                catch (UnauthorizedAccessException)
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

            Thread.Sleep(20);
        }

        if (marker is null)
        {
            var earlyExit = child.HasExited ? child.ExitCode : child.KillAndWait(10000);
            scenario.Check.Pids.Add(child.Pid);
            scenario.Check.ExitCodes.Add(earlyExit);
            scenario.Check.Require(
                false,
                $"{label}: child never signalled fault stage '{expectedStage}'",
                $"exited={child.HasExited} exit={earlyExit} log={logPath}");
            Log($"{label}: pid={child.Pid} FAILED to reach stage {expectedStage} (exit {earlyExit})");
            return new FaultOutcome
            {
                Pid = child.Pid,
                ExitCode = earlyExit,
                Marker = null,
                LogPath = logPath,
                FaultDirectory = faultDirectory,
                KilledExternally = false,
            };
        }

        scenario.Check.Require(
            marker.Pid == child.Pid,
            $"{label}: readiness marker pid matches the spawned child",
            $"markerPid={marker.Pid} childPid={child.Pid}");
        scenario.Check.Require(
            string.Equals(marker.Stage, expectedStage, StringComparison.OrdinalIgnoreCase),
            $"{label}: readiness marker stage",
            $"marker={marker.Stage} expected={expectedStage}");

        var exitCode = child.KillAndWait(20000);
        scenario.Check.Pids.Add(child.Pid);
        scenario.Check.ExitCodes.Add(exitCode);
        scenario.Check.Require(exitCode != 0, $"{label}: externally killed child must not report exit code 0", "exit=" + exitCode);
        Log(
            $"{label}: pid={child.Pid} killed externally at stage={marker.Stage} " +
            $"txn={marker.TxnId} exit={exitCode}");

        return new FaultOutcome
        {
            Pid = child.Pid,
            ExitCode = exitCode,
            Marker = marker,
            LogPath = logPath,
            FaultDirectory = faultDirectory,
            KilledExternally = true,
        };
    }

    private (ChildRun Run, UpdateReport? Report) Update(
        Scenario scenario,
        string label,
        string storeRoot,
        string pluginId,
        string version,
        params string[] extra)
    {
        var reportPath = scenario.File(label + ".json");
        var args = new List<string>
        {
            "update",
            "--store", storeRoot,
            "--plugin", pluginId,
            "--version", version,
            "--report", reportPath,
        };
        args.AddRange(extra);
        var run = RunChild(scenario, label, args.ToArray());
        return (run, ReadReport<UpdateReport>(reportPath));
    }

    private (ChildRun Run, RecoveryReport? Report) Recover(
        Scenario scenario,
        string label,
        string storeRoot,
        string pluginId,
        int lockTimeoutMs = 10000)
    {
        var reportPath = scenario.File(label + ".json");
        var run = RunChild(
            scenario,
            label,
            "recover",
            "--store", storeRoot,
            "--plugin", pluginId,
            "--lock-timeout-ms", lockTimeoutMs.ToString(CultureInfo.InvariantCulture),
            "--report", reportPath);
        return (run, ReadReport<RecoveryReport>(reportPath));
    }

    private static T? ReadReport<T>(string path) where T : class
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonDefaults.Deserialize<T>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    private static AuthoritativeState? VerifyAuthoritative(
        CheckResult check,
        string storeRoot,
        string pluginId,
        int expectedGeneration,
        string expectedVersion,
        string label)
    {
        AuthoritativeState authoritative;
        try
        {
            authoritative = new PluginStore(storeRoot).ReadAuthoritative(pluginId);
        }
        catch (StoreCorruptionException ex)
        {
            check.Require(false, $"{label}: authoritative verification", $"{ex.Code}: {ex.Detail}");
            check.AuthoritativeVersion = $"{pluginId}=UNVERIFIED({ex.Code})";
            check.Hashes[$"{label}.{pluginId}.corruption"] = ex.Code;
            return null;
        }

        check.Require(
            authoritative.Pointer.Generation == expectedGeneration &&
            string.Equals(authoritative.Pointer.Version, expectedVersion, StringComparison.Ordinal),
            $"{label}: authoritative generation/version",
            $"observed {authoritative.Pointer.Version} gen {authoritative.Pointer.Generation}; " +
            $"expected {expectedVersion} gen {expectedGeneration}");
        check.AuthoritativeVersion = $"{pluginId}={authoritative.Pointer.Version} (gen {authoritative.Pointer.Generation})";
        check.Hashes[$"{label}.{pluginId}.pointerFile"] = authoritative.PointerFileSha256;
        check.Hashes[$"{label}.{pluginId}.snapshotFile"] = authoritative.SnapshotFileSha256;
        check.Hashes[$"{label}.{pluginId}.contentHash"] = authoritative.Snapshot.ContentHash;
        return authoritative;
    }

    private static AuthoritativeState? VerifyReadable(
        CheckResult check, string storeRoot, string pluginId, string label)
    {
        try
        {
            var authoritative = new PluginStore(storeRoot).ReadAuthoritative(pluginId);
            check.AuthoritativeVersion = $"{pluginId}={authoritative.Pointer.Version} (gen {authoritative.Pointer.Generation})";
            check.Hashes[$"{label}.{pluginId}.pointerFile"] = authoritative.PointerFileSha256;
            check.Hashes[$"{label}.{pluginId}.snapshotFile"] = authoritative.SnapshotFileSha256;
            check.Hashes[$"{label}.{pluginId}.contentHash"] = authoritative.Snapshot.ContentHash;
            return authoritative;
        }
        catch (StoreCorruptionException ex)
        {
            check.Require(false, $"{label}: authoritative read for {pluginId}", ex.Code);
            return null;
        }
    }

    private static List<JournalRecord> JournalTail(CheckResult check, string storeRoot, string pluginId)
    {
        var records = new PluginStore(storeRoot).Journal.ReadAll(pluginId).Records;
        check.JournalTail = records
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
            })
            .ToList();
        return records;
    }

    private static int CountEvent(string storeRoot, string pluginId, string eventName, string? txnId = null) =>
        new PluginStore(storeRoot).Journal.ReadAll(pluginId).Records
            .Count(record => record.Event == eventName && (txnId is null || record.TxnId == txnId));

    private static int SnapshotCount(string storeRoot, string pluginId)
    {
        var directory = new StoreLayout(storeRoot).SnapshotsDir(pluginId);
        return Directory.Exists(directory) ? Directory.GetFiles(directory, "gen-*.json").Length : 0;
    }

    private static int StagingFileCount(string storeRoot, string pluginId)
    {
        var directory = new StoreLayout(storeRoot).StagingDir(pluginId);
        return Directory.Exists(directory)
            ? Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Length
            : 0;
    }

    private static void RequireJournalConsistency(CheckResult check, string storeRoot, string pluginId, string label)
    {
        int generation;
        try
        {
            generation = new PluginStore(storeRoot).ReadAuthoritative(pluginId).Pointer.Generation;
        }
        catch (StoreCorruptionException)
        {
            check.Require(false, $"{label}: journal consistency requires a verified pointer", pluginId);
            return;
        }

        var records = new PluginStore(storeRoot).Journal.ReadAll(pluginId).Records;
        var consistency = JournalAnalyzer.Check(records, generation);
        check.Require(consistency.Ok, $"{label}: journal consistency", string.Join(" | ", consistency.Issues));
        check.Require(consistency.PendingCount == 0, $"{label}: no pending transaction", "pending=" + consistency.PendingCount);
    }

    private static PluginStateRecord? ReadState(string storeRoot, string pluginId) =>
        new PluginStore(storeRoot).TryReadState(pluginId);

    /// <summary>
    /// Reads a file hash until the same value is observed twice. A pointer file is replaced
    /// atomically, but evidence code that reads immediately after the child exits can race the
    /// replacement/close sequence on Windows; this makes the observed baseline deterministic
    /// without weakening the "bytes unchanged" assertion.
    /// </summary>
    private static string WaitForStableFileHash(string path, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        var last = "";
        var stable = 0;
        while (DateTime.UtcNow < deadline)
        {
            var current = Hashing.Sha256File(path);
            if (string.Equals(current, last, StringComparison.Ordinal))
            {
                stable++;
                if (stable >= 2)
                {
                    return current;
                }
            }
            else
            {
                last = current;
                stable = 0;
            }

            Thread.Sleep(50);
        }

        return last;
    }

    private static bool WaitForFile(string path, int timeoutMs, ChildProcess? process = null)    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path))
            {
                return true;
            }

            if (process is not null && process.HasExited)
            {
                return File.Exists(path);
            }

            Thread.Sleep(20);
        }

        return File.Exists(path);
    }

    private void WriteScenarioManifest(Scenario scenario, params string[] extraRoots)
    {
        var roots = new List<string> { scenario.Dir };
        roots.AddRange(scenario.ExtraManifestRoots);
        roots.AddRange(extraRoots);
        ResultWriter.WriteManifest(scenario.File("manifest.json"), roots);
    }
}
