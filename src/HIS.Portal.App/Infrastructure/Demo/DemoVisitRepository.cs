using HIS.Portal.Contracts;

namespace HIS.Portal.Infrastructure.Demo;

/// <summary>
/// In-memory repository with deterministic synthetic visits, aligned one-for-one with the design
/// board's data.js (seed 20261115, 30 records). No production service, database, Oracle client or
/// legacy DLL is involved. This is the only M1 implementation of <see cref="IVisitRepository"/>
/// and it is explicitly marked synthetic.
/// </summary>
public sealed class DemoVisitRepository : IVisitRepository
{
    public string DataSourceNotice => DemoMode.DataSourceNotice;

    public bool IsSynthetic => true;

    private readonly object _gate = new();
    private readonly List<VisitRecord> _records = BuildSeedData();

    public event EventHandler? Changed;

    public int Count
    {
        get
        {
            lock (_gate)
                return _records.Count;
        }
    }

    public IReadOnlyList<VisitRecord> GetAll()
    {
        lock (_gate)
            return _records.Select(record => record.Clone()).ToArray();
    }

    public VisitRecord? Find(string visitNo)
    {
        lock (_gate)
        {
            var record = _records.FirstOrDefault(
                item => string.Equals(item.VisitNo, visitNo, StringComparison.OrdinalIgnoreCase));
            return record?.Clone();
        }
    }

    public VisitRecord? FindFirst()
    {
        lock (_gate)
            return _records.FirstOrDefault()?.Clone();
    }

    public void Update(VisitRecord updated)
    {
        ArgumentNullException.ThrowIfNull(updated);
#if DEBUG
        // Non-production evidence hook only. The normal demo repository never fails; this lets
        // the real window exercise the "保存失败但保留草稿" state. Release builds do not contain it.
        if (Environment.GetEnvironmentVariable("HIS_PORTAL_SIMULATE_SAVE_FAILURE") == "1")
            throw new InvalidOperationException("非生产故障注入：演示仓储写入被拒绝。");
#endif
        lock (_gate)
        {
            var index = _records.FindIndex(
                item => string.Equals(item.VisitNo, updated.VisitNo, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                throw new InvalidOperationException($"Visit '{updated.VisitNo}' does not exist.");

            _records[index] = updated.Clone();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static List<VisitRecord> BuildSeedData()
    {
        string[] names =
        [
            "陆景行", "沈清禾", "顾念慈", "江晚舟", "许知夏", "程亦凡", "苏沐阳", "叶书瑶",
            "韩思远", "宋明哲", "唐若溪", "周予安", "方子墨", "秦朗月", "白芷晴", "温如言",
            "贺云舟", "柏舒然", "姜一诺", "纪星河", "乔安澜", "罗景明", "邵雨桐", "魏嘉树",
            "傅清欢", "蒋牧之", "尹初夏", "岳临风", "祁南星", "骆听雨",
        ];

        string[] departments = ["心血管内科", "呼吸内科", "消化内科", "神经内科", "内分泌科", "全科门诊"];
        string[] doctors = ["林知远", "何清越", "钟毓秀", "谭书白"];
        string[][] complaints =
        [
            ["活动后胸闷气短 3 天", "阵发性心悸 1 周", "血压波动伴头晕 2 天", "夜间胸痛，休息后缓解", "体检发现心电图异常"],
            ["咳嗽咳痰 5 天，夜间加重", "发热伴咽痛 2 天", "活动后气促 1 月", "反复干咳 3 周", "胸部不适伴低热"],
            ["上腹隐痛 1 周，餐后明显", "反酸烧心 2 周", "腹胀伴食欲下降", "间断腹泻 3 天", "体检提示肝功能异常"],
            ["反复头痛 1 月", "头晕伴行走不稳 2 天", "入睡困难 3 周", "左手麻木 1 周", "记忆力下降半年"],
            ["口干多饮 2 周", "血糖控制不佳复诊", "甲状腺结节随访", "体重下降 1 月", "乏力怕冷 3 周"],
            ["常规健康咨询", "慢病用药复诊", "颈肩不适 1 周", "接种前评估", "体检报告解读"],
        ];
        string[] insurances = ["城镇职工医保", "城乡居民医保", "自费", "商业保险"];
        var priorities = new Dictionary<int, string>
        {
            [5] = "优先",
            [11] = "优先",
            [14] = "加急",
            [17] = "优先",
            [21] = "加急",
            [25] = "优先",
        };

        var rng = new DesignRandom(20261115);
        var records = new List<VisitRecord>(30);
        for (var i = 0; i < 30; i++)
        {
            // Evaluation order is the design source's object-literal order: department, sex, age,
            // doctor, chief complaint, visit type, insurance, telephone. Changing it would shift
            // every later synthetic value.
            var department = i == 11 ? departments[0] : departments[rng.Next(departments.Length)];
            var minutes = 8 * 60 + i * 10;
            var gender = rng.Next(2) > 0 ? "女" : "男";
            var age = 22 + rng.Next(56);
            var doctorIndex = i == 11 ? 0 : (rng.Next(8) < 4 ? 0 : 1 + rng.Next(3));
            var chiefComplaint = i == 11
                ? complaints[0][0]
                : complaints[Array.IndexOf(departments, department)][rng.Next(5)];
            var visitType = rng.Next(3) > 0 ? "复诊" : "初诊";
            var insurance = insurances[rng.Next(insurances.Length)];
            var phone = $"13{rng.Next(9)}****{1000 + rng.Next(9000)}";

            records.Add(new VisitRecord
            {
                VisitNo = $"MZ20261115-{i + 1:000}",
                PatientName = names[i],
                Gender = gender,
                Age = age,
                Department = department,
                Doctor = doctors[doctorIndex],
                Status = i < 8 ? "已完成" : i < 11 ? "已接诊" : "待接诊",
                AppointmentTime = $"{minutes / 60:00}:{minutes % 60:00}",
                Priority = priorities.GetValueOrDefault(i, "普通"),
                ChiefComplaint = chiefComplaint,
                Diagnosis = "待完善",
                Notes = string.Empty,
                VisitType = visitType,
                InsuranceType = insurance,
                Phone = phone,
            });
        }

        // The single fully-authored sample that threads the home, list and detail boards.
        records[11].Gender = "女";
        records[11].Age = 34;
        records[11].VisitType = "初诊";
        records[11].InsuranceType = "城镇职工医保";
        records[11].ChiefComplaint = "活动后胸闷气短 3 天，上楼梯时明显，休息数分钟可缓解；无夜间阵发性呼吸困难。";
        records[11].Diagnosis = "胸闷待查：劳力性心绞痛？建议完善心电图与心肌酶谱。";

        return records;
    }

    /// <summary>
    /// Exact port of data.js's LCG. JavaScript multiplies as IEEE-754 doubles, so the low bits
    /// differ from a 64-bit integer product. The double product is truncated to Int64, then the
    /// low 32 bits are taken (JS ToInt32) and masked with 0x7fffffff, matching `(s * 1103515245 +
    /// 12345) &amp; 0x7fffffff` in the design source.
    /// </summary>
    private struct DesignRandom
    {
        private int _state;

        public DesignRandom(int seed) => _state = seed;

        public int Next(int limit)
        {
            unchecked
            {
                var product = (long)((double)_state * 1103515245.0 + 12345.0);
                _state = (int)product & 0x7FFFFFFF;
            }

            return (_state >> 8) % limit;
        }
    }
}
