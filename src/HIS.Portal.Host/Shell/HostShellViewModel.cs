using System.ComponentModel;
using System.Runtime.CompilerServices;
using HIS.Portal.Host.Diagnostics;

namespace HIS.Portal.Host.Shell;

public sealed class HostShellViewModel : INotifyPropertyChanged
{
    private string _statusText = "就绪";
    private string _pageCountText = "标签 0";
    private string _pluginCountText = "暂无业务插件";
    private string _activePageTitle = "欢迎";
    private string _activePageKey = string.Empty;
    private string _breadcrumbSection = "工作台";
    private string _breadcrumbDetail = "欢迎";
    private string _breadcrumbKey = string.Empty;
    private string _instanceText = "本机";
    private string _storeText = string.Empty;
    private bool _isEmpty = true;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string StatusText => _statusText;

    public string PageCountText => _pageCountText;

    public string PluginCountText => _pluginCountText;

    public string ActivePageTitle => _activePageTitle;

    public string ActivePageKey => _activePageKey;

    public string BreadcrumbSection => _breadcrumbSection;

    public string BreadcrumbDetail => _breadcrumbDetail;

    public string BreadcrumbKey => _breadcrumbKey;

    public string InstanceText => _instanceText;

    public string StoreText => _storeText;

    public bool IsEmpty => _isEmpty;

    public void Update(HostTabManagerView view, HostDiagnostics diagnostics)
    {
        var snapshot = diagnostics.Snapshot();
        var empty = view.DocumentCount == 0;
        SetField(ref _isEmpty, empty, nameof(IsEmpty));
        SetField(ref _pageCountText, $"标签 {view.DocumentCount}", nameof(PageCountText));
        SetField(ref _pluginCountText, "业务插件 0 · 暂无", nameof(PluginCountText));
        SetField(ref _activePageTitle, view.ActiveTitle ?? "欢迎", nameof(ActivePageTitle));
        SetField(ref _activePageKey, view.ActiveKey ?? string.Empty, nameof(ActivePageKey));
        SetField(ref _breadcrumbSection, "工作台", nameof(BreadcrumbSection));
        SetField(
            ref _breadcrumbDetail,
            empty ? "欢迎" : view.ActiveTitle ?? "未命名页面",
            nameof(BreadcrumbDetail));
        SetField(ref _breadcrumbKey, string.Empty, nameof(BreadcrumbKey));
        var instanceSuffix = snapshot.InstanceId.Length > 12
            ? snapshot.InstanceId[^8..]
            : snapshot.InstanceId;
        SetField(
            ref _instanceText,
            $"本机 · {(snapshot.IsPrimaryInstance ? "主实例" : "第二实例")} inst-{instanceSuffix}",
            nameof(InstanceText));
        SetField(ref _storeText, string.Empty, nameof(StoreText));
        SetField(ref _statusText, "就绪", nameof(StatusText));
    }

    /// <summary>Transient shell feedback; the next Update restores the normal host status.</summary>
    public void SetStatus(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        SetField(ref _statusText, text, nameof(StatusText));
    }

    public sealed record HostTabManagerView(int DocumentCount, string? ActiveTitle, string? ActiveKey);

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
