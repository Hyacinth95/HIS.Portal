namespace HIS.Portal.SDK.Routing;

/// <summary>
/// Stable page identity: plugin + route + instance. The plugin version is deliberately not part
/// of the key, so an upgrade cannot create a second tab for the same business route.
/// </summary>
public readonly record struct PageKey : IEquatable<PageKey>
{
    public PageKey(PluginId pluginId, RouteId routeId, InstanceKey instanceKey)
    {
        PluginId = pluginId;
        RouteId = routeId;
        InstanceKey = instanceKey;
    }

    public PluginId PluginId { get; }

    public RouteId RouteId { get; }

    public InstanceKey InstanceKey { get; }

    public bool IsEmpty =>
        PluginId.IsEmpty || RouteId.IsEmpty || InstanceKey.IsEmpty;

    /// <summary>
    /// Creates a page key. Empty values are rejected here; full manifest canonicalization is
    /// S1 work. The instance key defaults to the singleton value "default".
    /// </summary>
    public static PageKey Create(
        string pluginId,
        string routeId,
        string instanceKey = "default")
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            throw new ArgumentException("Plugin id must not be empty.", nameof(pluginId));
        if (string.IsNullOrWhiteSpace(routeId))
            throw new ArgumentException("Route id must not be empty.", nameof(routeId));
        if (string.IsNullOrWhiteSpace(instanceKey))
            throw new ArgumentException("Instance key must not be empty.", nameof(instanceKey));

        return new PageKey(
            new PluginId(pluginId.Trim()),
            new RouteId(routeId.Trim()),
            new InstanceKey(instanceKey.Trim()));
    }

    /// <summary>Identity of a host-owned platform page; no business plugin is implied.</summary>
    public static PageKey ForHost(string routeId, string instanceKey = "default") =>
        Create("host", routeId, instanceKey);

    public bool Equals(PageKey other) =>
        string.Equals(PluginId.Value, other.PluginId.Value, StringComparison.Ordinal)
        && string.Equals(RouteId.Value, other.RouteId.Value, StringComparison.Ordinal)
        && string.Equals(InstanceKey.Value, other.InstanceKey.Value, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode()
    {
        var plugin = StringComparer.Ordinal.GetHashCode(PluginId.Value ?? string.Empty);
        var route = StringComparer.Ordinal.GetHashCode(RouteId.Value ?? string.Empty);
        var instance = StringComparer.OrdinalIgnoreCase.GetHashCode(InstanceKey.Value ?? string.Empty);
        return HashCode.Combine(plugin, route, instance);
    }

    public override string ToString() =>
        $"{PluginId.Value}/{RouteId.Value}/{InstanceKey.Value}";
}
