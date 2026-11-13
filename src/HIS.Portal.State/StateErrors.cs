namespace HIS.Portal.State;

/// <summary>Base type for deterministic State failures. <see cref="Code"/> is a stable token.</summary>
public class StateException : Exception
{
    public StateException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>The caller's CAS expectations do not match the authority; nothing was written.</summary>
public sealed class StateConflictException : StateException
{
    public StateConflictException(string code, string message)
        : base(code, message)
    {
    }
}

/// <summary>The single-writer lock or the in-process commit gate was busy; nothing was written.</summary>
public sealed class StateBusyException : StateException
{
    public StateBusyException(string message)
        : base("STATE_BUSY", message)
    {
    }
}

/// <summary>
/// Evidence cannot prove a committed recovery point. No file is repaired, rewritten or downgraded.
/// </summary>
public sealed class StateFailClosedException : StateException
{
    public StateFailClosedException(string code, string message)
        : base(code, message)
    {
    }
}

/// <summary>A caller-supplied value or a store document is structurally invalid.</summary>
public class StateValidationException : StateException
{
    public StateValidationException(string code, string message)
        : base(code, message)
    {
    }
}

/// <summary>Malformed JSON/hash/schema in a store document.</summary>
public sealed class StateFormatException : StateValidationException
{
    public StateFormatException(string message)
        : base("STATE_FORMAT_INVALID", message)
    {
    }
}

/// <summary>
/// The authority (active + fence) was already replaced, but the post-replace journal append
/// failed. Callers must not treat this as "nothing committed"; <see cref="CommittedSnapshot"/> is
/// the known durable state and journal completion is still pending.
/// </summary>
public sealed class StateJournalAppendException : StateException
{
    public StateJournalAppendException(
        string pluginId,
        PluginStateSnapshot committedSnapshot,
        string fenceSlot,
        long fenceSequence,
        string journalPath,
        Exception inner)
        : base(
            "STATE_AUTHORITY_COMMITTED_JOURNAL_FAILED",
            $"Authority for '{pluginId}' is committed at generation {committedSnapshot.Generation}, " +
            $"revision {committedSnapshot.Revision}, but the journal append failed. " +
            "The active snapshot and commit-fence are durable; journal completion is incomplete.",
            inner)
    {
        PluginId = pluginId;
        CommittedSnapshot = committedSnapshot;
        FenceSlot = fenceSlot;
        FenceSequence = fenceSequence;
        JournalPath = journalPath;
    }

    public string PluginId { get; }

    public PluginStateSnapshot CommittedSnapshot { get; }

    public string FenceSlot { get; }

    public long FenceSequence { get; }

    public string JournalPath { get; }

    public bool AuthorityCommitted => true;

    public string KnownState => "ACTIVE_AND_FENCE_COMMITTED_JOURNAL_INCOMPLETE";
}

public static class StateReasonCodes
{
    public const string StoreRootNotDirectory = "STORE_ROOT_NOT_DIRECTORY";
    public const string StoreNotNtfs = "STORE_NOT_NTFS";
    public const string StoreNotSameVolume = "STORE_NOT_SAME_VOLUME";
    public const string StoreReparsePoint = "STORE_REPARSE_POINT";
    public const string StorePathInvalid = "STORE_PATH_INVALID";
    public const string PluginIdInvalid = "PLUGIN_ID_INVALID";
    public const string PluginIdCaseConflict = "PLUGIN_ID_CASE_CONFLICT";
    public const string PluginNotInitialized = "PLUGIN_NOT_INITIALIZED";
    public const string PluginTombstoned = "PLUGIN_TOMBSTONED";
    public const string IndexMissing = "INDEX_MISSING";
    public const string IndexMissingStoreEvidence = "INDEX_MISSING_STORE_EVIDENCE";
    public const string IndexCorrupt = "INDEX_CORRUPT";
    public const string IndexNamespaceMismatch = "INDEX_NAMESPACE_MISMATCH";
    public const string NamespaceEvidenceWithoutIndex = "NAMESPACE_EVIDENCE_WITHOUT_INDEX";
    public const string InitializedNamespaceMissing = "INITIALIZED_NAMESPACE_MISSING";
    public const string StoreMetaMissing = "STORE_META_MISSING";
    public const string StoreMetaCorrupt = "STORE_META_CORRUPT";
    public const string FenceSlotMissing = "FENCE_SLOT_MISSING";
    public const string FenceSlotInvalid = "FENCE_SLOT_INVALID";
    public const string FenceNotAdjacent = "FENCE_NOT_ADJACENT";
    public const string FenceLeading = "FENCE_LEADING";
    public const string ActiveAheadOfFence = "ACTIVE_AHEAD_OF_FENCE";
    public const string ActiveFenceMismatch = "ACTIVE_FENCE_MISMATCH";
    public const string ActiveMissing = "ACTIVE_MISSING";
    public const string ActiveInvalid = "ACTIVE_INVALID";
    public const string BakOnlyNotRecoveryPoint = "BAK_ONLY_NOT_RECOVERY_POINT";
    public const string JournalCorrupt = "JOURNAL_CORRUPT";
    public const string JournalIntentOnly = "JOURNAL_INTENT_ONLY";
    public const string RoutePublicationFailed = "ROUTE_PUBLICATION_FAILED";
    public const string ServiceReadyWithoutPublication = "SERVICE_READY_WITHOUT_PUBLICATION";
    public const string RollbackPending = "ROLLBACK_PENDING";
    public const string TrialCandidateIsolationRequired = "TRIAL_CANDIDATE_ISOLATION_REQUIRED";
    public const string T10AReadyCasRequired = "T10A_READY_CAS_REQUIRED";
    public const string T12AReadyCasRequired = "T12A_READY_CAS_REQUIRED";
    public const string CasGenerationMismatch = "CAS_GENERATION_MISMATCH";
    public const string CasRevisionMismatch = "CAS_REVISION_MISMATCH";
    public const string CasTxnMismatch = "CAS_TXN_MISMATCH";
    public const string DependencyPrecheckFailed = "DEPENDENCY_PRECHECK_FAILED";
    public const string RecoveryConflict = "RECOVERY_CONFLICT";
    public const string CasCommittedVersionMismatch = "CAS_COMMITTED_VERSION_MISMATCH";
    public const string CasPackageHashMismatch = "CAS_PACKAGE_HASH_MISMATCH";
    public const string CasStartPhaseMismatch = "CAS_START_PHASE_MISMATCH";
    public const string CasRoutePublicationMismatch = "CAS_ROUTE_PUBLICATION_MISMATCH";
    public const string CasExpectedValueUnspecified = "CAS_EXPECTED_VALUE_UNSPECIFIED";
    public const string GenerationInvariantViolated = "GENERATION_INVARIANT_VIOLATED";
    public const string RevisionInvariantViolated = "REVISION_INVARIANT_VIOLATED";
    public const string SnapshotInvalid = "SNAPSHOT_INVALID";
    public const string JournalEventInvalid = "JOURNAL_EVENT_INVALID";
    public const string IndexSequenceConflict = "INDEX_SEQUENCE_CONFLICT";
}
