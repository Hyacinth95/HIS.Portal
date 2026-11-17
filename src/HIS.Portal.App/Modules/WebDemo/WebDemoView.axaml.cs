using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Controls;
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
    private TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DispatcherTimer _initializationTimeout;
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

        _initializationTimeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
        _stateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _stateTimer.Tick += OnStateTimerTick;
        _initializationTimeout.Tick += OnInitializationTimeout;

        Loaded += OnLoaded;
        WebView.EnvironmentRequested += OnEnvironmentRequested;
        WebView.AdapterCreated += OnAdapterCreated;
        WebView.AdapterDestroyed += OnAdapterDestroyed;
        WebView.NavigationCompleted += OnNavigationCompleted;
        WebView.NavigationStarted += OnNavigationStarted;
        WebView.NewWindowRequested += OnNewWindowRequested;

        if (DataContext is WebDemoViewModel viewModel)
            viewModel.ReloadRequested += OnReloadRequested;
        DataContextChanged += OnDataContextChanged;
    }

    public int AdapterCreatedCount => _adapterCreated;

    /// <summary>Real AdapterDestroyed event count. Explicit Dispose calls are not counted here.</summary>
    public int AdapterDestroyedCount => _adapterDestroyedEvents;

    public int AdapterDisposeRequestedCount => _disposeRequestedCount;

    public int AdapterDisposeSucceededCount => _disposeSucceededCount;

    public int NavigationStartedCount { get; private set; }

    public int NavigationCompletedCount => _navigationCompletedCount;

    internal WebNavigationPhase NavigationPhase => _navigation.Phase;

    internal long NavigationAttempt => _navigation.Attempt;

    internal string? NavigationFailureDetail => _navigation.FailureDetail;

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

    public async Task<WebDemoState?> ReadStateAsync()
    {
        var json = await InvokeJsonAsync("JSON.stringify(window.portalDemo.getState())");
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
        _initializationTimeout.Start();
        WebView.Source = _sourceUri;
    }

    private void OnEnvironmentRequested(object? sender, WebViewEnvironmentRequestedEventArgs e)
    {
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
        if (_disposed)
            return;

        _adapterSeen = true;
        _adapterCreated++;
        _adapterDescription = _platform.Describe(WebView);
        CaptureNativeIdentity(e);
        _diagnostics?.RecordWebAdapterCreated(_adapterDescription);

        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || ViewModel is null)
                return;

            ViewModel.AdapterState = "WebView2 已连接";
            ViewModel.AdapterDetail = $"{_platform.BuildSummary(_adapterDescription)}；正在加载本地 HTML…";
        });
    }

    private void OnAdapterDestroyed(object? sender, WebViewAdapterEventArgs e)
    {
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

        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                MarkUnavailable("WebView 原生适配器已销毁。请重新打开本标签以创建新的实例。");
        });
    }

    private void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        NavigationStartedCount++;
        if (_disposed)
            return;

        _navigation.Begin(_sourceUri);
        _stateTimer.Stop();
        // Start (or restart) one bounded attempt window. An adapter can already be present and
        // still never complete the local document; that must not silence the timeout.
        _initializationTimeout.Stop();
        _initializationTimeout.Start();
        Dispatcher.UIThread.Post(() => ViewModel?.MarkLoading());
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
        if (_disposed)
            return;

        _navigationCompletedCount++;
        CaptureNativeIdentity();
        var disposition = _navigation.Complete(_navigation.Attempt, e.IsSuccess, e.Request);
        if (disposition == WebNavigationCompletion.Ignored)
        {
            _diagnostics?.RecordNote(
                $"Ignored stale/foreign WebView navigation completion attempt={_navigation.Attempt} phase={_navigation.Phase} request={e.Request}");
            return;
        }

        _initializationTimeout.Stop();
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
            if (_disposed || ViewModel is null)
                return;

            ViewModel.MarkReady($"{_platform.BuildSummary(_adapterDescription)}；已加载 Assets/Web/demo.html");
            ViewModel.DomState = "DOM 会话已就绪";
        });

        _ = RefreshSessionAsync();
        _stateTimer.Start();
    }

    private async void OnStateTimerTick(object? sender, EventArgs e) => await RefreshSessionAsync();

    private async Task RefreshSessionAsync()
    {
        if (_probing || _disposed)
            return;

        _probing = true;
        try
        {
            var state = await ReadStateAsync();
            if (state is null || _disposed)
                return;

            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && ViewModel is { } viewModel)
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

    private void OnInitializationTimeout(object? sender, EventArgs e)
    {
        _initializationTimeout.Stop();
        if (_disposed || _navigation.Phase is WebNavigationPhase.Ready
            or WebNavigationPhase.Failed or WebNavigationPhase.TimedOut
            or WebNavigationPhase.Disposed)
            return;

        _navigation.Timeout(_navigation.Attempt);
        _stateTimer.Stop();
        var detail = _adapterSeen
            ? "WebView2 适配器已就绪，但本地页面导航在 12 秒内未完成。请重试；不把适配器就绪当作表单就绪。"
            : "12 秒内未创建 WebView2 适配器。请确认已安装 Microsoft Edge WebView2 Runtime。";
        MarkUnavailable(detail);
    }

    private void MarkUnavailable(string detail)
    {
        _initializationTimeout.Stop();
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
        _navigation.Begin(_sourceUri);
        _stateTimer.Stop();
        _initializationTimeout.Stop();
        _initializationTimeout.Start();
        ViewModel?.MarkLoading();
        ViewModel?.NoteReload();
        _diagnostics?.RecordNote(
            $"WebView retry requested attempt={_navigation.Attempt} adapter={_adapterSeen} loaded={_sourceLoaded}");
        if (_sourceLoaded)
        {
            WebView.Refresh();
            return;
        }

        var htmlPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Web", "demo.html");
        if (!File.Exists(htmlPath))
        {
            MarkUnavailable($"未找到本地演示页面：{htmlPath}");
            return;
        }

        _sourceLoaded = true;
        _sourceUri = new Uri(Path.GetFullPath(htmlPath));
        _navigation.Begin(_sourceUri);
        WebView.Source = _sourceUri;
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

    private async Task<JsonElement?> InvokeJsonAsync(string script)
    {
        var raw = await WebView.InvokeScript(script);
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
        _initializationTimeout.Stop();
        _stateTimer.Stop();
        _stateTimer.Tick -= OnStateTimerTick;
        _initializationTimeout.Tick -= OnInitializationTimeout;
        Loaded -= OnLoaded;

        WebView.AdapterCreated -= OnAdapterCreated;
        _disposeRequestedCount++;
        _diagnostics?.RecordWebAdapterDisposeRequested(_adapterDescription);
        CaptureNativeIdentity();
        _diagnostics?.RecordNote(
            $"WebDemoView.Dispose requested parent={WebView.Parent?.GetType().Name ?? "null"} topLevel={TopLevel.GetTopLevel(WebView) is not null}; {NativeIdentitySummary}");

        // Detach the native control host before disposing the adapter. Disposing while the
        // WebView was still parented left the WebView2 browser process alive and a reopened
        // tab could time out waiting for a fresh adapter.
        var adapterHandle = _platform.TakeAdapterHandle(WebView);
        _platform.DetachFromParent(WebView);
        if (DisposeNativeAdapter(adapterHandle))
            _disposeSucceededCount++;
        _nativeControllerGone = _nativeControllerHandle != IntPtr.Zero
                                 && !_platform.IsWindowAlive(_nativeControllerHandle);

        // AdapterDestroyed intentionally stays subscribed: the native adapter can be torn
        // down asynchronously after the page leaves the visual tree. Only the real event is
        // counted; explicit Dispose is tracked separately.
        WebView.NavigationCompleted -= OnNavigationCompleted;
        WebView.NavigationStarted -= OnNavigationStarted;
        WebView.NewWindowRequested -= OnNewWindowRequested;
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
