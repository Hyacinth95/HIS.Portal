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

    public void Refresh()
    {
        if (_disposed)
            return;

        RefreshCount++;
        var snapshot = _diagnostics.Snapshot();

        InstanceStatusText.Text = snapshot.IsPrimaryInstance ? "主实例" : "第二实例";
        PluginStatusText.Text = "0 个插件";
        TabStatusText.Text = $"标签 {snapshot.PagesOpened - snapshot.PagesClosed}";
        InstanceIdValue.Text = snapshot.InstanceId;
        ProcessIdValue.Text = snapshot.ProcessId.ToString();
        StartedAtValue.Text = snapshot.StartedAtUtc.ToString("O");
        RuntimeValue.Text = $".NET {snapshot.RuntimeVersion}";
        OsValue.Text = snapshot.OperatingSystem;
        MutexValue.Text = snapshot.MutexName;
        MutexRecoveredValue.Text = snapshot.AbandonedMutexRecovered ? "是（已接管）" : "否";
        StoreRootValue.Text = snapshot.StoreRoot;
        DiagnosticsDirectoryValue.Text = snapshot.DiagnosticsDirectory;
        StoreWriteValue.Text = "未实现（S0 不写 store）";
        PluginLoaderValue.Text = snapshot.PluginLoadingImplemented ? "已实现" : "未实现（无加载器）";
        NoPluginsValue.Text = snapshot.NoPlugins ? "已请求（空启动）" : "未请求";
        SafeModeValue.Text = snapshot.SafeMode ? "已请求（已记录）" : "未请求";
        OpenedCountValue.Text = snapshot.PagesOpened.ToString();
        ClosedCountValue.Text = snapshot.PagesClosed.ToString();
        ReleasedCountValue.Text = snapshot.PagesReleased.ToString();
        ActivationCountValue.Text = snapshot.ActivationRequestCount.ToString();

        var events = snapshot.Events.TakeLast(40).Reverse().ToArray();
        EventCountText.Text = $"显示 {events.Length} / 共 {snapshot.Events.Count} 条";
        EventListPanel.Children.Clear();
        if (events.Length == 0)
        {
            EventListPanel.Children.Add(new TextBlock
            {
                Text = "暂无事件。",
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.Parse("#667085")),
                Margin = new Thickness(4, 8),
            });
            return;
        }

        foreach (var item in events)
        {
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("78,86,*"),
                Margin = new Thickness(2, 3),
            };
            row.Children.Add(new TextBlock
            {
                Text = item.TimestampUtc.ToLocalTime().ToString("HH:mm:ss.fff"),
                FontFamily = new FontFamily("Cascadia Mono, Consolas, monospace"),
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.Parse("#667085")),
            });
            var category = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#F2F4F7")),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = new TextBlock
                {
                    Text = item.Category,
                    FontSize = 9,
                    Foreground = new SolidColorBrush(Color.Parse("#475467")),
                },
            };
            Grid.SetColumn(category, 1);
            row.Children.Add(category);
            var message = new TextBlock
            {
                Text = item.Message,
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.Parse("#344054")),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(8, 0, 0, 0),
            };
            Grid.SetColumn(message, 2);
            row.Children.Add(message);

            EventListPanel.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.Parse("#FBFCFE")),
                BorderBrush = new SolidColorBrush(Color.Parse("#EEF2F6")),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(4, 3),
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
