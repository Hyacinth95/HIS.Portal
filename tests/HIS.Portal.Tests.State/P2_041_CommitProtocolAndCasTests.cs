using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Tests.State;

public class P2_041_CommitProtocolAndCasTests
{
    [Fact]
    public void P2_041_FirstInstall_CommitsGenerationZeroToOne()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-041-first");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));

        var result = TestSnapshots.CommitFirstInstall(
            store,
            "sample.alpha",
            serviceReady: false,
            route: RoutePublication.None,
            startPhase: StartPhase.Starting);

        Assert.Equal(0, result.Previous.Generation);
        Assert.Equal(1, result.Next.Generation);
        Assert.Equal(1, result.Next.Revision);
        Assert.Equal("1.0.0", result.Next.CommittedActiveVersion);
        Assert.True(File.Exists(store.Layout.GetActivePath("sample.alpha")));
        Assert.False(File.Exists(store.Layout.GetActiveNextPath("sample.alpha")));

        var read = store.ReadAuthoritativeState(new PluginId("sample.alpha"));
        Assert.False(read.IsInitializedEmpty);
        Assert.Equal(1, read.Current.Generation);
        Assert.Equal(2, read.FenceA.Sequence);
        Assert.Equal(1, read.FenceB.Sequence);
        Assert.Equal("A", read.HighestSlot);
        Assert.Equal(read.Current.SnapshotHash, read.HighestFence.SnapshotHash);
    }

#if STATE_TEST_HOOKS
    [Fact]
    public void P2_041_RealWriteOrder_IsNextThenFenceThenReplaceThenJournal()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-041-order");
        var steps = new List<string>();
        var store = new StateStore(
            root,
            new StateStoreOptions
            {
                LockTimeout = TimeSpan.Zero,
                GateTimeout = TimeSpan.FromSeconds(10),
                Observer = new RecordingObserver(steps),
            });
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        steps.Clear();

        TestSnapshots.CommitFirstInstall(store, "sample.alpha", serviceReady: false, route: RoutePublication.None);

        Assert.Equal(
            new[]
            {
                CommitSteps.AfterLockAcquired,
                CommitSteps.AfterNextWritten,
                CommitSteps.AfterFenceWritten,
                CommitSteps.BeforeReplace,
                CommitSteps.AfterReplace,
                CommitSteps.BeforeJournalAppend,
                CommitSteps.AfterJournalAppended,
            },
            steps);
    }

    private sealed class RecordingObserver : ICommitStepObserver
    {
        private readonly List<string> _steps;

        public RecordingObserver(List<string> steps)
        {
            _steps = steps;
        }

        public void OnStep(string step, CommitStepContext context) => _steps.Add(step);
    }

    [Fact]
    public void P2_R1_07_CompleteCorruptJournal_AbortsCommitBeforeAnyAuthorityWrite()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-r1-07-journal-preflight");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(
            store,
            "sample.alpha",
            serviceReady: false,
            route: RoutePublication.None,
            startPhase: StartPhase.Starting);
        var current = store.ReadAuthoritativeState(new PluginId("sample.alpha")).Current;
        var next = current with
        {
            Revision = current.Revision + 1,
            UpdatedAt = DateTime.UtcNow,
            SnapshotHash = string.Empty,
        };
        var request = CurrentRequest("sample.alpha", current, next);
        File.AppendAllText(store.Layout.GetJournalPath("sample.alpha"), "not-json\n");
        var before = StoreFingerprint.Capture(root);

        var error = Assert.Throws<StateFailClosedException>(() => store.Commit(request));

        Assert.Equal(StateReasonCodes.JournalCorrupt, error.Code);
        Assert.Equal(before, StoreFingerprint.Capture(root));
        Assert.Throws<StateFailClosedException>(
            () => store.ReadAuthoritativeState(new PluginId("sample.alpha")));
        Assert.Throws<StateFailClosedException>(
            () => store.ReadActiveSnapshot(new PluginId("sample.alpha")));
        Assert.Equal(StateReasonCodes.JournalCorrupt, store.Recover(new PluginId("sample.alpha")).ReasonCode);
    }

    [Fact]
    public void P2_R1_07_FirstJournalRecordTorn_IsIgnoredAndNextAppendStartsCleanly()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-r1-07-first-torn");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        var journalPath = store.Layout.GetJournalPath("sample.alpha");
        Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);
        File.WriteAllText(journalPath, "{\"seq\":");

        TestSnapshots.CommitFirstInstall(store, "sample.alpha");
        TestSnapshots.CommitServiceReady(store, "sample.alpha");

        var records = JournalLog.ReadAll(journalPath);
        Assert.Equal(2, records.Count);
        Assert.Equal(1, records[0].Seq);
        Assert.Equal(JournalEvents.Committed, records[0].Event);
        Assert.Equal(JournalEvents.ServiceReady, records[1].Event);
        Assert.DoesNotContain("{\"seq\":{\"seq\"", File.ReadAllText(journalPath), StringComparison.Ordinal);
    }

    [Fact]
    public void P2_R1_07_JournalAppendFailure_ReportsAuthorityCommittedKnownState()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-r1-07-append-fail");
        var normalStore = S2TestEnvironment.CreateStore(root);
        normalStore.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(
            normalStore,
            "sample.alpha",
            serviceReady: false,
            route: RoutePublication.None,
            startPhase: StartPhase.Starting);

        var journalPath = normalStore.Layout.GetJournalPath("sample.alpha");
        var observer = new ReadOnlyJournalObserver(journalPath);
        var store = new StateStore(
            root,
            new StateStoreOptions
            {
                LockTimeout = TimeSpan.Zero,
                GateTimeout = TimeSpan.FromSeconds(10),
                Observer = observer,
            });
        var current = store.ReadAuthoritativeState(new PluginId("sample.alpha")).Current;
        var next = current with
        {
            Revision = current.Revision + 1,
            Transaction = current.Transaction with
            {
                ServiceReady = true,
                RoutePublication = RoutePublication.Published,
            },
            UpdatedAt = DateTime.UtcNow,
            SnapshotHash = string.Empty,
        };
        var request = CurrentRequest("sample.alpha", current, next);

        var error = Assert.Throws<StateJournalAppendException>(() => store.Commit(request));

        Assert.True(observer.Triggered);
        Assert.True(error.AuthorityCommitted);
        Assert.Equal("ACTIVE_AND_FENCE_COMMITTED_JOURNAL_INCOMPLETE", error.KnownState);
        Assert.Equal(2, error.CommittedSnapshot.Revision);
        Assert.Equal(1, error.CommittedSnapshot.Generation);

        File.SetAttributes(journalPath, FileAttributes.Normal);
        var read = store.ReadActiveSnapshot(new PluginId("sample.alpha"));
        Assert.NotNull(read);
        Assert.Equal(2, read!.Revision);
        Assert.True(read.Transaction.ServiceReady);
        Assert.Equal(RecoveryOutcome.Ready, store.Recover(new PluginId("sample.alpha")).Outcome);
    }

    private sealed class ReadOnlyJournalObserver : ICommitStepObserver
    {
        private readonly string _journalPath;

        public ReadOnlyJournalObserver(string journalPath)
        {
            _journalPath = journalPath;
        }

        public bool Triggered { get; private set; }

        public void OnStep(string step, CommitStepContext context)
        {
            if (!string.Equals(step, CommitSteps.BeforeJournalAppend, StringComparison.Ordinal)
                || !File.Exists(_journalPath))
            {
                return;
            }

            Triggered = true;
            File.SetAttributes(_journalPath, FileAttributes.ReadOnly);
        }
    }

#endif

    [Fact]
    public void P2_041_SecondAuthorityWrite_CreatesBackup_WithPreviousActiveBytes()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-041-backup");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(
            store,
            "sample.alpha",
            serviceReady: false,
            route: RoutePublication.None,
            startPhase: StartPhase.Starting);
        var previousActive = File.ReadAllBytes(store.Layout.GetActivePath("sample.alpha"));

        TestSnapshots.CommitServiceReady(store, "sample.alpha");

        Assert.True(File.Exists(store.Layout.GetActiveBackupPath("sample.alpha")));
        Assert.Equal(previousActive, File.ReadAllBytes(store.Layout.GetActiveBackupPath("sample.alpha")));
        Assert.Equal(2, JournalLog.ReadAll(store.Layout.GetJournalPath("sample.alpha")).Count);
    }

    [Fact]
    public void P2_041_ServiceReadyAndRoutePublication_ShareOneSnapshotRevision()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-041-service-ready");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(
            store,
            "sample.alpha",
            serviceReady: false,
            route: RoutePublication.None,
            startPhase: StartPhase.Starting);

        var result = TestSnapshots.CommitServiceReady(store, "sample.alpha");

        Assert.Equal(1, result.Next.Generation);
        Assert.Equal(2, result.Next.Revision);
        Assert.True(result.Next.Transaction.ServiceReady);
        Assert.Equal(RoutePublication.Published, result.Next.Transaction.RoutePublication);
        Assert.Equal(result.Next.SnapshotHash, store.ReadActiveSnapshot(new PluginId("sample.alpha"))!.SnapshotHash);

        var active = store.ReadActiveSnapshot(new PluginId("sample.alpha"))!;
        Assert.True(active.Transaction.ServiceReady);
        Assert.Equal(RoutePublication.Published, active.Transaction.RoutePublication);

        var files = StoreFingerprint.Files(root);
        Assert.DoesNotContain("readiness.json", files);
    }

    [Theory]
    [InlineData("expect-gen")]
    [InlineData("expect-rev")]
    [InlineData("expect-txn")]
    [InlineData("expect-version-null")]
    [InlineData("expect-hash")]
    [InlineData("expect-start")]
    [InlineData("expect-route")]
    public void P2_041_StaleOrNullCasExpectation_ConflictsWithoutWriting(string mutation)
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-041-cas-" + mutation);
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(
            store,
            "sample.alpha",
            serviceReady: false,
            route: RoutePublication.None,
            startPhase: StartPhase.Starting);
        var current = store.ReadAuthoritativeState(new PluginId("sample.alpha")).Current;
        var next = current with
        {
            Revision = current.Revision + 1,
            UpdatedAt = DateTime.UtcNow,
            SnapshotHash = string.Empty,
        };
        var request = CurrentRequest("sample.alpha", current, next);
        var before = StoreFingerprint.Capture(root);

        switch (mutation)
        {
            case "expect-gen":
                request = request with { ExpectedGeneration = current.Generation - 1 };
                break;
            case "expect-rev":
                request = request with { ExpectedRevision = current.Revision - 1 };
                break;
            case "expect-txn":
                request = request with { ExpectedTxnId = "txn-stale" };
                break;
            case "expect-version-null":
                request = request with { ExpectedCommittedVersion = ExpectedValue<string?>.MustBeNull };
                break;
            case "expect-hash":
                request = request with { ExpectedPackageHash = ExpectedValue<string?>.EqualTo("sha256:stale") };
                break;
            case "expect-start":
                request = request with { ExpectedStartPhase = ExpectedValue<string?>.EqualTo("Started") };
                break;
            case "expect-route":
                request = request with { ExpectedRoutePublication = ExpectedValue<string?>.EqualTo("Published") };
                break;
        }

        Assert.Throws<StateConflictException>(() => store.Commit(request));
        Assert.Equal(before, StoreFingerprint.Capture(root));
    }

    [Fact]
    public void P2_041_PointerChangeWithoutGenerationBump_IsRejected()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-041-gen-invariant");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(store, "sample.alpha");
        var current = store.ReadAuthoritativeState(new PluginId("sample.alpha")).Current;

        var versions = new Dictionary<string, PluginVersionInfo>(current.Versions, StringComparer.Ordinal)
        {
            ["1.0.0"] = current.Versions["1.0.0"] with { State = PluginVersionState.Retained },
            ["1.1.0"] = new(PluginVersionState.Active, "sha256:cccc", "spki-sha256:test"),
        };
        var next = current with
        {
            Generation = current.Generation,
            Revision = current.Revision + 1,
            CommittedActiveVersion = "1.1.0",
            CommittedPackageHash = "sha256:cccc",
            CommittedManifestHash = "sha256:dddd",
            PreviousGoodVersion = "1.0.0",
            Versions = versions,
            UpdatedAt = DateTime.UtcNow,
            SnapshotHash = string.Empty,
        };

        var error = Assert.Throws<StateConflictException>(
            () => store.Commit(CurrentRequest("sample.alpha", current, next)));
        Assert.Equal(StateReasonCodes.GenerationInvariantViolated, error.Code);
    }

    [Fact]
    public void P2_041_FenceSlotsStayAdjacent_AndActiveMatchesHighest()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-041-fences");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(
            store,
            "sample.alpha",
            serviceReady: false,
            route: RoutePublication.None,
            startPhase: StartPhase.Starting);
        TestSnapshots.CommitServiceReady(store, "sample.alpha");
        TestSnapshots.CommitNextVersion(store, "sample.alpha", "1.1.0", "sha256:cccc", "sha256:dddd", "txn-2");
        TestSnapshots.CommitServiceReady(store, "sample.alpha");

        var read = store.ReadAuthoritativeState(new PluginId("sample.alpha"));
        Assert.Equal(1, Math.Abs(read.FenceA.Sequence - read.FenceB.Sequence));
        Assert.Equal(2, read.Current.Generation);
        Assert.Equal(4, read.Current.Revision);
        Assert.Equal(read.Current.SnapshotHash, read.HighestFence.SnapshotHash);
        Assert.Equal(read.Current.Transaction.Id, read.HighestFence.TxnId);
        Assert.Equal(read.Current.CommittedPackageHash, read.HighestFence.PackageHash);
    }

    [Fact]
    public void P2_R1_02_UnspecifiedCasExpectation_IsRejectedAndWritesNothing()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-r1-02-cas-unspecified");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(
            store,
            "sample.alpha",
            serviceReady: false,
            route: RoutePublication.None,
            startPhase: StartPhase.Starting);
        var current = store.ReadAuthoritativeState(new PluginId("sample.alpha")).Current;
        var next = current with
        {
            Revision = current.Revision + 1,
            UpdatedAt = DateTime.UtcNow,
            SnapshotHash = string.Empty,
        };
        var request = CurrentRequest("sample.alpha", current, next) with
        {
            ExpectedCommittedVersion = ExpectedValue<string?>.Any,
        };
        var before = StoreFingerprint.Capture(root);

        var error = Assert.Throws<StateValidationException>(() => store.Commit(request));

        Assert.Equal(StateReasonCodes.CasExpectedValueUnspecified, error.Code);
        Assert.Equal(before, StoreFingerprint.Capture(root));
    }

    [Fact]
    public void P2_041_InvalidJournalEvent_IsRejectedBeforeAnyWrite()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-041-invalid-event");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(
            store,
            "sample.alpha",
            serviceReady: false,
            route: RoutePublication.None,
            startPhase: StartPhase.Starting);
        var current = store.ReadAuthoritativeState(new PluginId("sample.alpha")).Current;
        var next = current with
        {
            Revision = current.Revision + 1,
            UpdatedAt = DateTime.UtcNow,
            SnapshotHash = string.Empty,
        };
        var request = CurrentRequest("sample.alpha", current, next) with
        {
            JournalEvent = "not-a-design-event",
        };
        var before = StoreFingerprint.Capture(root);

        var error = Assert.Throws<StateValidationException>(() => store.Commit(request));

        Assert.Equal(StateReasonCodes.JournalEventInvalid, error.Code);
        Assert.Equal(before, StoreFingerprint.Capture(root));
    }

    [Fact]
    public void P2_041_Journal_HasHashChainAndExpectedEvents()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-041-journal");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(
            store,
            "sample.alpha",
            serviceReady: false,
            route: RoutePublication.None);
        TestSnapshots.CommitServiceReady(store, "sample.alpha");

        var records = JournalLog.ReadAll(store.Layout.GetJournalPath("sample.alpha"));

        Assert.Equal(2, records.Count);
        Assert.Equal(JournalEvents.Committed, records[0].Event);
        Assert.Equal(JournalEvents.ServiceReady, records[1].Event);
        string? previous = null;
        foreach (var record in records)
        {
            Assert.Equal(CanonicalJson.ComputeJournalHash(record), record.RecordHash);
            Assert.Equal(previous, record.PrevHash);
            previous = record.RecordHash;
        }
    }

    private static StateCasRequest CurrentRequest(
        string pluginId,
        PluginStateSnapshot current,
        PluginStateSnapshot next) => new()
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
        JournalEvent = JournalEvents.ServiceReady,
    };
}
