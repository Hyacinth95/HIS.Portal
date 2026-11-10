namespace HIS.Portal.State;

/// <summary>
/// R1 read-only recovery planner (design §6.4.7). It validates index, namespace, dual fences,
/// active and journal, then returns a deterministic plan. It never repairs, downgrades or writes.
/// </summary>
internal static class RecoveryEngine
{
    public static RecoveryResult Plan(StateStore store, string pluginId, StateStoreOptions options)
    {
        var layout = store.Layout;
        layout.ValidatePathSecurity(pluginId);
        layout.ValidateSameVolume(pluginId);
        if (!Directory.Exists(layout.RootPath))
        {
            return new RecoveryResult(
                pluginId,
                RecoveryOutcome.NotBootstrapped,
                "STORE_NOT_BOOTSTRAPPED",
                "Store root does not exist.",
                Snapshot: null,
                FenceASequence: null,
                FenceBSequence: null,
                HighestFenceSlot: null,
                PlannedAction: "BOOTSTRAP_PLUGIN");
        }

        using var gate = GlobalCommitGate.Acquire(layout.RootPath, options.GateTimeout);
        using var storeLock = StoreLock.Acquire(layout.StoreLockPath, options.LockTimeout);
        return PlanCore(layout, pluginId);
    }

    private static RecoveryResult PlanCore(StateStoreLayout layout, string pluginId)
    {
        long? fenceASequence = null;
        long? fenceBSequence = null;
        string? highestSlot = null;

        var index = PluginIndexStore.TryRead(layout, out var indexError);
        if (indexError is not null)
        {
            return Fail(pluginId, indexError, "plugins.index.json is invalid.", fenceASequence, fenceBSequence, highestSlot);
        }

        if (index is null)
        {
            if (layout.HasAnyStoreEvidence())
            {
                return Fail(
                    pluginId,
                    StateReasonCodes.IndexMissingStoreEvidence,
                    "plugins.index.json is missing while the store contains evidence.",
                    fenceASequence,
                    fenceBSequence,
                    highestSlot);
            }

            return new RecoveryResult(
                pluginId,
                RecoveryOutcome.NotBootstrapped,
                "STORE_NOT_BOOTSTRAPPED",
                "Store has no index and no evidence.",
                Snapshot: null,
                FenceASequence: null,
                FenceBSequence: null,
                HighestFenceSlot: null,
                PlannedAction: "BOOTSTRAP_PLUGIN");
        }

        if (!index.Plugins.TryGetValue(pluginId, out var entry))
        {
            if (layout.HasPluginNamespaceEvidence(pluginId))
            {
                return Fail(
                    pluginId,
                    StateReasonCodes.NamespaceEvidenceWithoutIndex,
                    "Plugin namespace has evidence but the index has no entry; refusing to treat it as first install.",
                    fenceASequence,
                    fenceBSequence,
                    highestSlot);
            }

            return new RecoveryResult(
                pluginId,
                RecoveryOutcome.NotBootstrapped,
                "PLUGIN_NOT_IN_BOOTSTRAP_INDEX",
                "Plugin has no index entry and no namespace evidence.",
                Snapshot: null,
                FenceASequence: null,
                FenceBSequence: null,
                HighestFenceSlot: null,
                PlannedAction: "BOOTSTRAP_PLUGIN");
        }

        if (entry.State == PluginIndexEntryState.Tombstoned)
        {
            return new RecoveryResult(
                pluginId,
                RecoveryOutcome.Tombstoned,
                StateReasonCodes.PluginTombstoned,
                "Plugin is tombstoned; automatic reinstall is forbidden.",
                Snapshot: null,
                FenceASequence: null,
                FenceBSequence: null,
                HighestFenceSlot: null,
                PlannedAction: "ADMIN_CLEAR_TOMBSTONE");
        }

        var meta = StoreMetaStore.TryRead(layout, out var metaError);
        if (metaError is not null)
        {
            return Fail(pluginId, metaError, "store.meta.json is invalid.", fenceASequence, fenceBSequence, highestSlot);
        }

        if (meta is null)
        {
            return Fail(
                pluginId,
                StateReasonCodes.StoreMetaMissing,
                "store.meta.json is missing for an initialized plugin.",
                fenceASequence,
                fenceBSequence,
                highestSlot);
        }

        if (!layout.HasPluginNamespaceEvidence(pluginId))
        {
            return Fail(
                pluginId,
                StateReasonCodes.InitializedNamespaceMissing,
                "Plugin is registered but its namespace is missing; it must not be re-bootstrapped.",
                fenceASequence,
                fenceBSequence,
                highestSlot);
        }

        var fenceA = StoreReader.TryReadFence(layout, pluginId, "A", out var fenceAError);
        if (fenceA is null)
        {
            return Fail(
                pluginId,
                fenceAError ?? StateReasonCodes.FenceSlotMissing + ":A",
                "commit-fence-A.json is missing or invalid.",
                fenceASequence,
                fenceBSequence,
                highestSlot);
        }

        fenceASequence = fenceA.Sequence;
        var fenceB = StoreReader.TryReadFence(layout, pluginId, "B", out var fenceBError);
        if (fenceB is null)
        {
            return Fail(
                pluginId,
                fenceBError ?? StateReasonCodes.FenceSlotMissing + ":B",
                "commit-fence-B.json is missing or invalid.",
                fenceASequence,
                fenceBSequence,
                highestSlot);
        }

        fenceBSequence = fenceB.Sequence;
        if (Math.Abs(fenceA.Sequence - fenceB.Sequence) != 1)
        {
            return Fail(
                pluginId,
                StateReasonCodes.FenceNotAdjacent,
                $"Fence sequences {fenceA.Sequence}/{fenceB.Sequence} are not adjacent.",
                fenceASequence,
                fenceBSequence,
                highestSlot);
        }

        var highest = fenceA.Sequence > fenceB.Sequence ? fenceA : fenceB;
        highestSlot = ReferenceEquals(highest, fenceA) ? "A" : "B";

        var active = StoreReader.TryReadActive(layout, pluginId, out var activeError);
        IReadOnlyList<JournalRecord> journal;
        try
        {
            journal = JournalLog.ReadAll(layout.GetJournalPath(pluginId));
        }
        catch (StateFailClosedException ex)
        {
            return Fail(pluginId, ex.Code, ex.Message, fenceASequence, fenceBSequence, highestSlot);
        }

        if (active is null)
        {
            if (activeError is not null)
            {
                return Fail(pluginId, activeError, "active.json is invalid.", fenceASequence, fenceBSequence, highestSlot);
            }

            if (!StoreReader.IsBootstrapPair(fenceA, fenceB))
            {
                if (File.Exists(layout.GetActiveBackupPath(pluginId)))
                {
                    return Fail(
                        pluginId,
                        StateReasonCodes.BakOnlyNotRecoveryPoint,
                        "active.json is missing; active.json.bak is not a recovery point.",
                        fenceASequence,
                        fenceBSequence,
                        highestSlot);
                }

                return Fail(
                    pluginId,
                    StateReasonCodes.ActiveMissing,
                    "active.json is missing while fences are not the bootstrap baseline.",
                    fenceASequence,
                    fenceBSequence,
                    highestSlot);
            }

            if (File.Exists(layout.GetActiveBackupPath(pluginId)))
            {
                return Fail(
                    pluginId,
                    StateReasonCodes.BakOnlyNotRecoveryPoint,
                    "A bootstrap namespace must not carry active.json.bak without active.json.",
                    fenceASequence,
                    fenceBSequence,
                    highestSlot);
            }

            var journalClaim = journal.FirstOrDefault(record => record.ToGeneration > 0);
            if (journalClaim is not null)
            {
                return Fail(
                    pluginId,
                    StateReasonCodes.JournalIntentOnly,
                    $"Journal claims generation {journalClaim.ToGeneration} but no fence/active proves it.",
                    fenceASequence,
                    fenceBSequence,
                    highestSlot);
            }

            return new RecoveryResult(
                pluginId,
                RecoveryOutcome.InitializedEmpty,
                "INITIALIZED_EMPTY",
                "Both bootstrap fences are valid and adjacent; no committed snapshot exists.",
                Snapshot: null,
                FenceASequence: fenceASequence,
                FenceBSequence: fenceBSequence,
                HighestFenceSlot: highestSlot,
                PlannedAction: "NONE");
        }

        if (active.Generation < highest.Generation)
        {
            return Fail(
                pluginId,
                StateReasonCodes.FenceLeading,
                $"active generation {active.Generation} is behind fence generation {highest.Generation}; no fallback.",
                fenceASequence,
                fenceBSequence,
                highestSlot,
                active);
        }

        if (active.Generation > highest.Generation)
        {
            return Fail(
                pluginId,
                StateReasonCodes.ActiveAheadOfFence,
                $"active generation {active.Generation} is ahead of fence generation {highest.Generation}.",
                fenceASequence,
                fenceBSequence,
                highestSlot,
                active);
        }

        if (!StoreReader.Matches(active, highest))
        {
            return Fail(
                pluginId,
                StateReasonCodes.ActiveFenceMismatch,
                "active snapshot does not fully match the highest fence slot.",
                fenceASequence,
                fenceBSequence,
                highestSlot,
                active);
        }

        return Decide(active, fenceASequence, fenceBSequence, highestSlot);
    }

    private static RecoveryResult Decide(
        PluginStateSnapshot active,
        long? fenceASequence,
        long? fenceBSequence,
        string? highestSlot)
    {
        var route = active.Transaction.RoutePublication;
        var state = active.Transaction.State;

        if (active.Disabled)
        {
            return new RecoveryResult(
                active.PluginId,
                RecoveryOutcome.Disabled,
                "PLUGIN_DISABLED",
                "Plugin is disabled; routing stays closed.",
                active,
                fenceASequence,
                fenceBSequence,
                highestSlot,
                "NONE");
        }

        if (state == TransactionState.RollbackPending)
        {
            return new RecoveryResult(
                active.PluginId,
                RecoveryOutcome.RecoveryRequired,
                StateReasonCodes.RollbackPending,
                "RollbackPending must continue through T12 before an instance starts.",
                active,
                fenceASequence,
                fenceBSequence,
                highestSlot,
                "T12_CONTINUE_ROLLBACK");
        }

        if (state is TransactionState.Prepared or TransactionState.RunningTrial)
        {
            return new RecoveryResult(
                active.PluginId,
                RecoveryOutcome.RecoveryRequired,
                StateReasonCodes.TrialCandidateIsolationRequired,
                "Candidate is isolated; preTrialService must be restored by CAS before cold start.",
                active,
                fenceASequence,
                fenceBSequence,
                highestSlot,
                "ISOLATE_CANDIDATE_RESTORE_PRETRIAL");
        }

        if (route is RoutePublication.Publishing or RoutePublication.Prepared or RoutePublication.Failed)
        {
            return Fail(
                active.PluginId,
                StateReasonCodes.RoutePublicationFailed,
                $"routePublication={route} must fail closed (T10b), regardless of serviceReady.",
                fenceASequence,
                fenceBSequence,
                highestSlot,
                active);
        }

        if (active.Transaction.StartPhase == StartPhase.AwaitingSession)
        {
            return new RecoveryResult(
                active.PluginId,
                RecoveryOutcome.AwaitingSession,
                "AWAITING_SESSION",
                "Startup waits for a session; historical Published is retained and not downgraded.",
                active,
                fenceASequence,
                fenceBSequence,
                highestSlot,
                "LOGIN_THEN_T10A");
        }

        if (active.Transaction.ServiceReady)
        {
            if (route == RoutePublication.Published)
            {
                return new RecoveryResult(
                    active.PluginId,
                    RecoveryOutcome.Ready,
                    "READY",
                    "Committed/RolledBack snapshot is service-ready and published.",
                    active,
                    fenceASequence,
                    fenceBSequence,
                    highestSlot,
                    "COLD_START_INSTANCE_GATE");
            }

            return Fail(
                active.PluginId,
                StateReasonCodes.ServiceReadyWithoutPublication,
                $"serviceReady=true but routePublication={route?.ToString() ?? "<null>"}.",
                fenceASequence,
                fenceBSequence,
                highestSlot,
                active);
        }

        if (state == TransactionState.RolledBack)
        {
            return new RecoveryResult(
                active.PluginId,
                RecoveryOutcome.RecoveryRequired,
                StateReasonCodes.T12AReadyCasRequired,
                "RolledBack with serviceReady=false requires the T12a readiness CAS.",
                active,
                fenceASequence,
                fenceBSequence,
                highestSlot,
                "T12A_SERVICE_READY_CAS");
        }

        return new RecoveryResult(
            active.PluginId,
            RecoveryOutcome.RecoveryRequired,
            StateReasonCodes.T10AReadyCasRequired,
            "Committed with serviceReady=false requires the T10a readiness CAS.",
            active,
            fenceASequence,
            fenceBSequence,
            highestSlot,
            "T10A_SERVICE_READY_CAS");
    }

    private static RecoveryResult Fail(
        string pluginId,
        string reasonCode,
        string message,
        long? fenceASequence,
        long? fenceBSequence,
        string? highestSlot,
        PluginStateSnapshot? snapshot = null) =>
        new(
            pluginId,
            RecoveryOutcome.FailClosed,
            reasonCode,
            message,
            snapshot,
            fenceASequence,
            fenceBSequence,
            highestSlot,
            "MANUAL_RECOVERY");
}
