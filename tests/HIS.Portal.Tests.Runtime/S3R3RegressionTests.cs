using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Routing;
using HIS.Portal.Updater.Loading;
using Xunit;

namespace HIS.Portal.Tests.Runtime;

/// <summary>
/// S3 R3 regressions: a transition waiter never removes another owner's slot, and a repeated unload
/// with no live slot must report a live PendingUnload as Pending (with its ALC identity) until the
/// weak reference is collected. These assertions are intentionally observable through the public
/// GetState/Diagnostics surface; no production test hook is added.
/// </summary>
public sealed class S3R3RegressionTests
{
    private static readonly PluginId Neutral = new(S3Lab.PluginId);

    [Theory]
    [InlineData("cancel")]
    [InlineData("timeout")]
    public async Task S3_R3_TransitionWaiter_DoesNotRemoveTheOwnersSlot(string mode)
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync($"r3-waiter-{mode}", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);
        var options = new PluginRuntimeOptions
        {
            UnloadGcAttempts = 80,
            TransitionTimeout = TimeSpan.FromMilliseconds(300),
        };
        var runtime = new PluginRuntime(committed.CreateProvider(), options: options);
        try
        {
            Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);
            var retained = RetainInstance(runtime);

            var unloadTask = runtime.StopAndUnloadAsync(Neutral).AsTask();
            await WaitUntilAsync(() => runtime.GetState(Neutral) == PluginInstanceState.Unloaded, TimeSpan.FromSeconds(5));

            PluginLoadResult waiter;
            if (mode == "cancel")
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
                waiter = await runtime.LoadAndStartAsync(Neutral, cts.Token);
            }
            else
            {
                waiter = await runtime.LoadAndStartAsync(Neutral);
            }

            Assert.False(waiter.Started);
            // The unload owner set State=Unloaded before its (retained) weak-reference observation.
            // The waiter must not remove that current slot while the owner is still publishing the
            // pending record; otherwise the next lookup would be null.
            Assert.NotNull(runtime.GetState(Neutral));

            // Same window: a second load must not find a fresh slot and start a second instance.
            var concurrent = await runtime.LoadAndStartAsync(Neutral);
            Assert.False(concurrent.Started);
            Assert.NotEqual(PluginInstanceState.Started, runtime.GetState(Neutral));
            Assert.Equal(1, S3Lab.ReadJournal(committed.JournalDirectory).Count(item => item.Event == "started"));

            var unload = await unloadTask.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(unload.Pending, unload.Detail);
            Assert.True(runtime.IsUnloadPending(Neutral, S3Lab.V1Version));
            Assert.Equal(1, S3Lab.ReadJournal(committed.JournalDirectory).Count(item => item.Event == "stopped"));
            GC.KeepAlive(retained);
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task S3_R3_RepeatedUnload_ReportsLivePendingWithTheSameAlcIdentity()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r3-repeat-pending", lab.V1Package);
        var runtime = new PluginRuntime(committed.CreateProvider());
        try
        {
            Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);
            var retained = RetainInstance(runtime);

            var first = await runtime.StopAndUnloadAsync(Neutral);
            Assert.True(first.Pending, first.Detail);
            Assert.True(first.AlcId > 0);
            Assert.False(string.IsNullOrWhiteSpace(first.AlcName));

            var repeatedStop = await runtime.StopAndUnloadAsync(Neutral);
            Assert.True(repeatedStop.Pending);
            Assert.False(repeatedStop.Unloaded);
            Assert.Equal(first.AlcId, repeatedStop.AlcId);
            Assert.Equal(first.AlcName, repeatedStop.AlcName);

            var repeatedUnload = await runtime.UnloadAsync(Neutral);
            Assert.True(repeatedUnload.Pending);
            Assert.False(repeatedUnload.Unloaded);
            Assert.Equal(first.AlcId, repeatedUnload.AlcId);
            Assert.Equal(first.AlcName, repeatedUnload.AlcName);

            var blockedLoad = await runtime.LoadAndStartAsync(Neutral);
            Assert.Equal(PluginRuntimeReasonCodes.UnloadPending, blockedLoad.ReasonCode);

            GC.KeepAlive(retained);
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    [Fact]
    public async Task S3_R3_CollectedPending_RepeatedPublicUnloadReportsCompleted()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r3-collected-pending", lab.V1Package);
        var runtime = new PluginRuntime(committed.CreateProvider());
        try
        {
            Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);
            var retained = RetainInstance(runtime);
            var pending = await runtime.StopAndUnloadAsync(Neutral);
            Assert.True(pending.Pending, pending.Detail);

            GC.KeepAlive(retained);
            retained = null;
            await WaitForReclaimedAsync(runtime, S3Lab.V1Version);

            var completedStop = await runtime.StopAndUnloadAsync(Neutral);
            Assert.True(completedStop.Unloaded);
            Assert.False(completedStop.Pending);
            var completedUnload = await runtime.UnloadAsync(Neutral);
            Assert.True(completedUnload.Unloaded);
            Assert.False(completedUnload.Pending);
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }
    [Fact]
    public async Task S3_R3_PendingAcrossVersions_IsPreservedAndPrunedIndependently()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r3-pending-versions", lab.V1Package);
        var runtime = new PluginRuntime(committed.CreateProvider());
        try
        {
            Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);
            var retained = RetainInstance(runtime);
            var pendingV1 = await runtime.StopAndUnloadAsync(Neutral);
            Assert.True(pendingV1.Pending, pendingV1.Detail);

            await lab.CommitSecondVersionAsync(committed, lab.V2Package);
            var v2 = await runtime.LoadAndStartAsync(Neutral);
            Assert.True(v2.Started, v2.Detail);
            var retainedV2 = RetainInstance(runtime);
            var pendingV2 = await runtime.StopAndUnloadAsync(Neutral);
            Assert.True(pendingV2.Pending, pendingV2.Detail);

            Assert.True(runtime.IsUnloadPending(Neutral, S3Lab.V1Version));
            Assert.True(runtime.IsUnloadPending(Neutral, S3Lab.V2Version));

            GC.KeepAlive(retained);
            retained = null;
            await WaitForReclaimedAsync(runtime, S3Lab.V1Version);
            Assert.False(runtime.IsUnloadPending(Neutral, S3Lab.V1Version));
            Assert.True(runtime.IsUnloadPending(Neutral, S3Lab.V2Version));

            var stillPending = await runtime.StopAndUnloadAsync(Neutral);
            Assert.True(stillPending.Pending);
            Assert.DoesNotContain("previous ALC collected", stillPending.Detail);

            GC.KeepAlive(retainedV2);
            retainedV2 = null;
            await WaitForReclaimedAsync(runtime, S3Lab.V2Version);

            var completed = await runtime.UnloadAsync(Neutral);
            Assert.True(completed.Unloaded);
            Assert.False(completed.Pending);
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

    private static async Task WaitForReclaimedAsync(PluginRuntime runtime, string version)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTime.UtcNow < deadline && runtime.IsUnloadPending(Neutral, version))
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(50);
        }

        Assert.False(runtime.IsUnloadPending(Neutral, version));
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

}







