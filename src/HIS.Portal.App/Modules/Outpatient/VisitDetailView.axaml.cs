using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using HIS.Portal.Modules.Outpatient;

namespace HIS.Portal.Modules.Outpatient;

public partial class VisitDetailView : UserControl
{
    private const double StackBreakpoint = 980;
    private const double CompactHeight = 520;
    private const double WideWidth = 1000;
    private const double WideHeight = 560;

    private bool _sidebarStacked;
    private bool _compact;
    private bool _layoutInitialized;
    private bool _basicInfoExpanded = true;
    private VisitDetailViewModel? _subscribed;

    public VisitDetailView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateLayoutForSize();
        Loaded += OnLoaded;
        DataContextChanged += (_, _) => AttachViewModel(DataContext as VisitDetailViewModel);
    }

    internal bool IsSidebarStacked => _sidebarStacked;

    internal bool IsCompact => _compact;

    internal bool IsBasicInfoExpanded => _basicInfoExpanded;

    internal string FixedIdentitySummary =>
        $"{FixedPatientName.Text}|{FixedVisitNo.Text}|{FixedDepartment.Text}";

    internal ScrollViewer DetailScrollViewer => DetailScroll;

    internal Button SaveButton => DetailSaveButton;

    internal Button DetailCloseButtonControl => DetailCloseButton;

    internal double SidebarColumnWidth => DetailBodyGrid.ColumnDefinitions[0].Width.Value;

    internal Border BasicInfoCardControl => BasicInfoCard;

    internal Border CompactBasicInfoSummaryControl => CompactBasicInfoSummary;

    internal Button BasicInfoToggleButtonControl => BasicInfoToggleButton;

    internal TextBox ChiefComplaintBoxControl => ChiefComplaintBox;

    internal Border RecordCardControl => RecordCard;

    internal void UpdateLayoutForTest(double width, double height) => UpdateCompactMode(width, height);

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        AttachViewModel(DataContext as VisitDetailViewModel);
        SyncSegments();
        UpdateLayoutForSize();
    }

    private void AttachViewModel(VisitDetailViewModel? viewModel)
    {
        if (ReferenceEquals(_subscribed, viewModel))
            return;

        if (_subscribed is not null)
            _subscribed.PropertyChanged -= OnViewModelPropertyChanged;

        _subscribed = viewModel;
        if (_subscribed is not null)
            _subscribed.PropertyChanged += OnViewModelPropertyChanged;
        SyncSegments();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(VisitDetailViewModel.Status) or nameof(VisitDetailViewModel.Priority))
            SyncSegments();
    }

    private void OnStatusClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string status } && DataContext is VisitDetailViewModel viewModel)
        {
            viewModel.Status = status;
            e.Handled = true;
        }
    }

    private void OnPriorityClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string priority } && DataContext is VisitDetailViewModel viewModel)
        {
            viewModel.Priority = priority;
            e.Handled = true;
        }
    }

    private void SyncSegments()
    {
        if (DataContext is not VisitDetailViewModel viewModel)
            return;

        SetActive(StatusWaitingButton, viewModel.Status == "待接诊");
        SetActive(StatusSeenButton, viewModel.Status == "已接诊");
        SetActive(StatusCompletedButton, viewModel.Status == "已完成");
        SetActive(PriorityNormalButton, viewModel.Priority == "普通");
        SetActive(PriorityPriorityButton, viewModel.Priority == "优先");
        SetActive(PriorityUrgentButton, viewModel.Priority == "加急");
    }

    private static void SetActive(Button button, bool active)
    {
        if (active)
            button.Classes.Add("active");
        else
            button.Classes.Remove("active");
    }

    private void UpdateLayoutForSize()
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 1 || height <= 1)
            return;

        UpdateSidebar(width);
        UpdateCompactMode(width, height);
    }

    /// <summary>
    /// Keeps the read-only patient card beside the record on wide screens and collapses it to a
    /// one-line summary below/above the editor on narrow windows. Only layout properties change;
    /// the view model and visual tree instances stay untouched.
    /// </summary>
    internal void UpdateLayoutForWidth(double width)
    {
        UpdateSidebar(width);
        UpdateCompactMode(width, Bounds.Height);
    }

    private void UpdateSidebar(double width)
    {
        var stack = width > 0 && width < StackBreakpoint;
        if (stack == _sidebarStacked)
            return;

        _sidebarStacked = stack;
        ApplyLayout();
    }

    private void UpdateCompactMode(double width, double height)
    {
        if (width <= 1 || height <= 1)
            return;

        var compact = _compact
            ? !(width >= WideWidth && height >= WideHeight)
            : width < StackBreakpoint || height < CompactHeight;

        if (_layoutInitialized && compact == _compact)
            return;

        _compact = compact;
        _layoutInitialized = true;
        // Entering compact starts with the read-only patient card collapsed; returning to a wide
        // layout restores the full card.
        _basicInfoExpanded = !compact;
        ApplyLayout();
    }

    private void ApplyLayout()
    {
        var compact = _compact || _sidebarStacked;

        if (compact)
        {
            DetailBodyGrid.ColumnDefinitions[0].Width = new GridLength(0);
            DetailBodyGrid.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            Grid.SetColumn(RecordCard, 0);
            Grid.SetColumnSpan(RecordCard, 2);
            Grid.SetRow(RecordCard, 0);
            Grid.SetColumn(CompactBasicInfoSummary, 0);
            Grid.SetColumnSpan(CompactBasicInfoSummary, 2);
            Grid.SetRow(CompactBasicInfoSummary, 0);
            Grid.SetColumn(BasicInfoCard, 0);
            Grid.SetColumnSpan(BasicInfoCard, 2);
            Grid.SetRow(BasicInfoCard, 1);
            BasicInfoCard.Margin = new Thickness(0, 12, 0, 0);
        }
        else
        {
            DetailBodyGrid.ColumnDefinitions[0].Width = new GridLength(272);
            DetailBodyGrid.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            Grid.SetColumn(BasicInfoCard, 0);
            Grid.SetColumnSpan(BasicInfoCard, 1);
            Grid.SetRow(BasicInfoCard, 0);
            Grid.SetColumn(RecordCard, 1);
            Grid.SetColumnSpan(RecordCard, 1);
            Grid.SetRow(RecordCard, 0);
            Grid.SetColumn(CompactBasicInfoSummary, 0);
            Grid.SetColumnSpan(CompactBasicInfoSummary, 2);
            Grid.SetRow(CompactBasicInfoSummary, 0);
            BasicInfoCard.Margin = new Thickness(0);
        }

        CompactBasicInfoSummary.IsVisible = compact && !_basicInfoExpanded;
        BasicInfoCard.IsVisible = !compact || _basicInfoExpanded;
        BasicInfoToggleText.Text = _basicInfoExpanded ? "收起资料" : "展开资料";
        DetailBodyGrid.Margin = compact ? new Thickness(0) : new Thickness(0);
    }

    private void OnToggleBasicInfo(object? sender, RoutedEventArgs e)
    {
        if (!_compact && !_sidebarStacked)
            return;

        _basicInfoExpanded = !_basicInfoExpanded;
        ApplyLayout();
        e.Handled = true;
    }
}
