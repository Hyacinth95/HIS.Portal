namespace HIS.Portal.SDK.Sessions;

/// <summary>
/// Session state exposed to plugins. It carries no user identity, token or credential: plugins
/// receive an opaque epoch and a coarse state, and must ask the host for any further decision.
/// Session transitions themselves are S4 work.
/// </summary>
public enum SessionState
{
    None,
    Authenticated,

    /// <summary>The same authenticated session is temporarily locked; interaction is blocked.</summary>
    Locked,
    Expired,

    /// <summary>Expired/lost and awaiting re-authentication; pages and drafts stay open.</summary>
    Frozen,
}

/// <summary>Read-only session view for plugin code.</summary>
public interface ISessionContext
{
    SessionState State { get; }

    /// <summary>Monotonic session epoch; changes on every new authenticated session.</summary>
    long Epoch { get; }
}

/// <summary>Raised by the host when the session state or epoch changes.</summary>
public sealed class SessionChangedEventArgs : EventArgs
{
    public SessionChangedEventArgs(SessionState previousState, SessionState currentState, long epoch)
    {
        PreviousState = previousState;
        CurrentState = currentState;
        Epoch = epoch;
    }

    public SessionState PreviousState { get; }

    public SessionState CurrentState { get; }

    public long Epoch { get; }
}
