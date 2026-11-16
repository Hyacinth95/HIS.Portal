using Avalonia.Controls;
using HIS.Portal.Host.Diagnostics;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Host.Navigation;

public static class HostPageKeys
{
    public static PageKey Workspace { get; } = PageKey.ForHost("workspace");

    public static PageKey Diagnostics { get; } = PageKey.ForHost("diagnostics");
}

public sealed record HostPageViewDescriptor(IHostPage Page, Control View);

/// <summary>
/// Neutral platform pages only: workspace and diagnostics. No business page or page kind is
/// introduced in S0.
/// </summary>
public sealed class PlatformPage(string key, string title) : HostPage(PageKey.ForHost(key), title);

public sealed class PlatformPageFactory(HostDiagnostics diagnostics)
{
    public HostPageViewDescriptor CreateWorkspace() =>
        new(new PlatformPage("workspace", "平台工作区"), new WorkspaceView());

    public HostPageViewDescriptor CreateDiagnostics() =>
        new(new PlatformPage("diagnostics", "运行诊断"), new DiagnosticsView(diagnostics));
}
