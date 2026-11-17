using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaFluentUI.Controls;
using AvaloniaFluentUI.Controls.Primitives;
using AvaloniaFluentUI.Windowing;
using HIS.Portal.Host.Bootstrap;
using HIS.Portal.Host.Diagnostics;
using HIS.Portal.Host.Infrastructure;
using HIS.Portal.Host.Navigation;
using HIS.Portal.Host.Plugins;
using HIS.Portal.SDK.Routing;
using HIS.Portal.Shared;

namespace HIS.Portal.Host.Shell;

public partial class HostShellWindow : FluentWindow, IPluginViewHost
{
    private readonly HostBootstrapper _host;
    private readonly HostDiagnostics _diagnostics;
    private readonly HostTabManager _tabs;
    private readonly HostExitCoordinator _exitCoordinator;
    private readonly HostShellViewModel _viewModel;
    private readonly Dictionary<IHostPage, Control> _views = [];
    private readonly HashSet<PageKey> _closingPages = [];
    private readonly List<ShellSearchEntry> _searchEntries = [];
    private readonly List<Button> _searchButtons = [];
    private readonly DispatcherTimer _clockTimer;
    private TaskCompletionSource<CloseDecision>? _closeDialogCompletion;
    private Control? _closeDialogFocusReturn;
    private Control? _searchReturnFocus;
    private Control? _demoReturnFocus;
    private Control? _sessionReturnFocus;
    private bool _sessionReturnFocusAllowed;
    private bool _syncingTabs;
    private bool _shutdownApproved;
    private bool _shutdownInProgress;
    private bool _suppressSearchChange;
    private bool _searchOpen;
    private bool _closingSearch;
    private bool _navCollapsed;
    private bool _realGroupExpanded = true;
    private bool _demoGroupExpanded = true;
    private bool _workbenchGroupExpanded = true;
    private bool _searchFocusRestored;
    private bool _demoFocusRestored;
    private bool _closeDialogFocusRestored;
    private int _searchSelectedIndex = -1;
    private int _lastSearchRealCount;
    private int _lastSearchDemoCount;
    private int _shutdownPromptCount;
    private string? _activeDemoKey;
    private Routing.HostNavigationService? _navigation;
    private Runtime.Sessions.RuntimeSessionManager? _sessionManager;
    private string? _sealedOwnerDigest;
    private string? _pageErrorStatus;
    private bool _pageErrorVisible;
    private string _pageErrorText = string.Empty;
    private IHostPage? _pendingOpenedPage;

    public HostShellWindow(HostBootstrapper host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _diagnostics = host.Diagnostics;
        _tabs = host.Tabs;
        _exitCoordinator = host.ExitCoordinator;
        _viewModel = host.ViewModel;

        InitializeComponent();
        DataContext = _viewModel;

        // The design's 40 px custom title bar is real content: the FluentWindow template
        // supplies only the native caption buttons and the drag/resize behaviour.
        TitleBarTemplateSettings.Height = 40;
        TitleBarTemplateSettings.TitleIsVisible = false;
        TitleBarTemplateSettings.IconIsVisible = false;
        TitleBarTemplateSettings.ContentIsVisible = true;
        TitleBarTemplateSettings.ContentMargin = new Thickness(0);
        TitleBarTemplateSettings.Margin = new Thickness(0);

        _tabs.ClosePrompt = PromptCloseAsync;
        _exitCoordinator.ClosePrompt = PromptCloseAsync;
        _exitCoordinator.MandatoryAudit = AuditSealedDraftAbandonAsync;
        _tabs.PageOpened += OnPageOpened;
        _tabs.PageReleasing += OnPageReleasing;
        _tabs.PageClosed += OnPageClosed;
        _tabs.ActiveChanged += OnActiveChanged;
        _tabs.PageFailure += OnPageFailure;

        BusinessTabs.TabItemsSource = _tabs.Documents;
        BusinessTabs.SelectionChanged += OnTabSelectionChanged;
        BusinessTabs.TabCloseRequested += OnTabCloseRequested;
        BusinessTabs.TabDragStarting += OnTabDragStarting;
        BusinessTabs.TabDroppedOutside += OnTabDroppedOutside;
        DragDrop.SetAllowDrop(BusinessTabs, false);

        Closing += OnWindowClosing;
        Loaded += OnWindowLoaded;
        Opened += OnWindowOpened;
        Closed += OnWindowClosed;
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _clockTimer.Tick += (_, _) => UpdateClock();
        UpdateClock();
        UpdateShell();
        WireSessionComposition();
    }

    /// <summary>True while the opaque session mask covers the page host and shell interaction is blocked.</summary>
    public bool SessionMaskVisible => SessionMask.IsVisible;

    public bool PageHostVisible => PageHost.IsVisible;

    public bool PageSurfaceVisible => PageSurface.IsVisible;

    public bool SessionProtected => SessionMask.IsVisible;

    /// <summary>True only when the shell chrome/tabs/content can receive input (no modal mask).</summary>
    public bool IsShellInteractionEnabled => NavHost.IsEnabled && BusinessTabs.IsEnabled && PageHost.IsEnabled;

    public Runtime.Sessions.RuntimeSessionManager? SessionManager => _sessionManager;

    public string? SealedOwnerDigest => _sealedOwnerDigest;

    /// <summary>The single navigation entry used by menu/search/tab/restore/deep-link/plugin requests.</summary>
    public async Task<Routing.HostNavigationOutcome> NavigateAsync(
        Routing.NavigationEntryKind entry,
        PageKey key,
        IReadOnlyDictionary<string, string>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        Routing.HostNavigationOutcome outcome;
        try
        {
            outcome = _navigation is null
                ? new Routing.HostNavigationOutcome(
                    NavigationResult.Denied, "S4_NOT_COMPOSED", "no S4 navigation composition is attached", null)
                : await _navigation.OpenAsync(entry, key, parameters, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // HostNavigationService waits for its open gate before its own cancellation mapping
            // (HostNavigationService.cs:112). Map the cancelled request at the UI boundary: no
            // failure banner, no unobserved exception, and no clearing of an existing failure.
            _diagnostics.Record("s4", "Navigation cancelled at the shell boundary; no failure feedback.");
            return new Routing.HostNavigationOutcome(
                NavigationResult.Busy, "CANCELLED", "the navigation was cancelled", null);
        }

        if (outcome.Succeeded)
        {
            if (ClearPageError())
                SetStatus("就绪");
        }
        else if (outcome.Result is NavigationResult.Failed or NavigationResult.Denied)
        {
            ShowNavigationFailure(outcome);
        }

        return outcome;
    }

    public bool PageErrorVisible => _pageErrorVisible;

    public string PageErrorTextForSelfTest => _pageErrorText;

    public void ReportPageOpenFailure(PluginTabOpenOutcome outcome)
    {
        if (SessionMask.IsVisible)
            return;
        ShowNavigationFailure(new Routing.HostNavigationOutcome(
            NavigationResult.Failed, outcome.ReasonCode, outcome.Detail, null));
    }

    private void ShowNavigationFailure(Routing.HostNavigationOutcome outcome)
    {
        var detail = string.IsNullOrWhiteSpace(outcome.Detail)
            ? outcome.ReasonCode ?? "未知原因"
            : outcome.Detail;
        ShowOpenFailure(outcome.ReasonCode, detail);
    }

    /// <summary>
    /// The single visible failure outlet for page opens. It keeps the current page and draft,
    /// shows a short retry hint, and records the error status so an ordinary shell refresh cannot
    /// silently restore "就绪". A successful retry clears it.
    /// </summary>
    private void ShowOpenFailure(string? reasonCode, string detail)
    {
        if (SessionMask.IsVisible)
            return;

        var reason = string.IsNullOrWhiteSpace(reasonCode) ? null : reasonCode;
        var text = string.IsNullOrWhiteSpace(detail) ? reason ?? "未知原因" : detail;
        ShowPageError($"无法打开页面 · {text}，已保留当前页面，可重试。");
        _pageErrorStatus = $"打开页面失败：{text}；已保留当前页面，可重试。";
        _viewModel.SetStatus(_pageErrorStatus);
        SetStatusDot("#9D5D00");
    }

    private void WireSessionComposition()
    {
        if (_host.Security is not { } security || _host.PluginRuntime is not { } runtime)
            return;

        _sessionManager = security.Sessions;
        _sessionManager.GatesClosing += OnSessionGatesClosing;
        _sessionManager.Changed += OnSessionChanged;
        _sessionManager.FreezeRequested += OnSessionFreezeRequested;
        _sessionManager.Sealed += OnSessionSealed;
        _sessionManager.Reauthenticated += OnSessionReauthenticated;

        _navigation = new Routing.HostNavigationService(
            _tabs,
            this,
            runtime,
            _sessionManager,
            security.Gate,
            security.Leases,
            security.Boundary,
            security.Registry,
            runtime.Diagnostics,
            OpenPlatformPageAsync);
        runtime.AttachNavigation(_navigation);
        _tabs.FallbackActivator = page => _navigation.ActivateAsync(Routing.NavigationEntryKind.TabSelection, page.Key);
        _diagnostics.Record("s4", "Host navigation service attached; all route entries use the same gate.");
    }

    private void OnSessionGatesClosing(object? sender, Runtime.Sessions.SessionGateEventArgs e)
    {
        // Gates/state already deny; this only blocks shell chrome before the mask is applied.
        TryUpdateShell();
    }

    private long _lastSessionEpoch;

    private bool IsStaleSessionEvent(long eventEpoch) => eventEpoch < Volatile.Read(ref _lastSessionEpoch);

    private void OnSessionChanged(object? sender, SDK.Sessions.SessionChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            // Events are posted asynchronously; a newer session may already have replaced the one
            // this event describes. Stale expiry/freeze events must not mask or seal the new session.
            if (IsStaleSessionEvent(e.Epoch))
                return;

            if (e.CurrentState == SDK.Sessions.SessionState.Authenticated)
            {
                if (e.Epoch < Volatile.Read(ref _lastSessionEpoch))
                    return;
                Volatile.Write(ref _lastSessionEpoch, e.Epoch);
                await RestoreSealedForCurrentIdentityAsync().ConfigureAwait(true);
                HideSessionMask();
                UpdateShell();
                return;
            }

            if (e.CurrentState == SDK.Sessions.SessionState.None)
            {
                if (_sessionManager?.Current.IsInteractive == true)
                    return;
                ShowSessionMask("会话已断开", "受保护内容已隐藏。请登录后继续。");
                return;
            }

            if (_sessionManager?.Current.IsInteractive == true)
                return;

            ShowSessionMask(
                e.CurrentState == SDK.Sessions.SessionState.Locked ? "会话已锁定" : "会话已过期",
                e.CurrentState == SDK.Sessions.SessionState.Locked
                    ? "受保护内容已隐藏。解锁后会恢复当前页面；未保存的草稿会保留。"
                    : "受保护内容已隐藏。请重新登录后继续；未保存的草稿会保留。");
        });
    }

    private async Task RestoreSealedForCurrentIdentityAsync()
    {
        var principal = _sessionManager?.Current.Principal;
        if (principal is null || string.IsNullOrWhiteSpace(principal.SubjectDigest))
            return;

        // Only the exact stable identity may restore; every page is re-authorized against the current
        // authoritative route/session before it becomes visible again.
        var candidates = _tabs.SealedPages(principal.SubjectDigest)
            .Where(page => page is Plugins.PluginHostPageAdapter adapter && adapter.MatchesIdentity(principal))
            .ToArray();
        var allowed = new HashSet<IHostPage>();
        foreach (var page in candidates)
        {
            if (_navigation is not null && await _navigation.ReauthorizeAsync(page.Key).ConfigureAwait(true))
                allowed.Add(page);
            else
                _diagnostics.Record("s4", $"Sealed page '{page.Key}' stays sealed: current route authorization denied.");
        }

        if (allowed.Count > 0)
        {
            var restored = await _tabs.RestoreSealedPagesAsync(principal.SubjectDigest, allowed.Contains).ConfigureAwait(true);
            _diagnostics.Record("s4", $"Restored {restored.Count} sealed page(s) for the re-authenticated identity.");
        }

        foreach (var page in _tabs.Documents.OfType<Plugins.PluginHostPageAdapter>())
            page.OnSessionReauthenticated();

        _sealedOwnerDigest = null;
    }

    private void OnSessionFreezeRequested(object? sender, Runtime.Sessions.SessionGateEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (IsStaleSessionEvent(e.Next.Epoch) || _sessionManager?.Current.IsInteractive == true)
                return;

            foreach (var page in _tabs.Documents.OfType<Plugins.PluginHostPageAdapter>())
                page.OnSessionInvalidated();
            ShowSessionMask("会话已冻结", "受保护内容已隐藏。请重新登录；未保存的草稿已标记为保存失败，可显式重试。");
        });
    }

    private async void OnSessionSealed(object? sender, Runtime.Sessions.SessionSealedEventArgs e)
    {
        try
        {
            _sealedOwnerDigest = e.SealedPrincipal.SubjectDigest;
            var identityFingerprint = e.SealedPrincipal.IdentityFingerprint;
            var sealedPages = await _tabs.SealPagesAsync(_sealedOwnerDigest).ConfigureAwait(true);
            foreach (var page in sealedPages)
            {
                if (page is Plugins.PluginHostPageAdapter adapter)
                {
                    // Seal only the pages that really belong to the sealed identity.
                    if (string.Equals(adapter.OwnerIdentityFingerprint, identityFingerprint, StringComparison.Ordinal))
                        adapter.Seal();
                }
                else if (page is Navigation.ISealableHostPage sealable)
                {
                    sealable.Seal();
                }
            }

            ShowSessionMask("已切换身份", "上一身份的标签和草稿已在当前进程中封存，当前身份不可见。使用原身份重新登录后可恢复。");
            _diagnostics.Record("s4", $"Sealed {sealedPages.Count} page(s) for identity {_sealedOwnerDigest}.");
            UpdateShell();
        }
        catch (Exception ex)
        {
            _diagnostics.Record("s4", "Sealing failed: " + ex.GetBaseException().Message);
        }
    }

    private void OnSessionReauthenticated(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await RestoreSealedForCurrentIdentityAsync().ConfigureAwait(true);
                HideSessionMask();
                UpdateShell();
            }
            catch (Exception ex)
            {
                _diagnostics.Record("s4", "Restoring sealed pages failed: " + ex.GetBaseException().Message);
            }
        });
    }

    /// <summary>
    /// Mandatory audit for abandoning a sealed/expired draft. A missing composition, failed write or
    /// timeout returns false so the exit is cancelled and the draft is kept.
    /// </summary>
    private async ValueTask<bool> AuditSealedDraftAbandonAsync(IHostPage page, string reason)
    {
        if (_host.Security is not { } security)
            return false;

        try
        {
            var session = security.Sessions.Current;
            var record = new Runtime.Security.AuditRecord
            {
                AuditId = "audit-" + Guid.NewGuid().ToString("N"),
                TimestampUtc = DateTimeOffset.UtcNow,
                CorrelationId = Runtime.Security.AuditHash.SafeCorrelation(Guid.NewGuid().ToString("N")),
                SessionIdHash = Runtime.Sessions.SessionDigest.Of(session.SessionId),
                UserIdHash = page.OwnerSubjectDigest ?? session.Principal?.SubjectDigest ?? "anonymous",
                PluginId = page.Key.PluginId.Value,
                PluginVersion = null,
                Capability = "session.abandon",
                Resource = Runtime.Security.AuditHash.OpaqueResource(page.Key.ToString()),
                Decision = Runtime.Security.S4AuditDecisions.Allow,
                ReasonCode = reason,
                ActorType = Runtime.Security.S4AuditActorTypes.User,
            };
            var write = await security.Audit.AppendAsync(record, CancellationToken.None).ConfigureAwait(true);
            return write.Written;
        }
        catch
        {
            return false;
        }
    }

    private void ShowSessionMask(string title, string detail)
    {
        var focusedBeforeMask = FocusManager?.GetFocusedElement() as Control;
        var focusedTopLevel = focusedBeforeMask is null ? null : TopLevel.GetTopLevel(focusedBeforeMask);
        var focusWasInOverlayOrPopup = focusedBeforeMask is not null
            && (!ReferenceEquals(focusedTopLevel, this)
                || IsWithin(focusedBeforeMask, DemoOverlay)
                || IsWithin(focusedBeforeMask, CloseDialogOverlay));

        // A cancel here only closes the modal prompt; it never saves, discards or exits.
        if (CloseDialogOverlay.IsVisible)
            CompleteCloseDialog(CloseDecision.Cancel);
        if (DemoOverlay.IsVisible)
            CloseDemoPreview(restoreFocus: false);
        if (_searchOpen)
            CloseSearch(restoreFocus: false);

        _sessionReturnFocus = focusWasInOverlayOrPopup ? null : focusedBeforeMask;
        _sessionReturnFocusAllowed = !string.Equals(title, "已切换身份", StringComparison.Ordinal);
        SessionFocusRestored = false;

        SessionMaskTitle.Text = title;
        SessionMaskDetail.Text = detail;
        SessionMaskStateText.Text = $"当前真实会话状态：{title}";
        // Do not merely paint over protected workspace content: remove every content surface
        // (page host, page surface and welcome empty state) from rendering while the real session
        // is frozen/sealed. The controls and their drafts stay mounted for the original
        // re-authentication path.
        PageHost.IsVisible = false;
        PageSurface.IsVisible = false;
        EmptyState.IsVisible = false;
        SessionMask.IsVisible = true;
        SessionMask.Focus();
        Classes.Add("session-locked");
        ClearPageError();
        SetStatusDot("#9D5D00");
        _viewModel.SetStatus("会话已冻结 · 受保护内容已封存");
        SetShellInteractionEnabled(false);
        _diagnostics.Record("s4", "Session mask shown: " + title);
    }

    private void HideSessionMask()
    {
        SessionMask.IsVisible = false;
        Classes.Remove("session-locked");
        SetStatusDot("#0F7B0F");
        _viewModel.SetStatus("就绪");
        UpdateShell();

        var preferred = _sessionReturnFocusAllowed ? _sessionReturnFocus : null;
        SessionFocusRestored = RestoreFocus(preferred, NavWorkspace, BusinessTabs, GlobalSearchBox);
        _sessionReturnFocus = null;
        _sessionReturnFocusAllowed = false;
        _diagnostics.Record("s4", "Session mask hidden.");
    }

    public int TabCount => _tabs.Documents.Count;

    public int TabStripItemCount => BusinessTabs.TabItems.Count;

    public int PageHostViewCount => PageHost.ViewCount;

    public int PageHostChildCount => PageHost.ChildCount;

    public int RegisteredViewCount => _views.Count;

    public int VisiblePageHostViewCount => PageHost.Children.Count(child => child.IsVisible);

    public bool EmptyStateVisible => EmptyState.IsVisible;

    public int ActivationCount => _diagnostics.ActivationRequestCount;

    public int ShutdownPromptCount => _shutdownPromptCount;

    public bool IsForegroundObserved => NativeWindow.IsForegroundProcess(Environment.ProcessId);

    public IntPtr NativeHandle => NativeWindow.TryGetHandle(this);

    public bool SearchPopupVisible => SearchPopupLayer.IsOpen;

    public bool DemoPreviewVisible => DemoOverlay.IsVisible;

    public bool SessionFocusRestored { get; private set; }

    public Control? FocusedElementForSelfTest => FocusManager?.GetFocusedElement() as Control;

    public string FocusedElementNameForSelfTest => FocusedElementForSelfTest?.Name ?? string.Empty;

    public bool OpenDemoPreviewForSelfTest(string key)
    {
        if (SessionMask.IsVisible)
            return false;
        OpenDemoPreview(key, NavWorkspace);
        return DemoOverlay.IsVisible;
    }

    public bool OpenClosePromptForSelfTest()
    {
        if (SessionMask.IsVisible || BusinessTabs.SelectedItem is not IHostPage page)
            return false;
        _ = PromptCloseAsync(page);
        return CloseDialogOverlay.IsVisible;
    }

    public bool OpenExitPromptForSelfTest()
    {
        if (SessionMask.IsVisible || BusinessTabs.SelectedItem is not IHostPage page)
            return false;
        _ = PromptCloseAsync(page, forExit: true);
        return CloseDialogOverlay.IsVisible;
    }

    public void CancelClosePromptForSelfTest() => CompleteCloseDialog(CloseDecision.Cancel);

    public bool GlobalSearchFocused => GlobalSearchBox.IsFocused;

    public bool SearchFocusRestored => _searchFocusRestored;

    public bool DemoFocusRestored => _demoFocusRestored;

    public bool CloseDialogFocusRestored => _closeDialogFocusRestored;

    public string SearchQuery => GlobalSearchBox.Text ?? string.Empty;

    public int SearchRealResultCount => _lastSearchRealCount;

    public int SearchDemoResultCount => _lastSearchDemoCount;

    public bool NavCollapsed => _navCollapsed;

    public double NavWidth => NavHost.Width;

    public string? ActiveDemoKey => _activeDemoKey;

    public bool IsTabDragDisabled =>
        !BusinessTabs.CanReorderTabs && !DragDrop.GetAllowDrop(BusinessTabs);

    public PageKey? ActivePageKey => _tabs.Active?.Key;

    public string BreadcrumbText => $"{_viewModel.BreadcrumbSection} / {_viewModel.BreadcrumbDetail}";

    public Control? GetMountedView(PageKey key) => PageHost.GetView(key);

    /// <summary>Registers the plugin view before the tab manager raises PageOpened.</summary>
    public void PreparePluginView(IHostPage page, Control view)
    {
        // Registering the view is not a successful open: the route commit and activation still
        // follow, and both can fail/roll back. The previous failure is cleared only at the real
        // success outlets (activation of the new page, or Shell.NavigateAsync success).
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(view);
        if (_views.ContainsKey(page))
            throw new InvalidOperationException($"A view for '{page.Key}' is already registered.");
        _views[page] = view;
    }

    /// <summary>Removes and disposes a plugin view that was registered but never mounted.</summary>
    public void AbandonPluginView(IHostPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        if (!_views.Remove(page, out var view))
            return;

        try
        {
            (view as IDisposable)?.Dispose();
        }
        catch (Exception ex)
        {
            _diagnostics.Record("view", $"Abandoning plugin view failed: {ex.GetBaseException().Message}");
        }
    }

    public HostDiagnostics Diagnostics => _diagnostics;

    public async Task<IHostPage?> OpenWorkspaceAsync() =>
        await OpenPlatformPageAsync(HostPageKeys.Workspace).ConfigureAwait(true);

    public async Task<IHostPage?> OpenDiagnosticsAsync() =>
        await OpenPlatformPageAsync(HostPageKeys.Diagnostics).ConfigureAwait(true);

    public async Task<bool> ActivatePageAsync(PageKey key)
    {
        if (string.Equals(key.PluginId.Value, "host", StringComparison.Ordinal))
        {
            var platform = _tabs.Find(key);
            return platform is not null && await _tabs.ActivateAsync(platform).ConfigureAwait(true);
        }

        if (_navigation is null)
            return false;

        var activated = await _navigation.ActivateAsync(Routing.NavigationEntryKind.TabSelection, key).ConfigureAwait(true);
        if (!activated)
            RestoreSelectionToActive();
        return activated;
    }

    /// <summary>
    /// Performs the same tab-selection path as a mouse click on the tab strip. Returns false when the
    /// page does not exist; the resulting selection event still goes through the activation entry.
    /// </summary>
    public bool SelectTab(PageKey key)
    {
        var page = _tabs.Find(key);
        if (page is null)
            return false;
        BusinessTabs.SelectedItem = page;
        return true;
    }

    /// <summary>Runs the same keyboard tab-cycle path used by Ctrl+Tab / Ctrl+Shift+Tab.</summary>
    public void CycleTabsForTest(bool backwards = false) => CycleTabs(backwards);

    private void RestoreSelectionToActive()
    {
        _syncingTabs = true;
        try
        {
            BusinessTabs.SelectedItem = _tabs.Active;
        }
        finally
        {
            _syncingTabs = false;
        }
    }

    public async Task<IHostPage?> OpenPlatformPageAsync(PageKey key)
    {
        if (_shutdownInProgress || _shutdownApproved)
            return null;

        var existing = _tabs.Find(key);
        if (existing is not null)
        {
            await _tabs.ActivateAsync(existing).ConfigureAwait(true);
            return existing;
        }

        HostPageViewDescriptor descriptor;
        try
        {
            descriptor = key == HostPageKeys.Diagnostics
                ? _host.Pages.CreateDiagnostics()
                : key == HostPageKeys.Workspace
                    ? _host.Pages.CreateWorkspace()
                    : throw new ArgumentOutOfRangeException(nameof(key), key, "Unknown platform page.");
        }
        catch (Exception ex)
        {
            _diagnostics.RecordPageOpenFailure(key.ToString(), ex.GetBaseException().Message);
            ShowOpenFailure("PlatformPageMissing", "未找到该页面");
            return null;
        }

        _views[descriptor.Page] = descriptor.View;
        if (descriptor.View is WorkspaceView workspaceView)
        {
            workspaceView.OpenDiagnosticsRequested += OnWorkspaceOpenDiagnosticsRequested;
        }
        try
        {
            var result = await _tabs.OpenAsync(descriptor.Page).ConfigureAwait(true);
            if (result == HostPageOpenResult.Opened)
                return descriptor.Page;

            _views.Remove(descriptor.Page);
            (descriptor.View as IDisposable)?.Dispose();
            return result == HostPageOpenResult.Activated ? _tabs.Find(key) : null;
        }
        catch (Exception ex)
        {
            _views.Remove(descriptor.Page);
            (descriptor.View as IDisposable)?.Dispose();
            _diagnostics.RecordPageOpenFailure(key.ToString(), ex.GetBaseException().Message);
            ShowOpenFailure("PlatformPageMountFailed", ex.GetBaseException().Message);

            var opened = _tabs.Find(key);
            if (opened is not null)
            {
                try
                {
                    await _tabs.TryCloseAsync(opened, CloseDecision.Discard).ConfigureAwait(true);
                }
                catch (Exception rollbackException)
                {
                    _diagnostics.Record(
                        "page",
                        $"Rollback after mount failure also failed: {rollbackException.GetBaseException().Message}");
                }
            }

            return null;
        }
    }

    public async Task<bool> ClosePageAsync(IHostPage page)
    {
        if (_shutdownInProgress || _shutdownApproved || !page.CanClose || !_closingPages.Add(page.Key))
            return false;

        try
        {
            return await _tabs.TryCloseAsync(page).ConfigureAwait(true);
        }
        finally
        {
            _closingPages.Remove(page.Key);
            UpdateShell();
        }
    }

    /// <summary>Real Hwnd activation path used by the secondary-instance signal.</summary>
    public bool ActivateFromSecondInstance()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ActivateFromSecondInstance());
            return false;
        }

        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        Show();
        Activate();
        var win32Accepted = NativeWindow.TryActivate(this);
        _diagnostics.RecordActivationRequest();
        _diagnostics.Record(
            "activation",
            $"Window activated; Win32SetForeground={win32Accepted}; foregroundObserved={IsForegroundObserved}");
        UpdateShell();
        return true;
    }

    public void CloseForSelfTest()
    {
        _shutdownApproved = true;
        Close();
    }

    private void OnWindowLoaded(object? sender, RoutedEventArgs e)
    {
        FitWindowToWorkingArea();
        ConfigureTabDragSafety();
        UpdateClock();
        ApplyResponsiveLayout(ClientSize.Width, ClientSize.Height);
        BusinessTabs.Focus();
        _clockTimer.Start();
        UpdateShell();
    }

    private void OnWindowOpened(object? sender, EventArgs e) =>
        ApplyResponsiveLayout(ClientSize.Width, ClientSize.Height);

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _clockTimer.Stop();
        _tabs.PageOpened -= OnPageOpened;
        _tabs.PageReleasing -= OnPageReleasing;
        _tabs.PageClosed -= OnPageClosed;
        _tabs.ActiveChanged -= OnActiveChanged;
        _tabs.PageFailure -= OnPageFailure;
        BusinessTabs.SelectionChanged -= OnTabSelectionChanged;
        BusinessTabs.TabCloseRequested -= OnTabCloseRequested;
        BusinessTabs.TabDragStarting -= OnTabDragStarting;
        BusinessTabs.TabDroppedOutside -= OnTabDroppedOutside;

        if (_sessionManager is not null)
        {
            _sessionManager.GatesClosing -= OnSessionGatesClosing;
            _sessionManager.Changed -= OnSessionChanged;
            _sessionManager.FreezeRequested -= OnSessionFreezeRequested;
            _sessionManager.Sealed -= OnSessionSealed;
            _sessionManager.Reauthenticated -= OnSessionReauthenticated;
        }
    }

    private void FitWindowToWorkingArea()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is null)
            return;

        var scale = RenderScaling > 0 ? RenderScaling : 1;
        var working = screen.WorkingArea;
        var maxWidth = Math.Max(MinWidth, working.Width / scale - 12);
        var maxHeight = Math.Max(MinHeight, working.Height / scale - 12);
        if (Width <= maxWidth && Height <= maxHeight)
            return;

        var targetWidth = Math.Min(Width, maxWidth);
        var targetHeight = Math.Min(Height, maxHeight);
        var left = working.X / scale + (working.Width / scale - targetWidth) / 2;
        var top = working.Y / scale + (working.Height / scale - targetHeight) / 2;
        Width = targetWidth;
        Height = targetHeight;
        Position = new PixelPoint(
            (int)Math.Round(left * scale),
            (int)Math.Round(top * scale));
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            e.Handled = true;
            return;
        }

        BeginMoveDrag(e);
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 1 && e.NewSize.Height > 1)
            ApplyResponsiveLayout(e.NewSize.Width, e.NewSize.Height);
    }

    private void ApplyResponsiveLayout(double width, double height)
    {
        ClockPanel.IsVisible = width >= 1120;
        NavBottom.IsVisible = height >= 600 && !_navCollapsed;
        QuickEntryButton.IsVisible = width >= 1180;
        NotificationButton.IsVisible = width >= 1080;
        IdentityButton.IsVisible = width >= 1000;
        TitleBarSearch.Width = Math.Max(220, Math.Min(300, width - 700));

        SearchPopup.Width = Math.Max(420, Math.Min(480, width - 80));
        SearchPopup.MaxHeight = Math.Max(280, Math.Min(500, height - 60));
        DemoDialog.Width = Math.Max(460, Math.Min(540, width - 80));
        DemoDialog.MaxHeight = Math.Max(320, Math.Min(540, height - 70));
    }

    private void UpdateClock()
    {
        var now = DateTime.Now;
        var culture = CultureInfo.GetCultureInfo("zh-CN");
        HeaderClockText.Text = now.ToString("HH:mm", culture);
        HeaderDateText.Text = now.ToString("MM-dd ddd", culture);

        // Idle expiry: the 15 s shell tick proactively evaluates the injected clock, so a session past
        // its ExpiresAt freezes even without a navigation/capability call.
        try
        {
            _sessionManager?.Evaluate();
        }
        catch (Exception ex)
        {
            _diagnostics.Record("s4", "Idle session expiry evaluation failed: " + ex.GetBaseException().Message);
        }
    }

    private async void OnOpenWorkspaceClick(object? sender, RoutedEventArgs e)
    {
        DismissSearchForNavigation();
        await OpenWorkspaceAsync();
    }

    private async void OnOpenDiagnosticsClick(object? sender, RoutedEventArgs e)
    {
        DismissSearchForNavigation();
        await OpenDiagnosticsAsync();
    }

    private async void OnWorkspaceOpenDiagnosticsRequested(object? sender, EventArgs e)
    {
        await OpenDiagnosticsAsync();
    }

    private void OnPageOpened(object? sender, HostPageEventArgs e)
    {
        if (!_views.TryGetValue(e.Page, out var view))
        {
            _diagnostics.RecordPageOpenFailure(e.Page.Key.ToString(), "No view was registered for the page.");
            throw new InvalidOperationException($"No view was registered for page '{e.Page.Key}'.");
        }

        PageHost.Add(e.Page, view);
        _diagnostics.RecordPageOpened(e.Page.Key.ToString());
        // Registered by the commit/open path, but not necessarily activated yet. The error is
        // cleared only when this exact page becomes active (activation succeeded).
        _pendingOpenedPage = e.Page;
        UpdateShell();
    }

    private void OnPageReleasing(object? sender, HostPageEventArgs e)
    {
        if (ReferenceEquals(_pendingOpenedPage, e.Page))
            _pendingOpenedPage = null;
        try
        {
            PageHost.Remove(e.Page);
        }
        catch (Exception ex)
        {
            _diagnostics.Record("page", $"Removing mounted view failed: {ex.GetBaseException().Message}");
        }
        finally
        {
            _views.Remove(e.Page);
        }

        TryUpdateShell();
    }

    private void OnPageClosed(object? sender, HostPageEventArgs e)
    {
        if (ReferenceEquals(_pendingOpenedPage, e.Page))
            _pendingOpenedPage = null;
        _diagnostics.RecordPageClosed(e.Page.Key.ToString());
        _diagnostics.RecordPageReleased(e.Page.Key.ToString());
        TryUpdateShell();
    }

    private void OnPageFailure(object? sender, HostPageFailureEventArgs e)
    {
        _diagnostics.Record(
            "page",
            $"Page cleanup failure ({e.Phase}) for '{e.Page.Key}': {e.Exception.Message}");
    }

    private void TryUpdateShell()
    {
        try
        {
            UpdateShell();
        }
        catch (Exception ex)
        {
            _diagnostics.Record("page", $"Shell update after page cleanup failed: {ex.GetBaseException().Message}");
        }
    }

    private void OnActiveChanged(object? sender, EventArgs e)
    {
        PageHost.SetActive(_tabs.Active);

        // Activation is the first point where a newly opened page is really usable. Only then may
        // an older failure be cleared; pre-registration, Busy, cancellation and rollback all leave
        // it untouched. Clear only for the page that just went through PageOpened, so an ordinary
        // tab switch never hides an unresolved failure.
        if (_pendingOpenedPage is { } pending)
        {
            if (ReferenceEquals(_tabs.Active, pending) && _tabs.Find(pending.Key) is not null)
            {
                _pendingOpenedPage = null;
                if (ClearPageError())
                    SetStatus("就绪");
            }
            else if (_tabs.Find(pending.Key) is null)
            {
                _pendingOpenedPage = null;
            }
        }

        UpdateShell();
    }

    private async void OnTabSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingTabs || _shutdownInProgress || _shutdownApproved || SessionMask.IsVisible || BusinessTabs.SelectedItem is not IHostPage page)
            return;

        try
        {
            if (!await ActivatePageAsync(page.Key).ConfigureAwait(true))
                RestoreSelectionToActive();
        }
        catch (Exception ex)
        {
            _diagnostics.Record("page", $"Activation failed: {ex.GetBaseException().Message}");
            RestoreSelectionToActive();
        }
    }

    private async void OnTabCloseRequested(object? sender, TabViewTabCloseRequestedEventArgs e)
    {
        var page = e.Item as IHostPage ?? e.Tab.Tag as IHostPage;
        if (page is not null)
            await ClosePageAsync(page);
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_shutdownApproved)
            return;

        e.Cancel = true;
        if (_shutdownInProgress || _closeDialogCompletion is not null)
            return;

        _shutdownInProgress = true;
        Dispatcher.UIThread.Post(async () => await RunShutdownAsync());
    }

    private async Task RunShutdownAsync()
    {
        PageHost.IsEnabled = false;
        var approved = false;
        try
        {
            approved = await ConfirmAndReleaseAllPagesAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _diagnostics.Record("exit", $"Shutdown failed: {ex.GetBaseException()}");
            SetStatus($"退出失败：{ex.GetBaseException().Message}");
        }
        finally
        {
            _shutdownInProgress = false;
            if (!approved)
                PageHost.IsEnabled = true;
        }

        if (!approved)
        {
            UpdateShell();
            return;
        }

        _shutdownApproved = true;

        if (_host.PluginRuntime is { } pluginRuntime)
        {
            try
            {
                await pluginRuntime.StopAllAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                _diagnostics.Record("exit", $"Plugin stop/unload failed: {ex.GetBaseException().Message}");
            }
        }

        Close();
    }

    private async Task<bool> ConfirmAndReleaseAllPagesAsync()
    {
        var approved = await _exitCoordinator
            .ConfirmAndReleaseAllPagesAsync(CancellationToken.None)
            .ConfigureAwait(true);

        _diagnostics.Record(
            "exit",
            approved
                ? "Exit confirmed; all pages released."
                : "Exit cancelled or a save failed; no page was released.");
        if (!approved)
            SetStatus("退出已取消或保存失败；页面与草稿保持不变。");
        return approved;
    }

    private Task<CloseDecision> PromptCloseAsync(IHostPage page) =>
        PromptCloseAsync(page, forExit: false);

    private Task<CloseDecision> PromptCloseAsync(IHostPage page, bool forExit)
    {
        if (SessionMask.IsVisible)
            return Task.FromResult(CloseDecision.Cancel);
        if (!Dispatcher.UIThread.CheckAccess())
            throw new InvalidOperationException("The close prompt must run on the UI thread.");

        _shutdownPromptCount += forExit ? 1 : 0;
        _closeDialogFocusReturn = FocusManager?.GetFocusedElement() as Control ?? BusinessTabs;
        _closeDialogFocusRestored = false;
        CloseDialogTitle.Text = forExit ? "退出前确认" : "关闭页面前确认";
        CloseDialogDetail.Text = page.Title;
        CloseDialogPageKey.Text = page.Key.ToString();
        CloseDialogMessage.Text =
            "该页面有未保存的草稿。关闭后，未保存的编辑将无法恢复。";
        SetShellInteractionEnabled(false);
        CloseDialogOverlay.IsVisible = true;
        DialogSaveButton.Focus();

        _closeDialogCompletion = new TaskCompletionSource<CloseDecision>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        return _closeDialogCompletion.Task;
    }

    private void OnDialogCancelClick(object? sender, RoutedEventArgs e) =>
        CompleteCloseDialog(CloseDecision.Cancel);

    private void OnDialogDiscardClick(object? sender, RoutedEventArgs e) =>
        CompleteCloseDialog(CloseDecision.Discard);

    private void OnDialogSaveClick(object? sender, RoutedEventArgs e) =>
        CompleteCloseDialog(CloseDecision.Save);

    private void CompleteCloseDialog(CloseDecision decision)
    {
        var completion = _closeDialogCompletion;
        _closeDialogCompletion = null;
        CloseDialogOverlay.IsVisible = false;
        SetShellInteractionEnabled(!DemoOverlay.IsVisible && !SessionMask.IsVisible);
        var focusReturn = _closeDialogFocusReturn;
        _closeDialogFocusReturn = null;
        _closeDialogFocusRestored = RestoreFocus(focusReturn, BusinessTabs, NavWorkspace, GlobalSearchBox);
        completion?.TrySetResult(decision);
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (SessionMask.IsVisible)
        {
            // The mask is a true modal boundary: no shell shortcut, tab switch, close or navigation
            // may reach the protected content while the session is frozen/sealed.
            e.Handled = true;
            return;
        }

        if (CloseDialogOverlay.IsVisible)
        {
            if (e.Key == Key.Escape)
            {
                CompleteCloseDialog(CloseDecision.Cancel);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Tab)
            {
                CycleFocusWithin(CloseDialogOverlay, backwards: (e.KeyModifiers & KeyModifiers.Shift) != 0);
                e.Handled = true;
                return;
            }

            if ((e.KeyModifiers & KeyModifiers.Control) != 0)
            {
                // Modal boundary: global tab/search/close shortcuts must not reach the shell.
                e.Handled = true;
            }
            return;
        }

        if (DemoOverlay.IsVisible)
        {
            if (e.Key == Key.Escape)
            {
                CloseDemoPreview(restoreFocus: true);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Tab)
            {
                CycleFocusWithin(DemoDialog, backwards: (e.KeyModifiers & KeyModifiers.Shift) != 0);
                e.Handled = true;
                return;
            }

            if ((e.KeyModifiers & KeyModifiers.Control) != 0)
            {
                // Modal boundary: Ctrl+K / Ctrl+W / Ctrl+Tab / Shift+Ctrl+Tab are consumed here.
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Escape && _searchOpen)
        {
            CloseSearch(restoreFocus: true);
            e.Handled = true;
            return;
        }

        if (_searchOpen && (e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            if (e.Key == Key.K)
            {
                GlobalSearchBox.Focus();
                GlobalSearchBox.SelectAll();
                e.Handled = true;
                return;
            }

            if (e.Key is Key.Tab or Key.W)
            {
                // The search popup is an overlay: keep tab switching and tab closing in the shell
                // until the user dismisses it.
                e.Handled = true;
                return;
            }
        }

        if ((e.KeyModifiers & KeyModifiers.Control) == 0)
            return;

        if (e.Key == Key.K)
        {
            OpenSearch();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Tab)
        {
            CycleTabs(backwards: (e.KeyModifiers & KeyModifiers.Shift) != 0);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.W)
        {
            CloseActivePage();
            e.Handled = true;
        }
    }

    private void CycleTabs(bool backwards)
    {
        if (_tabs.Documents.Count < 2 || _shutdownInProgress || _shutdownApproved)
            return;

        if (_searchOpen)
            CloseSearch(restoreFocus: false);

        var currentIndex = _tabs.Active is null ? -1 : _tabs.Documents.IndexOf(_tabs.Active);
        var nextIndex = backwards
            ? (currentIndex <= 0 ? _tabs.Documents.Count - 1 : currentIndex - 1)
            : (currentIndex + 1) % _tabs.Documents.Count;
        _ = ActivateByIndexAsync(nextIndex);
    }

    private async Task ActivateByIndexAsync(int index)
    {
        if (index < 0 || index >= _tabs.Documents.Count)
            return;

        try
        {
            if (!await ActivatePageAsync(_tabs.Documents[index].Key).ConfigureAwait(true))
                RestoreSelectionToActive();
        }
        catch (Exception ex)
        {
            _diagnostics.Record("page", $"Keyboard activation failed: {ex.GetBaseException().Message}");
            RestoreSelectionToActive();
        }
    }

    private async void CloseActivePage()
    {
        if (_shutdownInProgress || _shutdownApproved || DemoOverlay.IsVisible || CloseDialogOverlay.IsVisible)
            return;

        var active = _tabs.Active;
        if (active is null || !active.CanClose)
            return;

        await ClosePageAsync(active);
    }

    private void OnSearchBoxPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_shutdownInProgress || _shutdownApproved || DemoOverlay.IsVisible || CloseDialogOverlay.IsVisible)
            return;

        OpenSearch();
    }

    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                CloseSearch(restoreFocus: true);
                e.Handled = true;
                break;
            case Key.Enter:
                _ = ActivateSelectedSearchEntryAsync();
                e.Handled = true;
                break;
            case Key.Down:
                MoveSearchSelection(1);
                e.Handled = true;
                break;
            case Key.Up:
                MoveSearchSelection(-1);
                e.Handled = true;
                break;
        }
    }

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_suppressSearchChange || !_searchOpen)
            return;

        RebuildSearchResults();
    }

    private void OpenSearch()
    {
        if (_searchOpen || _shutdownInProgress || _shutdownApproved || DemoOverlay.IsVisible
            || SessionMask.IsVisible)
            return;

        _searchReturnFocus = FocusManager?.GetFocusedElement() as Control ?? BusinessTabs;
        if (ReferenceEquals(_searchReturnFocus, GlobalSearchBox))
            _searchReturnFocus = BusinessTabs;
        _searchOpen = true;
        _searchFocusRestored = false;
        SearchPopupLayer.PlacementTarget = TitleBarSearch;
        SearchPopupLayer.HorizontalOffset = 0;
        SearchPopupLayer.VerticalOffset = -28;
        SearchDim.IsVisible = true;
        SearchPopupLayer.IsOpen = true;
        _viewModel.SetStatus("全局搜索已打开");
        RebuildSearchResults();
    }

    private void OnSearchPopupOpened(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!_searchOpen)
                    return;

                GlobalSearchBox.Focus();
                GlobalSearchBox.SelectAll();
            },
            DispatcherPriority.Input);
    }

    private void OnSearchPopupClosed(object? sender, EventArgs e)
    {
        if (_closingSearch || !_searchOpen)
            return;

        CloseSearch(restoreFocus: true);
    }

    private void CloseSearch(bool restoreFocus)
    {
        if (_closingSearch)
            return;

        if (!_searchOpen && !SearchPopupLayer.IsOpen)
            return;

        _closingSearch = true;
        try
        {
            var focusReturn = _searchReturnFocus;
            _searchOpen = false;
            SearchPopupLayer.IsOpen = false;
            SearchDim.IsVisible = false;
            _searchEntries.Clear();
            _searchButtons.Clear();
            _searchSelectedIndex = -1;
            _lastSearchRealCount = 0;
            _lastSearchDemoCount = 0;
            SearchCountText.Text = "0 项";
            _suppressSearchChange = true;
            try
            {
                GlobalSearchBox.Text = string.Empty;
            }
            finally
            {
                _suppressSearchChange = false;
            }

            SearchResultsPanel.Children.Clear();
            _searchReturnFocus = null;
            _viewModel.SetStatus("就绪");
            if (!restoreFocus)
                return;

            _searchFocusRestored = RestoreFocus(focusReturn, BusinessTabs, NavWorkspace, GlobalSearchBox);
        }
        finally
        {
            _closingSearch = false;
        }
    }

    private void DismissSearchForNavigation()
    {
        if (_searchOpen)
            CloseSearch(restoreFocus: false);
    }

    private void RebuildSearchResults()
    {
        var results = ShellSearchIndex.Search(GlobalSearchBox.Text);
        _searchEntries.Clear();
        _searchEntries.AddRange(results.All);
        _lastSearchRealCount = results.RealPages.Count;
        _lastSearchDemoCount = results.DemoPreviews.Count;
        _searchSelectedIndex = _searchEntries.Count == 0 ? -1 : 0;
        SearchCountText.Text = $"{_searchEntries.Count} 项";

        SearchResultsPanel.Children.Clear();
        _searchButtons.Clear();

        if (_lastSearchRealCount > 0)
        {
            AddSearchGroupHeader("可用页面", "打开或激活标签", accent: true, hatch: false);
            foreach (var entry in results.RealPages)
                AddSearchButton(entry);
        }

        if (_lastSearchDemoCount > 0)
        {
            AddSearchGroupHeader(
                DemoShellPreview.Marker,
                "仅打开预览弹层",
                accent: false,
                hatch: true,
                topMargin: _lastSearchRealCount > 0 ? 6 : 0);
            foreach (var entry in results.DemoPreviews)
                AddSearchButton(entry);
        }

        if (_searchEntries.Count == 0)
            SearchResultsPanel.Children.Add(BuildSearchEmptyState());

        UpdateSearchSelectionVisuals();
    }

    private void AddSearchGroupHeader(string title, string hint, bool accent, bool hatch, double topMargin = 0)
    {
        var grid = new Grid
        {
            Margin = new Thickness(8, 8 + topMargin, 8, 4),
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"),
        };

        Control marker = hatch
            ? new HatchSurface
            {
                Width = 9,
                Height = 9,
                LineColor = Color.Parse("#577B4B94"),
                VerticalAlignment = VerticalAlignment.Center,
            }
            : new Border
            {
                Width = 3,
                Height = 10,
                CornerRadius = new CornerRadius(2),
                Background = new SolidColorBrush(Color.Parse("#0B6E6E")),
                VerticalAlignment = VerticalAlignment.Center,
            };
        grid.Children.Add(marker);

        var label = new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(6, 0, 0, 0),
            Foreground = new SolidColorBrush(Color.Parse(accent ? "#182322" : "#7B4B94")),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);

        var hintText = new TextBlock
        {
            Text = hint,
            FontSize = 11,
            Margin = new Thickness(8, 0, 0, 0),
            Foreground = new SolidColorBrush(Color.Parse("#7C8988")),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(hintText, 3);
        grid.Children.Add(hintText);
        SearchResultsPanel.Children.Add(grid);
    }

    private void AddSearchButton(ShellSearchEntry entry)
    {
        var index = _searchEntries.IndexOf(entry);
        var isReal = entry.IsRealPlatformPage;

        var content = new Grid
        {
            Height = 34,
            ColumnDefinitions = new ColumnDefinitions("3,24,104,*,Auto"),
        };

        var rail = new Border
        {
            Classes = { "SearchRail" },
            Width = 3,
            Height = 14,
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(Color.Parse("#0B6E6E")),
            VerticalAlignment = VerticalAlignment.Center,
        };
        content.Children.Add(rail);

        var iconBox = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.Parse(isReal ? "#DCEEEB" : "#F4ECF8")),
            Child = new TextBlock
            {
                Text = isReal
                    ? entry.PageKey == HostPageKeys.Workspace ? "\uECA5" : "\uE9D9"
                    : DemoGlyph(entry.DemoKey),
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.Parse(isReal ? "#0B6E6E" : "#7B4B94")),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        Grid.SetColumn(iconBox, 1);
        content.Children.Add(iconBox);

        var title = new TextBlock
        {
            Text = entry.Title,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(9, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(title, 2);
        content.Children.Add(title);

        var subtitle = new TextBlock
        {
            Text = entry.Subtitle,
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#536160")),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(subtitle, 3);
        content.Children.Add(subtitle);

        var action = new TextBlock
        {
            Text = isReal ? "打开标签" : "打开预览",
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.Parse(isReal ? "#0B6E6E" : "#7B4B94")),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        Grid.SetColumn(action, 4);
        content.Children.Add(action);

        var button = new Button
        {
            Classes = { "SearchResultItem" },
            Content = content,
            Tag = index,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        ToolTip.SetTip(button, entry.AccessibleName);
        AutomationProperties.SetAutomationId(button, $"SearchResult{index}");
        AutomationProperties.SetName(button, entry.AccessibleName);
        button.Click += OnSearchResultClick;
        _searchButtons.Add(button);
        SearchResultsPanel.Children.Add(button);
    }

    private Control BuildSearchEmptyState()
    {
        var panel = new StackPanel
        {
            Margin = new Thickness(0, 22, 0, 18),
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        panel.Children.Add(new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(20),
            BorderBrush = new SolidColorBrush(Color.Parse("#2E102826")),
            BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(Color.Parse("#F3F6F5")),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new TextBlock
            {
                Text = "\uE721",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 16,
                Foreground = new SolidColorBrush(Color.Parse("#7C8988")),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        });
        panel.Children.Add(new TextBlock
        {
            Text = "没有匹配的页面或演示",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "可以试试这些关键词",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#7C8988")),
            HorizontalAlignment = HorizontalAlignment.Center,
        });

        var tags = new StackPanel
        {
            Margin = new Thickness(0, 4, 0, 0),
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        foreach (var keyword in new[] { "工作区", "诊断", "通知", "插件" })
        {
            tags.Children.Add(new Border
            {
                Classes = { "Tag", "Line" },
                Child = new TextBlock { Text = keyword },
            });
        }

        panel.Children.Add(tags);
        return panel;
    }

    private static string DemoGlyph(string? key) => key switch
    {
        "quick-actions" => "\uE945",
        "identity" => "\uE8D7",
        "notifications" => "\uEA8F",
        "plugins" => "\uEA86",
        "favorites" => "\uE734",
        "business-search" => "\uE721",
        _ => "\uE8A5",
    };

    private void OnSearchResultClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int index } && index >= 0 && index < _searchEntries.Count)
        {
            _searchSelectedIndex = index;
            UpdateSearchSelectionVisuals();
            _ = ActivateSelectedSearchEntryAsync();
        }
    }

    private void MoveSearchSelection(int delta)
    {
        if (_searchEntries.Count == 0)
            return;

        _searchSelectedIndex = (_searchSelectedIndex + delta + _searchEntries.Count) % _searchEntries.Count;
        UpdateSearchSelectionVisuals();
        if (_searchSelectedIndex >= 0 && _searchSelectedIndex < _searchButtons.Count)
            _searchButtons[_searchSelectedIndex].BringIntoView();
    }

    private void UpdateSearchSelectionVisuals()
    {
        for (var i = 0; i < _searchButtons.Count; i++)
        {
            var button = _searchButtons[i];
            if (i == _searchSelectedIndex)
                button.Classes.Add("selected");
            else
                button.Classes.Remove("selected");
        }
    }

    private async Task ActivateSelectedSearchEntryAsync()
    {
        if (_searchSelectedIndex < 0 || _searchSelectedIndex >= _searchEntries.Count)
            return;

        var entry = _searchEntries[_searchSelectedIndex];
        if (entry.IsRealPlatformPage && entry.PageKey is { } key)
        {
            CloseSearch(restoreFocus: false);
            await OpenPlatformPageAsync(key).ConfigureAwait(true);
            BusinessTabs.Focus();
            return;
        }

        if (entry.DemoKey is { } demoKey)
        {
            var focusReturn = _searchReturnFocus ?? GlobalSearchBox;
            CloseSearch(restoreFocus: false);
            OpenDemoPreview(demoKey, focusReturn);
        }
    }

    private void OnQuickEntryClick(object? sender, RoutedEventArgs e) =>
        OpenDemoPreview("quick-actions", sender as Control);

    private void OnNotificationClick(object? sender, RoutedEventArgs e) =>
        OpenDemoPreview("notifications", sender as Control, large: true);

    private void OnIdentityClick(object? sender, RoutedEventArgs e) =>
        OpenDemoPreview("identity", sender as Control);

    private void OnNavIdentityClick(object? sender, RoutedEventArgs e) =>
        OpenDemoPreview("identity", sender as Control);

    private void OnNavNotificationsClick(object? sender, RoutedEventArgs e) =>
        OpenDemoPreview("notifications", sender as Control);

    private void OnNavPluginsClick(object? sender, RoutedEventArgs e) =>
        OpenDemoPreview("plugins", sender as Control);

    private void OnNavFavoritesClick(object? sender, RoutedEventArgs e) =>
        OpenDemoPreview("favorites", sender as Control);

    private void OnNavBusinessSearchClick(object? sender, RoutedEventArgs e) =>
        OpenDemoPreview("business-search", sender as Control);

    private void OnDemoCardPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { Tag: string key })
        {
            OpenDemoPreview(key, sender as Control);
            e.Handled = true;
        }
    }

    private void OnDemoCardKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Space && sender is Control { Tag: string key })
        {
            OpenDemoPreview(key, sender as Control);
            e.Handled = true;
        }
    }

    private void ShowPageError(string message)
    {
        if (SessionMask.IsVisible)
            return;
        PageErrorText.Text = message;
        PageErrorBanner.IsVisible = true;
        _pageErrorText = message;
        _pageErrorVisible = true;
    }

    private bool ClearPageError()
    {
        var hadError = PageErrorBanner.IsVisible || _pageErrorStatus is not null || _pageErrorVisible;
        _pageErrorStatus = null;
        _pageErrorVisible = false;
        _pageErrorText = string.Empty;
        PageErrorText.Text = string.Empty;
        PageErrorBanner.IsVisible = false;
        return hadError;
    }

    private void OnPageErrorCloseClick(object? sender, RoutedEventArgs e)
    {
        // Dismissing the banner acknowledges the failure; the next shell refresh returns to 就绪.
        _pageErrorStatus = null;
        _pageErrorVisible = false;
        _pageErrorText = string.Empty;
        PageErrorText.Text = string.Empty;
        PageErrorBanner.IsVisible = false;
        SetStatus("就绪");
        e.Handled = true;
    }

    /// <summary>Runs the ordinary shell refresh without touching tabs; used by real-window tests.</summary>
    public void RefreshShellForSelfTest() => UpdateShell();

    private void OpenDemoPreview(string key, Control? returnFocus, bool large = false)
    {
        if (SessionMask.IsVisible)
            return;
        var preview = DemoShellPreview.Find(key);
        if (preview is null || _shutdownInProgress || _shutdownApproved)
            return;

        if (_searchOpen)
            CloseSearch(restoreFocus: false);

        _demoReturnFocus = returnFocus ?? FocusManager?.GetFocusedElement() as Control ?? BusinessTabs;
        _demoFocusRestored = false;
        _activeDemoKey = preview.Key;
        DemoEyebrow.Text = $"{preview.Eyebrow} · {DemoShellPreview.Marker}";
        DemoTitle.Text = preview.NavTitle;
        DemoIcon.Text = DemoGlyph(preview.Key);
        DemoIntro.Text = preview.Summary;
        DemoNote.Text = preview.Footer;
        BuildDemoPreviewBody(preview, large);
        SetShellInteractionEnabled(false);
        DemoOverlay.IsVisible = true;
        SetActiveDemoNavigation(preview.Key);
        SetStatusDot("#7C8988");
        DemoCloseButton.Focus();
    }

    private void BuildDemoPreviewBody(DemoPreviewItem preview, bool large = false)
    {
        DemoFactsPanel.Children.Clear();
        DemoItemsPanel.Children.Clear();
        DemoNote.Text = large ? preview.FooterLarge ?? preview.Footer : preview.Footer;

        for (var i = 0; i < preview.Facts.Count && i < 4; i++)
        {
            var fact = preview.Facts[i];
            var panel = new Border
            {
                Classes = { "Fact" },
                Margin = new Thickness(i % 2 == 0 ? 0 : 4, i / 2 == 0 ? 0 : 4, i % 2 == 0 ? 4 : 0, 0),
            };
            var text = new StackPanel { Spacing = 1 };
            text.Children.Add(new TextBlock { Classes = { "FactLabel" }, Text = fact.Label });
            text.Children.Add(new TextBlock { Classes = { "FactValue" }, Text = fact.Value });
            panel.Child = text;
            Grid.SetRow(panel, i / 2);
            Grid.SetColumn(panel, i % 2);
            DemoFactsPanel.Children.Add(panel);
        }

        for (var i = 0; i < preview.Cards.Count; i++)
        {
            var card = preview.Cards[i];
            var row = new Grid
            {
                Height = 30,
                Margin = new Thickness(8, 0),
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            };
            row.Children.Add(new TextBlock
            {
                Classes = { "Icon" },
                Text = DemoGlyph(preview.Key),
                FontSize = 13,
                Foreground = new SolidColorBrush(Color.Parse("#536160")),
                VerticalAlignment = VerticalAlignment.Center,
            });
            row.Children.Add(new TextBlock
            {
                Text = card.Title,
                FontSize = 12,
                Margin = new Thickness(9, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            if (!string.IsNullOrWhiteSpace(card.Meta))
            {
                var meta = new TextBlock
                {
                    Text = card.Meta,
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Color.Parse("#7C8988")),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(meta, 2);
                row.Children.Add(meta);
            }

            var holder = new Border
            {
                BorderBrush = new SolidColorBrush(Color.Parse("#0E102826")),
                BorderThickness = new Thickness(0, 0, 0, i == preview.Cards.Count - 1 ? 0 : 1),
                Child = row,
            };
            DemoItemsPanel.Children.Add(holder);
        }
    }

    private void OnDemoCloseClick(object? sender, RoutedEventArgs e) =>
        CloseDemoPreview(restoreFocus: true);

    private void CloseDemoPreview(bool restoreFocus)
    {
        if (!DemoOverlay.IsVisible)
            return;

        var focusReturn = _demoReturnFocus;
        _demoReturnFocus = null;
        _activeDemoKey = null;
        _demoFocusRestored = false;
        DemoOverlay.IsVisible = false;
        DemoFactsPanel.Children.Clear();
        DemoItemsPanel.Children.Clear();
        SetActiveDemoNavigation(null);
        SetStatusDot("#0F7B0F");
        SetShellInteractionEnabled(!CloseDialogOverlay.IsVisible && !SessionMask.IsVisible);

        if (!restoreFocus)
            return;

        _demoFocusRestored = RestoreFocus(focusReturn, NavWorkspace, BusinessTabs, GlobalSearchBox);
    }

    private void SetActiveDemoNavigation(string? key)
    {
        SetClass(NavIdentity, "active", key == "identity");
        SetClass(NavNotifications, "active", key == "notifications");
        SetClass(NavPlugins, "active", key == "plugins");
        SetClass(NavFavorites, "active", key == "favorites");
        SetClass(NavBusinessSearch, "active", key == "business-search");
    }

    private void OnToggleNavigation(object? sender, RoutedEventArgs e) =>
        SetNavigationCollapsed(!_navCollapsed);

    private void SetNavigationCollapsed(bool collapsed)
    {
        _navCollapsed = collapsed;
        NavHost.Width = collapsed ? 44 : 220;
        if (collapsed)
            Classes.Add("nav-collapsed");
        else
            Classes.Remove("nav-collapsed");
        NavToggleGlyph.Text = collapsed ? "\uE8A0" : "\uE700";
        ToolTip.SetTip(NavToggleButton, collapsed ? "展开导航" : "收起导航");
        NavCollapseButton.IsVisible = !collapsed;
        NavBottom.IsVisible = !collapsed && ClientSize.Height >= 600;
        ApplyNavGroupVisibility();
    }

    private void OnToggleRealGroup(object? sender, RoutedEventArgs e)
    {
        if (_navCollapsed)
            return;

        _realGroupExpanded = !_realGroupExpanded;
        ApplyNavGroupVisibility();
    }

    private void OnToggleDemoGroup(object? sender, RoutedEventArgs e)
    {
        if (_navCollapsed)
            return;

        _demoGroupExpanded = !_demoGroupExpanded;
        ApplyNavGroupVisibility();
    }

    private void OnToggleWorkbenchGroup(object? sender, RoutedEventArgs e)
    {
        if (_navCollapsed)
            return;

        _workbenchGroupExpanded = !_workbenchGroupExpanded;
        ApplyNavGroupVisibility();
    }

    private void ApplyNavGroupVisibility()
    {
        RealGroupHeader.IsVisible = !_navCollapsed;
        DemoGroupHeader.IsVisible = !_navCollapsed;
        WorkbenchGroupHeader.IsVisible = !_navCollapsed;

        RealNavItems.IsVisible = _navCollapsed || _realGroupExpanded;
        DemoNavItems.IsVisible = _navCollapsed || _demoGroupExpanded;
        WorkbenchNavItems.IsVisible = _navCollapsed || _workbenchGroupExpanded;

        RealGroupChevron.Text = _realGroupExpanded ? "\uE70D" : "\uE76C";
        DemoGroupChevron.Text = _demoGroupExpanded ? "\uE70D" : "\uE76C";
        WorkbenchGroupChevron.Text = _workbenchGroupExpanded ? "\uE70D" : "\uE76C";
    }

    private void OnTabDragStarting(object? sender, TabViewTabDragStartingEventArgs e)
    {
        e.Cancel = true;
        _diagnostics.Record("tab", "Tab tear-out cancelled by the single-window shell.");
    }

    private void OnTabDroppedOutside(object? sender, TabViewTabDroppedOutsideEventArgs e)
    {
        _diagnostics.Record("tab", "TabDroppedOutside observed; no secondary window was created.");
        SetStatus("标签不支持拖出为独立窗口。");
    }

    private void ConfigureTabDragSafety()
    {
        DragDrop.SetAllowDrop(BusinessTabs, false);
        BusinessTabs.AddHandler(DragDrop.DragOverEvent, (_, e) => e.DragEffects = DragDropEffects.None);
        foreach (var list in BusinessTabs.GetVisualDescendants().OfType<TabViewListView>())
        {
            list.CanReorderItems = false;
            DragDrop.SetAllowDrop(list, false);
        }
    }

    private void UpdateShell()
    {
        var active = _tabs.Active;
        _viewModel.Update(
            new HostShellViewModel.HostTabManagerView(
                _tabs.Documents.Count,
                active?.Title,
                active?.Key.ToString()),
            _diagnostics);

        if (SessionMask.IsVisible)
            _viewModel.SetStatus("会话已冻结 · 受保护内容已封存");
        else if (_pageErrorVisible && _pageErrorStatus is not null)
            _viewModel.SetStatus(_pageErrorStatus);

        _syncingTabs = true;
        try
        {
            BusinessTabs.SelectedItem = active;
        }
        finally
        {
            _syncingTabs = false;
        }

        PageHost.SetActive(active);
        var hasPages = _tabs.Documents.Count > 0;
        EmptyState.IsVisible = !hasPages && !SessionMask.IsVisible;
        PageSurface.IsVisible = hasPages && !SessionMask.IsVisible;
        PageHost.IsVisible = hasPages && !SessionMask.IsVisible;
        TabsHint.IsVisible = hasPages;
        TabsEmptyBar.IsVisible = !hasPages;
        TabsEmptyHint.IsVisible = !hasPages;
        SetShellInteractionEnabled(!DemoOverlay.IsVisible && !CloseDialogOverlay.IsVisible && !SessionMask.IsVisible);

        SetClass(NavWorkspace, "active", active?.Key == HostPageKeys.Workspace);
        SetClass(NavDiagnostics, "active", active?.Key == HostPageKeys.Diagnostics);

        if (active is not null)
            Dispatcher.UIThread.Post(BringActiveTabIntoView, DispatcherPriority.Background);
    }

    /// <summary>
    /// The preview and dirty-close overlays are true modal boundaries: while either is open,
    /// background navigation, search, tabs and page controls are disabled and cannot receive
    /// pointer or keyboard focus.
    /// </summary>
    private void SetShellInteractionEnabled(bool enabled)
    {
        var allowed = enabled && !_shutdownInProgress && !_shutdownApproved && !SessionMask.IsVisible;
        NavHost.IsEnabled = allowed;
        BusinessTabs.IsEnabled = allowed;
        PageHost.IsEnabled = allowed;
        EmptyState.IsEnabled = allowed;
        GlobalSearchBox.IsEnabled = allowed;
        TitleBarSearch.IsEnabled = allowed;
        QuickEntryButton.IsEnabled = allowed;
        NotificationButton.IsEnabled = allowed;
        IdentityButton.IsEnabled = allowed;
    }

    private void CycleFocusWithin(Control scope, bool backwards)
    {
        var focusables = scope.GetVisualDescendants()
            .OfType<Control>()
            .Where(control => control.Focusable
                              && control.IsEffectivelyVisible
                              && control.IsEffectivelyEnabled)
            .ToArray();
        if (focusables.Length == 0)
            return;

        var focused = FocusManager?.GetFocusedElement() as Control;
        var current = Array.FindIndex(focusables, control => ReferenceEquals(control, focused));
        var next = current < 0
            ? (backwards ? focusables.Length - 1 : 0)
            : (backwards
                ? (current == 0 ? focusables.Length - 1 : current - 1)
                : (current + 1) % focusables.Length);
        focusables[next].Focus();
    }

    private static bool IsWithin(Control? control, Control ancestor) =>
        control is not null
        && (ReferenceEquals(control, ancestor)
            || control.GetSelfAndVisualAncestors().Contains(ancestor));

    private bool RestoreFocus(Control? preferred, params Control?[] fallbacks)
    {
        if (TryFocus(preferred))
            return true;

        foreach (var fallback in fallbacks)
        {
            if (TryFocus(fallback))
                return true;
        }

        return false;
    }

    private bool TryFocus(Control? control)
    {
        if (control is null
            || !control.IsEffectivelyVisible
            || !control.IsEffectivelyEnabled
            || TopLevel.GetTopLevel(control) is null)
        {
            return false;
        }

        control.Focus();
        var focused = FocusManager?.GetFocusedElement();
        return ReferenceEquals(focused, control) || control.IsFocused;
    }

    private void BringActiveTabIntoView()
    {
        if (BusinessTabs.SelectedItem is not IHostPage active)
            return;

        var item = BusinessTabs.GetVisualDescendants()
            .OfType<TabViewItem>()
            .FirstOrDefault(tab => ReferenceEquals(tab.Tag, active));
        item?.BringIntoView();
    }

    private static void SetClass(Control control, string className, bool active)
    {
        if (active)
            control.Classes.Add(className);
        else
            control.Classes.Remove(className);
    }

    private void SetStatus(string text)
    {
        _viewModel.SetStatus(text);
        SetStatusDot("#0F7B0F");
    }

    private void SetStatusDot(string color) =>
        StatusDot.Fill = new SolidColorBrush(Color.Parse(color));
}
