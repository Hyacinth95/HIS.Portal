using HIS.Portal.SDK.Routing;

namespace HIS.Portal.State;

public enum PluginVersionState
{
    Active,
    Retained,
    Failed,
    Quarantined,
}

public enum TransactionState
{
    Committed,
    RolledBack,
    RollbackPending,
    Prepared,
    RunningTrial,
}

public enum StartPhase
{
    Starting,
    AwaitingSession,
    Started,
}

public enum RoutePublication
{
    None,
    Publishing,
    Prepared,
    Published,
    Failed,
}

public sealed record PluginVersionInfo(
    PluginVersionState State,
    string PackageHash,
    string? VerifiedKeyId = null);

public sealed record PreTrialServiceInfo(
    int SourceGeneration,
    string SourceVersion,
    string SourcePackageHash,
    string SourceManifestHash,
    string SourceTransactionId,
    string SourceTransactionState,
    bool SourceServiceReady,
    string SourceRoutePublication,
    string SourceSnapshotHash,
    DateTime CapturedAt);

public sealed record PluginTransactionInfo(
    string Id,
    TransactionState State,
    bool ServiceReady,
    StartPhase? StartPhase,
    RoutePublication? RoutePublication,
    int FromGeneration,
    int ToGeneration,
    string? Reason);

public sealed record PluginTrustInfo(
    long TrustSequence,
    long RevocationSequence,
    DateTime? VerifiedAt);

/// <summary>
/// The sole authoritative per-plugin document (design §6.4.2). <see cref="SnapshotHash"/> is the
/// SHA-256 of the canonical JSON with that property removed; it is recomputed on every write and
/// on every read.
/// </summary>
public sealed record PluginStateSnapshot
{
    public int SchemaVersion { get; init; } = 1;

    public string PluginId { get; init; } = string.Empty;

    public int Generation { get; init; }

    public long Revision { get; init; }

    public string? CommittedActiveVersion { get; init; }

    public string? CommittedPackageHash { get; init; }

    public string? CommittedManifestHash { get; init; }

    public string? PreviousGoodVersion { get; init; }

    public string? CandidateVersion { get; init; }

    public PreTrialServiceInfo? PreTrialService { get; init; }

    public bool Disabled { get; init; }

    public IReadOnlyDictionary<string, PluginVersionInfo> Versions { get; init; } =
        new Dictionary<string, PluginVersionInfo>(StringComparer.Ordinal);

    public PluginTransactionInfo Transaction { get; init; } =
        new("bootstrap", TransactionState.Committed, false, null, null, 0, 0, "bootstrap");

    public PluginTrustInfo Trust { get; init; } = new(0, 0, null);

    public DateTime UpdatedAt { get; init; } = DateTime.UnixEpoch;

    public string SnapshotHash { get; init; } = string.Empty;
}

public enum PluginIndexEntryState
{
    Initialized,
    Tombstoned,
}

public sealed record PluginIndexEntry(
    string PluginId,
    PluginIndexEntryState State,
    DateTime CreatedAt,
    string InitTxnId,
    DateTime? TombstonedAt = null);

/// <summary>Store-wide registry of initialized/tombstoned plugin namespaces (design §6.4.1).</summary>
public sealed record PluginIndex
{
    public int SchemaVersion { get; init; } = 1;

    public long Sequence { get; init; }

    public IReadOnlyDictionary<string, PluginIndexEntry> Plugins { get; init; } =
        new Dictionary<string, PluginIndexEntry>(StringComparer.Ordinal);

    public string IndexHash { get; init; } = string.Empty;
}

/// <summary>Durable commit high-water mark slot (design §6.4.2/§6.4.4).</summary>
public sealed record CommitFenceRecord
{
    public int SchemaVersion { get; init; } = 1;

    public string PluginId { get; init; } = string.Empty;

    public long Sequence { get; init; }

    public int Generation { get; init; }

    public long Revision { get; init; }

    public string TxnId { get; init; } = string.Empty;

    public string? PackageHash { get; init; }

    public string? SnapshotHash { get; init; }

    public DateTime CreatedAt { get; init; } = DateTime.UnixEpoch;

    public string RecordHash { get; init; } = string.Empty;
}

public sealed record StoreMeta
{
    public int SchemaVersion { get; init; } = 1;

    public string StoreId { get; init; } = string.Empty;

    public DateTime LastSeenUtc { get; init; } = DateTime.UnixEpoch;

    public long LastAcceptedTrustSequence { get; init; }

    public long LastAcceptedRevocationSequence { get; init; }

    public string MetaHash { get; init; } = string.Empty;
}

public sealed record JournalRecord
{
    public long Seq { get; init; }

    public string TxnId { get; init; } = string.Empty;

    public string Event { get; init; } = string.Empty;

    public int FromGeneration { get; init; }

    public int ToGeneration { get; init; }

    public string? CandidateVersion { get; init; }

    public string? CandidateHash { get; init; }

    public DateTime At { get; init; } = DateTime.UnixEpoch;

    public string? PrevHash { get; init; }

    public string RecordHash { get; init; } = string.Empty;
}

/// <summary>
/// Expected-value wrapper: <see cref="Any"/> is the only wildcard. <see cref="MustBeNull"/> is an
/// explicit expectation that the current value is null (design §6.4.4: null is not a wildcard).
/// </summary>
public readonly record struct ExpectedValue<T>
{
    public ExpectedValue(bool specified, T value)
    {
        Specified = specified;
        Value = value;
    }

    public bool Specified { get; }

    public T Value { get; }

    public static ExpectedValue<T> Any => new(false, default!);

    public static ExpectedValue<T> MustBeNull => new(true, default!);

    public static ExpectedValue<T> EqualTo(T value) => new(true, value);
}

public sealed record StateCasRequest
{
    public required string PluginId { get; init; }

    public required int ExpectedGeneration { get; init; }

    public required long ExpectedRevision { get; init; }

    public required string ExpectedTxnId { get; init; }

    public required ExpectedValue<string?> ExpectedCommittedVersion { get; init; }

    public required ExpectedValue<string?> ExpectedPackageHash { get; init; }

    public required ExpectedValue<string?> ExpectedStartPhase { get; init; }

    public required ExpectedValue<string?> ExpectedRoutePublication { get; init; }

    public required PluginStateSnapshot Next { get; init; }

    /// <summary>Journal event for the post-replace record; must be one of the design's events.</summary>
    public string JournalEvent { get; init; } = JournalEvents.Committed;
}

public static class JournalEvents
{
    public const string Intent = "intent";
    public const string TrialStarted = "trial-started";
    public const string TrialPassed = "trial-passed";
    public const string TrialFailed = "trial-failed";
    public const string Committed = "committed";
    public const string ServiceReady = "service-ready";
    public const string RollbackStarted = "rollback-started";
    public const string RolledBack = "rolled-back";
    public const string RecoveryCompleted = "recovery-completed";
    public const string Quarantined = "quarantined";
    public const string Disabled = "disabled";

    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        Intent,
        TrialStarted,
        TrialPassed,
        TrialFailed,
        Committed,
        ServiceReady,
        RollbackStarted,
        RolledBack,
        RecoveryCompleted,
        Quarantined,
        Disabled,
    };

    public static bool IsAllowed(string value) => Allowed.Contains(value);
}

public enum BootstrapStatus
{
    Created,
    AlreadyInitialized,
}

public sealed record BootstrapResult(
    string PluginId,
    BootstrapStatus Status,
    long IndexSequence,
    string InitTxnId);

public sealed record AuthoritativeRead(
    string PluginId,
    PluginStateSnapshot Current,
    bool IsInitializedEmpty,
    CommitFenceRecord FenceA,
    CommitFenceRecord FenceB,
    CommitFenceRecord HighestFence,
    string HighestSlot)
{
    public string OtherSlot => HighestSlot == "A" ? "B" : "A";

    public CommitFenceRecord OtherFence => HighestSlot == "A" ? FenceB : FenceA;
}

public sealed record StateCommitResult(
    PluginStateSnapshot Previous,
    PluginStateSnapshot Next,
    long JournalSequence,
    string FenceSlot,
    long FenceSequence);

public enum RecoveryOutcome
{
    NotBootstrapped,
    InitializedEmpty,
    Ready,
    AwaitingSession,
    RecoveryRequired,
    Disabled,
    Tombstoned,
    FailClosed,
}

/// <summary>Read-only recovery plan result. <see cref="StoreMutated"/> is always false in S2.</summary>
public sealed record RecoveryResult(
    string PluginId,
    RecoveryOutcome Outcome,
    string ReasonCode,
    string Message,
    PluginStateSnapshot? Snapshot,
    long? FenceASequence,
    long? FenceBSequence,
    string? HighestFenceSlot,
    string? PlannedAction,
    bool StoreMutated = false)
{
    public bool IsAuthoritative => Snapshot is not null;

    public bool IsFailClosed => Outcome == RecoveryOutcome.FailClosed;
}
