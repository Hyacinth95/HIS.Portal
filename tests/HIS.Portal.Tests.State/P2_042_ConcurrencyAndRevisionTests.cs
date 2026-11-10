using System.Diagnostics;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Tests.State;

public class P2_042_ConcurrencyAndRevisionTests
{
    [Fact]
    public void P2_042_CrossProcess_HeldWriter_MakesSecondWriterBusy()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-042-busy");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        var handshake = Path.Combine(S2TestEnvironment.CreateStoreRoot("p2-042-busy-hs"), "handshake.json");

        var child = TestDriverClient.StartCrash(
            root,
            CommitSteps.AfterLockAcquired,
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
            "txn-holder",
            "--state",
            "Committed",
            "--service-ready",
            "false",
            "--route",
            "None",
            "--start-phase",
            "Starting");

        HandshakeInfo? handshakeInfo = null;
        try
        {
            handshakeInfo = child.WaitForHandshake(TimeSpan.FromSeconds(20));
            Assert.Equal(CommitSteps.AfterLockAcquired, handshakeInfo.Point);

            var second = TestDriverClient.Run(
                root,
                TimeSpan.FromSeconds(20),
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
                "txn-second",
                "--state",
                "Committed",
                "--service-ready",
                "false",
                "--route",
                "None",
                "--start-phase",
                "Starting");

            Assert.Equal(3, second.ExitCode);
            Assert.Contains("STATE_BUSY", second.Combined, StringComparison.Ordinal);
        }
        finally
        {
            child.KillAndWait();
        }

        Assert.NotNull(handshakeInfo);
        Assert.True(handshakeInfo!.Pid > 0);
        var result = TestSnapshots.CommitFirstInstall(store, "sample.alpha");
        Assert.Equal(1, result.Next.Generation);
    }

    [Fact]
    public void P2_042_CrossProcess_ConcurrentFirstCommits_HaveOneWinner()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-042-race");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        var readyOne = Path.Combine(root, "ready-1.txt");
        var readyTwo = Path.Combine(root, "ready-2.txt");
        var barrier = Path.Combine(root, "barrier.txt");

        var argumentsOne = CommitArguments(root, "txn-race-1", readyOne, barrier);
        var argumentsTwo = CommitArguments(root, "txn-race-2", readyTwo, barrier);
        using var first = TestDriverClient.StartRaw(root, argumentsOne);
        using var second = TestDriverClient.StartRaw(root, argumentsTwo);

        WaitForFile(readyOne, TimeSpan.FromSeconds(20));
        WaitForFile(readyTwo, TimeSpan.FromSeconds(20));
        File.WriteAllText(barrier, "go");

        Assert.True(first.WaitForExit(30_000));
        Assert.True(second.WaitForExit(30_000));
        var exits = new[] { first.ExitCode, second.ExitCode };

        Assert.Equal(1, exits.Count(code => code == 0));
        Assert.Equal(1, exits.Count(code => code is 2 or 3));

        var read = store.ReadAuthoritativeState(new PluginId("sample.alpha"));
        Assert.Equal(1, read.Current.Generation);
        Assert.Equal("1.0.0", read.Current.CommittedActiveVersion);
        Assert.Single(JournalLog.ReadAll(store.Layout.GetJournalPath("sample.alpha")));
    }

    [Fact]
    public void P2_042_GlobalCommitGate_SerializesAndTimesOutBusy()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-042-gate");
        var first = GlobalCommitGate.Acquire(root, TimeSpan.Zero);
        try
        {
            var error = Assert.Throws<StateBusyException>(
                () => GlobalCommitGate.Acquire(root, TimeSpan.FromMilliseconds(50)));
            Assert.Equal("STATE_BUSY", error.Code);
        }
        finally
        {
            first.Dispose();
        }

        using var again = GlobalCommitGate.Acquire(root, TimeSpan.FromSeconds(1));
        Assert.NotNull(again);
    }

    [Fact]
    public void P2_042_OldTransaction_AfterNewerCommit_GetsConflict()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-042-old-txn");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        var first = TestSnapshots.CommitFirstInstall(
            store,
            "sample.alpha",
            serviceReady: false,
            route: RoutePublication.None);

        var staleRequest = new StateCasRequest
        {
            PluginId = "sample.alpha",
            ExpectedGeneration = 0,
            ExpectedRevision = 0,
            ExpectedTxnId = "bootstrap",
            ExpectedCommittedVersion = ExpectedValue<string?>.MustBeNull,
            ExpectedPackageHash = ExpectedValue<string?>.MustBeNull,
            ExpectedStartPhase = ExpectedValue<string?>.MustBeNull,
            ExpectedRoutePublication = ExpectedValue<string?>.MustBeNull,
            Next = first.Next,
            JournalEvent = JournalEvents.Committed,
        };
        var before = StoreFingerprint.Capture(root);

        var error = Assert.Throws<StateConflictException>(() => store.Commit(staleRequest));

        Assert.Equal(StateReasonCodes.CasGenerationMismatch, error.Code);
        Assert.Equal(before, StoreFingerprint.Capture(root));
    }

    [Fact]
    public void P2_042_LateServiceReadyCallback_CannotOverwriteNewerAuthority()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-042-late-ready");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(
            store,
            "sample.alpha",
            serviceReady: false,
            route: RoutePublication.None,
            startPhase: StartPhase.Starting);
        var stale = store.ReadAuthoritativeState(new PluginId("sample.alpha")).Current;

        TestSnapshots.CommitServiceReady(store, "sample.alpha");

        var late = new StateCasRequest
        {
            PluginId = "sample.alpha",
            ExpectedGeneration = stale.Generation,
            ExpectedRevision = stale.Revision,
            ExpectedTxnId = stale.Transaction.Id,
            ExpectedCommittedVersion = ExpectedValue<string?>.EqualTo(stale.CommittedActiveVersion),
            ExpectedPackageHash = ExpectedValue<string?>.EqualTo(stale.CommittedPackageHash),
            ExpectedStartPhase = ExpectedValue<string?>.EqualTo(stale.Transaction.StartPhase?.ToString()),
            ExpectedRoutePublication = ExpectedValue<string?>.EqualTo(
                stale.Transaction.RoutePublication?.ToString()),
            Next = stale with
            {
                Revision = stale.Revision + 1,
                Transaction = stale.Transaction with { ServiceReady = true, RoutePublication = RoutePublication.Published },
                UpdatedAt = DateTime.UtcNow,
                SnapshotHash = string.Empty,
            },
            JournalEvent = JournalEvents.ServiceReady,
        };

        var error = Assert.Throws<StateConflictException>(() => store.Commit(late));

        Assert.Equal(StateReasonCodes.CasRevisionMismatch, error.Code);
        Assert.True(store.ReadActiveSnapshot(new PluginId("sample.alpha"))!.Transaction.ServiceReady);
    }

    [Fact]
    public void P2_042_GenerationOnlyMovesWithPointer_RevisionMovesOnEveryAuthorityWrite()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-042-gen-rev");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));

        var install = TestSnapshots.CommitFirstInstall(
            store,
            "sample.alpha",
            serviceReady: false,
            route: RoutePublication.None);
        var ready = TestSnapshots.CommitServiceReady(store, "sample.alpha");
        var nextVersion = TestSnapshots.CommitNextVersion(
            store,
            "sample.alpha",
            "1.1.0",
            "sha256:cccc",
            "sha256:dddd",
            "txn-2");

        Assert.Equal((1, 1L), (install.Next.Generation, install.Next.Revision));
        Assert.Equal((1, 2L), (ready.Next.Generation, ready.Next.Revision));
        Assert.Equal((2, 3L), (nextVersion.Next.Generation, nextVersion.Next.Revision));
        Assert.Equal("1.1.0", nextVersion.Next.CommittedActiveVersion);
    }

    private static string[] CommitArguments(string root, string txnId, string ready, string barrier) =>
        new[]
        {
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
            txnId,
            "--state",
            "Committed",
            "--service-ready",
            "false",
            "--route",
            "None",
            "--start-phase",
            "Starting",
            "--lock-timeout-ms",
            "10000",
            "--ready",
            ready,
            "--barrier",
            barrier,
        };

    private static void WaitForFile(string path, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!File.Exists(path))
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"File '{path}' was not created in time.");
            }

            Thread.Sleep(20);
        }
    }
}
