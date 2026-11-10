using System.Globalization;

namespace Plan1.C.Store;

public static class VersionConstraint
{
    public static Version Parse(string value)
    {
        if (!Version.TryParse(value, out var parsed))
        {
            throw new FormatException($"unsupported synthetic version '{value}'");
        }

        return parsed;
    }

    public static bool Accepts(DependencyConstraint constraint, string version)
    {
        var parsed = Parse(version);
        var minimum = Parse(constraint.MinVersion);
        return constraint.CompatibleMajors.Contains(parsed.Major) && parsed >= minimum;
    }

    public static string Describe(DependencyConstraint constraint) =>
        $"compatibleMajors=[{string.Join(",", constraint.CompatibleMajors)}] min={constraint.MinVersion}";
}

public sealed class GraphNode
{
    public string PluginId { get; init; } = "";
    public required AuthoritativeState State { get; init; }
    public SnapshotRecord Snapshot => State.Snapshot;
}

public sealed class GraphLoadResult
{
    public Dictionary<string, GraphNode> Nodes { get; } = new(StringComparer.Ordinal);
    public List<string> Issues { get; } = new();
}

/// <summary>
/// The dependency graph is derived only from verified authoritative snapshots. A plugin whose
/// pointer or snapshot cannot be verified is not eligible to participate in the graph.
/// </summary>
public sealed class DependencyGraph
{
    private readonly GraphLoadResult _load;

    private DependencyGraph(GraphLoadResult load) => _load = load;

    public IReadOnlyDictionary<string, GraphNode> Nodes => _load.Nodes;
    public IReadOnlyList<string> LoadIssues => _load.Issues;

    public static DependencyGraph Load(StoreLayout layout, string? excluding = null)
    {
        var result = new GraphLoadResult();
        var store = new PluginStore(layout);
        foreach (var pluginId in layout.ListPluginIds())
        {
            if (excluding is not null && string.Equals(pluginId, excluding, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                var state = store.ReadAuthoritative(pluginId);
                result.Nodes[pluginId] = new GraphNode { PluginId = pluginId, State = state };
            }
            catch (StoreCorruptionException ex)
            {
                result.Issues.Add($"{pluginId}: {ex.Code} ({ex.Detail})");
            }
        }

        return new DependencyGraph(result);
    }

    public SnapshotRecord? SnapshotOf(string pluginId) =>
        _load.Nodes.TryGetValue(pluginId, out var node) ? node.Snapshot : null;

    /// <summary>
    /// Validates a candidate commit against the current graph (which must be read under the graph
    /// gate):
    /// 1. the candidate's own dependencies must be satisfied by current authoritative versions;
    /// 2. every reverse dependent (plugins that depend on the candidate) must accept the candidate
    ///    version and report healthy in the synthetic dependent probe;
    /// 3. the resulting graph must remain acyclic.
    /// The policy chosen for a failing reverse dependent is BLOCK the commit (the old generation
    /// stays authoritative); the experiment does not revert after commit.
    /// </summary>
    public CandidateValidation ValidateCandidate(SnapshotRecord candidate, SnapshotRecord currentSnapshot)
    {
        var validation = new CandidateValidation { Ok = true };

        foreach (var (dependencyId, constraint) in candidate.DependsOn.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!Nodes.TryGetValue(dependencyId, out var dependencyNode))
            {
                validation.Ok = false;
                validation.Code = "DEPENDENCY_MISSING";
                validation.Detail = $"candidate '{candidate.PluginId}' requires '{dependencyId}' which has no verified authoritative snapshot";
                validation.Issues.Add(validation.Detail);
                continue;
            }

            if (!VersionConstraint.Accepts(constraint, dependencyNode.Snapshot.Version))
            {
                validation.Ok = false;
                validation.Code = "DEPENDENCY_UNSATISFIED";
                validation.Detail =
                    $"candidate '{candidate.PluginId}@{candidate.Version}' requires '{dependencyId}' " +
                    $"{VersionConstraint.Describe(constraint)}, authoritative is {dependencyNode.Snapshot.Version}";
                validation.Issues.Add(validation.Detail);
            }
        }

        foreach (var (dependentId, node) in Nodes.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!node.Snapshot.DependsOn.TryGetValue(candidate.PluginId, out var constraint))
            {
                continue;
            }

            var compatible = VersionConstraint.Accepts(constraint, candidate.Version);
            var dependentHealthy = !node.Snapshot.Payload.Contains("DEPENDENT_UNHEALTHY", StringComparison.OrdinalIgnoreCase);
            var healthDetail = dependentHealthy
                ? $"dependent '{dependentId}@{node.Snapshot.Version}' health probe=healthy (sideEffects=none)"
                : $"dependent '{dependentId}@{node.Snapshot.Version}' health probe=unhealthy (fixture marker DEPENDENT_UNHEALTHY)";

            validation.ReverseDependents.Add(new DependentRevalidation
            {
                PluginId = dependentId,
                Generation = node.Snapshot.Generation,
                Version = node.Snapshot.Version,
                Constraint = VersionConstraint.Describe(constraint),
                Compatible = compatible,
                Healthy = dependentHealthy,
                HealthDetail = healthDetail,
            });

            if (!compatible)
            {
                validation.Ok = false;
                validation.Code = "DEPENDENT_INCOMPATIBLE";
                validation.Detail =
                    $"reverse dependency '{dependentId}@{node.Snapshot.Version}' (gen {node.Snapshot.Generation}) " +
                    $"requires '{candidate.PluginId}' {VersionConstraint.Describe(constraint)}, " +
                    $"candidate is {candidate.Version}; A-upgrade blocked";
                validation.Issues.Add(validation.Detail);
            }
            else if (!dependentHealthy)
            {
                validation.Ok = false;
                validation.Code = "DEPENDENT_UNHEALTHY";
                validation.Detail =
                    $"reverse dependency '{dependentId}@{node.Snapshot.Version}' is compatible with " +
                    $"'{candidate.PluginId}@{candidate.Version}' but its health probe failed; A-upgrade blocked";
                validation.Issues.Add(validation.Detail);
            }
        }

        if (WouldCreateCycle(candidate, currentSnapshot))
        {
            validation.Ok = false;
            validation.Code = "DEPENDENCY_CYCLE";
            validation.Detail = $"committing '{candidate.PluginId}@{candidate.Version}' would introduce a dependency cycle";
            validation.Issues.Add(validation.Detail);
        }

        return validation;
    }

    private bool WouldCreateCycle(SnapshotRecord candidate, SnapshotRecord currentSnapshot)
    {
        // Build adjacency with the candidate replacing its previous snapshot, then DFS.
        var adjacency = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (pluginId, node) in Nodes)
        {
            adjacency[pluginId] = node.Snapshot.DependsOn.Keys.ToList();
        }

        adjacency[candidate.PluginId] = candidate.DependsOn.Keys.ToList();
        if (!adjacency.ContainsKey(currentSnapshot.PluginId))
        {
            adjacency[currentSnapshot.PluginId] = currentSnapshot.DependsOn.Keys.ToList();
        }

        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);

        bool Visit(string id)
        {
            if (visited.Contains(id))
            {
                return false;
            }

            if (!visiting.Add(id))
            {
                return true;
            }

            if (adjacency.TryGetValue(id, out var dependencies))
            {
                foreach (var dependency in dependencies)
                {
                    if (adjacency.ContainsKey(dependency) && Visit(dependency))
                    {
                        return true;
                    }
                }
            }

            visiting.Remove(id);
            visited.Add(id);
            return false;
        }

        return adjacency.Keys.Any(Visit);
    }

    /// <summary>Checks every committed plugin's dependency constraints against authoritative versions.</summary>
    public List<string> CheckAllSatisfied()
    {
        var issues = new List<string>();
        foreach (var (pluginId, node) in Nodes.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            foreach (var (dependencyId, constraint) in node.Snapshot.DependsOn.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (!Nodes.TryGetValue(dependencyId, out var dependencyNode))
                {
                    issues.Add($"{pluginId}@{node.Snapshot.Version}: missing dependency '{dependencyId}'");
                    continue;
                }

                if (!VersionConstraint.Accepts(constraint, dependencyNode.Snapshot.Version))
                {
                    issues.Add(
                        $"{pluginId}@{node.Snapshot.Version} requires {dependencyId} " +
                        $"{VersionConstraint.Describe(constraint)} but authoritative is {dependencyNode.Snapshot.Version}");
                }
            }
        }

        return issues;
    }
}

public sealed class PendingTransaction
{
    public string TxnId { get; init; } = "";
    public int FromGeneration { get; init; }
    public int ToGeneration { get; init; }
    public string? Version { get; init; }
    public List<JournalRecord> Records { get; } = new();
}

public sealed class JournalConsistency
{
    public bool Ok { get; init; }
    public List<string> Issues { get; init; } = new();
    public int TransactionCount { get; init; }
    public int PendingCount { get; init; }
}

public static class JournalAnalyzer
{
    private static readonly HashSet<string> TerminalEvents = new(StringComparer.Ordinal)
    {
        "completed",
        "aborted",
        "commit-blocked",
        "recovery-completed",
        "recovery-aborted",
    };

    public static List<PendingTransaction> PendingTransactions(IEnumerable<JournalRecord> records)
    {
        var byTxn = records
            .Where(r => !string.IsNullOrEmpty(r.TxnId) && r.TxnId != "-")
            .GroupBy(r => r.TxnId, StringComparer.Ordinal)
            .OrderBy(g => g.Min(r => r.Seq));

        var pending = new List<PendingTransaction>();
        foreach (var group in byTxn)
        {
            var items = group.OrderBy(r => r.Seq).ToList();
            var intent = items.FirstOrDefault(r => r.Event == "intent");
            if (intent is null)
            {
                continue;
            }

            if (items.Any(r => TerminalEvents.Contains(r.Event)))
            {
                continue;
            }

            var transaction = new PendingTransaction
            {
                TxnId = group.Key,
                FromGeneration = intent.FromGeneration ?? 0,
                ToGeneration = intent.ToGeneration ?? 0,
                Version = intent.Version,
            };
            transaction.Records.AddRange(items);
            pending.Add(transaction);
        }

        return pending;
    }

    public static JournalConsistency Check(IReadOnlyList<JournalRecord> records, int authoritativeGeneration)
    {
        var issues = new List<string>();
        long previousSeq = 0;
        foreach (var record in records.OrderBy(r => r.Seq))
        {
            if (record.Seq <= previousSeq)
            {
                issues.Add($"seq not strictly increasing at {record.Seq} (previous {previousSeq})");
            }

            previousSeq = record.Seq;
        }

        var transactions = records
            .Where(r => !string.IsNullOrEmpty(r.TxnId) && r.TxnId != "-")
            .GroupBy(r => r.TxnId, StringComparer.Ordinal)
            .ToList();

        var pending = 0;
        var completedTargets = new HashSet<int>();
        foreach (var group in transactions)
        {
            var items = group.OrderBy(r => r.Seq).ToList();
            var intents = items.Where(r => r.Event == "intent").ToList();
            if (intents.Count == 0)
            {
                continue;
            }

            if (intents.Count > 1)
            {
                issues.Add($"txn {group.Key}: {intents.Count} intent records");
            }

            var terminal = items.Where(r => TerminalEvents.Contains(r.Event)).ToList();
            if (terminal.Count == 0)
            {
                pending++;
                continue;
            }

            if (terminal.Count > 1)
            {
                issues.Add($"txn {group.Key}: multiple terminal records: {string.Join(",", terminal.Select(t => t.Event))}");
            }

            var intent = intents[0];
            if (terminal.Any(t => t.Event == "completed"))
            {
                if (intent.ToGeneration is int target)
                {
                    completedTargets.Add(target);
                    if (target > authoritativeGeneration)
                    {
                        issues.Add(
                            $"txn {group.Key}: completed record for generation {target} is ahead of authoritative {authoritativeGeneration}");
                    }
                }
            }

            if (terminal.Any(t => t.Event == "aborted" || t.Event == "recovery-aborted"))
            {
                // An abort of an older source generation is normal after a later commit.
                if (intent.FromGeneration is int source && source > authoritativeGeneration)
                {
                    issues.Add(
                        $"txn {group.Key}: abort record for generation {source} is ahead of authoritative {authoritativeGeneration}");
                }
            }

            if (terminal.Any(t => t.Event == "recovery-completed"))
            {
                if (intent.ToGeneration is int target)
                {
                    completedTargets.Add(target);
                    if (target > authoritativeGeneration)
                    {
                        issues.Add(
                            $"txn {group.Key}: recovery-completed for generation {target} is ahead of authoritative {authoritativeGeneration}");
                    }
                }
            }
        }

        if (authoritativeGeneration > 0 && !completedTargets.Contains(authoritativeGeneration))
        {
            issues.Add(
                $"authoritative generation {authoritativeGeneration} has no completed journal record");
        }

        return new JournalConsistency
        {
            Ok = issues.Count == 0,
            Issues = issues,
            TransactionCount = transactions.Count(t => t.Any(r => r.Event == "intent")),
            PendingCount = pending,
        };
    }
}
