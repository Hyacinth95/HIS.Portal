using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Plan1.A.Contracts;

namespace Plan1.A.Host;

/// <summary>
/// The whole PLAN-1-A scenario, executed on the real Avalonia UI thread after the desktop
/// window is shown. Each check records concrete observed values, never inferred ones.
/// </summary>
internal sealed class RunContext
{
    private readonly Window _window;
    private readonly TabControl _tabs;
    private readonly HostOptions _options;
    private readonly PageCoordinator _coordinator = new();
    private readonly ActivationPolicy _activation;
    private readonly Dictionary<string, CheckRecord> _records = new(StringComparer.Ordinal);
    private readonly string _runId = "A-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
    private PluginSession? _session;
    private EventHandler<PageSignalEventArgs>? _hostSignalHandler;
    private int _eventSignalCount;
    private bool _desktopAvailable;

    public RunContext(Window window, TabControl tabs, HostOptions options)
    {
        _window = window;
        _tabs = tabs;
        _options = options;
        _activation = new ActivationPolicy(_coordinator, tabs);
    }

    public async Task<int> ExecuteAsync()
    {
        Console.WriteLine("[A] run id " + _runId);
        Console.WriteLine("[A] host process " + Environment.ProcessId + ", session " + Process.GetCurrentProcess().SessionId);

        await RunCheckAsync(
            "DESKTOP-HOST",
            "Real Avalonia desktop window (Win32 HWND) containing a TabControl",
            CheckDesktopAsync);

        await RunCheckAsync(
            "TYPE-IDENTITY-DEFAULT",
            "Default ALC: shared contract identity and the single-version private dependency limitation",
            CheckDefaultTypeIdentityAsync);

        await RunCheckAsync(
            "TWO-PLUGIN-VERSIONS",
            "Alpha (dep 1.0.0.0) and Beta (dep 2.0.0.0) loaded simultaneously in separate collectible contexts",
            CheckTwoPluginVersionsAsync);

        await RunCheckAsync(
            "TAB-MOUNT-REMOVE",
            "Plugin controls mounted into and removed from the real TabControl visual tree",
            CheckTabMountRemoveAsync);

        // Execution order note: the lease scenario runs before the page-state scenario because the
        // plugin page owns a real background-task lease and a native-resource lease from creation.
        // Proving "dirty alone blocks" requires a lease-free page, and proving "leases block" uses
        // those genuine plugin-owned leases. The evidence array is still emitted in check-id order.
        await RunCheckAsync(
            "LEASES",
            "Background-task, callback-subscription and native-resource leases gate stop / close / switch",
            CheckLeasesAsync);

        await RunCheckAsync(
            "PAGE-STATE-AND-SAVE",
            "Lifecycle / visibility / edit-state separation, failed save, retry and user-cancel close",
            CheckPageStateAsync);

        await RunCheckAsync(
            "ENTRY-POINTS",
            "Menu, external activation and session restore all pass through one TryActivate policy",
            CheckEntryPointsAsync);

        await RunCheckAsync(
            "UNLOAD",
            "Collectible contexts unload after release; deliberate-reference counterexample",
            CheckUnloadAsync);

        var pass = _records.Values.Count(r => r.Status == "PASS");
        var fail = _records.Values.Count(r => r.Status == "FAIL");
        var blocked = _records.Values.Count(r => r.Status == "BLOCKED");
        var exitCode = fail > 0 ? 1 : blocked > 0 ? 2 : 0;

        var path = WriteEvidence(exitCode);
        Console.WriteLine($"[A] summary pass={pass} fail={fail} blocked={blocked} exit={exitCode}");
        Console.WriteLine("[A] evidence written to " + path);
        return exitCode;
    }

    // ------------------------------------------------------------------
    // 1. DESKTOP-HOST
    // ------------------------------------------------------------------
    private async Task CheckDesktopAsync(CheckScope scope)
    {
        await WaitUntilAsync(() => _tabs.GetVisualRootCompat() is not null, 40, 25);

        var handle = _window.TryGetPlatformHandle();
        var hwnd = handle?.Handle ?? IntPtr.Zero;
        var pid = (uint)Environment.ProcessId;
        var ownerPid = 0u;
        var rect = default(Win32.Rect);
        var hasRect = false;
        var win32Visible = false;

        if (hwnd != IntPtr.Zero)
        {
            Win32.GetWindowThreadProcessId(hwnd, out ownerPid);
            hasRect = Win32.GetWindowRect(hwnd, out rect);
            win32Visible = Win32.IsWindowVisible(hwnd);
        }

        var visualRoot = _tabs.GetVisualRootCompat();
        var platformImpl = _window.GetType()
            .GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(p => p.Name == "PlatformImpl" && p.GetIndexParameters().Length == 0)
            ?.GetValue(_window);
        var loadedAssemblies = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetName().Name ?? "<null>")
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        var headlessLoaded = loadedAssemblies.Any(n => n.Contains("Headless", StringComparison.OrdinalIgnoreCase));

        scope.Ev("sessionId", Process.GetCurrentProcess().SessionId);
        scope.Ev("processId", Environment.ProcessId);
        scope.Ev("userInteractive", Environment.UserInteractive);
        scope.Ev("windowTitle", _window.Title);
        scope.Ev("windowIsVisible", _window.IsVisible);
        scope.Ev("windowBounds", new Dictionary<string, object?>
        {
            ["width"] = _window.Bounds.Width,
            ["height"] = _window.Bounds.Height,
            ["x"] = _window.Bounds.X,
            ["y"] = _window.Bounds.Y,
        });
        scope.Ev("windowState", _window.WindowState.ToString());
        scope.Ev("hwnd", hwnd.ToInt64());
        scope.Ev("hwndHex", "0x" + hwnd.ToInt64().ToString("X"));
        scope.Ev("handleDescriptor", handle is null
            ? null
            : handle.GetType().GetProperty("HandleDescriptor")?.GetValue(handle) as string);
        scope.Ev("platformHandleType", handle?.GetType().FullName);
        scope.Ev("win32IsWindowVisible", win32Visible);
        scope.Ev("win32OwnerProcessId", ownerPid);
        scope.Ev("win32WindowRect", hasRect
            ? new Dictionary<string, object?> { ["left"] = rect.Left, ["top"] = rect.Top, ["right"] = rect.Right, ["bottom"] = rect.Bottom }
            : null);
        scope.Ev("platformImplType", platformImpl?.GetType().FullName);
        scope.Ev("platformImplAssembly", platformImpl?.GetType().Assembly.GetName().Name);
        scope.Ev("applicationLifetime", Application.Current?.ApplicationLifetime?.GetType().FullName);
        scope.Ev("tabControlType", _tabs.GetType().FullName);
        scope.Ev("tabControlVisualRootType", visualRoot?.GetType().FullName);
        scope.Ev("tabControlAttachedToWindow", ReferenceEquals(visualRoot, _window));
        scope.Ev("visualRootApiNote", "Avalonia 12 removed the public Visual.GetVisualRoot()/Code-only helper; the supported equivalent is TopLevel.GetTopLevel(visual), which returns the containing Window or null when detached. The check uses that API.");
        scope.Ev("tabControlItemCount", _tabs.Items.Count);
        scope.Ev("headlessAssemblyLoaded", headlessLoaded);
        scope.Ev("avaloniaWin32AssemblyLoaded", loadedAssemblies.Contains("Avalonia.Win32"));
        scope.Ev("desktopBackend", "Avalonia.Desktop UsePlatformDetect + StartWithClassicDesktopLifetime");
        scope.Ev("os", RuntimeInformation.OSDescription);
        scope.Ev("osArchitecture", RuntimeInformation.OSArchitecture.ToString());

        _desktopAvailable = _window.IsVisible
            && hwnd != IntPtr.Zero
            && win32Visible
            && ReferenceEquals(visualRoot, _window)
            && !headlessLoaded;

        if (hwnd == IntPtr.Zero || !_window.IsVisible || !win32Visible)
        {
            scope.Block(
                "Desktop window creation failed: no visible Win32 HWND was produced (hwnd=" + hwnd.ToInt64() +
                ", window.IsVisible=" + _window.IsVisible + ", IsWindowVisible=" + win32Visible + "). " +
                "Avalonia.Headless differs fundamentally: it renders to an offscreen surface with no HWND, " +
                "TryGetPlatformHandle returns a headless handle, IsWindowVisible is false, and visual-tree " +
                "attach/detach would not be desktop evidence. The ALC checks below still run.");
            return;
        }

        scope.Assert(hwnd != IntPtr.Zero, "window exposes a real platform handle", "hwnd=0");
        scope.Assert(win32Visible, "Win32 IsWindowVisible(hwnd) is true", win32Visible.ToString());
        scope.Assert(ownerPid == pid, "the HWND belongs to this process", "owner=" + ownerPid + ", pid=" + pid);
        scope.Assert(_window.IsVisible, "Avalonia reports the window visible");
        scope.Assert(ReferenceEquals(visualRoot, _window), "TabControl is attached to the window visual tree", visualRoot?.GetType().FullName);
        scope.Assert(!headlessLoaded, "no Avalonia.Headless assembly is loaded", string.Join(",", loadedAssemblies.Where(n => n.Contains("Headless", StringComparison.OrdinalIgnoreCase))));
        scope.Assert(loadedAssemblies.Contains("Avalonia.Win32"), "Avalonia.Win32 desktop backend is loaded");

        scope.PassDetail =
            "real Win32 window: sessionId=" + Process.GetCurrentProcess().SessionId +
            ", hwnd=0x" + hwnd.ToInt64().ToString("X") +
            ", IsWindowVisible=true, ownerPid=" + ownerPid +
            ", TabControl visual root is the Window";
    }

    // ------------------------------------------------------------------
    // 2. TYPE-IDENTITY-DEFAULT
    // ------------------------------------------------------------------
    private async Task CheckDefaultTypeIdentityAsync(CheckScope scope)
    {
        await Task.Yield();

        var alphaDll = Path.GetFullPath(_options.AlphaAssemblyFile);
        var depV1 = Path.GetFullPath(_options.DepV1File);
        var depV2 = Path.GetFullPath(_options.DepV2File);

        scope.Ev("alphaAssemblyPath", alphaDll);
        scope.Ev("depV1Path", depV1);
        scope.Ev("depV2Path", depV2);
        scope.Assert(File.Exists(alphaDll), "staged alpha plugin exists", alphaDll);
        scope.Assert(File.Exists(depV1), "staged private dependency v1 exists", depV1);
        scope.Assert(File.Exists(depV2), "staged private dependency v2 exists", depV2);

        var probeDirectory = Path.GetDirectoryName(alphaDll)!;
        Assembly? Resolver(AssemblyLoadContext context, AssemblyName name)
        {
            if (name.Name is null)
            {
                return null;
            }

            var candidate = Path.Combine(probeDirectory, name.Name + ".dll");
            return File.Exists(candidate) ? context.LoadFromAssemblyPath(candidate) : null;
        }

        Assembly? pluginAssembly = null;
        IPluginPageFactory? factory = null;
        Control? control = null;
        PrivateDependencyInfo? dependency = null;
        var contractInterfaceSameType = false;
        Exception? loadException = null;

        AssemblyLoadContext.Default.Resolving += Resolver;
        try
        {
            pluginAssembly = Assembly.LoadFrom(alphaDll);
            var factoryType = pluginAssembly.GetTypes().Single(
                t => typeof(IPluginPageFactory).IsAssignableFrom(t) && !t.IsAbstract && !t.IsInterface);
            factory = (IPluginPageFactory)Activator.CreateInstance(factoryType)!;
            var contractInterface = factory.GetType().GetInterfaces()
                .FirstOrDefault(i => i.FullName == typeof(IPluginPageFactory).FullName);
            contractInterfaceSameType = ReferenceEquals(contractInterface, typeof(IPluginPageFactory));
            control = factory.CreateView();
            dependency = factory.GetPrivateDependency();
        }
        catch (Exception exception)
        {
            loadException = exception;
        }
        finally
        {
            AssemblyLoadContext.Default.Resolving -= Resolver;
        }

        var pluginContext = pluginAssembly is null ? null : AssemblyLoadContext.GetLoadContext(pluginAssembly);
        scope.Ev("loadOutcome", loadException is null ? "loaded" : "exception");
        if (loadException is not null)
        {
            scope.Ev("loadException", loadException.ToString());
        }

        scope.Ev("pluginAssemblyFullName", pluginAssembly?.FullName);
        scope.Ev("pluginAssemblyLocation", pluginAssembly is null ? null : SafeLocation(pluginAssembly));
        scope.Ev("pluginAlcName", pluginContext?.Name ?? "<null>");
        scope.Ev("pluginAlcIsDefault", ReferenceEquals(pluginContext, AssemblyLoadContext.Default));
        scope.Ev("pluginTypeFullName", factory?.GetType().FullName);
        scope.Ev("contractInterfaceSameTypeObjectAsHost", contractInterfaceSameType);
        scope.Ev("hostContractAssembly", typeof(IPluginPageFactory).Assembly.FullName);
        scope.Ev("controlIsAvaloniaControl", control is Control);
        scope.Ev("controlRuntimeType", control?.GetType().FullName);
        scope.Ev("controlBaseType", control?.GetType().BaseType?.FullName);
        scope.Ev("controlBaseTypeAssembly", control?.GetType().BaseType?.Assembly.FullName);
        scope.Ev("controlDeclaringAssembly", control?.GetType().Assembly.FullName);
        scope.Ev("hostAvaloniaControlAssembly", typeof(Control).Assembly.FullName);
        scope.Ev("controlDeclaringAssemblyIsDefaultAlc", control is not null &&
            ReferenceEquals(AssemblyLoadContext.GetLoadContext(control.GetType().Assembly), AssemblyLoadContext.Default));
        scope.Ev("privateDependencyReportedByPlugin", dependency);
        scope.Ev("pluginPrivateDepVersion", dependency?.Version);

        scope.Assert(loadException is null, "Assembly.LoadFrom loaded the plugin into the default ALC", loadException?.GetType().Name);
        scope.Assert(ReferenceEquals(pluginContext, AssemblyLoadContext.Default), "plugin assembly loaded in the default ALC", pluginContext?.Name);
        scope.Assert(contractInterfaceSameType, "IPluginPageFactory is the very same Type object as the host's");
        scope.Assert(control is Control, "factory-created view is an Avalonia.Controls.Control", control?.GetType().FullName);
        scope.Assert(dependency is not null && dependency.Version == "1.0.0.0", "plugin reports its own v1 private dependency in Default", dependency?.FullName);

        // --- the default-ALC single-version limitation, isolated in try/catch ---
        Assembly? v1 = null;
        Assembly? v2 = null;
        Exception? v1Error = null;
        Exception? v2Error = null;
        try
        {
            v1 = Assembly.LoadFrom(depV1);
        }
        catch (Exception exception)
        {
            v1Error = exception;
        }

        try
        {
            v2 = Assembly.LoadFrom(depV2);
        }
        catch (Exception exception)
        {
            v2Error = exception;
        }

        var defaultDepAssemblies = AssemblyLoadContext.Default.Assemblies
            .Where(a => a.GetName().Name == "Plan1.PrivateDep")
            .ToArray();

        var v2Tag = v2?.GetType("Plan1.PrivateDep.DependencyInfo")?.GetField("Tag")?.GetRawConstantValue() as string;
        var v2RequestedVersionActuallyLoaded = v2?.GetName().Version?.ToString();

        scope.Ev("defaultPrivateDepAssemblies", defaultDepAssemblies.Select(a => a.FullName).ToArray());
        scope.Ev("defaultPrivateDepLocations", defaultDepAssemblies.Select(SafeLocation).ToArray());
        scope.Ev("v1RequestedPath", depV1);
        scope.Ev("v1LoadOutcome", v1Error is null ? "loaded" : "exception: " + v1Error.GetType().Name + ": " + v1Error.Message);
        scope.Ev("v1ResolvedFullName", v1?.FullName);
        scope.Ev("v1ResolvedLocation", v1 is null ? null : SafeLocation(v1));
        scope.Ev("v2RequestedPath", depV2);
        scope.Ev("v2RequestedAssemblyVersion", "2.0.0.0");
        scope.Ev("v2LoadOutcome", v2Error is null ? "loaded" : "exception: " + v2Error.GetType().Name + ": " + v2Error.Message);
        scope.Ev("v2ResolvedFullName", v2?.FullName);
        scope.Ev("v2ResolvedLocation", v2 is null ? null : SafeLocation(v2));
        scope.Ev("v2ResolvedAssemblyVersion", v2RequestedVersionActuallyLoaded);
        scope.Ev("v2ResolvedTypeTag", v2Tag);

        var collision = v2Error is not null
            || (v2 is not null && v2RequestedVersionActuallyLoaded != "2.0.0.0");

        scope.Ev("v2IdentityCollisionObserved", collision);
        scope.Ev(
            "collisionExplanation",
            collision
                ? "The default ALC unifies by simple name, so the v2 request resolved to the already-loaded v1 identity " +
                  "(or failed). One load context cannot host two versions of the same simple assembly name."
                : "Unexpected: the v2 request produced a distinct 2.0.0.0 identity inside the default ALC.");

        scope.Assert(
            collision,
            "default ALC cannot load Plan1.PrivateDep 2.0.0.0 alongside 1.0.0.0",
            "v2 resolved to " + (v2?.FullName ?? v2Error?.GetType().Name ?? "<null>"));

        scope.PassDetail = loadException is not null
            ? "default-ALC load failed (recorded); see evidence"
            : "shared contract Type identity is preserved in the default ALC; PrivateDep v2 request collapsed onto the " +
              "already-loaded v1 identity (" + (v2?.FullName ?? v2Error?.GetType().Name) + ")";
    }

    // ------------------------------------------------------------------
    // 3. TWO-PLUGIN-VERSIONS
    // ------------------------------------------------------------------
    private async Task CheckTwoPluginVersionsAsync(CheckScope scope)
    {
        await Task.Yield();

        _session = new PluginSession(_options);
        try
        {
            _session.Load();
        }
        catch (Exception exception)
        {
            scope.Ev("sessionLoadException", exception.ToString());
            scope.Fail("failed to load the two plugin bundles: " + exception.GetType().Name + ": " + exception.Message);
            return;
        }

        var alpha = DescribePlugin("alpha", _session.AlphaContext, _session.AlphaAssembly, _session.AlphaFactory, _session.AlphaView);
        var beta = DescribePlugin("beta", _session.BetaContext, _session.BetaAssembly, _session.BetaFactory, _session.BetaView);

        scope.Ev("alpha", alpha);
        scope.Ev("beta", beta);
        scope.Ev("alphaLoadLog", _session.AlphaContext.LoadLog.ToArray());
        scope.Ev("betaLoadLog", _session.BetaContext.LoadLog.ToArray());
        scope.Ev("alphaAlcName", _session.AlphaContext.Name);
        scope.Ev("betaAlcName", _session.BetaContext.Name);
        scope.Ev("contextsDistinct", !ReferenceEquals(_session.AlphaContext, _session.BetaContext));
        scope.Ev("alphaCollectible", _session.AlphaContext.IsCollectible);
        scope.Ev("betaCollectible", _session.BetaContext.IsCollectible);
        scope.Ev("alphaPrivateDepVersion", _session.AlphaFactory.GetPrivateDependency().Version);
        scope.Ev("betaPrivateDepVersion", _session.BetaFactory.GetPrivateDependency().Version);

        var alphaDep = _session.AlphaFactory.GetPrivateDependency();
        var betaDep = _session.BetaFactory.GetPrivateDependency();
        var allDepAssemblies = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => a.GetName().Name == "Plan1.PrivateDep")
            .ToArray();
        var alphaDepAssembly = allDepAssemblies.FirstOrDefault(a => SafeLocation(a) == alphaDep.Location);
        var betaDepAssembly = allDepAssemblies.FirstOrDefault(a => SafeLocation(a) == betaDep.Location);

        scope.Ev("privateDepAssembliesInProcess", allDepAssemblies.Select(a => new Dictionary<string, object?>
        {
            ["fullName"] = a.FullName,
            ["location"] = SafeLocation(a),
            ["alcName"] = AssemblyLoadContext.GetLoadContext(a)?.Name ?? "<null>",
        }).ToArray());
        scope.Ev("alphaDepAssemblyFound", alphaDepAssembly is not null);
        scope.Ev("betaDepAssemblyFound", betaDepAssembly is not null);
        scope.Ev("depAssembliesAreDistinctObjects", alphaDepAssembly is not null && betaDepAssembly is not null && !ReferenceEquals(alphaDepAssembly, betaDepAssembly));

        scope.Assert(alphaDep.Version == "1.0.0.0", "alpha resolved Plan1.PrivateDep 1.0.0.0", alphaDep.FullName);
        scope.Assert(betaDep.Version == "2.0.0.0", "beta resolved Plan1.PrivateDep 2.0.0.0", betaDep.FullName);
        scope.Assert(!string.Equals(alphaDep.LoadContextName, betaDep.LoadContextName, StringComparison.Ordinal),
            "the two private dependency copies live in different ALCs", alphaDep.LoadContextName + " / " + betaDep.LoadContextName);
        scope.Assert(alphaDepAssembly is not null && betaDepAssembly is not null && !ReferenceEquals(alphaDepAssembly, betaDepAssembly),
            "the two resolved dependency assemblies are distinct objects");
        scope.Assert(!ReferenceEquals(_session.AlphaContext, _session.BetaContext), "plugin contexts are distinct");
        scope.Assert(_session.AlphaContext.IsCollectible && _session.BetaContext.IsCollectible, "both plugin contexts are collectible");
        scope.Assert((bool)alpha["contractInterfaceSameTypeAsHost"]!, "alpha sees the host IPluginPageFactory Type");
        scope.Assert((bool)beta["contractInterfaceSameTypeAsHost"]!, "beta sees the host IPluginPageFactory Type");
        scope.Assert((bool)alpha["controlDeclaringAssemblyIsDefaultAlc"]!, "alpha control's Avalonia assembly lives in the default ALC");
        scope.Assert((bool)beta["controlDeclaringAssemblyIsDefaultAlc"]!, "beta control's Avalonia assembly lives in the default ALC");
        scope.Assert(_session.AlphaView is Control && _session.BetaView is Control, "both CreateView() results are Avalonia.Controls.Control");

        scope.PassDetail =
            "alpha=" + alphaDep.FullName + " @" + alphaDep.LoadContextName +
            "; beta=" + betaDep.FullName + " @" + betaDep.LoadContextName +
            "; Avalonia types shared from the default ALC";
    }

    // ------------------------------------------------------------------
    // 4. TAB-MOUNT-REMOVE
    // ------------------------------------------------------------------
    private async Task CheckTabMountRemoveAsync(CheckScope scope)
    {
        if (!_desktopAvailable)
        {
            scope.Block("No real desktop window; visual-tree mount/remove cannot be evidenced on a desktop.");
            return;
        }

        if (_session is null)
        {
            scope.Block("Plugin session was not loaded; tab mount/remove is not possible.");
            return;
        }

        var alphaView = _session.AlphaView;
        var betaView = _session.BetaView;
        var alphaTab = new TabItem { Header = "Alpha (dep 1.0.0.0)", Content = alphaView };
        var betaTab = new TabItem { Header = "Beta (dep 2.0.0.0)", Content = betaView };

        _tabs.Items.Add(alphaTab);
        _tabs.Items.Add(betaTab);
        scope.Ev("tabCountAfterAdd", _tabs.Items.Count);
        scope.Ev("alphaTabContentIsPluginControl", ReferenceEquals(alphaTab.Content, alphaView));
        scope.Ev("betaTabContentIsPluginControl", ReferenceEquals(betaTab.Content, betaView));

        _tabs.SelectedIndex = 0;
        var alphaAttached = await WaitUntilAsync(() => ReferenceEquals(alphaView.GetVisualRootCompat(), _window), 60, 20);
        scope.Ev("alphaMounted", DescribeMount(alphaView));

        _tabs.SelectedIndex = 1;
        var betaAttached = await WaitUntilAsync(() => ReferenceEquals(betaView.GetVisualRootCompat(), _window), 60, 20);
        scope.Ev("betaMounted", DescribeMount(betaView));
        scope.Ev("alphaRootWhileBetaSelected", DescribeRoot(alphaView));

        _tabs.SelectedIndex = 0;
        await WaitUntilAsync(() => ReferenceEquals(alphaView.GetVisualRootCompat(), _window), 60, 20);
        scope.Ev("alphaAttachedBeforeRemove", ReferenceEquals(alphaView.GetVisualRootCompat(), _window));
        _tabs.Items.Remove(alphaTab);
        var alphaDetached = await WaitUntilAsync(() => alphaView.GetVisualRootCompat() is null, 60, 20);
        scope.Ev("alphaAfterRemove", DescribeMount(alphaView));

        await WaitUntilAsync(() => ReferenceEquals(betaView.GetVisualRootCompat(), _window), 60, 20);
        scope.Ev("betaAttachedBeforeRemove", ReferenceEquals(betaView.GetVisualRootCompat(), _window));
        _tabs.Items.Remove(betaTab);
        var betaDetached = await WaitUntilAsync(() => betaView.GetVisualRootCompat() is null, 60, 20);
        scope.Ev("betaAfterRemove", DescribeMount(betaView));

        scope.Ev("tabCountAfterRemove", _tabs.Items.Count);
        scope.Ev("visualRootApiNote", "Avalonia 12 removed the public GetVisualRoot() helper (Visual.VisualRoot is now protected); TopLevel.GetTopLevel(control) is the supported equivalent and returned the Window while attached, null after detach.");
        scope.Ev("theme", "Avalonia.Themes.Fluent FluentTheme is required for TabControl to realize its selected content into the visual tree.");

        scope.Assert(alphaAttached, "alpha control attached with GetVisualRoot() == window", DescribeRoot(alphaView));
        scope.Assert(betaAttached, "beta control attached with GetVisualRoot() == window", DescribeRoot(betaView));
        scope.Assert(alphaDetached, "alpha control detached (GetVisualRoot() == null) after its tab was removed", DescribeRoot(alphaView));
        scope.Assert(betaDetached, "beta control detached (GetVisualRoot() == null) after its tab was removed", DescribeRoot(betaView));
        scope.Assert(_tabs.Items.Count == 0, "TabControl is empty after removal", _tabs.Items.Count.ToString());
        scope.Assert(_window.IsVisible, "window is still the live desktop window throughout mounting");

        scope.PassDetail =
            "both plugin controls were parented into the real TabControl and removed; " +
            "each reported GetVisualRoot() == the shown Window while selected and null after removal";
    }

    // ------------------------------------------------------------------
    // 6. PAGE-STATE-AND-SAVE
    // ------------------------------------------------------------------
    private async Task CheckPageStateAsync(CheckScope scope)
    {
        if (_session is null)
        {
            scope.Block("Plugin session was not loaded.");
            return;
        }

        var page = _session.AlphaPage;
        var state = page.State;
        var (tab, mounted) = await EnsurePageTabAsync(page);

        _activation.Register("alpha", _session.AlphaPage);
        _activation.Register("beta", _session.BetaPage);
        scope.Ev("pageTabMounted", mounted);
        scope.Assert(mounted, "the alpha page tab is mounted in the real TabControl before the state scenarios");

        state.Activate("check6:activate");
        state.Show("check6:show");
        state.MarkDirty("check6:user-edit");

        scope.Ev("dirtyState", state.Snapshot());
        var tabCountBefore = _tabs.Items.Count;
        var activeDirtySwitch = _coordinator.EvaluateSwitch(page);
        var activeDirtyClose = _coordinator.EvaluateClose(page);
        scope.Ev("activeDirtySwitchDecision", activeDirtySwitch);
        scope.Ev("activeDirtyCloseDecision", activeDirtyClose);
        scope.Ev("tabCountAfterDeniedSwitch", _tabs.Items.Count);

        scope.Assert(!activeDirtySwitch.Allowed && activeDirtySwitch.Code == "DIRTY_BLOCKS_SWITCH",
            "active+dirty blocks switch", activeDirtySwitch.Code);
        scope.Assert(!activeDirtyClose.Allowed && activeDirtyClose.Code == "DIRTY_REQUIRES_SAVE" && activeDirtyClose.RequiresSave,
            "active+dirty blocks immediate close and requires save", activeDirtyClose.Code);
        scope.Assert(_tabs.Items.Count == tabCountBefore && TabContains(tab), "the tab remains open while switch/close are denied");

        state.Hide("check6:hide");
        var hiddenDirtySwitch = _coordinator.EvaluateSwitch(page);
        scope.Ev("hiddenDirtyState", state.Snapshot());
        scope.Ev("hiddenDirtySwitchDecision", hiddenDirtySwitch);
        scope.Assert(!hiddenDirtySwitch.Allowed && hiddenDirtySwitch.Code == "DIRTY_BLOCKS_SWITCH",
            "hidden+dirty still blocks switch", hiddenDirtySwitch.Code);

        // --- save returns false: tab stays open, SaveFailed, dirty stays true, no draft loss ---
        var draftBeforeFailure = page.SerializeDraft();
        var hashBeforeFailure = PageDraft.Hash(draftBeforeFailure);
        page.SaveGate.FailuresRemaining = 1;
        var failedClose = await _coordinator.RequestCloseAsync(page, PageCloseReason.CloseTab, CancellationToken.None);
        var stateAfterFailure = state.Snapshot();
        var draftAfterFailure = page.SerializeDraft();

        scope.Ev("saveFailureCloseResult", failedClose);
        scope.Ev("stateAfterSaveFailure", stateAfterFailure);
        scope.Ev("draftBeforeSaveFailure", draftBeforeFailure);
        scope.Ev("draftHashBeforeSaveFailure", hashBeforeFailure);
        scope.Ev("draftHashAfterSaveFailure", PageDraft.Hash(draftAfterFailure));
        scope.Ev("tabCountAfterSaveFailure", _tabs.Items.Count);

        scope.Assert(!failedClose.Closed, "the tab stays open when SaveAsync returns false");
        scope.Assert(stateAfterFailure.EditState == nameof(PageEditState.SaveFailed),
            "edit state is SaveFailed after a failed save", stateAfterFailure.EditState);
        scope.Assert(stateAfterFailure.IsDirty, "dirty remains true after a failed save");
        scope.Assert(hashBeforeFailure == PageDraft.Hash(draftAfterFailure), "no draft loss on save failure");
        scope.Assert(TabContains(tab), "the tab is still mounted after a failed save");

        // --- retry save success clears dirty ---
        var retry = await _coordinator.SaveAsync(page, CancellationToken.None);
        scope.Ev("retrySave", retry);
        scope.Ev("tabCountAfterRetrySave", _tabs.Items.Count);
        scope.Assert(retry.Outcome.Success && !retry.After.IsDirty && retry.After.EditState == nameof(PageEditState.Saved),
            "retry save success clears dirty", retry.After.EditState + "/dirty=" + retry.After.IsDirty);

        // --- user-cancel close preserves previous dirty/edit state and does not close ---
        state.MarkDirty("check6:user-edit-2");
        var beforeCancel = state.Snapshot();
        var draftBeforeCancel = PageDraft.Hash(page.SerializeDraft());
        var cancelResult = await _coordinator.RequestCloseAsync(page, PageCloseReason.UserCancel, CancellationToken.None);
        var afterCancel = state.Snapshot();

        scope.Ev("userCancelCloseResult", cancelResult);
        scope.Ev("stateBeforeUserCancel", beforeCancel);
        scope.Ev("stateAfterUserCancel", afterCancel);
        scope.Ev("draftHashBeforeUserCancel", draftBeforeCancel);
        scope.Ev("draftHashAfterUserCancel", PageDraft.Hash(page.SerializeDraft()));
        scope.Ev("stateTransitions", state.Transitions.TakeLast(24).ToArray());

        scope.Assert(!cancelResult.Closed && cancelResult.UserCancelled, "user-cancel close does not close the tab");
        scope.Assert(
            beforeCancel.EditState == afterCancel.EditState && beforeCancel.IsDirty == afterCancel.IsDirty &&
            beforeCancel.DraftRevision == afterCancel.DraftRevision,
            "user cancel preserves the previous dirty/edit state",
            beforeCancel.EditState + "/" + afterCancel.EditState);
        scope.Assert(PageDraft.Hash(page.SerializeDraft()) == draftBeforeCancel, "user cancel preserves the draft");
        scope.Assert(TabContains(tab), "the tab remains open after a user-cancel close");

        scope.PassDetail = "dirty blocks switch/close; failed save kept the tab, draft and dirty flag (SaveFailed); retry cleared dirty; user cancel preserved state";
    }

    // ------------------------------------------------------------------
    // 7. LEASES
    // ------------------------------------------------------------------
    private async Task CheckLeasesAsync(CheckScope scope)
    {
        if (_session is null)
        {
            scope.Block("Plugin session was not loaded.");
            return;
        }

        var page = _session.AlphaPage;
        var (tab, tabMounted) = await EnsurePageTabAsync(page);

        scope.Ev("tabMountedBeforeLeaseTest", tabMounted);
        scope.Assert(tabMounted, "alpha page tab is mounted in the real TabControl before the lease test");
        scope.Ev("pageDirtyBeforeLeaseTest", page.State.IsDirty);

        _hostSignalHandler = (_, args) => Interlocked.Increment(ref _eventSignalCount);
        page.PageSignal += _hostSignalHandler;
        var callbackLease = page.Leases.Acquire(
            PageLeaseKind.CallbackSubscription,
            "host",
            "host subscription to plugin PageSignal (callback/event-subscription lease)");
        scope.Ev("hostCallbackLeaseId", callbackLease.Id);

        var steps = new List<Dictionary<string, object?>>();

        async Task RecordStep(string name, string action)
        {
            var stop = await _coordinator.CanStopAsync(page, CancellationToken.None);
            var switchDecision = _coordinator.EvaluateSwitch(page);
            var closeDecision = _coordinator.EvaluateClose(page);
            var held = page.Leases.Held.Select(l => new Dictionary<string, object?>
            {
                ["id"] = l.Id,
                ["kind"] = l.Kind.ToString(),
                ["owner"] = l.Owner,
                ["description"] = l.Description,
            }).ToArray();

            steps.Add(new Dictionary<string, object?>
            {
                ["step"] = name,
                ["action"] = action,
                ["heldLeases"] = held,
                ["hasBlockingLeases"] = page.Leases.HasBlockingLeases,
                ["blockerSummary"] = page.Leases.DescribeBlockers(),
                ["canStopAsyncAllowed"] = stop.Allowed,
                ["canStopCode"] = stop.Code,
                ["canStopReason"] = stop.Reason,
                ["switchAllowed"] = switchDecision.Allowed,
                ["switchCode"] = switchDecision.Code,
                ["closeAllowed"] = closeDecision.Allowed,
                ["closeCode"] = closeDecision.Code,
                ["tabStillMounted"] = TabContains(tab),
                ["tabCount"] = _tabs.Items.Count,
            });
        }

        await RecordStep("all-leases-held", "none released yet");
        var before = steps[0];
        scope.Assert(before["hasBlockingLeases"] is true, "all three lease kinds are held");
        scope.Assert(before["canStopAsyncAllowed"] is false && (string)before["canStopCode"]! == "LEASE_BLOCKED",
            "CanStopAsync denies with any lease held", before["canStopCode"]?.ToString());
        scope.Assert(before["switchAllowed"] is false && before["closeAllowed"] is false, "switch and close are denied while leases are held");
        scope.Assert(before["tabStillMounted"] is true, "the tab remains mounted while leases block");
        scope.Assert(
            page.Leases.Held.Select(l => l.Kind).Distinct().Count() == 3,
            "background task, callback subscription and native resource leases are all registered",
            page.Leases.DescribeBlockers());

        ReleaseLease(page, PageLeaseKind.BackgroundTask);
        await RecordStep("release-background-task", "released the background task lease");
        var afterBackground = steps[^1];
        scope.Assert(afterBackground["hasBlockingLeases"] is true, "still blocked after releasing the background task lease");
        scope.Assert(afterBackground["canStopAsyncAllowed"] is false, "CanStopAsync still denies after one release");
        scope.Assert(afterBackground["tabStillMounted"] is true, "tab still mounted after one release");

        ReleaseLease(page, PageLeaseKind.NativeResource);
        await RecordStep("release-native-resource", "released the native resource lease");
        var afterNative = steps[^1];
        scope.Assert(afterNative["hasBlockingLeases"] is true, "still blocked after releasing the native resource lease");
        scope.Assert(afterNative["canStopAsyncAllowed"] is false, "CanStopAsync still denies with only the callback lease left");
        scope.Assert(afterNative["tabStillMounted"] is true, "tab still mounted with one lease left");

        callbackLease.Release();
        if (_hostSignalHandler is not null)
        {
            page.PageSignal -= _hostSignalHandler;
            _hostSignalHandler = null;
        }

        await RecordStep("release-callback-subscription", "released the callback lease and detached the host handler");
        var afterCallback = steps[^1];
        scope.Ev("leaseSteps", steps.ToArray());
        scope.Ev("eventSignalsObservedByHost", _eventSignalCount);
        scope.Assert(afterCallback["hasBlockingLeases"] is false, "no blocking leases remain after the last release");
        scope.Assert(afterCallback["canStopAsyncAllowed"] is true, "CanStopAsync allows once every lease is released", afterCallback["canStopCode"]?.ToString());

        scope.PassDetail = "3 lease kinds blocked CanStop/switch/close; blocker cleared only after background, native and callback leases were released one by one";
    }

    // ------------------------------------------------------------------
    // 8. ENTRY-POINTS
    // ------------------------------------------------------------------
    private async Task CheckEntryPointsAsync(CheckScope scope)
    {
        if (_session is null)
        {
            scope.Block("Plugin session was not loaded.");
            return;
        }

        var page = _session.AlphaPage;
        page.State.MarkDirty("check8:dirty-before-entry-points");
        var lease = page.Leases.Acquire(
            PageLeaseKind.BackgroundTask,
            "host:check8",
            "simulated lease held during the three entry-point attempts");
        var (tab, entryTabMounted) = await EnsurePageTabAsync(page);
        _activation.Register("alpha", page);
        _activation.Register("beta", _session.BetaPage);
        scope.Ev("tabMountedBeforeEntryPoints", entryTabMounted);

        var denied = new Dictionary<string, ActivationDecision>(StringComparer.Ordinal);
        var sources = new[]
        {
            ActivationSource.MenuCommand,
            ActivationSource.ExternalActivation,
            ActivationSource.SessionRestore,
        };

        foreach (var source in sources)
        {
            var decision = _activation.TryActivate("alpha", source);
            denied[source.ToString()] = decision;
            scope.Assert(!decision.Allowed, "activation denied for " + source, decision.Code);
            scope.Assert(decision.Source == source.ToString(), "source recorded for " + source, decision.Source);
            scope.Assert(decision.Reason.Contains(source.ToString(), StringComparison.Ordinal),
                "reason carries the source for " + source, decision.Reason);
            scope.Assert(decision.DirtyBlocking && decision.HeldLeases != "none",
                "deny evidence includes dirty and lease blockers for " + source);
        }

        var distinctReasons = denied.Values.Select(d => d.Reason).Distinct(StringComparer.Ordinal).Count();
        scope.Ev("deniedDecisions", denied);
        scope.Ev("distinctDeniedReasons", distinctReasons);
        scope.Ev("tabMountedDuringDenials", tab is not null && TabContains(tab));
        scope.Ev("tabHeadersDuringDenials", _activation.MountedTabHeaders());
        scope.Assert(distinctReasons == 3, "the three entry points produce three distinct source/reason strings", distinctReasons.ToString());
        scope.Assert(tab is not null && TabContains(tab), "the tab remains open while activations are denied");

        // --- cleanup then allow ---
        lease.Release();
        page.SaveGate.FailuresRemaining = 0;
        page.SaveGate.AlwaysFail = false;
        var save = await _coordinator.SaveAsync(page, CancellationToken.None);
        scope.Ev("cleanupSave", save);

        var allowed = new Dictionary<string, ActivationDecision>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            allowed[source.ToString()] = _activation.TryActivate("alpha", source);
        }

        scope.Ev("allowedDecisions", allowed);
        scope.Ev("eventSignalsObservedByHostAfterCleanup", _eventSignalCount);
        foreach (var source in sources)
        {
            var decision = allowed[source.ToString()];
            scope.Assert(decision.Allowed && decision.Code == "ALLOWED",
                "activation allowed after cleanup for " + source, decision.Code + "/" + decision.Reason);
        }

        scope.PassDetail = "menu, external activation and session restore were denied with distinct source/reason while dirty+leased; all allowed after save + lease release";
    }

    // ------------------------------------------------------------------
    // 5. UNLOAD
    // ------------------------------------------------------------------
    private async Task CheckUnloadAsync(CheckScope scope)
    {
        _activation.Clear();

        // (1) Normal collectible load -> real tab mount -> remove -> plugin release -> Unload -> GC.
        var normal = UnloadProbe.Load(_options, _tabs, "normal");
        var normalMounted = await WaitUntilAsync(() => ReferenceEquals(normal.View.GetVisualRootCompat(), _window), 60, 20);
        scope.Ev("normalProbeMounted", normalMounted);
        var normalObs = await normal.DetachAsync(_tabs, RemoveTabsContaining, CancellationToken.None);
        normal = null!;
        await Task.Delay(25);
        var normalRounds = Gc.CollectUntil(
            () => !normalObs.Page.IsAlive && !normalObs.Assembly.IsAlive && !normalObs.Context.IsAlive,
            12);
        scope.Ev("normalUnload", normalObs.ToEvidence(normalRounds));

        scope.Assert(normalObs.IsCollectible, "normal probe context is collectible");
        scope.Assert(normalObs.TabRemoved && normalObs.VisualRootDetachedBeforeUnload,
            "normal probe tab was removed and the control was detached before Unload()");
        scope.Assert(normalObs.Page.IsAlive == false, "WeakReference to the plugin instance is dead");
        scope.Assert(normalObs.Assembly.IsAlive == false, "WeakReference to the plugin assembly is dead");
        scope.Assert(normalObs.Context.IsAlive == false, "WeakReference to the collectible ALC is dead");

        // (2) Deliberate surviving host reference: the ALC cannot be collected.
        var bus = HostEventBus.Instance;
        var rootedProbe = UnloadProbe.Load(_options, _tabs, "rooted");
        await WaitUntilAsync(() => ReferenceEquals(rootedProbe.View.GetVisualRootCompat(), _window), 60, 20);
        bus.Hold(rootedProbe.Page);
        scope.Ev("busSubscribersBeforeUnload", bus.Count);

        var rootedObs = await rootedProbe.DetachAsync(_tabs, RemoveTabsContaining, CancellationToken.None);
        rootedProbe = null!;
        await Task.Delay(25);
        var rootedRounds = Gc.CollectUntil(() => false, 4);
        scope.Ev("rootedCounterexample", rootedObs.ToEvidence(rootedRounds));
        scope.Ev("busSubscribersWhileRooted", bus.Count);

        scope.Assert(rootedObs.Page.IsAlive, "deliberate host reference keeps the plugin instance alive after Unload() + GC");
        scope.Assert(rootedObs.Context.IsAlive, "collectible ALC cannot be collected while a plugin object is rooted");

        bus.Clear();
        var clearedRounds = Gc.CollectUntil(
            () => !rootedObs.Page.IsAlive && !rootedObs.Assembly.IsAlive && !rootedObs.Context.IsAlive,
            12);
        scope.Ev("afterReferenceRemoved", rootedObs.ToEvidence(clearedRounds));
        scope.Ev("busSubscribersAfterClear", bus.Count);
        scope.Assert(bus.Count == 0, "host event bus no longer holds the plugin object", bus.Count.ToString());
        scope.Assert(rootedObs.Page.IsAlive == false, "plugin instance becomes collectible after the reference is removed");
        scope.Assert(rootedObs.Assembly.IsAlive == false, "plugin assembly becomes collectible after the reference is removed");
        scope.Assert(rootedObs.Context.IsAlive == false, "collectible ALC is collected after the reference is removed");

        // (3) Tear down the two contexts used by checks 3/4/6/7/8 and verify they unload too.
        var session = _session;
        _session = null;
        UnloadObservation? alphaObs = null;
        UnloadObservation? betaObs = null;
        if (session is not null)
        {
            _session = null;
            var detached = await session.DetachAsync(_tabs, RemoveTabsContaining, CancellationToken.None);
            alphaObs = detached.Alpha;
            betaObs = detached.Beta;
        }

        session = null;
        await Task.Delay(25);

        if (alphaObs is not null && betaObs is not null)
        {
            var sessionRounds = Gc.CollectUntil(
                () => !alphaObs.Page.IsAlive && !alphaObs.Assembly.IsAlive && !alphaObs.Context.IsAlive
                      && !betaObs.Page.IsAlive && !betaObs.Assembly.IsAlive && !betaObs.Context.IsAlive,
                15);
            scope.Ev("sessionTeardownAlpha", alphaObs.ToEvidence(sessionRounds));
            scope.Ev("sessionTeardownBeta", betaObs.ToEvidence(sessionRounds));

            scope.Assert(alphaObs.Page.IsAlive == false && alphaObs.Assembly.IsAlive == false && alphaObs.Context.IsAlive == false,
                "the check-3 alpha context is collected after scenario teardown");
            scope.Assert(betaObs.Page.IsAlive == false && betaObs.Assembly.IsAlive == false && betaObs.Context.IsAlive == false,
                "the check-3 beta context is collected after scenario teardown");
        }

        scope.Ev("tabCountAfterTeardown", _tabs.Items.Count);
        scope.PassDetail =
            "normal collectible load unloaded and all three weak references died; a deliberate host-bus reference kept the " +
            "plugin and ALC alive until removed; both check-3 contexts also unloaded";
    }

    // ------------------------------------------------------------------
    // helpers
    // ------------------------------------------------------------------
    private static async Task<bool> WaitUntilAsync(Func<bool> condition, int attempts, int delayMilliseconds)
    {
        for (var i = 0; i < attempts; i++)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(delayMilliseconds);
        }

        return condition();
    }

    private bool TabContains(TabItem item) => _tabs.Items.OfType<TabItem>().Any(t => ReferenceEquals(t, item));

    /// <summary>Reuses the tab that already hosts this page view, or adds one, then waits for attachment.</summary>
    private async Task<(TabItem Tab, bool Mounted)> EnsurePageTabAsync(IPluginPage page)
    {
        var tab = _tabs.Items.OfType<TabItem>().FirstOrDefault(t => ReferenceEquals(t.Content, page.View));
        if (tab is null)
        {
            tab = new TabItem { Header = "Alpha page (" + page.PageId + ")", Content = page.View };
            _tabs.Items.Add(tab);
        }

        _tabs.SelectedIndex = _tabs.Items.Count - 1;
        var mounted = await WaitUntilAsync(() => ReferenceEquals(page.View.GetVisualRootCompat(), _window), 60, 20);
        return (tab, mounted);
    }

    private void RemoveTabsContaining(Control? view)
    {
        if (view is null)
        {
            return;
        }

        for (var i = _tabs.Items.Count - 1; i >= 0; i--)
        {
            if (_tabs.Items[i] is TabItem item && ReferenceEquals(item.Content, view))
            {
                _tabs.Items.RemoveAt(i);
            }
        }
    }

    private void ReleaseLease(IPluginPage page, PageLeaseKind kind)
    {
        var lease = page.Leases.Held.FirstOrDefault(l => l.Kind == kind);
        lease?.Release();
    }

    private Dictionary<string, object?> DescribeMount(Control control) => new()
    {
        ["visualRootType"] = control.GetVisualRootCompat()?.GetType().FullName,
        ["visualRootIsWindow"] = ReferenceEquals(control.GetVisualRootCompat(), _window),
        ["logicalParentType"] = control.Parent?.GetType().FullName,
        ["logicalParentIsNull"] = control.Parent is null,
        ["visualParentType"] = ReadObjectProperty(control, "VisualParent")?.GetType().FullName,
        ["isAttachedToVisualTree"] = ReadBoolProperty(control, "IsAttachedToVisualTree"),
        ["isEffectivelyVisible"] = ReadBoolProperty(control, "IsEffectivelyVisible"),
    };

    private string DescribeRoot(Control control) =>
        "root=" + (control.GetVisualRootCompat()?.GetType().Name ?? "<null>") +
        ", parent=" + (control.Parent?.GetType().Name ?? "<null>");

    private static Dictionary<string, object?> DescribePlugin(
        string label,
        PluginLoadContext context,
        Assembly assembly,
        IPluginPageFactory factory,
        Control view)
    {
        var dependency = factory.GetPrivateDependency();
        var controlType = view.GetType();
        var controlContext = AssemblyLoadContext.GetLoadContext(controlType.Assembly);
        var contractInterface = factory.GetType().GetInterfaces()
            .FirstOrDefault(i => i.FullName == typeof(IPluginPageFactory).FullName);

        return new Dictionary<string, object?>
        {
            ["label"] = label,
            ["pluginId"] = factory.PluginId,
            ["displayName"] = factory.DisplayName,
            ["contractAbi"] = factory.ContractAbi,
            ["pluginAssemblyFullName"] = assembly.FullName,
            ["pluginAssemblyLocation"] = SafeLocation(assembly),
            ["pluginAlcName"] = context.Name,
            ["pluginAlcIsCollectible"] = context.IsCollectible,
            ["privateDependency"] = dependency,
            ["privateDependencyVersion"] = dependency.Version,
            ["privateDependencyFullName"] = dependency.FullName,
            ["privateDependencyLocation"] = dependency.Location,
            ["privateDependencyAlcName"] = dependency.LoadContextName,
            ["privateDependencyAlcIsDefault"] = dependency.LoadContextIsDefault,
            ["privateDependencyBehavior"] = dependency.Behavior,
            ["contractInterfaceSameTypeAsHost"] = ReferenceEquals(contractInterface, typeof(IPluginPageFactory)),
            ["controlIsAvaloniaControl"] = view is Control,
            ["controlRuntimeType"] = controlType.FullName,
            ["controlBaseType"] = controlType.BaseType?.FullName,
            ["controlBaseTypeAssembly"] = controlType.BaseType?.Assembly.FullName,
            ["controlDeclaringAssembly"] = controlType.Assembly.FullName,
            ["controlDeclaringAssemblyAlcName"] = controlContext?.Name ?? "<null>",
            ["controlDeclaringAssemblyIsDefaultAlc"] = ReferenceEquals(controlContext, AssemblyLoadContext.Default),
            ["hostAvaloniaControlAssembly"] = typeof(Control).Assembly.FullName,
            ["resolvedAssembliesInContext"] = context.Assemblies.Select(a => new Dictionary<string, object?>
            {
                ["fullName"] = a.FullName,
                ["location"] = SafeLocation(a),
                ["alcName"] = AssemblyLoadContext.GetLoadContext(a)?.Name ?? "<null>",
            }).ToArray(),
        };
    }

    private static string SafeLocation(Assembly assembly)
    {
        try
        {
            return assembly.Location;
        }
        catch (Exception exception)
        {
            return "<unavailable:" + exception.GetType().Name + ">";
        }
    }

    private static bool? ReadBoolProperty(object instance, string propertyName)
    {
        var property = instance.GetType().GetProperty(
            propertyName,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (property?.GetValue(instance) is bool value)
        {
            return value;
        }

        return null;
    }

    private static object? ReadObjectProperty(object instance, string propertyName)
    {
        try
        {
            var property = instance.GetType().GetProperty(
                propertyName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return property?.GetValue(instance);
        }
        catch
        {
            return null;
        }
    }

    private async Task RunCheckAsync(string id, string title, Func<CheckScope, Task> body)
    {
        var scope = new CheckScope(id, title);
        Console.WriteLine();
        Console.WriteLine("===== CHECK " + id + " :: " + title);
        try
        {
            await body(scope);
        }
        catch (Exception exception)
        {
            scope.Fail("unhandled exception: " + exception.GetType().FullName + ": " + exception.Message);
            scope.Record.Evidence["exception"] = exception.ToString();
            Console.WriteLine("[A]   UNHANDLED " + exception);
        }

        scope.Complete();
        _records[id] = scope.Record;
        Console.WriteLine("----- CHECK " + id + " => " + scope.Record.Status + " :: " + scope.Record.Detail);
    }

    private string WriteEvidence(int exitCode)
    {
        var extra = new Dictionary<string, object?>
        {
            ["pluginBundles"] = new[] { _options.AlphaBundle, _options.BetaBundle },
            ["headlessUsed"] = false,
            ["desktopAvailable"] = _desktopAvailable,
            ["eventSignalsObservedByHost"] = _eventSignalCount,
        };
        return EvidenceWriter.Write(_runId, _options, _records.Values.ToArray(), exitCode, extra, null);
    }
}
