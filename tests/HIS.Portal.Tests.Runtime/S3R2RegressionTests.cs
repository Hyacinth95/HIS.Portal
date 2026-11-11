using System.Diagnostics;
using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Routing;
using HIS.Portal.Updater.Loading;
using Xunit;

namespace HIS.Portal.Tests.Runtime;

/// <summary>
/// S3 R2 regressions: instance-bound late work, real Dispose drain, stop/unload state distinction,
/// unload-pending suppression, and bounded callbacks that start from the synchronous segment. Each
/// test clears its own environment switches and waits for its late callback before finishing.
/// </summary>
public sealed class S3R2RegressionTests
{
    private static readonly PluginId Neutral = new(S3Lab.PluginId);
    private static readonly PluginId Other = new(S3Lab.OtherPluginId);

    [Fact]
    public async Task S3_R2_AutoStopTask_IsBoundToTheOriginalInstance()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r2-autostop-identity", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);
        var options = new PluginRuntimeOptions { AutoStopStartDelay = TimeSpan.FromMilliseconds(500) };
        var runtime = new PluginRuntime(committed.CreateProvider(), options: options);
        try
        {
            Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);
            var hold = await runtime.AcquirePageHoldAsync(Neutral);
            await hold.DisposeAsync();

            // The delayed auto-stop request belongs to the first instance. Replace it before the
            // request runs; the request must be dropped rather than stopping the new instance.
            var firstUnload = await runtime.StopAndUnloadAsync(Neutral);
            Assert.True(firstUnload.Unloaded, firstUnload.Detail);
            var second = await runtime.LoadAndStartAsync(Neutral);
            Assert.True(second.Started, second.Detail);

            await Task.Delay(900);
            Assert.Equal(PluginInstanceState.Started, runtime.GetState(Neutral));
            Assert.Single(runtime.Diagnostics.Instances);
            Assert.Equal(1, S3Lab.ReadJournal(committed.JournalDirectory).Count(item => item.Event == "stopped"));
            Assert.Contains(runtime.Diagnostics.Events, item => item.Event == "auto-stop-stale");
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task S3_R2_Dispose_StopsAndUnloadsTheStartedInstance_AndIsIdempotent()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r2-dispose", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);

        var runtime = new PluginRuntime(committed.CreateProvider());
        Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);

        await runtime.DisposeAsync();
        var observation = runtime.Diagnostics.Unloads.Single();
        Assert.True(observation.Unloaded, observation.Detail);
        Assert.False(observation.Pending);
        Assert.Equal(1, S3Lab.ReadJournal(committed.JournalDirectory).Count(item => item.Event == "stopped"));
        Assert.Null(runtime.GetState(Neutral));

        // Concurrent/repeated dispose calls are harmless and do not re-run the lifecycle.
        await Task.WhenAll(runtime.DisposeAsync().AsTask(), runtime.DisposeAsync().AsTask());
        Assert.Single(runtime.Diagnostics.Unloads);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await runtime.StopAllAsync());
    }

    [Fact]
    public async Task S3_R2_Dispose_RefusedStopDoesNotBlockOtherInstances()
    {
        using var env = new EnvScope();
        env.Set("HIS_PORTAL_FIXTURE_BLOCK_STOP", "1");
        env.Set("HIS_PORTAL_FIXTURE_BLOCK_STOP_PLUGIN", S3Lab.PluginId);

        var lab = await S3Lab.GetAsync();
        var otherPackage = await lab.BuildPackageForPluginAsync(S3Lab.OtherPluginId, S3Lab.V1Version);
        var neutral = await lab.SeedAsync("r2-dispose-refuse-neutral", lab.V1Package);
        var other = await lab.SeedAsync("r2-dispose-refuse-other", otherPackage, S3Lab.V1Version, S3Lab.OtherPluginId);
        var provider = new RoutingProvider(new Dictionary<string, IVerifiedLoadMaterialProvider>(StringComparer.Ordinal)
        {
            [S3Lab.PluginId] = neutral.CreateProvider(),
            [S3Lab.OtherPluginId] = other.CreateProvider(),
        });

        var runtime = new PluginRuntime(provider);
        Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);
        Assert.True((await runtime.LoadAndStartAsync(Other)).Started);

        await runtime.DisposeAsync();

        Assert.Equal(PluginInstanceState.Started, runtime.GetState(Neutral));
        Assert.Null(runtime.GetState(Other));
        Assert.Single(runtime.Diagnostics.Unloads);
        Assert.Contains(runtime.Diagnostics.Events, item => item.Event == "drain-result" && item.Detail.Contains("unloaded=False"));
    }

    [Fact]
    public async Task S3_R2_ConcurrentLoadAndDispose_DoesNotPublishAStartedInstance()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r2-concurrent-dispose", lab.V1Package);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new GatedProvider(committed.CreateProvider(), gate);
        var runtime = new PluginRuntime(provider);

        var load = runtime.LoadAndStartAsync(Neutral).AsTask();
        await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await runtime.DisposeAsync();
        gate.SetResult();
        var result = await load.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(result.Started);
        Assert.Null(runtime.GetState(Neutral));
        Assert.Empty(runtime.Diagnostics.Unloads);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await runtime.LoadAndStartAsync(Neutral));
    }

    [Fact]
    public async Task S3_R2_StopFailure_RetainsOwnershipAndRetryFollowsTheContract()
    {
        using var env = new EnvScope();
        env.Set("HIS_PORTAL_FIXTURE_STOP_THROW", "1");

        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r2-stop-failure", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);
        var runtime = new PluginRuntime(committed.CreateProvider());
        try
        {
            Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);
            var failed = await runtime.StopAndUnloadAsync(Neutral);
            Assert.False(failed.Unloaded);
            Assert.False(failed.Pending);
            Assert.Equal(PluginInstanceState.Faulted, runtime.GetState(Neutral));
            Assert.Empty(runtime.Diagnostics.Unloads);

            var direct = await runtime.UnloadAsync(Neutral);
            Assert.False(direct.Unloaded);
            Assert.Contains("StopRequired", direct.Detail);
            Assert.Empty(runtime.Diagnostics.Unloads);

            var retry = await runtime.LoadAndStartAsync(Neutral);
            Assert.False(retry.Started);
            Assert.Equal(PluginRuntimeReasonCodes.StopFailed, retry.ReasonCode);
            Assert.Equal(PluginInstanceState.Faulted, runtime.GetState(Neutral));

            env.Set("HIS_PORTAL_FIXTURE_STOP_THROW", null);
            var recovered = await runtime.LoadAndStartAsync(Neutral);
            Assert.True(recovered.Started, recovered.Detail);
            Assert.Equal(1, S3Lab.ReadJournal(committed.JournalDirectory).Count(item => item.Event == "stopped"));
            Assert.Equal(2, S3Lab.ReadJournal(committed.JournalDirectory).Count(item => item.Event == "started"));
            Assert.Single(runtime.Diagnostics.Instances);
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task S3_R2_CanStopFailure_IsRetryableAndNeverUnloadsImplicitly()
    {
        using var env = new EnvScope();
        env.Set("HIS_PORTAL_FIXTURE_CAN_STOP_THROW", "1");

        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r2-canstop-failure", lab.V1Package);
        var runtime = new PluginRuntime(committed.CreateProvider());
        try
        {
            Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);
            var failed = await runtime.StopAndUnloadAsync(Neutral);
            Assert.False(failed.Unloaded);
            Assert.Equal(PluginInstanceState.Faulted, runtime.GetState(Neutral));
            Assert.Empty(runtime.Diagnostics.Unloads);

            env.Set("HIS_PORTAL_FIXTURE_CAN_STOP_THROW", null);
            var retry = await runtime.StopAndUnloadAsync(Neutral);
            Assert.True(retry.Unloaded, retry.Detail);
            Assert.Single(runtime.Diagnostics.Unloads);
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task S3_R2_CanStopTimeout_RetainsTheInstanceAndCanBeRetried()
    {
        using var env = new EnvScope();
        env.Set("HIS_PORTAL_FIXTURE_CAN_STOP_HANG_MS", "1000");

        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r2-canstop-timeout", lab.V1Package);
        var options = new PluginRuntimeOptions
        {
            CanStopTimeout = TimeSpan.FromMilliseconds(200),
            TransitionTimeout = TimeSpan.FromSeconds(5),
        };
        var runtime = new PluginRuntime(committed.CreateProvider(), options: options);
        try
        {
            Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);
            var timedOut = await runtime.StopAndUnloadAsync(Neutral);
            Assert.False(timedOut.Unloaded);
            Assert.True(timedOut.Pending);
            Assert.Empty(runtime.Diagnostics.Unloads);

            await Task.Delay(1200);
            Assert.Equal(PluginInstanceState.Faulted, runtime.GetState(Neutral));
            Assert.Empty(runtime.Diagnostics.Unloads);

            env.Set("HIS_PORTAL_FIXTURE_CAN_STOP_HANG_MS", null);
            var retry = await runtime.StopAndUnloadAsync(Neutral);
            Assert.True(retry.Unloaded, retry.Detail);
            Assert.Single(runtime.Diagnostics.Unloads);
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task S3_R2_StopTimeout_LateSuccessIsConfirmedBeforeUnload()
    {
        using var env = new EnvScope();
        env.Set("HIS_PORTAL_FIXTURE_STOP_HANG_MS", "1500");

        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r2-stop-timeout", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);
        var options = new PluginRuntimeOptions
        {
            StopTimeout = TimeSpan.FromMilliseconds(200),
            TransitionTimeout = TimeSpan.FromSeconds(5),
            UnloadGcAttempts = 10,
        };
        var runtime = new PluginRuntime(committed.CreateProvider(), options: options);
        try
        {
            Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);
            var pending = await runtime.StopAndUnloadAsync(Neutral);
            Assert.True(pending.Pending, pending.Detail);
            Assert.False(pending.Unloaded);
            Assert.Empty(runtime.Diagnostics.Unloads);

            await WaitUntilAsync(
                () => runtime.Diagnostics.Unloads.Count == 1,
                TimeSpan.FromSeconds(10));
            Assert.True(runtime.Diagnostics.Unloads.Single().Unloaded);
            Assert.Equal(1, S3Lab.ReadJournal(committed.JournalDirectory).Count(item => item.Event == "stopped"));
            Assert.Null(runtime.GetState(Neutral));
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task S3_R2_LateStartSuccess_IsControlledStoppedBeforeUnload()
    {
        using var env = new EnvScope();
        env.Set("HIS_PORTAL_FIXTURE_HANG_START_MS", "1200");
        env.Set("HIS_PORTAL_FIXTURE_HANG_PLUGIN", S3Lab.PluginId);

        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r2-late-start", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);
        var options = new PluginRuntimeOptions
        {
            StartTimeout = TimeSpan.FromMilliseconds(200),
            CanStopTimeout = TimeSpan.FromSeconds(2),
            StopTimeout = TimeSpan.FromSeconds(2),
            TransitionTimeout = TimeSpan.FromSeconds(5),
        };
        var runtime = new PluginRuntime(committed.CreateProvider(), options: options);
        try
        {
            var timedOut = await runtime.LoadAndStartAsync(Neutral);
            Assert.False(timedOut.Started);
            Assert.Equal(PluginRuntimeReasonCodes.StartTimeout, timedOut.ReasonCode);
            Assert.NotEqual(PluginInstanceState.Started, runtime.GetState(Neutral));
            Assert.Empty(runtime.Diagnostics.Unloads);

            await WaitUntilAsync(
                () => S3Lab.ReadJournal(committed.JournalDirectory).Any(item => item.Event == "stopped"),
                TimeSpan.FromSeconds(10));
            await WaitUntilAsync(() => runtime.Diagnostics.Unloads.Count == 1, TimeSpan.FromSeconds(10));

            Assert.True(runtime.Diagnostics.Unloads.Single().Unloaded);
            Assert.Null(runtime.GetState(Neutral));
            Assert.Contains(runtime.Diagnostics.Events, item => item.Event == "callback-returned");
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task S3_R2_StartTimeout_DoesNotBlockOnSyncSegmentOrCancellationCallback()
    {
        using var env = new EnvScope();
        env.Set("HIS_PORTAL_FIXTURE_SYNC_START_MS", "3000");
        env.Set("HIS_PORTAL_FIXTURE_CANCEL_CALLBACK_MS", "3000");
        env.Set("HIS_PORTAL_FIXTURE_SYNC_PLUGIN", S3Lab.PluginId);

        var lab = await S3Lab.GetAsync();
        var otherPackage = await lab.BuildPackageForPluginAsync(S3Lab.OtherPluginId, S3Lab.V1Version);
        var neutral = await lab.SeedAsync("r2-sync-start", lab.V1Package);
        var second = await lab.SeedAsync("r2-sync-start-other", otherPackage, S3Lab.V1Version, S3Lab.OtherPluginId);
        var provider = new RoutingProvider(new Dictionary<string, IVerifiedLoadMaterialProvider>(StringComparer.Ordinal)
        {
            [S3Lab.PluginId] = neutral.CreateProvider(),
            [S3Lab.OtherPluginId] = second.CreateProvider(),
        });
        var options = new PluginRuntimeOptions
        {
            StartTimeout = TimeSpan.FromMilliseconds(300),
            CanStopTimeout = TimeSpan.FromSeconds(1),
            StopTimeout = TimeSpan.FromSeconds(1),
            TransitionTimeout = TimeSpan.FromSeconds(3),
        };
        var runtime = new PluginRuntime(provider, options: options);
        try
        {
            var watch = Stopwatch.StartNew();
            var timedOut = await runtime.LoadAndStartAsync(Neutral);
            watch.Stop();
            Assert.False(timedOut.Started);
            Assert.Equal(PluginRuntimeReasonCodes.StartTimeout, timedOut.ReasonCode);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"the synchronous start segment blocked for {watch.Elapsed}");

            var other = await runtime.LoadAndStartAsync(Other).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(other.Started, other.Detail);

            await WaitUntilAsync(
                () => runtime.Diagnostics.Unloads.Any(item => item.PluginId == S3Lab.PluginId),
                TimeSpan.FromSeconds(15));
            Assert.NotEqual(PluginInstanceState.Started, runtime.GetState(Neutral));
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task S3_R2_SyncInitializeTimeout_IsBoundedAndOtherPluginsContinue()
    {
        using var env = new EnvScope();
        env.Set("HIS_PORTAL_FIXTURE_SYNC_INIT_MS", "2000");
        env.Set("HIS_PORTAL_FIXTURE_SYNC_PLUGIN", S3Lab.PluginId);

        var lab = await S3Lab.GetAsync();
        var otherPackage = await lab.BuildPackageForPluginAsync(S3Lab.OtherPluginId, S3Lab.V1Version);
        var neutral = await lab.SeedAsync("r2-sync-init", lab.V1Package);
        var second = await lab.SeedAsync("r2-sync-init-other", otherPackage, S3Lab.V1Version, S3Lab.OtherPluginId);
        var provider = new RoutingProvider(new Dictionary<string, IVerifiedLoadMaterialProvider>(StringComparer.Ordinal)
        {
            [S3Lab.PluginId] = neutral.CreateProvider(),
            [S3Lab.OtherPluginId] = second.CreateProvider(),
        });
        var options = new PluginRuntimeOptions
        {
            InitializeTimeout = TimeSpan.FromMilliseconds(200),
            TransitionTimeout = TimeSpan.FromSeconds(3),
        };
        var runtime = new PluginRuntime(provider, options: options);
        try
        {
            var watch = Stopwatch.StartNew();
            var timedOut = await runtime.LoadAndStartAsync(Neutral);
            watch.Stop();
            Assert.False(timedOut.Started);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"InitializeAsync blocked for {watch.Elapsed}");

            var other = await runtime.LoadAndStartAsync(Other).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(other.Started, other.Detail);
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task S3_R2_FactoryCancelledByPlugin_IsCleanedUpAndRestartable()
    {
        using var env = new EnvScope();
        env.Set("HIS_PORTAL_FIXTURE_FACTORY_CANCEL", "1");

        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r2-factory-cancel", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);
        var runtime = new PluginRuntime(committed.CreateProvider());
        try
        {
            var result = await runtime.LoadAndStartAsync(Neutral);
            Assert.False(result.Started);
            Assert.Equal(PluginRuntimeReasonCodes.PageFactoryMissing, result.ReasonCode);
            Assert.Contains("cancelled", result.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.Null(runtime.GetState(Neutral));
            Assert.Empty(runtime.Diagnostics.Instances);
            Assert.Single(runtime.Diagnostics.Unloads);
            Assert.Equal(1, S3Lab.ReadJournal(committed.JournalDirectory).Count(item => item.Event == "stopped"));

            env.Set("HIS_PORTAL_FIXTURE_FACTORY_CANCEL", null);
            var restarted = await runtime.LoadAndStartAsync(Neutral);
            Assert.True(restarted.Started, restarted.Detail);
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task S3_R2_SyncFactoryTimeout_IsBoundedAndOtherPluginsContinue()
    {
        using var env = new EnvScope();
        env.Set("HIS_PORTAL_FIXTURE_SYNC_FACTORY_MS", "2000");
        env.Set("HIS_PORTAL_FIXTURE_SYNC_PLUGIN", S3Lab.PluginId);

        var lab = await S3Lab.GetAsync();
        var otherPackage = await lab.BuildPackageForPluginAsync(S3Lab.OtherPluginId, S3Lab.V1Version);
        var neutral = await lab.SeedAsync("r2-sync-factory", lab.V1Package);
        var second = await lab.SeedAsync("r2-sync-factory-other", otherPackage, S3Lab.V1Version, S3Lab.OtherPluginId);
        var provider = new RoutingProvider(new Dictionary<string, IVerifiedLoadMaterialProvider>(StringComparer.Ordinal)
        {
            [S3Lab.PluginId] = neutral.CreateProvider(),
            [S3Lab.OtherPluginId] = second.CreateProvider(),
        });
        var options = new PluginRuntimeOptions
        {
            FactoryTimeout = TimeSpan.FromMilliseconds(200),
            TransitionTimeout = TimeSpan.FromSeconds(3),
        };
        var runtime = new PluginRuntime(provider, options: options);
        try
        {
            var watch = Stopwatch.StartNew();
            var timedOut = await runtime.LoadAndStartAsync(Neutral);
            watch.Stop();
            Assert.False(timedOut.Started);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"CreatePageFactory blocked for {watch.Elapsed}");

            var other = await runtime.LoadAndStartAsync(Other).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(other.Started, other.Detail);
            await WaitUntilAsync(
                () => runtime.Diagnostics.Unloads.Any(item => item.PluginId == S3Lab.PluginId),
                TimeSpan.FromSeconds(10));
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task S3_R2_UnloadPending_SuppressesSameVersionReloadUntilCollected()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r2-unload-pending", lab.V1Package);
        var runtime = new PluginRuntime(committed.CreateProvider());
        try
        {
            Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);
            var retained = RetainInstance(runtime);
            var pending = await runtime.StopAndUnloadAsync(Neutral);
            Assert.True(pending.Pending, pending.Detail);
            Assert.True(runtime.IsUnloadPending(Neutral, S3Lab.V1Version));

            var blocked = await runtime.LoadAndStartAsync(Neutral);
            Assert.False(blocked.Started);
            Assert.Equal(PluginRuntimeReasonCodes.UnloadPending, blocked.ReasonCode);
            Assert.True(File.Exists(Path.Combine(
                committed.VersionDirectory!,
                S3Lab.EntryRelativeV1.Replace('/', Path.DirectorySeparatorChar))));

            GC.KeepAlive(retained);
            retained = null;
            for (var attempt = 0; attempt < 100 && runtime.IsUnloadPending(Neutral, S3Lab.V1Version); attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                await Task.Delay(50);
            }

            Assert.False(runtime.IsUnloadPending(Neutral, S3Lab.V1Version));
            var reloaded = await runtime.LoadAndStartAsync(Neutral);
            Assert.True(reloaded.Started, reloaded.Detail);
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task S3_R2_PageReferences_ConcurrentAcquireReleaseHasNoLostCount()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r2-page-refs", lab.V1Package);
        var runtime = new PluginRuntime(committed.CreateProvider()) { AutoStopOnLastPageRelease = false };
        try
        {
            Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);
            var tasks = Enumerable.Range(0, 12).Select(async _ =>
            {
                var hold = await runtime.AcquirePageHoldAsync(Neutral);
                await Task.Delay(10);
                await hold.DisposeAsync();
            });
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal(0, runtime.Diagnostics.GetInstance(S3Lab.PluginId, S3Lab.V1Version)!.PageReferences);
            Assert.Equal(PluginInstanceState.Started, runtime.GetState(Neutral));
            Assert.Empty(runtime.Diagnostics.Unloads);
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    private static object RetainInstance(PluginRuntime runtime)
    {
        Assert.True(runtime.TryGetLoadedPlugin(Neutral, out var loaded));
        return loaded!.Instance;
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

    private sealed class EnvScope : IDisposable
    {
        private readonly Dictionary<string, string?> _values = new(StringComparer.Ordinal);

        public void Set(string name, string? value)
        {
            if (!_values.ContainsKey(name))
                _values[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose()
        {
            foreach (var (name, value) in _values)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    private sealed class RoutingProvider(IReadOnlyDictionary<string, IVerifiedLoadMaterialProvider> providers) : IVerifiedLoadMaterialProvider
    {
        public ValueTask<LoadMaterialResult> ResolveAsync(PluginId pluginId, CancellationToken cancellationToken = default) =>
            providers[pluginId.Value].ResolveAsync(pluginId, cancellationToken);

        public ValueTask<LoadMaterialValidation> ValidateStillCurrentAsync(VerifiedLoadMaterial material, CancellationToken cancellationToken = default) =>
            providers[material.PluginId.Value].ValidateStillCurrentAsync(material, cancellationToken);
    }

    private sealed class GatedProvider(IVerifiedLoadMaterialProvider inner, TaskCompletionSource gate) : IVerifiedLoadMaterialProvider
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<LoadMaterialResult> ResolveAsync(PluginId pluginId, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await gate.Task.WaitAsync(cancellationToken);
            return await inner.ResolveAsync(pluginId, cancellationToken);
        }

        public ValueTask<LoadMaterialValidation> ValidateStillCurrentAsync(VerifiedLoadMaterial material, CancellationToken cancellationToken = default) =>
            inner.ValidateStillCurrentAsync(material, cancellationToken);
    }
}


