using HIS.Portal.Contracts;
using HIS.Portal.Modules.Home;
using HIS.Portal.Navigation;
using Xunit;

namespace HIS.Portal.Tests;

public sealed class HomeEmptyQueueTests
{
    [Fact]
    public void EmptyWaitingQueueUsesTheRealHomeViewModelEmptyCopyAndDisabledPrimaryAction()
    {
        var repository = new EmptyWaitingRepository();
        PageKey? navigated = null;
        var viewModel = new HomeViewModel(repository, key => navigated = key);

        Assert.Equal(2, viewModel.TodayVisits);
        Assert.Equal(0, viewModel.WaitingVisits);
        Assert.Empty(viewModel.WaitingQueue);
        Assert.Null(viewModel.NextWaiting);
        Assert.False(viewModel.HasWaitingPatient);
        Assert.Equal("待接诊 0", viewModel.WaitingBadgeText);
        Assert.Equal("当前没有待接诊患者", viewModel.NextWaitingText);
        Assert.Equal("暂无", viewModel.NextWaitingPatientName);
        Assert.Equal("—", viewModel.NextWaitingVisitNo);

        viewModel.OpenFirstWaitingVisitCommand.Execute(null);
        Assert.Null(navigated);
    }

    private sealed class EmptyWaitingRepository : IVisitRepository
    {
        private readonly List<VisitRecord> _records =
        [
            Record("MZ-EMPTY-001", "合成甲", "已完成"),
            Record("MZ-EMPTY-002", "合成乙", "已接诊"),
        ];

        public string DataSourceNotice => "隔离的空待接诊队列（合成）";
        public bool IsSynthetic => true;
        public event EventHandler? Changed { add { } remove { } }
        public int Count => _records.Count;
        public IReadOnlyList<VisitRecord> GetAll() => _records;
        public VisitRecord? Find(string visitNo) =>
            _records.FirstOrDefault(item => item.VisitNo == visitNo);
        public VisitRecord? FindFirst() => _records.FirstOrDefault();
        public void Update(VisitRecord updated)
        {
            var index = _records.FindIndex(item => item.VisitNo == updated.VisitNo);
            if (index >= 0)
                _records[index] = updated.Clone();
        }

        private static VisitRecord Record(string number, string name, string status) => new()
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
}
