using HIS.Portal.Host.Navigation;
using HIS.Portal.Host.Shell;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Tests.Unit;

public class DemoShellPreviewTests
{
    [Fact]
    public void AllItems_AreSyntheticAndExplicitlyMarked()
    {
        Assert.NotEmpty(DemoShellPreview.All);
        Assert.All(DemoShellPreview.All, item =>
        {
            Assert.Equal(DemoShellPreview.Marker, item.Badge);
            Assert.Contains("合成", item.Title, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(item.Summary));
            Assert.False(string.IsNullOrWhiteSpace(item.Footer));
        });
        Assert.Contains("不会保存真实数据", DemoShellPreview.Disclosure, StringComparison.Ordinal);
        Assert.Contains("不会改变登录或权限", DemoShellPreview.Disclosure, StringComparison.Ordinal);
        Assert.DoesNotContain("store", DemoShellPreview.Disclosure, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AllItems_HaveUniqueKeysAndDedicatedSearchTerms()
    {
        var keys = DemoShellPreview.All.Select(item => item.Key).ToArray();
        Assert.Equal(keys.Length, keys.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(DemoShellPreview.All.Count, DemoShellPreview.Match(null).Count);
        Assert.All(DemoShellPreview.All, item =>
            Assert.DoesNotContain("平台", item.SearchKeywords, StringComparison.Ordinal));
        Assert.Empty(DemoShellPreview.Match("平台"));
        Assert.Single(DemoShellPreview.Match("通知"));
        Assert.Equal("notifications", DemoShellPreview.Match("通知").Single().Key);
    }

    [Fact]
    public void Search_ReturnsOnlyHostPagesAndNeverMarksDemosAsBusinessPages()
    {
        var all = ShellSearchIndex.Search(null);
        Assert.Equal(2, all.RealPages.Count);
        Assert.Equal(DemoShellPreview.All.Count, all.DemoPreviews.Count);
        Assert.All(all.RealPages, entry =>
        {
            Assert.Equal(ShellSearchKind.PlatformPage, entry.Kind);
            Assert.NotNull(entry.PageKey);
            Assert.Equal("host", entry.PageKey!.Value.PluginId.Value);
            Assert.Null(entry.DemoKey);
            Assert.False(entry.OpensBusinessPage);
        });
        Assert.All(all.DemoPreviews, entry =>
        {
            Assert.Equal(ShellSearchKind.DemoPreview, entry.Kind);
            Assert.Null(entry.PageKey);
            Assert.NotNull(entry.DemoKey);
            Assert.False(entry.OpensBusinessPage);
            Assert.Equal(
                DemoShellPreview.Find(entry.DemoKey)?.SearchSummary,
                entry.Subtitle);
        });
    }

    [Fact]
    public void Search_PlatformMatchesOnlyRealPages()
    {
        var result = ShellSearchIndex.Search("平台");
        Assert.Single(result.RealPages);
        Assert.Equal(HostPageKeys.Workspace, result.RealPages[0].PageKey!.Value);
        Assert.Empty(result.DemoPreviews);
    }

    [Fact]
    public void Search_NotificationFindsExplicitDemoButNoRealPage()
    {
        var result = ShellSearchIndex.Search("通知");
        Assert.Empty(result.RealPages);
        Assert.Single(result.DemoPreviews);
        Assert.Equal("notifications", result.DemoPreviews[0].DemoKey);
        Assert.Equal(
            DemoShellPreview.Find("notifications")?.SearchSummary,
            result.DemoPreviews[0].Subtitle);
    }

    [Fact]
    public void Search_DiagnosticsAndWorkspaceDoNotPullDemos()
    {
        var diagnostics = ShellSearchIndex.Search("诊断");
        Assert.Single(diagnostics.RealPages);
        Assert.Equal(HostPageKeys.Diagnostics, diagnostics.RealPages[0].PageKey!.Value);
        Assert.Empty(diagnostics.DemoPreviews);

        var workspace = ShellSearchIndex.Search("工作区");
        Assert.Single(workspace.RealPages);
        Assert.Equal(HostPageKeys.Workspace, workspace.RealPages[0].PageKey!.Value);
        Assert.Empty(workspace.DemoPreviews);
    }

    [Fact]
    public void Search_NoResult_ReturnsEmptyGroups()
    {
        var result = ShellSearchIndex.Search("不存在的页面或演示");
        Assert.Empty(result.RealPages);
        Assert.Empty(result.DemoPreviews);
        Assert.Null(result.First);
    }
}
