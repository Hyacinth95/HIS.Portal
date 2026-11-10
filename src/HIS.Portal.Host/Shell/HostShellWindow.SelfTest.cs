using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using AvaloniaFluentUI.Controls;
using AvaloniaFluentUI.Controls.Primitives;
using HIS.Portal.Host.Navigation;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Host.Shell;

/// <summary>
/// Isolated, internal UI probes used only by the real-window self-test. These pages are host-owned
/// neutral shells; they never contain business content and are not reachable from normal shell
/// navigation or search.
/// </summary>
public partial class HostShellWindow
{
    internal sealed record TabHeaderEvidence(
        bool Found,
        string? Text,
        bool HasMaxWidth,
        bool HasEllipsis,
        string? ToolTip);

    internal bool CloseDialogVisible => CloseDialogOverlay.IsVisible;

    internal bool DemoModalOpen => DemoOverlay.IsVisible;

    internal bool IsFocusInsideDemoDialog => IsFocusWithin(DemoDialog);

    internal bool IsFocusInsideCloseDialog => IsFocusWithin(CloseDialogOverlay);

    internal bool ModalBackgroundInert =>
        !NavHost.IsEnabled
        && !BusinessTabs.IsEnabled
        && !PageHost.IsEnabled
        && !EmptyState.IsEnabled
        && !GlobalSearchBox.IsEnabled
        && !QuickEntryButton.IsEnabled
        && !NotificationButton.IsEnabled
        && !IdentityButton.IsEnabled;

    internal bool ModalBackgroundInteractive =>
        NavHost.IsEnabled
        && BusinessTabs.IsEnabled
        && PageHost.IsEnabled
        && EmptyState.IsEnabled
        && GlobalSearchBox.IsEnabled
        && QuickEntryButton.IsEnabled
        && NotificationButton.IsEnabled
        && IdentityButton.IsEnabled;

    internal string FocusedControlName =>
        (FocusManager?.GetFocusedElement() as Control)?.Name ?? "<none>";

    internal string? ActiveTabTitle => _tabs.Active?.Title;

    internal string ShellPageCountText => _viewModel.PageCountText;

    internal string ShellStatusText => _viewModel.StatusText;

    internal bool IsRealGroupExpanded => RealNavItems.IsVisible;

    internal bool IsDemoGroupExpanded => DemoNavItems.IsVisible;

    internal bool IsWorkbenchGroupExpanded => WorkbenchNavItems.IsVisible;

    internal bool NavItemsHaveNamesAndTooltips
    {
        get
        {
            var items = new[]
            {
                NavWorkspace,
                NavDiagnostics,
                NavIdentity,
                NavNotifications,
                NavPlugins,
                NavFavorites,
                NavBusinessSearch,
            };
            return items.All(item =>
                !string.IsNullOrWhiteSpace(AutomationProperties.GetName(item))
                && ToolTip.GetTip(item) is string tip
                && !string.IsNullOrWhiteSpace(tip));
        }
    }

    internal bool IsTabStripOverflowing
    {
        get
        {
            var scroller = BusinessTabs.GetVisualDescendants()
                .OfType<SingleDirectionScrollViewer>()
                .FirstOrDefault();
            return scroller is not null && scroller.Extent.Width > scroller.Viewport.Width + 1;
        }
    }

    internal bool IsActiveTabInViewport
    {
        get
        {
            if (_tabs.Active is not { } active)
                return false;

            var item = FindRealizedTab(active);
            if (item is null)
                return false;

            var point = item.TranslatePoint(new Point(0, 0), BusinessTabs);
            return point is { } p
                   && p.X >= -1
                   && p.X + item.Bounds.Width <= BusinessTabs.Bounds.Width + 1;
        }
    }

    internal bool RealizedTabsAreClosableAndNamed
    {
        get
        {
            var items = BusinessTabs.GetVisualDescendants().OfType<TabViewItem>().ToArray();
            return items.Length > 0
                   && items.All(item => item.IsClosable
                                        && !string.IsNullOrWhiteSpace(AutomationProperties.GetName(item)));
        }
    }

    internal bool IsNavWorkspaceActive => NavWorkspace.Classes.Contains("active");

    internal bool IsNavDiagnosticsActive => NavDiagnostics.Classes.Contains("active");

    internal bool IsDemoNavActive(string key) => key switch
    {
        "identity" => NavIdentity.Classes.Contains("active"),
        "notifications" => NavNotifications.Classes.Contains("active"),
        "plugins" => NavPlugins.Classes.Contains("active"),
        "favorites" => NavFavorites.Classes.Contains("active"),
        "business-search" => NavBusinessSearch.Classes.Contains("active"),
        _ => false,
    };

    internal TabHeaderEvidence InspectActiveTabHeader()
    {
        if (_tabs.Active is not { } active)
            return new TabHeaderEvidence(false, null, false, false, null);

        var item = FindRealizedTab(active);
        if (item is null)
            return new TabHeaderEvidence(false, null, false, false, null);

        var title = item.GetVisualDescendants()
            .OfType<TextBlock>()
            .FirstOrDefault(text => string.Equals(text.Text, active.Title, StringComparison.Ordinal));
        if (title is null)
            return new TabHeaderEvidence(false, null, false, false, null);

        return new TabHeaderEvidence(
            true,
            title.Text,
            title.MaxWidth is > 0 and < double.PositiveInfinity,
            title.TextTrimming == TextTrimming.CharacterEllipsis,
            ToolTip.GetTip(title) as string);
    }

    internal async Task<IHostPage?> OpenNeutralProbeAsync(
        string suffix,
        string title,
        bool dirty = false)
    {
        var key = PageKey.ForHost($"probe-{suffix}");
        var existing = _tabs.Find(key);
        if (existing is not null)
        {
            await _tabs.ActivateAsync(existing).ConfigureAwait(true);
            return existing;
        }

        var page = dirty
            ? new SelfTestDirtyPage(key, title)
            : (HostPage)new PlatformPage($"probe-{suffix}", title);
        if (page is SelfTestDirtyPage dirtyPage)
            dirtyPage.MarkDirty();
        var view = new Border
        {
            Background = Brushes.White,
            Padding = new Thickness(24),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = "中性 UI 探针",
                        FontSize = 11,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = new SolidColorBrush(Color.Parse("#B54708")),
                    },
                    new TextBlock
                    {
                        Text = title,
                        FontSize = 20,
                        FontWeight = FontWeight.SemiBold,
                        TextWrapping = TextWrapping.Wrap,
                    },
                    new TextBlock
                    {
                        Text = "仅用于真实窗口自测：验证长标签省略、横向滚动、活动标签可见和关闭确认。"
                               + "此页不是业务页面，也不由正常导航或搜索打开。",
                        FontSize = 12,
                        Foreground = new SolidColorBrush(Color.Parse("#667085")),
                        TextWrapping = TextWrapping.Wrap,
                    },
                },
            },
        };

        _views[page] = view;
        var result = await _tabs.OpenAsync(page).ConfigureAwait(true);
        if (result == HostPageOpenResult.Opened)
            return page;

        _views.Remove(page);
        (view as IDisposable)?.Dispose();
        return result == HostPageOpenResult.Activated ? _tabs.Find(key) : null;
    }

    internal void MarkProbeClean(IHostPage page)
    {
        if (page is SelfTestDirtyPage dirty)
            dirty.MarkClean();
    }

    internal async Task CloseAllPagesForSelfTestAsync()
    {
        foreach (var page in _tabs.Documents.ToArray())
        {
            if (page.CanClose)
                await ClosePageAsync(page).ConfigureAwait(true);
        }
    }

    internal void SetNavigationCollapsedForSelfTest(bool collapsed) =>
        SetNavigationCollapsed(collapsed);

    internal void ToggleRealGroupForSelfTest() =>
        OnToggleRealGroup(RealGroupHeader, new RoutedEventArgs());

    internal void ToggleDemoGroupForSelfTest() =>
        OnToggleDemoGroup(DemoGroupHeader, new RoutedEventArgs());

    internal void ToggleWorkbenchGroupForSelfTest() =>
        OnToggleWorkbenchGroup(WorkbenchGroupHeader, new RoutedEventArgs());

    internal bool FocusNavForSelfTest(string key)
    {
        var control = key switch
        {
            "workspace" => NavWorkspace,
            "diagnostics" => NavDiagnostics,
            "identity" => NavIdentity,
            "notifications" => NavNotifications,
            "plugins" => NavPlugins,
            "favorites" => NavFavorites,
            "business-search" => NavBusinessSearch,
            _ => null,
        };
        if (control is null)
            return false;
        control.Focus();
        return control.IsFocused;
    }

    internal void CloseDemoPreviewForSelfTest() => CloseDemoPreview(restoreFocus: false);

    internal void OpenDemoPreviewForSelfTest(string key, Control? returnFocus = null) =>
        OpenDemoPreview(key, returnFocus);

    internal void CloseSearchForSelfTest() => CloseSearch(restoreFocus: false);

    internal void OpenSearchForSelfTest() => OpenSearch();

    internal void SetSearchTextForSelfTest(string text)
    {
        GlobalSearchBox.Text = text;
        GlobalSearchBox.Focus();
        GlobalSearchBox.SelectAll();
    }

    internal async Task SetWindowSizeForSelfTestAsync(double width, double height)
    {
        Width = width;
        Height = height;
        UpdateLayout();
        await Task.Delay(120).ConfigureAwait(true);
        UpdateLayout();
    }

    private TabViewItem? FindRealizedTab(IHostPage page) =>
        BusinessTabs.GetVisualDescendants()
            .OfType<TabViewItem>()
            .FirstOrDefault(tab => ReferenceEquals(tab.Tag, page));

    private bool IsFocusWithin(Control scope)
    {
        if (FocusManager?.GetFocusedElement() is not Control focused)
            return false;
        return ReferenceEquals(focused, scope)
               || focused.GetVisualAncestors().Contains(scope);
    }

    private sealed class SelfTestDirtyPage(PageKey key, string title) : HostPage(key, title)
    {
        public void MarkDirty() => SetEditState(PageEditState.Dirty);

        public void MarkClean() => SetEditState(PageEditState.Clean);
    }
}
