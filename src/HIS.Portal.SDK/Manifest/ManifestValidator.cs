namespace HIS.Portal.SDK.Manifest;

/// <summary>
/// Manifest validation (implementation design section 6.1.1 / task P2-022).
/// Every rule is a rejection: unknown fields, unsafe paths, invalid versions, duplicate ids,
/// bad routes and dependency cycles are never repaired or ignored.
/// </summary>
public static class ManifestValidator
{
    public const int MaxDisplayNameLength = 128;

    public const int MaxRoutes = 64;

    public const int MaxCapabilities = 64;

    public const int MaxDependencies = 64;

    /// <summary>Validates raw manifest JSON (parse problems become <see cref="ManifestIssue"/>s).</summary>
    public static ManifestValidationResult Validate(string json, ManifestValidationOptions? options = null)
    {
        var parsed = ManifestJson.Parse(json);
        return Complete(parsed, options);
    }

    /// <summary>Validates raw manifest bytes exactly as they appear inside a package.</summary>
    public static ManifestValidationResult Validate(ReadOnlySpan<byte> utf8, ManifestValidationOptions? options = null)
    {
        var parsed = ManifestJson.Parse(utf8);
        return Complete(parsed, options);
    }

    /// <summary>Validates an already parsed model (used after a package reader produced the model).</summary>
    public static ManifestValidationResult Validate(PluginManifest manifest, ManifestValidationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var issues = ValidateModel(manifest, options ?? ManifestValidationOptions.Empty);
        return new ManifestValidationResult(issues.Count == 0, manifest, issues, manifest.DiagnosticExtensionFields);
    }

    private static ManifestValidationResult Complete(ManifestParseResult parsed, ManifestValidationOptions? options)
    {
        if (parsed.Manifest is null || parsed.Issues.Count > 0)
        {
            return new ManifestValidationResult(false, parsed.Manifest, parsed.Issues, parsed.Diagnostics);
        }

        var issues = ValidateModel(parsed.Manifest, options ?? ManifestValidationOptions.Empty);
        return new ManifestValidationResult(issues.Count == 0, parsed.Manifest, issues, parsed.Diagnostics);
    }

    private static List<ManifestIssue> ValidateModel(PluginManifest manifest, ManifestValidationOptions options)
    {
        var issues = new List<ManifestIssue>();

        if (manifest.SchemaVersion != PluginManifest.CurrentSchemaVersion)
        {
            issues.Add(new ManifestIssue(
                ManifestIssueCode.UnsupportedSchemaVersion,
                "$.schemaVersion",
                $"schemaVersion must be {PluginManifest.CurrentSchemaVersion}"));
        }

        if (!ManifestSyntax.TryValidatePluginId(manifest.Id, out var idReason))
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.InvalidIdentifier, "$.id", idReason));
        }

        if (!PortalVersion.TryParse(manifest.Version, out _))
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.InvalidVersion, "$.version", "version is not a dotted numeric version"));
        }

        ValidateDisplayName(manifest.DisplayName, issues);
        ValidateEntry(manifest.Entry, issues);
        ValidateSdk(manifest.Sdk, issues);
        ValidateRuntime(manifest.Runtime, issues);
        ValidateRoutes(manifest.Routes, issues);
        ValidateCapabilities(manifest.Capabilities, issues);
        ValidateDependencies(manifest, options, issues);

        return issues;
    }

    private static void ValidateDisplayName(string? displayName, List<ManifestIssue> issues)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.MissingField, "$.displayName", "displayName must not be empty"));
            return;
        }

        if (displayName.Length > MaxDisplayNameLength)
        {
            issues.Add(new ManifestIssue(
                ManifestIssueCode.InvalidValue,
                "$.displayName",
                $"displayName must not exceed {MaxDisplayNameLength} characters"));
        }

        if (displayName.Any(char.IsControl))
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.InvalidValue, "$.displayName", "displayName must not contain control characters"));
        }
    }

    private static void ValidateEntry(PluginEntryPoint entry, List<ManifestIssue> issues)
    {
        if (entry is null)
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.MissingField, "$.entry", "entry is required"));
            return;
        }

        if (!ManifestSyntax.IsSafeRelativePackagePath(entry.Assembly, out var pathReason))
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.InvalidPath, "$.entry.assembly", pathReason));
        }
        else
        {
            if (!entry.Assembly.StartsWith("lib/", StringComparison.Ordinal))
            {
                issues.Add(new ManifestIssue(ManifestIssueCode.InvalidPath, "$.entry.assembly", "entry assembly must be under lib/"));
            }

            if (!entry.Assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new ManifestIssue(ManifestIssueCode.InvalidPath, "$.entry.assembly", "entry assembly must be a .dll"));
            }

            if (ManifestSyntax.IsForbiddenSharedAssembly(entry.Assembly))
            {
                issues.Add(new ManifestIssue(
                    ManifestIssueCode.SharedAssemblyForbidden,
                    "$.entry.assembly",
                    "entry assembly is a host-shared assembly and must not ship in a plugin package"));
            }
        }

        if (!ManifestSyntax.TryValidateTypeName(entry.Type, out var typeReason))
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.InvalidIdentifier, "$.entry.type", typeReason));
        }
    }

    private static void ValidateSdk(SdkRange sdk, List<ManifestIssue> issues)
    {
        if (sdk is null)
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.MissingField, "$.sdk", "sdk is required"));
            return;
        }

        var apiOk = PortalVersion.TryParse(sdk.ApiVersion, out _);
        if (!apiOk)
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.InvalidVersion, "$.sdk.apiVersion", "apiVersion is not a dotted numeric version"));
        }

        var minOk = PortalVersion.TryParse(sdk.MinHostVersion, out var min);
        if (!minOk)
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.InvalidVersion, "$.sdk.minHostVersion", "minHostVersion is not a dotted numeric version"));
        }

        var maxOk = PortalVersion.TryParse(sdk.MaxHostVersion, out var max);
        if (!maxOk)
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.InvalidVersion, "$.sdk.maxHostVersion", "maxHostVersion is not a dotted numeric version"));
        }

        if (minOk && maxOk && min > max)
        {
            issues.Add(new ManifestIssue(
                ManifestIssueCode.InvalidValue,
                "$.sdk.maxHostVersion",
                "maxHostVersion must not be lower than minHostVersion"));
        }
    }

    private static void ValidateRuntime(RuntimeTarget runtime, List<ManifestIssue> issues)
    {
        if (runtime is null)
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.MissingField, "$.runtime", "runtime is required"));
            return;
        }

        if (!ManifestSyntax.TryValidateFramework(runtime.Framework, out var frameworkReason))
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.InvalidValue, "$.runtime.framework", frameworkReason));
        }

        if (!ManifestSyntax.TryValidateRid(runtime.Rid, out var ridReason))
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.InvalidValue, "$.runtime.rid", ridReason));
        }
    }

    private static void ValidateRoutes(IReadOnlyList<RouteManifest> routes, List<ManifestIssue> issues)
    {
        if (routes is null)
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.MissingField, "$.routes", "routes is required"));
            return;
        }

        if (routes.Count > MaxRoutes)
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.InvalidValue, "$.routes", $"routes must not exceed {MaxRoutes} entries"));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < routes.Count; index++)
        {
            var path = $"$.routes[{index}]";
            var route = routes[index];
            if (route is null)
            {
                issues.Add(new ManifestIssue(ManifestIssueCode.InvalidValue, path, "route must not be null"));
                continue;
            }

            if (!ManifestSyntax.TryValidateRouteId(route.Id, out var routeReason))
            {
                issues.Add(new ManifestIssue(ManifestIssueCode.InvalidIdentifier, $"{path}.id", routeReason));
            }
            else if (!seen.Add(route.Id))
            {
                issues.Add(new ManifestIssue(ManifestIssueCode.DuplicateRoute, $"{path}.id", "route id must be unique within the plugin"));
            }

            if (string.IsNullOrWhiteSpace(route.Title))
            {
                issues.Add(new ManifestIssue(ManifestIssueCode.MissingField, $"{path}.title", "title must not be empty"));
            }
            else if (route.Title.Length > MaxDisplayNameLength || route.Title.Any(char.IsControl))
            {
                issues.Add(new ManifestIssue(ManifestIssueCode.InvalidValue, $"{path}.title", "title is too long or contains control characters"));
            }

            if (!Enum.IsDefined(route.Instance))
            {
                issues.Add(new ManifestIssue(ManifestIssueCode.InvalidValue, $"{path}.instance", "instance must be singleton or keyed"));
            }

            if (route.RequestedPermission is not null
                && !ManifestSyntax.TryValidatePermission(route.RequestedPermission, out var permissionReason))
            {
                issues.Add(new ManifestIssue(ManifestIssueCode.InvalidValue, $"{path}.requestedPermission", permissionReason));
            }
        }
    }

    private static void ValidateCapabilities(IReadOnlyList<string> capabilities, List<ManifestIssue> issues)
    {
        if (capabilities is null)
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.MissingField, "$.capabilities", "capabilities is required"));
            return;
        }

        if (capabilities.Count > MaxCapabilities)
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.InvalidValue, "$.capabilities", $"capabilities must not exceed {MaxCapabilities} entries"));
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < capabilities.Count; index++)
        {
            var path = $"$.capabilities[{index}]";
            var capability = capabilities[index];
            if (!ManifestSyntax.TryValidatePermission(capability, out var reason))
            {
                issues.Add(new ManifestIssue(ManifestIssueCode.InvalidValue, path, reason));
                continue;
            }

            if (!seen.Add(capability))
            {
                issues.Add(new ManifestIssue(ManifestIssueCode.DuplicateCapability, path, "capability must be unique"));
            }
        }
    }

    private static void ValidateDependencies(PluginManifest manifest, ManifestValidationOptions options, List<ManifestIssue> issues)
    {
        if (manifest.Dependencies is null)
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.MissingField, "$.dependencies", "dependencies is required"));
            return;
        }

        if (manifest.Dependencies.Count > MaxDependencies)
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.InvalidValue, "$.dependencies", $"dependencies must not exceed {MaxDependencies} entries"));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < manifest.Dependencies.Count; index++)
        {
            var path = $"$.dependencies[{index}]";
            var dependency = manifest.Dependencies[index];
            if (dependency is null)
            {
                issues.Add(new ManifestIssue(ManifestIssueCode.InvalidValue, path, "dependency must not be null"));
                continue;
            }

            if (!ManifestSyntax.TryValidatePluginId(dependency.Id, out var idReason))
            {
                issues.Add(new ManifestIssue(ManifestIssueCode.InvalidIdentifier, $"{path}.id", idReason));
                continue;
            }

            if (string.Equals(dependency.Id, manifest.Id, StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new ManifestIssue(ManifestIssueCode.SelfDependency, $"{path}.id", "a plugin must not depend on itself"));
                continue;
            }

            if (!seen.Add(dependency.Id))
            {
                issues.Add(new ManifestIssue(ManifestIssueCode.DuplicateDependency, $"{path}.id", "dependency ids must be unique"));
            }

            var minOk = true;
            PortalVersion min = default;
            if (dependency.MinVersion is not null)
            {
                minOk = PortalVersion.TryParse(dependency.MinVersion, out min);
                if (!minOk)
                {
                    issues.Add(new ManifestIssue(ManifestIssueCode.InvalidVersion, $"{path}.minVersion", "minVersion is not a dotted numeric version"));
                }
            }

            var maxOk = true;
            PortalVersion max = default;
            if (dependency.MaxVersion is not null)
            {
                maxOk = PortalVersion.TryParse(dependency.MaxVersion, out max);
                if (!maxOk)
                {
                    issues.Add(new ManifestIssue(ManifestIssueCode.InvalidVersion, $"{path}.maxVersion", "maxVersion is not a dotted numeric version"));
                }
            }

            if (minOk && maxOk && dependency.MinVersion is not null && dependency.MaxVersion is not null && min > max)
            {
                issues.Add(new ManifestIssue(ManifestIssueCode.InvalidValue, $"{path}.maxVersion", "maxVersion must not be lower than minVersion"));
            }

            if (options.AllowedDependencyIds is not null && !options.AllowedDependencyIds.Contains(dependency.Id))
            {
                issues.Add(new ManifestIssue(
                    ManifestIssueCode.DependencyNotAllowed,
                    $"{path}.id",
                    "dependency is not in the site allow list"));
            }
        }

        if (options.DependencyGraph is not null && HasCycle(manifest, options.DependencyGraph))
        {
            issues.Add(new ManifestIssue(ManifestIssueCode.DependencyCycle, "$.dependencies", "dependency graph contains a cycle"));
        }
    }

    private static bool HasCycle(
        PluginManifest manifest,
        IReadOnlyDictionary<string, IReadOnlyList<PluginDependency>> graph)
    {
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        return Visit(manifest.Id);

        bool Visit(string pluginId)
        {
            if (state.TryGetValue(pluginId, out var current))
            {
                return current == 1;
            }

            state[pluginId] = 1;
            var edges = string.Equals(pluginId, manifest.Id, StringComparison.OrdinalIgnoreCase)
                ? manifest.Dependencies
                : graph.TryGetValue(pluginId, out var found) ? found : Array.Empty<PluginDependency>();

            foreach (var edge in edges)
            {
                if (edge is not null && Visit(edge.Id))
                {
                    return true;
                }
            }

            state[pluginId] = 2;
            return false;
        }
    }
}

/// <summary>Optional inputs for the validator; the default (empty) validates the manifest alone.</summary>
public sealed record ManifestValidationOptions(
    IReadOnlyDictionary<string, IReadOnlyList<PluginDependency>>? DependencyGraph = null,
    IReadOnlyCollection<string>? AllowedDependencyIds = null)
{
    public static ManifestValidationOptions Empty { get; } = new();
}
