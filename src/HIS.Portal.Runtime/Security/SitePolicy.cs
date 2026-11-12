using System.Globalization;
using System.Text.Json;

namespace HIS.Portal.Runtime.Security;

/// <summary>
/// Site policy (design section 6.3.2). Every collection is an explicit grant; nothing here defaults
/// to allow. A missing route requirement denies the route instead of inheriting a capability grant.
/// </summary>
public sealed record SitePolicy
{
    public required int SchemaVersion { get; init; }

    public required long Sequence { get; init; }

    public required DateTimeOffset GeneratedAt { get; init; }

    public DateTimeOffset? NextUpdate { get; init; }

    public required string PolicyId { get; init; }

    /// <summary>False means the document was never verified by a trusted source: deny everything.</summary>
    public bool Verified { get; init; }

    /// <summary>Explicit marker for the non-production neutral policy used by the S4 lab host.</summary>
    public bool NonProductionNeutral { get; init; }

    public IReadOnlyList<SiteInstallationRule> Installation { get; init; } = Array.Empty<SiteInstallationRule>();

    public bool AllowDowngrade { get; init; }

    public IReadOnlyList<SiteRouteRequirement> RouteRequirements { get; init; } = Array.Empty<SiteRouteRequirement>();

    public IReadOnlyDictionary<string, IReadOnlySet<string>> CapabilityGrants { get; init; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);

    /// <summary>Optional per-capability user permission requirements; absence means no added user rule.</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>> CapabilityPermissions { get; init; } =
        new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>>(StringComparer.Ordinal);

    public bool IsExpired(DateTimeOffset now) => NextUpdate is { } next && now >= next;

    public SiteInstallationRule? FindInstallationRule(string pluginId) =>
        Installation.FirstOrDefault(rule => string.Equals(rule.PluginId, pluginId, StringComparison.Ordinal));

    public SiteRouteRequirement? FindRouteRequirement(string pluginId, string routeId) =>
        RouteRequirements.FirstOrDefault(rule =>
            string.Equals(rule.PluginId, pluginId, StringComparison.Ordinal)
            && string.Equals(rule.RouteId, routeId, StringComparison.Ordinal));

    public IReadOnlySet<string> GrantsFor(string pluginId) =>
        CapabilityGrants.TryGetValue(pluginId, out var grants)
            ? grants
            : new HashSet<string>(StringComparer.Ordinal);

    public IReadOnlyList<string> PermissionRequirementsFor(string pluginId, string capability) =>
        CapabilityPermissions.TryGetValue(pluginId, out var capabilities)
        && capabilities.TryGetValue(capability, out var permissions)
            ? permissions
            : Array.Empty<string>();
}

public sealed record SiteInstallationRule(string PluginId, string VersionRange);

public sealed record SiteRouteRequirement(
    string PluginId,
    string RouteId,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<string>? JobTitles = null,
    string? ResourceScope = null);

public enum SitePolicyStatus
{
    Valid,
    Missing,
    Expired,
    SequenceRegression,
    Unverified,
    Invalid,
}

public sealed record SitePolicyEvaluation(SitePolicyStatus Status, SitePolicy? Policy, string? ReasonCode)
{
    public bool Valid => Status == SitePolicyStatus.Valid && Policy is not null && Policy.Verified;

    public static SitePolicyEvaluation Ok(SitePolicy policy) => new(SitePolicyStatus.Valid, policy, null);

    public static SitePolicyEvaluation Reject(SitePolicyStatus status, string reasonCode, SitePolicy? policy = null) =>
        new(status, policy, reasonCode);
}

/// <summary>
/// Site policy source port. Implementations must fail closed: a source that cannot prove it verified
/// the document returns <see cref="SitePolicyStatus.Unverified"/> and no policy.
/// </summary>
public interface ISitePolicySource
{
    ValueTask<SitePolicyEvaluation> LoadAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// File-backed production-shaped source. It requires an injected verifier; without one the policy is
/// unverified and every decision that depends on it is denied. It never treats a readable JSON file
/// as trusted on its own.
/// </summary>
public sealed class FileSitePolicySource : ISitePolicySource
{
    private readonly string _path;
    private readonly Func<byte[], bool>? _verifier;
    private readonly TimeProvider _time;
    private readonly long _minimumSequence;
    private long _highestSequence;

    public FileSitePolicySource(
        string path,
        Func<byte[], bool>? verifier,
        TimeProvider? time = null,
        long minimumSequence = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        _verifier = verifier;
        _time = time ?? TimeProvider.System;
        _minimumSequence = minimumSequence;
    }

    public ValueTask<SitePolicyEvaluation> LoadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(_path))
            return ValueTask.FromResult(SitePolicyEvaluation.Reject(SitePolicyStatus.Missing, S4ReasonCodes.PolicyMissing));

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(_path);
        }
        catch (IOException)
        {
            return ValueTask.FromResult(SitePolicyEvaluation.Reject(SitePolicyStatus.Invalid, S4ReasonCodes.PolicyInvalid));
        }

        if (_verifier is null || !_verifier(bytes))
            return ValueTask.FromResult(SitePolicyEvaluation.Reject(SitePolicyStatus.Unverified, S4ReasonCodes.PolicyInvalid));

        SitePolicy? policy;
        try
        {
            policy = SitePolicyJson.Parse(bytes);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return ValueTask.FromResult(SitePolicyEvaluation.Reject(SitePolicyStatus.Invalid, S4ReasonCodes.PolicyInvalid));
        }

        if (policy is null || policy.SchemaVersion != 1 || string.IsNullOrWhiteSpace(policy.PolicyId))
            return ValueTask.FromResult(SitePolicyEvaluation.Reject(SitePolicyStatus.Invalid, S4ReasonCodes.PolicyInvalid));

        if (policy.Sequence < _minimumSequence || policy.Sequence < _highestSequence)
            return ValueTask.FromResult(SitePolicyEvaluation.Reject(SitePolicyStatus.SequenceRegression, S4ReasonCodes.PolicySequenceRegression, policy));

        _highestSequence = policy.Sequence;
        if (policy.IsExpired(_time.GetUtcNow()))
            return ValueTask.FromResult(SitePolicyEvaluation.Reject(SitePolicyStatus.Expired, S4ReasonCodes.PolicyExpired, policy));

        return ValueTask.FromResult(SitePolicyEvaluation.Ok(policy with { Verified = true }));
    }
}

/// <summary>
/// Non-production neutral policy used by the S4 lab host and tests. It is explicitly labelled so the
/// composition can record that no production policy was applied; it is not a permissive fallback and
/// still denies anything the document does not grant.
/// </summary>
public sealed class NeutralSitePolicySource : ISitePolicySource
{
    private readonly SitePolicy _policy;

    public NeutralSitePolicySource(SitePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        _policy = policy with { Verified = true, NonProductionNeutral = true };
    }

    public ValueTask<SitePolicyEvaluation> LoadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(SitePolicyEvaluation.Ok(_policy));
    }

    /// <summary>The neutral S4 test policy. Every grant is explicit and test-only.</summary>
    public static SitePolicy CreateNeutral(
        IEnumerable<string> pluginIds,
        string policyId = "s4-neutral-policy",
        bool allowDowngrade = false)
    {
        var installations = pluginIds
            .Select(id => new SiteInstallationRule(id, "[0.0.0,999.0.0)"))
            .ToArray();
        return new SitePolicy
        {
            SchemaVersion = 1,
            Sequence = 1,
            GeneratedAt = DateTimeOffset.UnixEpoch,
            NextUpdate = null,
            PolicyId = policyId,
            Verified = true,
            NonProductionNeutral = true,
            Installation = installations,
            AllowDowngrade = allowDowngrade,
            RouteRequirements = Array.Empty<SiteRouteRequirement>(),
            CapabilityGrants = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal),
        };
    }
}

public static class SitePolicyJson
{
    public static SitePolicy? Parse(byte[] utf8Json)
    {
        using var document = JsonDocument.Parse(utf8Json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        var installations = new List<SiteInstallationRule>();
        if (root.TryGetProperty("installation", out var installation) && installation.ValueKind == JsonValueKind.Object
            && installation.TryGetProperty("allow", out var allow) && allow.ValueKind == JsonValueKind.Array)
        {
            foreach (var rule in allow.EnumerateArray())
            {
                var pluginId = rule.GetProperty("pluginId").GetString();
                var range = rule.GetProperty("versionRange").GetString();
                if (string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrWhiteSpace(range))
                    throw new FormatException("installation rule requires pluginId and versionRange");
                installations.Add(new SiteInstallationRule(pluginId, range));
            }
        }

        var routes = new List<SiteRouteRequirement>();
        if (root.TryGetProperty("routeRequirements", out var routeRequirements) && routeRequirements.ValueKind == JsonValueKind.Array)
        {
            foreach (var route in routeRequirements.EnumerateArray())
            {
                var pluginId = route.GetProperty("pluginId").GetString() ?? string.Empty;
                var routeId = route.GetProperty("routeId").GetString() ?? string.Empty;
                var permissions = ReadStrings(route, "permissions");
                var jobTitles = route.TryGetProperty("jobTitles", out _) ? ReadStrings(route, "jobTitles") : null;
                var scope = route.TryGetProperty("resourceScope", out var scopeElement) ? scopeElement.GetString() : null;
                routes.Add(new SiteRouteRequirement(pluginId, routeId, permissions, jobTitles, scope));
            }
        }

        var grants = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        var capabilityPermissions = new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>>(StringComparer.Ordinal);
        if (root.TryGetProperty("capabilities", out var capabilities) && capabilities.ValueKind == JsonValueKind.Object)
        {
            foreach (var plugin in capabilities.EnumerateObject())
            {
                if (plugin.Value.ValueKind != JsonValueKind.Array)
                    continue;
                grants[plugin.Name] = plugin.Value.EnumerateArray()
                    .Select(item => item.GetString())
                    .Where(item => !string.IsNullOrWhiteSpace(item))
                    .Select(item => item!)
                    .ToHashSet(StringComparer.Ordinal);
            }
        }

        if (root.TryGetProperty("capabilityPermissions", out var permissionsRoot) && permissionsRoot.ValueKind == JsonValueKind.Object)
        {
            foreach (var plugin in permissionsRoot.EnumerateObject())
            {
                var perCapability = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
                foreach (var capability in plugin.Value.EnumerateObject())
                    perCapability[capability.Name] = ReadStrings(plugin.Value, capability.Name);
                capabilityPermissions[plugin.Name] = perCapability;
            }
        }

        return new SitePolicy
        {
            SchemaVersion = root.TryGetProperty("schemaVersion", out var schema) ? schema.GetInt32() : 1,
            Sequence = root.TryGetProperty("sequence", out var sequence) ? sequence.GetInt64() : 0,
            GeneratedAt = root.TryGetProperty("generatedAt", out var generated) && generated.TryGetDateTimeOffset(out var generatedAt)
                ? generatedAt
                : DateTimeOffset.UnixEpoch,
            NextUpdate = root.TryGetProperty("nextUpdate", out var next) && next.ValueKind == JsonValueKind.String && next.TryGetDateTimeOffset(out var nextUpdate)
                ? nextUpdate
                : null,
            PolicyId = root.TryGetProperty("policyId", out var policyId) ? policyId.GetString() ?? string.Empty : string.Empty,
            Verified = false,
            Installation = installations,
            AllowDowngrade = root.TryGetProperty("installation", out var installationRoot)
                             && installationRoot.ValueKind == JsonValueKind.Object
                             && installationRoot.TryGetProperty("allowDowngrade", out var downgrade)
                             && downgrade.ValueKind == JsonValueKind.True,
            RouteRequirements = routes,
            CapabilityGrants = grants,
            CapabilityPermissions = capabilityPermissions,
        };
    }

    private static IReadOnlyList<string> ReadStrings(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var element) || element.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        return element.EnumerateArray()
            .Select(item => item.GetString())
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item!)
            .ToArray();
    }
}

/// <summary>Minimal inclusive/exclusive version range support for installation rules.</summary>
public static class VersionRange
{
    /// <summary>Supports <c>[a,b)</c>, <c>[a,b]</c>, <c>(a,b)</c>, <c>exact</c> and <c>*</c>.</summary>
    public static bool TrySatisfies(string? range, string version, out bool satisfies)
    {
        satisfies = false;
        if (string.IsNullOrWhiteSpace(version) || !Version.TryParse(version, out var parsed))
            return false;
        if (string.IsNullOrWhiteSpace(range))
            return false;
        if (range.Trim() == "*")
        {
            satisfies = true;
            return true;
        }

        var text = range.Trim();
        if (text.Length < 2 || (text[0] is not ('[' or '(')) || (text[^1] is not (']' or ')')))
        {
            if (!Version.TryParse(text, out var exact))
                return false;
            satisfies = exact == parsed;
            return true;
        }

        var body = text[1..^1];
        var separator = body.IndexOf(',');
        if (separator < 0)
            return false;
        var minText = body[..separator].Trim();
        var maxText = body[(separator + 1)..].Trim();
        if (!Version.TryParse(minText, out var min))
            return false;
        var minInclusive = text[0] == '[';
        var upperInclusive = text[^1] == ']';
        var aboveMin = minInclusive ? parsed >= min : parsed > min;
        if (!aboveMin)
            return false;
        if (string.IsNullOrWhiteSpace(maxText))
        {
            satisfies = true;
            return true;
        }

        if (!Version.TryParse(maxText, out var max))
            return false;
        var belowMax = upperInclusive ? parsed <= max : parsed < max;
        satisfies = belowMax;
        return true;
    }
}
