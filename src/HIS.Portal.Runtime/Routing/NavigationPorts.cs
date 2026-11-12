using HIS.Portal.Runtime.Security;
using HIS.Portal.SDK.Capabilities;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Runtime.Routing;

/// <summary>
/// Host-side navigation broker. Every plugin-requested open goes through the same route gate and
/// admission pipeline as the shell menu/search/tab entries; the broker receives the source instance
/// binding so cross-plugin checks cannot be spoofed by the plugin.
/// </summary>
public interface IPluginNavigationBroker
{
    ValueTask<NavigationOutcome> OpenAsync(
        PluginInstanceBinding source,
        RouteRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>Navigation proxy bound to one exact plugin instance; a stale handle is rejected.</summary>
public sealed class RuntimeNavigationPort(
    IPluginNavigationBroker broker,
    IPluginInstanceAuthority authority,
    PluginInstanceBinding binding) : INavigationPort
{
    public async ValueTask<NavigationOutcome> OpenAsync(
        RouteRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!binding.IsComplete || !authority.IsCurrentInstance(binding))
            return new NavigationOutcome(NavigationResult.Denied, S4ReasonCodes.StaleCapabilityHandle);

        return await broker.OpenAsync(binding, request, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Deny-by-default port used when no S4 security/navigation composition is attached.</summary>
public sealed class DeniedNavigationBroker : IPluginNavigationBroker
{
    public static DeniedNavigationBroker Instance { get; } = new();

    public ValueTask<NavigationOutcome> OpenAsync(
        PluginInstanceBinding source,
        RouteRequest request,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new NavigationOutcome(NavigationResult.Denied, S4ReasonCodes.SessionUnavailable));
}

/// <summary>Capability port that always denies; used when no security service is attached.</summary>
public sealed class DeniedCapabilityPort : ICapabilityPort
{
    public static DeniedCapabilityPort Instance { get; } = new();

    public ValueTask<AuthorizationDecision> InvokeAsync(
        AuthorizationRequest request,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(AuthorizationDecision.Deny(S4ReasonCodes.SessionUnavailable));
}
