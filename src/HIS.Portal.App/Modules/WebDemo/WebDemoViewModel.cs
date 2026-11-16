using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HIS.Portal.Contracts;
using HIS.Portal.Diagnostics;
using HIS.Portal.Infrastructure.Demo;
using HIS.Portal.Navigation;

namespace HIS.Portal.Modules.WebDemo;

public sealed partial class WebDemoViewModel : PageViewModelBase
{
    public WebDemoViewModel()
    {
        ReloadCommand = new RelayCommand(() => ReloadRequested?.Invoke(this, EventArgs.Empty));
        CreatedAt = DateTime.Now.ToString("HH:mm:ss");
    }

    public override string Title => "检查申请（Web）";

    public IRelayCommand ReloadCommand { get; }

    public event EventHandler? ReloadRequested;

    public string CreatedAt { get; }

    public string SessionIdText => string.IsNullOrWhiteSpace(SessionId) ? "sess-—" : SessionId;

    public string PageStateText => IsUnavailable
        ? "加载失败"
        : IsWebReady
            ? "页面就绪"
            : "正在加载";

    public string EnvironmentStateText => IsUnavailable ? "不可用" : "可用";

    public string MessagesText =>
        string.Join(
            Environment.NewLine,
            new[]
            {
                $"{DateTime.Now:HH:mm:ss} {(IsUnavailable ? "load failed" : IsWebReady ? "ready" : "loading")}",
                $"{DateTime.Now:HH:mm:ss} counter = {Counter}",
                $"{DateTime.Now:HH:mm:ss} init {SessionIdText}",
            });

    [ObservableProperty]
    private string _adapterState = "正在初始化 WebView2…";

    [ObservableProperty]
    private string _adapterDetail = "等待官方 NativeWebView 适配器创建";

    [ObservableProperty]
    private string _domState = "尚未读取 DOM";

    [ObservableProperty]
    private bool _isWebReady;

    [ObservableProperty]
    private bool _isUnavailable;

    [ObservableProperty]
    private string _sessionId = string.Empty;

    [ObservableProperty]
    private int _counter = 3;

    [ObservableProperty]
    private int _reloadCount;

    public void MarkLoading()
    {
        IsUnavailable = false;
        IsWebReady = false;
        AdapterState = "正在初始化 WebView2…";
        AdapterDetail = "正在创建官方 NativeWebView 适配器";
        OnPropertyChanged(nameof(PageStateText));
        OnPropertyChanged(nameof(EnvironmentStateText));
        OnPropertyChanged(nameof(MessagesText));
    }

    public void MarkReady(string adapterDetail)
    {
        IsUnavailable = false;
        IsWebReady = true;
        AdapterState = "页面就绪";
        AdapterDetail = adapterDetail;
        OnPropertyChanged(nameof(PageStateText));
        OnPropertyChanged(nameof(EnvironmentStateText));
        OnPropertyChanged(nameof(MessagesText));
    }

    public void MarkUnavailable(string detail)
    {
        IsWebReady = false;
        IsUnavailable = true;
        AdapterState = "WebView2 不可用";
        AdapterDetail = detail;
        OnPropertyChanged(nameof(PageStateText));
        OnPropertyChanged(nameof(EnvironmentStateText));
        OnPropertyChanged(nameof(MessagesText));
    }

    public void ApplySession(string? sessionId, int counter)
    {
        SessionId = sessionId ?? string.Empty;
        Counter = counter;
        OnPropertyChanged(nameof(SessionIdText));
        OnPropertyChanged(nameof(MessagesText));
    }

    public void NoteReload()
    {
        ReloadCount++;
        OnPropertyChanged(nameof(MessagesText));
    }

    partial void OnCounterChanged(int value) => OnPropertyChanged(nameof(MessagesText));

    partial void OnSessionIdChanged(string value) => OnPropertyChanged(nameof(SessionIdText));
}
