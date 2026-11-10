using System.Text;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Tests.State;

public class P2_040_StateLayoutAndCanonicalJsonTests
{
    [Fact]
    public void P2_040_Bootstrap_CreatesNtfsLayout_DualFenceIndexAndNoActive()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-040-layout");
        var store = S2TestEnvironment.CreateStore(root);

        var result = store.BootstrapPlugin(new PluginId("sample.alpha"));

        Assert.Equal(BootstrapStatus.Created, result.Status);
        Assert.Equal("NTFS", store.Layout.GetVolumeFormat());
        Assert.True(File.Exists(store.Layout.PluginsIndexPath));
        Assert.True(File.Exists(store.Layout.StoreMetaPath));
        Assert.True(File.Exists(store.Layout.GetFencePath("sample.alpha", "A")));
        Assert.True(File.Exists(store.Layout.GetFencePath("sample.alpha", "B")));
        Assert.True(Directory.Exists(store.Layout.DownloadsRoot));
        Assert.True(Directory.Exists(store.Layout.PackagesRoot));
        Assert.True(Directory.Exists(store.Layout.StagingRoot));
        Assert.True(Directory.Exists(store.Layout.AuditRoot));
        Assert.False(File.Exists(store.Layout.GetActivePath("sample.alpha")));
        Assert.False(File.Exists(store.Layout.GetJournalPath("sample.alpha")));

        var index = store.ReadPluginIndexForDiagnostics();
        Assert.NotNull(index);
        Assert.Equal(PluginIndexEntryState.Initialized, index!.Plugins["sample.alpha"].State);

        var read = store.ReadAuthoritativeState(new PluginId("sample.alpha"));
        Assert.True(read.IsInitializedEmpty);
        Assert.Equal(0, read.Current.Generation);
        Assert.Equal(0, read.Current.Revision);
        Assert.Equal("bootstrap", read.Current.Transaction.Id);
        Assert.Equal(0, read.FenceA.Sequence);
        Assert.Equal(1, read.FenceB.Sequence);

        var files = StoreFingerprint.Files(root);
        Assert.DoesNotContain("readiness.json", files);
        Assert.DoesNotContain("active.json", files);

        store.Layout.ValidateSameVolume("sample.alpha");
        store.Layout.ValidatePathSecurity("sample.alpha");
        var volume = Path.GetPathRoot(root);
        Assert.Equal(volume, Path.GetPathRoot(store.Layout.GetActivePath("sample.alpha")));
        Assert.Equal(volume, Path.GetPathRoot(store.Layout.GetJournalPath("sample.alpha")));
        Assert.Equal(volume, Path.GetPathRoot(store.Layout.PluginsIndexPath));
    }

    [Fact]
    public void P2_040_CanonicalJson_IsStable_AndSnapshotHashRoundTrips()
    {
        var snapshot = SampleSnapshot("sample.alpha");
        var hash = CanonicalJson.ComputeSnapshotHash(snapshot);
        var complete = snapshot with { SnapshotHash = hash };

        var bytes = CanonicalJson.WriteSnapshot(complete, includeHash: true);
        var text = Encoding.UTF8.GetString(bytes);
        var read = CanonicalJson.ReadSnapshot(bytes);

        Assert.Equal(hash, read.SnapshotHash);
        Assert.StartsWith("sha256:", hash);
        Assert.Equal(bytes, CanonicalJson.WriteSnapshot(read, includeHash: true));
        Assert.DoesNotContain(": ", text);
        Assert.DoesNotContain("\n", text);
        Assert.True(text.IndexOf("\"schemaVersion\"", StringComparison.Ordinal)
            < text.IndexOf("\"pluginId\"", StringComparison.Ordinal));
        Assert.True(text.IndexOf("\"updatedAt\"", StringComparison.Ordinal)
            < text.IndexOf("\"snapshotHash\"", StringComparison.Ordinal));

        StateSnapshotValidator.Validate(read, "sample.alpha", verifyHash: true);
    }

    [Fact]
    public void P2_040_CanonicalJson_TamperAndUnknownField_FailClosed()
    {
        var snapshot = SampleSnapshot("sample.alpha");
        var complete = snapshot with { SnapshotHash = CanonicalJson.ComputeSnapshotHash(snapshot) };
        var tampered = complete with { UpdatedAt = complete.UpdatedAt.AddSeconds(1) };

        var hashError = Assert.Throws<StateFormatException>(
            () => StateSnapshotValidator.Validate(tampered, "sample.alpha", verifyHash: true));
        Assert.Contains("snapshotHash mismatch", hashError.Message);

        var bytes = CanonicalJson.WriteSnapshot(complete, includeHash: true);
        var json = Encoding.UTF8.GetString(bytes);
        var withUnknown = json[..^1] + ",\"unexpected\":1}";
        Assert.Throws<StateFormatException>(
            () => CanonicalJson.ReadSnapshot(Encoding.UTF8.GetBytes(withUnknown)));
    }

    [Fact]
    public void P2_040_CanonicalJson_PreservesExplicitNulls()
    {
        var snapshot = SampleSnapshot("sample.alpha") with
        {
            CommittedActiveVersion = null,
            CommittedPackageHash = null,
            CommittedManifestHash = null,
            PreviousGoodVersion = null,
            CandidateVersion = null,
            PreTrialService = null,
            Versions = new Dictionary<string, PluginVersionInfo>(StringComparer.Ordinal),
        };
        snapshot = snapshot with { SnapshotHash = CanonicalJson.ComputeSnapshotHash(snapshot) };

        var bytes = CanonicalJson.WriteSnapshot(snapshot, includeHash: true);
        var text = Encoding.UTF8.GetString(bytes);
        var read = CanonicalJson.ReadSnapshot(bytes);

        Assert.Contains("\"committedActiveVersion\":null", text);
        Assert.Contains("\"previousGoodVersion\":null", text);
        Assert.Contains("\"preTrialService\":null", text);
        Assert.Null(read.CommittedActiveVersion);
        Assert.Null(read.PreviousGoodVersion);
        Assert.Null(read.PreTrialService);
    }

    [Theory]
    [InlineData("sample.alpha", true)]
    [InlineData("a.b", true)]
    [InlineData("abc-def", true)]
    [InlineData("sample.alpha-1", true)]
    [InlineData("ABC.DEF", false)]
    [InlineData("abc", false)]
    [InlineData(".abc", false)]
    [InlineData("abc.", false)]
    [InlineData("a..b", false)]
    [InlineData("1abc.def", false)]
    [InlineData("abc/def", false)]
    [InlineData("abc\\def", false)]
    [InlineData("ab", false)]
    [InlineData("abc..def", false)]
    public void P2_040_SafePluginId_IsCanonicalAndPathSafe(string pluginId, bool valid)
    {
        if (valid)
        {
            Assert.Equal(pluginId, StateStoreLayout.ValidatePluginId(pluginId));
        }
        else
        {
            var error = Assert.Throws<StateValidationException>(
                () => StateStoreLayout.ValidatePluginId(pluginId));
            Assert.Equal(StateReasonCodes.PluginIdInvalid, error.Code);
        }
    }

    [Fact]
    public void P2_040_Bootstrap_RejectsCaseConflictingNamespace()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-040-case");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        Directory.CreateDirectory(Path.Combine(store.Layout.PluginsRoot, "SAMPLE.BETA"));

        var error = Assert.Throws<StateFailClosedException>(
            () => store.BootstrapPlugin(new PluginId("sample.beta")));
        Assert.Equal(StateReasonCodes.PluginIdCaseConflict, error.Code);
        Assert.False(File.Exists(store.Layout.GetFencePath("sample.beta", "A")));
        Assert.False(File.Exists(store.Layout.GetActivePath("sample.beta")));
    }

    [Fact]
    public void P2_040_Index_Tombstone_PreventsBootstrap_AndKeepsNamespace()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-040-tombstone");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        var index = store.ReadPluginIndexForDiagnostics()!;

        var tombstoned = store.TombstonePlugin(new PluginId("sample.alpha"), index.Sequence);

        Assert.Equal(PluginIndexEntryState.Tombstoned, tombstoned.Plugins["sample.alpha"].State);
        Assert.NotNull(tombstoned.Plugins["sample.alpha"].TombstonedAt);
        Assert.True(File.Exists(store.Layout.GetFencePath("sample.alpha", "A")));
        Assert.True(File.Exists(store.Layout.GetFencePath("sample.alpha", "B")));

        var bootstrapError = Assert.Throws<StateFailClosedException>(
            () => store.BootstrapPlugin(new PluginId("sample.alpha")));
        Assert.Equal(StateReasonCodes.PluginTombstoned, bootstrapError.Code);

        var recovery = store.Recover(new PluginId("sample.alpha"));
        Assert.Equal(RecoveryOutcome.Tombstoned, recovery.Outcome);

        var readError = Assert.Throws<StateFailClosedException>(
            () => store.ReadActiveSnapshot(new PluginId("sample.alpha")));
        Assert.Equal(StateReasonCodes.PluginTombstoned, readError.Code);
        var raw = store.ReadRawActiveForDiagnostics(new PluginId("sample.alpha"));
        Assert.Null(raw);
    }

    [Fact]
    public void P2_040_IndexHashTamper_FailsClosed_AndIsNotRebuilt()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-040-index-tamper");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));

        var index = CanonicalJson.ReadIndex(File.ReadAllBytes(store.Layout.PluginsIndexPath));
        var tampered = index with { Sequence = index.Sequence + 5 };
        File.WriteAllBytes(store.Layout.PluginsIndexPath, CanonicalJson.WriteIndex(tampered, includeHash: true));

        var error = Assert.Throws<StateFailClosedException>(() => store.ReadPluginIndexForDiagnostics());
        Assert.Equal(StateReasonCodes.IndexCorrupt, error.Code);

        var before = StoreFingerprint.Capture(root);
        var recovery = store.Recover(new PluginId("sample.alpha"));
        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.IndexCorrupt, recovery.ReasonCode);
        Assert.Equal(before, StoreFingerprint.Capture(root));
    }

    [Fact]
    public void P2_040_StoreMeta_IsWrittenDurably_AndCorruptionFailsClosed()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-040-meta");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));

        var meta = CanonicalJson.ReadMeta(File.ReadAllBytes(store.Layout.StoreMetaPath));
        Assert.NotEqual(Guid.Empty.ToString("N"), meta.StoreId);
        Assert.Equal(0, meta.LastAcceptedTrustSequence);

        var tampered = meta with { LastAcceptedTrustSequence = 9 };
        File.WriteAllBytes(store.Layout.StoreMetaPath, CanonicalJson.WriteMeta(tampered, includeHash: true));

        var recovery = store.Recover(new PluginId("sample.alpha"));
        Assert.Equal(RecoveryOutcome.FailClosed, recovery.Outcome);
        Assert.Equal(StateReasonCodes.StoreMetaCorrupt, recovery.ReasonCode);
    }

    [Fact]
    public void P2_040_Bootstrap_IsIdempotent_AndDoesNotRewriteAnInitializedNamespace()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-040-idempotent");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        var before = StoreFingerprint.Capture(root);

        var second = store.BootstrapPlugin(new PluginId("sample.alpha"));

        Assert.Equal(BootstrapStatus.AlreadyInitialized, second.Status);
        Assert.Equal(before, StoreFingerprint.Capture(root));
    }

    [Fact]
    public void P2_040_PluginATombstone_DoesNotBlockPluginB()
    {
        var root = S2TestEnvironment.CreateStoreRoot("p2-040-a-b");
        var store = S2TestEnvironment.CreateStore(root);
        store.BootstrapPlugin(new PluginId("sample.alpha"));
        var index = store.ReadPluginIndexForDiagnostics()!;
        store.TombstonePlugin(new PluginId("sample.alpha"), index.Sequence);

        var b = store.BootstrapPlugin(new PluginId("sample.beta"));

        Assert.Equal(BootstrapStatus.Created, b.Status);
        var current = store.ReadPluginIndexForDiagnostics()!;
        Assert.Equal(PluginIndexEntryState.Tombstoned, current.Plugins["sample.alpha"].State);
        Assert.Equal(PluginIndexEntryState.Initialized, current.Plugins["sample.beta"].State);
    }

    private static PluginStateSnapshot SampleSnapshot(string pluginId) => new()
    {
        SchemaVersion = 1,
        PluginId = pluginId,
        Generation = 2,
        Revision = 17,
        CommittedActiveVersion = "1.1.0",
        CommittedPackageHash = "sha256:1111",
        CommittedManifestHash = "sha256:2222",
        PreviousGoodVersion = "1.0.0",
        CandidateVersion = null,
        PreTrialService = new PreTrialServiceInfo(
            1,
            "1.0.0",
            "sha256:3333",
            "sha256:4444",
            "txn-old",
            "Committed",
            true,
            "Published",
            "sha256:5555",
            new DateTime(2026, 11, 10, 0, 0, 0, DateTimeKind.Utc)),
        Disabled = false,
        Versions = new Dictionary<string, PluginVersionInfo>(StringComparer.Ordinal)
        {
            ["1.0.0"] = new(PluginVersionState.Retained, "sha256:3333", "spki-sha256:a"),
            ["1.1.0"] = new(PluginVersionState.Active, "sha256:1111", "spki-sha256:a"),
        },
        Transaction = new PluginTransactionInfo(
            "txn-20261110-0001",
            TransactionState.Committed,
            false,
            StartPhase.Started,
            RoutePublication.None,
            1,
            2,
            "T10"),
        Trust = new PluginTrustInfo(12, 34, new DateTime(2026, 11, 10, 0, 0, 0, DateTimeKind.Utc)),
        UpdatedAt = new DateTime(2026, 11, 10, 0, 0, 0, DateTimeKind.Utc),
    };
}

