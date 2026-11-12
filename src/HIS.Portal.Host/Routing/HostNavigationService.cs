using Avalonia.Controls;
using HIS.Portal.Host.Diagnostics;
using HIS.Portal.Host.Navigation;
using HIS.Portal.Host.Plugins;
using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Leases;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.Runtime.Routing;
using HIS.Portal.Runtime.Security;
using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;
using HIS.Portal.UI.Avalonia;

namespace HIS.Portal.Host.Routing;

/// <summary>Every route-capable entry point. The gate is called identically for each one.</summary>
public enum NavigationEntryKind
{
    Menu,
    Search,
    TabSelection,
    PluginRequest,
    Restore,
    DeepLink,
    LegacyBridge,
}

public sealed record HostNavigationOutcome(
    NavigationResult Result,
    string? ReasonCode,
    string Detail,
    IHostPage? Page)
{
    public bool Succeeded => Result is NavigationResult.Opened or NavigationResult.Activated;

    public static HostNavigationOutcome Reject(NavigationEntryKind entry, string reasonCode, string detail) =>
        new(NavigationResult.Busy, $"{entry}:{reasonCode}", detail, null);
}

/// <summary>
/// Host-side navigation orchestration. It owns the single open transaction:
/// admission lease → route gate → page/view creation → synchronous commit boundary → activation,
/// with the admission lease held until mount or until an aborted page/view is fully cleaned up.
/// The store lock is never held here and the commit boundary never awaits.
/// </summary>
public sealed class HostNavigationService : IPluginNavigationBroker, IAsyncDisposable
{
    private readonly HostTabManager _tabs;
    private readonly IPluginViewHost _viewHost;
    private readonly PluginRuntime _runtime;
    private readonly PluginRuntimeDiagnostics _diagnostics;
    private readonly RuntimeSessionManager _sessions;
    private readonly RouteGate _gate;
    private readonly PluginLeaseService _leases;
    private readonly RouteCommitBoundary _boundary;
    private readonly PluginInstanceRegistry _registry;
    private readonly Func<PageKey, Task<IHostPage?>>? _openPlatform;
    private readonly SemaphoreSlim _openGate = new(1, 1);

    public HostNavigationService(
        HostTabManager tabs,
        IPluginViewHost viewHost,
        PluginRuntime runtime,
        RuntimeSessionManager sessions,
        RouteGate gate,
        PluginLeaseService leases,
        RouteCommitBoundary boundary,
        PluginInstanceRegistry registry,
        PluginRuntimeDiagnostics diagnostics,
        Func<PageKey, Task<IHostPage?>>? openPlatform = null)
    {
        _tabs = tabs ?? throw new ArgumentNullException(nameof(tabs));
        _viewHost = viewHost ?? throw new ArgumentNullException(nameof(viewHost));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _leases = leases ?? throw new ArgumentNullException(nameof(leases));
        _boundary = boundary ?? throw new ArgumentNullException(nameof(boundary));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        _openPlatform = openPlatform;
    }

    public Task<HostNavigationOutcome> OpenAsync(
        NavigationEntryKind entry,
        PageKey key,
        IReadOnlyDictionary<string, string>? parameters = null,
        CancellationToken cancellationToken = default)
        => OpenCoreAsync(entry, key, parameters, isCrossPlugin: false, source: null, cancellationToken);

    private async Task<HostNavigationOutcome> OpenCoreAsync(
        NavigationEntryKind entry,
        PageKey key,
        IReadOnlyDictionary<string, string>? parameters,
        bool isCrossPlugin,
        PluginInstanceBinding? source,
        CancellationToken cancellationToken)
    {
        if (key.IsEmpty)
            return HostNavigationOutcome.Reject(entry, "PAGE_KEY_EMPTY", "the page key is empty");

        // Platform pages carry no plugin business permission; they never pass the plugin gate.
        if (string.Equals(key.PluginId.Value, "host", StringComparison.Ordinal))
        {
            var platform = _openPlatform is null ? null : await _openPlatform(key).ConfigureAwait(true);
            return platform is null
                ? new HostNavigationOutcome(NavigationResult.NotFound, "PLATFORM_PAGE_UNKNOWN", "no platform page factory", null)
                : new HostNavigationOutcome(NavigationResult.Opened, null, string.Empty, platform);
        }

        await _openGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            var pluginId = key.PluginId;
            if (!_runtime.TryGetInstanceBinding(pluginId, out _))
                return HostNavigationOutcome.Reject(entry, "INSTANCE_NOT_RUNNING", "the plugin is not running");

            // Host-generated opaque correlation id: never the PageKey or a route parameter.
            var correlationId = Guid.NewGuid().ToString("N");

            // Admission is taken before the decision, the existing-tab branch and page creation, and
            // held until the mount/activation result (or the cleanup of a provisional page) is done.
            var admission = _leases.BeginNavigation(pluginId.Value);
            PluginPageHold? hold = null;
            IPluginPage? rawPage = null;
            PluginHostPageAdapter? adapter = null;
            Control? view = null;
            var viewPrepared = false;
            var committed = false;
            var activationFailed = false;
            try
            {
                var decision = await _gate.CheckAsync(
                    new RouteGateRequest(key, isCrossPlugin, source?.PluginId, source?.Version, null),
                    correlationId,
                    cancellationToken).ConfigureAwait(true);

                if (!decision.Allowed)
                    return Map(entry, decision);

                var existing = _tabs.Find(key);
                if (existing is not null)
                {
                    if (existing.IsInteractionBlocked)
                        return HostNavigationOutcome.Reject(entry, "SESSION_FROZEN", "the page is frozen by the session");

                    // Reopening/selecting an existing tab is a real navigation: it must linearize the
                    // freshly re-evaluated authorization in the same boundary as a first open.
                    var existingCommit = _boundary.TryCommit(decision.Candidate!, () => RouteRegistrationResult.Registered);
                    if (!existingCommit.Committed)
                        return new HostNavigationOutcome(NavigationResult.Busy, existingCommit.ReasonCode, existingCommit.Detail, null);

                    var activatedExisting = await _tabs.ActivateAfterOpenAsync(existing, cancellationToken).ConfigureAwait(true);
                    return activatedExisting
                        ? new HostNavigationOutcome(NavigationResult.Activated, null, string.Empty, existing)
                        : HostNavigationOutcome.Reject(entry, "TAB_BUSY", "the existing tab could not be activated");
                }

                var holdHandle = await _runtime.AcquirePageHoldAsync(pluginId, cancellationToken).ConfigureAwait(true);
                hold = holdHandle;
                if (hold.Factory is not IAvaloniaPluginPageFactory factory)
                    return HostNavigationOutcome.Reject(entry, "PAGE_FACTORY_MISSING", "the page factory is not an Avalonia factory");

                rawPage = hold.Factory.CreatePage(new PluginPageRequest(key, parameters));
                if (rawPage is null)
                    return HostNavigationOutcome.Reject(entry, "PAGE_CREATION_FAILED", "the plugin returned no page");
                if (!rawPage.Key.Equals(key))
                    return HostNavigationOutcome.Reject(entry, "PAGE_KEY_MISMATCH", "the plugin returned a different page key");

                adapter = new PluginHostPageAdapter(rawPage, hold.Version, _diagnostics, hold, _sessions);
                hold = null;
                rawPage = null;

                view = factory.CreateView(adapter.PageForView);
                if (view is null || view is Window || view is TopLevel)
                    return HostNavigationOutcome.Reject(entry, "VIEW_INVALID", "the plugin returned no view or a window");
                if (!AvaloniaPageView.IsUnmounted(view))
                    return HostNavigationOutcome.Reject(entry, "VIEW_ALREADY_MOUNTED", "the plugin returned an attached control");

                _viewHost.PreparePluginView(adapter, view);
                viewPrepared = true;

                // The synchronous, non-reentrant commit boundary is the only linearization point.
                var result = _boundary.TryCommit(decision.Candidate!, () =>
                {
                    var registration = _tabs.RegisterOpen(adapter);
                    return registration switch
                    {
                        HostPageOpenResult.Opened => RouteRegistrationResult.Registered,
                        HostPageOpenResult.Activated => RouteRegistrationResult.AlreadyOpen,
                        _ => RouteRegistrationResult.Busy,
                    };
                });

                if (!result.Committed)
                {
                    _diagnostics.Record(pluginId.Value, adapter.Version, "route-abort", $"{entry}; {result.ReasonCode}; {result.Detail}");
                    if (result.Registration == RouteRegistrationResult.AlreadyOpen)
                    {
                        // Another open won the same key while this one was creating its page. Clean
                        // the provisional page/view/hold and activate the real tab through the gate.
                        await RollbackAsync(adapter, rawPage, view, viewPrepared).ConfigureAwait(true);
                        adapter = null;
                        rawPage = null;
                        view = null;
                        viewPrepared = false;
                        var winner = _tabs.Find(key);
                        if (winner is null)
                            return new HostNavigationOutcome(NavigationResult.Busy, "TAB_ALREADY_OPEN", "the winning tab disappeared", null);
                        var activatedWinner = await _tabs.ActivateAfterOpenAsync(winner, cancellationToken).ConfigureAwait(true);
                        return activatedWinner
                            ? new HostNavigationOutcome(NavigationResult.Activated, null, string.Empty, winner)
                            : new HostNavigationOutcome(NavigationResult.Busy, "TAB_BUSY", "the winning tab could not be activated", winner);
                    }

                    return new HostNavigationOutcome(NavigationResult.Busy, result.ReasonCode, result.Detail, null);
                }

                committed = true;
                bool activated;
                try
                {
                    activated = await _tabs.ActivateAfterOpenAsync(adapter, cancellationToken).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    // A mounted page whose activation failed/cancelled is withdrawn atomically; no
                    // failed page remains exposed after the boundary committed.
                    _diagnostics.Record(pluginId.Value, adapter.Version, "route-activate-failed", ex.GetBaseException().Message);
                    activated = false;
                    activationFailed = true;
                }

                if (!activated)
                {
                    committed = false;
                    return HostNavigationOutcome.Reject(entry, activationFailed ? "ACTIVATION_FAILED" : "TAB_BUSY",
                        "the committed page could not be activated and was withdrawn");
                }

                return new HostNavigationOutcome(NavigationResult.Opened, null, string.Empty, adapter);
            }
            catch (PluginSessionRequiredException ex)
            {
                return new HostNavigationOutcome(NavigationResult.Busy, ex.ReasonCode, ex.Message, null);
            }
            catch (OperationCanceledException)
            {
                return new HostNavigationOutcome(NavigationResult.Busy, "CANCELLED", "the navigation was cancelled", null);
            }
            catch (Exception ex)
            {
                _diagnostics.Record(key.PluginId.Value, null, "route-open-failed", ex.GetBaseException().Message);
                return new HostNavigationOutcome(NavigationResult.Failed, "NAVIGATION_FAILED", ex.GetBaseException().Message, null);
            }
            finally
            {
                if (!committed)
                {
                    await RollbackAsync(adapter, rawPage, view, viewPrepared).ConfigureAwait(true);
                    if (hold is not null)
                        await hold.DisposeAsync().ConfigureAwait(true);
                }

                await admission.DisposeAsync().ConfigureAwait(true);
            }
        }
        finally
        {
            _openGate.Release();
        }
    }

    /// <summary>Broker entry for plugin-requested navigation; source identity comes from the instance.</summary>
    public async ValueTask<NavigationOutcome> OpenAsync(
        PluginInstanceBinding source,
        RouteRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var outcome = await OpenCoreAsync(
            NavigationEntryKind.PluginRequest,
            request.Key,
            request.Parameters,
            isCrossPlugin: request.Key.PluginId.Value != source.PluginId.Value,
            source: request.Key.PluginId.Value != source.PluginId.Value ? source : null,
            cancellationToken).ConfigureAwait(true);
        return new NavigationOutcome(outcome.Result, outcome.ReasonCode, outcome.Detail);
    }

    /// <summary>
    /// The single real activation entry for user actions (API/mouse/keyboard/fallback). Platform
    /// pages keep the S0 direct path; every plugin page takes an admission lease, re-evaluates the
    /// route gate and linearizes the authorization at the commit boundary before it is shown. On any
    /// denial the page is deactivated (if it was active) so no protected view stays visible.
    /// </summary>
    public async Task<bool> ActivateAsync(
        NavigationEntryKind entry,
        PageKey key,
        CancellationToken cancellationToken = default)
    {
        if (key.IsEmpty)
            return false;

        var page = _tabs.Find(key);
        if (page is null)
            return false;

        if (string.Equals(key.PluginId.Value, "host", StringComparison.Ordinal))
            return await _tabs.ActivateAsync(page, cancellationToken).ConfigureAwait(true);

        if (!_runtime.TryGetInstanceBinding(key.PluginId, out _))
        {
            await _tabs.DeactivateAsync(page).ConfigureAwait(true);
            return false;
        }

        var admission = _leases.BeginNavigation(key.PluginId.Value);
        try
        {
            var decision = await _gate.CheckAsync(
                new RouteGateRequest(key),
                Guid.NewGuid().ToString("N"),
                cancellationToken).ConfigureAwait(true);
            if (!decision.Allowed)
            {
                _diagnostics.Record(key.PluginId.Value, null, "activate-denied", $"{entry}; {decision.ReasonCode}");
                await _tabs.DeactivateAsync(page).ConfigureAwait(true);
                return false;
            }

            var commit = _boundary.TryCommit(decision.Candidate!, () => RouteRegistrationResult.Registered);
            if (!commit.Committed)
            {
                _diagnostics.Record(key.PluginId.Value, null, "activate-abort", $"{entry}; {commit.ReasonCode}; {commit.Detail}");
                await _tabs.DeactivateAsync(page).ConfigureAwait(true);
                return false;
            }

            return await _tabs.ActivateAfterOpenAsync(page, cancellationToken).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _diagnostics.Record(key.PluginId.Value, null, "activate-failed", ex.GetBaseException().Message);
            await _tabs.DeactivateAsync(page).ConfigureAwait(true);
            return false;
        }
        finally
        {
            await admission.DisposeAsync().ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Re-authorizes an already-mounted/sealed page against the current authoritative state and
    /// session without activating it. Used when a sealed page is considered for restoration; a denied
    /// page stays sealed and is never exposed.
    /// </summary>
    public async ValueTask<bool> ReauthorizeAsync(PageKey key, CancellationToken cancellationToken = default)
    {
        if (key.IsEmpty || string.Equals(key.PluginId.Value, "host", StringComparison.Ordinal))
            return true;

        if (!_runtime.TryGetInstanceBinding(key.PluginId, out _))
            return false;

        var admission = _leases.BeginNavigation(key.PluginId.Value);
        try
        {
            var decision = await _gate.CheckAsync(
                new RouteGateRequest(key),
                Guid.NewGuid().ToString("N"),
                cancellationToken).ConfigureAwait(true);
            if (!decision.Allowed)
            {
                _diagnostics.Record(key.PluginId.Value, null, "restore-denied", decision.ReasonCode ?? "DENIED");
                return false;
            }

            return _boundary.TryCommit(decision.Candidate!, () => RouteRegistrationResult.Registered).Committed;
        }
        catch (Exception ex)
        {
            _diagnostics.Record(key.PluginId.Value, null, "restore-reauthorize-failed", ex.GetBaseException().Message);
            return false;
        }
        finally
        {
            await admission.DisposeAsync().ConfigureAwait(true);
        }
    }

    /// <summary>Closes the plugin gate and drains in-flight admissions through the shared boundary.</summary>
    public ValueTask<GateCloseResult> CloseAndDrainAsync(
        string pluginId,
        string ownerId,
        Func<bool> stillValid,
        bool independentInvalidation,
        CancellationToken cancellationToken = default)
        => _boundary.CloseAndDrainAsync(pluginId, ownerId, stillValid, independentInvalidation, cancellationToken);

    private async ValueTask RollbackAsync(
        PluginHostPageAdapter? adapter,
        IPluginPage? rawPage,
        Control? view,
        bool viewPrepared)
    {
        if (adapter is not null)
        {
            if (viewPrepared)
                _viewHost.AbandonPluginView(adapter);

            try
            {
                await _tabs.RollbackOpenAsync(adapter).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _diagnostics.Record(adapter.Key.PluginId.Value, adapter.Version, "route-rollback-failed", ex.GetBaseException().Message);
            }

            try
            {
                await adapter.ReleaseAsync(CancellationToken.None).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _diagnostics.Record(adapter.Key.PluginId.Value, adapter.Version, "route-release-failed", ex.GetBaseException().Message);
            }

            adapter.Dispose();
            return;
        }

        if (rawPage is not null)
        {
            try
            {
                await rawPage.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best effort: no host reference was ever published.
            }
        }

        if (!viewPrepared && view is IDisposable disposable)
        {
            try
            {
                disposable.Dispose();
            }
            catch
            {
                // View disposal cannot fail the rollback.
            }
        }
    }

    private static HostNavigationOutcome Map(NavigationEntryKind entry, RouteDecision decision) =>
        decision.Eligibility switch
        {
            RouteEligibility.PluginNotInstalled => new HostNavigationOutcome(NavigationResult.NotFound, decision.ReasonCode, decision.Detail, null),
            RouteEligibility.PluginDisabled => new HostNavigationOutcome(NavigationResult.NotFound, decision.ReasonCode, decision.Detail, null),
            RouteEligibility.RouteUnknown => new HostNavigationOutcome(NavigationResult.NotFound, decision.ReasonCode, decision.Detail, null),
            RouteEligibility.DeniedByPolicy or RouteEligibility.DeniedByPermission =>
                new HostNavigationOutcome(NavigationResult.Denied, decision.ReasonCode, decision.Detail, null),
            _ => new HostNavigationOutcome(NavigationResult.Busy, $"{entry}:{decision.ReasonCode}", decision.Detail, null),
        };

    public ValueTask DisposeAsync()
    {
        _openGate.Dispose();
        return ValueTask.CompletedTask;
    }
}
