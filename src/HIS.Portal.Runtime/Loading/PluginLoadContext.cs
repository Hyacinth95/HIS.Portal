using System.Reflection;
using System.Runtime.Loader;
using HIS.Portal.SDK.Packaging;

namespace HIS.Portal.Runtime.Loading;

/// <summary>
/// One collectible load context per committed plugin version. Every managed dependency is loaded
/// from the bytes that the host verified; the path-based <see cref="AssemblyDependencyResolver"/> is
/// used only to propose a candidate, and a candidate is used only when it names a verified file.
/// Shared platform assemblies are never loaded here (they stay in the default context), and a
/// private dependency that is missing fails instead of falling back to a host copy.
/// </summary>
public sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly VerifiedLoadMaterial _material;
    private readonly string _entryPath;
    private readonly string _versionDirectory;
    private readonly AssemblyDependencyResolver _resolver;
    private readonly Dictionary<string, VerifiedLoadFile> _filesBySimpleName;
    private readonly Dictionary<string, string> _relativeByFullPath;
    private readonly List<string> _loadedAssemblies = [];

    public PluginLoadContext(string name, VerifiedLoadMaterial material)
        : base(name, isCollectible: true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _material = material ?? throw new ArgumentNullException(nameof(material));
        _versionDirectory = Path.GetFullPath(material.VersionDirectory);
        _entryPath = Path.GetFullPath(Path.Combine(_versionDirectory, material.Entry.RelativePath));
        _resolver = new AssemblyDependencyResolver(_entryPath);

        _filesBySimpleName = new Dictionary<string, VerifiedLoadFile>(StringComparer.OrdinalIgnoreCase);
        _relativeByFullPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in material.Files)
        {
            if (!file.RelativePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                continue;

            var simple = Path.GetFileNameWithoutExtension(file.RelativePath);
            _filesBySimpleName.TryAdd(simple, file);
            var full = Path.GetFullPath(Path.Combine(_versionDirectory, file.RelativePath));
            _relativeByFullPath[full] = file.RelativePath;
        }
    }

    public VerifiedLoadMaterial Material => _material;

    /// <summary>Names actually resolved by this context; diagnostics only, never reused as input.</summary>
    public IReadOnlyList<string> LoadedAssemblies
    {
        get
        {
            lock (_loadedAssemblies)
                return _loadedAssemblies.ToArray();
        }
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        ArgumentNullException.ThrowIfNull(assemblyName);
        var simple = assemblyName.Name;
        if (string.IsNullOrWhiteSpace(simple))
            return null;

        // Framework, Avalonia and the shared SDK/UI contracts keep their single default identity.
        // The request is resolved against the trusted default context and its actual identity is
        // checked, so a name prefix alone never authorizes binding a different assembly/version.
        if (PluginSharedAssemblies.IsShared(simple))
        {
            var sharedAssembly = ResolveSharedAssembly(simple);
            if (sharedAssembly is null)
                return null;

            var sharedName = sharedAssembly.GetName();
            if (!string.Equals(sharedName.Name, simple, StringComparison.OrdinalIgnoreCase))
            {
                throw new FileLoadException(
                    $"Shared assembly identity mismatch: requested '{simple}', default context provides '{sharedName.Name}'.");
            }

            if (PluginSharedAssemblyNames.IsContractAssembly(simple)
                && assemblyName.Version is not null
                && sharedName.Version is not null
                && assemblyName.Version != sharedName.Version)
            {
                throw new FileLoadException(
                    $"Shared contract identity mismatch for '{simple}': requested version {assemblyName.Version}, host provides {sharedName.Version}.");
            }

            return null;
        }

        if (_filesBySimpleName.TryGetValue(simple, out var file))
        {
            Record(simple);
            return LoadVerified(file, simple);
        }

        // The resolver may only propose an identity; the bytes that get loaded must be the exact
        // verified bytes. A candidate inside the version directory that is not in the verified
        // inventory is treated as a missing dependency, never as a file to read from disk.
        var candidate = _resolver.ResolveAssemblyToPath(assemblyName);
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            var full = Path.GetFullPath(candidate);
            if (_relativeByFullPath.TryGetValue(full, out var relative)
                && _material.Files.FirstOrDefault(item =>
                    string.Equals(item.RelativePath, relative, StringComparison.OrdinalIgnoreCase)) is { } verified)
            {
                Record(simple);
                return LoadVerified(verified, simple);
            }
        }

        // No fallback to the host directory: a missing private dependency is a load failure.
        throw new FileNotFoundException(
            $"Assembly '{simple}' is not part of the verified package for '{_material.PluginId}/{_material.Version}'.",
            simple);
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        // S3 explicitly fails closed for plugin-native dependencies. Framework-native libraries
        // (Skia/Avalonia) belong to the default context and never reach this override.
        throw new DllNotFoundException(
            $"Plugin-native dependency '{unmanagedDllName}' is not supported by the S3 loader.");
    }

    private Assembly LoadVerified(VerifiedLoadFile file, string requestedSimpleName)
    {
        var assembly = LoadFromStream(file.OpenRead());
        var actual = assembly.GetName().Name;
        if (!string.Equals(actual, requestedSimpleName, StringComparison.OrdinalIgnoreCase))
        {
            throw new FileLoadException(
                $"Verified assembly identity mismatch: file '{file.RelativePath}' contains '{actual}', requested '{requestedSimpleName}'.");
        }

        return assembly;
    }

    private static Assembly? ResolveSharedAssembly(string simpleName)
    {
        var loaded = Default.Assemblies.FirstOrDefault(assembly =>
            string.Equals(assembly.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase));
        if (loaded is not null)
            return loaded;

        try
        {
            return Default.LoadFromAssemblyName(new AssemblyName(simpleName));
        }
        catch
        {
            return null;
        }
    }

    private void Record(string simple)
    {
        lock (_loadedAssemblies)
            _loadedAssemblies.Add(simple);
    }
}

