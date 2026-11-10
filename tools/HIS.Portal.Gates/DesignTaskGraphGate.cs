using System.Text.RegularExpressions;

namespace HIS.Portal.Gates;

/// <summary>
/// DG-1 reads the 43-row task table in section 5.2 of the implementation design and validates
/// uniqueness, dependency existence, forward-only ordering, the S0 boundary, the S1/S2 shared
/// P2-014 prerequisite and Runtime's P2-043/P2-044 prerequisite. It does not maintain a second
/// hand-written DAG.
/// </summary>
public static class DesignTaskGraphGate
{
    private static readonly Regex TaskIdPattern = new(@"^P2-\d{3}$", RegexOptions.CultureInvariant);
    private static readonly Regex TaskReferencePattern = new(@"P2-\d{3}", RegexOptions.CultureInvariant);

    public static GateReport Run(GateContext context)
    {
        var findings = new List<GateFinding>();
        var notes = new List<string>();
        var designPath = context.Design ?? Path.Combine(
            context.Root,
            "docs",
            "architecture",
            "portal-platform-implementation-design.md");

        if (!File.Exists(designPath))
        {
            findings.Add(new GateFinding("DesignMissing", designPath));
            return GateOutput.Report("DG-1", context, findings, notes);
        }

        var lines = File.ReadAllLines(designPath);
        var start = FindSection(lines, "### 5.2");
        var end = FindSection(lines, "### 5.3");
        if (start < 0 || end <= start)
        {
            findings.Add(new GateFinding("TaskTableMissing", "Could not locate section 5.2 task table."));
            return GateOutput.Report("DG-1", context, findings, notes);
        }

        var tasks = ParseTasks(lines, start, end);
        notes.Add($"design={designPath}");
        notes.Add($"taskCount={tasks.Count}; slices={string.Join(",", tasks.Select(task => task.Slice).Distinct())}");

        if (tasks.Count != 43)
            findings.Add(new GateFinding("TaskCount", $"Expected 43 task IDs, found {tasks.Count}."));

        var duplicateIds = tasks.GroupBy(task => task.Id, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key);
        foreach (var duplicate in duplicateIds)
            findings.Add(new GateFinding("DuplicateTaskId", duplicate));

        var byId = tasks
            .GroupBy(task => task.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        foreach (var task in tasks)
        {
            foreach (var dependency in task.Dependencies)
            {
                if (!byId.TryGetValue(dependency, out var dependencyTask))
                {
                    findings.Add(new GateFinding(
                        "MissingDependency",
                        $"{task.Id} depends on missing {dependency}."));
                    continue;
                }

                if (dependencyTask.Index >= task.Index)
                {
                    findings.Add(new GateFinding(
                        "BackwardEdge",
                        $"{task.Id} (row {task.Index + 1}) depends on {dependency} (row {dependencyTask.Index + 1}); dependencies must be earlier."));
                }
            }
        }

        DetectCycles(tasks, byId, findings);

        foreach (var task in tasks.Where(task => task.Slice.Equals("S0", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var dependency in task.Dependencies)
            {
                if (byId.TryGetValue(dependency, out var dependencyTask)
                    && !dependencyTask.Slice.Equals("S0", StringComparison.OrdinalIgnoreCase))
                {
                    findings.Add(new GateFinding(
                        "S0DependsOnLaterSlice",
                        $"{task.Id} (S0) depends on {dependency} ({dependencyTask.Slice})."));
                }
            }
        }

        RequireDependency(byId, "P2-020", "P2-014", "S1/S2 shared baseline", findings);
        RequireDependency(byId, "P2-040", "P2-014", "S1/S2 shared baseline", findings);
        RequireDependency(byId, "P2-050", "P2-043", "Runtime recovery prerequisite", findings);
        RequireDependency(byId, "P2-050", "P2-044", "Runtime recovery prerequisite", findings);

        foreach (var task in tasks)
        {
            var opposite = task.Slice.ToUpperInvariant() switch
            {
                "S1" => "S2",
                "S2" => "S1",
                _ => null,
            };

            if (opposite is null)
                continue;

            foreach (var dependency in task.Dependencies)
            {
                if (byId.TryGetValue(dependency, out var dependencyTask)
                    && dependencyTask.Slice.Equals(opposite, StringComparison.OrdinalIgnoreCase))
                {
                    findings.Add(new GateFinding(
                        "S1S2Coupling",
                        $"{task.Id} ({task.Slice}) depends on {dependency} ({dependencyTask.Slice}); S1 and S2 must be parallel."));
                }
            }
        }

        return GateOutput.Report("DG-1", context, findings, notes);
    }

    private static List<DesignTask> ParseTasks(string[] lines, int start, int end)
    {
        var tasks = new List<DesignTask>();
        for (var i = start + 1; i < end; i++)
        {
            var line = lines[i].Trim();
            if (!line.StartsWith('|'))
                continue;

            var cells = line.Trim('|').Split('|').Select(cell => cell.Trim()).ToArray();
            if (cells.Length < 5)
                continue;

            var id = cells[0].Trim('*', ' ');
            if (!TaskIdPattern.IsMatch(id))
                continue;

            var slice = cells[1].Trim('*', ' ');
            var dependencyCell = cells[4];
            var dependencies = TaskReferencePattern.Matches(dependencyCell)
                .Select(match => match.Value)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            tasks.Add(new DesignTask(id, slice, dependencies, tasks.Count));
        }

        return tasks;
    }

    private static void DetectCycles(
        IReadOnlyList<DesignTask> tasks,
        IReadOnlyDictionary<string, DesignTask> byId,
        ICollection<GateFinding> findings)
    {
        var state = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var task in tasks)
        {
            if (!state.ContainsKey(task.Id))
                Visit(task, byId, state, findings);
        }
    }

    private static void Visit(
        DesignTask task,
        IReadOnlyDictionary<string, DesignTask> byId,
        IDictionary<string, int> state,
        ICollection<GateFinding> findings)
    {
        if (state.TryGetValue(task.Id, out var current))
        {
            if (current == 1)
                findings.Add(new GateFinding("DependencyCycle", $"Cycle reached at {task.Id}."));
            return;
        }

        state[task.Id] = 1;
        foreach (var dependency in task.Dependencies)
        {
            if (byId.TryGetValue(dependency, out var dependencyTask))
                Visit(dependencyTask, byId, state, findings);
        }

        state[task.Id] = 2;
    }

    private static void RequireDependency(
        IReadOnlyDictionary<string, DesignTask> byId,
        string taskId,
        string dependencyId,
        string reason,
        ICollection<GateFinding> findings)
    {
        if (!byId.TryGetValue(taskId, out var task))
        {
            findings.Add(new GateFinding("RequiredTaskMissing", $"{taskId} is missing ({reason})."));
            return;
        }

        if (!task.Dependencies.Contains(dependencyId, StringComparer.Ordinal))
        {
            findings.Add(new GateFinding(
                "RequiredDependencyMissing",
                $"{taskId} must depend on {dependencyId} ({reason})."));
        }
    }

    private static int FindSection(string[] lines, string heading)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimStart().StartsWith(heading, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    private sealed record DesignTask(string Id, string Slice, IReadOnlyList<string> Dependencies, int Index);
}
