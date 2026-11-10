using System.Text.Json;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Tests.State;

public class P2_044_CrashHarnessTests
{
    private static readonly string[] CommitPoints =
    {
        CommitSteps.AfterLockAcquired,
        CommitSteps.AfterNextWritten,
        CommitSteps.AfterFenceWritten,
        CommitSteps.BeforeReplace,
        CommitSteps.AfterReplace,
        CommitSteps.AfterJournalAppended,
    };

    [Fact]
    public void P2_044_Matrix_HasAtLeastFiveDistinctCommitPoints()
    {
        Assert.True(CommitPoints.Length >= 5);
        Assert.Equal(CommitPoints.Length, CommitPoints.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(CommitSteps.AfterNextWritten, CommitPoints);
        Assert.Contains(CommitSteps.AfterFenceWritten, CommitPoints);
        Assert.Contains(CommitSteps.BeforeReplace, CommitPoints);
        Assert.Contains(CommitSteps.AfterReplace, CommitPoints);
        Assert.Contains(CommitSteps.AfterJournalAppended, CommitPoints);
    }

    [Fact]
    public void P2_044_Crash_AfterNextWritten_KeepsOldAuthoritativeSnapshot()
    {
        var (root, store) = ReadyStore("p2-044-after-next");
        var nextPath = store.Layout.GetActiveNextPath("sample.alpha");

        RunCrash(root, CommitSteps.AfterNextWritten);

        Assert.True(File.Exists(nextPath));
        var recovery = Reopen(root).Recover(new PluginId("sample.alpha"));
        Assert.Equal(RecoveryOutcome.Ready, recovery.Outcome);
        Assert.Equal(1, recovery.Snapshot!.Generation);
        Assert.Equal("1.0.0", recovery.Snapshot.CommittedActiveVersion);
        Assert.Equal(1, recovery.Snapshot.Revision);
        var publicRead = Reopen(root).ReadActiveSnapshot(new PluginId("sample.alpha"));
        Assert.NotNull(publicRead);
        Assert.Equal(1, publicRead!.Generation);
        Assert.Equal("1.0.0", publicRead.CommittedActiveVersion);
    }

    [Fact]
    public void P2_044_Crash_AfterFenceWritten_FailsClosed_AndDoesNotUseOldActive()
    {
        var (root, store) = ReadyStore("p2-044-after-fence");

        var handshake = RunCrash(root, CommitSteps.AfterFenceWritten);
        Assert.Equal(2, handshake.Generation);

        var recovery = Reopen(root).Recover(new PluginId("sample.alpha"));
        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.FenceLeading, recovery.ReasonCode);
        Assert.Equal(1, Reopen(root).ReadRawActiveForDiagnostics(new PluginId("sample.alpha"))!.Generation);
        var publicError = Assert.Throws<StateFailClosedException>(
            () => Reopen(root).ReadActiveSnapshot(new PluginId("sample.alpha")));
        Assert.Equal(StateReasonCodes.FenceLeading, publicError.Code);
    }

    [Fact]
    public void P2_044_Crash_BeforeReplace_FailsClosed()
    {
        var (root, _) = ReadyStore("p2-044-before-replace");

        RunCrash(root, CommitSteps.BeforeReplace);

        var recovery = Reopen(root).Recover(new PluginId("sample.alpha"));
        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.FenceLeading, recovery.ReasonCode);
        var publicError = Assert.Throws<StateFailClosedException>(
            () => Reopen(root).ReadActiveSnapshot(new PluginId("sample.alpha")));
        Assert.Equal(StateReasonCodes.FenceLeading, publicError.Code);
    }

    [Fact]
    public void P2_044_Crash_AfterReplace_AdoptsNewSnapshot_AndRequiresT10A()
    {
        var (root, _) = ReadyStore("p2-044-after-replace");

        var handshake = RunCrash(root, CommitSteps.AfterReplace);
        Assert.Equal(2, handshake.Generation);

        var store = Reopen(root);
        var recovery = store.Recover(new PluginId("sample.alpha"));
        Assert.Equal(RecoveryOutcome.RecoveryRequired, recovery.Outcome);
        Assert.Equal(StateReasonCodes.T10AReadyCasRequired, recovery.ReasonCode);
        Assert.Equal(2, recovery.Snapshot!.Generation);
        Assert.Equal(2, recovery.Snapshot.Revision);
        Assert.Equal("1.1.0", recovery.Snapshot.CommittedActiveVersion);
        Assert.False(recovery.Snapshot.Transaction.ServiceReady);
        Assert.Equal(RoutePublication.None, recovery.Snapshot.Transaction.RoutePublication);

        var publicRead = store.ReadActiveSnapshot(new PluginId("sample.alpha"));
        Assert.NotNull(publicRead);
        Assert.Equal(2, publicRead!.Generation);
        Assert.Equal("1.1.0", publicRead.CommittedActiveVersion);
        Assert.False(publicRead.Transaction.ServiceReady);

        var ready = TestSnapshots.CommitServiceReady(store, "sample.alpha");
        Assert.Equal(2, ready.Next.Generation);
        Assert.Equal(3, ready.Next.Revision);
        Assert.Equal(RecoveryOutcome.Ready, store.Recover(new PluginId("sample.alpha")).Outcome);
    }

    [Fact]
    public void P2_044_Crash_AfterJournal_AdoptsNewSnapshot_AndRecoveryIsIdempotent()
    {
        var (root, _) = ReadyStore("p2-044-after-journal");

        RunCrash(root, CommitSteps.AfterJournalAppended);

        var store = Reopen(root);
        var journal = JournalLog.ReadAll(store.Layout.GetJournalPath("sample.alpha"));
        Assert.Equal(JournalEvents.Committed, journal[^1].Event);
        Assert.Equal(2, journal[^1].ToGeneration);

        var first = store.Recover(new PluginId("sample.alpha"));
        var before = StoreFingerprint.Capture(root);
        var second = store.Recover(new PluginId("sample.alpha"));
        var after = StoreFingerprint.Capture(root);

        Assert.Equal(RecoveryOutcome.RecoveryRequired, first.Outcome);
        Assert.Equal(StateReasonCodes.T10AReadyCasRequired, first.ReasonCode);
        Assert.Equal(first.Outcome, second.Outcome);
        Assert.Equal(before, after);

        var publicRead = store.ReadActiveSnapshot(new PluginId("sample.alpha"));
        Assert.NotNull(publicRead);
        Assert.Equal(2, publicRead!.Generation);
        Assert.Equal("1.1.0", publicRead.CommittedActiveVersion);
    }

    [Fact]
    public void P2_044_Crash_AfterLockAcquired_LeavesNoWrites_AndLockIsReleasedOnDeath()
    {
        var (root, _) = ReadyStore("p2-044-after-lock");
        var before = StoreFingerprint.Capture(root);

        RunCrash(root, CommitSteps.AfterLockAcquired);

        var store = Reopen(root);
        var recovery = store.Recover(new PluginId("sample.alpha"));
        Assert.Equal(RecoveryOutcome.Ready, recovery.Outcome);
        Assert.Equal(before, StoreFingerprint.Capture(root));

        var publicRead = store.ReadActiveSnapshot(new PluginId("sample.alpha"));
        Assert.NotNull(publicRead);
        Assert.Equal(1, publicRead!.Generation);

        var nextCommit = TestSnapshots.CommitNextVersion(
            store,
            "sample.alpha",
            "1.1.0",
            "sha256:cccc",
            "sha256:dddd",
            "txn-2");
        Assert.Equal(2, nextCommit.Next.Generation);
    }

    [Fact]
    public void P2_044_Crash_RestartInFreshProcess_ReadsTheSameEvidence()
    {
        var (root, _) = ReadyStore("p2-044-fresh-read");
        RunCrash(root, CommitSteps.AfterReplace);

        var first = TestDriverClient.Run(
            root,
            TimeSpan.FromSeconds(30),
            "recover",
            "--root",
            root,
            "--plugin",
            "sample.alpha");
        var second = TestDriverClient.Run(
            root,
            TimeSpan.FromSeconds(30),
            "recover",
            "--root",
            root,
            "--plugin",
            "sample.alpha");

        Assert.Equal(0, first.ExitCode);
        Assert.Equal(0, second.ExitCode);
        using var firstJson = JsonDocument.Parse(first.StandardOutput);
        using var secondJson = JsonDocument.Parse(second.StandardOutput);
        Assert.Equal("RecoveryRequired", firstJson.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("T10A_READY_CAS_REQUIRED", firstJson.RootElement.GetProperty("reasonCode").GetString());
        Assert.Equal(2, firstJson.RootElement.GetProperty("generation").GetInt32());
        Assert.Equal(
            firstJson.RootElement.GetProperty("outcome").GetString(),
            secondJson.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(
            firstJson.RootElement.GetProperty("reasonCode").GetString(),
            secondJson.RootElement.GetProperty("reasonCode").GetString());
    }

    [Fact]
    public void P2_044_FirstInstallCrashAfterFence_DoesNotRebuildGenerationOne()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-044-first-install");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));

        var handshake = Path.Combine(S2TestEnvironment.CreateStoreRoot("p2-044-first-hs"), "handshake.json");
        var child = TestDriverClient.StartCrash(
            root,
            CommitSteps.AfterFenceWritten,
            handshake,
            "commit",
            "--root",
            root,
            "--plugin",
            "sample.alpha",
            "--version",
            "1.0.0",
            "--pkg-hash",
            "sha256:aaaa",
            "--manifest-hash",
            "sha256:bbbb",
            "--txn",
            "txn-first",
            "--state",
            "Committed",
            "--service-ready",
            "false",
            "--route",
            "None",
            "--start-phase",
            "Starting");
        try
        {
            var info = child.WaitForHandshake(TimeSpan.FromSeconds(20));
            Assert.Equal(1, info.Generation);
        }
        finally
        {
            child.KillAndWait();
        }

        var reopened = Reopen(root);
        var recovery = reopened.Recover(new PluginId("sample.alpha"));
        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.ActiveMissing, recovery.ReasonCode);
        Assert.False(File.Exists(reopened.Layout.GetActivePath("sample.alpha")));

        var secondBootstrap = Assert.Throws<StateFailClosedException>(
            () => reopened.BootstrapPlugin(new PluginId("sample.alpha")));
        Assert.Equal(StateReasonCodes.ActiveMissing, secondBootstrap.Code);
        Assert.False(File.Exists(reopened.Layout.GetActivePath("sample.alpha")));
    }

    private static HandshakeInfo RunCrash(string root, string point)
    {
        var handshakeDirectory = S2TestEnvironment.CreateStoreRoot("p2-044-handshake");
        var handshake = Path.Combine(handshakeDirectory, "handshake.json");
        var child = TestDriverClient.StartCrash(
            root,
            point,
            handshake,
            "commit",
            "--root",
            root,
            "--plugin",
            "sample.alpha",
            "--version",
            "1.1.0",
            "--pkg-hash",
            "sha256:cccc",
            "--manifest-hash",
            "sha256:dddd",
            "--prev-good",
            "1.0.0",
            "--txn",
            "txn-2",
            "--state",
            "Committed",
            "--service-ready",
            "false",
            "--route",
            "None",
            "--start-phase",
            "Starting",
            "--journal-event",
            "committed");
        try
        {
            return child.WaitForHandshake(TimeSpan.FromSeconds(20));
        }
        finally
        {
            child.KillAndWait();
        }
    }

    private static (string Root, StateStore Store) ReadyStore(string label)
    {
        var root = S2TestEnvironment.CreateStoreRoot(label);
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(store, "sample.alpha");
        return (root, store);
    }

    private static StateStore Reopen(string root) =>
        S2TestEnvironment.CreateStore(root, TimeSpan.FromSeconds(2));
}
