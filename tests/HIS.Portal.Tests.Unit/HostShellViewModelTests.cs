using HIS.Portal.Host.Bootstrap;
using HIS.Portal.Host.Diagnostics;
using HIS.Portal.Host.Shell;

namespace HIS.Portal.Tests.Unit;

public class HostShellViewModelTests
{
    [Fact]
    public void Update_RaisesPropertyChangedForEveryBoundShellFact()
    {
        var vm = new HostShellViewModel();
        var changed = new List<string>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName ?? string.Empty);
        var diagnostics = CreateDiagnostics();

        vm.Update(new HostShellViewModel.HostTabManagerView(
            2,
            "工作区",
            "host/workspace/default"), diagnostics);

        Assert.Equal("标签 2", vm.PageCountText);
        Assert.Equal("业务插件 0 · 暂无", vm.PluginCountText);
        Assert.Equal("工作台", vm.BreadcrumbSection);
        Assert.Equal("工作区", vm.BreadcrumbDetail);
        Assert.Equal(string.Empty, vm.BreadcrumbKey);
        Assert.Equal("就绪", vm.StatusText);
        Assert.StartsWith("本机 · 主实例 inst-", vm.InstanceText);
        Assert.Equal(string.Empty, vm.StoreText);
        Assert.False(vm.IsEmpty);
        Assert.Contains(nameof(HostShellViewModel.PageCountText), changed);
        Assert.Contains(nameof(HostShellViewModel.BreadcrumbDetail), changed);
        Assert.Contains(nameof(HostShellViewModel.IsEmpty), changed);
    }

    [Fact]
    public void EmptyUpdate_UsesWelcomeBreadcrumbAndSimpleStatus()
    {
        var vm = new HostShellViewModel();
        var diagnostics = CreateDiagnostics();

        vm.Update(new HostShellViewModel.HostTabManagerView(0, null, null), diagnostics);

        Assert.True(vm.IsEmpty);
        Assert.Equal("工作台", vm.BreadcrumbSection);
        Assert.Equal("欢迎", vm.BreadcrumbDetail);
        Assert.Equal(string.Empty, vm.BreadcrumbKey);
        Assert.Equal("就绪", vm.StatusText);
        Assert.Equal("业务插件 0 · 暂无", vm.PluginCountText);
    }

    [Fact]
    public void TransientStatus_RaisesStatusNotification()
    {
        var vm = new HostShellViewModel();
        var changed = new List<string>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName ?? string.Empty);

        vm.SetStatus("标签不支持拖出为独立窗口。");

        Assert.Equal("标签不支持拖出为独立窗口。", vm.StatusText);
        Assert.Contains(nameof(HostShellViewModel.StatusText), changed);
    }

    private static HostDiagnostics CreateDiagnostics() =>
        new(
            new HostOptions
            {
                StoreRoot = "C:\\test\\store",
                DiagnosticsDirectory = "C:\\test\\logs",
            },
            isPrimaryInstance: true,
            abandonedMutexRecovered: false,
            mutexName: "Local\\HIS.Portal.Tests");
}
