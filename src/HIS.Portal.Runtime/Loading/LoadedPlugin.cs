using System.Reflection;
using HIS.Portal.SDK.Manifest;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Plugins;

namespace HIS.Portal.Runtime.Loading;

/// <summary>
/// A plugin instance that has been created but not yet initialized. It owns exactly one collectible
/// load context and keeps no file handle: every assembly byte came from the verified material.
/// </summary>
public sealed class LoadedPlugin : IAsyncDisposable
{
    private int _disposed;

    internal LoadedPlugin(
        PluginLoadContext context,
        IPlugin instance,
        PluginManifest manifest,
        Assembly entryAssembly,
        Type entryType)
    {
        Context = context;
        Instance = instance;
        Manifest = manifest;
        EntryAssembly = entryAssembly;
        EntryType = entryType;
        ContextReference = new WeakReference(context);
        InstanceReference = new WeakReference(instance);
    }

    public PluginLoadContext Context { get; }

    public IPlugin Instance { get; }

    public PluginManifest Manifest { get; }

    public Assembly EntryAssembly { get; }

    public Type EntryType { get; }

    public string PluginId => Manifest.Id;

    public string Version => Manifest.Version;

    public WeakReference ContextReference { get; }

    public WeakReference InstanceReference { get; }

    public IPluginPageFactory CreatePageFactory() => Instance.CreatePageFactory();

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;

        Context.Unload();
        return ValueTask.CompletedTask;
    }
}
