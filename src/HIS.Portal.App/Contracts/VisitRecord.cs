namespace HIS.Portal.Contracts;

public sealed class VisitRecord
{
    public required string VisitNo { get; init; }

    public required string PatientName { get; init; }

    public required string Gender { get; set; }

    public required int Age { get; set; }

    public required string Department { get; init; }

    public required string Doctor { get; init; }

    public required string Status { get; set; }

    public required string AppointmentTime { get; init; }

    public required string Priority { get; set; }

    public required string ChiefComplaint { get; set; }

    public required string Diagnosis { get; set; }

    public required string Notes { get; set; }

    public string VisitType { get; set; } = "普通门诊";

    public string InsuranceType { get; set; } = "城镇职工医保";

    public string Phone { get; init; } = "138****0000";

    public string VisitDate { get; init; } = "2026-11-15";

    public string AppointmentDateTime => $"{VisitDate} {AppointmentTime}";

    public string Initials => string.IsNullOrWhiteSpace(PatientName) ? "患" : PatientName[..1];

    public string GenderAge => $"{Gender} · {Age} 岁";

    public string ChiefComplaintSummary
    {
        get
        {
            if (string.IsNullOrWhiteSpace(ChiefComplaint))
                return string.Empty;

            var cut = ChiefComplaint.IndexOfAny(['，', '；', '。']);
            return cut > 0 ? ChiefComplaint[..cut] : ChiefComplaint;
        }
    }

    public string ShortVisitNo => VisitNo.Length <= 3 ? VisitNo : VisitNo[^3..];

    public bool IsCompleted => Status == "已完成";

    public bool IsSeen => Status == "已接诊";

    public bool IsWaiting => Status == "待接诊";

    public bool IsUrgent => Priority == "加急";

    public bool IsPriority => Priority == "优先";

    public bool IsNormalPriority => !IsUrgent && !IsPriority;

    public string OpenActionLabel => Status == "待接诊" ? "接诊" : "查看";

    public VisitRecord Clone() => new()
    {
        VisitNo = VisitNo,
        PatientName = PatientName,
        Gender = Gender,
        Age = Age,
        Department = Department,
        Doctor = Doctor,
        Status = Status,
        AppointmentTime = AppointmentTime,
        Priority = Priority,
        ChiefComplaint = ChiefComplaint,
        Diagnosis = Diagnosis,
        Notes = Notes,
        VisitType = VisitType,
        InsuranceType = InsuranceType,
        Phone = Phone,
        VisitDate = VisitDate,
    };
}
