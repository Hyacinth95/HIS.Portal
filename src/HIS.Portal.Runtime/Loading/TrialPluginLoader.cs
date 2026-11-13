using System.Reflection;
using HIS.Portal.SDK.Manifest;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Packaging.Updates;
using HIS.Portal.SDK.Plugins;

namespace HIS.Portal.Runtime.Loading;

/// <summary>
/// One Trial A load attempt. A Trial is deliberately not an <see cref="IPlugin"/> instance and is
/// never registered in the formal slot map, the instance registry, the route gate or the page host.
/// </summary>
public sealed class LoadedTrialPlugin
{
    internal LoadedTrialPlugin(
        PluginLoadContext context,
        IPluginTrial instance,
        PluginManifest manifest,
        Assembly assembly,
        Type entryType,
        VerifiedLoadMaterial material,
        int alcId,
        string alcName)
    {
        Context = context;
        Instance = instance;
        Manifest = manifest;
        Assembly = assembly;
        EntryType = entryType;
        Material = material;
        AlcId = alcId;
        AlcName = alcName;
        ContextReference = new WeakReference(context);
        InstanceReference = new WeakReference(instance);
    }

    public PluginLoadContext Context { get; }

    public IPluginTrial Instance { get; }

    public PluginManifest Manifest { get; }

    public Assembly Assembly { get; }

    public Type EntryType { get; }

    public VerifiedLoadMaterial Material { get; }

    public int AlcId { get; }

    public string AlcName { get; }

    public WeakReference ContextReference { get; }

    public WeakReference InstanceReference { get; }
}

public sealed record TrialLoadAttempt(
    bool Loaded,
    string? ReasonCode,
    string Detail,
    LoadedTrialPlugin? Plugin)
{
    public static TrialLoadAttempt Success(LoadedTrialPlugin plugin) => new(true, null, string.Empty, plugin);

    public static TrialLoadAttempt Reject(string reasonCode, string detail) => new(false, reasonCode, detail, null);
}

/// <summary>
/// Loads the candidate entry type into its own collectible context and requires the Trial contract.
/// The ordinary <see cref="PluginLoader"/> path is not reused because it requires <see cref="IPlugin"/>
/// and would create a formal-shaped instance before T10.
/// </summary>
public static class TrialPluginLoader
{
    public static async ValueTask<TrialLoadAttempt> LoadAsync(
        VerifiedLoadMaterial material,
        string alcName,
        int alcId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(material);
        ArgumentException.ThrowIfNullOrWhiteSpace(alcName);

        var files = material.Files;
        if (files.Count == 0 || files.All(file => !string.Equals(file.RelativePath, "manifest.json", StringComparison.OrdinalIgnoreCase)))
            return TrialLoadAttempt.Reject(LoadMaterialReasonCodes.ManifestMismatch, "verified material carries no manifest.json");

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
                return TrialLoadAttempt.Reject(LoadMaterialReasonCodes.UnsupportedPayload, $"file '{relative}' is outside the supported managed layout");

            if (!isManagedLib)
                continue;

            var simple = Path.GetFileNameWithoutExtension(relative);
            if (PluginSharedAssemblyNames.IsShared(simple))
                return TrialLoadAttempt.Reject(LoadMaterialReasonCodes.SharedAssemblyOverride, $"package ships a private copy of shared assembly '{simple}'");
        }

        var manifestFiles = files
            .Where(file => string.Equals(file.RelativePath, "manifest.json", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (manifestFiles.Length != 1)
            return TrialLoadAttempt.Reject(LoadMaterialReasonCodes.ManifestMismatch, "exactly one manifest.json is required");

        var validation = ManifestValidator.Validate(material.ManifestJson, ManifestValidationOptions.Empty);
        if (!validation.IsValid || validation.Manifest is null)
            return TrialLoadAttempt.Reject(LoadMaterialReasonCodes.ManifestMismatch, $"manifest does not validate: {validation.Describe()}");

        var manifest = validation.Manifest;
        if (!string.Equals(manifest.Id, material.PluginId.Value, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(manifest.Version, material.Version, StringComparison.Ordinal))
        {
            return TrialLoadAttempt.Reject(LoadMaterialReasonCodes.PackageIdentityMismatch, "manifest identity does not match the verified material");
        }

        var expectedEntry = manifest.Entry.Assembly.Replace('\\', '/');
        if (!string.Equals(expectedEntry, material.Entry.RelativePath, StringComparison.OrdinalIgnoreCase))
            return TrialLoadAttempt.Reject(LoadMaterialReasonCodes.EntryMissing, "manifest entry is not the verified entry");

        var context = new PluginLoadContext(alcName, material);
        try
        {
            using var stream = material.Entry.OpenRead();
            var assembly = context.LoadFromStream(stream);
            var entrySimpleName = Path.GetFileNameWithoutExtension(expectedEntry);
            if (!string.Equals(assembly.GetName().Name, entrySimpleName, StringComparison.OrdinalIgnoreCase))
            {
                context.Unload();
                return TrialLoadAttempt.Reject(LoadMaterialReasonCodes.EntryMissing, "entry assembly identity mismatch");
            }

            var type = assembly.GetType(manifest.Entry.Type, throwOnError: false, ignoreCase: false);
            if (type is null)
            {
                context.Unload();
                return TrialLoadAttempt.Reject(LoadMaterialReasonCodes.EntryMissing, $"entry type '{manifest.Entry.Type}' was not found");
            }

            if (!typeof(IPluginTrial).IsAssignableFrom(type) || type.IsAbstract || type.IsInterface)
            {
                context.Unload();
                return TrialLoadAttempt.Reject(UpdateReasonCodes.TrialContractMissing, $"entry type '{manifest.Entry.Type}' does not implement IPluginTrial");
            }

            if (type.GetConstructor(Type.EmptyTypes) is null)
            {
                context.Unload();
                return TrialLoadAttempt.Reject(UpdateReasonCodes.TrialContractMissing, "entry type must have a public parameterless constructor");
            }

            var instance = (IPluginTrial)Activator.CreateInstance(type)!;
            await ValueTask.CompletedTask.ConfigureAwait(false);
            return TrialLoadAttempt.Success(new LoadedTrialPlugin(
                context,
                instance,
                manifest,
                assembly,
                type,
                material,
                alcId,
                alcName));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Unload();
            return TrialLoadAttempt.Reject(UpdateReasonCodes.TrialStartFailed, ex.GetBaseException().Message);
        }
    }
}
