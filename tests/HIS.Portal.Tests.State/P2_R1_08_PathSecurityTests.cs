using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Tests.State;

public class P2_R1_08_PathSecurityTests
{
    [Fact]
    public void P2_R1_08_NormalNtfsPath_PassesAllGuards()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-r1-08-normal");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));

        store.Layout.ValidatePathSecurity("sample.alpha");
        store.Layout.ValidateSameVolume("sample.alpha");
        Assert.Null(store.ReadActiveSnapshot(new PluginId("sample.alpha")));
    }

    [Fact]
    public void P2_R1_08_RootJunction_SameVolume_RejectedBeforeAnyReadOrWrite()
    {
        var target = JunctionTestHelper.CreateTarget("same-volume-root");
        var link = JunctionTestHelper.CreateLink("same-volume-root", target);
        try
        {
            var before = JunctionTestHelper.CaptureDirectory(target);

            var error = Assert.Throws<StateFailClosedException>(() => new StateStore(link));

            Assert.Equal(StateReasonCodes.StoreReparsePoint, error.Code);
            Assert.Equal(before, JunctionTestHelper.CaptureDirectory(target));
        }
        finally
        {
            JunctionTestHelper.DeleteJunction(link);
            Directory.Delete(target, recursive: true);
        }
    }

    [Fact]
    public void P2_R1_08_AncestorJunction_RejectedBeforeCreatingStore()
    {
        var realParent = JunctionTestHelper.CreateTarget("ancestor");
        var linkParent = JunctionTestHelper.CreateLink("ancestor", realParent);
        try
        {
            var root = Path.Combine(linkParent, "store");
            var before = JunctionTestHelper.CaptureDirectory(realParent);

            var error = Assert.Throws<StateFailClosedException>(() => new StateStore(root));

            Assert.Equal(StateReasonCodes.StoreReparsePoint, error.Code);
            Assert.Equal(before, JunctionTestHelper.CaptureDirectory(realParent));
            Assert.False(Directory.Exists(Path.Combine(realParent, "store")));
        }
        finally
        {
            JunctionTestHelper.DeleteJunction(linkParent);
            Directory.Delete(realParent, recursive: true);
        }
    }

    [Fact]
    public void P2_R1_08_AuthoritativeSubpathJunction_BlocksReadCommitBootstrapAndRecovery()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-r1-08-subpath");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        TestSnapshots.CommitFirstInstall(store, "sample.alpha");
        var current = store.ReadAuthoritativeState(new PluginId("sample.alpha")).Current;
        var dataPath = store.Layout.GetDataDirectory("sample.alpha");
        var target = JunctionTestHelper.CreateTarget("subpath");
        Directory.Delete(dataPath);
        JunctionTestHelper.CreateJunction(dataPath, target);
        try
        {
            var before = JunctionTestHelper.CaptureDirectory(target);
            var next = current with
            {
                Revision = current.Revision + 1,
                UpdatedAt = DateTime.UtcNow,
                SnapshotHash = string.Empty,
            };
            var request = new StateCasRequest
            {
                PluginId = "sample.alpha",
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

            foreach (var action in new Action[]
                     {
                         () => store.ReadAuthoritativeState(new PluginId("sample.alpha")),
                         () => store.ReadActiveSnapshot(new PluginId("sample.alpha")),
                         () => store.ReadRawActiveForDiagnostics(new PluginId("sample.alpha")),
                         () => store.BootstrapPlugin(new PluginId("sample.alpha")),
                         () => store.TombstonePlugin(new PluginId("sample.alpha"), 1),
                         () => store.Commit(request),
                         () => store.Recover(new PluginId("sample.alpha")),
                     })
            {
                var error = Assert.Throws<StateFailClosedException>(action);
                Assert.Equal(StateReasonCodes.StoreReparsePoint, error.Code);
            }

            Assert.Equal(before, JunctionTestHelper.CaptureDirectory(target));
        }
        finally
        {
            JunctionTestHelper.DeleteJunction(dataPath);
            Directory.Delete(target, recursive: true);
        }
    }

    [Fact]
    public void P2_R1_08_VolumeSerial_DistinguishesRealVolumes_NotLexicalDrivePrefixes()
    {
        var otherDrive = JunctionTestHelper.FindOtherFixedNtfsDrive(S2TestEnvironment.BaseDirectory);
        Assert.True(otherDrive is not null, "A second fixed NTFS volume is required for this R1-08 test.");

        var storeSerial = StatePathSecurity.GetVolumeSerial(S2TestEnvironment.BaseDirectory);
        var sameVolumeSerial = StatePathSecurity.GetVolumeSerial(
            Path.Combine(S2TestEnvironment.BaseDirectory, "same-volume-probe"));
        var otherVolumeSerial = StatePathSecurity.GetVolumeSerial(otherDrive!);

        Assert.Equal(storeSerial, sameVolumeSerial);
        Assert.NotEqual(storeSerial, otherVolumeSerial);
    }

    [Fact]
    public void P2_R1_08_RootJunction_OnAnotherVolume_RejectedAndTargetUntouched()
    {
        var otherDrive = JunctionTestHelper.FindOtherFixedNtfsDrive(S2TestEnvironment.BaseDirectory);
        Assert.True(otherDrive is not null, "A second fixed NTFS volume is required for this R1-08 test.");
        var target = Path.Combine(
            otherDrive!,
            "HIS.Portal-S2-R1",
            $"cross-volume-{Guid.NewGuid():N}");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "sentinel.txt"), "cross-volume-sentinel");
        var link = JunctionTestHelper.CreateLink("cross-volume", target);
        try
        {
            var before = JunctionTestHelper.CaptureDirectory(target);

            var error = Assert.Throws<StateFailClosedException>(() => new StateStore(link));

            Assert.Equal(StateReasonCodes.StoreReparsePoint, error.Code);
            Assert.Equal(before, JunctionTestHelper.CaptureDirectory(target));
            Assert.False(Directory.Exists(Path.Combine(target, "plugins")));
        }
        finally
        {
            JunctionTestHelper.DeleteJunction(link);
            Directory.Delete(target, recursive: true);
        }
    }
}
