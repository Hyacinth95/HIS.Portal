using HIS.Portal.SDK.Routing;

namespace HIS.Portal.State;

/// <summary>
/// Authoritative per-plugin state store. Every write is a CAS under <see cref="GlobalCommitGate"/>
/// and the cross-process <c>store.lock</c>; the recovery entry point is read-only and fail closed.
/// </summary>
public sealed class StateStore
{
    private readonly StateStoreOptions _options;

    public StateStore(string rootPath, StateStoreOptions? options = null)
    {
        Layout = new StateStoreLayout(rootPath);
        _options = options ?? new StateStoreOptions();
        Layout.ValidatePathSecurity();
        if (_options.RequireNtfs)
        {
            Layout.ValidateVolume();
        }
    }

    public StateStoreLayout Layout { get; }

    /// <summary>
    /// Obtains the provable shared read ownership used by the S4 host while plugin routes are open.
    /// The same handle excludes every authoritative writer; a store whose ownership cannot be
    /// acquired is not served. The caller must invalidate its verified candidates before disposing.
    /// </summary>
    public StoreCoordinationLease AcquireSharedOwnership(TimeSpan timeout)
    {
        if (_options.RequireNtfs)
        {
            Layout.ValidateVolume();
        }

        Layout.ValidatePathSecurity();
        return StoreCoordinationLease.Acquire(Layout.RootPath, StoreCoordinationMode.SharedReader, timeout);
    }

    /// <summary>
    /// Every authoritative write must hold the State-layer cross-process coordination handle in
    /// exclusive mode for its complete S2 transaction. There is no opt-out: a writer that cannot
    /// take it is Busy, never a writer that silently commits under only local locks.
    /// </summary>
    private StoreCoordinationLease AcquireWriterCoordination() =>
        StoreCoordinationLease.Acquire(
            Layout.RootPath,
            StoreCoordinationMode.ExclusiveWriter,
            _options.CoordinationTimeout);

    public BootstrapResult BootstrapPlugin(PluginId pluginId)
    {
        var id = StateStoreLayout.ValidatePluginId(pluginId.Value);
        if (_options.RequireNtfs)
        {
            Layout.ValidateVolume();
        }

        Layout.EnsureRoot();
        Layout.ValidatePathSecurity();
        Layout.EnsureGlobalDirectories();
        Layout.ValidatePathSecurity(id);

        // Coordination is taken before the S2 gate/store.lock and held for the whole bootstrap.
        // A host holding shared read ownership makes this Busy instead of racing the read snapshot.
        using var coordination = AcquireWriterCoordination();
        using var lease = AcquireStoreLease();

        var index = PluginIndexStore.TryRead(Layout, out var indexError);
        if (indexError is not null)
        {
            throw new StateFailClosedException(
                indexError,
                $"plugins.index.json is invalid at '{Layout.PluginsIndexPath}'.");
        }

        if (index is null)
        {
            if (Layout.HasAnyStoreEvidence())
            {
                throw new StateFailClosedException(
                    StateReasonCodes.IndexMissingStoreEvidence,
                    "plugins.index.json is missing while the store already contains evidence; refusing to bootstrap.");
            }

            index = new PluginIndex
            {
                SchemaVersion = 1,
                Sequence = 0,
                Plugins = new Dictionary<string, PluginIndexEntry>(StringComparer.Ordinal),
            };
            PluginIndexStore.Write(Layout, index);
        }

        if (index.Plugins.TryGetValue(id, out var existing))
        {
            if (existing.State == PluginIndexEntryState.Tombstoned)
            {
                throw new StateFailClosedException(
                    StateReasonCodes.PluginTombstoned,
                    $"Plugin '{id}' is tombstoned; automatic bootstrap is forbidden.");
            }

            if (!Layout.HasPluginNamespaceEvidence(id))
            {
                throw new StateFailClosedException(
                    StateReasonCodes.InitializedNamespaceMissing,
                    $"Plugin '{id}' is registered but its namespace is missing; refusing to rebuild it.");
            }

            // An existing registration is never repaired here. If fences/active/meta are broken,
            // the same fail-closed result as recovery applies instead of reporting success.
            _ = ReadAuthoritativeCore(id);
            return new BootstrapResult(id, BootstrapStatus.AlreadyInitialized, index.Sequence, existing.InitTxnId);
        }

        Layout.EnsureNoCaseConflict(id);
        if (Layout.HasPluginNamespaceEvidence(id))
        {
            throw new StateFailClosedException(
                StateReasonCodes.NamespaceEvidenceWithoutIndex,
                $"Plugin '{id}' has namespace evidence but no index entry; refusing to bootstrap.");
        }

        var meta = EnsureStoreMeta();
        _ = meta;

        var now = _options.UtcNow();
        Layout.EnsurePluginDirectory(id);
        Layout.ValidatePathSecurity(id);
        Layout.ValidateSameVolume(id);

        // Interrupted bootstrap is deliberately not repaired: writing one slot is a fail-closed
        // state on the next read.
        WriteFence(
            id,
            "A",
            new CommitFenceRecord
            {
                SchemaVersion = 1,
                PluginId = id,
                Sequence = 0,
                Generation = 0,
                Revision = 0,
                TxnId = "bootstrap",
                PackageHash = null,
                SnapshotHash = null,
                CreatedAt = now,
            });

        WriteFence(
            id,
            "B",
            new CommitFenceRecord
            {
                SchemaVersion = 1,
                PluginId = id,
                Sequence = 1,
                Generation = 0,
                Revision = 0,
                TxnId = "bootstrap",
                PackageHash = null,
                SnapshotHash = null,
                CreatedAt = now,
            });

        var initTxnId = $"init-{id}-{index.Sequence + 1}";
        var entry = new PluginIndexEntry(
            id,
            PluginIndexEntryState.Initialized,
            now,
            initTxnId,
            TombstonedAt: null);
        var updated = PluginIndexStore.AddOrUpdate(index, entry);
        PluginIndexStore.Write(Layout, updated);
        DurableFile.FlushDirectory(Layout.PluginsRoot);

        return new BootstrapResult(id, BootstrapStatus.Created, updated.Sequence, initTxnId);
    }

    public StateCommitResult Commit(StateCasRequest request) => CommitCore(request, precheck: null);

    /// <summary>
    /// One atomic authoritative transaction with an in-lock, synchronous evidence check over every
    /// initialized plugin snapshot. The callback must be pure (no I/O, plugin, network or await); it
    /// can only compare precomputed evidence with the authoritative identities read under this lock.
    /// </summary>
    public StateCommitResult CommitWithPrecheck(
        StateCasRequest request,
        Func<PluginStateSnapshot, IReadOnlyDictionary<string, PluginStateSnapshot>, (bool Ok, string Detail)> precheck)
    {
        ArgumentNullException.ThrowIfNull(precheck);
        return CommitCore(request, precheck);
    }

    private StateCommitResult CommitCore(
        StateCasRequest request,
        Func<PluginStateSnapshot, IReadOnlyDictionary<string, PluginStateSnapshot>, (bool Ok, string Detail)>? precheck)
    {
        ArgumentNullException.ThrowIfNull(request);
        var id = StateStoreLayout.ValidatePluginId(request.PluginId);
        if (!JournalEvents.IsAllowed(request.JournalEvent))
        {
            throw new StateValidationException(
                StateReasonCodes.JournalEventInvalid,
                $"Journal event '{request.JournalEvent}' is not part of the design's event set.");
        }
        if (!Directory.Exists(Layout.RootPath))
        {
            throw new StateValidationException(
                StateReasonCodes.PluginNotInitialized,
                $"Store root '{Layout.RootPath}' does not exist.");
        }

        if (_options.RequireNtfs)
        {
            Layout.ValidateVolume();
        }

        Layout.ValidatePathSecurity(id);
        Layout.ValidateSameVolume(id);

        // Every authoritative commit takes the exclusive coordination handle for the complete
        // transaction (coordination -> gate -> store.lock -> CAS/write). No writer can proceed while
        // an S4 host holds shared read ownership, and no shared reader can acquire during a write.
        using var coordination = AcquireWriterCoordination();
        using var lease = AcquireStoreLease();
        Layout.ValidateSameVolume(id);
        Observe(CommitSteps.AfterLockAcquired, id, request.Next, string.Empty, 0);

        var read = ReadAuthoritativeCore(id);
        var current = read.Current;

        ValidatePreTrialTransition(current, request.Next);

        if (precheck is not null)
        {
            var snapshots = new Dictionary<string, PluginStateSnapshot>(StringComparer.Ordinal);
            var index = PluginIndexStore.TryRead(Layout, out var indexError);
            if (indexError is not null || index is null)
                throw new StateFailClosedException(indexError ?? StateReasonCodes.IndexMissingStoreEvidence, "the plugin index is unavailable during the dependency precheck");

            foreach (var entry in index.Plugins.Values.Where(item => item.State == PluginIndexEntryState.Initialized))
            {
                var other = ReadAuthoritativeCore(entry.PluginId);
                if (other.Current is not null)
                    snapshots[entry.PluginId] = other.Current;
            }

            snapshots[id] = current;
            var check = precheck(current, snapshots);
            if (!check.Ok)
                throw new StateConflictException(StateReasonCodes.DependencyPrecheckFailed, check.Detail);
        }

        CheckCas(request, current);

        var next = request.Next;
        if (!string.Equals(next.PluginId, id, StringComparison.Ordinal))
        {
            throw new StateValidationException(
                StateReasonCodes.SnapshotInvalid,
                $"Next snapshot pluginId '{next.PluginId}' does not match '{id}'.");
        }

        var pointerChanged = !string.Equals(
            current.CommittedActiveVersion,
            next.CommittedActiveVersion,
            StringComparison.Ordinal);
        var expectedGeneration = pointerChanged ? current.Generation + 1 : current.Generation;
        if (next.Generation != expectedGeneration)
        {
            throw new StateConflictException(
                StateReasonCodes.GenerationInvariantViolated,
                $"generation must be {expectedGeneration} (pointerChanged={pointerChanged}); got {next.Generation}.");
        }

        if (next.Revision != current.Revision + 1)
        {
            throw new StateConflictException(
                StateReasonCodes.RevisionInvariantViolated,
                $"revision must be {current.Revision + 1}; got {next.Revision}.");
        }

        StateSnapshotValidator.Validate(next, id, verifyHash: false);
        next = next with { SnapshotHash = CanonicalJson.ComputeSnapshotHash(next) };
        StateSnapshotValidator.Validate(next, id, verifyHash: true);

        // Preflight the existing journal before any fence/active write is attempted. The
        // authoritative read above already validates it; this explicit read keeps the contract
        // local and testable: a complete corrupt line aborts with zero authority changes.
        _ = JournalLog.ReadAll(Layout.GetJournalPath(id));

        var payload = CanonicalJson.WriteSnapshot(next, includeHash: true);
        DurableFile.WriteNew(Layout.GetActiveNextPath(id), payload);
        DurableFile.FlushDirectory(Layout.GetPluginDirectory(id));
        Observe(CommitSteps.AfterNextWritten, id, next, string.Empty, 0);

        var slot = read.HighestSlot == "A" ? "B" : "A";
        var sequence = read.HighestFence.Sequence + 1;
        var fence = new CommitFenceRecord
        {
            SchemaVersion = 1,
            PluginId = id,
            Sequence = sequence,
            Generation = next.Generation,
            Revision = next.Revision,
            TxnId = next.Transaction.Id,
            PackageHash = next.CommittedPackageHash,
            SnapshotHash = next.SnapshotHash,
            CreatedAt = _options.UtcNow(),
        };
        fence = fence with { RecordHash = CanonicalJson.ComputeFenceHash(fence) };
        DurableFile.WriteNew(Layout.GetFencePath(id, slot), CanonicalJson.WriteFence(fence, includeHash: true));
        DurableFile.FlushDirectory(Layout.GetPluginDirectory(id));
        Observe(CommitSteps.AfterFenceWritten, id, next, slot, sequence);

        Observe(CommitSteps.BeforeReplace, id, next, slot, sequence);

        var activePath = Layout.GetActivePath(id);
        if (File.Exists(activePath))
        {
            File.Replace(
                Layout.GetActiveNextPath(id),
                activePath,
                Layout.GetActiveBackupPath(id),
                ignoreMetadataErrors: false);
        }
        else
        {
            File.Move(Layout.GetActiveNextPath(id), activePath);
        }

        DurableFile.FlushDirectory(Layout.GetPluginDirectory(id));
        Observe(CommitSteps.AfterReplace, id, next, slot, sequence);

        Observe(CommitSteps.BeforeJournalAppend, id, next, slot, sequence);

        JournalAppendResult appended;
        try
        {
            appended = JournalLog.Append(
                Layout.GetJournalPath(id),
                next.Transaction.Id,
                request.JournalEvent,
                next.Transaction.FromGeneration,
                next.Transaction.ToGeneration,
                next.CommittedActiveVersion,
                next.CommittedPackageHash,
                _options.UtcNow());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StateException)
        {
            throw new StateJournalAppendException(
                id,
                next,
                slot,
                sequence,
                Layout.GetJournalPath(id),
                ex);
        }

        Observe(CommitSteps.AfterJournalAppended, id, next, slot, fenceSequence: sequence);

        return new StateCommitResult(current, next, appended.Record.Seq, slot, sequence);
    }

    public AuthoritativeRead ReadAuthoritativeState(PluginId pluginId)
    {
        var id = StateStoreLayout.ValidatePluginId(pluginId.Value);
        Layout.ValidatePathSecurity(id);
        Layout.ValidateSameVolume(id);
        if (!Directory.Exists(Layout.RootPath))
        {
            throw new StateValidationException(
                StateReasonCodes.PluginNotInitialized,
                $"Store root '{Layout.RootPath}' does not exist.");
        }

        using var lease = AcquireStoreLease();
        return ReadAuthoritativeCore(id);
    }

    /// <summary>
    /// Authoritative route/read primitive. It performs the same index/fence/active/journal checks
    /// as <see cref="ReadAuthoritativeState"/> and never returns a snapshot when the store is
    /// tombstoned, fence-leading, missing/corrupt or otherwise fail closed.
    /// </summary>
    public PluginStateSnapshot? ReadActiveSnapshot(PluginId pluginId)
    {
        var read = ReadAuthoritativeState(pluginId);
        return read.IsInitializedEmpty ? null : read.Current;
    }

    /// <summary>Raw active.json reader for tests/diagnostics only; never use for admission.</summary>
    internal PluginStateSnapshot? ReadRawActiveForDiagnostics(PluginId pluginId)
    {
        var id = StateStoreLayout.ValidatePluginId(pluginId.Value);
        Layout.ValidatePathSecurity(id);
        var snapshot = StoreReader.TryReadActive(Layout, id, out var error);
        if (error is not null)
        {
            throw new StateFailClosedException(error, $"active.json for '{id}' is invalid.");
        }

        return snapshot;
    }

    /// <summary>Registry metadata for tests/diagnostics; not an admission snapshot.</summary>
    internal PluginIndex? ReadPluginIndexForDiagnostics()
    {
        Layout.ValidatePathSecurity();
        var index = PluginIndexStore.TryRead(Layout, out var error);
        if (error is not null)
        {
            throw new StateFailClosedException(error, "plugins.index.json is invalid.");
        }

        return index;
    }

    /// <summary>
    /// Lists the plugins the authoritative index registers as initialized. This is a metadata read
    /// for startup recovery; it is not an admission snapshot and never invents an id from a
    /// directory scan.
    /// </summary>
    public IReadOnlyList<string> ListInitializedPlugins()
    {
        Layout.ValidatePathSecurity();
        if (!Directory.Exists(Layout.RootPath))
            return Array.Empty<string>();

        using var lease = AcquireStoreLease();
        var index = PluginIndexStore.TryRead(Layout, out var error);
        if (error is not null)
            throw new StateFailClosedException(error, "plugins.index.json is invalid.");
        if (index is null)
            return Array.Empty<string>();

        return index.Plugins.Values
            .Where(entry => entry.State == PluginIndexEntryState.Initialized)
            .Select(entry => entry.PluginId)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>Reads the authoritative index metadata (null when the store has no index).</summary>
    public PluginIndex? ReadPluginIndex()
    {
        Layout.ValidatePathSecurity();
        if (!Directory.Exists(Layout.RootPath))
            return null;

        using var lease = AcquireStoreLease();
        var index = PluginIndexStore.TryRead(Layout, out var error);
        if (error is not null)
            throw new StateFailClosedException(error, "plugins.index.json is invalid.");
        return index;
    }

    /// <summary>
    /// Writes non-authoritative quarantine evidence under the plugin namespace. It never changes the
    /// authoritative pointer; the caller performs the CAS that marks the version/transaction before
    /// or after this evidence, and a failure here is reported rather than hidden.
    /// </summary>
    public string WriteQuarantineEvidence(
        PluginId pluginId,
        string transactionId,
        string version,
        string packageHash,
        string reasonCode,
        string detail)
    {
        var id = StateStoreLayout.ValidatePluginId(pluginId.Value);
        Layout.ValidatePathSecurity(id);
        Layout.ValidateSameVolume(id);
        var directory = Layout.GetQuarantineDirectory(id);
        Directory.CreateDirectory(directory);
        Layout.ValidatePathSecurity(id);

        var safeTxn = new string(transactionId.Where(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_').ToArray());
        if (safeTxn.Length == 0)
            safeTxn = "txn";
        var name = $"g-{DateTime.UtcNow:yyyyMMddHHmmssfff}-{safeTxn}.json";
        var target = Path.Combine(directory, name);
        var payload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1,
            ["pluginId"] = id,
            ["transactionId"] = transactionId,
            ["version"] = version,
            ["packageHash"] = packageHash,
            ["reasonCode"] = reasonCode,
            ["detail"] = detail,
            ["quarantinedAt"] = CanonicalJson.FormatTime(_options.UtcNow()),
        });
        DurableFile.WriteNew(target + ".next", payload);
        DurableFile.WriteTemporaryThenReplace(target + ".next", target, backupPath: null);
        DurableFile.FlushDirectory(directory);
        return target;
    }

    public PluginIndex TombstonePlugin(PluginId pluginId, long expectedIndexSequence)    {
        var id = StateStoreLayout.ValidatePluginId(pluginId.Value);
        Layout.ValidatePathSecurity(id);
        Layout.ValidateSameVolume(id);
        if (!Directory.Exists(Layout.RootPath))
        {
            throw new StateValidationException(
                StateReasonCodes.PluginNotInitialized,
                $"Store root '{Layout.RootPath}' does not exist.");
        }

        using var coordination = AcquireWriterCoordination();
        using var lease = AcquireStoreLease();
        var index = PluginIndexStore.ReadRequired(Layout);
        if (index.Sequence != expectedIndexSequence)
        {
            throw new StateConflictException(
                StateReasonCodes.IndexSequenceConflict,
                $"Index sequence expected {expectedIndexSequence}, current {index.Sequence}.");
        }

        if (!index.Plugins.TryGetValue(id, out var entry))
        {
            throw new StateConflictException(
                StateReasonCodes.PluginNotInitialized,
                $"Plugin '{id}' has no index entry.");
        }

        if (entry.State == PluginIndexEntryState.Tombstoned)
        {
            return index;
        }

        var tombstoned = new PluginIndexEntry(
            id,
            PluginIndexEntryState.Tombstoned,
            entry.CreatedAt,
            entry.InitTxnId,
            _options.UtcNow());
        var updated = PluginIndexStore.AddOrUpdate(index, tombstoned);
        PluginIndexStore.Write(Layout, updated);
        return updated;
    }

    public RecoveryResult Recover(PluginId pluginId) =>
        RecoveryEngine.Plan(this, StateStoreLayout.ValidatePluginId(pluginId.Value), _options);

    private StoreMeta EnsureStoreMeta()
    {
        var meta = StoreMetaStore.TryRead(Layout, out var error);
        if (error is not null)
        {
            throw new StateFailClosedException(error, "store.meta.json is invalid.");
        }

        if (meta is null)
        {
            meta = StoreMetaStore.Create(_options.UtcNow());
            StoreMetaStore.Write(Layout, meta);
        }

        return meta;
    }

    private AuthoritativeRead ReadAuthoritativeCore(string id)
    {
        var index = PluginIndexStore.TryRead(Layout, out var indexError);
        if (indexError is not null)
        {
            throw new StateFailClosedException(indexError, "plugins.index.json is invalid.");
        }

        if (index is null)
        {
            throw new StateValidationException(
                StateReasonCodes.PluginNotInitialized,
                $"Plugin '{id}' is not initialized (no plugins.index.json).");
        }

        if (!index.Plugins.TryGetValue(id, out var entry))
        {
            throw new StateValidationException(
                StateReasonCodes.PluginNotInitialized,
                $"Plugin '{id}' has no index entry.");
        }

        if (entry.State == PluginIndexEntryState.Tombstoned)
        {
            throw new StateFailClosedException(
                StateReasonCodes.PluginTombstoned,
                $"Plugin '{id}' is tombstoned.");
        }

        var meta = StoreMetaStore.TryRead(Layout, out var metaError);
        if (metaError is not null)
        {
            throw new StateFailClosedException(metaError, "store.meta.json is invalid.");
        }

        if (meta is null)
        {
            throw new StateFailClosedException(
                StateReasonCodes.StoreMetaMissing,
                "store.meta.json is missing for an initialized plugin.");
        }

        if (!Layout.HasPluginNamespaceEvidence(id))
        {
            throw new StateFailClosedException(
                StateReasonCodes.InitializedNamespaceMissing,
                $"Plugin '{id}' is registered but its namespace is missing.");
        }

        var fenceA = StoreReader.TryReadFence(Layout, id, "A", out var fenceAError);
        if (fenceA is null)
        {
            throw new StateFailClosedException(
                fenceAError ?? StateReasonCodes.FenceSlotMissing + ":A",
                $"commit-fence-A.json for '{id}' is missing or invalid.");
        }

        var fenceB = StoreReader.TryReadFence(Layout, id, "B", out var fenceBError);
        if (fenceB is null)
        {
            throw new StateFailClosedException(
                fenceBError ?? StateReasonCodes.FenceSlotMissing + ":B",
                $"commit-fence-B.json for '{id}' is missing or invalid.");
        }

        if (Math.Abs(fenceA.Sequence - fenceB.Sequence) != 1)
        {
            throw new StateFailClosedException(
                StateReasonCodes.FenceNotAdjacent,
                $"Fence sequences {fenceA.Sequence}/{fenceB.Sequence} are not adjacent.");
        }

        var highest = fenceA.Sequence > fenceB.Sequence ? fenceA : fenceB;
        var highestSlot = ReferenceEquals(highest, fenceA) ? "A" : "B";

        var active = StoreReader.TryReadActive(Layout, id, out var activeError);
        if (active is null)
        {
            if (activeError is not null)
            {
                throw new StateFailClosedException(activeError, $"active.json for '{id}' is invalid.");
            }

            if (!StoreReader.IsBootstrapPair(fenceA, fenceB))
            {
                throw new StateFailClosedException(
                    StateReasonCodes.ActiveMissing,
                    $"active.json is missing but fences are not the bootstrap baseline for '{id}'.");
            }

            var current = StoreReader.CreateBootstrapCurrent(Layout, id);
            var bootstrapJournal = JournalLog.ReadAll(Layout.GetJournalPath(id));
            var journalClaim = bootstrapJournal.FirstOrDefault(record => record.ToGeneration > 0);
            if (journalClaim is not null)
            {
                throw new StateFailClosedException(
                    StateReasonCodes.JournalIntentOnly,
                    $"Journal claims generation {journalClaim.ToGeneration} but the bootstrap fences/active do not prove it.");
            }

            return new AuthoritativeRead(id, current, IsInitializedEmpty: true, fenceA, fenceB, highest, highestSlot);
        }

        if (active.Generation < highest.Generation)
        {
            throw new StateFailClosedException(
                StateReasonCodes.FenceLeading,
                $"active generation {active.Generation} is behind fence generation {highest.Generation}.");
        }

        if (active.Generation > highest.Generation)
        {
            throw new StateFailClosedException(
                StateReasonCodes.ActiveAheadOfFence,
                $"active generation {active.Generation} is ahead of fence generation {highest.Generation}.");
        }

        if (!StoreReader.Matches(active, highest))
        {
            throw new StateFailClosedException(
                StateReasonCodes.ActiveFenceMismatch,
                "active snapshot does not fully match the highest commit-fence slot.");
        }

        // Authority reads and recovery use the same complete-line journal semantics. A trailing
        // half-line is ignored; any complete corrupt line fails the read closed.
        _ = JournalLog.ReadAll(Layout.GetJournalPath(id));

        return new AuthoritativeRead(id, active, IsInitializedEmpty: false, fenceA, fenceB, highest, highestSlot);
    }

    private void WriteFence(string id, string slot, CommitFenceRecord fence)
    {
        var withHash = fence with { RecordHash = CanonicalJson.ComputeFenceHash(fence) };
        DurableFile.WriteNew(Layout.GetFencePath(id, slot), CanonicalJson.WriteFence(withHash, includeHash: true));
        DurableFile.FlushDirectory(Layout.GetPluginDirectory(id));
    }

    /// <summary>
    /// The preTrialService marker is a historical-source proof, not a free-form status. Its creation
    /// must exactly equal the old authoritative snapshot under the same short commit lock, and once
    /// written it cannot be altered by a later transition (only cleared after a committed/rolled-back
    /// transition). This prevents format-valid but forged/mismatched markers.
    /// </summary>
    private static void ValidatePreTrialTransition(PluginStateSnapshot current, PluginStateSnapshot next)
    {
        if (current.PreTrialService is { } existing && next.PreTrialService is { } retained)
        {
            if (!Equals(existing, retained))
                throw new StateValidationException(StateReasonCodes.RecoveryConflict,
                    "preTrialService is immutable once written; a later transaction attempted to alter its historical source");
        }

        if (current.PreTrialService is null && next.PreTrialService is { } created)
        {
            if (next.Transaction.State is not (TransactionState.Prepared or TransactionState.RunningTrial))
                throw new StateValidationException(StateReasonCodes.RecoveryConflict,
                    "preTrialService may only be created for a Prepared/RunningTrial transaction");
            if (created.SourceGeneration != current.Generation
                || !string.Equals(created.SourceVersion, current.CommittedActiveVersion, StringComparison.Ordinal)
                || !string.Equals(created.SourcePackageHash, current.CommittedPackageHash, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(created.SourceManifestHash, current.CommittedManifestHash, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(created.SourceTransactionId, current.Transaction.Id, StringComparison.Ordinal)
                || !string.Equals(created.SourceTransactionState, current.Transaction.State.ToString(), StringComparison.Ordinal)
                || created.SourceServiceReady != current.Transaction.ServiceReady
                || !string.Equals(created.SourceRoutePublication, current.Transaction.RoutePublication?.ToString() ?? "None", StringComparison.Ordinal)
                || !string.Equals(created.SourceSnapshotHash, current.SnapshotHash, StringComparison.Ordinal))
            {
                throw new StateValidationException(StateReasonCodes.RecoveryConflict,
                    "preTrialService does not exactly bind the old authoritative transaction/generation/snapshot");
            }
        }

        if (current.PreTrialService is not null && next.PreTrialService is null
            && next.Transaction.State is TransactionState.Prepared or TransactionState.RunningTrial)
        {
            throw new StateValidationException(StateReasonCodes.RecoveryConflict,
                "preTrialService cannot be cleared while the transaction is still Prepared/RunningTrial");
        }
    }

    private static void CheckCas(StateCasRequest request, PluginStateSnapshot current)
    {
        RequireSpecified(request.ExpectedCommittedVersion, "committedActiveVersion");
        RequireSpecified(request.ExpectedPackageHash, "committedPackageHash");
        RequireSpecified(request.ExpectedStartPhase, "startPhase");
        RequireSpecified(request.ExpectedRoutePublication, "routePublication");

        if (request.ExpectedGeneration != current.Generation)
        {
            throw new StateConflictException(
                StateReasonCodes.CasGenerationMismatch,
                $"Expected generation {request.ExpectedGeneration}, current {current.Generation}.");
        }

        if (request.ExpectedRevision != current.Revision)
        {
            throw new StateConflictException(
                StateReasonCodes.CasRevisionMismatch,
                $"Expected revision {request.ExpectedRevision}, current {current.Revision}.");
        }

        if (!string.Equals(request.ExpectedTxnId, current.Transaction.Id, StringComparison.Ordinal))
        {
            throw new StateConflictException(
                StateReasonCodes.CasTxnMismatch,
                $"Expected txnId '{request.ExpectedTxnId}', current '{current.Transaction.Id}'.");
        }

        CheckExpected(
            request.ExpectedCommittedVersion,
            current.CommittedActiveVersion,
            StateReasonCodes.CasCommittedVersionMismatch,
            "committedActiveVersion");
        CheckExpected(
            request.ExpectedPackageHash,
            current.CommittedPackageHash,
            StateReasonCodes.CasPackageHashMismatch,
            "committedPackageHash");
        CheckExpected(
            request.ExpectedStartPhase,
            current.Transaction.StartPhase?.ToString(),
            StateReasonCodes.CasStartPhaseMismatch,
            "startPhase");
        CheckExpected(
            request.ExpectedRoutePublication,
            current.Transaction.RoutePublication?.ToString(),
            StateReasonCodes.CasRoutePublicationMismatch,
            "routePublication");
    }

    private static void RequireSpecified<T>(ExpectedValue<T> expected, string field)
    {
        if (!expected.Specified)
        {
            throw new StateValidationException(
                StateReasonCodes.CasExpectedValueUnspecified,
                $"CAS field '{field}' must be explicitly specified; omission is not a wildcard.");
        }
    }

    private static void CheckExpected(
        ExpectedValue<string?> expected,
        string? current,
        string conflictCode,
        string field)
    {
        if (!expected.Specified)
        {
            return;
        }

        if (!string.Equals(expected.Value, current, StringComparison.Ordinal))
        {
            throw new StateConflictException(
                conflictCode,
                $"Expected {field} '{expected.Value ?? "<null>"}', current '{current ?? "<null>"}'.");
        }
    }

    private StoreLease AcquireStoreLease()
    {
        var gate = GlobalCommitGate.Acquire(Layout.RootPath, _options.GateTimeout);
        try
        {
            var storeLock = StoreLock.Acquire(Layout.StoreLockPath, _options.LockTimeout);
            return new StoreLease(gate, storeLock);
        }
        catch
        {
            gate.Dispose();
            throw;
        }
    }

    private void Observe(
        string step,
        string pluginId,
        PluginStateSnapshot snapshot,
        string fenceSlot,
        long fenceSequence)
    {
#if STATE_TEST_HOOKS
        _options.Observer?.OnStep(
            step,
            new CommitStepContext(
                pluginId,
                step,
                snapshot.Generation,
                snapshot.Revision,
                snapshot.Transaction.Id,
                fenceSlot,
                fenceSequence,
                snapshot.SnapshotHash));
#endif
    }

    private sealed class StoreLease : IDisposable
    {
        private IDisposable? _gate;
        private StoreLock? _lock;

        public StoreLease(IDisposable gate, StoreLock storeLock)
        {
            _gate = gate;
            _lock = storeLock;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _lock, null)?.Dispose();
            Interlocked.Exchange(ref _gate, null)?.Dispose();
        }
    }
}
