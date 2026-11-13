using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.SDK.Packaging.Updates;

/// <summary>
/// Stable reason codes for the S5 update orchestration. They are host-side diagnostics; no plugin
/// observes them and they are not a frozen wire format before FG-5.
/// </summary>
public static class UpdateReasonCodes
{
    public const string CandidateMissing = "CandidateMissing";
    public const string CandidateTooLarge = "CandidateTooLarge";
    public const string CandidateHashMismatch = "CandidateHashMismatch";
    public const string CandidateVerificationFailed = "CandidateVerificationFailed";
    public const string CandidateImportFailed = "CandidateImportFailed";
    public const string CandidateMaterialFailed = "CandidateMaterialFailed";
    public const string StateOwnershipReleaseFailed = "StateOwnershipReleaseFailed";
    public const string StateOwnershipReacquireFailed = "StateOwnershipReacquireFailed";
    public const string StateConflict = "StateConflict";
    public const string StateReadFailed = "StateReadFailed";
    public const string PreparedWriteFailed = "PreparedWriteFailed";
    public const string TrialContractMissing = "TrialContractMissing";
    public const string TrialStartFailed = "TrialStartFailed";
    public const string AuditRequired = "AuditRequired";
    public const string TrialUnhealthy = "TrialUnhealthy";
    public const string TrialReleaseFailed = "TrialReleaseFailed";
    public const string StopGateBusy = "StopGateBusy";
    public const string StopUnloadPending = "StopUnloadPending";
    public const string StopGateRefused = "StopGateRefused";
    public const string StopGateTimeout = "StopGateTimeout";
    public const string RevalidationFailed = "RevalidationFailed";
    public const string DependencyMissing = "DependencyMissing";
    public const string ReverseDependencyBroken = "ReverseDependencyBroken";
    public const string TenWriteFailed = "T10WriteFailed";
    public const string FormalStartFailed = "FormalStartFailed";
    public const string FormalStartTimeout = "FormalStartTimeout";
    public const string AwaitingSession = "AwaitingSession";
    public const string RoutePrepareFailed = "RoutePrepareFailed";
    public const string RoutePublishFailed = "RoutePublishFailed";
    public const string RollbackFailed = "RollbackFailed";
    public const string NoPreviousGood = "NoPreviousGood";
    public const string RecoveryConflict = "RecoveryConflict";
    public const string RecoveryDisabled = "RecoveryDisabled";
    public const string AlreadyRecovered = "AlreadyRecovered";
    public const string SessionRequired = "SessionRequired";
    public const string PolicyDenied = "PolicyDenied";
    public const string OwnershipUnproven = "OwnershipUnproven";
}

/// <summary>
/// The exact authoritative binding a formal-start material must match. The normal (published,
/// started, service-ready) load path never accepts this request; it exists only for T10/T12 and for
/// the historical-Published re-open after a restart. All fields are mandatory and matched exactly.
/// </summary>
public sealed record FormalStartExpectation
{
    public required PluginId PluginId { get; init; }

    public required string Version { get; init; }

    public required int Generation { get; init; }

    public required long Revision { get; init; }

    public required string SnapshotHash { get; init; }

    public required string TransactionId { get; init; }

    public required string PackageHash { get; init; }

    public required string ManifestHash { get; init; }

    /// <summary>Allowed transaction state names: Committed, RolledBack.</summary>
    public required IReadOnlyList<string> AllowedTransactionStates { get; init; }

    /// <summary>Allowed formal start phases: Starting, AwaitingSession, Started.</summary>
    public required IReadOnlyList<string> AllowedStartPhases { get; init; }

    /// <summary>When set, routePublication must equal this value.</summary>
    public string? RequiredRoutePublication { get; init; }

    /// <summary>When set, serviceReady must equal this value.</summary>
    public bool? RequiredServiceReady { get; init; }

    public bool RequiresSession { get; init; } = true;
}

/// <summary>Formal (non-Trial) start request. It never publishes routes by itself.</summary>
public sealed record FormalStartRequest
{
    public required FormalStartExpectation Expectation { get; init; }

    public required string Reason { get; init; }
}

public sealed record FormalStartResult(
    bool Started,
    bool AwaitingSession,
    string? ReasonCode,
    string Detail,
    string Version = "",
    int AlcId = 0,
    int Generation = 0,
    long Revision = 0,
    string PackageHash = "",
    bool AlreadyRunning = false,
    string TransactionId = "",
    long LocalGeneration = 0)
{
    public static FormalStartResult Ok(string version, int alcId, int generation, long revision, string packageHash, bool alreadyRunning = false, string transactionId = "", long localGeneration = 0) =>
        new(true, false, null, string.Empty, version, alcId, generation, revision, packageHash, alreadyRunning, transactionId, localGeneration);

    public static FormalStartResult AwaitSession(string detail) =>
        new(false, true, UpdateReasonCodes.AwaitingSession, detail);

    public static FormalStartResult Reject(string reasonCode, string detail) =>
        new(false, false, reasonCode, detail);
}

public sealed record FormalStopResult(bool Stopped, bool Pending, string? ReasonCode, string Detail)
{
    public static FormalStopResult Ok(bool pending) => new(true, pending, null, string.Empty);

    public static FormalStopResult Reject(string reasonCode, string detail) => new(false, false, reasonCode, detail);
}

/// <summary>
/// A neutral view of the authoritative service fields P5 needs. It is produced by the updater from
/// the just-committed snapshot; the instance gate validates it against the actual instance and then
/// performs only the in-memory swap.
/// </summary>
public sealed record PublishedServiceView(
    PluginId PluginId,
    string Version,
    int Generation,
    long Revision,
    string TransactionId,
    string PackageHash,
    string ManifestHash,
    string TransactionState,
    bool ServiceReady,
    string RoutePublication,
    string StartPhase,
    string SnapshotHash = "",
    long SessionEpoch = 0,
    long AuthorizationVersion = 0,
    long PolicyRevision = 0);

public sealed record PublicationRequest(PublishedServiceView View, string OperationId = "");

public sealed record PublicationResult(bool Published, string? ReasonCode, string Detail)
{
    public static PublicationResult Ok => new(true, null, string.Empty);

    public static PublicationResult Reject(string reasonCode, string detail) => new(false, reasonCode, detail);
}

public sealed record RoutePrepareResult(bool Prepared, string? ReasonCode, string Detail, int RouteCount)
{
    public static RoutePrepareResult Ok(int routeCount) => new(true, null, string.Empty, routeCount);

    public static RoutePrepareResult Reject(string reasonCode, string detail) => new(false, reasonCode, detail, 0);
}

/// <summary>Result of handing store read ownership back to the updater for an authoritative write.</summary>
public sealed record StoreOwnershipResult(bool Ok, string? ReasonCode, string Detail)
{
    public static StoreOwnershipResult Success => new(true, null, string.Empty);

    public static StoreOwnershipResult Reject(string reasonCode, string detail) => new(false, reasonCode, detail);
}

/// <summary>
/// The S5 stop/admission gate. A successful close leaves the target gate closed and the old instance
/// stopped/unloaded; a refusal reopens the old gate and keeps the old instance serving.
/// </summary>
public enum StopGateDisposition
{
    Stopped,
    OldInstanceReady,
    UnloadPending,
    Refused,
}

public sealed record StopGateView(bool Acquired, bool Busy, bool Refused, string? ReasonCode, string Detail)
{
    public StopGateDisposition Disposition { get; init; } = Acquired ? StopGateDisposition.Stopped : StopGateDisposition.Refused;

    public static StopGateView Ok => new(true, false, false, null, string.Empty) { Disposition = StopGateDisposition.Stopped };

    public static StopGateView BusyResult(string detail) =>
        new(false, true, false, UpdateReasonCodes.StopGateBusy, detail) { Disposition = StopGateDisposition.OldInstanceReady };

    public static StopGateView PendingResult(string detail) =>
        new(false, true, false, UpdateReasonCodes.StopUnloadPending, detail) { Disposition = StopGateDisposition.UnloadPending };

    public static StopGateView RefusedResult(string reasonCode, string detail) =>
        new(false, false, true, reasonCode, detail) { Disposition = StopGateDisposition.Refused };
}

public sealed record TrialStartRequest
{
    public required PluginId PluginId { get; init; }

    public required string Version { get; init; }

    public required string TransactionId { get; init; }

    public required VerifiedLoadMaterial Material { get; init; }

    public TimeSpan? InitializeTimeout { get; init; }

    public TimeSpan? HealthTimeout { get; init; }
}

public sealed record TrialStartResult(
    bool Started,
    bool Healthy,
    string? ReasonCode,
    string Detail,
    string TrialId = "",
    int AlcId = 0,
    bool CleanupPending = false)
{
    public static TrialStartResult Ok(string trialId, int alcId) => new(true, true, null, string.Empty, trialId, alcId);

    public static TrialStartResult Reject(string reasonCode, string detail, bool cleanupPending = false) =>
        new(false, false, reasonCode, detail, string.Empty, 0, cleanupPending);
}

public sealed record TrialReleaseResult(bool Released, bool Pending, string? ReasonCode, string Detail)
{
    public static TrialReleaseResult Ok(bool pending) => new(true, pending, null, string.Empty);

    public static TrialReleaseResult Reject(string reasonCode, string detail) => new(false, false, reasonCode, detail);
}

public sealed record PolicyCheckResult(bool Allowed, string? ReasonCode, string Detail)
{
    public static PolicyCheckResult Ok => new(true, null, string.Empty);

    public static PolicyCheckResult Deny(string reasonCode, string detail) => new(false, reasonCode, detail);
}

public sealed record SessionAvailability(bool Interactive, long Epoch, string? ReasonCode, string Detail)
{
    public static SessionAvailability Available(long epoch) => new(true, epoch, null, string.Empty);

    public static SessionAvailability Unavailable(string detail) => new(false, 0, UpdateReasonCodes.SessionRequired, detail);
}

/// <summary>
/// The narrow ports between the Updater and the real Host/Runtime. The Updater never references
/// Runtime, Host, Avalonia or a business assembly; the Host implements these ports with its real
/// session, lease, route-boundary, instance-registry and ownership services.
/// </summary>
public interface IStoreOwnershipPort
{
    /// <summary>
    /// Invalidates verified route candidates and releases the store-wide shared read ownership so
    /// the updater can take the State-layer exclusive writer handle. Existing pages are not force
    /// closed; every new admission is denied until ownership is proven again.
    /// </summary>
    ValueTask<StoreOwnershipResult> ReleaseForWriteAsync(string reason, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reacquires shared read ownership, re-reads the authoritative snapshot and revalidates the
    /// current instance/policy before any new gate may open.
    /// </summary>
    ValueTask<StoreOwnershipResult> ReacquireAsync(CancellationToken cancellationToken = default);
}

public interface IPluginStopGate
{
    /// <summary>
    /// Acquires the one S4 <c>PluginOperationLease</c> for the complete update/recovery operation,
    /// including first install, staging, Trial, commit, recovery and cleanup. Busy is a refusal; it is
    /// never bypassed by a different string token.
    /// </summary>
    ValueTask<OperationLeaseView> BeginOperationAsync(PluginId pluginId, string operationId, CancellationToken cancellationToken = default);

    ValueTask EndOperationAsync(PluginId pluginId, string operationId, CancellationToken cancellationToken = default);

    /// <summary>Closes the gate, drains navigation admissions and stops/unloads the old instance.</summary>
    ValueTask<StopGateView> CloseAndStopAsync(PluginId pluginId, string operationId, CancellationToken cancellationToken = default);

    /// <summary>Reopens the old gate after an aborted activation. It never reopens a gate closed by an independent session/policy invalidation.</summary>
    ValueTask AbortAsync(PluginId pluginId, string operationId, string reason, CancellationToken cancellationToken = default);
}

public sealed record OperationLeaseView(bool Acquired, bool Busy, string? ReasonCode, string Detail)
{
    public static OperationLeaseView Ok => new(true, false, null, string.Empty);

    public static OperationLeaseView BusyResult(string detail) =>
        new(false, true, UpdateReasonCodes.StopGateBusy, detail);

    public static OperationLeaseView Refused(string reasonCode, string detail) =>
        new(false, false, reasonCode, detail);
}

public interface IPluginTrialHost
{
    ValueTask<TrialStartResult> StartTrialAsync(TrialStartRequest request, CancellationToken cancellationToken = default);

    ValueTask<PluginHealthResult> CheckHealthAsync(string trialId, CancellationToken cancellationToken = default);

    ValueTask<TrialReleaseResult> ReleaseTrialAsync(string trialId, CancellationToken cancellationToken = default);
}

public interface IFormalPluginStartHost
{
    ValueTask<FormalStartResult> StartFormalAsync(FormalStartRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops only the exact formal instance the caller owns. A missing/mismatched ALC, version,
    /// generation or package hash is refused; the current winner is never stopped by plugin id alone.
    /// </summary>
    ValueTask<FormalStopResult> StopFormalAsync(
        PluginId pluginId,
        string operationId,
        string reason,
        int? expectedAlcId = null,
        string? expectedVersion = null,
        int? expectedGeneration = null,
        string? expectedPackageHash = null,
        CancellationToken cancellationToken = default);
}

public interface IRoutePublicationHost
{
    /// <summary>P3: builds/validates route descriptors outside every lock; nothing becomes visible.</summary>
    ValueTask<RoutePrepareResult> PrepareAsync(PublishedServiceView view, CancellationToken cancellationToken = default);

    /// <summary>P5: one in-memory instance-gate swap. No I/O, no plugin call, no allocation-heavy work.</summary>
    ValueTask<PublicationResult> PublishAsync(PublicationRequest request, CancellationToken cancellationToken = default);
}

public interface IUpdatePolicyGate
{
    ValueTask<PolicyCheckResult> CheckInstallationAsync(PluginId pluginId, string version, string signerKeyId, CancellationToken cancellationToken = default);

    ValueTask<PolicyCheckResult> CheckServiceAsync(PluginId pluginId, string version, CancellationToken cancellationToken = default);
}

public interface IUpdateSessionState
{
    /// <summary>True only for a current interactive (authenticated, unlocked) session.</summary>
    bool IsInteractive { get; }

    long Epoch { get; }

    long AuthorizationVersion { get; }

    long PolicyRevision { get; }

    SessionAvailability Current();
}

/// <summary>The single host composition surface consumed by the Updater.</summary>
public interface IPluginUpdateHost
{
    IStoreOwnershipPort Ownership { get; }

    IPluginStopGate StopGate { get; }

    IPluginTrialHost Trials { get; }

    IFormalPluginStartHost Formal { get; }

    IRoutePublicationHost Publication { get; }

    IUpdatePolicyGate Policy { get; }

    IUpdateSessionState Sessions { get; }

    /// <summary>
    /// Called after the AwaitingSession CAS is durably committed and before the operation lease is
    /// released. The Host may trigger one idempotent recovery dispatch using the current session.
    /// </summary>
    ValueTask OnAwaitingSessionPersistedAsync(PluginId pluginId, string transactionId, CancellationToken cancellationToken = default);
}
