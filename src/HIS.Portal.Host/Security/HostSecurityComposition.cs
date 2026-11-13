using HIS.Portal.Host.Diagnostics;
using HIS.Portal.Host.Navigation;
using HIS.Portal.Runtime.Leases;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.Runtime.Routing;
using HIS.Portal.Runtime.Security;
using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Packaging.Updates;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Host.Security;

/// <summary>
/// Host occupancy probe for the stop gate: pages, dirty pages and in-flight saves come from the tab
/// manager; active event subscriptions and unload-pending state come from the runtime diagnostics.
/// </summary>
public sealed class HostPluginOccupancyProbe(
    HostTabManager tabs,
    Func<string, bool> hasUnloadPending) : IPluginOccupancyProbe
{
    public PluginOccupancy Probe(string pluginId)
    {
        // The snapshot is maintained on the UI thread; the stop gate may call this from a worker.
        var snapshot = tabs.GetOccupancy(pluginId);
        return snapshot with { UnloadPending = hasUnloadPending(pluginId) };
    }
}

/// <summary>
/// S4 non-production composition. It is only created when a store ownership lease can be proven and
/// an explicit site policy/audit sink are supplied by the caller; there is no permissive default in
/// the shipped command line. Every failure is recorded and leaves plugin navigation denied.
/// </summary>
public sealed class HostSecurityComposition : IAsyncDisposable
{
    private StoreAuthorityLease? _lease;

    private HostSecurityComposition(
        StoreAuthorityLease lease,
        RuntimeSessionManager sessions,
        PluginLeaseService leases,
        PluginInstanceRegistry registry,
        PluginSecurityService security,
        ApprovalService approvals,
        AuthorityStateReader authority,
        RouteGate gate,
        RouteCommitBoundary boundary,
        IAuditSink audit,
        string storeRoot)
    {
        _lease = lease;
        StoreRoot = storeRoot;
        Sessions = sessions;
        Leases = leases;
        Registry = registry;
        Security = security;
        Approvals = approvals;
        Authority = authority;
        Gate = gate;
        Boundary = boundary;
        Audit = audit;
    }

    public RuntimeSessionManager Sessions { get; }

    public PluginLeaseService Leases { get; }

    public PluginInstanceRegistry Registry { get; }

    public PluginSecurityService Security { get; }

    public ApprovalService Approvals { get; }

    public AuthorityStateReader Authority { get; }

    public RouteGate Gate { get; }

    public RouteCommitBoundary Boundary { get; }

    public IAuditSink Audit { get; }

    public string StoreRoot { get; }

    /// <summary>The runtime attached to this composition; the shared stop coordinator needs it.</summary>
    public PluginRuntime? Runtime { get; private set; }

    public PluginStopCoordinator? StopCoordinator { get; private set; }

    public void AttachRuntime(PluginRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (Runtime is not null)
        {
            if (ReferenceEquals(Runtime, runtime))
                return;
            throw new InvalidOperationException("A different runtime is already attached to the S4 composition.");
        }

        Runtime = runtime;
        runtime.RequireCoordinatedStop = true;
        runtime.AutoStopRequiresCoordinator = true;
        runtime.GateClosedProbe = pluginId => Leases.IsGateClosed(pluginId);
        StopCoordinator = new PluginStopCoordinator(runtime, Leases, Registry);
        runtime.AutoStopGate = AutoStopViaCoordinatorAsync;
    }

    /// <summary>
    /// The real S4 auto-stop path: the runtime's automatic worker already owns the slot transition,
    /// so the shared coordinator performs the instance-bound operation lease, occupancy/work checks
    /// and the stop/unload while that transition is held. Failure closes: no uncoordinated unload.
    /// </summary>
    private async ValueTask<bool> AutoStopViaCoordinatorAsync(string pluginId, CancellationToken cancellationToken)
    {
        if (StopCoordinator is null)
            return false;

        var outcome = await StopCoordinator.StopHeldInstanceAsync(
            new PluginId(pluginId),
            "auto-stop-" + Guid.NewGuid().ToString("N"),
            cancellationToken).ConfigureAwait(false);
        return outcome.Stopped;
    }

    public bool Proven => Authority.Proven;

    public static HostSecurityComposition? TryCreate(
        string storeRoot,
        ISitePolicySource policy,
        IAuditSink audit,
        IPluginOccupancyProbe occupancy,
        HostDiagnostics diagnostics,
        out string error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeRoot);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(occupancy);
        ArgumentNullException.ThrowIfNull(diagnostics);

        error = string.Empty;
        if (!StoreAuthorityLease.TryAcquire(storeRoot, out var lease, out var reason) || lease is null)
        {
            error = reason;
            diagnostics.Record("s4", $"Store authority was not acquired: {reason}. Plugin navigation stays denied.");
            return null;
        }

        try
        {
            var sessions = new RuntimeSessionManager();
            var leases = new PluginLeaseService(occupancy, gateLock: sessions.LinearizationRoot);
            var registry = new PluginInstanceRegistry();
            var authority = new AuthorityStateReader(storeRoot, lease);
            var security = new PluginSecurityService(policy, audit, sessions);
            var approvals = new ApprovalService(audit, sessions);
            var gate = new RouteGate(authority, registry, sessions, security, leases);
            var boundary = new RouteCommitBoundary(authority, registry, sessions, leases, security, sessions.LinearizationRoot);
            var composition = new HostSecurityComposition(
                lease,
                sessions,
                leases,
                registry,
                security,
                approvals,
                authority,
                gate,
                boundary,
                audit,
                StateStoreLayout.NormalizeRoot(storeRoot));
            diagnostics.Record("s4", "S4 composition created with an exclusive store authority lease and an explicit site policy (non-production).");
            return composition;
        }
        catch (Exception ex)
        {
            lease.Dispose();
            error = ex.GetBaseException().Message;
            diagnostics.Record("s4", $"S4 composition failed: {error}. Plugin navigation stays denied.");
            return null;
        }
    }

    /// <summary>
    /// Hands the store-wide shared read ownership back to the updater. The commit boundary is
    /// invalidated in the same linearization lock, so no navigation can commit after this point; all
    /// existing pages stay in place and become non-admissible until ownership is proven again.
    /// </summary>
    public StoreOwnershipResult ReleaseStoreOwnership()
    {
        if (Volatile.Read(ref _lease) is null)
            return StoreOwnershipResult.Success;

        try
        {
            Boundary.InvalidateForDispose(() =>
            {
                var released = Interlocked.Exchange(ref _lease, null);
                released?.Dispose();
            });
            Authority.ReleaseOwnership();
            return StoreOwnershipResult.Success;
        }
        catch (Exception ex)
        {
            Authority.ReleaseOwnership();
            return StoreOwnershipResult.Reject("OWNERSHIP_RELEASE_FAILED", ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// Reacquires shared read ownership after the updater's write and rebinds the same authority
    /// reader. Every candidate is invalidated; the caller must re-read and revalidate the current
    /// instance/policy before it reopens a gate.
    /// </summary>
    public StoreOwnershipResult ReacquireStoreOwnership()
    {
        if (Volatile.Read(ref _lease) is not null)
            return StoreOwnershipResult.Success;

        if (!StoreAuthorityLease.TryAcquire(StoreRoot, out var lease, out var reason) || lease is null)
            return StoreOwnershipResult.Reject(UpdateReasonCodes.StateOwnershipReacquireFailed, reason);

        try
        {
            Authority.Rebind(lease);
            Interlocked.Exchange(ref _lease, lease);
            return StoreOwnershipResult.Success;
        }
        catch (Exception ex)
        {
            lease.Dispose();
            Authority.ReleaseOwnership();
            return StoreOwnershipResult.Reject(UpdateReasonCodes.StateOwnershipReacquireFailed, ex.GetBaseException().Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Task.CompletedTask.ConfigureAwait(false);
        // Invalidate under the commit boundary's lock, then release the shared read ownership so a
        // writer can take over. A commit either completes before this invalidation or is denied after
        // it; nothing can mount once ownership is gone.
        try
        {
            Boundary.InvalidateForDispose(() => Interlocked.Exchange(ref _lease, null)?.Dispose());
        }
        finally
        {
            Interlocked.Exchange(ref _lease, null)?.Dispose();
        }
    }
}
