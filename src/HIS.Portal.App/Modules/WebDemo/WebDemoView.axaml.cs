using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using HIS.Portal.Diagnostics;
using HIS.Portal.Infrastructure.Platform;

namespace HIS.Portal.Modules.WebDemo;

public sealed record WebDemoState(
    [property: JsonPropertyName("note")] string Note,
    [property: JsonPropertyName("counter")] int Counter,
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("patient")] string Patient,
    [property: JsonPropertyName("exam")] string Exam,
    [property: JsonPropertyName("priority")] string Priority,
    [property: JsonPropertyName("agreed")] bool Agreed,
    [property: JsonPropertyName("lastAction")] string? LastAction = null,
    [property: JsonPropertyName("lastActionAt")] string? LastActionAt = null);

public partial class WebDemoView : UserControl, IDisposable
{
    private readonly RuntimeDiagnostics? _diagnostics;
    private readonly IWebViewPlatformAdapter _platform;
    private readonly string? _userDataFolder;
    private readonly WebNavigationCoordinator _navigation = new();
    private NativeWebView? _webView;
    private CancellationTokenSource? _initializationCts;
    private Task? _initializationTimeoutTask;
    private Func<CancellationToken, Task>? _initializationDelayForTest;
    private int _initializationTimeoutFaults;
    internal static TimeSpan? InitializationTimeoutForTestOverride { get; set; }
    private TimeSpan _initializationTimeoutDuration =
        InitializationTimeoutForTestOverride ?? TimeSpan.FromSeconds(12);
    private int _retiredAdapterDestroyedEvents;
    private TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DispatcherTimer _stateTimer;
    private Uri? _sourceUri;
    private int _navigationCompletedCount;
    private bool _sourceLoaded;
    private bool _probing;
    private bool _adapterSeen;
    private bool _disposed;
    private bool _nativeAdapterDisposed;
    private bool _disposeSucceeded;
    private bool _nativeControllerGone;
    private bool _diagnosticsOpen;
    private int _adapterCreated;
    private int _adapterDestroyedEvents;
    private int _disposeRequestedCount;
    private int _disposeSucceededCount;
    private IntPtr _adapterHandle;
    private IntPtr _nativeControllerHandle;
    private string _nativeControllerClass = string.Empty;
    private string _adapterDescription = "NativeWebView";

    private NativeWebView WebView => _webView
        ?? throw new InvalidOperationException("The active NativeWebView instance is not available.");

    public WebDemoView()
        : this(null)
    {
    }

    public WebDemoView(
        RuntimeDiagnostics? diagnostics,
        IWebViewPlatformAdapter? platform = null,
        string? userDataFolder = null)
    {
        _diagnostics = diagnostics;
        _platform = platform ?? WebViewPlatform.Current;
        _userDataFolder = userDataFolder;
        InitializeComponent();
        SetDiagnosticsOpen(true);

        _stateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _stateTimer.Tick += OnStateTimerTick;

        Loaded += OnLoaded;
        CreateWebView();

        if (DataContext is WebDemoViewModel viewModel)
            viewModel.ReloadRequested += OnReloadRequested;
        DataContextChanged += OnDataContextChanged;
    }

    public int AdapterCreatedCount => _adapterCreated;

    /// <summary>Real AdapterDestroyed event count. Explicit Dispose calls are not counted here.</summary>
    public int AdapterDestroyedCount => _adapterDestroyedEvents;

    public int RetiredAdapterDestroyedCount => _retiredAdapterDestroyedEvents;

    public int AdapterDisposeRequestedCount => _disposeRequestedCount;

    public int AdapterDisposeSucceededCount => _disposeSucceededCount;

    public int NavigationStartedCount { get; private set; }

    public int NavigationCompletedCount => _navigationCompletedCount;

    internal WebNavigationPhase NavigationPhase => _navigation.Phase;

    internal long NavigationAttempt => _navigation.Attempt;

    internal string? NavigationFailureDetail => _navigation.FailureDetail;

    internal string? LastCompletedNavigationRequest { get; private set; }

    internal NativeWebView ActiveWebViewForTest => WebView;

    internal bool ReadySignalCompleted => _ready.Task.IsCompleted;

    internal bool ReadySignalSucceeded =>
        _ready.Task.Status == TaskStatus.RanToCompletion && _ready.Task.Result;

    public bool NativeControllerObserved => _nativeControllerHandle != IntPtr.Zero;

    public long? NativeControllerHandle =>
        _nativeControllerHandle == IntPtr.Zero ? null : _nativeControllerHandle.ToInt64();

    public string NativeControllerClass => _nativeControllerClass;

    public bool NativeControllerAlive =>
        _nativeControllerHandle != IntPtr.Zero && _platform.IsWindowAlive(_nativeControllerHandle);

    public bool NativeControllerGoneObserved =>
        _nativeControllerGone
        || (_nativeControllerHandle != IntPtr.Zero && !_platform.IsWindowAlive(_nativeControllerHandle));

    public bool NativeReleaseProven =>
        _disposeSucceeded
        && (_adapterDestroyedEvents > 0 || NativeControllerGoneObserved);

    public string NativeIdentitySummary =>
        $"adapter=0x{_adapterHandle.ToInt64():X}; controller=0x{_nativeControllerHandle.ToInt64():X}; class={_nativeControllerClass}; alive={NativeControllerAlive}; destroyEvents={_adapterDestroyedEvents}; disposeRequested={_disposeRequestedCount}; disposeSucceeded={_disposeSucceededCount}; controllerGone={NativeControllerGoneObserved}";

    internal bool DiagnosticsOpen => _diagnosticsOpen;

    internal bool DiagnosticsPanelVisible => DiagnosticsScroll.IsVisible && DiagnosticsPanel.IsVisible;

    internal double DiagnosticsColumnWidth => WebBodyGrid.ColumnDefinitions[1].Width.Value;

    internal string DiagnosticsButtonText => DiagnosticsToggleText.Text ?? string.Empty;

    internal void SetDiagnosticsOpenForTest(bool open) => SetDiagnosticsOpen(open);

    public bool HasLiveAdapter =>
        !_disposed && !_nativeAdapterDisposed && _adapterCreated > 0
        && NativeControllerAlive;

    public string AdapterDescription => _adapterDescription;

    public long? NativeHandle => _adapterHandle == IntPtr.Zero ? null : _adapterHandle.ToInt64();

    public async Task<bool> WaitForNativeReleaseAsync(TimeSpan timeout)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (_adapterDestroyedEvents > 0)
                return true;
            if (NativeControllerGoneObserved)
                return true;
            await Task.Delay(50);
        }

        return _adapterDestroyedEvents > 0 || NativeControllerGoneObserved;
    }

    public async Task WaitForReadyAsync(TimeSpan timeout)
    {
        await _ready.Task.WaitAsync(timeout);
    }

    public Task<WebDemoState?> ReadStateAsync() => ReadStateAsync(WebView);

    private async Task<WebDemoState?> ReadStateAsync(NativeWebView view)
    {
        var json = await InvokeJsonAsync(view, "JSON.stringify(window.portalDemo.getState())");
        return json is null
            ? null
            : JsonSerializer.Deserialize<WebDemoState>(json.Value.GetRawText(), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            });
    }

    public async Task SetStateAsync(string note, int counter)
    {
        var noteJson = JsonSerializer.Serialize(note);
        await WebView.InvokeScript(
            $"window.portalDemo.setState({{ note: {noteJson}, counter: {counter} }})");
    }

    public async Task IncrementCounterAsync()
    {
        await WebView.InvokeScript("window.portalDemo.increment()");
    }

    public async Task<string?> ReadSessionIdAsync()
    {
        var state = await ReadStateAsync();
        return state?.SessionId;
    }

    public async Task<bool> ProbeBridgeAsync()
    {
        var result = await WebView.InvokeScript(
            "typeof window.portalDemo !== 'undefined' && !!window.portalDemo.getState");
        return string.Equals(result?.Trim().Trim('"'), "true", StringComparison.OrdinalIgnoreCase);
    }

    public Task<string?> ExecuteScriptAsync(string script) => WebView.InvokeScript(script);

    private void UnbindWebView(NativeWebView view)
    {
        view.EnvironmentRequested -= OnEnvironmentRequested;
        view.AdapterCreated -= OnAdapterCreated;
        view.AdapterDestroyed -= OnAdapterDestroyed;
        view.NavigationCompleted -= OnNavigationCompleted;
        view.NavigationStarted -= OnNavigationStarted;
        view.NewWindowRequested -= OnNewWindowRequested;
    }

    private void OnRetiredAdapterDestroyed(object? sender, WebViewAdapterEventArgs e)
    {
        _retiredAdapterDestroyedEvents++;
        _diagnostics?.RecordNote("Retired NativeWebView adapter destroyed; not applied to the active generation.");
    }

    private NativeWebView CreateWebView()
    {
        var view = new NativeWebView
        {
            Background = Brushes.White,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
        };
        view.EnvironmentRequested += OnEnvironmentRequested;
        view.AdapterCreated += OnAdapterCreated;
        view.AdapterDestroyed += OnAdapterDestroyed;
        view.NavigationCompleted += OnNavigationCompleted;
        view.NavigationStarted += OnNavigationStarted;
        view.NewWindowRequested += OnNewWindowRequested;
        WebViewHost.Children.Add(view);
        _webView = view;
        return view;
    }

    /// <summary>
    /// Retires the current native control before a reload/retry creates a fresh generation. The
    /// active reference is cleared first, so every callback already queued by the old control is
    /// rejected by reference and cannot mutate the replacement's TCS, phase or polling.
    /// </summary>
    private NativeWebView ReplaceWebView(string reason)
    {
        var old = _webView;
        _webView = null;
        StopInitializationTimeout();
        _stateTimer.Stop();
        _adapterSeen = false;
        _nativeAdapterDisposed = false;
        _adapterHandle = IntPtr.Zero;
        _nativeControllerHandle = IntPtr.Zero;
        _nativeControllerClass = string.Empty;
        _adapterDescription = "NativeWebView";

        if (old is not null)
        {
            _diagnostics?.RecordNote($"NativeWebView retired: {reason}");
            UnbindWebView(old);
            old.AdapterDestroyed += OnRetiredAdapterDestroyed;
            var oldHandle = _platform.TakeAdapterHandle(old);
            _platform.DetachFromParent(old);
            try
            {
                oldHandle?.Dispose();
            }
            catch (Exception ex)
            {
                _diagnostics?.RecordNote($"NativeWebView retired adapter disposal failed: {ex.Message}");
            }
        }

        var next = CreateWebView();
        _diagnostics?.RecordNote($"NativeWebView replacement created: {reason}");
        return next;
    }

    /// <summary>Test entry point for the real view wiring: replace the native generation without
    /// starting a platform navigation, then inject controlled completion events on either the
    /// retired or active control instance.</summary>
    internal void ReloadForTest() => OnReloadRequested(this, EventArgs.Empty);

    internal void NavigateToMissingLocalFileForTest(string relativePath)
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "Assets", "Web", relativePath));
        _sourceLoaded = true;
        _sourceUri = new Uri(path);
        ResetReadySignal();
        _navigation.Begin(_sourceUri);
        StartInitializationTimeout();
        WebView.Source = _sourceUri;
    }

    internal void SetInitializationTimeoutForTest(TimeSpan duration) =>
        _initializationTimeoutDuration = duration;

    internal void SimulateAdapterDestroyedForTest(NativeWebView sender)
    {
        if (!ReferenceEquals(sender, _webView))
        {
            _retiredAdapterDestroyedEvents++;
            return;
        }

        _adapterDestroyedEvents++;
        _stateTimer.Stop();
        MarkUnavailable("WebView 原生适配器已销毁。请重新打开本标签以创建新的实例。");
    }

    internal void BeginControlledNavigationForTest(Uri expected)
    {
        ResetReadySignal();
        _sourceUri = expected;
        _sourceLoaded = true;
        _navigation.Begin(expected);
        var next = ReplaceWebView("controlled-test");
        StartInitializationTimeout();
        _diagnostics?.RecordNote($"Controlled navigation started attempt={_navigation.Attempt} view=0x{next.GetHashCode():X}");
    }

    internal void InjectNavigationCompletedForTest(
        NativeWebView sender, bool isSuccess, Uri? request)
    {
        OnNavigationCompleted(sender, new WebViewNavigationCompletedEventArgs
        {
            IsSuccess = isSuccess,
            Request = request!,
        });
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is not WebDemoViewModel viewModel)
            return;

        viewModel.ReloadRequested -= OnReloadRequested;
        viewModel.ReloadRequested += OnReloadRequested;
    }

    private void OnLoaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_sourceLoaded || _disposed)
            return;

        var htmlPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Web", "demo.html");
        if (!File.Exists(htmlPath))
        {
            MarkUnavailable($"未找到本地演示页面：{htmlPath}");
            return;
        }

        _sourceLoaded = true;
        _sourceUri = new Uri(Path.GetFullPath(htmlPath));
        _navigation.Begin(_sourceUri);
        ResetReadySignal();
        ViewModel?.MarkLoading();
        StartInitializationTimeout();
        WebView.Source = _sourceUri;
    }

    private void OnEnvironmentRequested(object? sender, WebViewEnvironmentRequestedEventArgs e)
    {
        if (!ReferenceEquals(sender, _webView))
            return;

        if (_userDataFolder is null || e is not WindowsWebView2EnvironmentRequestedEventArgs windows)
            return;

        try
        {
            Directory.CreateDirectory(_userDataFolder);
            windows.UserDataFolder = _userDataFolder;
            _diagnostics?.RecordNote($"WebView2 user data folder: {_userDataFolder}");
        }
        catch (Exception ex)
        {
            _diagnostics?.RecordNote($"WebView2 user data folder rejected: {_userDataFolder}: {ex.Message}");
        }
    }

    private void CaptureNativeIdentity(WebViewAdapterEventArgs? args = null)
    {
        var adapter = args?.TryGetPlatformHandle();
        if (adapter is not null)
            _adapterHandle = adapter.Handle;

        var host = WebView.TryGetPlatformHandle();
        var adapterInfo = _platform.DescribeHandle(adapter);
        var hostInfo = _platform.DescribeHandle(host);
        var children = new List<NativeWindowInfo>();
        if (host is not null)
            children.AddRange(_platform.EnumerateDescendants(host));
        if (adapter is not null)
            children.AddRange(_platform.EnumerateDescendants(adapter));

        var candidates = new List<NativeWindowInfo>();
        if (adapterInfo is not null)
            candidates.Add(adapterInfo);
        if (hostInfo is not null)
            candidates.Add(hostInfo);
        candidates.AddRange(children);

        var controller = candidates.FirstOrDefault(
            candidate => NativeWindowProbe.IsWebView2ControllerClass(candidate.ClassName));
        if (controller is not null)
        {
            _nativeControllerHandle = controller.Handle;
            _nativeControllerClass = controller.ClassName;
        }
        else if (_nativeControllerHandle == IntPtr.Zero && adapterInfo is not null)
        {
            _nativeControllerHandle = adapterInfo.Handle;
            _nativeControllerClass = adapterInfo.ClassName;
        }

        _diagnostics?.RecordNote(
            $"Native identity {NativeIdentitySummary}; host=0x{hostInfo?.Handle.ToInt64() ?? 0:X}/{hostInfo?.ClassName ?? "null"}; adapter=0x{adapterInfo?.Handle.ToInt64() ?? 0:X}/{adapterInfo?.ClassName ?? "null"}; children=[{string.Join("; ", children.Select(c => $"0x{c.Handle.ToInt64():X}:{c.ClassName}"))}]");
    }

    private void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        if (!ReferenceEquals(sender, _webView) || _disposed)
            return;

        _adapterSeen = true;
        _adapterCreated++;
        _adapterDescription = _platform.Describe(WebView);
        CaptureNativeIdentity(e);
        _diagnostics?.RecordWebAdapterCreated(_adapterDescription);

        var view = _webView;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || !ReferenceEquals(_webView, view) || ViewModel is null)
                return;

            ViewModel.AdapterState = "WebView2 已连接";
            ViewModel.AdapterDetail = $"{_platform.BuildSummary(_adapterDescription)}；正在加载本地 HTML…";
        });
    }

    private void OnAdapterDestroyed(object? sender, WebViewAdapterEventArgs e)
    {
        if (!ReferenceEquals(sender, _webView))
        {
            _retiredAdapterDestroyedEvents++;
            _diagnostics?.RecordNote("Retired NativeWebView adapter destroyed; ignored by the active generation.");
            return;
        }

        _adapterDestroyedEvents++;
        var eventHandle = e.TryGetPlatformHandle();
        var eventInfo = _platform.DescribeHandle(eventHandle);
        if (_nativeControllerHandle != IntPtr.Zero
            && !_platform.IsWindowAlive(_nativeControllerHandle))
        {
            _nativeControllerGone = true;
        }

        _diagnostics?.RecordWebAdapterDestroyed(
            $"{_adapterDescription} eventHandle=0x{eventInfo?.Handle.ToInt64() ?? 0:X}/{eventInfo?.ClassName ?? "null"}; controllerAlive={NativeControllerAlive}; disposeRequested={_disposeRequestedCount}");

        if (_disposed)
            return;

        var view = _webView;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && ReferenceEquals(_webView, view))
                MarkUnavailable("WebView 原生适配器已销毁。请重新打开本标签以创建新的实例。");
        });
    }

    private void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        if (!ReferenceEquals(sender, _webView) || _disposed)
            return;
        if (_navigation.Phase is WebNavigationPhase.TimedOut
            or WebNavigationPhase.Failed or WebNavigationPhase.Disposed)
            return;

        NavigationStartedCount++;
        _navigation.Begin(_sourceUri);
        _stateTimer.Stop();
        // Start (or restart) one bounded attempt window. An adapter can already be present and
        // still never complete the local document; that must not silence the timeout.
        StartInitializationTimeout();
        var view = _webView;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && ReferenceEquals(_webView, view))
                ViewModel?.MarkLoading();
        });
    }

    private void OnToggleDiagnostics(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        SetDiagnosticsOpen(!_diagnosticsOpen);

    /// <summary>
    /// Collapsing only changes the diagnostic column width and visibility. The NativeWebView
    /// stays in its existing parent grid and keeps its page/session; it is never recreated,
    /// re-parented or navigated.
    /// </summary>
    private void SetDiagnosticsOpen(bool open)
    {
        if (_disposed || open == _diagnosticsOpen)
            return;

        _diagnosticsOpen = open;
        DiagnosticsScroll.IsVisible = open;
        DiagnosticsPanel.IsVisible = open;
        WebBodyGrid.ColumnDefinitions[1].Width = new GridLength(open ? 284 : 0);
        WebBodyGrid.ColumnSpacing = open ? 10 : 0;
        DiagnosticsToggleText.Text = open ? "收起诊断区" : "展开诊断区";
        ToolTip.SetTip(
            DiagnosticsToggleButton,
            open ? "收起 WebView 诊断面板" : "展开 WebView 诊断面板");
    }

    private void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (!ReferenceEquals(sender, _webView) || _disposed)
            return;

        _navigationCompletedCount++;
        var view = _webView;
        var attempt = _navigation.Attempt;
        LastCompletedNavigationRequest = e.Request?.AbsoluteUri;
        CaptureNativeIdentity();
        var disposition = _navigation.Complete(attempt, e.IsSuccess, e.Request);
        if (disposition == WebNavigationCompletion.Ignored)
        {
            _diagnostics?.RecordNote(
                $"Ignored stale/foreign WebView navigation completion attempt={_navigation.Attempt} phase={_navigation.Phase} request={e.Request}");
            return;
        }

        StopInitializationTimeout();
        if (disposition == WebNavigationCompletion.Failed)
        {
            _stateTimer.Stop();
            var detail = "本地页面导航失败（IsSuccess=false）。请重试；表单尚未就绪。";
            _diagnostics?.RecordNote(detail);
            MarkUnavailable(detail);
            return;
        }

        _ready.TrySetResult(true);
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed
                || !ReferenceEquals(_webView, view)
                || _navigation.Attempt != attempt
                || _navigation.Phase != WebNavigationPhase.Ready
                || ViewModel is null)
                return;

            ViewModel.MarkReady($"{_platform.BuildSummary(_adapterDescription)}；已加载 Assets/Web/demo.html");
            ViewModel.DomState = "DOM 会话已就绪";
        });

        _ = RefreshSessionAsync(view);
        _stateTimer.Start();
    }

    private async void OnStateTimerTick(object? sender, EventArgs e) => await RefreshSessionAsync();

    private async Task RefreshSessionAsync(NativeWebView? source = null)
    {
        var view = source ?? _webView;
        var attempt = _navigation.Attempt;
        if (_probing || _disposed || view is null || !ReferenceEquals(_webView, view)
            || _navigation.Phase != WebNavigationPhase.Ready)
            return;

        _probing = true;
        try
        {
            var state = await ReadStateAsync(view);
            if (state is null || _disposed || !ReferenceEquals(_webView, view)
                || _navigation.Attempt != attempt
                || _navigation.Phase != WebNavigationPhase.Ready)
                return;

            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed
                    && ReferenceEquals(_webView, view)
                    && _navigation.Attempt == attempt
                    && _navigation.Phase == WebNavigationPhase.Ready
                    && ViewModel is { } viewModel)
                    viewModel.ApplySession(
                        state.SessionId,
                        state.Counter,
                        state.LastAction,
                        state.LastActionAt);
            });
        }
        catch (Exception ex)
        {
            _diagnostics?.RecordNote($"Web demo state probe failed: {ex.GetBaseException().Message}");
        }
        finally
        {
            _probing = false;
        }
    }

    private void StopInitializationTimeout()
    {
        var cts = _initializationCts;
        _initializationCts = null;
        if (cts is null)
            return;
        cts.Cancel();
        cts.Dispose();
    }

    private void StartInitializationTimeout()
    {
        StopInitializationTimeout();
        var cts = new CancellationTokenSource();
        _initializationCts = cts;
        // Capture the token once, before the continuation can race with StopInitializationTimeout.
        // The continuation must never read cts.Token again: Stop cancels and disposes the source,
        // and reading Token from a disposed source throws ObjectDisposedException.
        var token = cts.Token;
        var attempt = _navigation.Attempt;
        var view = _webView;
        _initializationTimeoutTask = RunInitializationTimeoutAsync(token, attempt, view);
    }

    internal int InitializationTimeoutFaultCount => _initializationTimeoutFaults;

    internal bool InitializationTimeoutActive => _initializationCts is not null;

    /// <summary>Runs the real timeout entry; the caller controls the delay completion.</summary>
    internal Task BeginInitializationTimeoutForTest()
    {
        StartInitializationTimeout();
        return _initializationTimeoutTask
               ?? throw new InvalidOperationException("The initialization timeout task was not started.");
    }

    internal void StopInitializationTimeoutForTest() => StopInitializationTimeout();

    internal void SetInitializationDelayForTest(Func<CancellationToken, Task>? delay) =>
        _initializationDelayForTest = delay;

    private Task DelayInitializationAsync(CancellationToken token) =>
        _initializationDelayForTest?.Invoke(token)
        ?? Task.Delay(_initializationTimeoutDuration, token);

    private async Task RunInitializationTimeoutAsync(
        CancellationToken token, long attempt, NativeWebView? view)
    {
        try
        {
            try
            {
                await DelayInitializationAsync(token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            // Only the captured token is used from here on. A delay that completed just before the
            // UI thread cancelled and disposed the source cannot throw on cts.Token, and a stale
            // continuation cannot time out a newer attempt because Evaluate rechecks the instance.
            await EvaluateInitializationTimeoutAsync(token, attempt, view).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // The production timeout is fire-and-forget. Never leave a fault unobserved when the
            // dispatcher is torn down or a platform callback throws; diagnostics keep the trail.
            _initializationTimeoutFaults++;
            _diagnostics?.RecordNote(
                $"Web demo initialization timeout continuation failed: {ex.GetBaseException().Message}");
        }
    }

    private async Task EvaluateInitializationTimeoutAsync(
        CancellationToken token, long attempt, NativeWebView? view)
    {
        if (token.IsCancellationRequested || _disposed)
            return;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            // This one-shot is bound to the exact native instance and attempt. A stale callback
            // cannot stop or time out a newer generation. Use only the captured token so a
            // concurrently disposed CTS cannot throw ObjectDisposedException here.
            if (token.IsCancellationRequested
                || _disposed
                || !ReferenceEquals(_webView, view)
                || _navigation.Attempt != attempt)
                return;
            if (_navigation.Phase is WebNavigationPhase.Ready
                or WebNavigationPhase.Failed or WebNavigationPhase.TimedOut
                or WebNavigationPhase.Disposed)
                return;

            _navigation.Timeout(attempt);
            _stateTimer.Stop();
            var detail = _adapterSeen
                ? "WebView2 适配器已就绪，但本地页面导航在 12 秒内未完成。请重试；不把适配器就绪当作表单就绪。"
                : "12 秒内未创建 WebView2 适配器。请确认已安装 Microsoft Edge WebView2 Runtime。";
            MarkUnavailable(detail);
        });
    }

    private void MarkUnavailable(string detail)
    {
        StopInitializationTimeout();
        _stateTimer.Stop();
        _navigation.Fail(detail);
        _ready.TrySetException(new InvalidOperationException(detail));
        if (!_disposed)
            ViewModel?.MarkUnavailable(detail);
    }

    private void OnReloadRequested(object? sender, EventArgs e)
    {
        if (_disposed)
            return;

        ResetReadySignal();
        _stateTimer.Stop();
        StopInitializationTimeout();
        var htmlPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Web", "demo.html");
        if (!File.Exists(htmlPath))
        {
            // Keep the unavailable state on the current view; the next retry will replace it.
            MarkUnavailable($"未找到本地演示页面：{htmlPath}");
            return;
        }

        _sourceLoaded = true;
        _sourceUri = new Uri(Path.GetFullPath(htmlPath));
        var next = ReplaceWebView("reload");
        _navigation.Begin(_sourceUri);
        StartInitializationTimeout();
        ViewModel?.MarkLoading();
        ViewModel?.NoteReload();
        _diagnostics?.RecordNote(
            $"WebView retry requested attempt={_navigation.Attempt} adapter={_adapterSeen} loaded={_sourceLoaded}");
        next.Source = _sourceUri;
    }

    private void ResetReadySignal()
    {
        if (_ready.Task.IsCompleted)
            _ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private void OnNewWindowRequested(object? sender, WebViewNewWindowRequestedEventArgs e)
    {
        // The prototype must not create external business windows. The local demo does not
        // use target=_blank, but cancel any unexpected new-window request defensively.
        e.Handled = true;
    }

    private WebDemoViewModel? ViewModel => DataContext as WebDemoViewModel;

    private async Task<JsonElement?> InvokeJsonAsync(NativeWebView view, string script)
    {
        var raw = await view.InvokeScript(script);
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var value = raw.Trim();
        if (value.StartsWith('"') && value.EndsWith('"'))
            value = JsonSerializer.Deserialize<string>(value) ?? string.Empty;

        if (string.IsNullOrWhiteSpace(value) || value == "null")
            return null;

        using var document = JsonDocument.Parse(value);
        return document.RootElement.Clone();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _navigation.Dispose();
        StopInitializationTimeout();
        _stateTimer.Stop();
        _stateTimer.Tick -= OnStateTimerTick;
        Loaded -= OnLoaded;

        var view = _webView;
        if (view is not null)
        {
            UnbindWebView(view);
            _disposeRequestedCount++;
            _diagnostics?.RecordWebAdapterDisposeRequested(_adapterDescription);
            CaptureNativeIdentity();
            _diagnostics?.RecordNote(
                $"WebDemoView.Dispose requested parent={view.Parent?.GetType().Name ?? "null"} topLevel={TopLevel.GetTopLevel(view) is not null}; {NativeIdentitySummary}");

            // Detach the native control host before disposing the adapter. Disposing while the
            // WebView was still parented left the WebView2 browser process alive and a reopened
            // tab could time out waiting for a fresh adapter.
            var adapterHandle = _platform.TakeAdapterHandle(view);
            _platform.DetachFromParent(view);
            if (DisposeNativeAdapter(adapterHandle))
                _disposeSucceededCount++;
            _nativeControllerGone = _nativeControllerHandle != IntPtr.Zero
                                     && !_platform.IsWindowAlive(_nativeControllerHandle);
            _webView = null;
        }

        // AdapterDestroyed intentionally stays subscribed: the native adapter can be torn
        // down asynchronously after the page leaves the visual tree. Only the real event is
        // counted; explicit Dispose is tracked separately. A retired instance is ignored by
        // the active-reference check and cannot change a later generation.
        if (DataContext is WebDemoViewModel viewModel)
            viewModel.ReloadRequested -= OnReloadRequested;
        _ready.TrySetCanceled();
    }

    private bool DisposeNativeAdapter(IDisposable? adapterHandle)
    {
        if (_nativeAdapterDisposed || _adapterCreated == 0)
            return false;

        _nativeAdapterDisposed = true;
        try
        {
            if (adapterHandle is not null)
            {
                adapterHandle.Dispose();
                _disposeSucceeded = true;
                _diagnostics?.RecordWebAdapterDisposeSucceeded(_adapterDescription);
                _diagnostics?.RecordNote(
                    $"NativeWebView Dispose returned; controllerAlive={NativeControllerAlive}; {NativeIdentitySummary}");
                return true;
            }

            _diagnostics?.RecordNote("NativeWebView adapter handle was not disposable");
            return false;
        }
        catch (Exception ex)
        {
            _diagnostics?.RecordNote($"NativeWebView adapter disposal failed: {ex.Message}");
            return false;
        }
    }
}
