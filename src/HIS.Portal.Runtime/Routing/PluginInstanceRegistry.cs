using HIS.Portal.Runtime.Security;
using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Runtime.Routing;

public enum RegisteredInstanceState
{
    Starting,
    Ready,
    Stopping,
    Faulted,
}

/// <summary>
/// One started plugin instance as known to the route gate. <see cref="ServiceReady"/> and
/// <see cref="RoutesPublished"/> are only ever set by <see cref="PluginInstanceRegistry.MarkReady"/>
/// from a verified authoritative snapshot; they are not a test flag and not the S3 "Started" state.
/// </summary>
public sealed record PluginInstanceRecord(
    PluginId PluginId,
    string Version,
    int CommitGeneration,
    long CommitRevision,
    string PackageHash,
    int ProcessId,
    long AlcId,
    RegisteredInstanceState State,
    bool ServiceReady,
    bool RoutesPublished,
    DateTimeOffset StartedAt,
    PluginInstanceBinding Binding,
    string? FaultReason = null)
{
    public bool IsCurrentProcess => ProcessId == Environment.ProcessId;

    public string TransactionId { get; init; } = string.Empty;

    public string SnapshotHash { get; init; } = string.Empty;

    public string ManifestHash { get; init; } = string.Empty;
}

/// <summary>
/// The one route-visible P5 token: Ready record + exact published material. RouteGate and any other
/// consumer take both from this same immutable reference.
/// </summary>
public sealed record PublishedRouteRecord(PluginInstanceRecord Instance, VerifiedLoadMaterial Material);

public sealed record InstanceReadyResult(bool Ready, string ReasonCode, string Detail)
{
    public static InstanceReadyResult Ok { get; } = new(true, string.Empty, string.Empty);

    public static InstanceReadyResult Reject(string reasonCode, string detail) => new(false, reasonCode, detail);
}

/// <summary>
/// The in-process instance registry. A plugin instance is registered as Starting when the runtime
/// publishes it, and becomes Ready only when the host presents the authoritative snapshot proving
/// committedActiveVersion/generation/serviceReady/routePublication/disabled. An instance whose
/// snapshot changed underneath it is marked Faulted and can never serve.
/// </summary>
public sealed class PluginInstanceRegistry
{
    private readonly object _sync = new();
    private readonly Dictionary<string, PluginInstanceRecord> _instances = new(StringComparer.Ordinal);
    private readonly Dictionary<string, VerifiedLoadMaterial> _materials = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PublishedRouteRecord> _published = new(StringComparer.Ordinal);

    public bool TryGetPublished(PluginId pluginId, out PublishedRouteRecord? published)
    {
        lock (_sync)
            return _published.TryGetValue(pluginId.Value, out published);
    }

    public IReadOnlyList<PluginInstanceRecord> Instances
    {
        get
        {
            lock (_sync)
                return _instances.Values.ToArray();
        }
    }

    public void RegisterStarting(PluginInstanceBinding binding, int commitGeneration, long commitRevision, int processId, DateTimeOffset startedAt, string transactionId = "", string snapshotHash = "", string manifestHash = "", VerifiedLoadMaterial? material = null)
    {
        lock (_sync)
        {
            _published.Remove(binding.PluginId.Value);
            var record = new PluginInstanceRecord(
                binding.PluginId,
                binding.Version,
                commitGeneration,
                commitRevision,
                binding.PackageHash,
                processId,
                binding.AlcId,
                RegisteredInstanceState.Starting,
                ServiceReady: false,
                RoutesPublished: false,
                startedAt,
                binding)
            {
                TransactionId = transactionId,
                SnapshotHash = snapshotHash,
                ManifestHash = manifestHash,
            };
            _instances[binding.PluginId.Value] = record;
            if (material is not null)
            {
                _materials[binding.PluginId.Value] = material;
                _published[binding.PluginId.Value] = new PublishedRouteRecord(record, material);
            }
        }
    }

    /// <summary>
    /// P5 prebuild: validates everything and returns the exact immutable Ready record without making
    /// it visible. The Host performs all I/O/allocation before the commit boundary.
    /// </summary>
    public InstanceReadyResult PrepareReady(
        PluginId pluginId,
        PluginInstanceBinding binding,
        PluginStateSnapshot snapshot,
        out PluginInstanceRecord? prepared)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        prepared = null;
        lock (_sync)
        {
            if (!_instances.TryGetValue(pluginId.Value, out var record))
                return InstanceReadyResult.Reject("INSTANCE_NOT_RUNNING", "no registered instance");
            if (!string.Equals(record.Binding.Version, binding.Version, StringComparison.Ordinal)
                || record.Binding.AlcId != binding.AlcId
                || record.Binding.Generation != binding.Generation)
                return InstanceReadyResult.Reject("INSTANCE_STALE", "the registry record belongs to another instance");
            if (!string.Equals(snapshot.PluginId, pluginId.Value, StringComparison.Ordinal)
                || !string.Equals(snapshot.CommittedActiveVersion, binding.Version, StringComparison.Ordinal)
                || snapshot.Generation != record.CommitGeneration
                || !string.Equals(snapshot.CommittedPackageHash, record.PackageHash, StringComparison.Ordinal))
                return InstanceReadyResult.Reject("GENERATION_MISMATCH", "the snapshot does not match the committed instance");
            if (snapshot.Disabled)
                return InstanceReadyResult.Reject("PLUGIN_DISABLED", "the plugin is disabled");
            if (snapshot.Transaction.State is not (TransactionState.Committed or TransactionState.RolledBack))
                return InstanceReadyResult.Reject("RECOVERY_PENDING", "the transaction is not committed");
            if (!snapshot.Transaction.ServiceReady)
                return InstanceReadyResult.Reject("SERVICE_NOT_READY", "serviceReady is false");
            if (snapshot.Transaction.RoutePublication != RoutePublication.Published)
                return InstanceReadyResult.Reject("ROUTE_NOT_PUBLISHED", "routePublication is not Published");
            if (snapshot.Transaction.StartPhase == StartPhase.AwaitingSession)
                return InstanceReadyResult.Reject("AWAITING_SESSION", "the instance is waiting for a session");

            prepared = record with
            {
                State = RegisteredInstanceState.Ready,
                ServiceReady = true,
                RoutesPublished = true,
                CommitRevision = snapshot.Revision,
                TransactionId = snapshot.Transaction.Id,
                SnapshotHash = snapshot.SnapshotHash,
                ManifestHash = snapshot.CommittedManifestHash ?? record.ManifestHash,
            };
            return InstanceReadyResult.Ok;
        }
    }

    /// <summary>
    /// P5: the one route-visible reference replacement. Validation was completed by PrepareReady; this
    /// only verifies the same live instance is still Starting and swaps the prebuilt record.
    /// </summary>
    public InstanceReadyResult PublishPrepared(PluginInstanceRecord prepared, VerifiedLoadMaterial? material = null)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        lock (_sync)
        {
            if (!_instances.TryGetValue(prepared.PluginId.Value, out var current))
                return InstanceReadyResult.Reject("INSTANCE_NOT_RUNNING", "no registered instance");
            if (current.Binding.AlcId != prepared.Binding.AlcId
                || current.Binding.Generation != prepared.Binding.Generation
                || current.CommitGeneration != prepared.CommitGeneration)
                return InstanceReadyResult.Reject("INSTANCE_STALE", "the instance changed before P5");
            if (current.State == RegisteredInstanceState.Ready)
            {
                _instances[prepared.PluginId.Value] = prepared;
                if (material is not null)
                    _materials[prepared.PluginId.Value] = material;
                if (_materials.TryGetValue(prepared.PluginId.Value, out var existing))
                    _published[prepared.PluginId.Value] = new PublishedRouteRecord(prepared, existing);
                return InstanceReadyResult.Ok;
            }

            if (current.State != RegisteredInstanceState.Starting)
                return InstanceReadyResult.Reject("INSTANCE_NOT_STARTING", "the instance is not Starting");

            _instances[prepared.PluginId.Value] = prepared;
            if (material is not null)
                _materials[prepared.PluginId.Value] = material;
            if (_materials.TryGetValue(prepared.PluginId.Value, out var published))
                _published[prepared.PluginId.Value] = new PublishedRouteRecord(prepared, published);
            return InstanceReadyResult.Ok;
        }
    }

    /// <summary>
    /// Promotes an instance to Ready. The authoritative snapshot is the only input that can set
    /// ServiceReady/RoutesPublished; a mismatched version/generation/package/process is rejected.
    /// </summary>
    public InstanceReadyResult MarkReady(PluginId pluginId, PluginInstanceBinding binding, PluginStateSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_sync)
        {
            if (!_instances.TryGetValue(pluginId.Value, out var record))
                return InstanceReadyResult.Reject("INSTANCE_NOT_RUNNING", "no registered instance");

            if (!string.Equals(record.Binding.Version, binding.Version, StringComparison.Ordinal)
                || record.Binding.AlcId != binding.AlcId
                || record.Binding.Generation != binding.Generation)
            {
                return InstanceReadyResult.Reject("INSTANCE_STALE", "the registry record belongs to another instance");
            }

            if (!string.Equals(snapshot.PluginId, pluginId.Value, StringComparison.Ordinal))
                return InstanceReadyResult.Reject("GENERATION_MISMATCH", "the snapshot belongs to another plugin");

            if (!string.Equals(snapshot.CommittedActiveVersion, binding.Version, StringComparison.Ordinal))
                return InstanceReadyResult.Reject("GENERATION_MISMATCH", "committedActiveVersion does not match the instance version");

            if (snapshot.Generation != record.CommitGeneration)
                return InstanceReadyResult.Reject("GENERATION_MISMATCH", "snapshot generation does not match commitGeneration");

            if (!string.Equals(snapshot.CommittedPackageHash, record.PackageHash, StringComparison.Ordinal))
                return InstanceReadyResult.Reject("PACKAGE_MISMATCH", "snapshot package hash does not match the loaded package");

            if (snapshot.Disabled)
                return InstanceReadyResult.Reject("PLUGIN_DISABLED", "the plugin is disabled");

            if (snapshot.Transaction.State is not (TransactionState.Committed or TransactionState.RolledBack))
                return InstanceReadyResult.Reject("RECOVERY_PENDING", "the transaction is not committed");

            if (!snapshot.Transaction.ServiceReady)
                return InstanceReadyResult.Reject("SERVICE_NOT_READY", "serviceReady is false");

            if (snapshot.Transaction.RoutePublication != RoutePublication.Published)
                return InstanceReadyResult.Reject("ROUTE_NOT_PUBLISHED", "routePublication is not Published");

            if (snapshot.Transaction.StartPhase == StartPhase.AwaitingSession)
                return InstanceReadyResult.Reject("AWAITING_SESSION", "the instance is waiting for a session");

            _instances[pluginId.Value] = record with
            {
                State = RegisteredInstanceState.Ready,
                ServiceReady = true,
                RoutesPublished = true,
                CommitRevision = snapshot.Revision,
                TransactionId = snapshot.Transaction.Id,
                SnapshotHash = snapshot.SnapshotHash,
                ManifestHash = snapshot.CommittedManifestHash ?? record.ManifestHash,
            };
            if (_materials.TryGetValue(pluginId.Value, out var readyMaterial))
                _published[pluginId.Value] = new PublishedRouteRecord(_instances[pluginId.Value], readyMaterial);
            return InstanceReadyResult.Ok;
        }
    }

    /// <summary>Marks the instance Ready only when the snapshot's revision is at or above <paramref name="minimumRevision"/>.</summary>
    public InstanceReadyResult MarkReady(PluginId pluginId, PluginInstanceBinding binding, PluginStateSnapshot snapshot, long minimumRevision)
    {
        if (snapshot.Revision < minimumRevision)
            return InstanceReadyResult.Reject("AUTHORITY_STALE", "the snapshot revision is older than the verified minimum");
        return MarkReady(pluginId, binding, snapshot);
    }

    public void MarkStopping(PluginId pluginId, long alcId)
    {
        lock (_sync)
        {
            if (!_instances.TryGetValue(pluginId.Value, out var record) || record.AlcId != alcId)
                return;
            _published.Remove(pluginId.Value);
            _instances[pluginId.Value] = record with { State = RegisteredInstanceState.Stopping };
        }
    }

    /// <summary>
    /// Restores a Stopping record that never actually stopped (CanStop refusal, cancellation or a
    /// gate failure). Only the same instance can be restored; a record that has been removed or
    /// replaced is never resurrected, and the winning record is never deleted.
    /// </summary>
    public bool TryRestoreReady(PluginId pluginId, PluginInstanceBinding binding, string reason)
    {
        lock (_sync)
        {
            if (!_instances.TryGetValue(pluginId.Value, out var record))
                return false;

            if (record.AlcId != binding.AlcId
                || record.CommitGeneration != binding.Generation
                || !string.Equals(record.Version, binding.Version, StringComparison.Ordinal))
            {
                return false;
            }

            if (record.State is RegisteredInstanceState.Ready)
                return true;

            if (record.State != RegisteredInstanceState.Stopping)
                return false;

            if (!record.ServiceReady || !record.RoutesPublished)
                return false;

            _instances[pluginId.Value] = record with
            {
                State = RegisteredInstanceState.Ready,
                FaultReason = reason,
            };
            if (_materials.TryGetValue(pluginId.Value, out var restoredMaterial))
                _published[pluginId.Value] = new PublishedRouteRecord(_instances[pluginId.Value], restoredMaterial);
            return true;
        }
    }

    public void MarkFaulted(PluginId pluginId, long alcId, string reasonCode)
    {
        lock (_sync)
        {
            if (!_instances.TryGetValue(pluginId.Value, out var record) || record.AlcId != alcId)
                return;
            _instances[pluginId.Value] = record with
            {
                State = RegisteredInstanceState.Faulted,
                ServiceReady = false,
                RoutesPublished = false,
            };
            _published.Remove(pluginId.Value);
        }
    }

    public void Remove(PluginId pluginId, long alcId)
    {
        lock (_sync)
        {
            if (_instances.TryGetValue(pluginId.Value, out var record) && record.AlcId == alcId)
            {
                _instances.Remove(pluginId.Value);
                _materials.Remove(pluginId.Value);
                _published.Remove(pluginId.Value);
            }
        }
    }

    /// <summary>Holds the verified material of the current instance for gate/security re-checks.</summary>
    public void AttachMaterial(PluginId pluginId, VerifiedLoadMaterial material)
    {
        lock (_sync)
            _materials[pluginId.Value] = material;
    }

    public VerifiedLoadMaterial? TryGetMaterial(PluginId pluginId)
    {
        lock (_sync)
            return _materials.TryGetValue(pluginId.Value, out var material) ? material : null;
    }

    public bool TryGet(PluginId pluginId, out PluginInstanceRecord? record)
    {
        lock (_sync)
            return _instances.TryGetValue(pluginId.Value, out record);
    }
}

public enum RouteEligibility
{
    Allowed,
    PluginNotInstalled,
    PluginDisabled,
    ServiceNotReady,
    AwaitingSession,
    InstanceNotRunning,
    InstanceStarting,
    RouteNotPublished,
    GateClosed,
    GenerationMismatch,
    RecoveryPending,
    RouteUnknown,
    DeniedByPolicy,
    DeniedByPermission,
    AuthorityUnproven,
}

/// <summary>
/// One route admission candidate. It carries everything the synchronous commit boundary needs:
/// the verified snapshot, the instance record, the session binding, the security decision and the
/// invalidation stamp.
/// </summary>
public sealed record RouteCandidate(
    PageKey Key,
    VerifiedRouteState State,
    PluginInstanceRecord Instance,
    SessionBinding Session,
    SecurityDecision Security,
    long AuthorizationVersion,
    string PolicyId,
    bool IsCrossPlugin = false,
    PluginInstanceBinding? SourceInstance = null,
    long PolicyRevision = 0);

public sealed record RouteDecision(
    RouteEligibility Eligibility,
    string? ReasonCode,
    string Detail,
    RouteCandidate? Candidate,
    VerifiedRouteState? State)
{
    public bool Allowed => Eligibility == RouteEligibility.Allowed && Candidate is not null;

    public static RouteDecision Reject(RouteEligibility eligibility, string reasonCode, string detail, VerifiedRouteState? state = null) =>
        new(eligibility, reasonCode, detail, null, state);

    public static RouteDecision Allow(RouteCandidate candidate) =>
        new(RouteEligibility.Allowed, null, string.Empty, candidate, candidate.State);
}

public sealed record RouteGateRequest(
    PageKey Key,
    bool IsCrossPlugin = false,
    PluginId? SourcePluginId = null,
    string? SourceVersion = null,
    string? CurrentCommittedVersion = null);
