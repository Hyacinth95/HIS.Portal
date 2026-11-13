using HIS.Portal.Runtime.Leases;
using HIS.Portal.Runtime.Security;
using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Runtime.Routing;

public enum RouteCommitStatus
{
    Committed,
    AbortedGateClosed,
    AbortedSession,
    AbortedAuthority,
    AbortedInstance,
    AbortedAlreadyOpen,
    AbortedBusy,
    AbortedGeneric,
}

/// <summary>Result of the in-memory registration step performed inside the commit boundary.</summary>
public enum RouteRegistrationResult
{
    Registered,
    AlreadyOpen,
    Busy,
}

public sealed record RouteCommitResult(
    RouteCommitStatus Status,
    string ReasonCode,
    string Detail,
    RouteRegistrationResult Registration = RouteRegistrationResult.Busy)
{
    public bool Committed => Status == RouteCommitStatus.Committed;

    public static RouteCommitResult Ok { get; } = new(RouteCommitStatus.Committed, string.Empty, string.Empty, RouteRegistrationResult.Registered);

    public static RouteCommitResult Abort(RouteCommitStatus status, string reasonCode, string detail, RouteRegistrationResult registration = RouteRegistrationResult.Busy) =>
        new(status, reasonCode, detail, registration);
}

public enum GateCloseStatus
{
    Closed,
    Drained,
    DrainTimedOut,
    DrainCancelled,
    ReopenedForOldVersion,
    KeptClosedByInvalidation,
}

public sealed record GateCloseResult(GateCloseStatus Status, string Detail);

/// <summary>
/// The single linearization point for route admission (design §6.5.6). <see cref="TryCommit"/> is a
/// short, non-reentrant, synchronous transaction: it reads only cached/verified in-memory values,
/// never awaits, never calls a plugin and never performs I/O. Mounting/registering the tab happens
/// inside that same critical section, so a gate close either wins completely (and the navigation
/// aborts) or loses completely (and the page stays registered and must be frozen by the close path).
///
/// GateClose and session/permission invalidation take the same lock, so they are serialized with the
/// commit boundary. No store lock is taken here.
/// </summary>
public sealed class RouteCommitBoundary
{
    private readonly object _sync;
    private readonly AuthorityStateReader _authority;
    private readonly PluginInstanceRegistry _registry;
    private readonly RuntimeSessionManager _sessions;
    private readonly PluginLeaseService _leases;
    private readonly PluginSecurityService? _security;

    /// <summary>S5 composition: commit/navigation admits only the exact Ready publication token.</summary>
    public bool RequirePublishedToken { get; set; }

    /// <summary>The S4 linearization root. Short synchronous final transactions may lock this object
    /// first and then the per-slot gate; never the reverse, and never with I/O/await inside.</summary>
    public object SyncRoot => _sync;

    /// <summary>Synchronous last-use admission; must not do I/O, await or call plugins.</summary>
    public Func<RouteCandidate, string?>? FinalAdmissionCheck { get; set; }

    public RouteCommitBoundary(
        AuthorityStateReader authority,
        PluginInstanceRegistry registry,
        RuntimeSessionManager sessions,
        PluginLeaseService leases,
        PluginSecurityService? security = null,
        object? linearizationRoot = null)
    {
        _authority = authority ?? throw new ArgumentNullException(nameof(authority));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _leases = leases ?? throw new ArgumentNullException(nameof(leases));
        _security = security;
        _sync = linearizationRoot ?? sessions.LinearizationRoot;
    }

    /// <summary>
    /// Final commit. <paramref name="register"/> must be a pure in-memory registration of the already
    /// created page/view; it runs inside the boundary and must not await, call the plugin or do I/O.
    /// It returns the real structural result so the caller can clean up a provisional page or activate
    /// an already-open one instead of assuming success.
    /// </summary>
    public RouteCommitResult TryCommit(RouteCandidate candidate, Func<RouteRegistrationResult> register)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(register);

        lock (_sync)
        {
            if (!_authority.Proven)
                return RouteCommitResult.Abort(RouteCommitStatus.AbortedAuthority, "AUTHORITY_UNPROVEN", "the store authority is not proven (invalidated, released or wrong root)");

            if (_leases.IsGateClosed(candidate.Key.PluginId.Value))
                return RouteCommitResult.Abort(RouteCommitStatus.AbortedGateClosed, "GATE_CLOSED", "the gate was closed before the commit");

            if (!_sessions.IsBindingCurrent(candidate.Session))
                return RouteCommitResult.Abort(RouteCommitStatus.AbortedSession, "SESSION_STALE", "the session changed before the commit");

            if (!_authority.IsCandidateCurrent(candidate.State))
                return RouteCommitResult.Abort(RouteCommitStatus.AbortedAuthority, "AUTHORITY_INVALIDATED", "the verified snapshot was invalidated before the commit");

            PluginInstanceRecord? record;
            if (RequirePublishedToken)
            {
                if (!_registry.TryGetPublished(candidate.Key.PluginId, out var published) || published is null)
                    return RouteCommitResult.Abort(RouteCommitStatus.AbortedInstance, "PUBLICATION_TOKEN_MISSING", "no immutable P5 publication token before the commit");
                record = published.Instance;
            }
            else if (!_registry.TryGet(candidate.Key.PluginId, out record))
            {
                record = null;
            }

            if (record is null)
                return RouteCommitResult.Abort(RouteCommitStatus.AbortedInstance, "INSTANCE_NOT_RUNNING", "the instance disappeared before the commit");

            if (record.State != RegisteredInstanceState.Ready
                || !record.ServiceReady
                || !record.RoutesPublished)
            {
                return RouteCommitResult.Abort(RouteCommitStatus.AbortedInstance, "INSTANCE_NOT_READY", $"instance state is {record.State}");
            }

            if (record.AlcId != candidate.Instance.AlcId
                || record.CommitGeneration != candidate.Instance.CommitGeneration
                || !string.Equals(record.Version, candidate.Instance.Version, StringComparison.Ordinal))
            {
                return RouteCommitResult.Abort(RouteCommitStatus.AbortedInstance, "GENERATION_MISMATCH", "the instance changed before the commit");
            }

            if (candidate.State.Snapshot.Generation != record.CommitGeneration
                || candidate.State.InvalidationVersion != _authority.InvalidationVersion)
            {
                return RouteCommitResult.Abort(RouteCommitStatus.AbortedAuthority, "GENERATION_MISMATCH", "the authoritative generation changed before the commit");
            }

            if (FinalAdmissionCheck is { } finalCheck
                && finalCheck(candidate) is { Length: > 0 } finalReason)
            {
                return RouteCommitResult.Abort(RouteCommitStatus.AbortedAuthority, "FINAL_ADMISSION_FAILED", finalReason);
            }

            if (candidate.Security.Binding.AuthorizationVersion != _sessions.Current.AuthorizationVersion)
                return RouteCommitResult.Abort(RouteCommitStatus.AbortedSession, "AUTHORIZATION_STALE", "the authorization version changed before the commit");

            if (_security is not null && candidate.PolicyRevision != _security.PolicyRevision)
                return RouteCommitResult.Abort(RouteCommitStatus.AbortedAuthority, "POLICY_CHANGED", "the site policy changed before the commit");

            if (candidate.IsCrossPlugin)
            {
                var source = candidate.SourceInstance.GetValueOrDefault();
                var hasSource = candidate.SourceInstance.HasValue;
                PluginInstanceRecord? sourceRecord = null;
                if (hasSource)
                {
                    if (RequirePublishedToken && _registry.TryGetPublished(source.PluginId, out var sourcePublished))
                        sourceRecord = sourcePublished?.Instance;
                    else
                        _registry.TryGet(source.PluginId, out sourceRecord);
                }

                if (!hasSource
                    || sourceRecord is null
                    || sourceRecord.State != RegisteredInstanceState.Ready
                    || sourceRecord.AlcId != source.AlcId
                    || sourceRecord.CommitGeneration != source.Generation
                    || !string.Equals(sourceRecord.Version, source.Version, StringComparison.Ordinal))
                {
                    return RouteCommitResult.Abort(RouteCommitStatus.AbortedInstance, "SOURCE_INSTANCE_STALE", "the cross-plugin source instance changed before the commit");
                }
            }

            // The one atomic side effect: register/mount inside the same boundary.
            var registration = register();
            return registration switch
            {
                RouteRegistrationResult.Registered => RouteCommitResult.Ok,
                RouteRegistrationResult.AlreadyOpen => RouteCommitResult.Abort(
                    RouteCommitStatus.AbortedAlreadyOpen,
                    "TAB_ALREADY_OPEN",
                    "another open won the registration",
                    registration),
                _ => RouteCommitResult.Abort(
                    RouteCommitStatus.AbortedBusy,
                    "TAB_BUSY",
                    "the tab manager refused the registration",
                    registration),
            };
        }
    }

    /// <summary>
    /// Disposes the verified-authority ownership in the same lock as a commit: invalidate first so a
    /// concurrent/subsequent commit can never mount after the shared ownership is released, then the
    /// caller may dispose the underlying lease. Wrong-root/unproven readers already deny at read time.
    /// </summary>
    public void InvalidateForDispose(Action? releaseOwnership = null)
    {
        lock (_sync)
        {
            _authority.Invalidate();
            // The ownership handle is released inside the same critical section: a commit that starts
            // after this point sees an unproven/invalidated reader and cannot mount.
            releaseOwnership?.Invoke();
        }
    }

    /// <summary>
    /// Closes the gate in the same boundary as commit, then waits for navigation admissions to drain
    /// (outside the lock). On timeout the caller must not activate: this close is cancelled and, when
    /// it is the only reason and version/session/permission are still valid, the gate is reopened for
    /// the old version; an independent session/permission invalidation keeps it closed.
    /// </summary>
    public async ValueTask<GateCloseResult> CloseAndDrainAsync(
        string pluginId,
        string ownerId,
        Func<bool> stillValid,
        bool independentInvalidation,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentNullException.ThrowIfNull(stillValid);

        lock (_sync)
        {
            _authority.Invalidate();
            _leases.CloseGate(pluginId, ownerId, "route-commit-boundary");
        }

        var drain = await _leases.DrainAsync(pluginId, cancellationToken).ConfigureAwait(false);
        if (drain == DrainStatus.Drained)
            return new GateCloseResult(GateCloseStatus.Drained, "navigation admissions drained");

        if (independentInvalidation)
            return new GateCloseResult(GateCloseStatus.KeptClosedByInvalidation, "session/permission invalidation keeps the gate closed");

        var reopened = _leases.TryOpenGate(pluginId, ownerId, stillValid);
        return reopened ? new GateCloseResult(GateCloseStatus.ReopenedForOldVersion, "drain failed; the old version may continue")
            : new GateCloseResult(GateCloseStatus.KeptClosedByInvalidation, "the close reason is not exclusively owned or is no longer valid");
    }

    /// <summary>Closes the gate for one plugin because the session/permission state became invalid.</summary>
    public void InvalidateForSession(string pluginId, string ownerId, string reasonCode)
    {
        lock (_sync)
        {
            _authority.Invalidate();
            _leases.CloseGate(pluginId, ownerId, reasonCode);
        }
    }

    /// <summary>
    /// S5 P5: the single in-memory publication linearization. The caller has already done every
    /// fallible/allocating/I/O step; this method re-checks the real authoritative candidate, the exact
    /// instance binding, the session binding/authorization and the policy revision under the same lock
    /// as navigation admission, then performs one prebuilt reference swap.
    /// </summary>
    public RoutePublishResult PublishInMemory(
        VerifiedRouteState candidate,
        PluginInstanceBinding binding,
        SessionBinding session,
        long authorizationVersion,
        long policyRevision,
        Func<bool> swap)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(swap);

        lock (_sync)
        {
            if (!_authority.Proven || !_authority.IsCandidateCurrent(candidate))
                return RoutePublishResult.Reject("AUTHORITY_CHANGED", "the authoritative snapshot or ownership changed before P5");

            if (!_registry.TryGet(binding.PluginId, out var record) || record is null)
                return RoutePublishResult.Reject("INSTANCE_NOT_REGISTERED", "no registered instance for P5");
            if (!_registry.TryGetPublished(binding.PluginId, out var published)
                || published is null
                || published.Instance.State is not (RegisteredInstanceState.Starting or RegisteredInstanceState.Ready)
                || published.Instance.AlcId != binding.AlcId
                || published.Instance.CommitGeneration != candidate.Snapshot.Generation)
            {
                return RoutePublishResult.Reject("PUBLICATION_TOKEN_MISSING", "there is no exact Starting publication token for this instance/generation");
            }
            if (record.State is not (RegisteredInstanceState.Starting or RegisteredInstanceState.Ready))
                return RoutePublishResult.Reject("INSTANCE_NOT_STARTING", $"the instance is {record.State}");
            if (record.Binding.AlcId != binding.AlcId
                || record.Binding.Generation != binding.Generation
                || !string.Equals(record.Binding.Version, binding.Version, StringComparison.Ordinal)
                || !string.Equals(record.Binding.PackageHash, binding.PackageHash, StringComparison.OrdinalIgnoreCase)
                || record.CommitGeneration != candidate.Snapshot.Generation)
            {
                return RoutePublishResult.Reject("INSTANCE_MISMATCH", "the instance binding/commit generation does not match P5");
            }

            if (!_sessions.IsBindingCurrent(session) || _sessions.Current.AuthorizationVersion != authorizationVersion)
                return RoutePublishResult.Reject("SESSION_CHANGED", "the session/authorization changed before P5");
            if (_security is not null && _security.PolicyRevision != policyRevision)
                return RoutePublishResult.Reject("POLICY_CHANGED", "the site policy revision changed before P5");

            return swap()
                ? RoutePublishResult.Ok
                : RoutePublishResult.Reject("SWAP_REFUSED", "the in-memory publication swap was refused");
        }
    }
}

public sealed record RoutePublishResult(bool Published, string? ReasonCode, string Detail)
{
    public static RoutePublishResult Ok { get; } = new(true, null, string.Empty);

    public static RoutePublishResult Reject(string reasonCode, string detail) => new(false, reasonCode, detail);
}
