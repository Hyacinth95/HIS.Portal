using HIS.Portal.SDK.Capabilities;
using HIS.Portal.SDK.Routing;
using HIS.Portal.SDK.Sessions;

namespace HIS.Portal.SDK.Plugins;

/// <summary>
/// Plugin entry contract (implementation design section 4.4). The host/loader creates exactly one
/// instance, calls the lifecycle methods in order and never assumes any method is re-entrant.
/// </summary>
public interface IPlugin
{
    ValueTask InitializeAsync(IPluginContext context, CancellationToken cancellationToken);

    ValueTask StartAsync(CancellationToken cancellationToken);

    IPluginPageFactory CreatePageFactory();

    ValueTask<StopReadiness> CanStopAsync(CancellationToken cancellationToken);

    ValueTask StopAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Trial contract (candidate A). Activation requires the entry type to implement it; a missing
/// implementation is rejected with <c>TrialContractMissing</c> before any trial code runs.
/// This ABI is not frozen before S5.
/// </summary>
public interface IPluginTrial
{
    ValueTask InitializeTrialAsync(ITrialPluginContext context, CancellationToken cancellationToken);

    ValueTask<PluginHealthResult> CheckHealthAsync(IPluginHealthContext context, CancellationToken cancellationToken);

    ValueTask ReleaseTrialAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The formal plugin context. Deliberately narrow: no <see cref="IServiceProvider"/>, no window,
/// no token and no connection string is reachable from here.
/// </summary>
public interface IPluginContext
{
    PluginId PluginId { get; }

    string Version { get; }

    ISessionContext Session { get; }

    /// <summary>
    /// Capability proxy bound to this exact instance and session. The runtime rejects a stale or
    /// disposed handle instead of authorizing with an old identity; the plugin cannot reach the
    /// authorization service itself.
    /// </summary>
    ICapabilityPort Capabilities { get; }

    /// <summary>Navigation goes through the host gate; a plugin cannot mount a page directly.</summary>
    INavigationPort Navigation { get; }
}

/// <summary>Restricted trial context: no formal permissions, no routing, no storage writes.</summary>
public interface ITrialPluginContext
{
    PluginId PluginId { get; }

    string Version { get; }
}

/// <summary>Read-only inputs for a health check.</summary>
public interface IPluginHealthContext
{
    DateTimeOffset UtcNow { get; }
}

/// <summary>Result of a plugin health check. Only an explicit healthy result allows activation.</summary>
public sealed record PluginHealthResult(bool IsHealthy, string? ReasonCode = null, string? Message = null)
{
    public static PluginHealthResult Ok { get; } = new(true);

    public static PluginHealthResult Unhealthy(string reasonCode, string message) => new(false, reasonCode, message);
}

/// <summary>Answer to <see cref="IPlugin.CanStopAsync"/>; a blocked plugin must not be stopped.</summary>
public sealed record StopReadiness(bool CanStop, string? ReasonCode = null, string? Reason = null)
{
    public static StopReadiness Ready { get; } = new(true);

    public static StopReadiness Blocked(string reasonCode, string reason) => new(false, reasonCode, reason);
}

/// <summary>Creates plugin pages. The host supplies the key; the plugin never invents one.</summary>
public interface IPluginPageFactory
{
    IPluginPage CreatePage(PluginPageRequest request);
}

/// <summary>Input for page creation: the resolved page key plus optional route parameters.</summary>
public sealed record PluginPageRequest(
    PageKey Key,
    IReadOnlyDictionary<string, string>? Parameters = null);
