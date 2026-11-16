using System;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using HIS.Portal.Contracts;
using HIS.Portal.Navigation;
using HIS.Portal.Modules;
using HIS.Portal.Modules.Home;
using HIS.Portal.Modules.Outpatient;
using HIS.Portal.Modules.WebDemo;
using HIS.Portal.Shell;

namespace HIS.Portal.Modules.Outpatient;

public partial class VisitListView : UserControl
{
    private const double CompactWidth = 900;
    private const double CompactHeight = 420;
    private const double WideWidth = 950;
    private const double WideHeight = 460;
    private const double CompactFixedWidth = 140 + 76 + 82 + 96 + 62 + 18;
    private const double CompactScrollReserve = 18;

    private bool _compact;
    private bool _layoutInitialized;
    private bool _applyingColumns;
    private VisitListViewModel? _subscribed;

    public VisitListView()
    {
        InitializeComponent();
        // DataGrid handles Enter itself for its own commit logic; tunnel the key first so the
        // prototype can open the selected record with the documented Enter shortcut.
        VisitGrid.AddHandler(KeyDownEvent, OnGridKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        SizeChanged += (_, _) => UpdateLayoutFromBounds();
        Loaded += OnLoaded;
        DataContextChanged += OnDataContextChanged;
    }

    internal DataGrid VisitDataGrid => VisitGrid;

    internal Button OpenSelectedButtonControl => OpenSelectedButton;

    internal ScrollViewer? DataScrollViewer =>
        VisitGrid.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();

    internal bool IsCompact => _compact;

    internal string ColumnLayout => string.Join(
        " | ",
        VisitGrid.Columns
            .OrderBy(column => column.DisplayIndex)
            .Select(column =>
                $"{(column.IsVisible ? "V" : "H")}:{column.Header}:{column.ActualWidth:0}:{column.DisplayIndex}"));

    internal void UpdateLayoutForTest(double width, double height) => UpdateCompactMode(width, height);

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        AttachViewModel(DataContext as VisitListViewModel);
        SyncFilterButtons();
        UpdateLayoutFromBounds();
    }

    private void OnDataContextChanged(object? sender, EventArgs e) =>
        AttachViewModel(DataContext as VisitListViewModel);

    private void AttachViewModel(VisitListViewModel? viewModel)
    {
        if (ReferenceEquals(_subscribed, viewModel))
            return;

        if (_subscribed is not null)
            _subscribed.PropertyChanged -= OnViewModelPropertyChanged;

        _subscribed = viewModel;
        if (_subscribed is not null)
            _subscribed.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VisitListViewModel.SelectedStatus))
            SyncFilterButtons();
    }

    private void OnStatusFilterClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string status } && DataContext is VisitListViewModel viewModel)
        {
            viewModel.SetStatusFilter(status);
            e.Handled = true;
        }
    }

    private void SyncFilterButtons()
    {
        if (DataContext is not VisitListViewModel viewModel)
            return;

        SetActive(FilterAllButton, viewModel.SelectedStatus == "全部状态");
        SetActive(FilterWaitingButton, viewModel.SelectedStatus == "待接诊");
        SetActive(FilterSeenButton, viewModel.SelectedStatus == "已接诊");
        SetActive(FilterCompletedButton, viewModel.SelectedStatus == "已完成");
    }

    private static void SetActive(Button button, bool active)
    {
        if (active)
            button.Classes.Add("active");
        else
            button.Classes.Remove("active");
    }

    private void UpdateLayoutFromBounds()
    {
        var width = ListGridHost.Bounds.Width > 1 ? ListGridHost.Bounds.Width : Bounds.Width;
        var height = ListGridHost.Bounds.Height > 1 ? ListGridHost.Bounds.Height : Bounds.Height;
        UpdateCompactMode(width, height);
    }

    private void UpdateCompactMode(double width, double height)
    {
        if (width <= 1 || height <= 1 || _applyingColumns)
            return;

        var compact = _compact
            ? !(width >= WideWidth && height >= WideHeight)
            : width < CompactWidth || height < CompactHeight;

        if (_layoutInitialized && compact == _compact)
        {
            if (compact)
                UpdateDepartmentWidth(width);
            return;
        }

        _compact = compact;
        _layoutInitialized = true;
        ApplyColumnLayout(width);
    }

    private void ApplyColumnLayout(double width)
    {
        _applyingColumns = true;
        try
        {
            var columns = VisitGrid.Columns;
            if (_compact)
            {
                // Keep the key columns in the documented compact order and drop the four
                // secondary columns, never the status/priority/identity columns.
                columns[0].IsVisible = true;   // 就诊号
                columns[1].IsVisible = true;   // 患者
                columns[2].IsVisible = true;   // 性别 / 年龄
                columns[3].IsVisible = true;   // 就诊科室
                columns[5].IsVisible = true;   // 状态
                columns[6].IsVisible = true;   // 优先级
                columns[4].IsVisible = false;  // 接诊医生
                columns[7].IsVisible = false;  // 预约时间
                columns[8].IsVisible = false;  // 主诉摘要
                columns[9].IsVisible = false;  // 操作

                columns[0].Width = new DataGridLength(140);
                SetFixedWidth(columns[0], 140);
                columns[1].Width = new DataGridLength(76);
                SetFixedWidth(columns[1], 76);
                columns[2].Width = new DataGridLength(82);
                SetFixedWidth(columns[2], 82);
                columns[5].Width = new DataGridLength(96);
                SetFixedWidth(columns[5], 96);
                columns[6].Width = new DataGridLength(62);
                SetFixedWidth(columns[6], 62);
                UpdateDepartmentWidth(width);
                SetFixedWidth(columns[3], columns[3].Width.Value);

                columns[0].DisplayIndex = 0;
                columns[1].DisplayIndex = 1;
                columns[5].DisplayIndex = 2;
                columns[6].DisplayIndex = 3;
                columns[2].DisplayIndex = 4;
                columns[3].DisplayIndex = 5;
                columns[4].DisplayIndex = 6;
                columns[7].DisplayIndex = 7;
                columns[8].DisplayIndex = 8;
                columns[9].DisplayIndex = 9;
                VisitGrid.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            }
            else
            {
                for (var i = 0; i < columns.Count; i++)
                {
                    columns[i].IsVisible = true;
                    columns[i].DisplayIndex = i;
                }

                columns[0].Width = new DataGridLength(140);
                SetFixedWidth(columns[0], 140);
                columns[1].Width = new DataGridLength(76);
                SetFixedWidth(columns[1], 76);
                columns[2].Width = new DataGridLength(82);
                SetFixedWidth(columns[2], 82);
                columns[3].Width = new DataGridLength(96);
                SetFixedWidth(columns[3], 96);
                columns[4].Width = new DataGridLength(78);
                SetFixedWidth(columns[4], 78);
                columns[5].Width = new DataGridLength(80);
                SetFixedWidth(columns[5], 80);
                columns[6].Width = new DataGridLength(62);
                SetFixedWidth(columns[6], 62);
                columns[7].Width = new DataGridLength(74);
                SetFixedWidth(columns[7], 74);
                columns[8].MinWidth = 120;
                columns[8].Width = new DataGridLength(1, DataGridLengthUnitType.Star);
                columns[9].Width = new DataGridLength(64);
                SetFixedWidth(columns[9], 64);
                VisitGrid.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            }
        }
        finally
        {
            _applyingColumns = false;
        }
    }

    private void UpdateDepartmentWidth(double hostWidth)
    {
        var available = VisitGrid.Bounds.Width > 1 ? VisitGrid.Bounds.Width : Math.Max(1, hostWidth - 2);
        var departmentWidth = Math.Max(96, available - CompactFixedWidth - CompactScrollReserve);
        VisitGrid.Columns[3].Width = new DataGridLength(departmentWidth);
        SetFixedWidth(VisitGrid.Columns[3], departmentWidth);
    }

    private static void SetFixedWidth(DataGridColumn column, double width)
    {
        column.Width = new DataGridLength(width);
        column.MinWidth = width;
    }

    private void OnRowOpenClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not VisitListViewModel viewModel
            || sender is not Button { Tag: VisitRecord visit })
        {
            return;
        }

        viewModel.SelectedVisit = visit;
        viewModel.OpenVisit(visit);
        e.Handled = true;
    }

    private void OnGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not VisitListViewModel viewModel || e.Source is not Visual source)
            return;

        // A double-click on the inline action button must be handled by the button only.
        if (source.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;

        // Only a real data row can open a detail. Header, blank space and filler rows have
        // no VisitRecord DataContext and are ignored.
        var row = source.FindAncestorOfType<DataGridRow>(includeSelf: true);
        if (row?.DataContext is not VisitRecord visit)
            return;

        viewModel.SelectedVisit = visit;
        viewModel.OpenVisit(visit);
        e.Handled = true;
    }

    private void OnGridKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter
            || e.KeyModifiers != KeyModifiers.None
            || DataContext is not VisitListViewModel viewModel)
        {
            return;
        }

        // Let a focused inline action button handle its own Enter, so the keyboard path opens
        // the row that owns the button rather than whichever row happens to be selected.
        if (e.Source is Visual source
            && source.FindAncestorOfType<Button>(includeSelf: true) is not null)
        {
            return;
        }

        var visit = viewModel.SelectedVisit ?? VisitGrid.SelectedItem as VisitRecord;
        if (visit is null)
            return;

        viewModel.SelectedVisit = visit;
        viewModel.OpenVisit(visit);
        e.Handled = true;
    }
}
