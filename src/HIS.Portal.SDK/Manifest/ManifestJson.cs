using System.Text;
using System.Text.Json;

namespace HIS.Portal.SDK.Manifest;

/// <summary>
/// Strict manifest reader. The manifest is read once into an explicit model so unknown fields,
/// duplicated properties and wrong JSON types are reported instead of silently ignored.
/// The reader never normalises values (no trimming, no defaulting beyond declared defaults).
/// </summary>
public static class ManifestJson
{
    /// <summary>Defensive bound: a manifest larger than this is rejected before semantic checks.</summary>
    public const int MaxManifestBytes = 64 * 1024;

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 16,
    };

    public static ManifestParseResult Parse(string json)
    {
        if (json is null)
        {
            return ManifestParseResult.Failed(ManifestIssueCode.JsonInvalid, "$", "manifest text is null");
        }

        if (Encoding.UTF8.GetByteCount(json) > MaxManifestBytes)
        {
            return ManifestParseResult.Failed(ManifestIssueCode.JsonInvalid, "$", "manifest is larger than 64 KB");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, DocumentOptions);
        }
        catch (JsonException ex)
        {
            return ManifestParseResult.Failed(ManifestIssueCode.JsonInvalid, "$", $"manifest is not valid JSON: {ex.Message}");
        }

        using (document)
        {
            return ParseRoot(document.RootElement);
        }
    }

    public static ManifestParseResult Parse(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length > MaxManifestBytes)
        {
            return ManifestParseResult.Failed(ManifestIssueCode.JsonInvalid, "$", "manifest is larger than 64 KB");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8.ToArray(), DocumentOptions);
        }
        catch (JsonException ex)
        {
            return ManifestParseResult.Failed(ManifestIssueCode.JsonInvalid, "$", $"manifest is not valid JSON: {ex.Message}");
        }

        using (document)
        {
            return ParseRoot(document.RootElement);
        }
    }

    private static ManifestParseResult ParseRoot(JsonElement root)
    {
        var context = new ParseContext();
        if (root.ValueKind != JsonValueKind.Object)
        {
            context.Add(ManifestIssueCode.JsonInvalid, "$", "manifest root must be a JSON object");
            return context.ToResult();
        }

        context.CheckDuplicateProperties(root, "$");
        context.CheckUnknownFields(
            root,
            "$",
            "schemaVersion",
            "id",
            "version",
            "displayName",
            "entry",
            "sdk",
            "runtime",
            "routes",
            "capabilities",
            "dependencies");

        var schemaVersion = context.ReadInt32(root, "schemaVersion", "$.schemaVersion", required: true);
        var id = context.ReadString(root, "id", "$.id", required: true);
        var version = context.ReadString(root, "version", "$.version", required: true);
        var displayName = context.ReadString(root, "displayName", "$.displayName", required: true);

        PluginEntryPoint? entry = null;
        if (context.TryGetObject(root, "entry", "$.entry", required: true, out var entryElement))
        {
            context.CheckDuplicateProperties(entryElement, "$.entry");
            context.CheckUnknownFields(entryElement, "$.entry", "assembly", "type");
            var assembly = context.ReadString(entryElement, "assembly", "$.entry.assembly", required: true);
            var type = context.ReadString(entryElement, "type", "$.entry.type", required: true);
            if (assembly is not null && type is not null)
            {
                entry = new PluginEntryPoint(assembly, type);
            }
        }

        SdkRange? sdk = null;
        if (context.TryGetObject(root, "sdk", "$.sdk", required: true, out var sdkElement))
        {
            context.CheckDuplicateProperties(sdkElement, "$.sdk");
            context.CheckUnknownFields(sdkElement, "$.sdk", "apiVersion", "minHostVersion", "maxHostVersion");
            var apiVersion = context.ReadString(sdkElement, "apiVersion", "$.sdk.apiVersion", required: true);
            var minHost = context.ReadString(sdkElement, "minHostVersion", "$.sdk.minHostVersion", required: true);
            var maxHost = context.ReadString(sdkElement, "maxHostVersion", "$.sdk.maxHostVersion", required: true);
            if (apiVersion is not null && minHost is not null && maxHost is not null)
            {
                sdk = new SdkRange(apiVersion, minHost, maxHost);
            }
        }

        RuntimeTarget? runtime = null;
        if (context.TryGetObject(root, "runtime", "$.runtime", required: true, out var runtimeElement))
        {
            context.CheckDuplicateProperties(runtimeElement, "$.runtime");
            context.CheckUnknownFields(runtimeElement, "$.runtime", "framework", "rid");
            var framework = context.ReadString(runtimeElement, "framework", "$.runtime.framework", required: true);
            var rid = context.ReadString(runtimeElement, "rid", "$.runtime.rid", required: true);
            if (framework is not null && rid is not null)
            {
                runtime = new RuntimeTarget(framework, rid);
            }
        }

        var routes = new List<RouteManifest>();
        if (context.TryGetArray(root, "routes", "$.routes", required: true, out var routesElement))
        {
            var index = 0;
            foreach (var routeElement in routesElement.EnumerateArray())
            {
                var path = $"$.routes[{index}]";
                index++;
                if (routeElement.ValueKind != JsonValueKind.Object)
                {
                    context.Add(ManifestIssueCode.InvalidValue, path, "route must be a JSON object");
                    continue;
                }

                context.CheckDuplicateProperties(routeElement, path);
                context.CheckUnknownFields(routeElement, path, "id", "title", "instance", "requestedPermission", "acceptsExternalOpen");
                var routeId = context.ReadString(routeElement, "id", $"{path}.id", required: true);
                var title = context.ReadString(routeElement, "title", $"{path}.title", required: true);
                var instanceText = context.ReadString(routeElement, "instance", $"{path}.instance", required: true);
                var permission = context.ReadString(routeElement, "requestedPermission", $"{path}.requestedPermission", required: false);
                var acceptsExternalOpen = false;
                if (routeElement.TryGetProperty("acceptsExternalOpen", out var externalOpenElement))
                {
                    if (externalOpenElement.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        acceptsExternalOpen = externalOpenElement.GetBoolean();
                    }
                    else
                    {
                        context.Add(ManifestIssueCode.InvalidValue, $"{path}.acceptsExternalOpen", "acceptsExternalOpen must be a boolean");
                    }
                }

                if (routeId is null || title is null || instanceText is null)
                {
                    continue;
                }

                RouteInstanceMode mode;
                if (instanceText.Equals("singleton", StringComparison.Ordinal))
                {
                    mode = RouteInstanceMode.Singleton;
                }
                else if (instanceText.Equals("keyed", StringComparison.Ordinal))
                {
                    mode = RouteInstanceMode.Keyed;
                }
                else
                {
                    context.Add(ManifestIssueCode.InvalidValue, $"{path}.instance", "instance must be 'singleton' or 'keyed'");
                    continue;
                }

                routes.Add(new RouteManifest(routeId, title, mode, permission, acceptsExternalOpen));
            }
        }

        var capabilities = new List<string>();
        if (context.TryGetArray(root, "capabilities", "$.capabilities", required: false, out var capabilitiesElement))
        {
            var index = 0;
            foreach (var capabilityElement in capabilitiesElement.EnumerateArray())
            {
                var path = $"$.capabilities[{index}]";
                index++;
                if (capabilityElement.ValueKind != JsonValueKind.String)
                {
                    context.Add(ManifestIssueCode.InvalidValue, path, "capability must be a string");
                    continue;
                }

                capabilities.Add(capabilityElement.GetString() ?? string.Empty);
            }
        }

        var dependencies = new List<PluginDependency>();
        if (context.TryGetArray(root, "dependencies", "$.dependencies", required: false, out var dependenciesElement))
        {
            var index = 0;
            foreach (var dependencyElement in dependenciesElement.EnumerateArray())
            {
                var path = $"$.dependencies[{index}]";
                index++;
                if (dependencyElement.ValueKind != JsonValueKind.Object)
                {
                    context.Add(ManifestIssueCode.InvalidValue, path, "dependency must be a JSON object");
                    continue;
                }

                context.CheckDuplicateProperties(dependencyElement, path);
                context.CheckUnknownFields(dependencyElement, path, "id", "minVersion", "maxVersion");
                var dependencyId = context.ReadString(dependencyElement, "id", $"{path}.id", required: true);
                var minVersion = context.ReadString(dependencyElement, "minVersion", $"{path}.minVersion", required: false);
                var maxVersion = context.ReadString(dependencyElement, "maxVersion", $"{path}.maxVersion", required: false);
                if (dependencyId is null)
                {
                    continue;
                }

                dependencies.Add(new PluginDependency(dependencyId, minVersion, maxVersion));
            }
        }

        if (context.Issues.Count > 0)
        {
            return context.ToResult();
        }

        var manifest = new PluginManifest
        {
            SchemaVersion = schemaVersion,
            Id = id!,
            Version = version!,
            DisplayName = displayName!,
            Entry = entry!,
            Sdk = sdk!,
            Runtime = runtime!,
            // ReadOnlyCollection: callers can read but cannot cast the model back to a mutable
            // List/array. The verified-package handoff relies on this (S1 R1 contract fix).
            Routes = Array.AsReadOnly(routes.ToArray()),
            Capabilities = Array.AsReadOnly(capabilities.ToArray()),
            Dependencies = Array.AsReadOnly(dependencies.ToArray()),
            DiagnosticExtensionFields = Array.AsReadOnly(context.Diagnostics.ToArray()),
        };

        return new ManifestParseResult(manifest, Array.Empty<ManifestIssue>(), context.Diagnostics);
    }

    private sealed class ParseContext
    {
        public List<ManifestIssue> Issues { get; } = [];

        public List<string> Diagnostics { get; } = [];

        public void Add(ManifestIssueCode code, string path, string message) =>
            Issues.Add(new ManifestIssue(code, path, message));

        /// <summary>Reports unknown fields; <c>x-</c> prefixed ones are diagnostic only.</summary>
        public void CheckUnknownFields(JsonElement element, string path, params string[] known)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (known.Contains(property.Name, StringComparer.Ordinal))
                {
                    continue;
                }

                if (property.Name.StartsWith("x-", StringComparison.Ordinal))
                {
                    Diagnostics.Add($"{path}.{property.Name}");
                    continue;
                }

                Add(ManifestIssueCode.UnknownField, $"{path}.{property.Name}", "unknown manifest field");
            }
        }

        public void CheckDuplicateProperties(JsonElement element, string path)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                {
                    Add(ManifestIssueCode.JsonInvalid, $"{path}.{property.Name}", "duplicate JSON property");
                }
            }
        }

        public string? ReadString(JsonElement element, string name, string path, bool required)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                if (required)
                {
                    Add(ManifestIssueCode.MissingField, path, $"{name} is required");
                }

                return null;
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                Add(ManifestIssueCode.InvalidValue, path, $"{name} must be a string");
                return null;
            }

            return value.GetString();
        }

        public int ReadInt32(JsonElement element, string name, string path, bool required)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                if (required)
                {
                    Add(ManifestIssueCode.MissingField, path, $"{name} is required");
                }

                return 0;
            }

            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var parsed))
            {
                Add(ManifestIssueCode.InvalidValue, path, $"{name} must be a 32-bit integer");
                return 0;
            }

            return parsed;
        }

        public bool TryGetObject(JsonElement element, string name, string path, bool required, out JsonElement value)
        {
            if (!element.TryGetProperty(name, out value))
            {
                if (required)
                {
                    Add(ManifestIssueCode.MissingField, path, $"{name} is required");
                }

                return false;
            }

            if (value.ValueKind != JsonValueKind.Object)
            {
                Add(ManifestIssueCode.InvalidValue, path, $"{name} must be an object");
                return false;
            }

            return true;
        }

        public bool TryGetArray(JsonElement element, string name, string path, bool required, out JsonElement value)
        {
            if (!element.TryGetProperty(name, out value))
            {
                if (required)
                {
                    Add(ManifestIssueCode.MissingField, path, $"{name} is required");
                }

                return false;
            }

            if (value.ValueKind != JsonValueKind.Array)
            {
                Add(ManifestIssueCode.InvalidValue, path, $"{name} must be an array");
                return false;
            }

            return true;
        }

        public ManifestParseResult ToResult() =>
            new(null, Issues, Diagnostics);
    }
}

/// <summary>Raw result of reading a manifest: either a complete model or parse problems.</summary>
public sealed record ManifestParseResult(
    PluginManifest? Manifest,
    IReadOnlyList<ManifestIssue> Issues,
    IReadOnlyList<string> Diagnostics)
{
    public static ManifestParseResult Failed(ManifestIssueCode code, string path, string message) =>
        new(null, [new ManifestIssue(code, path, message)], Array.Empty<string>());
}
