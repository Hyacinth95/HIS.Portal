using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using HIS.Portal.Host.Diagnostics;

namespace HIS.Portal.Host.Navigation;

public partial class DiagnosticsView : UserControl, IDisposable
{
    private readonly HostDiagnostics _diagnostics;
    private readonly EventHandler _changedHandler;
    private bool _disposed;

    public DiagnosticsView(HostDiagnostics diagnostics)
    {
        _diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        _changedHandler = OnDiagnosticsChanged;

        InitializeComponent();
        _diagnostics.Changed += _changedHandler;
        AttachedToVisualTree += (_, _) => Refresh();
        Refresh();
    }

    public int RefreshCount { get; private set; }

    public bool IsDisposed => _disposed;

    public bool EmptyEventStateVisible => EventEmptyState.IsVisible;

    public void Refresh()
    {
        if (_disposed)
            return;

        RefreshCount++;
        var snapshot = _diagnostics.Snapshot();
        var openTabs = Math.Max(0, snapshot.PagesOpened - snapshot.PagesClosed);

        SnapshotTimeText.Text = DateTime.Now.ToString("HH:mm:ss");
        StatInstanceValue.Text = snapshot.IsPrimaryInstance ? "主实例" : "第二实例";
        StatInstanceDetail.Text = snapshot.IsPrimaryInstance ? "第二实例：未运行" : "已取得单实例锁";
        StatPluginValue.Text = "0";
        StatPluginDetail.Text = "暂无业务插件";
        StatTabValue.Text = openTabs.ToString();
        StatTabDetail.Text = "当前已打开页面";
        StatRunValue.Text = "运行中";
        StatRunDetail.Text = snapshot.SafeMode ? "安全模式 · 仅平台页" : "空启动 · 非安全模式";

        InstanceIdValue.Text = snapshot.InstanceId;
        ProcessIdValue.Text = snapshot.ProcessId.ToString();
        StartedAtValue.Text = snapshot.StartedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        RuntimeValue.Text = $"桌面运行时 · {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture} · .NET {snapshot.RuntimeVersion}";
        OsValue.Text = snapshot.OperatingSystem;
        MutexValue.Text = snapshot.IsPrimaryInstance ? "已持有单实例锁" : "未持有单实例锁";
        ToolTip.SetTip(MutexValue, snapshot.MutexName);
        MutexRecoveredValue.Text = snapshot.AbandonedMutexRecovered ? "是 · 已接管" : "无 · 上次正常退出";

        StoreRootValue.Text = snapshot.StoreRoot;
        DiagnosticsDirectoryValue.Text = snapshot.DiagnosticsDirectory;
        ToolTip.SetTip(StoreRootValue, snapshot.StoreRoot);
        ToolTip.SetTip(DiagnosticsDirectoryValue, snapshot.DiagnosticsDirectory);
        StoreWriteValue.Text = "只读展示（本页不写 store）";

        PluginLoaderValue.Text = snapshot.PluginLoadingImplemented ? "已加载" : "未加载（没有可用插件）";
        NoPluginsValue.Text = snapshot.NoPlugins ? "空启动" : "普通启动";
        SafeModeValue.Text = snapshot.SafeMode ? "安全模式" : "非安全模式";

        OpenedCountValue.Text = snapshot.PagesOpened.ToString();
        ClosedCountValue.Text = snapshot.PagesClosed.ToString();
        ReleasedCountValue.Text = snapshot.PagesReleased.ToString();
        ActivationCountValue.Text = snapshot.ActivationRequestCount.ToString();

        var events = snapshot.Events.TakeLast(40).Reverse().ToArray();
        EventCountText.Text = $"显示 {events.Length} 条 · 最多保留 40 条";
        EventListPanel.Children.Clear();
        EventEmptyState.IsVisible = events.Length == 0;
        EventListPanel.IsVisible = events.Length > 0;
        if (events.Length == 0)
            return;

        foreach (var item in events)
        {
            var row = new Grid
            {
                Height = 30,
                Margin = new Thickness(10, 0),
                ColumnDefinitions = new ColumnDefinitions("84,78,*"),
            };
            row.Children.Add(new TextBlock
            {
                Text = item.TimestampUtc.ToLocalTime().ToString("HH:mm:ss"),
                FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.Parse("#536160")),
                VerticalAlignment = VerticalAlignment.Center,
            });

            var category = new Border
            {
                Classes = { "Tag" },
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = new TextBlock { Text = item.Category, FontSize = 11 },
            };
            if (string.Equals(item.Category, "标签", StringComparison.Ordinal))
                category.Classes.Add("Accent");
            else if (string.Equals(item.Category, "预览", StringComparison.Ordinal))
                category.Classes.Add("Syn");
            Grid.SetColumn(category, 1);
            row.Children.Add(category);

            var message = new TextBlock
            {
                Text = item.Message,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(message, 2);
            row.Children.Add(message);

            EventListPanel.Children.Add(new Border
            {
                BorderBrush = new SolidColorBrush(Color.Parse("#0E102826")),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = row,
            });
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _diagnostics.Changed -= _changedHandler;
    }

    private void OnRefreshClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => Refresh();

    private void OnDiagnosticsChanged(object? sender, EventArgs e)
    {
        if (_disposed)
            return;

        if (Dispatcher.UIThread.CheckAccess())
            Refresh();
        else
            Dispatcher.UIThread.Post(Refresh);
    }
}
