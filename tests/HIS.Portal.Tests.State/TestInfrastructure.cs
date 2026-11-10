using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Tests.State;

internal static class S2TestEnvironment
{
    private static readonly Lazy<string> BaseRoot = new(CreateBaseRoot);

    public static string BaseDirectory => BaseRoot.Value;

    public static string CreateStoreRoot(string label = "store")
    {
        var safeLabel = string.Concat(label.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-'));
        var path = Path.Combine(BaseDirectory, $"{safeLabel}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string CreateBaseRoot()
    {
        var configured = Environment.GetEnvironmentVariable("HIS_PORTAL_S2_TEST_ROOT");
        var path = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(@"F:\HIS.Portal-S1-S2-Lab", "S2-tests-unspecified", $"run-{Guid.NewGuid():N}")
            : configured;
        Directory.CreateDirectory(path);
        return path;
    }

    public static StateStore CreateStore(string root, TimeSpan? lockTimeout = null) =>
        new(
            root,
            new StateStoreOptions
            {
                LockTimeout = lockTimeout ?? TimeSpan.Zero,
                GateTimeout = TimeSpan.FromSeconds(10),
            });
}

internal static class TestSnapshots
{
    public static StateCommitResult CommitFirstInstall(
        StateStore store,
        string pluginId,
        string version = "1.0.0",
        string packageHash = "sha256:aaaa",
        string manifestHash = "sha256:bbbb",
        bool serviceReady = true,
        RoutePublication route = RoutePublication.Published,
        StartPhase? startPhase = StartPhase.Started,
        string txnId = "txn-1",
        string journalEvent = JournalEvents.Committed)
    {
        var read = store.ReadAuthoritativeState(new PluginId(pluginId));
        var current = read.Current;
        var next = new PluginStateSnapshot
        {
            SchemaVersion = 1,
            PluginId = pluginId,
            Generation = 1,
            Revision = 1,
            CommittedActiveVersion = version,
            CommittedPackageHash = packageHash,
            CommittedManifestHash = manifestHash,
            PreviousGoodVersion = null,
            CandidateVersion = null,
            PreTrialService = null,
            Disabled = false,
            Versions = new Dictionary<string, PluginVersionInfo>(StringComparer.Ordinal)
            {
                [version] = new(PluginVersionState.Active, packageHash, "spki-sha256:test"),
            },
            Transaction = new PluginTransactionInfo(
                txnId,
                TransactionState.Committed,
                serviceReady,
                startPhase,
                route,
                0,
                1,
                "T10"),
            Trust = new PluginTrustInfo(1, 1, DateTime.UtcNow),
            UpdatedAt = DateTime.UtcNow,
        };

        return store.Commit(new StateCasRequest
        {
            PluginId = pluginId,
            ExpectedGeneration = 0,
            ExpectedRevision = 0,
            ExpectedTxnId = "bootstrap",
            ExpectedCommittedVersion = ExpectedValue<string?>.MustBeNull,
            ExpectedPackageHash = ExpectedValue<string?>.MustBeNull,
            ExpectedStartPhase = ExpectedValue<string?>.MustBeNull,
            ExpectedRoutePublication = ExpectedValue<string?>.MustBeNull,
            Next = next,
            JournalEvent = journalEvent,
        });
    }

    public static StateCommitResult CommitServiceReady(
        StateStore store,
        string pluginId,
        string journalEvent = JournalEvents.ServiceReady)
    {
        var read = store.ReadAuthoritativeState(new PluginId(pluginId));
        var current = read.Current;
        var next = current with
        {
            Revision = current.Revision + 1,
            Transaction = current.Transaction with
            {
                ServiceReady = true,
                RoutePublication = RoutePublication.Published,
                State = TransactionState.Committed,
            },
            UpdatedAt = DateTime.UtcNow,
            SnapshotHash = string.Empty,
        };

        return store.Commit(new StateCasRequest
        {
            PluginId = pluginId,
            ExpectedGeneration = current.Generation,
            ExpectedRevision = current.Revision,
            ExpectedTxnId = current.Transaction.Id,
            ExpectedCommittedVersion = ExpectedValue<string?>.EqualTo(current.CommittedActiveVersion),
            ExpectedPackageHash = ExpectedValue<string?>.EqualTo(current.CommittedPackageHash),
            ExpectedStartPhase = ExpectedValue<string?>.EqualTo(current.Transaction.StartPhase?.ToString()),
            ExpectedRoutePublication = ExpectedValue<string?>.EqualTo(
                current.Transaction.RoutePublication?.ToString()),
            Next = next,
            JournalEvent = journalEvent,
        });
    }

    public static StateCommitResult CommitNextVersion(
        StateStore store,
        string pluginId,
        string version,
        string packageHash,
        string manifestHash,
        string txnId,
        bool serviceReady = false,
        RoutePublication route = RoutePublication.None,
        StartPhase? startPhase = StartPhase.Starting,
        string journalEvent = JournalEvents.Committed)
    {
        var read = store.ReadAuthoritativeState(new PluginId(pluginId));
        var current = read.Current;
        var versions = new Dictionary<string, PluginVersionInfo>(current.Versions, StringComparer.Ordinal);
        if (current.CommittedActiveVersion is not null
            && versions.TryGetValue(current.CommittedActiveVersion, out var old))
        {
            versions[current.CommittedActiveVersion] = old with { State = PluginVersionState.Retained };
        }

        versions[version] = new PluginVersionInfo(PluginVersionState.Active, packageHash, "spki-sha256:test");

        var next = current with
        {
            Generation = current.Generation + 1,
            Revision = current.Revision + 1,
            CommittedActiveVersion = version,
            CommittedPackageHash = packageHash,
            CommittedManifestHash = manifestHash,
            PreviousGoodVersion = current.CommittedActiveVersion,
            CandidateVersion = null,
            PreTrialService = null,
            Versions = versions,
            Transaction = new PluginTransactionInfo(
                txnId,
                TransactionState.Committed,
                serviceReady,
                startPhase,
                route,
                current.Generation,
                current.Generation + 1,
                "T10"),
            UpdatedAt = DateTime.UtcNow,
            SnapshotHash = string.Empty,
        };

        return store.Commit(new StateCasRequest
        {
            PluginId = pluginId,
            ExpectedGeneration = current.Generation,
            ExpectedRevision = current.Revision,
            ExpectedTxnId = current.Transaction.Id,
            ExpectedCommittedVersion = ExpectedValue<string?>.EqualTo(current.CommittedActiveVersion),
            ExpectedPackageHash = ExpectedValue<string?>.EqualTo(current.CommittedPackageHash),
            ExpectedStartPhase = ExpectedValue<string?>.EqualTo(current.Transaction.StartPhase?.ToString()),
            ExpectedRoutePublication = ExpectedValue<string?>.EqualTo(
                current.Transaction.RoutePublication?.ToString()),
            Next = next,
            JournalEvent = journalEvent,
        });
    }
}

internal sealed record DriverResult(int ExitCode, string StandardOutput, string StandardError)
{
    public string Combined => StandardOutput + StandardError;
}

internal sealed record HandshakeInfo(
    string Point,
    int Pid,
    int Generation,
    long Revision,
    string TxnId,
    string FenceSlot,
    long FenceSequence,
    string SnapshotHash);

internal sealed record CrashChild(Process Process, string HandshakePath)
{
    public HandshakeInfo WaitForHandshake(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (Process.HasExited)
            {
                throw new InvalidOperationException(
                    $"Crash child exited before handshake with code {Process.ExitCode}.");
            }

            if (File.Exists(HandshakePath))
            {
                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllBytes(HandshakePath));
                    var root = document.RootElement;
                    return new HandshakeInfo(
                        root.GetProperty("point").GetString() ?? string.Empty,
                        root.GetProperty("pid").GetInt32(),
                        root.GetProperty("generation").GetInt32(),
                        root.GetProperty("revision").GetInt64(),
                        root.GetProperty("txnId").GetString() ?? string.Empty,
                        root.GetProperty("fenceSlot").GetString() ?? string.Empty,
                        root.GetProperty("fenceSequence").GetInt64(),
                        root.GetProperty("snapshotHash").GetString() ?? string.Empty);
                }
                catch (JsonException)
                {
                    // The parent may observe the handshake while the child is still finishing it.
                }
                catch (IOException)
                {
                }
            }

            Thread.Sleep(25);
        }

        throw new TimeoutException($"No handshake at '{HandshakePath}' within {timeout}.");
    }

    public void KillAndWait()
    {
        if (!Process.HasExited)
        {
            Process.Kill(entireProcessTree: true);
        }

        Process.WaitForExit(10_000);
        Process.Dispose();
    }
}

internal static class TestDriverClient
{
    private static readonly Lazy<string> DriverPath = new(ResolveDriver);

    public static string Path => DriverPath.Value;

    public static DriverResult Run(string storeRoot, TimeSpan timeout, params string[] arguments)
    {
        using var process = Start(storeRoot, arguments);
        var standardErrorTask = process.StandardError.ReadToEndAsync();
        var standardOutputTask = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit((int)timeout.TotalMilliseconds))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"Driver '{string.Join(' ', arguments)}' timed out after {timeout}.");
        }

        process.WaitForExit();
        return new DriverResult(
            process.ExitCode,
            standardOutputTask.GetAwaiter().GetResult(),
            standardErrorTask.GetAwaiter().GetResult());
    }

    public static CrashChild StartCrash(
        string storeRoot,
        string crashPoint,
        string handshakePath,
        params string[] arguments)
    {
        var all = arguments
            .Concat(new[] { "--crash-at", crashPoint, "--handshake", handshakePath })
            .ToArray();
        var process = Start(storeRoot, all);
        return new CrashChild(process, handshakePath);
    }

    public static Process StartRaw(string storeRoot, params string[] arguments) =>
        Start(storeRoot, arguments);

    private static Process Start(string storeRoot, string[] arguments)
    {
        var startInfo = new ProcessStartInfo(Path)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = storeRoot,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start HIS.Portal.TestDriver.");
    }

    private static string ResolveDriver()
    {
        var configured = Environment.GetEnvironmentVariable("HIS_PORTAL_S2_DRIVER");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
        {
            return configured;
        }

        // The test project references the driver with ReferenceOutputAssembly=false. That copies
        // the apphost/deps/runtimeconfig next to the test assembly but not the driver dll, so the
        // local copy is only usable when the managed assembly is present too.
        var local = System.IO.Path.Combine(AppContext.BaseDirectory, "HIS.Portal.TestDriver.exe");
        if (File.Exists(local)
            && File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, "HIS.Portal.TestDriver.dll")))
        {
            return local;
        }

        // Otherwise look for the sibling artifacts project directory. The artifacts layout is
        // <artifacts>/bin/<project>/<configuration>[/<tfm>]. Use only the configuration of this
        // test build: never fall back to a stale Debug driver from a Release run (or vice versa).
        var baseDirectory = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(
            System.IO.Path.DirectorySeparatorChar,
            System.IO.Path.AltDirectorySeparatorChar));
        var configuration = default(string);
        var binDirectory = default(DirectoryInfo);
        if (IsConfigurationName(baseDirectory.Name))
        {
            configuration = baseDirectory.Name;
            binDirectory = baseDirectory.Parent?.Parent;
        }
        else if (baseDirectory.Parent is not null && IsConfigurationName(baseDirectory.Parent.Name))
        {
            configuration = baseDirectory.Parent.Name;
            binDirectory = baseDirectory.Parent.Parent;
        }

        if (configuration is not null && binDirectory is not null)
        {
            foreach (var candidate in new[]
                     {
                         System.IO.Path.Combine(
                             binDirectory.FullName,
                             "HIS.Portal.TestDriver",
                             configuration,
                             "HIS.Portal.TestDriver.exe"),
                         System.IO.Path.Combine(
                             binDirectory.FullName,
                             "HIS.Portal.TestDriver",
                             configuration,
                             "net10.0",
                             "HIS.Portal.TestDriver.exe"),
                     })
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        throw new FileNotFoundException(
            "HIS.Portal.TestDriver.exe was not found for the current configuration. " +
            "Set HIS_PORTAL_S2_DRIVER or run run-s2-tests.ps1.");
    }

    private static bool IsConfigurationName(string name) =>
        string.Equals(name, "debug", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "release", StringComparison.OrdinalIgnoreCase);
}

internal static class StoreFingerprint
{
    public static string Capture(string root)
    {
        if (!Directory.Exists(root))
        {
            return "<missing>";
        }

        var builder = new StringBuilder();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            var relative = System.IO.Path.GetRelativePath(root, file).Replace('\\', '/');
            var bytes = File.ReadAllBytes(file);
            builder.Append(relative)
                .Append('|')
                .Append(Convert.ToHexString(SHA256.HashData(bytes)))
                .Append('\n');
        }

        return builder.ToString();
    }

    public static IReadOnlyList<string> Files(string root) =>
        Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Select(path => System.IO.Path.GetRelativePath(root, path).Replace('\\', '/'))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToList()
            : Array.Empty<string>();
}
