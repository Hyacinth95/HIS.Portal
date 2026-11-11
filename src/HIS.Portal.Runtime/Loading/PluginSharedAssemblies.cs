using HIS.Portal.SDK.Packaging;

namespace HIS.Portal.Runtime.Loading;

/// <summary>
/// The framework/platform assemblies that must keep a single type identity in the default
/// <see cref="System.Runtime.Loader.AssemblyLoadContext"/>. A plugin that ships a private copy of any
/// of these names is rejected instead of silently loading a second copy. The name list is owned by
/// SDK.Packaging so host verification and the loader cannot drift.
/// </summary>
public static class PluginSharedAssemblies
{
    /// <summary>True when the assembly name is served exclusively by the default context.</summary>
    public static bool IsShared(string simpleName) => PluginSharedAssemblyNames.IsShared(simpleName);
}
