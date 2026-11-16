using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HIS.Portal.Contracts;
using HIS.Portal.Navigation;
using HIS.Portal.Diagnostics;
using HIS.Portal.Infrastructure.Demo;

namespace HIS.Portal.Shell;

public sealed class SearchResultItem
{
    public required string Title { get; init; }

    public required string Subtitle { get; init; }

    public required string Glyph { get; init; }

    public required PageKey Key { get; init; }
}

public sealed class RecentPageItem
{
    public required PageKey Key { get; init; }

    public required string Title { get; init; }

    public required string Subtitle { get; init; }

    public required string TimeText { get; init; }

    public string Glyph => Key.Kind switch
    {
        PageKind.Home => "\uE80F",
        PageKind.VisitList => "\uE8FD",
        PageKind.VisitDetail => "\uE77B",
        PageKind.WebDemo => "\uE774",
        _ => "\uE8A5",
    };
}

public sealed class MainWindowViewModel : INotifyPropertyChanged
{
    private readonly IVisitRepository _repository;
    private Action<PageKey>? _navigate;
    private string _clockText = "09:42";
    private string _dateText = "11-15 周日";
    private string _searchText = string.Empty;
    private bool _isSearchOpen;
    private bool _hasSearchResults;
    private string _activePageTitle = "工作台首页";
    private string _activePageKey = "Home:home";
    private string _breadcrumbDetail = "工作台首页";
    private string _pageCountText = "页面 1";
    private string _statusHint = "就绪";
    private string _webStateText = "WebView2 待初始化";

    public MainWindowViewModel(IVisitRepository repository)
    {
        _repository = repository;
        OpenSearchResultCommand = new RelayCommand<SearchResultItem?>(OpenSearchResult);
        PropertyChanged += OnShellPropertyChanged;
        UpdateClock(DateTime.Now);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<SearchResultItem> SearchResults { get; } = [];

    public ObservableCollection<RecentPageItem> RecentPages { get; } = [];

    public RelayCommand<SearchResultItem?> OpenSearchResultCommand { get; }

    public string DateText
    {
        get => _dateText;
        private set => SetField(ref _dateText, value, nameof(DateText));
    }

    public string ClockText
    {
        get => _clockText;
        private set => SetField(ref _clockText, value, nameof(ClockText));
    }

    public string DataSourceNotice => "演示数据 · 30 条合成记录";

    public string SearchText
    {
        get => _searchText;
        set => SetField(ref _searchText, value, nameof(SearchText));
    }

    public bool IsSearchOpen
    {
        get => _isSearchOpen;
        set => SetField(ref _isSearchOpen, value, nameof(IsSearchOpen));
    }

    public bool HasSearchResults
    {
        get => _hasSearchResults;
        set => SetField(ref _hasSearchResults, value, nameof(HasSearchResults));
    }

    public string ActivePageTitle
    {
        get => _activePageTitle;
        private set => SetField(ref _activePageTitle, value, nameof(ActivePageTitle));
    }

    public string ActivePageKey
    {
        get => _activePageKey;
        private set => SetField(ref _activePageKey, value, nameof(ActivePageKey));
    }

    public string BreadcrumbDetail
    {
        get => _breadcrumbDetail;
        private set => SetField(ref _breadcrumbDetail, value, nameof(BreadcrumbDetail));
    }

    public string PageCountText
    {
        get => _pageCountText;
        private set => SetField(ref _pageCountText, value, nameof(PageCountText));
    }

    public string StatusHint
    {
        get => _statusHint;
        private set => SetField(ref _statusHint, value, nameof(StatusHint));
    }

    public string CurrentPageText => $"当前：{ActivePageTitle}";

    public string WebStateText
    {
        get => _webStateText;
        set
        {
            if (SetField(ref _webStateText, value, nameof(WebStateText)))
                OnPropertyChanged(nameof(DiagnosticsSummary));
        }
    }

    public string DiagnosticsSummary =>
        $"页面创建/释放由运行时记录 · {WebStateText}";

    public void SetNavigator(Action<PageKey> navigate) => _navigate = navigate;

    public void UpdateClock(DateTime now)
    {
        ClockText = now.ToString("HH:mm");
        DateText = now.ToString("MM-dd ddd");
    }

    public void RecordRecent(IWorkspacePage page)
    {
        var existing = RecentPages.FirstOrDefault(item => item.Key == page.Key);
        if (existing is not null)
            RecentPages.Remove(existing);

        RecentPages.Insert(0, new RecentPageItem
        {
            Key = page.Key,
            Title = page.Title,
            Subtitle = page.Key.Kind switch
            {
                PageKind.VisitList => "业务列表",
                PageKind.VisitDetail => page.Key.BusinessId,
                PageKind.WebDemo => "本地 HTML / NativeWebView",
                _ => page.Key.Value,
            },
            TimeText = DateTime.Now.ToString("HH:mm"),
        });

        while (RecentPages.Count > 6)
            RecentPages.RemoveAt(RecentPages.Count - 1);
    }

    public void UpdateShellState(IWorkspacePage? active, int pageCount, RuntimeDiagnostics diagnostics)
    {
        ActivePageTitle = active?.Title ?? "工作台首页";
        ActivePageKey = active?.Key.Value ?? "-";
        BreadcrumbDetail = active?.Key.Kind == PageKind.VisitDetail
            ? $"接诊详情 {active.Key.BusinessId}"
            : active?.Title ?? "工作台首页";
        PageCountText = $"页面 {pageCount}";
    }

    public void SetStatus(string text)
    {
        if (!string.IsNullOrWhiteSpace(text))
            StatusHint = text;
    }

    public void OpenSearchResult(SearchResultItem? result)
    {
        if (result is null)
            return;

        _navigate?.Invoke(result.Key);
        SearchText = string.Empty;
        IsSearchOpen = false;
    }

    public void CloseSearch() => IsSearchOpen = false;

    public void ClearSearch()
    {
        SearchText = string.Empty;
        SearchResults.Clear();
        HasSearchResults = false;
        IsSearchOpen = false;
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SearchText))
            RebuildSearch();
    }

    private void RebuildSearch()
    {
        SearchResults.Clear();
        var query = (SearchText ?? string.Empty).Trim();
        if (query.Length == 0)
        {
            HasSearchResults = false;
            IsSearchOpen = false;
            return;
        }

        AddIfMatches(query, NavigationCatalog.Features[0]);
        AddIfMatches(query, NavigationCatalog.Features[1]);
        AddIfMatches(query, NavigationCatalog.Features[2]);

        foreach (var visit in _repository.GetAll()
                     .Where(visit => visit.VisitNo.Contains(query, StringComparison.OrdinalIgnoreCase)
                                     || visit.PatientName.Contains(query, StringComparison.OrdinalIgnoreCase)
                                     || visit.Department.Contains(query, StringComparison.OrdinalIgnoreCase)
                                     || visit.Doctor.Contains(query, StringComparison.OrdinalIgnoreCase))
                     .Take(7))
        {
            SearchResults.Add(new SearchResultItem
            {
                Title = $"{visit.PatientName} · 接诊详情",
                Subtitle = $"{visit.VisitNo} · {visit.Status} · {visit.Department}",
                Glyph = "\uE77B",
                Key = PageKey.ForVisit(visit.VisitNo),
            });
        }

        HasSearchResults = SearchResults.Count > 0;
        IsSearchOpen = true;
    }

    private void AddIfMatches(string query, NavigationFeature feature)
    {
        if (feature.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
            || feature.Subtitle.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            SearchResults.Add(new SearchResultItem
            {
                Title = feature.Title,
                Subtitle = feature.Subtitle,
                Glyph = feature.Glyph,
                Key = feature.Key,
            });
        }
    }

    private bool SetField<T>(ref T field, T value, string propertyName)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
