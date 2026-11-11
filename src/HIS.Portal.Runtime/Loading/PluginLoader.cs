using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.SDK.Manifest;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Plugins;

namespace HIS.Portal.Runtime.Loading;

/// <summary>
/// Result of the "create an instance" step. A failure never returns a usable instance and never
/// leaves a load context loaded.
/// </summary>
public sealed record PluginLoadAttempt(
    bool Loaded,
    string? ReasonCode,
    string Detail,
    LoadedPlugin? Plugin)
{
    public static PluginLoadAttempt Success(LoadedPlugin plugin) => new(true, null, string.Empty, plugin);

    public static PluginLoadAttempt Reject(string reasonCode, string detail) => new(false, reasonCode, detail, null);
}

/// <summary>
/// Validates the verified material against the manifest, then creates the single plugin instance in
/// its own collectible context. It never reads a file: all bytes are already held by the material.
/// </summary>
public static class PluginLoader
{
    public static async ValueTask<PluginLoadAttempt> LoadAsync(
        VerifiedLoadMaterial material,
        string alcName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(material);
        ArgumentException.ThrowIfNullOrWhiteSpace(alcName);

        var files = material.Files;
        if (files.Count == 0 || files.All(file => !string.Equals(file.RelativePath, "manifest.json", StringComparison.OrdinalIgnoreCase)))
            return PluginLoadAttempt.Reject(LoadMaterialReasonCodes.ManifestMismatch, "verified material carries no manifest.json");

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = file.RelativePath.Replace('\\', '/');
            var isManifest = string.Equals(relative, "manifest.json", StringComparison.OrdinalIgnoreCase);
            var isNuspec = !relative.Contains('/')
                           && relative.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase);
            var isManagedLib = relative.StartsWith("lib/", StringComparison.OrdinalIgnoreCase)
                               && relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
            if (!isManifest && !isNuspec && !isManagedLib)
            {
                return PluginLoadAttempt.Reject(
                    LoadMaterialReasonCodes.UnsupportedPayload,
                    $"file '{relative}' is outside the supported managed layout (manifest.json + lib/**/*.dll)");
            }

            if (!isManagedLib)
                continue;

            var simple = Path.GetFileNameWithoutExtension(relative);
            if (PluginSharedAssemblies.IsShared(simple))
            {
                return PluginLoadAttempt.Reject(
                    LoadMaterialReasonCodes.SharedAssemblyOverride,
                    $"package ships a private copy of shared assembly '{simple}'");
            }
        }

        var manifestFiles = files
            .Where(file => string.Equals(file.RelativePath, "manifest.json", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (manifestFiles.Length != 1)
            return PluginLoadAttempt.Reject(LoadMaterialReasonCodes.ManifestMismatch, "exactly one manifest.json is required");

        var validation = ManifestValidator.Validate(material.ManifestJson, ManifestValidationOptions.Empty);
        if (!validation.IsValid || validation.Manifest is null)
            return PluginLoadAttempt.Reject(LoadMaterialReasonCodes.ManifestMismatch, $"manifest does not validate: {validation.Describe()}");

        var manifest = validation.Manifest;
        if (!string.Equals(manifest.Id, material.PluginId.Value, StringComparison.OrdinalIgnoreCase))
            return PluginLoadAttempt.Reject(LoadMaterialReasonCodes.PackageIdentityMismatch, $"manifest id '{manifest.Id}' != '{material.PluginId}'");
        if (!string.Equals(manifest.Version, material.Version, StringComparison.Ordinal))
            return PluginLoadAttempt.Reject(LoadMaterialReasonCodes.PackageIdentityMismatch, $"manifest version '{manifest.Version}' != '{material.Version}'");

        var expectedEntry = manifest.Entry.Assembly.Replace('\\', '/');
        if (!string.Equals(expectedEntry, material.Entry.RelativePath, StringComparison.OrdinalIgnoreCase))
        {
            return PluginLoadAttempt.Reject(
                LoadMaterialReasonCodes.EntryMissing,
                $"manifest entry '{expectedEntry}' is not the verified entry '{material.Entry.RelativePath}'");
        }

        if (!files.Any(file => string.Equals(file.RelativePath, expectedEntry, StringComparison.OrdinalIgnoreCase)))
            return PluginLoadAttempt.Reject(LoadMaterialReasonCodes.EntryMissing, $"entry assembly '{expectedEntry}' is not in the verified file set");

        var context = new PluginLoadContext(alcName, material);
        try
        {
            using var stream = material.Entry.OpenRead();
            var assembly = context.LoadFromStream(stream);

            var entrySimpleName = Path.GetFileNameWithoutExtension(expectedEntry);
            if (!string.Equals(assembly.GetName().Name, entrySimpleName, StringComparison.OrdinalIgnoreCase))
            {
                context.Unload();
                return PluginLoadAttempt.Reject(
                    LoadMaterialReasonCodes.EntryMissing,
                    $"entry assembly identity '{assembly.GetName().Name}' does not match '{entrySimpleName}'");
            }

            var type = assembly.GetType(manifest.Entry.Type, throwOnError: false, ignoreCase: false);
            if (type is null)
            {
                // GetType(throwOnError: false) hides a missing private dependency (the type cannot
                // be completed), so re-run with the exception visible and fail closed with it.
                try
                {
                    _ = assembly.GetType(manifest.Entry.Type, throwOnError: true, ignoreCase: false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    context.Unload();
                    return PluginLoadAttempt.Reject(
                        PluginRuntimeReasonCodes.LoadFailed,
                        $"entry type '{manifest.Entry.Type}' could not be loaded: {ex.GetBaseException().Message}");
                }

                context.Unload();
                return PluginLoadAttempt.Reject(
                    LoadMaterialReasonCodes.EntryMissing,
                    $"entry type '{manifest.Entry.Type}' was not found in '{entrySimpleName}'");
            }

            if (!typeof(IPlugin).IsAssignableFrom(type) || type.IsAbstract || type.IsInterface)
            {
                context.Unload();
                return PluginLoadAttempt.Reject(
                    LoadMaterialReasonCodes.EntryMissing,
                    $"entry type '{manifest.Entry.Type}' does not implement HIS.Portal.SDK.Plugins.IPlugin");
            }

            if (type.GetConstructor(Type.EmptyTypes) is null)
            {
                context.Unload();
                return PluginLoadAttempt.Reject(
                    LoadMaterialReasonCodes.EntryMissing,
                    $"entry type '{manifest.Entry.Type}' must have a public parameterless constructor");
            }

            var instance = (IPlugin)Activator.CreateInstance(type)!;
            var loaded = new LoadedPlugin(context, instance, manifest, assembly, type);
            await ValueTask.CompletedTask.ConfigureAwait(false);
            return PluginLoadAttempt.Success(loaded);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Unload();
            return PluginLoadAttempt.Reject(
                PluginRuntimeReasonCodes.LoadFailed,
                $"entry assembly could not be loaded: {ex.GetBaseException().Message}");
        }
    }
}


