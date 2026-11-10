using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Avalonia;
using Avalonia.Controls;
using Plan1.A.Contracts;

namespace Plan1.A.Host;

/// <summary>
/// The shared set that must keep ONE type identity across host and plugins: the UI contract,
/// Avalonia, Avalonia's native/interop helpers, and the BCL. Everything else is private to the
/// plugin bundle.
/// </summary>
internal static class SharedAssemblyPolicy
{
    public static bool IsShared(string? simpleName)
    {
        if (string.IsNullOrEmpty(simpleName))
        {
            return true;
        }

        if (simpleName == "Plan1.A.Contracts")
        {
            return true;
        }

        if (simpleName.StartsWith("Avalonia", StringComparison.Ordinal)
            || simpleName.StartsWith("SkiaSharp", StringComparison.Ordinal)
            || simpleName.StartsWith("HarfBuzzSharp", StringComparison.Ordinal)
            || simpleName.StartsWith("MicroCom", StringComparison.Ordinal)
            || simpleName.StartsWith("Tmds.", StringComparison.Ordinal)
            || simpleName.StartsWith("System", StringComparison.Ordinal)
            || simpleName.StartsWith("Microsoft.", StringComparison.Ordinal)
            || simpleName.StartsWith("netstandard", StringComparison.Ordinal)
            || simpleName.StartsWith("mscorlib", StringComparison.Ordinal)
            || simpleName.StartsWith("WindowsBase", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }
}

/// <summary>
/// Collectible plugin load context. Shared assemblies resolve to the default context (by
/// returning null); plugin-private assemblies are resolved from the bundle's own directory,
/// preferring the AssemblyDependencyResolver and falling back to a direct directory probe so
/// a private dependency can never leak into the default context.
/// </summary>
internal sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;
    private readonly string _pluginDirectory;

    public PluginLoadContext(string name, string pluginPath)
        : base(name, isCollectible: true)
    {
        var fullPath = Path.GetFullPath(pluginPath);
        _pluginDirectory = Path.GetDirectoryName(fullPath) ?? ".";
        _resolver = new AssemblyDependencyResolver(fullPath);
    }

    public List<string> LoadLog { get; } = new();

    public Assembly LoadPluginAssembly(string pluginPath)
    {
        var fullPath = Path.GetFullPath(pluginPath);
        LoadLog.Add("<entry> LoadFromAssemblyPath " + fullPath);
        return LoadFromAssemblyPath(fullPath);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        var name = assemblyName.Name ?? "<null>";

        if (SharedAssemblyPolicy.IsShared(name))
        {
            LoadLog.Add(name + " -> shared: default context (Load returned null)");
            return null;
        }

        string? path = null;
        try
        {
            path = _resolver.ResolveAssemblyToPath(assemblyName);
        }
        catch (Exception exception)
        {
            LoadLog.Add(name + " -> resolver threw " + exception.GetType().Name);
        }

        if (path is null)
        {
            var candidate = Path.Combine(_pluginDirectory, name + ".dll");
            if (File.Exists(candidate))
            {
                path = candidate;
                LoadLog.Add(name + " -> bundle directory probe " + candidate);
            }
        }
        else
        {
            LoadLog.Add(name + " -> AssemblyDependencyResolver " + path);
        }

        if (path is null)
        {
            LoadLog.Add(name + " -> unresolved (Load returned null)");
            return null;
        }

        return LoadFromAssemblyPath(path);
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        LoadLog.Add(unmanagedDllName + " -> unmanaged libraries are not used by this spike bundle");
        return IntPtr.Zero;
    }
}

/// <summary>Host event bus used only to demonstrate a deliberate surviving reference.</summary>
internal sealed class HostEventBus
{
    private readonly object _gate = new();
    private readonly List<object> _subscribers = new();

    public static HostEventBus Instance { get; } = new();

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _subscribers.Count;
            }
        }
    }

    public void Hold(object subscriber)
    {
        lock (_gate)
        {
            _subscribers.Add(subscriber);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _subscribers.Clear();
        }
    }
}

/// <summary>Weak-only view of one unloaded context plus the observed unload behaviour.</summary>
internal sealed class UnloadObservation
{
    public required WeakReference Page { get; init; }

    public required WeakReference Assembly { get; init; }

    public required WeakReference Context { get; init; }

    public bool IsCollectible { get; init; }

    public string UnloadBehavior { get; init; } = "";

    public bool TabRemoved { get; init; }

    public bool VisualRootDetachedBeforeUnload { get; init; }

    public string[] Notes { get; init; } = Array.Empty<string>();

    public Dictionary<string, object?> ToEvidence(int gcRounds) => new()
    {
        ["pageWeakAlive"] = Page.IsAlive,
        ["assemblyWeakAlive"] = Assembly.IsAlive,
        ["contextWeakAlive"] = Context.IsAlive,
        ["isCollectible"] = IsCollectible,
        ["unloadBehavior"] = UnloadBehavior,
        ["tabRemovedBeforeUnload"] = TabRemoved,
        ["visualRootDetachedBeforeUnload"] = VisualRootDetachedBeforeUnload,
        ["gcRounds"] = gcRounds,
        ["notes"] = Notes,
    };
}

/// <summary>The two plugin bundles loaded simultaneously, each in its own collectible context.</summary>
internal sealed class PluginSession
{
    private readonly HostOptions _options;

    public PluginSession(HostOptions options) => _options = options;

    public PluginLoadContext AlphaContext { get; private set; } = null!;

    public PluginLoadContext BetaContext { get; private set; } = null!;

    public Assembly AlphaAssembly { get; private set; } = null!;

    public Assembly BetaAssembly { get; private set; } = null!;

    public IPluginPageFactory AlphaFactory { get; private set; } = null!;

    public IPluginPageFactory BetaFactory { get; private set; } = null!;

    public IPluginPage AlphaPage { get; private set; } = null!;

    public IPluginPage BetaPage { get; private set; } = null!;

    public Control AlphaView { get; private set; } = null!;

    public Control BetaView { get; private set; } = null!;

    public void Load()
    {
        (AlphaContext, AlphaAssembly, AlphaFactory, AlphaPage, AlphaView) =
            LoadOne("alpha", _options.AlphaBundle, "Plan1.Plugin.Alpha.dll");

        (BetaContext, BetaAssembly, BetaFactory, BetaPage, BetaView) =
            LoadOne("beta", _options.BetaBundle, "Plan1.Plugin.Beta.dll");
    }

    public async Task<(UnloadObservation Alpha, UnloadObservation Beta)> DetachAsync(
        TabControl tabs,
        Action<Control?> removeTabsContaining,
        CancellationToken cancellationToken)
    {
        var notes = new List<string>();

        removeTabsContaining(AlphaPage.View);
        removeTabsContaining(AlphaView);
        removeTabsContaining(BetaPage.View);
        removeTabsContaining(BetaView);
        notes.Add("all plugin tab items removed");

        await Task.Delay(25, cancellationToken).ConfigureAwait(true);

        var alphaDetached = AlphaPage.View.GetVisualRootCompat() is null;
        var betaDetached = BetaPage.View.GetVisualRootCompat() is null;
        notes.Add($"visual roots detached before unload: alpha={alphaDetached}, beta={betaDetached}");

        await AlphaPage.ReleaseAsync(cancellationToken).ConfigureAwait(true);
        await BetaPage.ReleaseAsync(cancellationToken).ConfigureAwait(true);
        notes.Add("plugin ReleaseAsync completed for alpha and beta");

        var alpha = Snapshot("alpha", AlphaPage, AlphaAssembly, AlphaContext, alphaDetached, notes);
        var beta = Snapshot("beta", BetaPage, BetaAssembly, BetaContext, betaDetached, notes);

        AlphaPage = null!;
        BetaPage = null!;
        AlphaFactory = null!;
        BetaFactory = null!;
        AlphaView = null!;
        BetaView = null!;
        AlphaAssembly = null!;
        BetaAssembly = null!;
        AlphaContext = null!;
        BetaContext = null!;

        return (alpha, beta);
    }

    public static (bool Success, string Behavior, string[] Notes) UnloadContext(string label, AssemblyLoadContext context)
    {
        var notes = new List<string>();
        if (!context.IsCollectible)
        {
            return (false, "skipped: context is not collectible", new[] { label + ": context is not collectible" });
        }

        try
        {
            context.Unload();
            notes.Add(label + ": Unload() returned void without throwing; collection stays deferred until GC runs with no surviving references");
            return (true, "Unload() returned void without throwing", notes.ToArray());
        }
        catch (Exception exception)
        {
            notes.Add(label + ": Unload() threw " + exception.GetType().FullName + ": " + exception.Message);
            return (false, "Unload() threw " + exception.GetType().Name, notes.ToArray());
        }
    }

    private static UnloadObservation Snapshot(
        string label,
        IPluginPage page,
        Assembly assembly,
        AssemblyLoadContext context,
        bool visualRootDetached,
        List<string> notes)
    {
        var collectible = context.IsCollectible;
        var pageWeak = new WeakReference(page);
        var assemblyWeak = new WeakReference(assembly);
        var contextWeak = new WeakReference(context);
        var unload = UnloadContext(label, context);
        var merged = notes.Concat(unload.Notes).ToArray();
        return new UnloadObservation
        {
            Page = pageWeak,
            Assembly = assemblyWeak,
            Context = contextWeak,
            IsCollectible = collectible,
            UnloadBehavior = unload.Behavior,
            TabRemoved = true,
            VisualRootDetachedBeforeUnload = visualRootDetached,
            Notes = merged,
        };
    }

    private static (PluginLoadContext Context, Assembly Assembly, IPluginPageFactory Factory, IPluginPage Page, Control View) LoadOne(
        string label,
        string bundle,
        string assemblyFile)
    {
        var path = Path.Combine(bundle, assemblyFile);
        var context = new PluginLoadContext("plugin-" + label + "-" + Guid.NewGuid().ToString("N")[..8], path);
        var assembly = context.LoadPluginAssembly(path);
        var factoryType = assembly.GetTypes().Single(
            t => typeof(IPluginPageFactory).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface);
        var factory = (IPluginPageFactory)Activator.CreateInstance(factoryType)!;
        var page = factory.CreatePage();
        var view = factory.CreateView();
        return (context, assembly, factory, page, view);
    }
}

/// <summary>Single-purpose collectible load used for the unload assertions and their counterexample.</summary>
internal sealed class UnloadProbe
{
    public PluginLoadContext Context { get; private set; } = null!;

    public Assembly Assembly { get; private set; } = null!;

    public IPluginPageFactory Factory { get; private set; } = null!;

    public IPluginPage Page { get; private set; } = null!;

    public Control View { get; private set; } = null!;

    public TabItem Tab { get; private set; } = null!;

    public IPageLease? CallbackLease { get; private set; }

    public int SignalCount { get; private set; }

    public static UnloadProbe Load(HostOptions options, TabControl tabs, string label)
    {
        var path = Path.Combine(options.AlphaBundle, "Plan1.Plugin.Alpha.dll");
        var probe = new UnloadProbe
        {
            Context = new PluginLoadContext("probe-" + label + "-" + Guid.NewGuid().ToString("N")[..8], path),
        };
        probe.Assembly = probe.Context.LoadPluginAssembly(path);
        var factoryType = probe.Assembly.GetTypes().Single(
            t => typeof(IPluginPageFactory).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface);
        probe.Factory = (IPluginPageFactory)Activator.CreateInstance(factoryType)!;
        probe.Page = probe.Factory.CreatePage();
        probe.View = probe.Factory.CreateView();
        probe.Tab = new TabItem { Header = "unload-probe-" + label, Content = probe.View };
        tabs.Items.Add(probe.Tab);
        tabs.SelectedIndex = tabs.Items.Count - 1;
        probe.CallbackLease = probe.Page.Leases.Acquire(
            PageLeaseKind.CallbackSubscription,
            "host:unload-probe",
            "host subscription kept alive until the unload probe releases it");
        probe.Page.PageSignal += probe.OnSignal;
        return probe;
    }

    /// <summary>
    /// Removes the tab, releases lease/plugin work, unloads the context and drops every strong
    /// reference this probe owned. Returns weak references only.
    /// </summary>
    public async Task<UnloadObservation> DetachAsync(
        TabControl tabs,
        Action<Control?> removeTabsContaining,
        CancellationToken cancellationToken)
    {
        var notes = new List<string>();
        Page.PageSignal -= OnSignal;
        notes.Add("host event handler detached from plugin PageSignal");

        CallbackLease?.Release();
        CallbackLease = null;
        notes.Add("host callback lease released");

        var tabPresent = tabs.Items.Contains(Tab);
        removeTabsContaining(View);
        tabs.Items.Remove(Tab);
        notes.Add("probe tab removed from TabControl: presentBefore=" + tabPresent);

        await Task.Delay(25, cancellationToken).ConfigureAwait(true);
        var detached = View.GetVisualRootCompat() is null;
        notes.Add("probe visual root detached before unload: " + detached);

        await Page.ReleaseAsync(cancellationToken).ConfigureAwait(true);
        notes.Add("plugin ReleaseAsync completed");

        var collectible = Context.IsCollectible;
        var pageWeak = new WeakReference(Page);
        var assemblyWeak = new WeakReference(Assembly);
        var contextWeak = new WeakReference(Context);
        var unload = PluginSession.UnloadContext("probe", Context);
        notes.AddRange(unload.Notes);
        notes.Add("probe strong references dropped after Unload()");

        Context = null!;
        Assembly = null!;
        Factory = null!;
        Page = null!;
        View = null!;
        Tab = null!;

        return new UnloadObservation
        {
            Page = pageWeak,
            Assembly = assemblyWeak,
            Context = contextWeak,
            IsCollectible = collectible,
            UnloadBehavior = unload.Behavior,
            TabRemoved = tabPresent,
            VisualRootDetachedBeforeUnload = detached,
            Notes = notes.ToArray(),
        };
    }

    private void OnSignal(object? sender, PageSignalEventArgs args) => SignalCount++;
}

internal static class Gc
{
    /// <summary>Runs forced blocking collections until the condition holds or the rounds run out.</summary>
    public static int CollectUntil(Func<bool> condition, int maxRounds)
    {
        for (var round = 1; round <= maxRounds; round++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            if (condition())
            {
                return round;
            }

            Thread.Sleep(10);
        }

        return maxRounds;
    }
}

internal static class Win32
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);
}

/// <summary>
/// Avalonia 12 removed the public GetVisualRoot() helper and made Visual.VisualRoot protected;
/// the supported public equivalent is TopLevel.GetTopLevel(visual), which returns the containing
/// TopLevel (for this spike: the Window) or null when the control is detached.
/// </summary>
internal static class VisualTreeCompat
{
    public static TopLevel? GetVisualRootCompat(this Visual visual) => TopLevel.GetTopLevel(visual);
}
