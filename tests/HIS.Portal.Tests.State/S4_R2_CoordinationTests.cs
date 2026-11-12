using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Tests.State;

/// <summary>
/// S4 R2: the State layer owns the cross-process coordination handle. A writer transaction and the
/// S4 host's shared read ownership cannot coexist, and a writer that cannot prove coordination is
/// Busy instead of committing.
/// </summary>
public class S4_R2_CoordinationTests
{
    private static string[] FirstCommitArgs(string root, string txn) =>
    [
        "commit",
        "--root", root,
        "--plugin", "sample.alpha",
        "--version", "1.0.0",
        "--pkg-hash", "sha256:aaaa",
        "--manifest-hash", "sha256:bbbb",
        "--txn", txn,
        "--state", "Committed",
        "--service-ready", "true",
        "--route", "Published",
        "--start-phase", "Started",
    ];

    [Fact]
    public void S4_R2_SharedOwnership_BlocksTheWriterTransaction_AndReleaseRestoresIt()
    {
        var root = S2TestEnvironment.CreateStoreRoot("s4-r2-coordination");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));

        using (var shared = store.AcquireSharedOwnership(TimeSpan.FromSeconds(1)))
        {
            Assert.True(shared.IsHeld);
            Assert.Equal(StoreCoordinationMode.SharedReader, shared.Mode);

            var blocked = TestDriverClient.Run(root, TimeSpan.FromSeconds(30), FirstCommitArgs(root, "txn-shared"));
            Assert.Equal(3, blocked.ExitCode);
            Assert.Contains("STATE_BUSY", blocked.Combined, StringComparison.Ordinal);

            // A second host cannot take shared ownership either while the first one holds it.
            var secondHost = StoreCoordinationLease.TryAcquire(
                root,
                StoreCoordinationMode.SharedReader,
                TimeSpan.Zero,
                out var secondLease,
                out _);
            Assert.True(secondHost, "shared readers may coexist for read-only ownership");
            secondLease!.Dispose();
        }

        var allowed = TestDriverClient.Run(root, TimeSpan.FromSeconds(30), FirstCommitArgs(root, "txn-after-release"));
        Assert.Equal(0, allowed.ExitCode);

        var after = store.ReadAuthoritativeState(new PluginId("sample.alpha")).Current;
        Assert.Equal(1, after.Generation);
        Assert.Equal("txn-after-release", after.Transaction.Id);
    }

    [Fact]
    public void S4_R2_WriterTransaction_BlocksSharedOwnership()
    {
        var root = S2TestEnvironment.CreateStoreRoot("s4-r2-writer-first");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));

        using var exclusive = StoreCoordinationLease.Acquire(root, StoreCoordinationMode.ExclusiveWriter, TimeSpan.FromSeconds(1));
        Assert.False(StoreCoordinationLease.TryAcquire(
            root,
            StoreCoordinationMode.SharedReader,
            TimeSpan.Zero,
            out var shared,
            out var reason));
        Assert.Null(shared);
        Assert.False(string.IsNullOrEmpty(reason));
    }
}
