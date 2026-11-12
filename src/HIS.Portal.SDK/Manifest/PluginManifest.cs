namespace HIS.Portal.SDK.Manifest;

/// <summary>
/// Plugin manifest for <c>schemaVersion=1</c> (implementation design section 6.1.1).
/// The publisher is deliberately absent: it is derived from the signing certificate's SPKI /
/// keyId, never from a manifest field, so a plugin cannot claim trust by writing JSON.
/// </summary>
public sealed record PluginManifest
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public required string Id { get; init; }

    public required string Version { get; init; }

    public required string DisplayName { get; init; }

    public required PluginEntryPoint Entry { get; init; }

    public required SdkRange Sdk { get; init; }

    public required RuntimeTarget Runtime { get; init; }

    public IReadOnlyList<RouteManifest> Routes { get; init; } = Array.Empty<RouteManifest>();

    public IReadOnlyList<string> Capabilities { get; init; } = Array.Empty<string>();

    public IReadOnlyList<PluginDependency> Dependencies { get; init; } = Array.Empty<PluginDependency>();

    /// <summary>
    /// Unknown <c>x-</c> prefixed fields. They are diagnostics only and never affect trust,
    /// routing or compatibility decisions.
    /// </summary>
    public IReadOnlyList<string> DiagnosticExtensionFields { get; init; } = Array.Empty<string>();
}

/// <summary>Manifest entry point: a package-relative assembly path plus a namespace-qualified type.</summary>
public sealed record PluginEntryPoint(string Assembly, string Type);

/// <summary>SDK/host compatibility range declared by the plugin.</summary>
public sealed record SdkRange(string ApiVersion, string MinHostVersion, string MaxHostVersion);

/// <summary>Target framework and runtime identifier declared by the plugin.</summary>
public sealed record RuntimeTarget(string Framework, string Rid);

/// <summary>
/// A manifest route. <c>requestedPermission</c> is a request only; the site policy decides.
/// <paramref name="AcceptsExternalOpen"/> is one half of the cross-plugin rule: another plugin may
/// open this route only when this flag is true AND it holds
/// <c>navigation.openExternal:&lt;thisPluginId&gt;</c>.
/// </summary>
public sealed record RouteManifest(
    string Id,
    string Title,
    RouteInstanceMode Instance,
    string? RequestedPermission = null,
    bool AcceptsExternalOpen = false);

/// <summary>Route instance mode. <c>singleton</c> is one tab per plugin/route; <c>keyed</c> is per instance key.</summary>
public enum RouteInstanceMode
{
    Singleton,
    Keyed,
}

/// <summary>A declared plugin dependency with an optional inclusive version range.</summary>
public sealed record PluginDependency(string Id, string? MinVersion = null, string? MaxVersion = null);
