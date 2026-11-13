using HIS.Portal.Runtime.Leases;
using HIS.Portal.Runtime.Security;
using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Manifest;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Runtime.Routing;

/// <summary>
/// The one route gate. Menu, search, shell tab selection, plugin requests, restore, deep links and the
/// legacy bridge all call it; no entry may bypass it. Every check re-reads the authoritative State,
/// the in-process instance registry, the current session and the four-layer security decision, and
/// never caches "Allowed".
/// </summary>
public sealed class RouteGate
{
    private readonly AuthorityStateReader _authority;
    private readonly PluginInstanceRegistry _registry;
    private readonly RuntimeSessionManager _sessions;
    private readonly PluginSecurityService _security;
    private readonly PluginLeaseService _leases;

    public RouteGate(
        AuthorityStateReader authority,
        PluginInstanceRegistry registry,
        RuntimeSessionManager sessions,
        PluginSecurityService security,
        PluginLeaseService leases)
    {
        _authority = authority ?? throw new ArgumentNullException(nameof(authority));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _security = security ?? throw new ArgumentNullException(nameof(security));
        _leases = leases ?? throw new ArgumentNullException(nameof(leases));
    }

    public async ValueTask<RouteDecision> CheckAsync(
        RouteGateRequest request,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Key.IsEmpty)
            return RouteDecision.Reject(RouteEligibility.PluginNotInstalled, "PAGE_KEY_EMPTY", "the page key is empty");

        var pluginId = request.Key.PluginId;

        // 1. Authoritative State. A store whose ownership cannot be proven is denied, never served
        // from a cache, a watcher, a double read or a named mutex.
        var read = await _authority.ReadAsync(pluginId, cancellationToken).ConfigureAwait(false);
        if (!read.Proven || read.State is null)
            return RouteDecision.Reject(RouteEligibility.AuthorityUnproven, read.ReasonCode, read.Detail);

        var state = read.State;
        var snapshot = state.Snapshot;

        if (snapshot.Disabled)
            return RouteDecision.Reject(RouteEligibility.PluginDisabled, "PLUGIN_DISABLED", "the plugin is disabled", state);

        if (snapshot.Transaction.State is not (TransactionState.Committed or TransactionState.RolledBack))
            return RouteDecision.Reject(RouteEligibility.RecoveryPending, "RECOVERY_PENDING", $"transaction state is {snapshot.Transaction.State}", state);

        if (!snapshot.Transaction.ServiceReady)
            return RouteDecision.Reject(RouteEligibility.ServiceNotReady, "SERVICE_NOT_READY", "serviceReady is false", state);

        if (snapshot.Transaction.StartPhase == StartPhase.AwaitingSession)
            return RouteDecision.Reject(RouteEligibility.AwaitingSession, "AWAITING_SESSION", "the plugin is waiting for a session", state);

        if (snapshot.Transaction.RoutePublication != RoutePublication.Published)
            return RouteDecision.Reject(RouteEligibility.RouteNotPublished, "ROUTE_NOT_PUBLISHED", $"routePublication is {snapshot.Transaction.RoutePublication}", state);

        // 2. One immutable P5 token: Ready record + exact published material. A consumer can never
        // observe a new material without the Ready record (or vice versa).
        if (!_registry.TryGetPublished(pluginId, out var published) || published is null)
            return RouteDecision.Reject(RouteEligibility.InstanceNotRunning, "INSTANCE_NOT_RUNNING", "no published instance token", state);

        var instance = published.Instance;
        if (!instance.IsCurrentProcess)
            return RouteDecision.Reject(RouteEligibility.InstanceNotRunning, "INSTANCE_NOT_RUNNING", "the instance belongs to another process", state);

        if (instance.State == RegisteredInstanceState.Starting)
            return RouteDecision.Reject(RouteEligibility.InstanceStarting, "INSTANCE_STARTING", "the instance is still starting", state);

        if (instance.State == RegisteredInstanceState.Stopping)
            return RouteDecision.Reject(RouteEligibility.GateClosed, "GATE_CLOSED", "the instance is stopping", state);

        if (instance.State != RegisteredInstanceState.Ready)
            return RouteDecision.Reject(RouteEligibility.InstanceNotRunning, "INSTANCE_NOT_RUNNING", $"instance state is {instance.State}", state);

        if (!instance.ServiceReady)
            return RouteDecision.Reject(RouteEligibility.ServiceNotReady, "SERVICE_NOT_READY", "the instance is not service ready", state);

        if (!instance.RoutesPublished)
            return RouteDecision.Reject(RouteEligibility.RouteNotPublished, "ROUTE_NOT_PUBLISHED", "the instance has not published its routes", state);

        if (!string.Equals(instance.Version, snapshot.CommittedActiveVersion, StringComparison.Ordinal)
            || instance.CommitGeneration != snapshot.Generation
            || !string.Equals(instance.PackageHash, snapshot.CommittedPackageHash, StringComparison.Ordinal)
            || !string.Equals(instance.TransactionId, snapshot.Transaction.Id, StringComparison.Ordinal)
            || !string.Equals(instance.SnapshotHash, snapshot.SnapshotHash, StringComparison.Ordinal))
        {
            return RouteDecision.Reject(RouteEligibility.GenerationMismatch, "GENERATION_MISMATCH",
                $"instance={instance.Version}/g{instance.CommitGeneration}/{instance.TransactionId}; snapshot={snapshot.CommittedActiveVersion}/g{snapshot.Generation}/{snapshot.Transaction.Id}", state);
        }

        var material = published.Material;
        if (!string.Equals(material.PackageHash, snapshot.CommittedPackageHash, StringComparison.Ordinal)
            || !string.Equals(material.TransactionId, snapshot.Transaction.Id, StringComparison.Ordinal)
            || !string.Equals(material.SnapshotHash, snapshot.SnapshotHash, StringComparison.Ordinal))
        {
            return RouteDecision.Reject(RouteEligibility.GenerationMismatch, "PACKAGE_MISMATCH", "the published material token does not match the authoritative snapshot", state);
        }

        var manifest = ManifestJson.Parse(material.ManifestJson).Manifest;
        if (manifest is null
            || !manifest.Routes.Any(route => string.Equals(route.Id, request.Key.RouteId.Value, StringComparison.Ordinal)))
        {
            return RouteDecision.Reject(RouteEligibility.RouteUnknown, "ROUTE_UNKNOWN", $"the manifest does not declare route '{request.Key.RouteId}'", state);
        }

        // 3. Session: a coarse epoch plus the stable host principal. Locked/expired/frozen sessions
        // never admit a new page.
        var session = _sessions.Evaluate();
        var binding = new SessionBinding(session.SessionId, session.Epoch, session.AuthorizationVersion, session.State);
        if (!session.IsInteractive)
        {
            var reason = session.State switch
            {
                RuntimeSessionState.Locked => S4ReasonCodes.SessionLocked,
                RuntimeSessionState.Expired => S4ReasonCodes.SessionExpired,
                RuntimeSessionState.Frozen => S4ReasonCodes.SessionFrozen,
                _ => S4ReasonCodes.SessionUnavailable,
            };
            return RouteDecision.Reject(RouteEligibility.AwaitingSession, reason, "no interactive session", state);
        }

        // 4. Closure gate: any close reason (stop/activation/user switch/session) denies new entries.
        if (_leases.IsGateClosed(pluginId.Value))
        {
            return RouteDecision.Reject(RouteEligibility.GateClosed, "GATE_CLOSED",
                string.Join(',', _leases.CloseReasons(pluginId.Value)), state);
        }

        // 5. Four independent security layers, mandatory audited before allow.
        VerifiedLoadMaterial? sourceMaterial = null;
        if (request.IsCrossPlugin && request.SourcePluginId is { } sourcePluginId)
            sourceMaterial = _registry.TryGetPublished(sourcePluginId, out var sourcePublished) && sourcePublished is not null
                ? sourcePublished.Material
                : null;

        var security = await _security.CheckRouteAsync(
            new RouteSecurityRequest(
                pluginId,
                request.Key.RouteId.Value,
                instance.Version,
                material,
                snapshot.CommittedActiveVersion,
                request.IsCrossPlugin,
                request.SourcePluginId,
                sourceMaterial),
            correlationId,
            cancellationToken).ConfigureAwait(false);

        if (!security.Allowed)
        {
            var eligibility = security.Layer == SecurityLayer.UserPermission
                ? RouteEligibility.DeniedByPermission
                : RouteEligibility.DeniedByPolicy;
            return RouteDecision.Reject(eligibility, security.ReasonCode, "the security evaluation denied the route", state);
        }

        // The mandatory audit is an await; the world may have changed while it was written. These
        // checks are in-memory (no I/O, no store lock) and run before any caller can use the allow.
        if (!_sessions.IsBindingCurrent(binding))
            return RouteDecision.Reject(RouteEligibility.DeniedByPermission, S4ReasonCodes.AuthorizationStale, "the session changed during the authorization audit", state);

        if (_leases.IsGateClosed(pluginId.Value))
            return RouteDecision.Reject(RouteEligibility.GateClosed, "GATE_CLOSED", "the gate closed during the authorization audit", state);

        if (!_registry.TryGet(pluginId, out var currentInstance)
            || currentInstance is null
            || currentInstance.AlcId != instance.AlcId
            || currentInstance.CommitGeneration != instance.CommitGeneration
            || currentInstance.State != RegisteredInstanceState.Ready)
        {
            return RouteDecision.Reject(RouteEligibility.InstanceNotRunning, "INSTANCE_STALE", "the instance changed during the authorization audit", state);
        }

        PluginInstanceBinding? sourceBinding = null;
        if (request.IsCrossPlugin && request.SourcePluginId is { } sourceId)
        {
            if (!_registry.TryGet(sourceId, out var sourceRecord)
                || sourceRecord is null
                || sourceRecord.State != RegisteredInstanceState.Ready)
            {
                return RouteDecision.Reject(RouteEligibility.GenerationMismatch, "SOURCE_INSTANCE_STALE", "the cross-plugin source instance is no longer ready", state);
            }

            sourceBinding = sourceRecord.Binding;
        }

        var candidate = new RouteCandidate(
            request.Key,
            state,
            instance,
            binding,
            security,
            session.AuthorizationVersion,
            security.PolicyId ?? string.Empty,
            request.IsCrossPlugin,
            sourceBinding,
            security.PolicyRevision);
        return RouteDecision.Allow(candidate);
    }
}
