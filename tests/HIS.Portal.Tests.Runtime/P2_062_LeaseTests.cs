using Xunit;
using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Leases;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Tests.Runtime;

/// <summary>P2-062: shared per-plugin operation/work/resource/navigation leases and a single stop gate.</summary>
public sealed class P2_062_LeaseTests
{
    private static readonly PluginId Neutral = new(S3Lab.PluginId);

    private sealed class OccupancyProbe(PluginOccupancy occupancy) : IPluginOccupancyProbe
    {
        public PluginOccupancy Current { get; set; } = occupancy;

        public PluginOccupancy Probe(string pluginId) => Current;
    }

    [Fact]
    public async Task P2_062_OperationLease_IsSingleWriter_AndReleasesOnDispose()
    {
        var leases = new PluginLeaseService(operationTimeout: TimeSpan.FromMilliseconds(150));
        var first = await leases.AcquireOperationAsync("sample.neutral", "stop-1");
        await Assert.ThrowsAsync<LeaseBusyException>(async () => await leases.AcquireOperationAsync("sample.neutral", "drop-2"));

        await first.DisposeAsync();
        var second = await leases.AcquireOperationAsync("sample.neutral", "drop-3");
        Assert.Equal("drop-3", second.OperationId);
        await second.DisposeAsync();
    }

    [Fact]
    public async Task P2_062_StopGate_RefusesWhileAPageIsOpen_AndKeepsOldService()
    {
        var probe = new OccupancyProbe(new PluginOccupancy(Pages: 1, DirtyPages: 0, SavingPages: 0, false, false));
        var leases = new PluginLeaseService(probe);

        var gate = await leases.TryBeginStopAsync("sample.neutral", "stop-pages");
        Assert.False(gate.Acquired);
        Assert.Equal(StopGateStatus.Refused, gate.Status);
        Assert.Equal(StopBlockReason.Pages, gate.BlockReason);
        Assert.False(leases.IsGateClosed("sample.neutral"));

        // The operation lease was returned, so a retry is possible.
        var retry = await leases.AcquireOperationAsync("sample.neutral", "retry");
        await retry.DisposeAsync();
    }

    [Theory]
    [InlineData(1, 0, 0, StopBlockReason.Pages)]
    [InlineData(1, 1, 0, StopBlockReason.DirtyPages)]
    [InlineData(1, 0, 1, StopBlockReason.SavingPages)]
    public async Task P2_062_StopGate_ReportsDirtyAndSavingPages(
        int pages,
        int dirty,
        int saving,
        StopBlockReason expected)
    {
        var leases = new PluginLeaseService(new OccupancyProbe(new PluginOccupancy(pages, dirty, saving, false, false)));
        var gate = await leases.TryBeginStopAsync("sample.neutral", "stop-dirty");
        Assert.Equal(StopGateStatus.Refused, gate.Status);
        Assert.Equal(expected, gate.BlockReason);
    }

    [Fact]
    public async Task P2_062_StopGate_WaitsForNavigationDrain_AndTimeoutDoesNotReleaseAdmission()
    {
        var leases = new PluginLeaseService(drainTimeout: TimeSpan.FromMilliseconds(150));
        var admission = leases.BeginNavigation("sample.neutral");
        Assert.Equal(1, leases.NavigationCount("sample.neutral"));

        var gate = await leases.TryBeginStopAsync("sample.neutral", "stop-drain");
        Assert.Equal(StopGateStatus.TimedOut, gate.Status);
        Assert.Equal(1, leases.NavigationCount("sample.neutral"));
        Assert.False(admission.IsDisposed);
        Assert.False(leases.IsGateClosed("sample.neutral"));

        await admission.DisposeAsync();
        Assert.Equal(0, leases.NavigationCount("sample.neutral"));

        var after = await leases.TryBeginStopAsync("sample.neutral", "stop-drain-2");
        Assert.True(after.Acquired, after.Detail);
        await after.Lease!.DisposeAsync();
    }

    [Fact]
    public async Task P2_062_BackgroundWork_CancellationRequestDoesNotReleaseTheCount()
    {
        var leases = new PluginLeaseService(drainTimeout: TimeSpan.FromMilliseconds(120));
        await using var work = leases.RegisterWork("sample.neutral", "work-1");
        Assert.Equal(1, leases.WorkCount("sample.neutral"));

        var gate = await leases.TryBeginStopAsync("sample.neutral", "stop-work");
        Assert.Equal(StopGateStatus.Refused, gate.Status);
        Assert.Equal(StopBlockReason.BackgroundWork, gate.BlockReason);
        Assert.True(work.CancellationRequested);
        Assert.Equal(1, leases.WorkCount("sample.neutral"));

        await work.DisposeAsync();
        Assert.Equal(0, leases.WorkCount("sample.neutral"));
        var after = await leases.TryBeginStopAsync("sample.neutral", "stop-work-2");
        Assert.True(after.Acquired, after.Detail);
        await after.Lease!.DisposeAsync();
    }

    [Fact]
    public void P2_062_ResourceReleaseFailure_KeepsTheLeaseAndBlocksTheStop()
    {
        var leases = new PluginLeaseService();
        leases.RegisterInstance("sample.neutral", 1);
        var resource = leases.RegisterResource("sample.neutral", slotId: 1, alcId: 7, generation: 1);
        Assert.Equal(1, leases.ResourceCount("sample.neutral"));

        Assert.False(resource.TryRelease(() => false));
        Assert.Equal(1, leases.ResourceCount("sample.neutral"));
        Assert.False(string.IsNullOrEmpty(resource.LastFailure));

        Assert.False(resource.TryRelease(() => throw new InvalidOperationException("native handle busy")));
        Assert.Equal(1, leases.ResourceCount("sample.neutral"));

        Assert.True(resource.TryRelease(() => true));
        Assert.Equal(0, leases.ResourceCount("sample.neutral"));
        Assert.True(resource.TryRelease(() => throw new InvalidOperationException("must not run twice")));
    }

    [Fact]
    public void P2_062_LateReleaseOfAnOldGeneration_DoesNotAffectTheNewInstance()
    {
        var leases = new PluginLeaseService();
        leases.RegisterInstance("sample.neutral", 1);
        var oldAdmission = leases.BeginNavigation("sample.neutral");
        var oldResource = leases.RegisterResource("sample.neutral", 1, 7, 1);
        Assert.Equal(1, leases.NavigationCount("sample.neutral"));
        Assert.Equal(1, leases.ResourceCount("sample.neutral"));

        leases.RegisterInstance("sample.neutral", 2);
        // A new generation never clears or fakes a drain for live old-generation leases.
        Assert.Equal(1, leases.NavigationCount("sample.neutral"));
        Assert.Equal(1, leases.NavigationCount("sample.neutral", 1));
        Assert.Equal(0, leases.NavigationCount("sample.neutral", 2));
        Assert.Equal(1, leases.ResourceCount("sample.neutral"));
        Assert.Equal(1, leases.ResourceCount("sample.neutral", 1));

        var newAdmission = leases.BeginNavigation("sample.neutral");
        var newResource = leases.RegisterResource("sample.neutral", 1, 8, 2);
        Assert.Equal(1, leases.NavigationCount("sample.neutral", 2));

        // Late callbacks from the old instance release only the old generation; the new instance's
        // occupancy remains, and the old generation disappears once its own leases are gone.
        oldAdmission.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Assert.Equal(1, leases.NavigationCount("sample.neutral"));
        Assert.Equal(0, leases.NavigationCount("sample.neutral", 1));
        Assert.Equal(2, leases.ResourceCount("sample.neutral"));
        Assert.Equal(1, leases.ResourceCount("sample.neutral", 1));
        oldResource.TryRelease(() => true);
        Assert.Equal(0, leases.ResourceCount("sample.neutral", 1));
        Assert.Equal(1, leases.ResourceCount("sample.neutral"));
        Assert.Equal(1, leases.ResourceCount("sample.neutral", 2));

        newAdmission.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Assert.Equal(0, leases.NavigationCount("sample.neutral"));
        Assert.True(newResource.TryRelease(() => true));
        Assert.Equal(0, leases.ResourceCount("sample.neutral"));
    }

    [Fact]
    public async Task P2_062_CloseReasons_HaveOwners_AndOnlyTheSoleOwnerMayReopen()
    {
        var leases = new PluginLeaseService();
        leases.CloseGate("sample.neutral", "stop-1", "stop");
        leases.CloseGate("sample.neutral", "session", "session-expired");

        Assert.False(leases.TryOpenGate("sample.neutral", "stop-1", () => true));
        Assert.True(leases.IsGateClosed("sample.neutral"));

        leases.OpenGate("sample.neutral", "session");
        Assert.True(leases.TryOpenGate("sample.neutral", "stop-1", () => true));
        Assert.False(leases.IsGateClosed("sample.neutral"));

        leases.CloseGate("sample.neutral", "stop-2", "stop");
        Assert.False(leases.TryOpenGate("sample.neutral", "stop-2", () => false));
        Assert.True(leases.IsGateClosed("sample.neutral"));
    }

    [Fact]
    public async Task P2_062_StopCoordinator_UsesTheSharedGate_AndSuccessfulStopUnloads()
    {
        await using var harness = await S4Harness.StartAsync("s4-062-stop");
        await harness.MarkReadyAsync();
        var coordinator = new PluginStopCoordinator(harness.Runtime, harness.Leases, harness.Registry);

        var outcome = await coordinator.StopAndUnloadAsync(Neutral, "explicit-stop");
        Assert.True(outcome.Stopped, outcome.Detail);
        Assert.Null(harness.Runtime.GetState(Neutral));
        Assert.False(harness.Registry.TryGet(Neutral, out _));
    }

    [Fact]
    public async Task P2_062_StopCoordinator_RefusesWhileAPageHoldExists_AndKeepsServing()
    {
        await using var harness = await S4Harness.StartAsync("s4-062-stop-page");
        await harness.MarkReadyAsync();
        var hold = await harness.Runtime.AcquirePageHoldAsync(Neutral);
        var coordinator = new PluginStopCoordinator(harness.Runtime, harness.Leases, harness.Registry);

        var outcome = await coordinator.StopAndUnloadAsync(Neutral, "explicit-stop");
        Assert.False(outcome.Stopped);
        Assert.Equal(PluginInstanceState.Started, harness.Runtime.GetState(Neutral));

        await hold.DisposeAsync();
        var retry = await coordinator.StopAndUnloadAsync(Neutral, "explicit-stop-2");
        Assert.True(retry.Stopped, retry.Detail);
    }

    [Fact]
    public async Task P2_062_AutoStop_GatedBySharedLease_KeepsInstanceRunning()
    {
        await using var harness = await S4Harness.StartAsync("s4-062-autostop", autoStopOnLastPageRelease: true);
        await harness.MarkReadyAsync();
        await using var work = harness.Leases.RegisterWork(Neutral.Value, "auto-stop-work");
        harness.Runtime.AutoStopGate = (pluginId, _) =>
            ValueTask.FromResult(harness.Leases.WorkCount(pluginId) == 0 && !harness.Leases.IsGateClosed(pluginId));

        var hold = await harness.Runtime.AcquirePageHoldAsync(Neutral);

        // Releasing the last page requests an automatic stop; the shared gate refuses because work is
        // still registered, so the instance must keep serving.
        await hold.DisposeAsync();
        await Task.Delay(250);
        Assert.Equal(PluginInstanceState.Started, harness.Runtime.GetState(Neutral));
    }

    [Fact]
    public async Task B6_real_autostop_worker_busy_on_update_lease_keeps_instance_and_recovers()
    {
        await using var harness = await S4Harness.StartAsync("s8-b6-autostop-update", autoStopOnLastPageRelease: true);
        await harness.MarkReadyAsync();
        harness.Runtime.AutoStopRequiresCoordinator = true;
        harness.Runtime.AutoStopGate = async (pluginId, cancellationToken) =>
        {
            var coordinator = new PluginStopCoordinator(harness.Runtime, harness.Leases, harness.Registry);
            var outcome = await coordinator.StopHeldInstanceAsync(
                new PluginId(pluginId),
                "s8-auto-" + Guid.NewGuid().ToString("N"),
                cancellationToken);
            return outcome.Stopped;
        };
        var update = await harness.Leases.AcquireOperationAsync(Neutral.Value, "s8-update-holder");

        var first = await harness.Runtime.AcquirePageHoldAsync(Neutral);
        await first.DisposeAsync();
        await Task.Delay(500);
        Assert.Equal(PluginInstanceState.Started, harness.Runtime.GetState(Neutral));

        await update.DisposeAsync();
        var second = await harness.Runtime.AcquirePageHoldAsync(Neutral);
        await second.DisposeAsync();
        await Task.Delay(1000);
        Assert.Null(harness.Runtime.GetState(Neutral));
    }

    [Fact]
    public async Task P2_062_AutoStop_DoesNotWaitForAnUpdateLeaseWhileTransitionHeld()
    {
        await using var harness = await S4Harness.StartAsync("s4-062-autostop-nowait", autoStopOnLastPageRelease: true);
        await harness.MarkReadyAsync();
        await using var update = await harness.Leases.AcquireOperationAsync(Neutral.Value, "update-holder");

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var stop = await harness.Leases.TryBeginStopAsync(Neutral.Value, "auto-stop", CancellationToken.None, waitForLease: false);
        clock.Stop();

        Assert.False(stop.Acquired);
        Assert.Equal(StopGateStatus.Busy, stop.Status);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"auto-stop waited for the update lease: {clock.Elapsed}");
        Assert.Equal(PluginInstanceState.Started, harness.Runtime.GetState(Neutral));
    }
}
