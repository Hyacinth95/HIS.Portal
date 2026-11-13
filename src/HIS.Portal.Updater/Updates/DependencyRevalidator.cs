using HIS.Portal.SDK.Manifest;
using HIS.Portal.SDK.Packaging.Updates;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Updater.Updates;

/// <summary>
/// Re-verifies the candidate's forward dependencies and every installed plugin's reverse dependency
/// on the candidate while the global commit gate is held. A dependency that would be broken by the
/// switch stops the transaction; it is never repaired by mutating another plugin.
/// </summary>
public sealed class DependencyRevalidator
{
    private readonly string _storeRoot;

    public DependencyRevalidator(string storeRoot)
    {
        _storeRoot = StateStoreLayout.NormalizeRoot(storeRoot);
    }

    public async ValueTask<DependencyResult> RevalidateAsync(
        PluginId candidateId,
        string candidateVersion,
        PluginManifest candidateManifest,
        CancellationToken cancellationToken = default)
    {
        var (result, _) = await BuildEvidenceAsync(candidateId, candidateVersion, candidateManifest, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async ValueTask<(DependencyResult Result, DependencyEvidence? Evidence)> BuildEvidenceAsync(
        PluginId candidateId,
        string candidateVersion,
        PluginManifest candidateManifest,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidateManifest);
        var store = new StateStore(_storeRoot);
        var installed = new Dictionary<string, InstalledManifest>(StringComparer.Ordinal);
        IReadOnlyList<string> ids;
        try
        {
            ids = store.ListInitializedPlugins();
        }
        catch (StateException ex)
        {
            return (DependencyResult.Reject(UpdateReasonCodes.StateReadFailed, ex.Message), null);
        }

        foreach (var id in ids)
        {
            if (string.Equals(id, candidateId.Value, StringComparison.Ordinal))
                continue;

            try
            {
                var snapshot = store.ReadActiveSnapshot(new PluginId(id));
                if (snapshot?.CommittedActiveVersion is null)
                    continue;
                var manifestPath = Path.Combine(
                    _storeRoot,
                    "plugins",
                    id,
                    "versions",
                    snapshot.CommittedActiveVersion,
                    "manifest.json");
                if (!File.Exists(manifestPath))
                {
                    return (DependencyResult.Reject(
                        UpdateReasonCodes.RevalidationFailed,
                        $"installed plugin '{id}' has a committed version but no manifest; the dependency graph cannot be proven"), null);
                }

                var bytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken).ConfigureAwait(false);
                var json = System.Text.Encoding.UTF8.GetString(bytes);
                var validation = ManifestValidator.Validate(json, ManifestValidationOptions.Empty);
                if (!validation.IsValid || validation.Manifest is null)
                {
                    return (DependencyResult.Reject(
                        UpdateReasonCodes.RevalidationFailed,
                        $"installed plugin '{id}' manifest is invalid: {validation.Describe()}"), null);
                }

                var manifestHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
                installed[id] = new InstalledManifest(
                    snapshot.CommittedActiveVersion,
                    snapshot.CommittedPackageHash ?? string.Empty,
                    manifestHash,
                    validation.Manifest);
            }
            catch (Exception ex) when (ex is StateException or IOException or UnauthorizedAccessException)
            {
                return (DependencyResult.Reject(UpdateReasonCodes.StateReadFailed, $"plugin '{id}' could not be read: {ex.Message}"), null);
            }
        }

        foreach (var dependency in candidateManifest.Dependencies)
        {
            if (!installed.TryGetValue(dependency.Id, out var target))
            {
                return (DependencyResult.Reject(
                    UpdateReasonCodes.DependencyMissing,
                    $"candidate requires '{dependency.Id}' but no committed version of it is installed"), null);
            }

            if (!Satisfies(dependency, target.Version))
            {
                return (DependencyResult.Reject(
                    UpdateReasonCodes.DependencyMissing,
                    $"candidate requires '{dependency.Id}' in [{dependency.MinVersion ?? "*"}, {dependency.MaxVersion ?? "*"}] but installed '{target.Version}'"), null);
            }
        }

        foreach (var (id, installedManifest) in installed)
        {
            foreach (var dependency in installedManifest.Manifest.Dependencies)
            {
                if (!string.Equals(dependency.Id, candidateId.Value, StringComparison.Ordinal))
                    continue;

                if (!Satisfies(dependency, candidateVersion))
                {
                    return (DependencyResult.Reject(
                        UpdateReasonCodes.ReverseDependencyBroken,
                        $"plugin '{id}' requires '{candidateId}' in [{dependency.MinVersion ?? "*"}, {dependency.MaxVersion ?? "*"}], candidate is '{candidateVersion}'"), null);
                }
            }
        }

        var cycle = FindCycle(candidateId.Value, candidateManifest, installed);
        if (cycle is not null)
            return (DependencyResult.Reject(UpdateReasonCodes.RevalidationFailed, "dependency cycle: " + cycle), null);

        var evidence = new DependencyEvidence(
            candidateId.Value,
            candidateVersion,
            candidateManifest.Dependencies,
            installed.ToDictionary(
                pair => pair.Key,
                pair => new InstalledDependencyEvidence(pair.Value.Version, pair.Value.PackageHash, pair.Value.ManifestHash, pair.Value.Manifest.Dependencies),
                StringComparer.Ordinal));
        return (DependencyResult.Accepted, evidence);
    }

    /// <summary>
    /// Pure in-lock check: the authoritative snapshots must still be exactly the identities that were
    /// verified outside the gate. It performs no I/O, plugin call, network call or await.
    /// </summary>
    public static DependencyResult CheckSnapshots(
        DependencyEvidence evidence,
        IReadOnlyDictionary<string, PluginStateSnapshot> snapshots)
    {
        foreach (var (id, installed) in evidence.Installed)
        {
            if (!snapshots.TryGetValue(id, out var snapshot))
                return DependencyResult.Reject(UpdateReasonCodes.ReverseDependencyBroken, $"installed dependency '{id}' disappeared before the commit");
            if (!string.Equals(snapshot.CommittedActiveVersion, installed.Version, StringComparison.Ordinal)
                || !string.Equals(snapshot.CommittedPackageHash, installed.PackageHash, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(snapshot.CommittedManifestHash, installed.ManifestHash, StringComparison.OrdinalIgnoreCase))
            {
                return DependencyResult.Reject(UpdateReasonCodes.ReverseDependencyBroken,
                    $"installed dependency '{id}' changed between graph verification and the commit");
            }
        }

        var extra = snapshots.Keys.FirstOrDefault(id =>
            !string.Equals(id, evidence.CandidateId, StringComparison.Ordinal)
            && !evidence.Installed.ContainsKey(id));
        if (extra is not null)
            return DependencyResult.Reject(UpdateReasonCodes.RevalidationFailed, $"a new installed plugin '{extra}' appeared after graph verification");

        foreach (var dependency in evidence.CandidateDependencies)
        {
            if (!snapshots.TryGetValue(dependency.Id, out var dependent)
                || !Satisfies(dependency, dependent.CommittedActiveVersion ?? string.Empty))
            {
                return DependencyResult.Reject(UpdateReasonCodes.DependencyMissing, $"candidate dependency '{dependency.Id}' no longer satisfies the range");
            }
        }

        return DependencyResult.Accepted;
    }

    private static string? FindCycle(
        string candidateId,
        PluginManifest candidate,
        IReadOnlyDictionary<string, InstalledManifest> installed)
    {
        var graph = installed.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.Manifest.Dependencies.Select(dependency => dependency.Id).ToArray(),
            StringComparer.Ordinal);
        graph[candidateId] = candidate.Dependencies.Select(dependency => dependency.Id).ToArray();

        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var path = new List<string>();

        bool Visit(string id)
        {
            if (visiting.Contains(id))
            {
                path.Add(id);
                return true;
            }

            if (!visited.Add(id))
                return false;

            visiting.Add(id);
            path.Add(id);
            if (graph.TryGetValue(id, out var children))
            {
                foreach (var child in children)
                {
                    if (Visit(child))
                        return true;
                }
            }

            visiting.Remove(id);
            path.RemoveAt(path.Count - 1);
            return false;
        }

        return Visit(candidateId) ? string.Join(" -> ", path) : null;
    }

    private static bool Satisfies(PluginDependency dependency, string version)
    {
        if (!PortalVersion.TryParse(version, out var parsed))
            return false;
        if (dependency.MinVersion is not null
            && PortalVersion.TryParse(dependency.MinVersion, out var min)
            && parsed.CompareTo(min) < 0)
        {
            return false;
        }

        if (dependency.MaxVersion is not null
            && PortalVersion.TryParse(dependency.MaxVersion, out var max)
            && parsed.CompareTo(max) > 0)
        {
            return false;
        }

        return true;
    }

    private sealed record InstalledManifest(string Version, string PackageHash, string ManifestHash, PluginManifest Manifest);
}

public sealed record DependencyResult(bool Ok, string? ReasonCode, string Detail)
{
    public static DependencyResult Accepted { get; } = new(true, null, string.Empty);

    public static DependencyResult Reject(string reasonCode, string detail) => new(false, reasonCode, detail);
}

/// <summary>Precomputed dependency evidence; only compared under the commit lock.</summary>
public sealed record InstalledDependencyEvidence(
    string Version,
    string PackageHash,
    string ManifestHash,
    IReadOnlyList<HIS.Portal.SDK.Manifest.PluginDependency> Dependencies);

public sealed record DependencyEvidence(
    string CandidateId,
    string CandidateVersion,
    IReadOnlyList<HIS.Portal.SDK.Manifest.PluginDependency> CandidateDependencies,
    IReadOnlyDictionary<string, InstalledDependencyEvidence> Installed);
