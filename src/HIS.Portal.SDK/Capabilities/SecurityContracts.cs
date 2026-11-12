namespace HIS.Portal.SDK.Capabilities;

/// <summary>
/// Plugin-facing capability request. <see cref="AdditionalPermission"/> may only add a constraint;
/// the host always computes the authoritative requirement set from trusted policy and rejects a
/// request that tries to lower a route, capability or job-title requirement.
/// </summary>
public sealed record AuthorizationRequest(
    string Capability,
    string Resource,
    string? AdditionalPermission = null);

/// <summary>Authorization answer. <see cref="AuditId"/> identifies the mandatory audit record.</summary>
public sealed record AuthorizationDecision(bool Allowed, string ReasonCode, string? AuditId = null)
{
    public static AuthorizationDecision Allow(string auditId) => new(true, string.Empty, auditId);

    public static AuthorizationDecision Deny(string reasonCode, string? auditId = null) =>
        new(false, reasonCode, auditId);
}

/// <summary>
/// The host-owned authorization service. Plugins never receive this instance directly: the runtime
/// hands out a per-instance <see cref="ICapabilityPort"/> whose binding is checked on every call.
/// </summary>
public interface IAuthorizationService
{
    ValueTask<AuthorizationDecision> CheckAsync(
        AuthorizationRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>An approval request raised by a plugin. It is a request; host policy may narrow it.</summary>
public sealed record ApprovalRequest(
    string Reason,
    IReadOnlyList<string> RequiredJobTitles,
    string Scope,
    TimeSpan TimeToLive);

public enum ApprovalState
{
    Approved,
    Denied,
    Cancelled,
    Expired,
}

/// <summary>Approval answer. Approval IDs are single-use and bound to the request identity.</summary>
public sealed record ApprovalResult(
    ApprovalState State,
    string? ApproverUserId,
    string? AuditId,
    DateTimeOffset? ExpiresAt);

public interface IApprovalService
{
    ValueTask<ApprovalResult> RequestAsync(
        ApprovalRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Bound capability proxy handed to one plugin instance. Every call re-checks that the instance,
/// session epoch and authorization version it captured are still current; a disposed or stale
/// handle is rejected instead of authorizing with an old identity.
/// </summary>
public interface ICapabilityPort
{
    ValueTask<AuthorizationDecision> InvokeAsync(
        AuthorizationRequest request,
        CancellationToken cancellationToken = default);
}
