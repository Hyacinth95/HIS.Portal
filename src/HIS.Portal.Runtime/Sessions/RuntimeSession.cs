using HIS.Portal.SDK.Sessions;

namespace HIS.Portal.Runtime.Sessions;

/// <summary>
/// Stable, host-owned identity of a signed-in principal. It is deliberately not an SDK type: plugins
/// only ever see the coarse <see cref="ISessionContext"/> (state + epoch). DisplayName is for UI
/// only and is never part of identity comparison; identity is the stable subject plus the approved
/// organization/department/job-title scopes returned by the identity service.
/// </summary>
public sealed record SessionPrincipal
{
    public required string SubjectId { get; init; }

    public required string OrganizationId { get; init; }

    public required string DepartmentId { get; init; }

    public string DisplayName { get; init; } = string.Empty;

    public IReadOnlyList<string> JobTitles { get; init; } = Array.Empty<string>();

    /// <summary>Scopes the identity/policy service actually approved for this sign-in.</summary>
    public IReadOnlySet<string> ApprovedScopes { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    public string PolicyVersion { get; init; } = string.Empty;

    public SessionPrincipalNormalized Normalize() => new(
        SubjectId.Trim(),
        OrganizationId.Trim(),
        DepartmentId.Trim(),
        JobTitles
            .Where(title => !string.IsNullOrWhiteSpace(title))
            .Select(title => title.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(title => title, StringComparer.Ordinal)
            .ToArray(),
        ApprovedScopes
            .Where(scope => !string.IsNullOrWhiteSpace(scope))
            .Select(scope => scope.Trim())
            .OrderBy(scope => scope, StringComparer.Ordinal)
            .ToArray(),
        PolicyVersion);

    /// <summary>
    /// Same-identity rule: stable subject + organization + department + job-title set. DisplayName is
    /// intentionally excluded; approved scopes may legitimately change on re-authentication.
    /// </summary>
    public bool IsSameIdentity(SessionPrincipal other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var left = Normalize();
        var right = other.Normalize();
        return string.Equals(left.SubjectId, right.SubjectId, StringComparison.Ordinal)
               && string.Equals(left.OrganizationId, right.OrganizationId, StringComparison.Ordinal)
               && string.Equals(left.DepartmentId, right.DepartmentId, StringComparison.Ordinal)
               && left.JobTitles.SequenceEqual(right.JobTitles, StringComparer.Ordinal);
    }

    /// <summary>Opaque, non-reversible identity digest for audit/telemetry.</summary>
    public string SubjectDigest => SessionDigest.Of(SubjectId, OrganizationId, DepartmentId);

    /// <summary>
    /// Full stable-identity fingerprint: subject + organization + department + job-title set. It
    /// deliberately excludes display name and approved scopes, so a kit/session token change is still
    /// the same identity, while a different person or a changed job-title set is not.
    /// </summary>
    public string IdentityFingerprint
    {
        get
        {
            var normalized = Normalize();
            return SessionDigest.Of(
                normalized.SubjectId,
                normalized.OrganizationId,
                normalized.DepartmentId,
                string.Join('\u001e', normalized.JobTitles));
        }
    }
}

/// <summary>Normalized projection used only for comparison; never exposed to plugins.</summary>
public sealed record SessionPrincipalNormalized(
    string SubjectId,
    string OrganizationId,
    string DepartmentId,
    IReadOnlyList<string> JobTitles,
    IReadOnlyList<string> ApprovedScopes,
    string PolicyVersion);

public enum RuntimeSessionState
{
    None,
    Authenticated,
    Locked,
    Expired,
    Frozen,
}

/// <summary>Immutable session snapshot. Every transition publishes a new instance.</summary>
public sealed record RuntimeSessionSnapshot(
    string SessionId,
    long Epoch,
    RuntimeSessionState State,
    SessionPrincipal? Principal,
    DateTimeOffset? AuthenticatedAt,
    DateTimeOffset? ExpiresAt,
    long AuthorizationVersion,
    string? ReasonCode)
{
    public static RuntimeSessionSnapshot Disconnected { get; } = new(
        string.Empty,
        0,
        RuntimeSessionState.None,
        null,
        null,
        null,
        0,
        SessionReasonCodes.NotConnected);

    public bool IsAuthenticated => State == RuntimeSessionState.Authenticated;

    public bool IsInteractive => IsAuthenticated;

    public SessionState SdkState => State switch
    {
        RuntimeSessionState.Authenticated => SessionState.Authenticated,
        RuntimeSessionState.Locked => SessionState.Locked,
        RuntimeSessionState.Expired => SessionState.Expired,
        RuntimeSessionState.Frozen => SessionState.Frozen,
        _ => SessionState.None,
    };
}

/// <summary>Binding captured by a page/capability/navigation operation.</summary>
public readonly record struct SessionBinding(
    string SessionId,
    long Epoch,
    long AuthorizationVersion,
    RuntimeSessionState State)
{
    public bool IsNone => string.IsNullOrEmpty(SessionId) || Epoch == 0;
}

public enum SessionOpenStatus
{
    Opened,
    AlreadyAuthenticated,
    ReauthenticationRequired,
    Sealed,
    IdentityMismatch,
    InvalidPrincipal,
}

public sealed record SessionOpenResult(SessionOpenStatus Status, RuntimeSessionSnapshot Session, string? ReasonCode)
{
    public bool Opened => Status is SessionOpenStatus.Opened or SessionOpenStatus.AlreadyAuthenticated;
}

public enum ReauthenticationStatus
{
    Completed,
    IdentityMismatch,
    NotFrozen,
    InvalidPrincipal,
}

public sealed record ReauthenticationResult(
    ReauthenticationStatus Status,
    RuntimeSessionSnapshot Session,
    string? ReasonCode);

/// <summary>Raised when the interaction gates are closing, before the new state is published.</summary>
public sealed class SessionGateEventArgs : EventArgs
{
    public SessionGateEventArgs(RuntimeSessionSnapshot previous, RuntimeSessionSnapshot next, string reasonCode)
    {
        Previous = previous;
        Next = next;
        ReasonCode = reasonCode;
    }

    public RuntimeSessionSnapshot Previous { get; }

    public RuntimeSessionSnapshot Next { get; }

    public string ReasonCode { get; }
}

/// <summary>Raised when the old identity's pages must be sealed (tabs hidden, drafts retained).</summary>
public sealed class SessionSealedEventArgs : EventArgs
{
    public SessionSealedEventArgs(RuntimeSessionSnapshot sealedSession, SessionPrincipal sealedPrincipal)
    {
        SealedSession = sealedSession;
        SealedPrincipal = sealedPrincipal;
    }

    public RuntimeSessionSnapshot SealedSession { get; }

    public SessionPrincipal SealedPrincipal { get; }
}

public static class SessionReasonCodes
{
    public const string NotConnected = "SESSION_NOT_CONNECTED";
    public const string Locked = "SESSION_LOCKED";
    public const string Expired = "SESSION_EXPIRED";
    public const string Frozen = "SESSION_FROZEN";
    public const string ReauthenticationRequired = "SESSION_REAUTH_REQUIRED";
    public const string Sealed = "SESSION_SEALED";
    public const string IdentityMismatch = "SESSION_IDENTITY_MISMATCH";
    public const string AlreadyAuthenticated = "SESSION_ALREADY_AUTHENTICATED";
    public const string InvalidPrincipal = "SESSION_PRINCIPAL_INVALID";
    public const string NotFrozen = "SESSION_NOT_FROZEN";
    public const string Timeout = "SESSION_TIMEOUT";
    public const string AuthorizationDenied = "SESSION_AUTHORIZATION_DENIED";
    public const string StaleBinding = "SESSION_STALE_BINDING";
}

/// <summary>Stable non-reversible digest used for audit correlation only.</summary>
public static class SessionDigest
{
    public static string Of(params string?[] parts)
    {
        var material = string.Join('\u001f', parts.Select(part => part ?? string.Empty));
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(material));
        return Convert.ToHexString(bytes.AsSpan(0, 16)).ToLowerInvariant();
    }
}
