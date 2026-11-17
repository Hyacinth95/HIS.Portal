using System.Diagnostics;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using HIS.Portal.Host.Bootstrap;
using HIS.Portal.Host.Diagnostics;
using HIS.Portal.Host.Infrastructure;
using HIS.Portal.Host.Navigation;
using HIS.Portal.Host.Shell;

namespace HIS.Portal.Host.SelfTest;

public sealed record HostSelfTestCheck(
    string Name,
    bool Required,
    bool Passed,
    string Detail);

public sealed record HostSelfTestResult(
    string RunId,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset FinishedAtUtc,
    int ProcessId,
    string HostPath,
    string StoreRoot,
    string DiagnosticsDirectory,
    bool StoreUnchanged,
    bool ForegroundObserved,
    string? ScreenshotPath,
    IReadOnlyList<string> ScreenshotPaths,
    bool RealKeyboardInputObserved,
    IReadOnlyList<HostSelfTestCheck> Checks);

/// <summary>
/// Real-window S0 self-test. It drives the actual window, actual tab manager and actual secondary
/// process, captures the three required window sizes, and sends real Windows keyboard input for
/// shortcut/focus evidence. Unit-level page/exit semantics remain in Tests.Unit.
/// </summary>
public sealed class HostSelfTestRunner
{
    private static readonly (int Width, int Height)[] ScreenshotSizes =
    [
        (1440, 900),
        (1200, 760),
        (1024, 540),
    ];

    private static readonly string[] LongTabTitles =
    [
        "超长标签标题：平台工作区与诊断的横向滚动验证（一）",
        "超长标签标题：平台工作区与诊断的横向滚动验证（二）",
        "超长标签标题：平台工作区与诊断的横向滚动验证（三）",
        "超长标签标题：平台工作区与诊断的横向滚动验证（四）",
        "超长标签标题：平台工作区与诊断的横向滚动验证（五）",
        "超长标签标题：平台工作区与诊断的横向滚动验证（六）",
    ];

    private readonly HostShellWindow _window;
    private readonly HostBootstrapper _host;
    private readonly string _outputPath;
    private readonly List<HostSelfTestCheck> _checks = [];
    private readonly List<string> _screenshotPaths = [];
    private bool _realKeyboardInputObserved;

    public HostSelfTestRunner(HostShellWindow window, HostBootstrapper host, string outputPath)
    {
        _window = window;
        _host = host;
        _outputPath = Path.GetFullPath(outputPath);
    }

    public async Task<bool> RunAsync()
    {
        var startedAt = DateTimeOffset.UtcNow;
        var runId = $"{startedAt:yyyyMMddTHHmmssfffZ}-{Environment.ProcessId}-{Guid.NewGuid():N}";
        var outputDirectory = Path.GetDirectoryName(_outputPath) ?? AppContext.BaseDirectory;
        var diagnosticsDirectory = _host.Options.DiagnosticsDirectory;
        Directory.CreateDirectory(outputDirectory);
        Directory.CreateDirectory(diagnosticsDirectory);

        var storeRoot = _host.Options.StoreRoot;
        var storeBefore = SnapshotStore(storeRoot);
        var storeExisted = Directory.Exists(storeRoot);
        Check("store-root-present", required: true, storeExisted, storeRoot);

        await WaitForUiAsync();

        Check("main-window-visible", required: true, _window.IsVisible && _window.Bounds.Width > 1,
            $"visible={_window.IsVisible}; bounds={_window.Bounds}");

        // S1-03 evidence uses an isolated seedless diagnostics source. Real startup events are not
        // cleared and the production diagnostics page is not mutated.
        using (var emptyDiagnostics = new DiagnosticsView(new HostDiagnostics(
                   _host.Options, isPrimaryInstance: true, abandonedMutexRecovered: false,
                   mutexName: "isolated-empty-source", seedStartupEvents: false)))
        {
            emptyDiagnostics.Refresh();
            Check("diagnostics-empty-isolated-source", required: true,
                emptyDiagnostics.EmptyEventStateVisible,
                "isolated seedless HostDiagnostics events=0；真实诊断日志未清空。");
        }
        Check("empty-workspace-at-startup", required: true,
            _window.TabCount == 0 && _window.EmptyStateVisible,
            $"tabs={_window.TabCount}; emptyState={_window.EmptyStateVisible}");

        await CaptureUxScreenshotMatrixAsync(outputDirectory);
        Check(
            "ux-screenshot-matrix",
            required: true,
            _screenshotPaths.Count >= 13,
            $"{_screenshotPaths.Count} screenshots: {string.Join("; ", _screenshotPaths.Select(Path.GetFileName))}");

        var screenshot = _screenshotPaths.FirstOrDefault(
            path => Path.GetFileName(path).StartsWith("1440x900-01-empty", StringComparison.Ordinal));
        Check("empty-workspace-screenshot", required: false, screenshot is not null, screenshot ?? "screenshot failed");

        await _window.SetWindowSizeForSelfTestAsync(1440, 900);
        _window.SetNavigationCollapsedForSelfTest(false);
        await _window.CloseAllPagesForSelfTestAsync();
        await SettleAsync();
        Check("empty-workspace-restored-after-capture", required: true,
            _window.TabCount == 0 && _window.EmptyStateVisible,
            $"tabs={_window.TabCount}; emptyState={_window.EmptyStateVisible}; size={_window.ClientSize}");

        var workspace = await _window.OpenWorkspaceAsync();
        Check("open-workspace-page", required: true,
            workspace is not null && _window.TabCount == 1 && _window.PageHostViewCount == 1,
            $"tabs={_window.TabCount}; views={_window.PageHostViewCount}");

        var diagnostics = await _window.OpenDiagnosticsAsync();
        Check("open-diagnostics-page", required: true,
            diagnostics is not null && _window.TabCount == 2 && _window.PageHostViewCount == 2,
            $"tabs={_window.TabCount}; views={_window.PageHostViewCount}");
        Check("nav-items-have-accessible-name-and-tooltip", required: true,
            _window.NavItemsHaveNamesAndTooltips,
            "all real and demo nav items expose AutomationProperties.Name and ToolTip");
        Check("tab-drag-tear-out-disabled", required: true,
            _window.IsTabDragDisabled,
            "CanReorderTabs=false; DragDrop.AllowDrop=false; tear-out path absent");
        Check("tabs-are-closable-and-named", required: true,
            _window.RealizedTabsAreClosableAndNamed,
            "realized tab items expose IsClosable and AutomationProperties.Name");

        await Task.Delay(250);
        _window.UpdateLayout();
        var pagesScreenshot = CaptureScreenshot(outputDirectory, "1440x900-platform-pages-check");
        Check("platform-pages-screenshot", required: false, pagesScreenshot is not null,
            pagesScreenshot ?? "screenshot failed");
        if (pagesScreenshot is not null)
            _screenshotPaths.Add(pagesScreenshot);

        Check("tab-strip-renders-open-pages", required: true,
            _window.TabStripItemCount == 2,
            $"tabStripItems={_window.TabStripItemCount}");
        Check("active-page-view-visible", required: true,
            _window.VisiblePageHostViewCount == 1,
            $"visibleViews={_window.VisiblePageHostViewCount}");

        var workspaceView = workspace is null ? null : _window.GetMountedView(HostPageKeys.Workspace);
        await _window.ActivatePageAsync(HostPageKeys.Workspace);
        var workspaceViewAgain = _window.GetMountedView(HostPageKeys.Workspace);
        Check("tab-switch-preserves-view-instance", required: true,
            workspaceView is not null && ReferenceEquals(workspaceView, workspaceViewAgain) && _window.TabCount == 2,
            $"sameView={ReferenceEquals(workspaceView, workspaceViewAgain)}; tabs={_window.TabCount}");
        Check("active-nav-and-breadcrumb-sync", required: true,
            _window.IsNavWorkspaceActive
            && _window.BreadcrumbText.Contains("工作区", StringComparison.Ordinal)
            && _window.ShellPageCountText == "标签 2"
            && _window.ShellStatusText == "就绪",
            $"navWorkspace={_window.IsNavWorkspaceActive}; breadcrumb='{_window.BreadcrumbText}'; pageCount='{_window.ShellPageCountText}'; status='{_window.ShellStatusText}'");

        _window.ToggleRealGroupForSelfTest();
        await SettleAsync();
        var realGroupClosed = !_window.IsRealGroupExpanded && _window.IsDemoGroupExpanded && _window.IsWorkbenchGroupExpanded;
        _window.ToggleDemoGroupForSelfTest();
        await SettleAsync();
        var demoGroupClosed = !_window.IsRealGroupExpanded && !_window.IsDemoGroupExpanded && _window.IsWorkbenchGroupExpanded;
        _window.ToggleRealGroupForSelfTest();
        _window.ToggleDemoGroupForSelfTest();
        await SettleAsync();
        Check("nav-groups-collapse-independently", required: true,
            realGroupClosed && demoGroupClosed
            && _window.IsRealGroupExpanded && _window.IsDemoGroupExpanded && _window.IsWorkbenchGroupExpanded,
            $"realClosed={realGroupClosed}; demoClosed={demoGroupClosed}; restored={_window.IsRealGroupExpanded && _window.IsDemoGroupExpanded && _window.IsWorkbenchGroupExpanded}");

        var duplicateWorkspace = await _window.OpenWorkspaceAsync();
        Check("duplicate-open-activates-same-tab", required: true,
            duplicateWorkspace is not null
            && ReferenceEquals(duplicateWorkspace, workspace)
            && _window.TabCount == 2,
            $"tabs={_window.TabCount}; samePage={ReferenceEquals(duplicateWorkspace, workspace)}");

        await _window.OpenDiagnosticsAsync();
        var activeIsDiagnostics = _window.ActivePageKey == HostPageKeys.Diagnostics;
        Check("activation-selects-existing-tab", required: true, activeIsDiagnostics,
            $"active={_host.Tabs.Active?.Key}");

        var text = _window.Diagnostics.ToDisplayText();
        Check("diagnostics-observable", required: true,
            text.Contains("S0 空宿主诊断", StringComparison.Ordinal)
            && text.Contains("插件：未加载", StringComparison.Ordinal)
            && text.Contains(storeRoot, StringComparison.OrdinalIgnoreCase),
            "diagnostics text contains host, plugin and store facts");

        var allPlatformPages = _host.Tabs.Documents.All(page => page.Key.PluginId.Value == "host");
        Check("no-business-page-identity", required: true, allPlatformPages,
            string.Join("; ", _host.Tabs.Documents.Select(page => page.Key.ToString())));

        var closedWorkspace = workspace is not null && await _window.ClosePageAsync(workspace);
        Check("close-page-removes-view", required: true,
            closedWorkspace && _window.TabCount == 1 && _window.PageHostViewCount == 1,
            $"tabs={_window.TabCount}; views={_window.PageHostViewCount}");

        var secondInstance = await RunSecondInstanceProbeAsync(diagnosticsDirectory, storeRoot, caseVariant: false);
        await WaitForActivationCountAsync(1);
        Check("second-instance-exits-cleanly", required: true,
            secondInstance.Exited && secondInstance.ExitCode == 0,
            $"exited={secondInstance.Exited}; exitCode={secondInstance.ExitCode}; output={secondInstance.Output}");
        Check("second-instance-activation-handled", required: true,
            _window.ActivationCount >= 1,
            $"activationCount={_window.ActivationCount}");

        var caseVariantSecondInstance = await RunSecondInstanceProbeAsync(
            diagnosticsDirectory,
            storeRoot,
            caseVariant: true);
        await WaitForActivationCountAsync(2);
        Check("second-instance-case-variant-exits-cleanly", required: true,
            caseVariantSecondInstance.Exited && caseVariantSecondInstance.ExitCode == 0,
            $"exited={caseVariantSecondInstance.Exited}; exitCode={caseVariantSecondInstance.ExitCode}; output={caseVariantSecondInstance.Output}");
        Check("second-instance-case-variant-activation-handled", required: true,
            _window.ActivationCount >= 2,
            $"activationCount={_window.ActivationCount}");

        Check("second-instance-does-not-bootstrap-primary",
            required: true,
            !File.Exists(Path.Combine(diagnosticsDirectory, "host.json")),
            "The secondary process exits before App/HostBootstrapper; it must not write host.json.");

        var foregroundObserved = false;
        for (var i = 0; i < 10 && !foregroundObserved; i++)
        {
            await Task.Delay(100);
            foregroundObserved = _window.IsForegroundObserved;
        }

        Check("foreground-observed", required: false, foregroundObserved,
            foregroundObserved
                ? "GetForegroundWindow matched the host process."
                : "Foreground not observed; activation was still request-handled and recorded.");

        var storeAfter = SnapshotStore(storeRoot);
        var storeUnchanged = string.Equals(storeBefore, storeAfter, StringComparison.Ordinal);
        Check("secondary-instance-does-not-write-store", required: true, storeUnchanged,
            $"storeExisted={storeExisted}; entriesBefore={CountEntries(storeBefore)}; entriesAfter={CountEntries(storeAfter)}");

        if (diagnostics is not null)
            await _window.ClosePageAsync(diagnostics);

        Check("all-pages-closed", required: true,
            _window.TabCount == 0 && _window.EmptyStateVisible && _window.PageHostViewCount == 0,
            $"tabs={_window.TabCount}; views={_window.PageHostViewCount}; emptyState={_window.EmptyStateVisible}");

        _realKeyboardInputObserved = await RunKeyboardChecksAsync(outputDirectory);
        Check("real-keyboard-input-observed", required: true, _realKeyboardInputObserved,
            _realKeyboardInputObserved
                ? "Win32 SendInput delivered real key events while the host owned the foreground."
                : "SendInput could not be confirmed; keyboard behavior below is not claimed as measured.");

        Check("all-pages-closed-after-keyboard", required: true,
            _window.TabCount == 0 && _window.EmptyStateVisible && _window.PageHostViewCount == 0,
            $"tabs={_window.TabCount}; views={_window.PageHostViewCount}; emptyState={_window.EmptyStateVisible}");

        var weakViews = new List<WeakReference<Control>>();
        DiagnosticsView? disposedView = null;
        for (var i = 0; i < 100; i++)
        {
            var page = await _window.OpenDiagnosticsAsync();
            var view = _window.GetMountedView(HostPageKeys.Diagnostics);
            if (view is not null)
            {
                weakViews.Add(new WeakReference<Control>(view));
                disposedView = view as DiagnosticsView;
            }

            if (page is not null)
                await _window.ClosePageAsync(page);
        }

        Check("diagnostics-subscribers-zero-after-100-cycles",
            required: true,
            _host.Diagnostics.ChangedSubscriberCount == 0,
            $"subscribers={_host.Diagnostics.ChangedSubscriberCount}");

        if (disposedView is not null)
        {
            var refreshesBefore = disposedView.RefreshCount;
            Dispatcher.UIThread.Post(disposedView.Refresh);
            await Dispatcher.UIThread.InvokeAsync(
                () => { },
                DispatcherPriority.Background);
            Check("disposed-diagnostics-view-ignores-refresh",
                required: true,
                disposedView.IsDisposed && disposedView.RefreshCount == refreshesBefore,
                $"disposed={disposedView.IsDisposed}; refreshesBefore={refreshesBefore}; after={disposedView.RefreshCount}");
        }
        else
        {
            Check("disposed-diagnostics-view-ignores-refresh", required: true, false, "no diagnostics view was captured");
        }

        disposedView = null;
        _window.UpdateLayout();
        await Dispatcher.UIThread.InvokeAsync(
            () => { },
            DispatcherPriority.Background);
        var liveViews = CountLiveViews(weakViews);
        Check("diagnostics-views-collectable",
            required: true,
            liveViews == 0,
            $"weakViewCount={weakViews.Count}; aliveAfterForcedGc={liveViews}; pageHostChildren={_window.PageHostChildCount}; registeredViews={_window.RegisteredViewCount}");

        Check("all-pages-closed-after-100-cycles", required: true,
            _window.TabCount == 0 && _window.EmptyStateVisible && _window.PageHostViewCount == 0,
            $"tabs={_window.TabCount}; views={_window.PageHostViewCount}; emptyState={_window.EmptyStateVisible}");

        var finishedAt = DateTimeOffset.UtcNow;
        var result = new HostSelfTestResult(
            runId,
            startedAt,
            finishedAt,
            Environment.ProcessId,
            Environment.ProcessPath ?? "unknown",
            storeRoot,
            diagnosticsDirectory,
            storeUnchanged,
            foregroundObserved,
            screenshot,
            _screenshotPaths.ToArray(),
            _realKeyboardInputObserved,
            _checks.ToArray());

        WriteResult(result);
        return _checks.Where(check => check.Required).All(check => check.Passed);
    }

    private async Task CaptureUxScreenshotMatrixAsync(string outputDirectory)
    {
        foreach (var (width, height) in ScreenshotSizes)
        {
            await _window.CloseAllPagesForSelfTestAsync();
            _window.SetNavigationCollapsedForSelfTest(false);
            await _window.SetWindowSizeForSelfTestAsync(width, height);
            await SettleAsync();

            var size = _window.ClientSize;
            Check($"window-size-{width}x{height}", required: true,
                Math.Abs(size.Width - width) < 1 && Math.Abs(size.Height - height) < 1,
                $"requested={width}x{height}; actual={size.Width}x{size.Height}");

            AddScreenshot(CaptureScreenshot(outputDirectory, $"{width}x{height}-01-empty"), $"{width}x{height}-01-empty");

            await _window.OpenWorkspaceAsync();
            await _window.OpenDiagnosticsAsync();
            await _window.ActivatePageAsync(HostPageKeys.Workspace);
            await SettleAsync();
            Check($"dual-tabs-{width}x{height}", required: true,
                _window.TabCount == 2 && _window.TabStripItemCount == 2 && _window.EmptyStateVisible == false,
                $"tabs={_window.TabCount}; strip={_window.TabStripItemCount}; empty={_window.EmptyStateVisible}");
            AddScreenshot(CaptureScreenshot(outputDirectory, $"{width}x{height}-02-dual-tabs"), $"{width}x{height}-02-dual-tabs");

            _window.SetNavigationCollapsedForSelfTest(true);
            await SettleAsync();
            Check($"nav-collapsed-{width}x{height}", required: true,
                _window.NavCollapsed && Math.Abs(_window.NavWidth - 44) < 1 && _window.NavItemsHaveNamesAndTooltips,
                $"collapsed={_window.NavCollapsed}; navWidth={_window.NavWidth}; accessible={_window.NavItemsHaveNamesAndTooltips}");
            AddScreenshot(CaptureScreenshot(outputDirectory, $"{width}x{height}-03-nav-collapsed"), $"{width}x{height}-03-nav-collapsed");

            _window.SetNavigationCollapsedForSelfTest(false);
            _window.OpenSearchForSelfTest();
            _window.SetSearchTextForSelfTest("平台");
            await SettleAsync();
            Check($"search-state-{width}x{height}", required: true,
                _window.SearchPopupVisible && _window.GlobalSearchFocused
                && _window.SearchRealResultCount >= 1 && _window.SearchDemoResultCount == 0,
                $"open={_window.SearchPopupVisible}; focus={_window.GlobalSearchFocused}; real={_window.SearchRealResultCount}; demo={_window.SearchDemoResultCount}");
            AddScreenshot(CaptureScreenshot(outputDirectory, $"{width}x{height}-04-search"), $"{width}x{height}-04-search");
            _window.CloseSearchForSelfTest();

            if (width == 1024 && height == 540)
            {
                _window.OpenDemoPreviewForSelfTest("notifications");
                await SettleAsync();
                Check("demo-preview-overlay-visible", required: true,
                    _window.DemoPreviewVisible && _window.ActiveDemoKey == "notifications",
                    $"visible={_window.DemoPreviewVisible}; key={_window.ActiveDemoKey}");
                Check("demo-preview-activates-demo-nav", required: true,
                    _window.IsDemoNavActive("notifications"),
                    $"demoNavActive={_window.IsDemoNavActive("notifications")}");
                Check("demo-preview-modal-background-inert", required: true,
                    _window.ModalBackgroundInert && _window.IsFocusInsideDemoDialog,
                    $"inert={_window.ModalBackgroundInert}; focusInside={_window.IsFocusInsideDemoDialog}");
                AddScreenshot(CaptureScreenshot(outputDirectory, "1024x540-05-demo-preview"), "1024x540-05-demo-preview");
                _window.CloseDemoPreviewForSelfTest();
            }

            await _window.CloseAllPagesForSelfTestAsync();
            _window.SetNavigationCollapsedForSelfTest(false);
            await SettleAsync();
        }

        await _window.SetWindowSizeForSelfTestAsync(1440, 900);
        await SettleAsync();
    }

    private async Task<bool> RunKeyboardChecksAsync(string outputDirectory)
    {
        var foreground = await EnsureForegroundAsync();
        Check("keyboard-foreground-acquired", required: true, foreground,
            foreground ? "Host owned the foreground window before SendInput." : "Host could not own the foreground; no keys were injected.");
        if (!foreground)
            return false;

        await _window.OpenWorkspaceAsync();
        await _window.OpenDiagnosticsAsync();
        await _window.ActivatePageAsync(HostPageKeys.Workspace);
        await SettleAsync();

        var allSent = true;

        _window.SetNavigationCollapsedForSelfTest(true);
        var navFocused = _window.FocusNavForSelfTest("diagnostics");
        await SettleAsync();
        allSent &= await SendChordAsync(KeyboardInput.VkEnter);
        await WaitUntilAsync(() => _window.ActivePageKey == HostPageKeys.Diagnostics);
        Check("collapsed-icon-nav-operable-with-real-keyboard", required: true,
            _window.NavCollapsed && navFocused && _window.ActivePageKey == HostPageKeys.Diagnostics,
            $"collapsed={_window.NavCollapsed}; focus={navFocused}; active={_window.ActivePageKey}");
        _window.SetNavigationCollapsedForSelfTest(false);
        await _window.ActivatePageAsync(HostPageKeys.Workspace);
        await SettleAsync();

        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkK);
        await WaitUntilAsync(() => _window.SearchPopupVisible && _window.GlobalSearchFocused);
        Check("real-keyboard-ctrl-k-opens-search", required: true,
            _window.SearchPopupVisible && _window.GlobalSearchFocused,
            $"open={_window.SearchPopupVisible}; focus={_window.GlobalSearchFocused}");

        allSent &= await SendTextAsync("平台");
        await WaitUntilAsync(() => _window.SearchRealResultCount >= 1 && _window.SearchDemoResultCount == 0);
        Check("real-keyboard-relevance-platform-real-only", required: true,
            _window.SearchQuery == "平台" && _window.SearchRealResultCount == 1 && _window.SearchDemoResultCount == 0,
            $"query='{_window.SearchQuery}'; real={_window.SearchRealResultCount}; demo={_window.SearchDemoResultCount}");

        var searchActiveBefore = _window.ActivePageKey;
        var searchTabsBefore = _window.TabCount;
        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkTab);
        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkW);
        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkK);
        await WaitUntilAsync(() => _window.SearchPopupVisible);
        Check("search-popup-blocks-background-shortcuts", required: true,
            _window.SearchPopupVisible
            && _window.ActivePageKey == searchActiveBefore
            && _window.TabCount == searchTabsBefore,
            $"search={_window.SearchPopupVisible}; active={_window.ActivePageKey}; tabs={_window.TabCount}");

        allSent &= await SendChordAsync(KeyboardInput.VkEscape);
        await WaitUntilAsync(() => !_window.SearchPopupVisible);
        Check("real-keyboard-escape-restores-focus", required: true,
            !_window.SearchPopupVisible && _window.SearchFocusRestored,
            $"open={_window.SearchPopupVisible}; focusRestored={_window.SearchFocusRestored}");

        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkK);
        await WaitUntilAsync(() => _window.SearchPopupVisible && _window.GlobalSearchFocused);
        allSent &= await SendTextAsync("无结果");
        await WaitUntilAsync(() => _window.SearchRealResultCount == 0 && _window.SearchDemoResultCount == 0);
        Check("real-keyboard-search-no-results", required: true,
            _window.SearchPopupVisible && _window.SearchQuery == "无结果"
            && _window.SearchRealResultCount == 0 && _window.SearchDemoResultCount == 0,
            $"query='{_window.SearchQuery}'; real={_window.SearchRealResultCount}; demo={_window.SearchDemoResultCount}");
        allSent &= await SendChordAsync(KeyboardInput.VkEscape);
        await WaitUntilAsync(() => !_window.SearchPopupVisible);

        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkTab);
        await WaitUntilAsync(() => _window.ActivePageKey == HostPageKeys.Diagnostics);
        Check("real-keyboard-ctrl-tab-next", required: true,
            _window.ActivePageKey == HostPageKeys.Diagnostics,
            $"active={_window.ActivePageKey}");

        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkShift, KeyboardInput.VkTab);
        await WaitUntilAsync(() => _window.ActivePageKey == HostPageKeys.Workspace);
        Check("real-keyboard-ctrl-shift-tab-previous", required: true,
            _window.ActivePageKey == HostPageKeys.Workspace,
            $"active={_window.ActivePageKey}");

        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkW);
        await WaitUntilAsync(() => _window.TabCount == 1);
        Check("real-keyboard-ctrl-w-closes-clean-tab", required: true,
            _window.TabCount == 1 && _window.ActivePageKey == HostPageKeys.Diagnostics,
            $"tabs={_window.TabCount}; active={_window.ActivePageKey}");

        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkK);
        await WaitUntilAsync(() => _window.SearchPopupVisible && _window.GlobalSearchFocused);
        allSent &= await SendTextAsync("通知");
        await WaitUntilAsync(() => _window.SearchDemoResultCount > 0);
        Check("demo-search-notification-targeted", required: true,
            _window.SearchQuery == "通知" && _window.SearchRealResultCount == 0 && _window.SearchDemoResultCount == 1,
            $"query='{_window.SearchQuery}'; real={_window.SearchRealResultCount}; demo={_window.SearchDemoResultCount}");

        var tabsBeforeDemo = _window.TabCount;
        var activeBeforeDemo = _window.ActivePageKey;
        var storeBeforeDemo = SnapshotStore(_host.Options.StoreRoot);
        allSent &= await SendChordAsync(KeyboardInput.VkEnter);
        await WaitUntilAsync(() => _window.DemoModalOpen);
        Check("demo-search-enter-opens-local-preview", required: true,
            _window.DemoModalOpen && _window.ActiveDemoKey == "notifications" && _window.TabCount == tabsBeforeDemo,
            $"demoOpen={_window.DemoModalOpen}; key={_window.ActiveDemoKey}; tabs={_window.TabCount}");
        Check("demo-selection-creates-no-business-tab", required: true,
            _window.TabCount == tabsBeforeDemo
            && _host.Tabs.Documents.All(page => page.Key.PluginId.Value == "host"),
            string.Join("; ", _host.Tabs.Documents.Select(page => page.Key.ToString())));
        Check("demo-modal-background-inert-and-focus-trapped", required: true,
            _window.ModalBackgroundInert && _window.IsFocusInsideDemoDialog,
            $"inert={_window.ModalBackgroundInert}; focusInside={_window.IsFocusInsideDemoDialog}; focused={_window.FocusedControlName}");

        var tabCycleStayedInside = true;
        for (var i = 0; i < 4; i++)
        {
            allSent &= await SendChordAsync(KeyboardInput.VkTab);
            tabCycleStayedInside &= _window.IsFocusInsideDemoDialog;
        }

        for (var i = 0; i < 3; i++)
        {
            allSent &= await SendChordAsync(KeyboardInput.VkShift, KeyboardInput.VkTab);
            tabCycleStayedInside &= _window.IsFocusInsideDemoDialog;
        }

        Check("demo-modal-tab-and-shift-tab-cycle-inside", required: true,
            tabCycleStayedInside && _window.DemoModalOpen && _window.IsFocusInsideDemoDialog,
            $"cycleInside={tabCycleStayedInside}; focused={_window.FocusedControlName}");

        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkTab);
        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkShift, KeyboardInput.VkTab);
        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkW);
        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkK);
        await WaitUntilAsync(() => _window.DemoModalOpen && !_window.SearchPopupVisible);
        Check("demo-modal-blocks-background-shortcuts", required: true,
            _window.DemoModalOpen
            && !_window.SearchPopupVisible
            && _window.ActivePageKey == activeBeforeDemo
            && _window.TabCount == tabsBeforeDemo
            && _window.ModalBackgroundInert,
            $"demoOpen={_window.DemoModalOpen}; search={_window.SearchPopupVisible}; active={_window.ActivePageKey}; tabs={_window.TabCount}; inert={_window.ModalBackgroundInert}");

        allSent &= await SendChordAsync(KeyboardInput.VkEscape);
        await WaitUntilAsync(() => !_window.DemoModalOpen);
        Check("real-keyboard-demo-escape-restores-focus", required: true,
            !_window.DemoModalOpen && _window.DemoFocusRestored && _window.ModalBackgroundInteractive,
            $"demoOpen={_window.DemoModalOpen}; focusRestored={_window.DemoFocusRestored}; interactive={_window.ModalBackgroundInteractive}; focused={_window.FocusedControlName}");

        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkK);
        await WaitUntilAsync(() => _window.SearchPopupVisible && _window.GlobalSearchFocused);
        allSent &= await SendTextAsync("通知");
        await WaitUntilAsync(() => _window.SearchDemoResultCount == 1);
        allSent &= await SendChordAsync(KeyboardInput.VkEnter);
        await WaitUntilAsync(() => _window.DemoModalOpen);
        Check("demo-modal-close-button-has-focus", required: true,
            _window.DemoModalOpen && _window.IsFocusInsideDemoDialog,
            $"demoOpen={_window.DemoModalOpen}; focused={_window.FocusedControlName}");
        allSent &= await SendChordAsync(KeyboardInput.VkEnter);
        await WaitUntilAsync(() => !_window.DemoModalOpen);
        Check("real-keyboard-close-button-restores-focus", required: true,
            !_window.DemoModalOpen && _window.DemoFocusRestored && _window.ModalBackgroundInteractive,
            $"demoOpen={_window.DemoModalOpen}; focusRestored={_window.DemoFocusRestored}; interactive={_window.ModalBackgroundInteractive}");
        Check("demo-preview-zero-store-side-effects", required: true,
            string.Equals(storeBeforeDemo, SnapshotStore(_host.Options.StoreRoot), StringComparison.Ordinal),
            "store snapshot unchanged across demo preview open, modal isolation, Esc and close button");

        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkK);
        await WaitUntilAsync(() => _window.SearchPopupVisible && _window.GlobalSearchFocused);
        Check("real-keyboard-third-ctrl-k-focus", required: true,
            _window.SearchPopupVisible && _window.GlobalSearchFocused,
            $"open={_window.SearchPopupVisible}; focus={_window.GlobalSearchFocused}; queryBefore='{_window.SearchQuery}'");
        await Task.Delay(120);
        allSent &= await SendTextAsync("诊断");
        await WaitUntilAsync(() => _window.SearchRealResultCount > 0);
        Check("real-keyboard-typed-diagnostics-query", required: true,
            _window.SearchQuery == "诊断" && _window.SearchRealResultCount == 1,
            $"query='{_window.SearchQuery}'; real={_window.SearchRealResultCount}; demo={_window.SearchDemoResultCount}");
        allSent &= await SendChordAsync(KeyboardInput.VkEnter);
        await WaitUntilAsync(() => _window.ActivePageKey == HostPageKeys.Diagnostics);
        Check("real-search-enter-activates-platform-page", required: true,
            _window.ActivePageKey == HostPageKeys.Diagnostics && _window.TabCount == 1,
            $"active={_window.ActivePageKey}; tabs={_window.TabCount}; queryAtEnter=诊断");

        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkW);
        await WaitUntilAsync(() => _window.TabCount == 0);
        Check("real-keyboard-ctrl-w-final-tab", required: true,
            _window.TabCount == 0 && _window.EmptyStateVisible,
            $"tabs={_window.TabCount}; empty={_window.EmptyStateVisible}");

        await _window.CloseAllPagesForSelfTestAsync();
        var dirtyProbe = await _window.OpenNeutralProbeAsync(
            "dirty",
            "未保存草稿的中性 UI 测试页（仅自测）",
            dirty: true);
        await SettleAsync();
        Check("dirty-probe-open", required: true,
            dirtyProbe is not null && _window.TabCount == 1,
            $"tabs={_window.TabCount}");
        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkW);
        await WaitUntilAsync(() => _window.CloseDialogVisible);
        Check("real-keyboard-dirty-close-shows-confirmation", required: true,
            _window.CloseDialogVisible && _window.TabCount == 1 && _window.ModalBackgroundInert,
            $"dialog={_window.CloseDialogVisible}; tabs={_window.TabCount}; inert={_window.ModalBackgroundInert}");
        Check("dirty-dialog-focus-trapped", required: true,
            _window.IsFocusInsideCloseDialog,
            $"focusInside={_window.IsFocusInsideCloseDialog}; focused={_window.FocusedControlName}");

        var dirtyTabs = _window.TabCount;
        var dirtyActive = _window.ActivePageKey;
        var dirtyTabCycleInside = true;
        for (var i = 0; i < 3; i++)
        {
            allSent &= await SendChordAsync(KeyboardInput.VkTab);
            dirtyTabCycleInside &= _window.IsFocusInsideCloseDialog;
        }

        for (var i = 0; i < 2; i++)
        {
            allSent &= await SendChordAsync(KeyboardInput.VkShift, KeyboardInput.VkTab);
            dirtyTabCycleInside &= _window.IsFocusInsideCloseDialog;
        }

        Check("dirty-dialog-tab-and-shift-tab-cycle-inside", required: true,
            dirtyTabCycleInside && _window.IsFocusInsideCloseDialog,
            $"cycleInside={dirtyTabCycleInside}; focused={_window.FocusedControlName}");

        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkTab);
        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkK);
        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkW);
        await WaitUntilAsync(() => _window.CloseDialogVisible && !_window.SearchPopupVisible);
        Check("dirty-dialog-blocks-background-shortcuts", required: true,
            _window.CloseDialogVisible
            && !_window.SearchPopupVisible
            && _window.ActivePageKey == dirtyActive
            && _window.TabCount == dirtyTabs
            && _window.ModalBackgroundInert,
            $"dialog={_window.CloseDialogVisible}; search={_window.SearchPopupVisible}; active={_window.ActivePageKey}; tabs={_window.TabCount}; inert={_window.ModalBackgroundInert}");

        allSent &= await SendChordAsync(KeyboardInput.VkEscape);
        await WaitUntilAsync(() => !_window.CloseDialogVisible);
        Check("real-keyboard-dirty-close-cancel-keeps-page", required: true,
            !_window.CloseDialogVisible && _window.TabCount == 1,
            $"dialog={_window.CloseDialogVisible}; tabs={_window.TabCount}");
        Check("dirty-dialog-cancel-restores-focus-and-background", required: true,
            _window.CloseDialogFocusRestored && _window.ModalBackgroundInteractive,
            $"focusRestored={_window.CloseDialogFocusRestored}; interactive={_window.ModalBackgroundInteractive}; focused={_window.FocusedControlName}");
        if (dirtyProbe is not null)
            _window.MarkProbeClean(dirtyProbe);
        allSent &= await SendChordAsync(KeyboardInput.VkControl, KeyboardInput.VkW);
        await WaitUntilAsync(() => _window.TabCount == 0);
        Check("real-keyboard-clean-close-after-cancel", required: true,
            _window.TabCount == 0,
            $"tabs={_window.TabCount}");

        await _window.SetWindowSizeForSelfTestAsync(1024, 540);
        foreach (var (title, index) in LongTabTitles.Select((title, index) => (title, index)))
        {
            await _window.OpenNeutralProbeAsync($"long-{index}", title);
        }

        await SettleAsync();
        Check("long-tabs-cause-horizontal-overflow", required: true,
            _window.IsTabStripOverflowing,
            $"overflow={_window.IsTabStripOverflowing}; tabs={_window.TabCount}");
        var header = _window.InspectActiveTabHeader();
        Check("long-tab-ellipsis-and-tooltip", required: true,
            header.Found && header.HasMaxWidth && header.HasEllipsis && header.ToolTip == _window.ActiveTabTitle,
            $"found={header.Found}; maxWidth={header.HasMaxWidth}; ellipsis={header.HasEllipsis}; tooltipMatches={header.ToolTip == _window.ActiveTabTitle}");
        Check("active-long-tab-is-visible", required: true,
            _window.IsActiveTabInViewport,
            $"inViewport={_window.IsActiveTabInViewport}; active='{_window.ActiveTabTitle}'");
        AddScreenshot(CaptureScreenshot(outputDirectory, "1024x540-06-long-tabs"), "1024x540-06-long-tabs");
        await _window.CloseAllPagesForSelfTestAsync();
        await SettleAsync();

        return allSent;
    }

    private async Task<bool> EnsureForegroundAsync()
    {
        for (var i = 0; i < 12; i++)
        {
            if (_window.IsForegroundObserved)
                return true;

            _window.Activate();
            NativeWindow.TryActivate(_window);
            await Task.Delay(100);
        }

        return _window.IsForegroundObserved;
    }

    private async Task<bool> SendChordAsync(params ushort[] keys)
    {
        if (!_window.IsForegroundObserved && !await EnsureForegroundAsync())
            return false;
        if (!_window.IsForegroundObserved)
            return false;

        var sent = KeyboardInput.SendChord(keys);
        await Task.Delay(240);
        return sent;
    }

    private async Task<bool> SendTextAsync(string text)
    {
        if (!_window.IsForegroundObserved && !await EnsureForegroundAsync())
            return false;
        if (!_window.IsForegroundObserved)
            return false;

        var sent = KeyboardInput.SendText(text);
        await Task.Delay(280);
        return sent;
    }

    private async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
            await Task.Delay(50);
    }

    private async Task SettleAsync()
    {
        _window.UpdateLayout();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        await Task.Delay(120);
        _window.UpdateLayout();
    }

    private void AddScreenshot(string? path, string name)
    {
        Check($"screenshot-{name}", required: false, path is not null, path ?? "screenshot failed");
        if (path is not null)
            _screenshotPaths.Add(path);
    }

    private async Task<SecondInstanceProbe> RunSecondInstanceProbeAsync(
        string diagnosticsDirectory,
        string storeRoot,
        bool caseVariant)
    {
        var processPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Cannot determine the host executable path.");
        var startInfo = new ProcessStartInfo
        {
            FileName = processPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var entry = Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrEmpty(entry))
                throw new InvalidOperationException("Cannot determine the host assembly for the dotnet host.");
            startInfo.ArgumentList.Add(entry);
        }

        startInfo.ArgumentList.Add("--no-plugins");
        startInfo.ArgumentList.Add("--store-root");
        startInfo.ArgumentList.Add(caseVariant ? storeRoot.ToLowerInvariant() : storeRoot);
        startInfo.ArgumentList.Add("--diagnostics-dir");
        startInfo.ArgumentList.Add(diagnosticsDirectory);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the second instance.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var exited = false;
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            exited = true;
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best effort; the check below records the timeout.
            }
        }

        var output = string.Empty;
        try
        {
            output = (await process.StandardOutput.ReadToEndAsync() + await process.StandardError.ReadToEndAsync()).Trim();
        }
        catch
        {
            // Output is diagnostic only.
        }

        return new SecondInstanceProbe(
            exited,
            exited ? process.ExitCode : -1,
            output);
    }

    private async Task WaitForActivationCountAsync(int expected)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (_window.ActivationCount < expected && DateTime.UtcNow < deadline)
            await Task.Delay(50);
    }

    private void Check(string name, bool required, bool passed, string detail) =>
        _checks.Add(new HostSelfTestCheck(name, required, passed, detail));

    private static int CountLiveViews(IReadOnlyList<WeakReference<Control>> views)
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        return views.Count(view => view.TryGetTarget(out _));
    }

    private async Task WaitForUiAsync()
    {
        for (var i = 0; i < 40; i++)
        {
            if (_window.IsVisible && _window.Bounds.Width > 1)
                return;
            await Task.Delay(50);
        }
    }

    private string? CaptureScreenshot(string directory, string name)
    {
        try
        {
            var client = _window.ClientSize;
            if (client.Width < 1 || client.Height < 1)
                return null;

            var pixelSize = new PixelSize(
                (int)Math.Ceiling(client.Width),
                (int)Math.Ceiling(client.Height));
            using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
            bitmap.Render(_window);
            var path = Path.Combine(directory, name + ".png");
#pragma warning disable CS0618
            bitmap.Save(path);
#pragma warning restore CS0618
            return path;
        }
        catch (Exception ex)
        {
            _host.Diagnostics.Record("self-test", $"Screenshot failed: {ex.GetBaseException().Message}");
            return null;
        }
    }

    private static string SnapshotStore(string root)
    {
        if (!Directory.Exists(root))
            return "<missing>";

        var entries = Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path =>
            {
                var fullPath = Path.Combine(root, path);
                var isDirectory = Directory.Exists(fullPath);
                var stamp = isDirectory
                    ? Directory.GetLastWriteTimeUtc(fullPath)
                    : File.GetLastWriteTimeUtc(fullPath);
                var length = isDirectory ? -1 : new FileInfo(fullPath).Length;
                return $"{path}|{stamp:O}|{length}";
            });
        return string.Join("\n", entries);
    }

    private static int CountEntries(string snapshot) =>
        snapshot == "<missing>" || snapshot.Length == 0
            ? 0
            : snapshot.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;

    private void WriteResult(HostSelfTestResult result)
    {
        var json = JsonSerializer.Serialize(
            result,
            new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
        File.WriteAllText(_outputPath, json);
    }

    private sealed record SecondInstanceProbe(
        bool Exited,
        int ExitCode,
        string Output);
}
