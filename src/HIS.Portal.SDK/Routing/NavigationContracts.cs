namespace HIS.Portal.SDK.Routing;

/// <summary>Navigation outcome. <see cref="NavigationResult.Busy"/> carries a stable reason code.</summary>
public enum NavigationResult
{
    Opened,
    Activated,
    Denied,
    NotFound,
    Busy,
    Failed,
}

/// <summary>
/// Stable navigation answer. Reason codes refine <see cref="NavigationResult.Busy"/> into
/// SERVICE_NOT_READY / AWAITING_SESSION / INSTANCE_NOT_RUNNING / INSTANCE_STARTING /
/// ROUTE_NOT_PUBLISHED / GATE_CLOSED / GENERATION_MISMATCH / RECOVERY_PENDING, and
/// <see cref="NavigationResult.Denied"/> into policy/permission reasons.
/// </summary>
public sealed record NavigationOutcome(
    NavigationResult Result,
    string? ReasonCode = null,
    string? Detail = null)
{
    public bool Succeeded => Result is NavigationResult.Opened or NavigationResult.Activated;
}

/// <summary>One route request. Parameters are validated and bounded by the host before use.</summary>
public sealed record RouteRequest(
    PageKey Key,
    IReadOnlyDictionary<string, string>? Parameters = null);

/// <summary>
/// Plugin-facing navigation port. It routes through the same gate/admission pipeline as the shell
/// menu, search, tab selection, deep link and message bridge; a plugin can never open a page
/// directly.
/// </summary>
public interface INavigationPort
{
    ValueTask<NavigationOutcome> OpenAsync(
        RouteRequest request,
        CancellationToken cancellationToken = default);
}
