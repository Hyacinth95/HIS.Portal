using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HIS.Portal.Contracts;
using HIS.Portal.Navigation;
using HIS.Portal.Diagnostics;
using HIS.Portal.Infrastructure.Demo;

namespace HIS.Portal.Modules.Home;

public sealed partial class HomeViewModel : PageViewModelBase
{
    private readonly IVisitRepository _repository;
    private readonly Action<PageKey> _navigate;

    public HomeViewModel(IVisitRepository repository, Action<PageKey> navigate)
    {
        _repository = repository;
        _navigate = navigate;

        var visits = repository.GetAll();
        TodayVisits = visits.Count;
        WaitingVisits = visits.Count(visit => visit.Status == "待接诊");
        SeenVisits = visits.Count(visit => visit.Status == "已接诊");
        CompletedVisits = visits.Count(visit => visit.Status == "已完成");
        UrgentVisits = visits.Count(visit => visit.Priority == "加急");
        PriorityVisits = visits.Count(visit => visit.Priority == "优先");
        RecentVisits = new ObservableCollection<VisitRecord>(visits.Take(4));
        WaitingQueue = new ObservableCollection<VisitRecord>(
            visits.Where(visit => visit.Status == "待接诊").Take(4));
        NextWaiting = visits.FirstOrDefault(visit => visit.Status == "待接诊");
        NextWaitingText = NextWaiting is { } next
            ? $"下一位：{next.PatientName} · {next.Department} · {next.AppointmentTime}"
            : "当前没有待接诊患者";
        TodayText = "2026年11月15日 星期日";
        Greeting = "上午好，林医师";
    }

    public override string Title => "工作台首页";

    public string Greeting { get; }

    public string TodayText { get; }

    public string NextWaitingText { get; }

    public VisitRecord? NextWaiting { get; }

    public string NextWaitingPatientName => NextWaiting?.PatientName ?? "暂无";

    public string NextWaitingInitial => NextWaiting?.Initials ?? "—";

    public string NextWaitingGenderAge => NextWaiting?.GenderAge ?? "—";

    public string NextWaitingVisitNo => NextWaiting?.VisitNo ?? "—";

    public string NextWaitingDepartment => NextWaiting?.Department ?? "—";

    public string NextWaitingTime => NextWaiting?.AppointmentTime ?? "—";

    public string NextWaitingComplaint => NextWaiting?.ChiefComplaintSummary ?? "—";

    public string NextWaitingPriority => NextWaiting?.Priority ?? "普通";

    public bool HasPriorityHighlight => NextWaiting is { Priority: "加急" or "优先" };

    public bool HasWaitingPatient => NextWaiting is not null;

    public string WaitingBadgeText => $"待接诊 {WaitingVisits}";

    public int TodayVisits { get; }

    public int WaitingVisits { get; }

    public int SeenVisits { get; }

    public int CompletedVisits { get; }

    public int UrgentVisits { get; }

    public int PriorityVisits { get; }

    public int UrgentOrPriorityVisits => UrgentVisits + PriorityVisits;

    public string CompletedRateText =>
        TodayVisits == 0 ? "完成率 0%" : $"完成率 {(int)Math.Round(CompletedVisits * 100.0 / TodayVisits)}%";

    public string UrgentPriorityText => $"加急 {UrgentVisits} · 优先 {PriorityVisits}";

    public ObservableCollection<VisitRecord> RecentVisits { get; }

    public ObservableCollection<VisitRecord> WaitingQueue { get; }

    [RelayCommand]
    private void OpenVisitList() => _navigate(PageKey.VisitList);

    [RelayCommand]
    private void OpenWebDemo() => _navigate(PageKey.WebDemo);

    [RelayCommand]
    private void OpenVisit(VisitRecord? visit)
    {
        if (visit is not null)
            _navigate(PageKey.ForVisit(visit.VisitNo));
    }

    [RelayCommand]
    private void OpenFirstWaitingVisit()
    {
        var visit = NextWaiting ?? _repository.GetAll().FirstOrDefault(item => item.Status == "待接诊");
        if (visit is not null)
            _navigate(PageKey.ForVisit(visit.VisitNo));
    }
}
