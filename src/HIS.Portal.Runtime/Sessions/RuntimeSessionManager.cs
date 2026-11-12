using HIS.Portal.SDK.Sessions;

namespace HIS.Portal.Runtime.Sessions;

/// <summary>
/// The in-process session authority. It owns the only mutable session state and publishes immutable
/// snapshots. Ordering is part of the contract: a transition that closes interaction first closes
/// the capability/navigation gates (the published state already denies), then raises
/// <see cref="GatesClosing"/>, then <see cref="Changed"/> and only then <see cref="FreezeRequested"/>
/// (so a mask is applied after the gates are closed). An expiry never releases pages or drafts.
///
/// Identity is the stable subject plus org/department/job-title scopes returned by the identity
/// service. DisplayName is never compared. Every successful new sign-in gets a new SessionId and a
/// strictly increasing epoch; a re-authentication of the same identity also gets a new SessionId and
/// epoch, while the sealed principal keeps the old pages and drafts recoverable.
/// </summary>
public sealed class RuntimeSessionManager
{
    private readonly object _sync = new();

    /// <summary>
    /// The single in-memory linearization root shared with the route commit boundary, the stop gate
    /// and the capability proxy: a session transition, a gate close and a final commit cannot
    /// interleave, so whichever wins is observably ordered.
    /// </summary>
    public object LinearizationRoot => _sync;
    private readonly TimeProvider _time;
    private readonly TimeSpan _defaultLifetime;
    private long _epoch;
    private long _authorizationVersion;
    private long _sessionSequence;
    private RuntimeSessionSnapshot _current = RuntimeSessionSnapshot.Disconnected;
    private SessionPrincipal? _sealedPrincipal;
    private bool _sealed;

    public RuntimeSessionManager(TimeProvider? time = null, TimeSpan? defaultLifetime = null)
    {
        _time = time ?? TimeProvider.System;
        _defaultLifetime = defaultLifetime ?? TimeSpan.FromMinutes(30);
    }

    /// <summary>A manager that can never authenticate; used when no S4 composition is attached.</summary>
    public static RuntimeSessionManager DisconnectedOnly { get; } = new();

    public RuntimeSessionSnapshot Current => Volatile.Read(ref _current);

    public long Epoch => Current.Epoch;

    public bool IsInteractive => Current.IsInteractive;

    /// <summary>Raised when the session state or epoch changes (SDK-shaped arguments).</summary>
    public event EventHandler<SessionChangedEventArgs>? Changed;

    /// <summary>Raised before the state is published, so listeners close gates first.</summary>
    public event EventHandler<SessionGateEventArgs>? GatesClosing;

    /// <summary>Raised after <see cref="Changed"/> when protected content must be masked.</summary>
    public event EventHandler<SessionGateEventArgs>? FreezeRequested;

    public event EventHandler? Reauthenticated;

    /// <summary>Raised when an old identity's pages must be sealed before a new identity signs in.</summary>
    public event EventHandler<SessionSealedEventArgs>? Sealed;

    public SessionOpenResult Begin(SessionPrincipal principal, TimeSpan? lifetime = null)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (!IsValidPrincipal(principal))
            return new SessionOpenResult(SessionOpenStatus.InvalidPrincipal, Current, SessionReasonCodes.InvalidPrincipal);

        RuntimeSessionSnapshot previous;
        RuntimeSessionSnapshot next;
        lock (_sync)
        {
            previous = _current;
            if (previous.State is RuntimeSessionState.Expired or RuntimeSessionState.Frozen)
            {
                var status = _sealed ? SessionOpenStatus.Sealed : SessionOpenStatus.ReauthenticationRequired;
                var reason = _sealed ? SessionReasonCodes.Sealed : SessionReasonCodes.ReauthenticationRequired;
                return new SessionOpenResult(status, previous, reason);
            }

            if (previous.State is RuntimeSessionState.Authenticated or RuntimeSessionState.Locked)
                return new SessionOpenResult(SessionOpenStatus.AlreadyAuthenticated, previous, SessionReasonCodes.AlreadyAuthenticated);

            next = CreateSession(principal, lifetime, previous.AuthorizationVersion + 1);
            _sealed = false;
            _sealedPrincipal = null;
            Volatile.Write(ref _current, next);
        }

        Publish(previous, next, SessionReasonCodes.NotConnected);
        return new SessionOpenResult(SessionOpenStatus.Opened, next, null);
    }

    /// <summary>Temporarily locks the same session; drafts stay untouched and no release happens.</summary>
    public bool Lock(string reasonCode = SessionReasonCodes.Locked)
    {
        RuntimeSessionSnapshot previous;
        RuntimeSessionSnapshot next;
        lock (_sync)
        {
            previous = _current;
            if (previous.State != RuntimeSessionState.Authenticated)
                return false;

            next = previous with
            {
                State = RuntimeSessionState.Locked,
                AuthorizationVersion = ++_authorizationVersion,
                ReasonCode = reasonCode,
            };
            Volatile.Write(ref _current, next);
        }

        Publish(previous, next, reasonCode);
        return true;
    }

    public bool Unlock()
    {
        RuntimeSessionSnapshot previous;
        RuntimeSessionSnapshot next;
        lock (_sync)
        {
            previous = _current;
            if (previous.State != RuntimeSessionState.Locked)
                return false;

            next = previous with
            {
                State = RuntimeSessionState.Authenticated,
                AuthorizationVersion = ++_authorizationVersion,
                ReasonCode = null,
            };
            Volatile.Write(ref _current, next);
        }

        Publish(previous, next, SessionReasonCodes.NotConnected);
        return true;
    }

    /// <summary>
    /// Expires the current session. Gates close first, the state is published second, the mask event
    /// is raised last. Pages, edit state and drafts are never touched here.
    /// </summary>
    public bool Expire(string reasonCode = SessionReasonCodes.Expired)
    {
        RuntimeSessionSnapshot previous;
        RuntimeSessionSnapshot next;
        lock (_sync)
        {
            previous = _current;
            if (previous.State is not (RuntimeSessionState.Authenticated or RuntimeSessionState.Locked))
                return false;

            next = previous with
            {
                State = RuntimeSessionState.Expired,
                AuthorizationVersion = ++_authorizationVersion,
                ReasonCode = reasonCode,
            };
            Volatile.Write(ref _current, next);
        }

        Publish(previous, next, reasonCode);
        FreezeRequested?.Invoke(this, new SessionGateEventArgs(previous, next, reasonCode));
        return true;
    }

    /// <summary>Moves an expired session into the explicit "re-authentication pending" state.</summary>
    public bool BeginReauthentication()
    {
        RuntimeSessionSnapshot previous;
        RuntimeSessionSnapshot next;
        lock (_sync)
        {
            previous = _current;
            if (previous.State != RuntimeSessionState.Expired)
                return false;

            next = previous with
            {
                State = RuntimeSessionState.Frozen,
                ReasonCode = SessionReasonCodes.ReauthenticationRequired,
            };
            Volatile.Write(ref _current, next);
        }

        Publish(previous, next, SessionReasonCodes.ReauthenticationRequired);
        return true;
    }

    /// <summary>
    /// Completes a same-identity re-authentication. A different identity is rejected here; the host
    /// must seal the old identity first (see <see cref="Seal"/>) and then call <see cref="Begin"/>.
    /// </summary>
    public ReauthenticationResult CompleteReauthentication(SessionPrincipal principal, TimeSpan? lifetime = null)
    {
        ArgumentNullException.ThrowIfNull(principal);
        if (!IsValidPrincipal(principal))
            return new ReauthenticationResult(ReauthenticationStatus.InvalidPrincipal, Current, SessionReasonCodes.InvalidPrincipal);

        RuntimeSessionSnapshot previous;
        RuntimeSessionSnapshot next;
        lock (_sync)
        {
            previous = _current;
            if (previous.State is not (RuntimeSessionState.Frozen or RuntimeSessionState.Expired))
                return new ReauthenticationResult(ReauthenticationStatus.NotFrozen, previous, SessionReasonCodes.NotFrozen);

            if (_sealed || previous.Principal is null || !previous.Principal.IsSameIdentity(principal))
                return new ReauthenticationResult(ReauthenticationStatus.IdentityMismatch, previous, SessionReasonCodes.IdentityMismatch);

            next = CreateSession(principal, lifetime, previous.AuthorizationVersion + 1);
            Volatile.Write(ref _current, next);
        }

        Publish(previous, next, SessionReasonCodes.NotConnected);
        Reauthenticated?.Invoke(this, EventArgs.Empty);
        return new ReauthenticationResult(ReauthenticationStatus.Completed, next, null);
    }

    /// <summary>
    /// Marks the current (expired/frozen) session as sealed for another identity. The sealed
    /// principal and snapshot stay reachable through <see cref="SealedPrincipal"/> so its in-memory
    /// pages and drafts can be restored when that identity signs in again.
    /// </summary>
    public bool Seal()
    {
        RuntimeSessionSnapshot previous;
        RuntimeSessionSnapshot next;
        SessionPrincipal principal;
        lock (_sync)
        {
            previous = _current;
            if (previous.State == RuntimeSessionState.None || previous.Principal is null)
                return false;

            principal = previous.Principal;
            _sealed = true;
            _sealedPrincipal = principal;

            // The old session is closed, not frozen in place: the host seals its pages first and a
            // different identity may then Begin a fresh session. The sealed principal/digest is kept
            // so the same identity can restore its in-memory pages later.
            next = RuntimeSessionSnapshot.Disconnected with
            {
                Epoch = previous.Epoch,
                AuthorizationVersion = ++_authorizationVersion,
                ReasonCode = SessionReasonCodes.Sealed,
            };
            Volatile.Write(ref _current, next);
        }

        Publish(previous, next, SessionReasonCodes.Sealed);
        Sealed?.Invoke(this, new SessionSealedEventArgs(next, principal));
        return true;
    }

    public SessionPrincipal? SealedPrincipal
    {
        get
        {
            lock (_sync)
                return _sealedPrincipal;
        }
    }

    public bool IsSealed
    {
        get
        {
            lock (_sync)
                return _sealed;
        }
    }

    /// <summary>
    /// Explicit sign-out/abandon. The caller must already have collected the user's explicit
    /// abandon decision for every dirty page and written the mandatory audit record.
    /// </summary>
    public bool SignOut(string reasonCode)
    {
        RuntimeSessionSnapshot previous;
        RuntimeSessionSnapshot next;
        lock (_sync)
        {
            previous = _current;
            if (previous.State == RuntimeSessionState.None)
                return false;

            next = RuntimeSessionSnapshot.Disconnected with
            {
                Epoch = previous.Epoch,
                AuthorizationVersion = ++_authorizationVersion,
                ReasonCode = reasonCode,
            };
            _sealed = false;
            _sealedPrincipal = null;
            Volatile.Write(ref _current, next);
        }

        Publish(previous, next, reasonCode);
        return true;
    }

    /// <summary>Evaluates clock expiry; the returned snapshot is the one admission must use.</summary>
    public RuntimeSessionSnapshot Evaluate()
    {
        var current = Current;
        if (current.State is RuntimeSessionState.Authenticated or RuntimeSessionState.Locked
            && current.ExpiresAt is { } expiresAt
            && _time.GetUtcNow() >= expiresAt)
        {
            Expire(SessionReasonCodes.Expired);
            return Current;
        }

        return current;
    }

    public SessionBinding CaptureBinding()
    {
        var current = Current;
        return new SessionBinding(current.SessionId, current.Epoch, current.AuthorizationVersion, current.State);
    }

    /// <summary>
    /// True only when the binding still describes the current authenticated session with the same
    /// authorization version. Locked/expired/frozen sessions never satisfy it.
    /// </summary>
    public bool IsBindingCurrent(SessionBinding binding)
    {
        if (binding.IsNone)
            return false;

        var current = Current;
        return current.IsInteractive
               && string.Equals(current.SessionId, binding.SessionId, StringComparison.Ordinal)
               && current.Epoch == binding.Epoch
               && current.AuthorizationVersion == binding.AuthorizationVersion;
    }

    /// <summary>
    /// Session-identity test used for page interaction: the same session id/epoch must still be
    /// authenticated. Authorization-version bumps (lock/unlock) do not permanently strand a page;
    /// a re-authentication produces a new epoch and the page must be rebound explicitly.
    /// </summary>
    public bool IsBindingSessionCurrent(SessionBinding binding)
    {
        if (binding.IsNone)
            return false;

        var current = Current;
        return current.IsInteractive
               && string.Equals(current.SessionId, binding.SessionId, StringComparison.Ordinal)
               && current.Epoch == binding.Epoch;
    }

    /// <summary>Coarse session authorization used by the S4 security layer (scope membership).</summary>
    public SessionAuthorization Authorize(string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        var current = Evaluate();
        var binding = new SessionBinding(current.SessionId, current.Epoch, current.AuthorizationVersion, current.State);
        if (current.State != RuntimeSessionState.Authenticated || current.Principal is null)
        {
            var reason = current.State switch
            {
                RuntimeSessionState.Locked => SessionReasonCodes.Locked,
                RuntimeSessionState.Expired => SessionReasonCodes.Expired,
                RuntimeSessionState.Frozen => SessionReasonCodes.Frozen,
                _ => SessionReasonCodes.NotConnected,
            };
            return new SessionAuthorization(false, reason, binding, null);
        }

        if (!current.Principal.ApprovedScopes.Contains(scope))
            return new SessionAuthorization(false, SessionReasonCodes.AuthorizationDenied, binding, current.Principal);

        return new SessionAuthorization(true, string.Empty, binding, current.Principal);
    }

    private RuntimeSessionSnapshot CreateSession(SessionPrincipal principal, TimeSpan? lifetime, long authorizationVersion)
    {
        var now = _time.GetUtcNow();
        var effective = lifetime ?? _defaultLifetime;
        return new RuntimeSessionSnapshot(
            $"sess-{++_sessionSequence:x8}-{Guid.NewGuid():N}"[..37],
            ++_epoch,
            RuntimeSessionState.Authenticated,
            principal,
            now,
            effective <= TimeSpan.Zero ? null : now + effective,
            authorizationVersion,
            null);
    }

    private void Publish(RuntimeSessionSnapshot previous, RuntimeSessionSnapshot next, string reasonCode)
    {
        GatesClosing?.Invoke(this, new SessionGateEventArgs(previous, next, reasonCode));
        Changed?.Invoke(this, new SessionChangedEventArgs(previous.SdkState, next.SdkState, next.Epoch));
    }

    private static bool IsValidPrincipal(SessionPrincipal principal) =>
        !string.IsNullOrWhiteSpace(principal.SubjectId);
}

public readonly record struct SessionAuthorization(
    bool Allowed,
    string ReasonCode,
    SessionBinding Binding,
    SessionPrincipal? Principal);

/// <summary>
/// Read-only SDK view over the session authority. It exposes only the coarse state and epoch; the
/// real principal never crosses into plugin code.
/// </summary>
public sealed class RuntimeSessionView(RuntimeSessionManager manager) : ISessionContext
{
    public SessionState State => manager.Current.SdkState;

    public long Epoch => manager.Current.Epoch;
}
