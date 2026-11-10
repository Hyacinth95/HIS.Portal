namespace HIS.Portal.Packaging;

/// <summary>
/// Package size/count/ratio limits. The defaults are the S1 test policy from the implementation
/// design (100 MB package, 250 MB expanded, 5,000 files); production values still need approval.
/// </summary>
public sealed record PackagePolicy(
    long MaxPackageBytes = 100L * 1024 * 1024,
    long MaxExpandedBytes = 250L * 1024 * 1024,
    int MaxFiles = 5000,
    int MaxPathSegments = 32,
    double MaxCompressionRatio = 200d,
    long MinRatioCheckBytes = 10L * 1024 * 1024)
{
    public static PackagePolicy TestDefault { get; } = new();
}

/// <summary>
/// Clock policy: how far the wall clock may sit below the persisted high-water mark before the
/// verifier treats it as a rollback, how far into the future trust data may be, and the plausible
/// year range that rejects obviously broken time sources.
/// </summary>
public sealed record PackageTimePolicy(
    TimeSpan? ClockRollbackTolerance = null,
    TimeSpan? FutureSkewTolerance = null,
    int MinPlausibleYear = 2020,
    int MaxPlausibleYear = 2200)
{
    public TimeSpan RollbackTolerance => ClockRollbackTolerance ?? TimeSpan.FromMinutes(5);

    public TimeSpan SkewTolerance => FutureSkewTolerance ?? TimeSpan.FromMinutes(10);

    public static PackageTimePolicy TestDefault { get; } = new();
}

/// <summary>Host facts used for the manifest compatibility step, supplied by the host at runtime.</summary>
public sealed record HostCompatibility(string HostVersion, string SdkApiVersion, string Framework, string Rid)
{
    /// <summary>The S1 test host: Windows x64, net10.0, SDK api 1.0.</summary>
    public static HostCompatibility S1TestHost { get; } = new("0.1.0", "1.0", "net10.0", "win-x64");
}

/// <summary>
/// Install policy seam. There is deliberately no permissive default: a missing policy denies.
/// Site policy signing/approval is RG-4, not S1.
/// </summary>
public interface IInstallPolicy
{
    string PolicyId { get; }

    bool IsPluginAllowed(string pluginId);

    bool AllowsDowngrade(string pluginId);
}

/// <summary>Simple allow-list policy used by tests and the package tool.</summary>
public sealed class AllowListInstallPolicy : IInstallPolicy
{
    private readonly HashSet<string> _allowedPluginIds;
    private readonly HashSet<string>? _downgradeAllowedPluginIds;

    public AllowListInstallPolicy(
        string policyId,
        IEnumerable<string> allowedPluginIds,
        IEnumerable<string>? downgradeAllowedPluginIds = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(policyId);
        ArgumentNullException.ThrowIfNull(allowedPluginIds);
        PolicyId = policyId;
        _allowedPluginIds = new HashSet<string>(allowedPluginIds, StringComparer.OrdinalIgnoreCase);
        _downgradeAllowedPluginIds = downgradeAllowedPluginIds is null
            ? null
            : new HashSet<string>(downgradeAllowedPluginIds, StringComparer.OrdinalIgnoreCase);
    }

    public string PolicyId { get; }

    public bool IsPluginAllowed(string pluginId) => _allowedPluginIds.Contains(pluginId);

    public bool AllowsDowngrade(string pluginId) =>
        _downgradeAllowedPluginIds is not null && _downgradeAllowedPluginIds.Contains(pluginId);
}

/// <summary>
/// Dependency view used for the "dependencies resolvable and acyclic" step. S2/S3 own the real
/// installed-version catalog; S1 only needs the query surface.
/// </summary>
public interface IDependencyCatalog
{
    bool TryGetInstalledVersion(string pluginId, out string version);

    IReadOnlyList<HIS.Portal.SDK.Manifest.PluginDependency> GetDependencies(string pluginId);
}

/// <summary>Catalog for a host with no installed plugins.</summary>
public sealed class EmptyDependencyCatalog : IDependencyCatalog
{
    public static EmptyDependencyCatalog Instance { get; } = new();

    public bool TryGetInstalledVersion(string pluginId, out string version)
    {
        version = string.Empty;
        return false;
    }

    public IReadOnlyList<HIS.Portal.SDK.Manifest.PluginDependency> GetDependencies(string pluginId) =>
        Array.Empty<HIS.Portal.SDK.Manifest.PluginDependency>();
}
