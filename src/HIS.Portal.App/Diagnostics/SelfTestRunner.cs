using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using HIS.Portal.Contracts;
using HIS.Portal.Navigation;
using HIS.Portal.Modules;
using HIS.Portal.Modules.Home;
using HIS.Portal.Modules.Outpatient;
using HIS.Portal.Modules.WebDemo;
using HIS.Portal.Shell;
using HIS.Portal.Shared;

namespace HIS.Portal.Diagnostics;

internal sealed class SelfTestRunner
{
    private readonly MainWindow _window;
    private readonly string _outputPath;
    private readonly string _runId;
    private readonly List<CheckResult> _checks = [];
    private readonly List<string> _notes = [];

    public SelfTestRunner(MainWindow window, string outputPath, string? runId = null)
    {
        _window = window;
        _outputPath = Path.GetFullPath(outputPath);
        _runId = string.IsNullOrWhiteSpace(runId)
            ? $"{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}-{Environment.ProcessId}-{Guid.NewGuid():N}"
            : runId;
    }

    public string RunId => _runId;

    public async Task RunAsync()
    {
        var startedAt = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        var desktop = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        var primaryScreen = _window.Screens.ScreenFromWindow(_window) ?? _window.Screens.Primary;
        var initialClientSize = _window.ClientSize;
        var passed = false;
        WebDemoView.InitializationTimeoutForTestOverride = TimeSpan.FromSeconds(45);

        try
        {
            await Task.Delay(1400);
            var home = _window.FindPage(PageKey.Home);
            Check("home-tab-initialized",
                home is not null && !home.IsClosable,
                $"首页存在且不可关闭：key={home?.Key.Value ?? "missing"}");
            Check("drag-tearout-disabled",
                _window.TabDragSafetyVerified,
                "CanReorderTabs=false，TabView 与内部 TabViewListView 的 AllowDrop 均为 false，TabDragStarting 取消拖拽。");
            Check("single-window-before",
                desktop is { Windows.Count: 1 },
                $"当前顶层窗口数：{desktop?.Windows.Count.ToString() ?? "unknown"}");

            await CheckFontWiring();

            var emptyQueuePage = _window.FindPage(PageKey.Home);
            var emptyQueueView = emptyQueuePage?.View;
            if (emptyQueueView is null)
                throw new InvalidOperationException("首页视图缺失，无法验证空队列。");
            var originalHomeContext = emptyQueueView.DataContext;
            var emptyWaitingHome = new HomeViewModel(new EmptyWaitingRepository(), _ => { });
            emptyQueueView.DataContext = emptyWaitingHome;
            await PumpAsync(150);
            Check("home-empty-waiting-queue",
                emptyWaitingHome.WaitingVisits == 0
                && emptyWaitingHome.WaitingQueue.Count == 0
                && emptyWaitingHome.NextWaiting is null
                && !emptyWaitingHome.HasWaitingPatient
                && emptyWaitingHome.WaitingBadgeText == "待接诊 0"
                && emptyWaitingHome.NextWaitingText == "当前没有待接诊患者",
                $"waiting={emptyWaitingHome.WaitingVisits}; queue={emptyWaitingHome.WaitingQueue.Count}; next='{emptyWaitingHome.NextWaitingText}'; badge='{emptyWaitingHome.WaitingBadgeText}'。");
            CaptureScreenshot("01b-home-empty-waiting");
            emptyQueueView.DataContext = originalHomeContext;
            await PumpAsync(80);

            _window.OpenPage(PageKey.VisitList);
            await PumpAsync(120);
            var list = _window.FindPage(PageKey.VisitList);
            Check("visit-list-opened",
                list?.ViewModel is VisitListViewModel,
                $"门诊接诊页存在：{list is not null}");

            if (list?.ViewModel is not VisitListViewModel listViewModel)
                throw new InvalidOperationException("门诊接诊页未创建，后续验收无法继续。");

            listViewModel.SearchText = "陆景行";
            await PumpAsync(80);
            Check("visit-list-filter",
                listViewModel.VisibleVisits.Count == 1
                && listViewModel.VisibleVisits[0].PatientName == "陆景行",
                $"搜索“陆景行”结果数：{listViewModel.VisibleVisits.Count}");
            listViewModel.ClearFilters();
            await PumpAsync(80);
            Check("visit-list-filter-clear",
                listViewModel.VisibleVisits.Count == 30,
                $"清除筛选后记录数：{listViewModel.VisibleVisits.Count}");

            var refreshGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            listViewModel.RefreshTestGate = refreshGate;
            var refreshTask = listViewModel.RefreshAsync();
            await PumpAsync(100);
            Check("visit-list-refresh-in-progress",
                listViewModel.RefreshInProgress,
                $"RefreshInProgress={listViewModel.RefreshInProgress}（可控测试门保持打开，不改变生产 160ms 延迟）。");
            CaptureScreenshot("02b-visit-list-refreshing");
            refreshGate.TrySetResult();
            listViewModel.RefreshTestGate = null;
            await refreshTask;
            await PumpAsync(120);
            Check("visit-list-refresh-completes",
                !listViewModel.RefreshInProgress
                && listViewModel.LastRefreshText.StartsWith("已刷新", StringComparison.Ordinal),
                $"RefreshInProgress={listViewModel.RefreshInProgress}; status={listViewModel.LastRefreshText}。");

            var documentCountBeforeSelection = _window.Tabs.Documents.Count;
            var pageCreatedBeforeSelection = _window.Diagnostics.PageCreated;
            listViewModel.SelectedVisit = listViewModel.VisibleVisits[1];
            await PumpAsync(80);
            Check("visit-list-selection-does-not-open",
                _window.Tabs.Documents.Count == documentCountBeforeSelection
                && _window.Diagnostics.PageCreated == pageCreatedBeforeSelection
                && ReferenceEquals(_window.ActivePage, list),
                $"仅选中一行后标签数={_window.Tabs.Documents.Count}，活动页仍为列表。");

            listViewModel.SearchText = "陆景行";
            await PumpAsync(80);
            Check("visit-list-filter-clears-vanished-selection",
                listViewModel.VisibleVisits.Count == 1
                && listViewModel.SelectedVisit is null
                && listViewModel.ShellStatusText.EndsWith("已选中清空", StringComparison.Ordinal)
                && _window.Tabs.Documents.Count == documentCountBeforeSelection,
                $"筛选“陆景行”后选中项={listViewModel.SelectedVisit?.VisitNo ?? "null"}，状态='{listViewModel.ShellStatusText}'，未自动选中首行，也未打开页面。");

            listViewModel.ClearFilters();
            await PumpAsync(80);
            Check("visit-list-filter-clear-keeps-no-selection",
                listViewModel.VisibleVisits.Count == 30 && listViewModel.SelectedVisit is null,
                "清除筛选后仍保持无选择，不会自动选中第一条。");

            var filterKeptSelection = listViewModel.VisibleVisits[0];
            listViewModel.SelectedVisit = filterKeptSelection;
            listViewModel.SearchText = "陆景行";
            await PumpAsync(80);
            Check("visit-list-filter-keeps-visible-selection",
                ReferenceEquals(listViewModel.SelectedVisit, filterKeptSelection)
                && listViewModel.VisibleVisits.Count == 1,
                $"记录仍在结果中时按就诊号恢复选中：{listViewModel.SelectedVisit?.VisitNo ?? "null"}。");
            listViewModel.ClearFilters();
            await PumpAsync(80);

            var records = _window.Repository.GetAll();
            var first = records[0];
            var second = records[1];
            var firstKey = PageKey.ForVisit(first.VisitNo);
            var secondKey = PageKey.ForVisit(second.VisitNo);

            var documentCountBeforeListOpen = _window.Tabs.Documents.Count;
            var pageCreatedBeforeListOpen = _window.Diagnostics.PageCreated;
            listViewModel.SelectedVisit = listViewModel.VisibleVisits[0];
            listViewModel.OpenSelected();
            await PumpAsync(150);
            Check("visit-list-open-selected-uses-visit-key",
                _window.FindPage(firstKey) is not null
                && _window.Tabs.Documents.Count == documentCountBeforeListOpen + 1
                && _window.Diagnostics.PageCreated == pageCreatedBeforeListOpen + 1,
                $"列表选中后打开详情：存在={_window.FindPage(firstKey) is not null}，标签数 {documentCountBeforeListOpen}->{_window.Tabs.Documents.Count}，PageCreated {pageCreatedBeforeListOpen}->{_window.Diagnostics.PageCreated}。");

            _window.ActivatePage(PageKey.VisitList);
            await PumpAsync(80);
            _window.OpenPage(firstKey);
            await PumpAsync(120);
            var detail = _window.FindPage(firstKey);
            if (detail?.ViewModel is not VisitDetailViewModel detailViewModel)
                throw new InvalidOperationException("首个接诊详情未创建。");

            var documentCountBeforeUnified = _window.Tabs.Documents.Count;
            var pageCreatedBeforeUnified = _window.Diagnostics.PageCreated;
            listViewModel.OpenVisit(first);
            listViewModel.OpenSelected();
            await PumpAsync(120);
            Check("visit-list-entry-paths-share-page-key",
                ReferenceEquals(_window.FindPage(firstKey), detail)
                && _window.Tabs.Documents.Count == documentCountBeforeUnified
                && _window.Diagnostics.PageCreated == pageCreatedBeforeUnified,
                "行内按钮与选中项打开最终复用同一个 PageKey，未创建第二个页面实例。");

            var documentCountBeforeDuplicate = _window.Tabs.Documents.Count;
            _window.OpenPage(firstKey);
            await PumpAsync(80);
            var duplicate = _window.FindPage(firstKey);
            Check("same-business-id-deduplicated",
                ReferenceEquals(detail, duplicate)
                && _window.Tabs.Documents.Count == documentCountBeforeDuplicate
                && _window.Tabs.Documents.Count(page => page.Key == firstKey) == 1,
                $"重复打开 {firstKey.Value} 后页实例相同，标签数保持 {_window.Tabs.Documents.Count}。");

            _window.OpenPage(secondKey);
            await PumpAsync(120);
            var detail2 = _window.FindPage(secondKey);
            Check("different-business-id-parallel",
                detail2 is not null
                && !ReferenceEquals(detail, detail2)
                && _window.Tabs.Documents.Count == documentCountBeforeDuplicate + 1,
                $"不同就诊号可并开：{firstKey.BusinessId} 与 {secondKey.BusinessId}。");

            var draftNote = $"自测草稿-{DateTime.Now:HHmmss}";
            var draftDiagnosis = "自测诊断：标签切换保留验证";
            detailViewModel.Notes = draftNote;
            detailViewModel.Diagnosis = draftDiagnosis;
            await PumpAsync(80);
            Check("draft-becomes-dirty",
                detailViewModel.IsDirty,
                "编辑备注与诊断后 IsDirty=true。");

            var viewReference = detail.View;
            var vmReference = detailViewModel;
            for (var i = 0; i < 10; i++)
            {
                _window.ActivatePage((i % 4) switch
                {
                    0 => PageKey.Home,
                    1 => PageKey.VisitList,
                    2 => firstKey,
                    _ => secondKey,
                });
                await PumpAsync(20);
            }

            _window.ActivatePage(firstKey);
            await PumpAsync(120);
            var afterTenSwitches = _window.FindPage(firstKey);
            Check("ten-switches-preserve-draft",
                ReferenceEquals(afterTenSwitches, detail)
                && ReferenceEquals(afterTenSwitches?.View, viewReference)
                && ReferenceEquals(afterTenSwitches?.ViewModel, vmReference)
                && detailViewModel.Notes == draftNote
                && detailViewModel.Diagnosis == draftDiagnosis
                && detailViewModel.IsDirty,
                $"十次切换后仍为同一 ViewModel/View，草稿与 Dirty 均保留（{draftNote}）。");

            if (detail.View is not VisitDetailView detailView)
                throw new InvalidOperationException("接诊详情视图类型不符。");

            var fixedIdentity = detailView.FixedIdentitySummary;
            detailView.DetailScrollViewer.ScrollToEnd();
            await PumpAsync(120);
            Check("detail-fixed-identity-and-save",
                fixedIdentity.Contains(first.PatientName, StringComparison.Ordinal)
                && fixedIdentity.Contains(first.VisitNo, StringComparison.Ordinal)
                && fixedIdentity.Contains(first.Department, StringComparison.Ordinal)
                && IsInsideWindow(detailView.SaveButton, _window),
                $"滚动至病历底部（offset={detailView.DetailScrollViewer.Offset.Y:0}）后固定摘要={fixedIdentity}，保存按钮仍在窗口内。");
            detailView.DetailScrollViewer.ScrollToHome();
            await PumpAsync(80);

            var originalWidth = _window.Width;
            var originalHeight = _window.Height;
            _window.Width = 1024;
            _window.Height = 540;
            await PumpAsync(350);
            if (Math.Abs(_window.ClientSize.Width - 1024) > 0.5)
            {
                _window.Width += 1024 - _window.ClientSize.Width;
                await PumpAsync(180);
            }

            if (Math.Abs(_window.ClientSize.Height - 540) > 0.5)
            {
                _window.Height += 540 - _window.ClientSize.Height;
                await PumpAsync(180);
            }

            var narrowClient = _window.ClientSize;
            var pageHost = _window.FindControl<Grid>("PageHost");
            Check("narrow-client-size-1024x540",
                Math.Abs(narrowClient.Width - 1024) < 0.5
                && narrowClient.Height >= 540
                && narrowClient.Height <= 600
                && pageHost is not null
                && !_window.NavCollapsed
                && Math.Abs(_window.NavWidth - 220) < 0.5,
                $"ClientSize={narrowClient.Width:0}x{narrowClient.Height:0}，PageHost={pageHost?.Bounds.Width:0}x{pageHost?.Bounds.Height:0}，导航展开={!_window.NavCollapsed}，导航宽={_window.NavWidth:0}。");

            _window.ActivatePage(PageKey.VisitList);
            await PumpAsync(320);
            var listView = list.View as VisitListView
                           ?? throw new InvalidOperationException("接诊列表视图类型不符。");
            await PumpAsync(100);
            var listColumns = listView.VisitDataGrid.Columns;
            var compactOrder = string.Join(
                ",",
                listColumns
                    .OrderBy(column => column.DisplayIndex)
                    .Where(column => column.IsVisible)
                    .Select(column => column.Header?.ToString()));
            var keyColumns = listColumns[0].IsVisible && listColumns[0].ActualWidth >= 80
                             && listColumns[5].IsVisible && listColumns[5].ActualWidth >= 70
                             && listColumns[6].IsVisible && listColumns[6].ActualWidth >= 50
                             && listColumns[2].IsVisible && listColumns[2].ActualWidth >= 70
                             && listColumns[1].IsVisible && listColumns[1].ActualWidth >= 70
                             && listColumns[3].IsVisible && listColumns[3].ActualWidth >= 90;
            var hiddenColumns = !listColumns[4].IsVisible
                                && !listColumns[7].IsVisible
                                && !listColumns[8].IsVisible
                                && !listColumns[9].IsVisible;
            var noHorizontalScroll = listView.VisitDataGrid.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled
                                     && listView.VisitDataGrid.Columns
                                         .Where(column => column.IsVisible)
                                         .Sum(column => column.ActualWidth)
                                     <= listView.VisitDataGrid.Bounds.Width + 1;
            var keyHeadersInside = new[] { "就诊号", "患者", "状态", "优先级", "性别 / 年龄", "就诊科室" }
                .All(header => IsHeaderFullyInside(listView.VisitDataGrid, header));
            Check("narrow-list-key-columns",
                listView.IsCompact
                && compactOrder == "就诊号,患者,状态,优先级,性别 / 年龄,就诊科室"
                && keyColumns
                && hiddenColumns
                && noHorizontalScroll
                && keyHeadersInside
                && listView.VisitDataGrid.Bounds.Height > 80,
                $"Client={narrowClient.Width:0}x{narrowClient.Height:0}，compact={listView.IsCompact}，列={compactOrder}，关键列宽={listColumns[0].ActualWidth:0}/{listColumns[5].ActualWidth:0}/{listColumns[6].ActualWidth:0}/{listColumns[2].ActualWidth:0}/{listColumns[1].ActualWidth:0}/{listColumns[3].ActualWidth:0}，隐藏={hiddenColumns}，无横滚={noHorizontalScroll}（hvis={listView.VisitDataGrid.HorizontalScrollBarVisibility}），表头在网格内={keyHeadersInside}。");
            CaptureScreenshot("02-narrow-visit-list");

            _window.ActivatePage(firstKey);
            await PumpAsync(300);
            var chiefComplaintBox = detailView.ChiefComplaintBoxControl;
            var detailScroll = detailView.DetailScrollViewer;
            detailScroll.ScrollToHome();
            await PumpAsync(100);
            var boxOrigin = chiefComplaintBox.TranslatePoint(new Point(0, 0), detailScroll);
            var boxInsideViewport = boxOrigin is { } boxPoint
                                    && boxPoint.X >= -1
                                    && boxPoint.Y >= -1
                                    && boxPoint.X + chiefComplaintBox.Bounds.Width <= detailScroll.Bounds.Width + 1
                                    && boxPoint.Y + chiefComplaintBox.Bounds.Height <= detailScroll.Bounds.Height + 1;
            var compactDetail = detailView.IsCompact
                                && !detailView.IsBasicInfoExpanded
                                && !detailView.BasicInfoCardControl.IsEffectivelyVisible
                                && detailView.CompactBasicInfoSummaryControl.IsEffectivelyVisible;
            Check("narrow-detail-first-screen-edit",
                compactDetail
                && boxInsideViewport
                && chiefComplaintBox.Bounds.Height >= 60
                && Math.Abs(detailScroll.Offset.Y) < 0.5
                && IsInsideWindow(detailView.SaveButton, _window)
                && IsInsideWindow(detailView.DetailCloseButton, _window)
                && detailView.FixedIdentitySummary.Contains(first.PatientName, StringComparison.Ordinal)
                && detailView.FixedIdentitySummary.Contains(first.VisitNo, StringComparison.Ordinal),
                $"compact={detailView.IsCompact}，资料收起={!detailView.IsBasicInfoExpanded}，主诉框={chiefComplaintBox.Bounds.Width:0}x{chiefComplaintBox.Bounds.Height:0}，位于滚动视口={boxInsideViewport}，scrollY={detailScroll.Offset.Y:0}，身份={detailView.FixedIdentitySummary}，保存/关闭在窗口内。");
            CaptureScreenshot("03-narrow-detail");

            detailView.BasicInfoToggleButtonControl.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PumpAsync(120);
            var basicInfoTexts = detailView.BasicInfoCardControl
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Count(text => !string.IsNullOrWhiteSpace(text.Text));
            var basicInfoExpanded = detailView.IsBasicInfoExpanded
                                    && detailView.BasicInfoCardControl.IsEffectivelyVisible
                                    && basicInfoTexts >= 10
                                    && ReferenceEquals(detailView.ChiefComplaintBoxControl, chiefComplaintBox);
            detailView.BasicInfoToggleButtonControl.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PumpAsync(100);
            Check("narrow-basic-info-expand",
                basicInfoExpanded
                && !detailView.IsBasicInfoExpanded
                && !detailView.BasicInfoCardControl.IsEffectivelyVisible
                && ReferenceEquals(detailView.ChiefComplaintBoxControl, chiefComplaintBox),
                $"展开资料后原字段可见={basicInfoExpanded}（文本块={basicInfoTexts}），再次收起={!detailView.IsBasicInfoExpanded}，主诉控件同一实例。");

            var narrowDetailViewModel = detail.ViewModel as VisitDetailViewModel
                                  ?? throw new InvalidOperationException("接诊详情 ViewModel 类型不符。");
            var draftBeforeResize = narrowDetailViewModel.ChiefComplaint;
            var detailBeforeResize = detailView;
            var chiefBeforeResize = chiefComplaintBox;
            var narrowListViewModel = list.ViewModel as VisitListViewModel
                                ?? throw new InvalidOperationException("接诊列表 ViewModel 类型不符。");
            narrowListViewModel.SelectedVisit = narrowListViewModel.VisibleVisits[0];
            await PumpAsync(100);
            var selectedBeforeResize = narrowListViewModel.SelectedVisit;

            _window.Width = 1440;
            _window.Height = 900;
            await PumpAsync(420);
            _window.ActivatePage(PageKey.VisitList);
            await PumpAsync(200);
            var wideListOrder = string.Join(
                ",",
                listColumns
                    .OrderBy(column => column.DisplayIndex)
                    .Where(column => column.IsVisible)
                    .Select(column => column.Header?.ToString()));
            var wideList = !listView.IsCompact
                           && listColumns.All(column => column.IsVisible)
                           && wideListOrder == "就诊号,患者,性别 / 年龄,就诊科室,接诊医生,状态,优先级,预约时间,主诉摘要,操作";
            _window.ActivatePage(firstKey);
            await PumpAsync(250);
            var wideDetail = !detailView.IsCompact
                             && !detailView.IsSidebarStacked
                             && detailView.IsBasicInfoExpanded
                             && detailView.BasicInfoCardControl.IsEffectivelyVisible
                             && Math.Abs(detailView.SidebarColumnWidth - 272) < 0.5;
            Check("wide-layout-restored",
                wideList && wideDetail,
                $"1440x900：列表宽屏={wideList}，列={wideListOrder}；详情双栏={wideDetail}，侧栏宽={detailView.SidebarColumnWidth:0}。");
            CaptureScreenshot("04-wide-detail");

            _window.Width = 1024;
            _window.Height = 540;
            await PumpAsync(420);
            _window.ActivatePage(PageKey.VisitList);
            await PumpAsync(180);
            var resizedListCompact = listView.IsCompact
                                     && listView.VisitDataGrid.Columns[9].IsVisible == false;
            _window.ActivatePage(firstKey);
            await PumpAsync(180);
            Check("narrow-resize-preserves-instance-draft",
                resizedListCompact
                && detailView.IsCompact
                && !detailView.IsBasicInfoExpanded
                && ReferenceEquals(detailView, detailBeforeResize)
                && ReferenceEquals(narrowDetailViewModel, detail.ViewModel)
                && ReferenceEquals(detailView.ChiefComplaintBoxControl, chiefBeforeResize)
                && narrowDetailViewModel.ChiefComplaint == draftBeforeResize
                && detailViewModel.IsDirty
                && ReferenceEquals(narrowListViewModel.SelectedVisit, selectedBeforeResize)
                && narrowListViewModel.SelectedVisit is not null,
                $"回到 1024x540：列表 compact={resizedListCompact}，选中保持={ReferenceEquals(narrowListViewModel.SelectedVisit, selectedBeforeResize)}，详情 compact={detailView.IsCompact}，同一 View/VM/TextBox=True，草稿='{draftBeforeResize}'，Dirty={narrowDetailViewModel.IsDirty}。");

            _window.ActivatePage(PageKey.VisitList);
            await PumpAsync(200);
            var departmentBeforeNav = listView.VisitDataGrid.Columns[3].ActualWidth;
            var listBeforeNav = listView;
            _window.SetNavigationCollapsedForTest(true);
            await PumpAsync(320);
            var departmentCollapsedNav = listView.VisitDataGrid.Columns[3].ActualWidth;
            var navListSame = ReferenceEquals(_window.FindPage(PageKey.VisitList)?.View, listBeforeNav)
                              && listView.IsCompact;
            _window.SetNavigationCollapsedForTest(false);
            await PumpAsync(320);
            var departmentExpandedNav = listView.VisitDataGrid.Columns[3].ActualWidth;
            Check("narrow-nav-width-reflow",
                navListSame
                && departmentCollapsedNav > departmentBeforeNav + 20
                && Math.Abs(departmentExpandedNav - departmentBeforeNav) < 3,
                $"侧栏折叠后科室列 {departmentBeforeNav:0}→{departmentCollapsedNav:0}，展开后 {departmentExpandedNav:0}；同一列表实例={navListSame}。");

            listView.UpdateLayoutForTest(899, 470);
            var listStaysCompact = listView.IsCompact;
            listView.UpdateLayoutForTest(951, 470);
            var listEntersWide = !listView.IsCompact;
            listView.UpdateLayoutForTest(950, 470);
            var listStaysWide = !listView.IsCompact;
            listView.UpdateLayoutForTest(899, 470);
            var listEntersCompact = listView.IsCompact;
            listView.UpdateLayoutForTest(960, 419);
            var listHeightCompact = listView.IsCompact;
            listView.UpdateLayoutForTest(960, 461);
            var listHeightWide = !listView.IsCompact;
            listView.UpdateLayoutForTest(960, 460);
            var listHeightStaysWide = !listView.IsCompact;
            listView.UpdateLayoutForTest(960, 419);
            var listHeightBackCompact = listView.IsCompact;
            listView.UpdateLayoutForTest(1024, 540);

            _window.ActivatePage(firstKey);
            await PumpAsync(150);
            detailView.UpdateLayoutForTest(999, 700);
            var detailStaysCompact = detailView.IsCompact;
            detailView.UpdateLayoutForTest(1000, 560);
            var detailEntersWide = !detailView.IsCompact;
            detailView.UpdateLayoutForTest(999, 700);
            var detailStaysWide = !detailView.IsCompact;
            detailView.UpdateLayoutForTest(979, 700);
            var detailEntersCompact = detailView.IsCompact;
            detailView.UpdateLayoutForTest(1100, 519);
            var detailHeightCompact = detailView.IsCompact;
            detailView.UpdateLayoutForTest(1100, 561);
            var detailHeightWide = !detailView.IsCompact;
            detailView.UpdateLayoutForTest(1100, 559);
            var detailHeightStaysWide = !detailView.IsCompact;
            detailView.UpdateLayoutForTest(1100, 519);
            var detailHeightBackCompact = detailView.IsCompact;
            detailView.UpdateLayoutForTest(1024, 540);
            Check("narrow-threshold-hysteresis",
                listStaysCompact && listEntersWide && listStaysWide && listEntersCompact
                && listHeightCompact && listHeightWide && listHeightStaysWide && listHeightBackCompact
                && detailStaysCompact && detailEntersWide && detailStaysWide && detailEntersCompact
                && detailHeightCompact && detailHeightWide && detailHeightStaysWide && detailHeightBackCompact,
                $"列表宽 899 保持紧凑={listStaysCompact}，951 宽={listEntersWide}，950 宽={listStaysWide}，899 紧凑={listEntersCompact}；列表高 419 紧凑={listHeightCompact}，461 宽={listHeightWide}，460 宽={listHeightStaysWide}，419 紧凑={listHeightBackCompact}；详情宽 999 紧凑={detailStaysCompact}，1000 宽={detailEntersWide}，999 宽={detailStaysWide}，979 紧凑={detailEntersCompact}；详情高 519 紧凑={detailHeightCompact}，561 宽={detailHeightWide}，559 宽={detailHeightStaysWide}，519 紧凑={detailHeightBackCompact}。");

            var detailSaveInside = IsInsideWindow(detailView.SaveButton, _window);
            var detailCloseInside = IsInsideWindow(detailView.DetailCloseButton, _window);
            var detailStacked = detailView.IsSidebarStacked;
            var navVisitInside = IsInsideWindow(
                _window.FindControl<Button>("NavVisitList") ?? throw new InvalidOperationException("主导航按钮缺失。"),
                _window);
            Check("narrow-window-critical-actions",
                detailStacked && detailSaveInside && detailCloseInside && navVisitInside
                && listView.VisitDataGrid.Bounds.Height > 80,
                $"1024x540 下详情侧栏下移={detailStacked}，保存={detailSaveInside}，关闭={detailCloseInside}，导航={navVisitInside}，列表高度={listView.VisitDataGrid.Bounds.Height:0}。");

            var documentCountBeforeNav = _window.Tabs.Documents.Count;
            _window.SetNavigationCollapsedForTest(true);
            await PumpAsync(220);
            var favoriteVisit = _window.FindControl<Button>("FavoriteVisitButton");
            var recentPages = _window.FindControl<ItemsControl>("RecentPagesList");
            var navHome = _window.FindControl<Button>("NavHome");
            var visitCountBadge = _window.FindControl<Border>("VisitCountBadge");
            var webLiveBadge = _window.FindControl<Border>("WebLiveBadge");
            var collapsedWidth = _window.NavWidth;
            var collapsedNavState = _window.NavCollapsed;
            var collapsedFavoriteVisible = favoriteVisit?.IsVisible;
            var collapsedRecentVisible = recentPages?.IsVisible;
            var collapsedHomeVisible = navHome?.IsVisible;
            var collapsedVisitBadgeVisible = visitCountBadge?.IsVisible;
            var collapsedWebBadgeVisible = webLiveBadge?.IsVisible;
            var collapsedNavOk = _window.NavCollapsed
                                 && Math.Abs(collapsedWidth - 44) < 0.5
                                 && favoriteVisit is { IsVisible: false }
                                 && recentPages is { IsVisible: false }
                                 && navHome is { IsVisible: true }
                                 && visitCountBadge is { IsVisible: false }
                                 && _window.Tabs.Documents.Count == documentCountBeforeNav;
            _window.SetNavigationCollapsedForTest(false);
            await PumpAsync(220);
            Check("nav-collapse-hides-auxiliary",
                collapsedNavOk,
                $"折叠后状态={collapsedNavState}，宽度={collapsedWidth:0}，收藏可见={collapsedFavoriteVisible}，最近打开可见={collapsedRecentVisible}，主导航可见={collapsedHomeVisible}，数字徽标可见={collapsedVisitBadgeVisible}，LIVE 徽标可见={collapsedWebBadgeVisible}。");
            Check("nav-expand-restores",
                !_window.NavCollapsed
                && Math.Abs(_window.NavWidth - 220) < 0.5
                && favoriteVisit is { IsVisible: true }
                && recentPages is { IsVisible: true }
                && visitCountBadge is { IsVisible: true }
                && _window.Tabs.Documents.Count == documentCountBeforeNav,
                $"展开后宽度={_window.NavWidth:0}，收藏、最近打开与徽标恢复，标签数保持 {_window.Tabs.Documents.Count}。");

            _window.Width = originalWidth;
            _window.Height = originalHeight;
            await PumpAsync(300);
            _window.ActivatePage(PageKey.Home);
            await PumpAsync(280);
            var homeView = _window.FindPage(PageKey.Home)?.View as HomeView
                           ?? throw new InvalidOperationException("首页视图缺失。");
            var nextWaitingButton = homeView.FindControl<Button>("NextWaitingButton");
            var waitingQueue = homeView.FindControl<ItemsControl>("WaitingQueueList");
            Check("home-first-screen-next-waiting",
                nextWaitingButton is not null
                && IsInsideWindow(nextWaitingButton, _window)
                && waitingQueue is { ItemCount: > 0 },
                $"下一位患者按钮位于首屏={nextWaitingButton is not null && IsInsideWindow(nextWaitingButton, _window)}，待处理患者条目={waitingQueue?.ItemCount ?? 0}。");
            CaptureScreenshot("01-home-wide");

            _window.ActivatePage(firstKey);
            await PumpAsync(220);

            var canceled = await _window.CancelCloseThroughDialogForTestAsync(detail);
            await PumpAsync(100);
            Check("cancel-close-preserves-draft",
                !canceled
                && ReferenceEquals(_window.FindPage(firstKey), detail)
                && detailViewModel.Notes == draftNote
                && detailViewModel.IsDirty,
                $"canceled={canceled}; pagePresent={_window.FindPage(firstKey) is not null}; sameInstance={ReferenceEquals(_window.FindPage(firstKey), detail)}; notesMatch={detailViewModel.Notes == draftNote}; dirty={detailViewModel.IsDirty}; actualNotes={detailViewModel.Notes}");

            var savedAndClosed = await _window.TryCloseForTestAsync(detail, CloseDecision.Save);
            await PumpAsync(120);
            var savedRecord = _window.Repository.Find(first.VisitNo);
            Check("save-close-updates-memory",
                savedAndClosed
                && _window.FindPage(firstKey) is null
                && savedRecord?.Notes == draftNote
                && savedRecord?.Diagnosis == draftDiagnosis,
                $"closed={savedAndClosed}; pagePresent={_window.FindPage(firstKey) is not null}; repoNotes={savedRecord?.Notes ?? "null"}; expected={draftNote}; repoDiagnosis={savedRecord?.Diagnosis ?? "null"}");

            _window.OpenPage(firstKey);
            await PumpAsync(120);
            var reopened = _window.FindPage(firstKey);
            var reopenedViewModel = reopened?.ViewModel as VisitDetailViewModel;
            Check("reopen-detail-new-instance",
                reopened is not null
                && !ReferenceEquals(reopened, detail)
                && reopenedViewModel is not null
                && !reopenedViewModel.IsDirty
                && reopenedViewModel.Notes == draftNote,
                "关闭后重新打开按就诊号重建 View，读取到保存后的草稿且 Dirty=false。");

            if (reopened is null || reopenedViewModel is null)
                throw new InvalidOperationException("重开后的接诊详情未创建。");

            reopenedViewModel.Notes = "放弃测试：此内容不应写入仓储";
            await PumpAsync(60);
            var discardClosed = await _window.TryCloseForTestAsync(reopened, CloseDecision.Discard);
            await PumpAsync(120);
            var afterDiscard = _window.Repository.Find(first.VisitNo);
            Check("discard-close-keeps-saved-data",
                discardClosed
                && _window.FindPage(firstKey) is null
                && afterDiscard?.Notes == draftNote,
                "放弃更改并关闭后，仓储中仍是上一次保存的内容。");

            if (detail2 is not null)
            {
                await _window.TryCloseForTestAsync(detail2, CloseDecision.Discard);
                await PumpAsync(100);
            }

            _window.OpenPage(PageKey.WebDemo);
            await PumpAsync(220);
            var webPage = _window.FindPage(PageKey.WebDemo);
            var webView = webPage?.View as WebDemoView;
            Check("web-page-created",
                webPage is not null && webView is not null,
                "检查申请页已创建官方 NativeWebView。");

            if (webPage is null || webView is null)
                throw new InvalidOperationException("WebView 页面未创建。");

            await webView.WaitForReadyAsync(TimeSpan.FromSeconds(45));
            var bridgeReady = await webView.ProbeBridgeAsync();
            Check("real-webview-ready",
                webView.HasLiveAdapter && bridgeReady,
                $"适配器={webView.AdapterDescription}; NativeHandle={webView.NativeHandle?.ToString() ?? "null"}; JS bridge={bridgeReady}");
            CaptureScreenshot("05-web-demo");

            var initialState = await webView.ReadStateAsync()
                               ?? throw new InvalidOperationException("无法读取初始 DOM 状态。");
            var webNote = $"跨标签保留-{DateTime.Now:HHmmss}";
            await webView.ExecuteScriptAsync(
                $"document.getElementById('note').value={JsonSerializer.Serialize(webNote)};" +
                "document.getElementById('note').dispatchEvent(new Event('input',{bubbles:true}));" +
                "'ok'");
            await webView.IncrementCounterAsync();
            await webView.IncrementCounterAsync();
            await webView.IncrementCounterAsync();
            var beforeSwitch = await webView.ReadStateAsync()
                               ?? throw new InvalidOperationException("无法读取切换前 DOM 状态。");
            Check("webview-dom-editable",
                beforeSwitch.Note == webNote && beforeSwitch.Counter == 6,
                $"DOM 输入={beforeSwitch.Note}（期望 {webNote}），计数={beforeSwitch.Counter}，会话={beforeSwitch.SessionId}。");

            var diagnosticsDefaultOpen = webView.DiagnosticsOpen;
            var defaultOpenVisual = webView.DiagnosticsPanelVisible
                                    && Math.Abs(webView.DiagnosticsColumnWidth - 284) < 0.5
                                    && webView.DiagnosticsButtonText == "收起诊断区";
            var adapterBeforeDiagnostics = webView.AdapterCreatedCount;
            var navigationStartedBeforeDiagnostics = webView.NavigationStartedCount;
            for (var i = 0; i < 20; i++)
            {
                webView.SetDiagnosticsOpenForTest(true);
                await PumpAsync(15);
                webView.SetDiagnosticsOpenForTest(false);
                await PumpAsync(15);
            }

            var afterDiagnostics = await webView.ReadStateAsync();
            var closedVisual = !webView.DiagnosticsPanelVisible
                               && Math.Abs(webView.DiagnosticsColumnWidth) < 0.5
                               && webView.DiagnosticsButtonText == "展开诊断区";
            Check("webview-diagnostics-toggle-20",
                diagnosticsDefaultOpen
                && defaultOpenVisual
                && !webView.DiagnosticsOpen
                && closedVisual
                && webView.HasLiveAdapter
                && webView.AdapterCreatedCount == adapterBeforeDiagnostics
                && webView.NavigationStartedCount == navigationStartedBeforeDiagnostics
                && afterDiagnostics is not null
                && afterDiagnostics.Note == webNote
                && afterDiagnostics.Counter == beforeSwitch.Counter
                && afterDiagnostics.SessionId == beforeSwitch.SessionId,
                $"默认展开={diagnosticsDefaultOpen}（列宽 284/面板显示/按钮“收起诊断区”={defaultOpenVisual}）；执行 20 次完整展开/收起后仍收起={!webView.DiagnosticsOpen}（视觉一致={closedVisual}）；AdapterCreated={webView.AdapterCreatedCount}（前 {adapterBeforeDiagnostics}），NavigationStarted={webView.NavigationStartedCount}（前 {navigationStartedBeforeDiagnostics}），DOM 与会话保留。");

            webView.SetDiagnosticsOpenForTest(true);
            await PumpAsync(80);
            var openVisual = webView.DiagnosticsPanelVisible
                             && Math.Abs(webView.DiagnosticsColumnWidth - 284) < 0.5
                             && webView.DiagnosticsButtonText == "收起诊断区";
            _window.ActivatePage(PageKey.Home);
            await PumpAsync(50);
            _window.ActivatePage(PageKey.WebDemo);
            await PumpAsync(120);
            var openChoicePreserved = webView.DiagnosticsOpen;
            webView.SetDiagnosticsOpenForTest(false);
            await PumpAsync(80);
            var closedVisualAfterSwitch = !webView.DiagnosticsPanelVisible
                                          && Math.Abs(webView.DiagnosticsColumnWidth) < 0.5
                                          && webView.DiagnosticsButtonText == "展开诊断区";
            _window.ActivatePage(PageKey.Home);
            await PumpAsync(50);
            _window.ActivatePage(PageKey.WebDemo);
            await PumpAsync(120);
            Check("webview-diagnostics-choice-preserved-on-tab-switch",
                openVisual
                && openChoicePreserved
                && !webView.DiagnosticsOpen
                && closedVisualAfterSwitch
                && webView.AdapterCreatedCount == adapterBeforeDiagnostics
                && webView.NavigationStartedCount == navigationStartedBeforeDiagnostics,
                $"展开视觉=列宽284/面板显示/按钮“收起诊断区”={openVisual}；展开后切换标签仍展开={openChoicePreserved}；收起后切换标签仍收起={!webView.DiagnosticsOpen}（视觉一致={closedVisualAfterSwitch}）；Adapter/导航未增加。");

            var sessionBefore = beforeSwitch.SessionId;
            var webViewReference = webView;
            var adapterCreatedBefore = webView.AdapterCreatedCount;
            var nativeHandleBefore = webView.NativeHandle;
            for (var i = 0; i < 100; i++)
            {
                _window.ActivatePage((i % 3) switch
                {
                    0 => PageKey.WebDemo,
                    1 => PageKey.Home,
                    _ => PageKey.VisitList,
                });
                await PumpAsync(i % 10 == 0 ? 12 : 3);
            }

            _window.ActivatePage(PageKey.WebDemo);
            await PumpAsync(350);
            var afterSwitch = await webView.ReadStateAsync();
            Check("webview-100-switch-instance",
                ReferenceEquals(_window.FindPage(PageKey.WebDemo), webPage)
                && ReferenceEquals(webPage.View, webViewReference)
                && ReferenceEquals(webView, webViewReference)
                && webView.HasLiveAdapter
                && webView.AdapterCreatedCount == adapterCreatedBefore,
                $"100 次切换后仍是同一 NativeWebView 实例，适配器创建次数={webView.AdapterCreatedCount}，NativeHandle={nativeHandleBefore}。");
            Check("webview-100-switch-dom-state",
                afterSwitch is not null
                && afterSwitch.Note == webNote
                && afterSwitch.Counter == beforeSwitch.Counter
                && afterSwitch.SessionId == sessionBefore,
                $"DOM 输入、计数 {afterSwitch?.Counter} 与 JS 会话 {afterSwitch?.SessionId} 均保持不变。");

            var webClosed = await _window.TryCloseForTestAsync(webPage, CloseDecision.Discard);
            var released = await webView.WaitForNativeReleaseAsync(TimeSpan.FromSeconds(8));
            var firstController = webView.NativeControllerHandle;
            Check("webview-close-releases-native",
                webClosed && released && webView.NativeReleaseProven
                && webView.NativeControllerObserved
                && !webView.NativeControllerAlive,
                $"closed={webClosed}; releaseProof={released}; controller=0x{webView.NativeControllerHandle?.ToString("X") ?? "0"}/{webView.NativeControllerClass}; alive={webView.NativeControllerAlive}; destroyEvents={webView.AdapterDestroyedCount}; dispose={webView.AdapterDisposeSucceededCount}/{webView.AdapterDisposeRequestedCount}; controllerGone={webView.NativeControllerGoneObserved}; pageReleased={webPage.IsReleased}");

            _window.OpenPage(PageKey.WebDemo);
            await PumpAsync(220);
            var webPage2 = _window.FindPage(PageKey.WebDemo);
            var webView2 = webPage2?.View as WebDemoView;
            if (webView2 is null)
                throw new InvalidOperationException("重开的 WebView 页面未创建。");

            await webView2.WaitForReadyAsync(TimeSpan.FromSeconds(45));
            var state2 = await webView2.ReadStateAsync()
                         ?? throw new InvalidOperationException("重开 WebView 后无法读取 DOM 状态。");
            var secondController = webView2.NativeControllerHandle;
            Check("webview-reopen-new-instance",
                !ReferenceEquals(webView2, webView)
                && !ReferenceEquals(webPage2, webPage)
                && state2.SessionId != sessionBefore
                && webView2.HasLiveAdapter
                && secondController is not null
                && secondController != firstController,
                $"关闭重开后得到新 WebView 实例，新会话={state2.SessionId}，旧会话={sessionBefore}；旧控制器=0x{firstController?.ToString("X") ?? "0"}，新控制器=0x{secondController?.ToString("X") ?? "0"}/{webView2.NativeControllerClass}。");
            Check("webview-reopen-default-expanded",
                webView2.DiagnosticsOpen && webView2.HasLiveAdapter,
                $"关闭重开的新 Web 标签默认展开诊断为 {webView2.DiagnosticsOpen}，适配器可用={webView2.HasLiveAdapter}。");

            var webClosed2 = await _window.TryCloseForTestAsync(webPage2!, CloseDecision.Discard);
            var released2 = await webView2.WaitForNativeReleaseAsync(TimeSpan.FromSeconds(8));
            Check("webview-second-close-releases",
                webClosed2 && released2 && webView2.NativeReleaseProven
                && webView2.NativeControllerObserved
                && !webView2.NativeControllerAlive,
                $"closed={webClosed2}; releaseProof={released2}; controller=0x{webView2.NativeControllerHandle?.ToString("X") ?? "0"}/{webView2.NativeControllerClass}; alive={webView2.NativeControllerAlive}; destroyEvents={webView2.AdapterDestroyedCount}; dispose={webView2.AdapterDisposeSucceededCount}/{webView2.AdapterDisposeRequestedCount}; controllerGone={webView2.NativeControllerGoneObserved}。");

            // Give the previous WebView2 browser process a bounded moment to finish native
            // teardown before the reopen stress loop. Test-only pacing; production behavior is
            // unchanged.
            await PumpAsync(800);
            var cycleEvidence = new List<string>();
            var cyclePassed = true;
            long? previousController = webView2.NativeControllerHandle;
            for (var cycle = 1; cycle <= 10; cycle++)
            {
                _window.OpenPage(PageKey.WebDemo);
                await PumpAsync(220);
                var cyclePage = _window.FindPage(PageKey.WebDemo);
                var cycleView = cyclePage?.View as WebDemoView;
                if (cyclePage is null || cycleView is null)
                {
                    cyclePassed = false;
                    cycleEvidence.Add($"{cycle}: page-missing");
                    break;
                }

                await cycleView.WaitForReadyAsync(TimeSpan.FromSeconds(45));
                var cycleController = cycleView.NativeControllerHandle;
                var cycleClosed = await _window.TryCloseForTestAsync(cyclePage, CloseDecision.Discard);
                var cycleReleased = await cycleView.WaitForNativeReleaseAsync(TimeSpan.FromSeconds(8));
                var cycleProof = cycleClosed && cycleReleased && cycleView.NativeReleaseProven
                                 && cycleView.NativeControllerObserved
                                 && !cycleView.NativeControllerAlive
                                 && cycleController is not null
                                 && cycleController != previousController;
                cyclePassed &= cycleProof;
                cycleEvidence.Add(
                    $"{cycle}: controller=0x{cycleController?.ToString("X") ?? "0"}/{cycleView.NativeControllerClass}; old=0x{previousController?.ToString("X") ?? "0"}; differs={cycleController is not null && cycleController != previousController}; event={cycleView.AdapterDestroyedCount}; dispose={cycleView.AdapterDisposeSucceededCount}/{cycleView.AdapterDisposeRequestedCount}; gone={cycleView.NativeControllerGoneObserved}; closed={cycleClosed}; proof={cycleProof}");
                previousController = cycleController;
                await PumpAsync(250);
            }

            Check("webview-10-close-reopen-native", cyclePassed, string.Join(" | ", cycleEvidence));

            // Normal reload must also start a new native generation and become Ready on the
            // replacement, not on the retired control.
            _window.OpenPage(PageKey.WebDemo);
            await PumpAsync(250);
            var reloadPage = _window.FindPage(PageKey.WebDemo);
            var reloadView = reloadPage?.View as WebDemoView;
            if (reloadPage is null || reloadView is null)
                throw new InvalidOperationException("重载测试未创建 WebDemoView。");
            await reloadView.WaitForReadyAsync(TimeSpan.FromSeconds(45));
            var reloadOldView = reloadView.ActiveWebViewForTest;
            reloadView.ReloadForTest();
            await reloadView.WaitForReadyAsync(TimeSpan.FromSeconds(45));
            await PumpAsync(250);
            Check("webview-reload-new-generation",
                !ReferenceEquals(reloadOldView, reloadView.ActiveWebViewForTest)
                && reloadView.NavigationPhase == WebNavigationPhase.Ready
                && reloadView.HasLiveAdapter,
                $"old=0x{reloadOldView.GetHashCode():X}; new=0x{reloadView.ActiveWebViewForTest.GetHashCode():X}; phase={reloadView.NavigationPhase}; adapter={reloadView.AdapterCreatedCount}; ready={reloadView.ReadySignalSucceeded}。");
            await _window.TryCloseForTestAsync(reloadPage, CloseDecision.Discard);
            await PumpAsync(300);

            // Entry-level generation isolation: use the real view handlers with controlled
            // completion events on the retired and active NativeWebView instances. This is not a
            // substitute coordinator test: the old sender must be rejected by the view wiring.
            _window.OpenPage(PageKey.WebDemo);
            await PumpAsync(250);
            var generationPage = _window.FindPage(PageKey.WebDemo);
            var generationView = generationPage?.View as WebDemoView;
            if (generationView is null)
                throw new InvalidOperationException("生成隔离测试未创建 WebDemoView。");
            await generationView.WaitForReadyAsync(TimeSpan.FromSeconds(45));
            var retiredView = generationView.ActiveWebViewForTest;
            var expectedUri = new Uri(Path.GetFullPath(
                Path.Combine(AppContext.BaseDirectory, "Assets", "Web", "demo.html")));
            var completionsBefore = generationView.NavigationCompletedCount;
            generationView.BeginControlledNavigationForTest(expectedUri);
            var activeView = generationView.ActiveWebViewForTest;
            var phaseBefore = generationView.NavigationPhase;
            generationView.InjectNavigationCompletedForTest(
                retiredView, isSuccess: true, request: expectedUri);
            generationView.InjectNavigationCompletedForTest(
                retiredView, isSuccess: false, request: expectedUri);
            var afterRetired = generationView.NavigationPhase;
            var readyAfterRetired = generationView.ReadySignalCompleted;
            var completionsAfterRetired = generationView.NavigationCompletedCount;
            generationView.InjectNavigationCompletedForTest(
                activeView, isSuccess: true, request: new Uri("https://example.invalid/F:/demo/index.html"));
            generationView.InjectNavigationCompletedForTest(
                activeView, isSuccess: true, request: null);
            var afterForeign = generationView.NavigationPhase;
            generationView.InjectNavigationCompletedForTest(
                activeView, isSuccess: false, request: expectedUri);
            var afterCurrentFailure = generationView.NavigationPhase;
            generationView.BeginControlledNavigationForTest(expectedUri);
            var successView = generationView.ActiveWebViewForTest;
            generationView.InjectNavigationCompletedForTest(
                successView, isSuccess: true, request: expectedUri);
            var afterCurrentSuccess = generationView.NavigationPhase;
            var readyAfterSuccess = generationView.ReadySignalCompleted
                                    && generationView.ReadySignalSucceeded;

            Check("webview-generation-isolation",
                !ReferenceEquals(retiredView, activeView)
                && phaseBefore == WebNavigationPhase.Loading
                && afterRetired == WebNavigationPhase.Loading
                && !readyAfterRetired
                && afterForeign == WebNavigationPhase.Loading
                && afterCurrentFailure == WebNavigationPhase.Failed
                && afterCurrentSuccess == WebNavigationPhase.Ready
                && readyAfterSuccess
                && completionsAfterRetired == completionsBefore
                && generationView.NavigationCompletedCount - completionsBefore == 4,
                $"retired!=active={!ReferenceEquals(retiredView, activeView)}; before={phaseBefore}; retiredSuccess/Failed={afterRetired}; readyAfterRetired={readyAfterRetired}; retiredCompletions={completionsAfterRetired}（应为 {completionsBefore}）; foreign={afterForeign}; currentFailure={afterCurrentFailure}; currentSuccess={afterCurrentSuccess}; readyAfterSuccess={readyAfterSuccess}; acceptedCompletions={generationView.NavigationCompletedCount - completionsBefore}（仅 4 个 active sender 应计数）。");

            // Actual-entry regression for the documented race: the delay has already completed and
            // its continuation is queued, then the UI thread cancels and disposes the CTS before the
            // continuation runs. The continuation may only use the captured token, must not fault
            // unobserved, and must not time out the next generation.
            var phaseBeforeDelayRace = generationView.NavigationPhase;
            var attemptBeforeDelayRace = generationView.NavigationAttempt;
            var delayCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var delayRaceTask = Task.CompletedTask;
            var delayRaceThrew = false;
            var nextAttempt = attemptBeforeDelayRace;
            var loadingAfterRace = phaseBeforeDelayRace;
            var faultsAfterRace = 0;
            var restoredPhase = phaseBeforeDelayRace;
            try
            {
                generationView.SetInitializationDelayForTest(_ => delayCompleted.Task);
                delayRaceTask = generationView.BeginInitializationTimeoutForTest();
                delayCompleted.SetResult();
                generationView.StopInitializationTimeoutForTest();
                generationView.SetInitializationDelayForTest(null);
                generationView.BeginControlledNavigationForTest(expectedUri);
                nextAttempt = generationView.NavigationAttempt;
                try
                {
                    await delayRaceTask;
                }
                catch
                {
                    delayRaceThrew = true;
                }
                loadingAfterRace = generationView.NavigationPhase;
                faultsAfterRace = generationView.InitializationTimeoutFaultCount;
                generationView.InjectNavigationCompletedForTest(
                    generationView.ActiveWebViewForTest, isSuccess: true, request: expectedUri);
                restoredPhase = generationView.NavigationPhase;
            }
            finally
            {
                generationView.SetInitializationDelayForTest(null);
            }
            Check("webview-init-timeout-delay-complete-cancel",
                !delayRaceThrew
                && delayRaceTask.IsCompletedSuccessfully
                && faultsAfterRace == 0
                && phaseBeforeDelayRace == WebNavigationPhase.Ready
                && nextAttempt == attemptBeforeDelayRace + 1
                && loadingAfterRace == WebNavigationPhase.Loading
                && restoredPhase == WebNavigationPhase.Ready,
                $"threw={delayRaceThrew}; completed={delayRaceTask.Status}; faults={faultsAfterRace}; phase={phaseBeforeDelayRace}->{loadingAfterRace}->{restoredPhase}; attempt={attemptBeforeDelayRace}->{nextAttempt};（旧代际续体不得使新代际超时）。");

            var retiredDestroyedBefore = generationView.RetiredAdapterDestroyedCount;
            generationView.SimulateAdapterDestroyedForTest(retiredView);
            var afterOldDestroy = generationView.NavigationPhase;
            var retiredDestroyedAfter = generationView.RetiredAdapterDestroyedCount;
            generationView.SimulateAdapterDestroyedForTest(generationView.ActiveWebViewForTest);
            var afterCurrentDestroy = generationView.NavigationPhase;

            generationView.SetInitializationTimeoutForTest(TimeSpan.FromMilliseconds(400));
            generationView.BeginControlledNavigationForTest(expectedUri);
            await PumpAsync(150);
            generationView.BeginControlledNavigationForTest(expectedUri);
            await PumpAsync(350);
            var afterStaleTimer = generationView.NavigationPhase;
            await PumpAsync(250);
            var afterCurrentTimeout = generationView.NavigationPhase;
            generationView.SetInitializationTimeoutForTest(TimeSpan.FromSeconds(12));

            Check("webview-destroy-and-timeout-generation",
                afterOldDestroy == WebNavigationPhase.Ready
                && retiredDestroyedAfter == retiredDestroyedBefore + 1
                && afterCurrentDestroy == WebNavigationPhase.Failed
                && afterStaleTimer == WebNavigationPhase.Loading
                && afterCurrentTimeout == WebNavigationPhase.TimedOut,
                $"oldDestroy={afterOldDestroy}; retiredDestroyed={retiredDestroyedBefore}->{retiredDestroyedAfter}; currentDestroy={afterCurrentDestroy}; staleTimerPhase={afterStaleTimer}; currentTimeout={afterCurrentTimeout}。");

            var generationClosed = await _window.TryCloseForTestAsync(generationPage!, CloseDecision.Discard);
            await PumpAsync(200);
            Check("webview-generation-test-page-closed", generationClosed, $"controlled page closed={generationClosed}。");

            // Safe native failure probe: navigate the real control to a missing local file. This
            // is not a fabricated screenshot; it records the actual NavigationCompleted contract
            // and the resulting UI state.
            _window.OpenPage(PageKey.WebDemo);
            await PumpAsync(250);
            var nativeFailurePage = _window.FindPage(PageKey.WebDemo);
            var nativeFailureView = nativeFailurePage?.View as WebDemoView;
            if (nativeFailurePage is null || nativeFailureView is null)
                throw new InvalidOperationException("原生失败探针未创建 WebDemoView。");
            await nativeFailureView.WaitForReadyAsync(TimeSpan.FromSeconds(45));
            nativeFailureView.NavigateToMissingLocalFileForTest("missing-local.html");
            for (var i = 0; i < 120 && nativeFailureView.NavigationPhase == WebNavigationPhase.Loading; i++)
                await PumpAsync(100);
            CaptureScreenshot("05b-webview-native-missing");
            Check("webview-native-missing-local-uri",
                nativeFailureView.NavigationPhase == WebNavigationPhase.Failed
                && (nativeFailureView.LastCompletedNavigationRequest?.EndsWith("missing-local.html", StringComparison.OrdinalIgnoreCase) ?? false)
                && (nativeFailureView.NavigationFailureDetail?.Contains("IsSuccess", StringComparison.Ordinal) ?? false),
                $"phase={nativeFailureView.NavigationPhase}; request={nativeFailureView.LastCompletedNavigationRequest}; detail={nativeFailureView.NavigationFailureDetail}。");
            await _window.TryCloseForTestAsync(nativeFailurePage, CloseDecision.Discard);
            await PumpAsync(200);

            var listPage = _window.FindPage(PageKey.VisitList);
            if (listPage is not null)
            {
                await _window.TryCloseForTestAsync(listPage, CloseDecision.Discard);
                await PumpAsync(150);
            }

            Check("single-window-after-all",
                desktop is { Windows.Count: 1 },
                $"全部页面操作后顶层窗口数：{desktop?.Windows.Count.ToString() ?? "unknown"}");

            var diagnostics = _window.Diagnostics;
            Check("page-lifecycle-counts",
                diagnostics.PageCreated - diagnostics.PageReleased == 1,
                $"PageCreated={diagnostics.PageCreated}, PageReleased={diagnostics.PageReleased}, 仅首页保持打开。");
            Check("webadapter-lifecycle-counts",
                diagnostics.WebAdapterCreated >= 2
                && diagnostics.WebAdapterDisposeRequested >= 2
                && diagnostics.WebAdapterDisposeSucceeded >= 2,
                $"WebAdapterCreated={diagnostics.WebAdapterCreated}, realDestroyEvents={diagnostics.WebAdapterDestroyed}, DisposeRequested={diagnostics.WebAdapterDisposeRequested}, DisposeSucceeded={diagnostics.WebAdapterDisposeSucceeded}。销毁是否成立由各 WebView 的原生控制器 HWND 观察项分别判定，不用事件计数替代。");

            // P0-01: exercise the real Window.Close()/Closing path for cancel, re-entry,
            // multi-dirty ordering, and save failure. None of these may close the window.
            var cancelPage = OpenShutdownPage("CANCEL", saveSucceeds: true);
            var promptsBeforeCancel = _window.ShutdownPromptCount;
            var cancelTask = _window.CloseWindowForTestAsync();
            await WaitForCloseDialogAsync();
            _window.CompleteCloseDialogForTest(CloseDecision.Cancel);
            var cancelClosed = await cancelTask;
            Check("window-close-cancel-preserves",
                !cancelClosed
                && !_window.ShutdownApproved
                && cancelPage.ViewModel.IsDirty
                && !cancelPage.IsReleased
                && ReferenceEquals(_window.FindPage(cancelPage.Key), cancelPage)
                && _window.ShutdownPromptCount == promptsBeforeCancel + 1,
                $"closed={cancelClosed}; approved={_window.ShutdownApproved}; dirty={cancelPage.ViewModel.IsDirty}; pagePresent={ReferenceEquals(_window.FindPage(cancelPage.Key), cancelPage)}; prompts={_window.ShutdownPromptCount - promptsBeforeCancel}。");

            var promptsBeforeReentry = _window.ShutdownPromptCount;
            var reentryTask = _window.CloseWindowForTestAsync();
            await WaitForCloseDialogAsync();
            _window.Close(); // second X/Alt+F4 while confirmation is open
            await PumpAsync(120);
            _window.CompleteCloseDialogForTest(CloseDecision.Cancel);
            var reentryClosed = await reentryTask;
            Check("window-close-reentry-single-confirm",
                !reentryClosed
                && !_window.ShutdownApproved
                && _window.ShutdownPromptCount == promptsBeforeReentry + 1
                && ReferenceEquals(_window.FindPage(cancelPage.Key), cancelPage)
                && cancelPage.ViewModel.IsDirty,
                $"closed={reentryClosed}; prompts={_window.ShutdownPromptCount - promptsBeforeReentry}; pagePresent={ReferenceEquals(_window.FindPage(cancelPage.Key), cancelPage)}; dirty={cancelPage.ViewModel.IsDirty}。");

            await _window.TryCloseForTestAsync(cancelPage, CloseDecision.Discard);
            await PumpAsync(100);

            var firstDirty = OpenShutdownPage("MULTI-A", saveSucceeds: true);
            var secondDirty = OpenShutdownPage("MULTI-B", saveSucceeds: true);
            var promptsBeforeMulti = _window.ShutdownPromptCount;
            var multiTask = _window.CloseWindowForTestAsync();
            await WaitForCloseDialogAsync();
            _window.CompleteCloseDialogForTest(CloseDecision.Discard);
            await WaitForCloseDialogAsync();
            _window.CompleteCloseDialogForTest(CloseDecision.Cancel);
            var multiClosed = await multiTask;
            Check("window-close-multi-dirty-cancel-keeps-all",
                !multiClosed
                && !_window.ShutdownApproved
                && firstDirty.ViewModel.IsDirty
                && secondDirty.ViewModel.IsDirty
                && !firstDirty.IsReleased
                && !secondDirty.IsReleased
                && ReferenceEquals(_window.FindPage(firstDirty.Key), firstDirty)
                && ReferenceEquals(_window.FindPage(secondDirty.Key), secondDirty)
                && _window.ShutdownPromptCount == promptsBeforeMulti + 2,
                $"closed={multiClosed}; prompts={_window.ShutdownPromptCount - promptsBeforeMulti}; A dirty={firstDirty.ViewModel.IsDirty} present={ReferenceEquals(_window.FindPage(firstDirty.Key), firstDirty)}; B dirty={secondDirty.ViewModel.IsDirty} present={ReferenceEquals(_window.FindPage(secondDirty.Key), secondDirty)}。前面的放弃选择未应用。");

            await _window.TryCloseForTestAsync(firstDirty, CloseDecision.Discard);
            await _window.TryCloseForTestAsync(secondDirty, CloseDecision.Discard);
            await PumpAsync(100);

            var saveFailurePage = OpenShutdownPage("FAIL-SAVE", saveSucceeds: false);
            var promptsBeforeFailure = _window.ShutdownPromptCount;
            var failureTask = _window.CloseWindowForTestAsync();
            await WaitForCloseDialogAsync();
            _window.CompleteCloseDialogForTest(CloseDecision.Save);
            var failureClosed = await failureTask;
            Check("window-close-save-failure-keeps-window",
                !failureClosed
                && !_window.ShutdownApproved
                && saveFailurePage.ViewModel.IsDirty
                && !saveFailurePage.IsReleased
                && ReferenceEquals(_window.FindPage(saveFailurePage.Key), saveFailurePage)
                && _window.ShutdownPromptCount == promptsBeforeFailure + 1,
                $"closed={failureClosed}; approved={_window.ShutdownApproved}; dirty={saveFailurePage.ViewModel.IsDirty}; pagePresent={ReferenceEquals(_window.FindPage(saveFailurePage.Key), saveFailurePage)}; prompts={_window.ShutdownPromptCount - promptsBeforeFailure}。");

            await _window.TryCloseForTestAsync(saveFailurePage, CloseDecision.Discard);
            await PumpAsync(100);

            // P0-01 final success: one dirty page is saved and the WebView page is clean;
            // Window.Close() must release all pages and close the window, not just the tab.
            var finalDirty = OpenShutdownPage("FINAL-SAVE", saveSucceeds: true);
            _window.OpenPage(PageKey.WebDemo);
            await PumpAsync(300);
            var finalWebPage = _window.FindPage(PageKey.WebDemo);
            var finalWebView = finalWebPage?.View as WebDemoView;
            if (finalWebView is null)
                throw new InvalidOperationException("最终退出测试的 WebView 页面未创建。");
            await finalWebView.WaitForReadyAsync(TimeSpan.FromSeconds(45));
            var finalController = finalWebView.NativeControllerHandle;
            var finalTask = _window.CloseWindowForTestAsync();
            await WaitForCloseDialogAsync();
            _window.CompleteCloseDialogForTest(CloseDecision.Save);
            var finalClosed = await finalTask;
            var windowGone = await WaitUntilAsync(() => !_window.IsVisible, TimeSpan.FromSeconds(8));
            var finalWebReleased = await finalWebView.WaitForNativeReleaseAsync(TimeSpan.FromSeconds(8));
            Check("window-close-save-success-releases-all",
                finalClosed
                && windowGone
                && _window.ShutdownApproved
                && _window.Tabs.Documents.Count == 0
                && _window.PageHostChildCount == 0
                && finalDirty.IsReleased
                && finalWebPage is not null
                && finalWebPage.IsReleased
                && finalWebView.NativeReleaseProven
                && finalController is not null
                && !finalWebView.NativeControllerAlive,
                $"closed={finalClosed}; windowGone={windowGone}; approved={_window.ShutdownApproved}; documents={_window.Tabs.Documents.Count}; pageHost={_window.PageHostChildCount}; dirtyReleased={finalDirty.IsReleased}; webReleased={finalWebPage?.IsReleased}; webController=0x{finalController?.ToString("X") ?? "0"}/{finalWebView.NativeControllerClass}; webAlive={finalWebView.NativeControllerAlive}; webProof={finalWebReleased}。");
            passed = _checks.All(check => check.Passed) && _checks.Count >= 15;
            _notes.Add($"Web 初始会话：{initialState.SessionId}");
            _notes.Add($"Web 最终会话：{sessionBefore}");
            _notes.Add($"NativeWebView 适配器：{webView.AdapterDescription}");
        }
        catch (Exception ex)
        {
            Check("self-test-execution", false, ex.GetBaseException().ToString());
            _notes.Add("自测在异常处终止，后续检查未执行。");
        }
        finally
        {
            stopwatch.Stop();
        }

        var result = new
        {
            schemaVersion = 2,
            runId = _runId,
            status = passed ? "passed" : "failed",
            startedAtUtc = startedAt.ToString("O"),
            finishedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
            durationMs = stopwatch.ElapsedMilliseconds,
            environment = new
            {
                os = RuntimeInformation.OSDescription,
                framework = RuntimeInformation.FrameworkDescription,
                processArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
                machineName = Environment.MachineName,
                appBase = AppContext.BaseDirectory,
                workingDirectory = Environment.CurrentDirectory,
                windowClientAtStart = $"{initialClientSize.Width:0}x{initialClientSize.Height:0}",
                renderScaling = _window.RenderScaling,
                screenBounds = primaryScreen?.Bounds.ToString(),
                screenWorkingArea = primaryScreen?.WorkingArea.ToString(),
                screenScaling = primaryScreen?.Scaling,
            },
            summary = new
            {
                total = _checks.Count,
                passed = _checks.Count(check => check.Passed),
                failed = _checks.Count(check => !check.Passed),
            },
            windowCount = desktop?.Windows.Count,
            diagnostics = new
            {
                pageCreated = _window.Diagnostics.PageCreated,
                pageReleased = _window.Diagnostics.PageReleased,
                webAdapterCreated = _window.Diagnostics.WebAdapterCreated,
                webAdapterDestroyed = _window.Diagnostics.WebAdapterDestroyed,
                webAdapterDisposeRequested = _window.Diagnostics.WebAdapterDisposeRequested,
                webAdapterDisposeSucceeded = _window.Diagnostics.WebAdapterDisposeSucceeded,
                events = _window.Diagnostics.Events,
            },
            checks = _checks,
            notes = _notes,
        };

        var writeSucceeded = true;
        string? writeError = null;
        try
        {
            var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
            await WriteAtomicAsync(_outputPath, json);
            var logPath = Path.ChangeExtension(_outputPath, ".log");
            await WriteAtomicAsync(logPath, BuildLog(result));
            Console.WriteLine(json);
        }
        catch (Exception ex)
        {
            writeSucceeded = false;
            writeError = ex.GetBaseException().ToString();
            Console.Error.WriteLine($"无法写入自测结果：{writeError}");
            try
            {
                await WriteAtomicAsync(
                    Path.ChangeExtension(_outputPath, ".write-error.log"),
                    $"runId={_runId}\nUTC={DateTimeOffset.UtcNow:O}\noutput={_outputPath}\n{writeError}\n");
            }
            catch
            {
                // The primary result path is the required evidence; do not mask the original
                // failure with a secondary write error.
            }
        }

        await Task.Delay(150);
        var exitCode = passed && writeSucceeded ? 0 : 1;
        desktop?.Shutdown(exitCode);
    }

    private static async Task WriteAtomicAsync(string path, string content)
    {
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(directory))
            throw new InvalidOperationException($"Output path has no directory: {path}");

        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        await File.WriteAllTextAsync(temporaryPath, content, new UTF8Encoding(false));
        File.Move(temporaryPath, path, overwrite: true);
    }

    private void Check(string name, bool condition, string detail)
    {
        _checks.Add(new CheckResult(name, condition ? "PASS" : "FAIL", condition, detail));
    }

    /// <summary>
    /// Real-window font wiring evidence: resolves the effective family/weight/size of representative
    /// controls and the GlyphTypeface that Avalonia actually shaped for Chinese/Latin runs.
    /// </summary>
    private async Task CheckFontWiring()
    {
        var titleBar = _window.FindControl<Control>("TitleBarRoot");
        var navHost = _window.FindControl<Control>("NavHost");
        var searchHost = _window.FindControl<Control>("SearchHost");
        static TextBlock? FirstText(IEnumerable<TextBlock>? blocks, string text) =>
            blocks?.FirstOrDefault(block => block.Text == text);
        var titleBlocks = titleBar?.GetVisualDescendants().OfType<TextBlock>().ToArray();
        var navBlocks = navHost?.GetVisualDescendants().OfType<TextBlock>().ToArray();
        var searchBlocks = searchHost?.GetVisualDescendants().OfType<TextBlock>().ToArray();
        var keycap = searchBlocks?.FirstOrDefault(block => block.Text == "Ctrl"
            && block.GetVisualAncestors().OfType<Border>().Any(border => border.Classes.Contains("Keycap")));
        var icon = titleBlocks?.FirstOrDefault(block => block.Classes.Contains("Icon12"))
                   ?? searchBlocks?.FirstOrDefault(block => block.Classes.Contains("Icon12"));
        var searchBox = _window.FindControl<TextBox>("GlobalSearchBox");

        var controls = new List<(string Name, Control Control)>();
        void Add(string name, Control? control)
        {
            if (control is not null)
                controls.Add((name, control));
        }

        Add("title-product", FirstText(titleBlocks, "AvaClient 门户"));
        Add("nav-group", FirstText(navBlocks, "临床工作台"));
        Add("nav-item", FirstText(navBlocks, "工作台首页"));
        Add("nav-button", _window.FindControl<Button>("NavHome"));
        Add("welcome-h1",
            _window.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(block => block.Classes.Contains("H1Large")));
        Add("clock-mono", _window.FindControl<TextBlock>("HeaderClockText"));
        Add("date-caption", _window.FindControl<TextBlock>("HeaderDateText"));
        Add("keycap-ctrl", keycap);
        Add("icon-search", icon);
        var homeBlocks = _window.GetVisualDescendants().OfType<TextBlock>().ToArray();
        Add("app-body-label", FirstText(homeBlocks, "今日预约"));
        Add("app-section-title", FirstText(homeBlocks, "最近接诊"));
        Add("app-product-title", _window.FindControl<TextBlock>("ShellProductTitle"));
        Add("app-nav-product-title", _window.FindControl<TextBlock>("ShellNavProductTitle"));
        Add("app-nav-favorites-title", _window.FindControl<TextBlock>("ShellNavFavoritesTitle"));
        Add("app-nav-recent-title", _window.FindControl<TextBlock>("ShellNavRecentTitle"));

        if (searchBox is not null)
        {
            searchBox.Text = "门户 页面 Ava 0123";
            searchBox.CaretIndex = searchBox.Text.Length;
            searchBox.Focus();
            await PumpAsync(160);
            Add("textbox-search", searchBox);
        }

        var report = PortalFontProbe.Inspect(_window, controls.ToArray());
        if (searchBox is not null)
            searchBox.Text = string.Empty;
        var directory = Path.GetDirectoryName(_outputPath) ?? AppContext.BaseDirectory;
        File.WriteAllText(
            Path.Combine(directory, "font-app.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        WriteFontProcessEvidence(directory);
        if (int.TryParse(Environment.GetEnvironmentVariable("HIS_PORTAL_FONT_HOLD_MS"), out var holdMs) && holdMs > 0)
            await Task.Delay(holdMs);

        static PortalFontControlInfo? Find(PortalFontProbeReport report, string name) =>
            report.Controls.FirstOrDefault(control => control.Name == name);
        static bool LatinUses(PortalFontControlInfo? control, string family) =>
            control is not null && control.StandardRuns.Any(
                run => run.Text.Any(char.IsAsciiLetter)
                       && run.FamilyName.Contains(family, StringComparison.Ordinal));
        static bool ChineseUsesYaHei(PortalFontControlInfo? control)
        {
            var runs = control?.VisibleRuns
                .Concat(control.StandardRuns)
                .Where(run => run.Text.Any(character => character is >= '\u4E00' and <= '\u9FFF'))
                .ToArray();
            return runs is { Length: > 0 } && runs.All(
                run => run.FamilyName.Contains("YaHei", StringComparison.Ordinal)
                       || (run.TypographicFamilyName?.Contains("YaHei", StringComparison.Ordinal) ?? false));
        }

        var plain = Find(report, "title-product");
        var navGroup = Find(report, "nav-group");
        var navItem = Find(report, "nav-item");
        var navButton = Find(report, "nav-button");
        var h1 = Find(report, "welcome-h1");
        var clock = Find(report, "clock-mono");
        var keycapControl = Find(report, "keycap-ctrl");
        var iconControl = Find(report, "icon-search");
        var textBox = Find(report, "textbox-search");
        var appBodyLabel = Find(report, "app-body-label");
        var appSectionTitle = Find(report, "app-section-title");
        var appProductTitle = Find(report, "app-product-title");
        var appNavProductTitle = Find(report, "app-nav-product-title");
        var appNavFavoritesTitle = Find(report, "app-nav-favorites-title");
        var appNavRecentTitle = Find(report, "app-nav-recent-title");
        var navItemRun = navItem?.VisibleRuns.FirstOrDefault(
            run => run.Text.Contains("工作台", StringComparison.Ordinal));

        var clockRun = clock?.VisibleRuns.FirstOrDefault(run => run.Text.Any(char.IsDigit));
        var keycapRun = keycapControl?.VisibleRuns.FirstOrDefault(
            run => run.Text.Contains("Ctrl", StringComparison.Ordinal));
        var variableText600 = report.FaceProbes.FirstOrDefault(
            face => face.RequestedFamily == "Segoe UI Variable Text" && face.RequestedWeight == "DemiBold");
        var variableDisplay600 = report.FaceProbes.FirstOrDefault(
            face => face.RequestedFamily == "Segoe UI Variable Display" && face.RequestedWeight == "DemiBold");
        var cascadia600 = report.FaceProbes.FirstOrDefault(
            face => face.RequestedFamily == "Cascadia Mono" && face.RequestedWeight == "DemiBold");
        var mono600 = report.MonoStackProbes.FirstOrDefault(
            probe => probe.RequestedWeight == "DemiBold");
        var fullStack600 = report.CompositeProbes.FirstOrDefault(
            probe => probe.FamilyList.StartsWith("Segoe UI Variable Text, Segoe UI Variable", StringComparison.Ordinal)
                     && probe.RequestedWeight == "DemiBold");
        var embeddedFontHash = PortalFontProbe.HashAsset(
            new Uri("avares://HIS.Portal.App/Assets/Fonts/CascadiaMono-SemiBold.ttf"));

        var passed = plain is not null
                     && plain.FontFamily.Contains("Segoe UI Variable Text", StringComparison.Ordinal)
                     && plain.FontWeight == "DemiBold"
                     && LatinUses(plain, "Segoe UI Variable")
                     && ChineseUsesYaHei(plain)
                     && navGroup is { FontWeight: "DemiBold" }
                     && LatinUses(navGroup, "Segoe UI Variable")
                     && ChineseUsesYaHei(navGroup)
                     && navItem is { FontWeight: "Normal" }
                     && LatinUses(navItem, "Segoe UI Variable")
                     && ChineseUsesYaHei(navItem)
                     && navItem.ButtonAncestor is not null
                     && navItemRun is { Weight: "Normal" }
                     && navButton is not null
                     && LatinUses(navButton, "Segoe UI Semibold")
                     && h1 is { FontSize: 20, LineHeight: 28, FontWeight: "DemiBold" }
                     && h1.FontFamily.Contains("Segoe UI Variable Display", StringComparison.Ordinal)
                     && LatinUses(h1, "Segoe UI Variable")
                     && ChineseUsesYaHei(h1)
                     && clock is not null
                     && clock.FontFamily.Contains("Cascadia Mono SemiBold", StringComparison.Ordinal)
                     && !clock.FontFamily.Contains("Fira", StringComparison.Ordinal)
                     && clockRun is { Weight: "DemiBold", SimulatedBold: false }
                     && clockRun.FamilyName == "Cascadia Mono SemiBold"
                     && clockRun.TypographicFamilyName == "Cascadia Mono"
                     && keycapControl is { FontSize: 11, LineHeight: 16 }
                     && keycapControl.FontFamily.Contains("Cascadia Mono", StringComparison.Ordinal)
                     && keycapRun is { Weight: "Normal", SimulatedBold: false }
                     && keycapRun.FamilyName == "Cascadia Mono"
                     && iconControl is not null
                     && iconControl.FontFamily.Contains("Segoe Fluent Icons", StringComparison.Ordinal)
                     && iconControl.VisibleRuns.Any(run => run.FamilyName.Contains("Segoe Fluent Icons", StringComparison.Ordinal))
                     && textBox is not null
                     && textBox.VisibleRuns.Any(
                         run => run.Text.Any(character => character is >= '\u4E00' and <= '\u9FFF')
                                && run.FamilyName.Contains("YaHei", StringComparison.Ordinal))
                     && textBox.VisibleRuns.Any(
                         run => run.Text.Any(char.IsAsciiLetter)
                                && run.FamilyName.Contains("Segoe UI Variable", StringComparison.Ordinal)
                                && run.Weight == "Normal")
                     && textBox.VisibleRuns.Any(
                         run => run.Text.Any(char.IsDigit)
                                && run.FamilyName.Contains("Segoe UI Variable", StringComparison.Ordinal)
                                && run.Weight == "Normal")
                     && appBodyLabel is { FontSize: 12, LineHeight: 17.4 }
                     && appSectionTitle is { FontSize: 13, LineHeight: 18.85 }
                     && appProductTitle is { FontSize: 13, LineHeight: 18.85 }
                     && appNavProductTitle is { FontSize: 12, LineHeight: 17.4 }
                     && appNavFavoritesTitle is { FontSize: 12, LineHeight: 17.4 }
                     && appNavRecentTitle is { FontSize: 12, LineHeight: 17.4 }
                     && textBox is { FontSize: 12, LineHeight: 17.4 }
                     && variableText600 is { ActualWeight: "Normal", Simulations: "None" }
                     && variableDisplay600 is { ActualWeight: "Normal", Simulations: "None" }
                     && cascadia600 is { ActualWeight: "Normal", Simulations: "None" }
                     && mono600 is { GlyphFamily: "Cascadia Mono", GlyphWeight: "Normal", Simulations: "None" }
                     && mono600.DigitFamily == "Cascadia Mono"
                     && mono600.DigitWeight == "Normal"
                     && mono600.DigitSimulations == "None"
                     && embeddedFontHash == "8e04c1b811913a20773a3761d8994f15efe3029509c8d0556d74ae989558146d"
                     && fullStack600 is { LatinLayoutWeight: "DemiBold", LatinLayoutSimulations: "None" }
                     && fullStack600.GlyphTypographicFamily == "Segoe UI";

        Check(
            "font-wiring-shared",
            passed,
            $"title={plain?.FontFamily}/{plain?.FontWeight}; nav={navGroup?.FontFamily}; navItemAncestor={navItem?.ButtonAncestor}; button={navButton?.FontFamily}; h1={h1?.FontFamily}/{h1?.FontSize}/{h1?.LineHeight}/{h1?.FontWeight}; clock={clock?.FontFamily} run={clockRun?.FamilyName}/{clockRun?.TypographicFamilyName}/{clockRun?.Weight}/{clockRun?.Simulations}; keycap={keycapControl?.FontFamily}/{keycapControl?.FontSize} run={keycapRun?.Weight}/{keycapRun?.Simulations}; icon={iconControl?.FontFamily}; textbox={textBox?.FontFamily} runs={textBox?.VisibleRuns.Count}; appBody={appBodyLabel?.FontSize}/{appBodyLabel?.LineHeight}; appSection={appSectionTitle?.FontSize}/{appSectionTitle?.LineHeight}; appProduct={appProductTitle?.FontSize}/{appProductTitle?.LineHeight}; appNav={appNavProductTitle?.FontSize}/{appNavProductTitle?.LineHeight}; appFav={appNavFavoritesTitle?.FontSize}/{appNavFavoritesTitle?.LineHeight}; appRecent={appNavRecentTitle?.FontSize}/{appNavRecentTitle?.LineHeight}; search={textBox?.FontSize}/{textBox?.LineHeight}; variable600={variableText600?.ActualWeight}/{variableText600?.Simulations}; cascadia600={cascadia600?.ActualWeight}/{cascadia600?.Simulations}; mono600={mono600?.GlyphFamily}/{mono600?.GlyphWeight}/{mono600?.Simulations}; embeddedHash={embeddedFontHash}; full600={fullStack600?.LatinLayoutWeight}/{fullStack600?.GlyphTypographicFamily}。");
    }

    private void WriteFontProcessEvidence(string directory)
    {
        var process = Process.GetCurrentProcess();
        var appAssembly = typeof(SelfTestRunner).Assembly;
        var handle = _window.TryGetPlatformHandle()?.Handle.ToInt64() ?? 0;
        var screen = _window.Screens.ScreenFromWindow(_window);
        static string Hash(string path)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        var evidence = new
        {
            commit = Environment.GetEnvironmentVariable("HIS_PORTAL_GIT_COMMIT") ?? "unknown",
            pid = process.Id,
            processPath = Environment.ProcessPath,
            appAssemblyPath = appAssembly.Location,
            appAssemblySha256 = Hash(appAssembly.Location),
            windowHandle = handle,
            clientWidth = _window.ClientSize.Width,
            clientHeight = _window.ClientSize.Height,
            renderScaling = _window.RenderScaling,
            screenScaling = screen?.Scaling,
            textRenderingMode = TextOptions.GetTextRenderingMode(_window).ToString(),
            textHintingMode = TextOptions.GetTextHintingMode(_window).ToString(),
            baselinePixelAlignment = TextOptions.GetBaselinePixelAlignment(_window).ToString(),
            os = Environment.OSVersion.VersionString,
            capturedAtUtc = DateTimeOffset.UtcNow
        };
        File.WriteAllText(
            Path.Combine(directory, "font-app-process.json"),
            JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static bool IsInsideWindow(Control control, Window window)
    {
        if (!control.IsEffectivelyVisible)
            return false;

        var origin = control.TranslatePoint(new Point(0, 0), window);
        if (origin is not { } point)
            return false;

        const double tolerance = 1;
        return point.X >= -tolerance
               && point.Y >= -tolerance
               && point.X + control.Bounds.Width <= window.ClientSize.Width + tolerance
               && point.Y + control.Bounds.Height <= window.ClientSize.Height + tolerance;
    }

    private static bool IsHeaderFullyInside(DataGrid grid, string headerText)
    {
        var header = grid
            .GetVisualDescendants()
            .OfType<DataGridColumnHeader>()
            .FirstOrDefault(candidate =>
                string.Equals(candidate.Content?.ToString(), headerText, StringComparison.Ordinal));
        if (header is null || header.Bounds.Width <= 0)
            return false;

        var origin = header.TranslatePoint(new Point(0, 0), grid);
        if (origin is not { } point)
            return false;

        return point.X >= -1
               && point.Y >= -1
               && point.X + header.Bounds.Width <= grid.Bounds.Width + 1;
    }

    private PageDocument OpenShutdownPage(string id, bool saveSucceeds)
    {
        var viewModel = new ShutdownTestViewModel($"退出测试 {id}", saveSucceeds);
        var page = new PageDocument(
            PageKey.ForVisit(id),
            viewModel.Title,
            new Border(),
            viewModel,
            _window.Diagnostics);
        _window.OpenPageForShutdownTest(page);
        return page;
    }

    private async Task WaitForCloseDialogAsync()
    {
        for (var i = 0; i < 300; i++)
        {
            if (_window.CloseDialogVisible)
                return;
            await Task.Delay(20);
        }

        throw new InvalidOperationException("等待关闭确认浮层超时。");
    }

    private sealed class ShutdownTestViewModel(string title, bool saveSucceeds) : IWorkspacePageViewModel
    {
        private bool _isDirty = true;

        public string Title => title;

        public bool IsDirty => _isDirty;

        public int SaveCalls { get; private set; }

        public int DiscardCalls { get; private set; }

        public event PropertyChangedEventHandler? PropertyChanged;

        public event EventHandler? CloseRequested;

        public void RequestClose() => CloseRequested?.Invoke(this, EventArgs.Empty);

        public Task<bool> SaveAsync()
        {
            SaveCalls++;
            if (!saveSucceeds)
                return Task.FromResult(false);

            _isDirty = false;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsDirty)));
            return Task.FromResult(true);
        }

        public void DiscardChanges()
        {
            DiscardCalls++;
            _isDirty = false;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsDirty)));
        }

        public void Release()
        {
        }
    }

    private async Task PumpAsync(int milliseconds) => await Task.Delay(milliseconds);

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (condition())
                return true;
            await Task.Delay(50);
        }

        return condition();
    }

    private void CaptureScreenshot(string name)
    {
        try
        {
            var client = _window.ClientSize;
            if (client.Width < 1 || client.Height < 1)
                return;

            var pixelSize = new PixelSize(
                (int)Math.Ceiling(client.Width),
                (int)Math.Ceiling(client.Height));
            using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
            bitmap.Render(_window);

            var directory = Path.Combine(
                Path.GetDirectoryName(_outputPath) ?? AppContext.BaseDirectory,
                "screenshots");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, name + ".png");
#pragma warning disable CS0618
            bitmap.Save(path);
#pragma warning restore CS0618
            _notes.Add($"截图：{path}");
        }
        catch (Exception ex)
        {
            _notes.Add($"截图失败 {name}: {ex.Message}");
        }
    }

    private string BuildLog(object result)
    {
        var builder = new StringBuilder();
        builder.AppendLine("HIS.Portal M1 self-test");
        builder.AppendLine($"time: {DateTimeOffset.Now:O}");
        builder.AppendLine($"status: {_checks.All(check => check.Passed) && _checks.Count >= 15} (checks={_checks.Count})");
        builder.AppendLine();
        foreach (var check in _checks)
            builder.AppendLine($"[{(check.Passed ? "PASS" : "FAIL")}] {check.Name}: {check.Detail}");
        builder.AppendLine();
        builder.AppendLine("diagnostics:");
        foreach (var entry in _window.Diagnostics.Events)
            builder.AppendLine($"  {entry}");
        builder.AppendLine();
        builder.AppendLine("json:");
        try
        {
            builder.AppendLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            builder.AppendLine("<unavailable>");
        }

        return builder.ToString();
    }

    private sealed class EmptyWaitingRepository : IVisitRepository
    {
        private readonly List<VisitRecord> _records =
        [
            EmptyRecord("MZ-EMPTY-001", "合成甲", "已完成"),
            EmptyRecord("MZ-EMPTY-002", "合成乙", "已接诊"),
        ];

        public string DataSourceNotice => "隔离空队列（合成）";
        public bool IsSynthetic => true;
        public event EventHandler? Changed { add { } remove { } }
        public int Count => _records.Count;
        public IReadOnlyList<VisitRecord> GetAll() => _records;
        public VisitRecord? Find(string visitNo) => _records.FirstOrDefault(item => item.VisitNo == visitNo);
        public VisitRecord? FindFirst() => _records.FirstOrDefault();
        public void Update(VisitRecord updated) { }

        private static VisitRecord EmptyRecord(string number, string name, string status) => new()
        {
            VisitNo = number,
            PatientName = name,
            Gender = "女",
            Age = 40,
            Department = "全科门诊",
            Doctor = "林知远",
            Status = status,
            AppointmentTime = "09:00",
            Priority = "普通",
            ChiefComplaint = "合成空队列记录",
            Diagnosis = string.Empty,
            Notes = string.Empty,
        };
    }

    private sealed record CheckResult(string Name, string Status, bool Passed, string Detail);
}



