using HIS.Portal.Host.Navigation;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Host.Shell;

public enum ShellSearchKind
{
    PlatformPage,
    DemoPreview,
}

public sealed record ShellSearchEntry(
    ShellSearchKind Kind,
    string Title,
    string Subtitle,
    string AccessibleName,
    PageKey? PageKey = null,
    string? DemoKey = null)
{
    public bool IsRealPlatformPage => Kind == ShellSearchKind.PlatformPage;

    public bool OpensBusinessPage => false;
}

public sealed record ShellSearchResults(
    IReadOnlyList<ShellSearchEntry> RealPages,
    IReadOnlyList<ShellSearchEntry> DemoPreviews)
{
    public int Count => RealPages.Count + DemoPreviews.Count;

    public IEnumerable<ShellSearchEntry> All => RealPages.Concat(DemoPreviews);

    public ShellSearchEntry? First => RealPages.FirstOrDefault() ?? DemoPreviews.FirstOrDefault();
}

/// <summary>
/// Pure search index used by the shell and unit tests. Real platform entries carry a host-only
/// PageKey; demo entries carry a DemoShellPreview key and can never open a page.
/// </summary>
public static class ShellSearchIndex
{
    private static readonly ShellSearchEntry[] PlatformEntries =
    [
        new(
            ShellSearchKind.PlatformPage,
            "平台工作区",
            "宿主引导页 · 导航、标签与快捷键",
            "打开平台工作区",
            HostPageKeys.Workspace),
        new(
            ShellSearchKind.PlatformPage,
            "运行诊断",
            "宿主实例、存储、插件状态与最近事件",
            "打开运行诊断",
            HostPageKeys.Diagnostics),
    ];

    public static ShellSearchResults Search(string? query)
    {
        var text = query?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            return new ShellSearchResults(
                PlatformEntries,
                DemoShellPreview.All.Select(ToEntry).ToArray());
        }

        var real = PlatformEntries
            .Where(entry => Matches(entry, text))
            .ToArray();
        var demo = DemoShellPreview.Match(text).Select(ToEntry).ToArray();
        return new ShellSearchResults(real, demo);
    }

    private static bool Matches(ShellSearchEntry entry, string text) =>
        entry.Title.Contains(text, StringComparison.OrdinalIgnoreCase)
        || entry.Subtitle.Contains(text, StringComparison.OrdinalIgnoreCase)
        || entry.PageKey?.ToString().Contains(text, StringComparison.OrdinalIgnoreCase) == true;

    private static ShellSearchEntry ToEntry(DemoPreviewItem item) =>
        new(
            ShellSearchKind.DemoPreview,
            item.NavTitle,
            $"{DemoShellPreview.Marker} · {item.Summary}",
            $"查看合成预览：{item.NavTitle}（{DemoShellPreview.Marker}）",
            DemoKey: item.Key);
}
