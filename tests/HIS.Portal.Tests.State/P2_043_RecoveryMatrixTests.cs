using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Tests.State;

public class P2_043_RecoveryMatrixTests
{
    [Fact]
    public void P2_043_ReadySnapshot_RecoversReady()
    {
        var (root, store) = ReadyStore("p2-043-ready");

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(RecoveryOutcome.Ready, recovery.Outcome);
        Assert.Equal("READY", recovery.ReasonCode);
        Assert.Equal(1, recovery.Snapshot!.Generation);
        Assert.Equal(1, recovery.Snapshot.Revision);
        Assert.True(recovery.Snapshot.Transaction.ServiceReady);
        Assert.Equal(RoutePublication.Published, recovery.Snapshot.Transaction.RoutePublication);
        Assert.False(recovery.StoreMutated);
        Assert.True(Directory.Exists(root));
    }

    [Fact]
    public void P2_043_ServiceReadyFalse_RequiresT10A_AndIsNotUsable()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-043-t10a");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(
            store,
            "sample.alpha",
            serviceReady: false,
            route: RoutePublication.None,
            startPhase: StartPhase.Starting);

        var recovery = store.Recover(new PluginId("sample.alpha"));
        Assert.Equal(RecoveryOutcome.RecoveryRequired, recovery.Outcome);
        Assert.Equal(StateReasonCodes.T10AReadyCasRequired, recovery.ReasonCode);
        Assert.False(recovery.Snapshot!.Transaction.ServiceReady);

        var ready = TestSnapshots.CommitServiceReady(store, "sample.alpha");
        Assert.Equal(1, ready.Next.Generation);
        Assert.Equal(RecoveryOutcome.Ready, store.Recover(new PluginId("sample.alpha")).Outcome);
    }

    [Fact]
    public void P2_043_PublishedWithServiceReadyFalse_IsNotReady()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-043-published-false");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(
            store,
            "sample.alpha",
            serviceReady: false,
            route: RoutePublication.Published);

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.NotEqual(RecoveryOutcome.Ready, recovery.Outcome);
        Assert.Equal(RecoveryOutcome.RecoveryRequired, recovery.Outcome);
        Assert.Equal(StateReasonCodes.T10AReadyCasRequired, recovery.ReasonCode);
    }

    [Fact]
    public void P2_043_AwaitingSession_KeepsPublishedAndDoesNotRollback()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-043-awaiting");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(
            store,
            "sample.alpha",
            serviceReady: true,
            route: RoutePublication.Published,
            startPhase: StartPhase.AwaitingSession);

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(RecoveryOutcome.AwaitingSession, recovery.Outcome);
        Assert.Equal(RoutePublication.Published, recovery.Snapshot!.Transaction.RoutePublication);
        Assert.Equal(StartPhase.AwaitingSession, recovery.Snapshot.Transaction.StartPhase);
        Assert.Equal("LOGIN_THEN_T10A", recovery.PlannedAction);
    }

    [Theory]
    [InlineData(RoutePublication.Publishing)]
    [InlineData(RoutePublication.Prepared)]
    [InlineData(RoutePublication.Failed)]
    public void P2_043_FailedRoutePublication_FailsClosed_RegardlessOfReadiness(RoutePublication route)
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-043-route-" + route);
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(
            store,
            "sample.alpha",
            serviceReady: true,
            route: route);

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.RoutePublicationFailed, recovery.ReasonCode);
        Assert.Equal("MANUAL_RECOVERY", recovery.PlannedAction);
    }

    [Fact]
    public void P2_043_MissingFenceSlot_FailsClosed_AndIsNotRepaired()
    {
        var (_, store) = ReadyStore("p2-043-missing-fence");
        var fencePath = store.Layout.GetFencePath("sample.alpha", "B");
        File.Delete(fencePath);

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.FenceSlotMissing + ":B", recovery.ReasonCode);
        Assert.False(File.Exists(fencePath));
        var readError = Assert.Throws<StateFailClosedException>(
            () => store.ReadActiveSnapshot(new PluginId("sample.alpha")));
        Assert.Equal(StateReasonCodes.FenceSlotMissing + ":B", readError.Code);
        Assert.NotNull(store.ReadRawActiveForDiagnostics(new PluginId("sample.alpha")));
    }

    [Fact]
    public void P2_043_CorruptFenceSlot_FailsClosed_AndIsNotRewritten()
    {
        var (_, store) = ReadyStore("p2-043-corrupt-fence");
        var fencePath = store.Layout.GetFencePath("sample.alpha", "A");
        File.WriteAllText(fencePath, "{\"schemaVersion\":1}");

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.FenceSlotInvalid + ":A", recovery.ReasonCode);
        Assert.Equal("{\"schemaVersion\":1}", File.ReadAllText(fencePath));
        var readError = Assert.Throws<StateFailClosedException>(
            () => store.ReadActiveSnapshot(new PluginId("sample.alpha")));
        Assert.Equal(StateReasonCodes.FenceSlotInvalid + ":A", readError.Code);
    }

    [Fact]
    public void P2_043_NonAdjacentFences_FailClosed()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-043-nonadjacent");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        WriteFence(
            store,
            "A",
            new CommitFenceRecord
            {
                PluginId = "sample.alpha",
                Sequence = 5,
                Generation = 0,
                Revision = 0,
                TxnId = "bootstrap",
                PackageHash = null,
                SnapshotHash = null,
                CreatedAt = DateTime.UtcNow,
            });

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.FenceNotAdjacent, recovery.ReasonCode);
        var readError = Assert.Throws<StateFailClosedException>(
            () => store.ReadActiveSnapshot(new PluginId("sample.alpha")));
        Assert.Equal(StateReasonCodes.FenceNotAdjacent, readError.Code);
    }

    [Fact]
    public void P2_043_FenceLeading_FailsClosed_AndDoesNotFallBackToOldActive()
    {
        var (_, store) = ReadyStore("p2-043-leading");
        var read = store.ReadAuthoritativeState(new PluginId("sample.alpha"));
        var slot = read.HighestSlot == "A" ? "B" : "A";
        WriteFence(
            store,
            slot,
            new CommitFenceRecord
            {
                PluginId = "sample.alpha",
                Sequence = read.HighestFence.Sequence + 1,
                Generation = read.Current.Generation + 1,
                Revision = read.Current.Revision + 1,
                TxnId = "txn-leading",
                PackageHash = read.Current.CommittedPackageHash,
                SnapshotHash = "sha256:leading",
                CreatedAt = DateTime.UtcNow,
            });

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.FenceLeading, recovery.ReasonCode);
        Assert.Equal(1, store.ReadRawActiveForDiagnostics(new PluginId("sample.alpha"))!.Generation);
        var publicError = Assert.Throws<StateFailClosedException>(
            () => store.ReadActiveSnapshot(new PluginId("sample.alpha")));
        Assert.Equal(StateReasonCodes.FenceLeading, publicError.Code);
        Assert.Throws<StateFailClosedException>(
            () => store.ReadAuthoritativeState(new PluginId("sample.alpha")));
    }

    [Fact]
    public void P2_043_OnlyBakRemains_FailsClosed_AndBakIsNotRecoveryPoint()
    {
        var (_, store) = ReadyStore("p2-043-bak-only");
        TestSnapshots.CommitServiceReady(store, "sample.alpha");
        var bakPath = store.Layout.GetActiveBackupPath("sample.alpha");
        Assert.True(File.Exists(bakPath));
        File.Delete(store.Layout.GetActivePath("sample.alpha"));

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.BakOnlyNotRecoveryPoint, recovery.ReasonCode);
        Assert.True(File.Exists(bakPath));
    }

    [Fact]
    public void P2_043_JournalIntentOnly_FailsClosed_AndIntentDoesNotCommit()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-043-intent");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        JournalLog.Append(
            store.Layout.GetJournalPath("sample.alpha"),
            "txn-intent",
            JournalEvents.Intent,
            0,
            1,
            "1.0.0",
            "sha256:aaaa",
            DateTime.UtcNow);

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.JournalIntentOnly, recovery.ReasonCode);
        Assert.False(File.Exists(store.Layout.GetActivePath("sample.alpha")));
        Assert.True(File.Exists(store.Layout.GetFencePath("sample.alpha", "A")));
    }

    [Fact]
    public void P2_043_CorruptActive_WithValidBak_FailsClosed()
    {
        var (_, store) = ReadyStore("p2-043-corrupt-active");
        TestSnapshots.CommitServiceReady(store, "sample.alpha");
        var activePath = store.Layout.GetActivePath("sample.alpha");
        var validBak = File.ReadAllBytes(store.Layout.GetActiveBackupPath("sample.alpha"));
        File.WriteAllText(activePath, "{\"schemaVersion\":1}");

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.ActiveInvalid, recovery.ReasonCode);
        Assert.Equal(validBak, File.ReadAllBytes(store.Layout.GetActiveBackupPath("sample.alpha")));
    }

    [Fact]
    public void P2_043_RegisteredPluginDeleted_FailsClosed_WithoutRebootstrap()
    {
        var (_, store) = ReadyStore("p2-043-deleted");
        var pluginDirectory = store.Layout.GetPluginDirectory("sample.alpha");
        Directory.Delete(pluginDirectory, recursive: true);

        var recovery = store.Recover(new PluginId("sample.alpha"));
        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.InitializedNamespaceMissing, recovery.ReasonCode);

        var bootstrap = Assert.Throws<StateFailClosedException>(
            () => store.BootstrapPlugin(new PluginId("sample.alpha")));
        Assert.Equal(StateReasonCodes.InitializedNamespaceMissing, bootstrap.Code);
        Assert.False(Directory.Exists(pluginDirectory));
    }

    [Fact]
    public void P2_043_IndexMissingButNamespaceEvidence_FailsClosed()
    {
        var (root, store) = ReadyStore("p2-043-index-missing");
        File.Delete(store.Layout.PluginsIndexPath);

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.IndexMissingStoreEvidence, recovery.ReasonCode);
        Assert.False(File.Exists(store.Layout.PluginsIndexPath));
        Assert.True(Directory.Exists(root));
    }

    [Fact]
    public void P2_043_BFirstInstall_IsNotBlockedByInitializedA()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-043-a-then-b");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(store, "sample.alpha");
        var aBefore = DirectoryFingerprint(store.Layout.GetPluginDirectory("sample.alpha"));

        var bootstrapB = store.BootstrapPlugin(new PluginId("sample.beta"));
        Assert.Equal(BootstrapStatus.Created, bootstrapB.Status);
        Assert.Equal(aBefore, DirectoryFingerprint(store.Layout.GetPluginDirectory("sample.alpha")));

        var bRead = store.ReadAuthoritativeState(new PluginId("sample.beta"));
        Assert.True(bRead.IsInitializedEmpty);

        TestSnapshots.CommitFirstInstall(store, "sample.beta", version: "2.0.0", packageHash: "sha256:eeee");
        Assert.Equal(1, store.ReadAuthoritativeState(new PluginId("sample.beta")).Current.Generation);
        Assert.Equal(1, store.ReadAuthoritativeState(new PluginId("sample.alpha")).Current.Generation);
    }

    [Fact]
    public void P2_043_EmptyBootstrapPlugin_RecoversInitializedEmpty()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-043-empty");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(RecoveryOutcome.InitializedEmpty, recovery.Outcome);
        Assert.Null(recovery.Snapshot);
        Assert.Equal(0, recovery.FenceASequence);
        Assert.Equal(1, recovery.FenceBSequence);
    }

    [Fact]
    public void P2_043_JournalHalfLine_IsIgnored()
    {
        var (_, store) = ReadyStore("p2-043-half-journal");
        File.AppendAllText(store.Layout.GetJournalPath("sample.alpha"), "{\"seq\":99");

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(RecoveryOutcome.Ready, recovery.Outcome);
    }

    [Fact]
    public void P2_043_RepeatedRecovery_IsIdempotent_AndWritesNothing()
    {
        var (root, store) = ReadyStore("p2-043-idempotent");
        var before = StoreFingerprint.Capture(root);

        var first = store.Recover(new PluginId("sample.alpha"));
        var second = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(first.Outcome, second.Outcome);
        Assert.Equal(first.ReasonCode, second.ReasonCode);
        Assert.Equal(before, StoreFingerprint.Capture(root));
        Assert.False(first.StoreMutated);
        Assert.False(second.StoreMutated);
    }

    [Fact]
    public void P2_043_InterruptedBootstrap_SingleSlot_FailsClosed_AndIsNotCompleted()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-043-interrupted");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        File.Delete(store.Layout.GetFencePath("sample.alpha", "B"));

        var recovery = store.Recover(new PluginId("sample.alpha"));
        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.FenceSlotMissing + ":B", recovery.ReasonCode);

        var secondBootstrap = Assert.Throws<StateFailClosedException>(
            () => store.BootstrapPlugin(new PluginId("sample.alpha")));
        Assert.Equal(StateReasonCodes.FenceSlotMissing + ":B", secondBootstrap.Code);
        Assert.False(File.Exists(store.Layout.GetFencePath("sample.alpha", "B")));
    }

    [Fact]
    public void P2_043_ServiceStateLivesInTheSameSnapshot_NoReadinessBypass()
    {
        var (root, store) = ReadyStore("p2-043-no-bypass");
        var files = StoreFingerprint.Files(root);
        Assert.DoesNotContain(files, path => path.Contains("readiness", StringComparison.OrdinalIgnoreCase));

        var activeText = File.ReadAllText(store.Layout.GetActivePath("sample.alpha"));
        Assert.Contains("\"serviceReady\":true", activeText);
        Assert.Contains("\"routePublication\":\"Published\"", activeText);

        var snapshot = store.ReadActiveSnapshot(new PluginId("sample.alpha"))!;
        Assert.True(snapshot.Transaction.ServiceReady);
        Assert.Equal(RoutePublication.Published, snapshot.Transaction.RoutePublication);
    }

    [Fact]
    public void P2_043_StoreRootBeingAFile_FailsClosedBeforeWriting()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-043-root-file");
        var filePath = Path.Combine(root, "not-a-store");
        File.WriteAllText(filePath, "x");

        var error = Assert.Throws<StateValidationException>(() => new StateStore(filePath));

        Assert.Equal(StateReasonCodes.StoreRootNotDirectory, error.Code);
    }

    [Fact]
    public void P2_043_MissingStoreMeta_FailsClosed_AndIsNotRecreatedByRecovery()
    {
        var (_, store) = ReadyStore("p2-043-meta-missing");
        File.Delete(store.Layout.StoreMetaPath);

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.StoreMetaMissing, recovery.ReasonCode);
        Assert.False(File.Exists(store.Layout.StoreMetaPath));
    }

    [Fact]
    public void P2_043_CorruptJournal_FailsClosed()
    {
        var (_, store) = ReadyStore("p2-043-journal-corrupt");
        File.AppendAllText(store.Layout.GetJournalPath("sample.alpha"), "not-json\n");

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.JournalCorrupt, recovery.ReasonCode);
    }

    [Fact]
    public void P2_043_FenceRecordHashTamper_FailsClosed()
    {
        var (_, store) = ReadyStore("p2-043-fence-hash");
        var fencePath = store.Layout.GetFencePath("sample.alpha", "A");
        var fence = CanonicalJson.ReadFence(File.ReadAllBytes(fencePath));
        File.WriteAllBytes(
            fencePath,
            CanonicalJson.WriteFence(fence with { RecordHash = "sha256:tampered" }, includeHash: true));

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.FenceSlotInvalid + ":A", recovery.ReasonCode);
    }

    [Fact]
    public void P2_043_ActiveFenceMismatch_AtSameGeneration_FailsClosed()
    {
        var (_, store) = ReadyStore("p2-043-active-mismatch");
        var read = store.ReadAuthoritativeState(new PluginId("sample.alpha"));
        var highSlot = read.HighestSlot;

        WriteFence(
            store,
            highSlot,
            read.HighestFence with
            {
                Revision = read.HighestFence.Revision + 1,
                RecordHash = string.Empty,
            });

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.ActiveFenceMismatch, recovery.ReasonCode);
    }

    [Fact]
    public void P2_043_ActiveAheadOfFence_FailsClosed()
    {
        var (_, store) = ReadyStore("p2-043-active-ahead");
        var read = store.ReadAuthoritativeState(new PluginId("sample.alpha"));

        foreach (var slot in new[] { read.HighestSlot })
        {
            WriteFence(
                store,
                slot,
                read.HighestFence with
                {
                    Generation = 0,
                    Revision = 0,
                    TxnId = "bootstrap",
                    PackageHash = null,
                    SnapshotHash = null,
                    RecordHash = string.Empty,
                });
        }

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.ActiveAheadOfFence, recovery.ReasonCode);
    }

    [Fact]
    public void P2_043_ServiceReadyWithoutPublication_FailsClosed()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-043-ready-no-route");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(
            store,
            "sample.alpha",
            serviceReady: true,
            route: RoutePublication.None);

        var recovery = store.Recover(new PluginId("sample.alpha"));

        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.ServiceReadyWithoutPublication, recovery.ReasonCode);
    }

    [Fact]
    public void P2_043_RollbackPending_PlansT12_ThenT12A_AndKeepsGenerationStableOnReady()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-043-rollback");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(store, "sample.alpha");
        TestSnapshots.CommitNextVersion(
            store,
            "sample.alpha",
            "1.1.0",
            "sha256:cccc",
            "sha256:dddd",
            "txn-2");

        var beforeRollback = store.ReadAuthoritativeState(new PluginId("sample.alpha")).Current;
        var pending = beforeRollback with
        {
            Revision = beforeRollback.Revision + 1,
            Transaction = beforeRollback.Transaction with { State = TransactionState.RollbackPending },
            UpdatedAt = DateTime.UtcNow,
            SnapshotHash = string.Empty,
        };
        store.Commit(CasFor("sample.alpha", beforeRollback, pending, JournalEvents.RollbackStarted));

        var pendingRecovery = store.Recover(new PluginId("sample.alpha"));
        Assert.Equal(RecoveryOutcome.RecoveryRequired, pendingRecovery.Outcome);
        Assert.Equal(StateReasonCodes.RollbackPending, pendingRecovery.ReasonCode);
        Assert.Equal("T12_CONTINUE_ROLLBACK", pendingRecovery.PlannedAction);

        var versions = new Dictionary<string, PluginVersionInfo>(beforeRollback.Versions, StringComparer.Ordinal)
        {
            ["1.1.0"] = beforeRollback.Versions["1.1.0"] with { State = PluginVersionState.Retained },
            ["1.0.0"] = beforeRollback.Versions["1.0.0"] with { State = PluginVersionState.Active },
        };
        var rolledBack = pending with
        {
            Generation = pending.Generation + 1,
            Revision = pending.Revision + 1,
            CommittedActiveVersion = "1.0.0",
            CommittedPackageHash = "sha256:aaaa",
            CommittedManifestHash = "sha256:bbbb",
            PreviousGoodVersion = null,
            Versions = versions,
            Transaction = pending.Transaction with
            {
                State = TransactionState.RolledBack,
                ServiceReady = false,
                RoutePublication = RoutePublication.None,
                StartPhase = StartPhase.Starting,
                FromGeneration = pending.Generation,
                ToGeneration = pending.Generation + 1,
            },
            UpdatedAt = DateTime.UtcNow,
            SnapshotHash = string.Empty,
        };
        store.Commit(CasFor("sample.alpha", pending, rolledBack, JournalEvents.RolledBack));

        var t12Recovery = store.Recover(new PluginId("sample.alpha"));
        Assert.Equal(RecoveryOutcome.RecoveryRequired, t12Recovery.Outcome);
        Assert.Equal(StateReasonCodes.T12AReadyCasRequired, t12Recovery.ReasonCode);
        Assert.Equal("1.0.0", t12Recovery.Snapshot!.CommittedActiveVersion);

        var ready = rolledBack with
        {
            Revision = rolledBack.Revision + 1,
            Transaction = rolledBack.Transaction with
            {
                ServiceReady = true,
                RoutePublication = RoutePublication.Published,
                StartPhase = StartPhase.Started,
            },
            UpdatedAt = DateTime.UtcNow,
            SnapshotHash = string.Empty,
        };
        var commitReady = store.Commit(CasFor("sample.alpha", rolledBack, ready, JournalEvents.ServiceReady));

        Assert.Equal(rolledBack.Generation, commitReady.Next.Generation);
        Assert.Equal(rolledBack.Revision + 1, commitReady.Next.Revision);
        var readyRecovery = store.Recover(new PluginId("sample.alpha"));
        Assert.Equal(RecoveryOutcome.Ready, readyRecovery.Outcome);
    }

    private static StateCasRequest CasFor(
        string pluginId,
        PluginStateSnapshot current,
        PluginStateSnapshot next,
        string journalEvent) => new()
    {
        PluginId = pluginId,
        ExpectedGeneration = current.Generation,
        ExpectedRevision = current.Revision,
        ExpectedTxnId = current.Transaction.Id,
        ExpectedCommittedVersion = ExpectedValue<string?>.EqualTo(current.CommittedActiveVersion),
        ExpectedPackageHash = ExpectedValue<string?>.EqualTo(current.CommittedPackageHash),
        ExpectedStartPhase = ExpectedValue<string?>.EqualTo(current.Transaction.StartPhase?.ToString()),
        ExpectedRoutePublication = ExpectedValue<string?>.EqualTo(
            current.Transaction.RoutePublication?.ToString()),
        Next = next,
        JournalEvent = journalEvent,
    };

    private static (string Root, StateStore Store) ReadyStore(string label)
    {
        var root = S2TestEnvironment.CreateStoreRoot(label);
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(store, "sample.alpha");
        return (root, store);
    }

    private static void WriteFence(StateStore store, string slot, CommitFenceRecord record)
    {
        var withHash = record with { RecordHash = CanonicalJson.ComputeFenceHash(record) };
        File.WriteAllBytes(
            store.Layout.GetFencePath("sample.alpha", slot),
            CanonicalJson.WriteFence(withHash, includeHash: true));
    }

    private static string DirectoryFingerprint(string directory) =>
        StoreFingerprint.Capture(directory);
}
