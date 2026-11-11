using System.Reflection;
using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.Runtime.Loading;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Routing;
using HIS.Portal.Updater.Loading;
using Xunit;

namespace HIS.Portal.Tests.Runtime;

/// <summary>
/// S3 R1 regressions: one lifecycle owner per plugin, bounded callbacks with cleanup, page-hold
/// admission revalidation and immutable verified material. These are the failure assertions written
/// before the R1 fix; they stay in the suite afterwards.
/// </summary>
public sealed class S3R1RegressionTests
{
    private static readonly PluginId Neutral = new(S3Lab.PluginId);

    [Fact]
    public async Task S3_R1_RestartAfterStop_DoesNotDeadlockAndReusesOneSlot()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r1-restart", lab.V1Package);
        await using var runtime = new PluginRuntime(committed.CreateProvider());

        Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);
        var stop = await runtime.StopAsync(Neutral);
        Assert.True(stop.Stopped, $"{stop.ReasonCode}: {stop.Detail}");
        Assert.Equal(PluginInstanceState.Stopped, runtime.GetState(Neutral));

        var restarted = await runtime.LoadAndStartAsync(Neutral).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(restarted.Started, $"{restarted.ReasonCode}: {restarted.Detail}");
        Assert.Equal(PluginInstanceState.Started, runtime.GetState(Neutral));
        Assert.Single(runtime.Diagnostics.Instances);
    }

    [Fact]
    public async Task S3_R1_ConcurrentStopEntries_RespectCanStopAndStopThePluginOnce()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r1-stop-owner", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);
        Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_BLOCK_STOP", "1");
        try
        {
            await using var runtime = new PluginRuntime(committed.CreateProvider());
            Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);

            var first = runtime.StopAsync(Neutral).AsTask();
            var second = runtime.StopAndUnloadAsync(Neutral).AsTask();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(first.Result.Stopped);
            Assert.False(second.Result.Unloaded);
            Assert.Equal(PluginInstanceState.Started, runtime.GetState(Neutral));
            Assert.Equal(0, S3Lab.ReadJournal(committed.JournalDirectory).Count(item => item.Event == "stopped"));
            Assert.Contains(S3Lab.ReadJournal(committed.JournalDirectory), item => item.Event == "can-stop-blocked");
            Assert.Empty(runtime.Diagnostics.Unloads);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_BLOCK_STOP", null);
        }
    }

    [Fact]
    public async Task S3_R1_CancelDuringInitialize_UnloadsAndLeavesNoRegisteredInstance()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r1-cancel-init", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);
        Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_DELAY_INIT_MS", "5000");
        try
        {
            await using var runtime = new PluginRuntime(committed.CreateProvider());
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            var load = runtime.LoadAndStartAsync(Neutral, cts.Token).AsTask();
            try
            {
                await load.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (OperationCanceledException)
            {
                // Either a cancellation result or an OperationCanceledException is acceptable, but
                // the runtime must not keep an instance/ALC registered as usable.
            }

            Assert.NotEqual(PluginInstanceState.Started, runtime.GetState(Neutral));
            await WaitUntilAsync(
                () => runtime.Diagnostics.Instances.Count == 0 && runtime.Diagnostics.Unloads.Count > 0,
                TimeSpan.FromSeconds(20));
            Assert.Empty(runtime.Diagnostics.Instances);
            Assert.Single(runtime.Diagnostics.Unloads);
            Assert.DoesNotContain(S3Lab.ReadJournal(committed.JournalDirectory), item => item.Event == "started");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_DELAY_INIT_MS", null);
        }
    }

    [Fact]
    public async Task S3_R1_StartTimeout_IsDiagnosableBlocksSecondStartAndDoesNotBlockOtherPlugins()
    {
        var lab = await S3Lab.GetAsync();
        var otherPackage = await lab.BuildPackageForPluginAsync(S3Lab.OtherPluginId, S3Lab.V1Version);
        var hanging = await lab.SeedAsync("r1-timeout", lab.V1Package);
        var healthy = await lab.SeedAsync("r1-timeout-other", otherPackage, S3Lab.V1Version, S3Lab.OtherPluginId);
        using var journal = lab.UseJournal(hanging.JournalDirectory);
        Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_HANG_START_MS", "5000");
        Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_HANG_PLUGIN", S3Lab.PluginId);
        try
        {
            var provider = new RoutingProvider(new Dictionary<string, IVerifiedLoadMaterialProvider>(StringComparer.Ordinal)
            {
                [S3Lab.PluginId] = hanging.CreateProvider(),
                [S3Lab.OtherPluginId] = healthy.CreateProvider(),
            });
            var options = new PluginRuntimeOptions
            {
                InitializeTimeout = TimeSpan.FromMilliseconds(500),
                StartTimeout = TimeSpan.FromMilliseconds(300),
                TransitionTimeout = TimeSpan.FromMilliseconds(800),
                CleanupTimeout = TimeSpan.FromSeconds(2),
            };
            await using var runtime = new PluginRuntime(provider, options: options);

            var timedOut = await runtime.LoadAndStartAsync(Neutral).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(timedOut.Started);
            Assert.Equal(PluginRuntimeReasonCodes.StartTimeout, timedOut.ReasonCode);
            Assert.NotEqual(PluginInstanceState.Started, runtime.GetState(Neutral));

            // The stuck instance keeps its lifecycle ownership: no concurrent second start.
            var second = await runtime.LoadAndStartAsync(Neutral).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(second.Started);
            Assert.Equal(PluginRuntimeReasonCodes.Busy, second.ReasonCode);

            // Another plugin is independent and still starts.
            var other = await runtime.LoadAndStartAsync(new PluginId(S3Lab.OtherPluginId)).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(other.Started, $"{other.ReasonCode}: {other.Detail}");
            Assert.Contains(S3Lab.ReadJournal(hanging.JournalDirectory), item => item.Event == "start-hanging");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_HANG_START_MS", null);
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_HANG_PLUGIN", null);
        }
    }

    [Fact]
    public async Task S3_R1_PageHoldAfterAuthoritativeStateChange_IsRejected()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r1-hold-stale", lab.V1Package);
        await using var runtime = new PluginRuntime(committed.CreateProvider());
        Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);

        await lab.CommitSecondVersionAsync(committed, lab.V2Package);

        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await runtime.AcquirePageHoldAsync(Neutral).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, runtime.Diagnostics.GetInstance(S3Lab.PluginId, S3Lab.V1Version)!.PageReferences);
    }

    [Fact]
    public void S3_R1_VerifiedMaterial_DoesNotExposeCallerMutableState()
    {
        var source = new byte[] { 1, 2, 3, 4 };
        var file = new VerifiedLoadFile("lib/net10.0/Sample.Private.dll", "sha256:not-used", source);
        source[0] = 99;
        Assert.Equal(1, file.OpenRead().ReadByte());

        var files = new List<VerifiedLoadFile> { file };
        var material = new VerifiedLoadMaterial(
            new PluginId("sample.immutable"),
            "1.0.0",
            "sha256:package",
            "manifest-hash",
            "{}",
            @"C:\lab\package.nupkg",
            @"C:\lab\versions\1.0.0",
            1,
            1,
            "snapshot-hash",
            "txn",
            true,
            "Published",
            DateTimeOffset.UtcNow,
            null,
            null,
            "sha256:fingerprint",
            file,
            files);

        files.Add(file);
        Assert.Single(material.Files);

        var materialFiles = material.Files as IList<VerifiedLoadFile>;
        Assert.NotNull(materialFiles);
        Assert.Throws<NotSupportedException>(() => materialFiles!.Add(file));

        // The load material must not expose a mutable byte view at all.
        Assert.Null(typeof(VerifiedLoadFile).GetProperty("Content"));
        Assert.Null(typeof(VerifiedLoadFile).GetProperty("Bytes"));
    }

    [Fact]
    public async Task S3_R1_PrivateAssemblyIdentityMismatch_IsRejectedExplicitly()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r1-private-identity", lab.V1Package);
        var material = (await committed.CreateProvider().ResolveAsync(Neutral)).Material!;

        var sdkBytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "HIS.Portal.SDK.dll"));
        var replaced = material.Files
            .Select(item => item.RelativePath.EndsWith("Neutral.Private.Helper.dll", StringComparison.OrdinalIgnoreCase)
                ? new VerifiedLoadFile(item.RelativePath, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(sdkBytes)), sdkBytes)
                : item)
            .ToArray();
        var forged = new VerifiedLoadMaterial(
            material.PluginId,
            material.Version,
            material.PackageHash,
            material.ManifestHash,
            material.ManifestJson,
            material.PackagePath,
            material.VersionDirectory,
            material.Generation,
            material.Revision,
            material.SnapshotHash,
            material.TransactionId,
            material.ServiceReady,
            material.RoutePublication,
            material.VerifiedAt,
            material.TrustSequence,
            material.RevocationSequence,
            material.DirectoryFingerprint,
            material.Entry,
            replaced);

        var attempt = await PluginLoader.LoadAsync(forged, "r1-identity-alc");
        if (attempt.Loaded)
        {
            var exception = await Record.ExceptionAsync(async () => await attempt.Plugin!.Instance.StartAsync(CancellationToken.None));
            Assert.NotNull(exception);
            Assert.Contains("identity", exception!.GetBaseException().Message, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            // The base type is resolved while loading the entry type, so the identity mismatch may be
            // reported by the loader before Start; either way it must be explicit and fail closed.
            Assert.Contains("identity", attempt.Detail, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task S3_R1_SharedContractAssemblyWrongVersion_IsRejected()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r1-shared-identity", lab.V1Package);
        var material = (await committed.CreateProvider().ResolveAsync(Neutral)).Material!;
        var attempt = await PluginLoader.LoadAsync(material, "r1-shared-alc");
        Assert.True(attempt.Loaded, attempt.Detail);

        var hostSdk = attempt.Plugin!.Context.LoadFromAssemblyName(new AssemblyName("HIS.Portal.SDK"));
        Assert.Same(System.Runtime.Loader.AssemblyLoadContext.Default, System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(hostSdk));

        var exception = Record.Exception(() =>
            attempt.Plugin.Context.LoadFromAssemblyName(new AssemblyName("HIS.Portal.SDK, Version=9.9.9.9")));
        Assert.NotNull(exception);
    }

    [Fact]
    public async Task S3_R1_ConcurrentLoads_StartTheInstanceOnce()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r1-concurrent-load", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);
        await using var runtime = new PluginRuntime(committed.CreateProvider());

        var results = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => runtime.LoadAndStartAsync(Neutral).AsTask()))
            .WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(1, results.Count(result => result.Started));
        Assert.All(results.Where(result => !result.Started), result =>
            Assert.Contains(result.ReasonCode, new[] { PluginRuntimeReasonCodes.AlreadyRunning, PluginRuntimeReasonCodes.Busy }));
        Assert.Equal(1, S3Lab.ReadJournal(committed.JournalDirectory).Count(item => item.Event == "started"));
        Assert.Single(runtime.Diagnostics.Instances);
    }

    [Fact]
    public async Task S3_R1_AutoStopOnLastPage_HonoursCanStop()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r1-autostop-canstop", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);
        Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_BLOCK_STOP", "1");
        try
        {
            await using var runtime = new PluginRuntime(committed.CreateProvider());
            Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);
            var hold = await runtime.AcquirePageHoldAsync(Neutral);
            await hold.DisposeAsync();

            await Task.Delay(600);
            Assert.Equal(PluginInstanceState.Started, runtime.GetState(Neutral));
            Assert.Empty(runtime.Diagnostics.Unloads);
            Assert.Contains(S3Lab.ReadJournal(committed.JournalDirectory), item => item.Event == "can-stop-blocked");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_BLOCK_STOP", null);
        }
    }

    [Fact]
    public async Task S3_R1_StopAll_StopsEveryPluginIndependently()
    {
        var lab = await S3Lab.GetAsync();
        var otherPackage = await lab.BuildPackageForPluginAsync(S3Lab.OtherPluginId, S3Lab.V1Version);
        var first = await lab.SeedAsync("r1-stopall-a", lab.V1Package);
        var second = await lab.SeedAsync("r1-stopall-b", otherPackage, S3Lab.V1Version, S3Lab.OtherPluginId);
        var provider = new RoutingProvider(new Dictionary<string, IVerifiedLoadMaterialProvider>(StringComparer.Ordinal)
        {
            [S3Lab.PluginId] = first.CreateProvider(),
            [S3Lab.OtherPluginId] = second.CreateProvider(),
        });
        await using var runtime = new PluginRuntime(provider);
        Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);
        Assert.True((await runtime.LoadAndStartAsync(new PluginId(S3Lab.OtherPluginId))).Started);

        await runtime.StopAllAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Null(runtime.GetState(Neutral));
        Assert.Null(runtime.GetState(new PluginId(S3Lab.OtherPluginId)));
        Assert.Equal(2, runtime.Diagnostics.Unloads.Count);
    }
    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            await Task.Delay(50);
        }

        Assert.True(condition());
    }

    private sealed class RoutingProvider(IReadOnlyDictionary<string, IVerifiedLoadMaterialProvider> providers) : IVerifiedLoadMaterialProvider
    {
        public ValueTask<LoadMaterialResult> ResolveAsync(PluginId pluginId, CancellationToken cancellationToken = default) =>
            providers[pluginId.Value].ResolveAsync(pluginId, cancellationToken);

        public ValueTask<LoadMaterialValidation> ValidateStillCurrentAsync(VerifiedLoadMaterial material, CancellationToken cancellationToken = default) =>
            providers[material.PluginId.Value].ValidateStillCurrentAsync(material, cancellationToken);
    }
}






