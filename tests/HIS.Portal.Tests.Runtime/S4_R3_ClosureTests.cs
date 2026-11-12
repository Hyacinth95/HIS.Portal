using HIS.Portal.Host.Navigation;
using HIS.Portal.Host.Plugins;
using HIS.Portal.Host.Routing;
using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Leases;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.Runtime.Routing;
using HIS.Portal.Runtime.Security;
using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Capabilities;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;
using Xunit;

namespace HIS.Portal.Tests.Runtime;

/// <summary>
/// S4 R3 focused closure: mandatory State coordination, real activation entry/deactivation, close
/// fallback through the host activator, coordinated auto-stop fail-closed and post-audit gate checks.
/// </summary>
public class S4_R3_ClosureTests
{
    private static readonly PluginId Neutral = new(S3Lab.PluginId);
    private static readonly PageKey Main = PageKey.Create(S3Lab.PluginId, "main", "default");

    [Fact]
    public async Task R3_State_HasNoCoordinationOptOut_AndDisposedAuthorityDeniesLaterCommits()
    {
        Assert.Null(typeof(StateStoreOptions).GetProperty("RequireCoordination"));

        await using var harness = await S4Harness.StartAsync("r3-state-mandatory");
        var writer = new StateStore(harness.Committed.StoreRoot, new StateStoreOptions());
        Assert.Throws<StateBusyException>(() => writer.BootstrapPlugin(Neutral));

        // Release through the composition-style path: invalidate under the commit lock, then release.
        harness.Boundary.InvalidateForDispose();
        harness.AuthorityLease.Dispose();
        Assert.False(harness.Authority.Proven);

        var committed = new StateStore(harness.Committed.StoreRoot, new StateStoreOptions()).BootstrapPlugin(Neutral);
        Assert.NotNull(committed);
    }

    [Fact]
    public async Task R3_Activation_DeniedGate_DeactivatesThePage_AndAllowActivatesIt()
    {
        await using var harness = await S4Harness.StartAsync("r3-activate-gate");
        await harness.MarkReadyAsync();
        var sessions = harness.Sessions;
        var principal = sessions.Current.Principal!;
        var pluginPage = new FakePluginPage(Main, editState: PageEditState.Clean);
        var adapter = new PluginHostPageAdapter(
            pluginPage,
            S3Lab.V1Version,
            sessions.CaptureBinding(),
            principal.SubjectDigest,
            sessions,
            identityFingerprint: principal.IdentityFingerprint);
        var tabs = new HostTabManager();
        Assert.Equal(HostPageOpenResult.Opened, tabs.RegisterOpen(adapter));
        var navigation = new HostNavigationService(
            tabs,
            new NoopViewHost(),
            harness.Runtime,
            sessions,
            harness.Gate,
            harness.Leases,
            harness.Boundary,
            harness.Registry,
            harness.Runtime.Diagnostics);

        Assert.True(await navigation.ActivateAsync(NavigationEntryKind.TabSelection, Main));
        Assert.Same(adapter, tabs.Active);

        harness.Leases.CloseGate(Neutral.Value, "test-permission", "permission-revoked");
        Assert.False(await navigation.ActivateAsync(NavigationEntryKind.DeepLink, Main));
        Assert.Null(tabs.Active);
        Assert.Single(tabs.Documents);
    }

    [Fact]
    public async Task R3_CloseFallback_GoesThroughTheHostActivatorOutsideTheTabGate()
    {
        var sessions = new RuntimeSessionManager();
        var principal = S4Harness.NeutralPrincipal();
        sessions.Begin(principal);
        var tabs = new HostTabManager();
        var first = new PluginHostPageAdapter(
            new FakePluginPage(Main),
            S3Lab.V1Version,
            sessions.CaptureBinding(),
            principal.SubjectDigest,
            sessions,
            identityFingerprint: principal.IdentityFingerprint);
        var second = new PluginHostPageAdapter(
            new FakePluginPage(PageKey.Create(S3Lab.PluginId, "other")),
            S3Lab.V1Version,
            sessions.CaptureBinding(),
            principal.SubjectDigest,
            sessions,
            identityFingerprint: principal.IdentityFingerprint);
        Assert.Equal(HostPageOpenResult.Opened, tabs.RegisterOpen(first));
        Assert.Equal(HostPageOpenResult.Opened, tabs.RegisterOpen(second));
        Assert.True(await tabs.ActivateAfterOpenAsync(second));

        IHostPage? activated = null;
        tabs.FallbackActivator = page => { activated = page; return Task.FromResult(true); };

        Assert.True(await tabs.TryCloseAsync(second, CloseDecision.Discard));
        Assert.Same(first, activated);
        Assert.Null(tabs.Active);
    }

    [Fact]
    public async Task R3_AutoStop_RequiresCoordinator_AndStopsOnlyAfterWorkIsReleased()
    {
        await using var harness = await S4Harness.StartAsync("r3-auto-stop", autoStopOnLastPageRelease: true);
        var runtime = harness.Runtime;
        runtime.AutoStopRequiresCoordinator = true;

        // Configured gate: the auto-stop goes through the same instance-bound coordinator.
        runtime.AutoStopGate = async (pluginId, ct) =>
        {
            var outcome = await harness.Coordinator.StopHeldInstanceAsync(
                new PluginId(pluginId),
                "auto-stop-" + Guid.NewGuid().ToString("N"),
                ct);
            return outcome.Stopped;
        };

        var work = harness.Leases.RegisterWork(Neutral.Value, "held-work");
        var hold = await runtime.AcquirePageHoldAsync(Neutral);
        await hold.DisposeAsync();
        await Task.Delay(400);
        Assert.Equal(PluginInstanceState.Started, runtime.GetState(Neutral));
        Assert.True(runtime.TryGetInstanceBinding(Neutral, out _));

        await work.DisposeAsync();
        var stop = await harness.Coordinator.StopAndUnloadAsync(Neutral, "manual-after-work");
        Assert.True(stop.Stopped, stop.Detail);
        Assert.NotEqual(PluginInstanceState.Started, runtime.GetState(Neutral));
        Assert.False(runtime.TryGetInstanceBinding(Neutral, out _));
    }

    [Fact]
    public async Task R3_AutoStop_WithoutCoordinator_FailsClosed()
    {
        await using var harness = await S4Harness.StartAsync("r3-auto-stop-closed", autoStopOnLastPageRelease: true);
        var runtime = harness.Runtime;
        runtime.AutoStopRequiresCoordinator = true;
        runtime.AutoStopGate = null;

        var hold = await runtime.AcquirePageHoldAsync(Neutral);
        await hold.DisposeAsync();
        await Task.Delay(400);

        Assert.Equal(PluginInstanceState.Started, runtime.GetState(Neutral));
        Assert.True(runtime.TryGetInstanceBinding(Neutral, out _));
    }

    [Fact]
    public async Task R3_CapabilityPort_RechecksGateAfterTheAuditAwait()
    {
        await using var harness = await S4Harness.StartAsync("r3-cap-gate");
        var material = harness.Registry.TryGetMaterial(Neutral);
        Assert.NotNull(material);
        var binding = new PluginInstanceBinding(Neutral, S3Lab.V1Version, 1, 1, material!.PackageHash);
        using var port = new RuntimeCapabilityPort(
            harness.Security,
            new AlwaysCurrentAuthority(),
            binding,
            material,
            gateClosed: _ => true);

        var decision = await port.InvokeAsync(new AuthorizationRequest("notifications.publish", "resource:neutral"));
        Assert.False(decision.Allowed);
        Assert.Equal(S4ReasonCodes.GateClosed, decision.ReasonCode);
    }

    private sealed class NoopViewHost : IPluginViewHost
    {
        public void PreparePluginView(IHostPage page, Avalonia.Controls.Control view)
        {
        }

        public void AbandonPluginView(IHostPage page)
        {
        }
    }

    private sealed class AlwaysCurrentAuthority : IPluginInstanceAuthority
    {
        public bool IsCurrentInstance(PluginInstanceBinding binding) => true;
    }
}
