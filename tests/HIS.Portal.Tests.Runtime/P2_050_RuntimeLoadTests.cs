using System.Reflection;
using HIS.Portal.PackageTool;
using HIS.Portal.Packaging;
using HIS.Portal.Packaging.Trust;
using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;
using HIS.Portal.Tests.Runtime;
using HIS.Portal.Updater.Loading;
using Xunit;

namespace HIS.Portal.Tests.Runtime;

/// <summary>
/// P2-050: the signed → committed → verified-material → collectible ALC → Initialize/Start chain,
/// plus the failure points that must never produce a usable instance.
/// </summary>
public sealed class P2_050_RuntimeLoadTests
{
    private static readonly PluginId Neutral = new(S3Lab.PluginId);

    [Fact]
    public async Task P2_050_SignedCommittedV1_LoadsInitializesAndStarts()
    {
        S3UiSession.Trace("p2-050-trace-check:begin");
        var lab = await S3Lab.GetAsync();
        S3UiSession.Trace("p2-050-trace-check:lab");
        var committed = await lab.SeedAsync("v1-start", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);

        await using var runtime = new PluginRuntime(committed.CreateProvider());
        var result = await runtime.LoadAndStartAsync(Neutral);

        Assert.True(result.Started, $"{result.ReasonCode}: {result.Detail}");
        Assert.Equal(S3Lab.V1Version, result.Version);
        Assert.Equal(PluginInstanceState.Started, runtime.GetState(Neutral));
        Assert.True(runtime.TryGetPageFactory(Neutral, out var factory, out var version));
        Assert.NotNull(factory);
        Assert.Equal(S3Lab.V1Version, version);

        var events = S3Lab.ReadJournal(committed.JournalDirectory);
        Assert.Contains(events, item => item.Event == "initialized");
        Assert.Contains(events, item => item.Event == "started" && item.Detail.Contains("v1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task P2_050_SignedCommittedV2_LoadsItsOwnPrivateDependency()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("v2-start", lab.V2Package, S3Lab.V2Version);
        using var journal = lab.UseJournal(committed.JournalDirectory);

        await using var runtime = new PluginRuntime(committed.CreateProvider());
        var result = await runtime.LoadAndStartAsync(Neutral);

        Assert.True(result.Started, $"{result.ReasonCode}: {result.Detail}");
        Assert.Equal(S3Lab.V2Version, result.Version);
        var events = S3Lab.ReadJournal(committed.JournalDirectory);
        Assert.Contains(events, item => item.Event == "started" && item.Detail.Contains("v2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task P2_050_TwoVersions_GetIndependentAlcsAndPrivateCopies_SharedSdkKeepsOneIdentity()
    {
        var lab = await S3Lab.GetAsync();
        var v1 = await lab.SeedAsync("two-versions-v1", lab.V1Package);
        var v2 = await lab.SeedAsync("two-versions-v2", lab.V2Package, S3Lab.V2Version);

        await using var runtimeV1 = new PluginRuntime(v1.CreateProvider());
        await using var runtimeV2 = new PluginRuntime(v2.CreateProvider());

        Assert.True((await runtimeV1.LoadAndStartAsync(Neutral)).Started);
        Assert.True((await runtimeV2.LoadAndStartAsync(Neutral)).Started);

        Assert.True(runtimeV1.TryGetLoadedPlugin(Neutral, out var pluginV1));
        Assert.True(runtimeV2.TryGetLoadedPlugin(Neutral, out var pluginV2));
        Assert.NotSame(pluginV1!.Context, pluginV2!.Context);

        // The SDK contract keeps exactly one identity: the host's own interface type.
        Assert.Equal(typeof(HIS.Portal.SDK.Plugins.IPlugin), pluginV1.EntryType.GetInterfaces()
            .Single(type => type.Name == "IPlugin"));
        Assert.Contains(pluginV1.EntryType.GetInterfaces(), type => type == typeof(HIS.Portal.SDK.Plugins.IPlugin));
        Assert.Contains(pluginV2.EntryType.GetInterfaces(), type => type == typeof(HIS.Portal.SDK.Plugins.IPlugin));

        // The private dependency has the same assembly name in both versions but resolves per ALC.
        var helperV1 = pluginV1.Context.LoadFromAssemblyName(new AssemblyName("Neutral.Private.Helper"));
        var helperV2 = pluginV2.Context.LoadFromAssemblyName(new AssemblyName("Neutral.Private.Helper"));
        Assert.NotSame(helperV1, helperV2);
        Assert.Equal("Neutral fixture private helper v1", Describe(helperV1));
        Assert.Equal("Neutral fixture private helper v2", Describe(helperV2));

        // Shared platform assemblies were never loaded privately.
        Assert.DoesNotContain(pluginV1.Context.Assemblies, assembly =>
            string.Equals(assembly.GetName().Name, "HIS.Portal.SDK", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(pluginV1.Context.Assemblies, assembly =>
            string.Equals(assembly.GetName().Name, "Avalonia", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("corrupt-signature")]
    [InlineData("tampered-payload")]
    public async Task P2_050_BadSignatureOrTamperedPayload_IsRejectedAndLoadsNothing(string mutation)
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("bad-signature-" + mutation, lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);

        var mutated = mutation == "corrupt-signature"
            ? PackageFactory.CorruptSignature(lab.V1Package)
            : PackageFactory.TamperPayload(lab.V1Package);
        await File.WriteAllBytesAsync(committed.PackagePath, mutated);

        await using var runtime = new PluginRuntime(committed.CreateProvider());
        var result = await runtime.LoadAndStartAsync(Neutral);

        Assert.False(result.Started);
        Assert.Equal(LoadMaterialReasonCodes.PackageVerificationFailed, result.ReasonCode);
        Assert.Null(runtime.GetState(Neutral));
        Assert.Empty(S3Lab.ReadJournal(committed.JournalDirectory));
    }

    [Fact]
    public async Task P2_050_ExpiredCertificate_IsRejected()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("expired-cert", lab.V1Package);
        await File.WriteAllBytesAsync(committed.PackagePath, lab.V1ShortLivedPackage);

        var provider = committed.CreateProvider(time: new FixedTimeProvider(lab.Time.UtcNow.AddDays(2)));
        var resolved = await provider.ResolveAsync(Neutral);

        Assert.False(resolved.Accepted);
        Assert.Equal(LoadMaterialReasonCodes.PackageVerificationFailed, resolved.ReasonCode);
        Assert.Contains("CertificateTimeInvalid", resolved.Detail);
    }

    [Fact]
    public async Task P2_050_RevokedSigner_IsRejected()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("revoked-singer", lab.V1Package);
        await File.WriteAllBytesAsync(committed.PackagePath, lab.V1RevokedPackage);

        var provider = committed.CreateProvider();
        var resolved = await provider.ResolveAsync(Neutral);

        Assert.False(resolved.Accepted);
        Assert.Equal(LoadMaterialReasonCodes.PackageVerificationFailed, resolved.ReasonCode);
        Assert.Contains("RevocationKnown", resolved.Detail);
    }

    [Fact]
    public async Task P2_050_MissingInstallPolicy_FailsClosed()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("no-policy", lab.V1Package);

        var provider = committed.CreateProvider(trustDirectory: lab.Pki.Directory, noPolicy: true);
        var resolved = await provider.ResolveAsync(Neutral);

        Assert.False(resolved.Accepted);
        Assert.Equal(LoadMaterialReasonCodes.PackageVerificationFailed, resolved.ReasonCode);
        Assert.Contains("PolicyDenied", resolved.Detail);
    }

    [Fact]
    public async Task P2_050_ExpiredTrustDocument_IsRejected()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("expired-trust", lab.V1Package);

        var trustDirectory = Path.Combine(committed.Root, "trust-expired");
        CopyTrustMaterial(lab.Pki, trustDirectory);
        var document = lab.Pki.DefaultTrust(generatedAt: lab.Pki.Now.AddDays(-30), nextUpdate: lab.Pki.Now.AddDays(-1));
        var bytes = TrustJson.Serialize(document);
        await File.WriteAllBytesAsync(Path.Combine(trustDirectory, "trust.json"), bytes);
        await File.WriteAllBytesAsync(Path.Combine(trustDirectory, "trust.cms"), DetachedCms.SignDetached(bytes, lab.Pki.Root));

        var provider = committed.CreateProvider(trustDirectory: trustDirectory);
        var resolved = await provider.ResolveAsync(Neutral);

        Assert.False(resolved.Accepted);
        Assert.Equal(LoadMaterialReasonCodes.PackageVerificationFailed, resolved.ReasonCode);
        Assert.Contains("TrustStale", resolved.Detail);
    }

    [Theory]
    [InlineData("service-not-ready")]
    [InlineData("start-phase-starting")]
    [InlineData("disabled")]
    [InlineData("transaction-prepared")]
    public async Task P2_050_StateGate_RejectsNotReadyOrDisabled(string variant)
    {
        var lab = await S3Lab.GetAsync();
        var committed = variant switch
        {
            "service-not-ready" => await lab.SeedAsync(variant, lab.V1Package, serviceReady: false),
            "start-phase-starting" => await lab.SeedAsync(variant, lab.V1Package, startPhase: StartPhase.Starting),
            "disabled" => await lab.SeedAsync(variant, lab.V1Package, disabled: true),
            "transaction-prepared" => await lab.SeedAsync(
                variant,
                lab.V1Package,
                serviceReady: false,
                startPhase: null,
                routePublication: RoutePublication.None,
                transactionState: TransactionState.Prepared),
            _ => throw new ArgumentOutOfRangeException(nameof(variant)),
        };

        var resolved = await committed.CreateProvider().ResolveAsync(Neutral);

        Assert.False(resolved.Accepted);
        Assert.Equal(
            variant == "disabled" ? LoadMaterialReasonCodes.PluginDisabled
            : variant == "transaction-prepared" ? LoadMaterialReasonCodes.RecoveryPending
            : LoadMaterialReasonCodes.ServiceNotReady,
            resolved.ReasonCode);
    }

    [Fact]
    public async Task P2_050_NotCommittedPlugin_IsRejected()
    {
        var lab = await S3Lab.GetAsync();
        var root = lab.NewCase("not-committed");
        var storeRoot = Path.Combine(root, "store");
        Directory.CreateDirectory(storeRoot);
        var store = new StateStore(storeRoot);
        store.BootstrapPlugin(Neutral);

        var provider = new CommittedPackageMaterialProvider(
            storeRoot,
            lab.Pki.LoadTrust(lab.Time),
            lab.Time,
            new InMemoryClockHighWater(),
            lab.Policy);
        var resolved = await provider.ResolveAsync(Neutral);

        Assert.False(resolved.Accepted);
        Assert.Equal(LoadMaterialReasonCodes.NotCommitted, resolved.ReasonCode);
    }

    [Fact]
    public async Task P2_050_TombstonedPlugin_IsRejectedByAuthoritativeRead()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("tombstoned", lab.V1Package);
        committed.Store!.TombstonePlugin(Neutral, committed.IndexSequence);

        var resolved = await committed.CreateProvider().ResolveAsync(Neutral);

        Assert.False(resolved.Accepted);
        Assert.Equal(LoadMaterialReasonCodes.StateInvalid, resolved.ReasonCode);
        Assert.Contains("PLUGIN_TOMBSTONED", resolved.Detail);
    }

    [Fact]
    public async Task P2_050_CorruptActiveSnapshot_IsRejectedByAuthoritativeRead()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("corrupt-active", lab.V1Package);
        await File.WriteAllTextAsync(
            Path.Combine(committed.StoreRoot, "plugins", S3Lab.PluginId, "active.json"),
            "{ this is not a snapshot");

        var resolved = await committed.CreateProvider().ResolveAsync(Neutral);

        Assert.False(resolved.Accepted);
        Assert.Equal(LoadMaterialReasonCodes.StateInvalid, resolved.ReasonCode);
    }

    [Fact]
    public async Task P2_050_LeadingFenceWithOlderActive_IsRejected()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("leading-fence", lab.V1Package);
        await lab.CommitSecondVersionAsync(committed, lab.V2Package);

        // The .bak file is the generation-1 snapshot; the fences are already at generation 2.
        var pluginDirectory = Path.Combine(committed.StoreRoot, "plugins", S3Lab.PluginId);
        File.Copy(Path.Combine(pluginDirectory, "active.json.bak"), Path.Combine(pluginDirectory, "active.json"), overwrite: true);

        var resolved = await committed.CreateProvider().ResolveAsync(Neutral);

        Assert.False(resolved.Accepted);
        Assert.Equal(LoadMaterialReasonCodes.StateInvalid, resolved.ReasonCode);
        Assert.Contains("FENCE_LEADING", resolved.Detail);
    }

    [Fact]
    public async Task P2_050_ReplacedStoredPackage_IsRejectedForIdentityMismatch()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("replaced-package", lab.V1Package);
        await File.WriteAllBytesAsync(committed.PackagePath, lab.V2Package);

        var resolved = await committed.CreateProvider().ResolveAsync(Neutral);

        Assert.False(resolved.Accepted);
        Assert.Equal(LoadMaterialReasonCodes.PackageIdentityMismatch, resolved.ReasonCode);
    }

    [Fact]
    public async Task P2_050_ReplacedEntryAssembly_IsRejectedByFileHash()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("replaced-entry", lab.V1Package);
        var entryPath = Path.Combine(committed.VersionDirectory!, S3Lab.EntryRelativeV1.Replace('/', Path.DirectorySeparatorChar));
        var bytes = await File.ReadAllBytesAsync(entryPath);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(entryPath, bytes);

        var resolved = await committed.CreateProvider().ResolveAsync(Neutral);

        Assert.False(resolved.Accepted);
        Assert.Equal(LoadMaterialReasonCodes.FileHashMismatch, resolved.ReasonCode);
    }

    [Fact]
    public async Task P2_050_ReplacedPrivateAssembly_IsRejectedByFileHash()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("replaced-private", lab.V1Package);
        var helperPath = Path.Combine(committed.VersionDirectory!, S3Lab.PrivateRelative.Replace('/', Path.DirectorySeparatorChar));
        var bytes = await File.ReadAllBytesAsync(helperPath);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(helperPath, bytes);

        var resolved = await committed.CreateProvider().ResolveAsync(Neutral);

        Assert.False(resolved.Accepted);
        Assert.Equal(LoadMaterialReasonCodes.FileHashMismatch, resolved.ReasonCode);
    }

    [Fact]
    public async Task P2_050_ExtraFileInVersionDirectory_IsRejected()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("extra-file", lab.V1Package);
        await File.WriteAllTextAsync(
            Path.Combine(committed.VersionDirectory!, "lib", "net10.0", "Extra.Private.dll"),
            "not part of the signed package");

        var resolved = await committed.CreateProvider().ResolveAsync(Neutral);

        Assert.False(resolved.Accepted);
        Assert.Equal(LoadMaterialReasonCodes.VersionDirectoryMismatch, resolved.ReasonCode);
    }

    [Fact]
    public async Task P2_050_MissingPrivateAssemblyInVersionDirectory_IsRejected()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("missing-private", lab.V1Package);
        File.Delete(Path.Combine(committed.VersionDirectory!, S3Lab.PrivateRelative.Replace('/', Path.DirectorySeparatorChar)));

        var resolved = await committed.CreateProvider().ResolveAsync(Neutral);

        Assert.False(resolved.Accepted);
        Assert.Equal(LoadMaterialReasonCodes.VersionDirectoryMismatch, resolved.ReasonCode);
    }

    [Fact]
    public async Task P2_050_ReparsePointInsideVersionDirectory_IsRejected()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("reparse", lab.V1Package);
        var link = Path.Combine(committed.VersionDirectory!, "lib", "net10.0", "joined");
        var target = Path.Combine(committed.Root, "junction-target");
        Directory.CreateDirectory(target);
        if (!TryCreateJunction(link, target))
            return; // Junction creation is environment-dependent; covered by the S2 path suite too.

        var resolved = await committed.CreateProvider().ResolveAsync(Neutral);

        Assert.False(resolved.Accepted);
        Assert.Equal(LoadMaterialReasonCodes.ReparsePoint, resolved.ReasonCode);
    }

    [Fact]
    public async Task P2_050_FileReplacedAfterBytesRead_IsRejectedAtTheExecutionBoundary()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("toctou-boundary", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);

        var entryPath = Path.Combine(committed.VersionDirectory!, S3Lab.EntryRelativeV1.Replace('/', Path.DirectorySeparatorChar));
        var provider = committed.CreateProvider(afterBytesRead: _ =>
        {
            // Deterministic window: the file changes after the verified bytes were read, i.e. while
            // the host was still between "material resolved" and "execute".
            using var stream = new FileStream(entryPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            stream.WriteByte(0x00);
        });

        await using var runtime = new PluginRuntime(provider);
        var result = await runtime.LoadAndStartAsync(Neutral);

        Assert.False(result.Started);
        Assert.Equal(LoadMaterialReasonCodes.FileHashMismatch, result.ReasonCode);
        Assert.Null(runtime.GetState(Neutral));
        Assert.Empty(S3Lab.ReadJournal(committed.JournalDirectory));
    }

    [Fact]
    public async Task P2_050_EntryReplacedDuringInitialize_StillStartsFromTheVerifiedBytes()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("toctou-held-bytes", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);

        var entryPath = Path.Combine(committed.VersionDirectory!, S3Lab.EntryRelativeV1.Replace('/', Path.DirectorySeparatorChar));
        var provider = committed.CreateProvider();
        var material = (await provider.ResolveAsync(Neutral)).Material;
        Assert.NotNull(material);

        Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_TOUCH_ENTRY", entryPath);
        try
        {
            await using var runtime = new PluginRuntime(provider);
            var result = await runtime.LoadAndStartAsync(Neutral);

            // The held verified bytes executed even though the path changed during Initialize.
            Assert.True(result.Started, $"{result.ReasonCode}: {result.Detail}");
            var events = S3Lab.ReadJournal(committed.JournalDirectory);
            Assert.Contains(events, item => item.Event == "entry-touched-during-initialize");
            Assert.Contains(events, item => item.Event == "started" && item.Detail.Contains("v1", StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_TOUCH_ENTRY", null);
        }

        // The next admission sees the changed directory and refuses it.
        var next = await provider.ResolveAsync(Neutral);
        Assert.False(next.Accepted);
        Assert.Equal(LoadMaterialReasonCodes.FileHashMismatch, next.ReasonCode);

        var stale = await provider.ValidateStillCurrentAsync(material!);
        Assert.False(stale.Current);
        Assert.Equal(LoadMaterialReasonCodes.FileHashMismatch, stale.ReasonCode);
    }

    [Fact]
    public async Task P2_050_UpgradeDuringVerification_RefusesToStartTheOldSnapshot()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("upgrade-during-verify", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);

        var inner = committed.CreateProvider();
        var pinned = new PinnedProvider(inner, async () =>
        {
            await lab.CommitSecondVersionAsync(committed, lab.V2Package);
        });

        await using var runtime = new PluginRuntime(pinned);
        var result = await runtime.LoadAndStartAsync(Neutral);

        Assert.False(result.Started);
        Assert.Equal(LoadMaterialReasonCodes.StaleSnapshot, result.ReasonCode);
        Assert.Null(runtime.GetState(Neutral));
        Assert.Empty(S3Lab.ReadJournal(committed.JournalDirectory));

        var current = await committed.CreateProvider().ResolveAsync(Neutral);
        Assert.True(current.Accepted);
        Assert.Equal(S3Lab.V2Version, current.Material!.Version);
    }

    [Fact]
    public async Task P2_050_SharedAssemblyShippedPrivately_IsRejected()
    {
        var lab = await S3Lab.GetAsync();
        var fixtures = await NeutralFixtureBuilder.EnsureAsync();
        var sdkCopy = Path.Combine(AppContext.BaseDirectory, "HIS.Portal.SDK.dll");
        Assert.True(File.Exists(sdkCopy), sdkCopy);

        var work = Path.Combine(lab.NewCase("shared-override"), "pack");
        var manifest = PackageFactory.ManifestJson(
            assembly: S3Lab.EntryRelativeV1,
            type: S3Lab.V1Type,
            routes: [("main", "中性插件测试", "singleton", null)]);
        var unsigned = PackageFactory.CreatePackageFromFiles(
            work,
            manifest,
            [
                (fixtures.V1Entry, S3Lab.EntryRelativeV1),
                (fixtures.V1Private, S3Lab.PrivateRelative),
                (sdkCopy, "lib/net10.0/HIS.Portal.SDK.dll"),
            ],
            S3Lab.PluginId,
            S3Lab.V1Version);
        var signed = await PackageFactory.SignAsync(unsigned, work, lab.Pki.Allowed, issuer: lab.Pki.Root);

        // S1 already rejects a package that ships a host-shared assembly; S3 keeps that fail-closed
        // at the package boundary and the runtime loader repeats the check on the held material.
        var packageRejected = await Assert.ThrowsAsync<InvalidOperationException>(
            () => lab.SeedAsync("shared-override-store", signed));
        Assert.Contains("host-shared assembly", packageRejected.Message);

        var committed = await lab.SeedAsync("shared-override-loader", lab.V1Package);
        var material = (await committed.CreateProvider().ResolveAsync(Neutral)).Material!;
        var sdkBytes = await File.ReadAllBytesAsync(sdkCopy);
        var fabricated = new VerifiedLoadMaterial(
            material.PluginId,
            material.Version,
            material.PackageHash,
            material.ManifestHash,
            material.ManifestJson,
            material.PackagePath,
            material.VersionDirectory,
            material.Generation,
            material.Revision,
            material.SnapshotHash,
            material.TransactionId,
            material.ServiceReady,
            material.RoutePublication,
            material.VerifiedAt,
            material.TrustSequence,
            material.RevocationSequence,
            material.DirectoryFingerprint,
            material.Entry,
            [.. material.Files, new VerifiedLoadFile("lib/net10.0/HIS.Portal.SDK.dll", Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(sdkBytes)), sdkBytes)]);

        await using var runtime = new PluginRuntime(new StaticProvider(fabricated));
        var result = await runtime.LoadAndStartAsync(Neutral);
        Assert.False(result.Started);
        Assert.Equal(LoadMaterialReasonCodes.SharedAssemblyOverride, result.ReasonCode);
    }

    [Fact]
    public async Task P2_050_MissingPrivateDependency_FailsClosedWithoutHostFallback()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("missing-private-material", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);
        var material = (await committed.CreateProvider().ResolveAsync(Neutral)).Material!;

        var files = material.Files
            .Where(file => !file.RelativePath.EndsWith("Neutral.Private.Helper.dll", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var withoutPrivate = new VerifiedLoadMaterial(
            material.PluginId,
            material.Version,
            material.PackageHash,
            material.ManifestHash,
            material.ManifestJson,
            material.PackagePath,
            material.VersionDirectory,
            material.Generation,
            material.Revision,
            material.SnapshotHash,
            material.TransactionId,
            material.ServiceReady,
            material.RoutePublication,
            material.VerifiedAt,
            material.TrustSequence,
            material.RevocationSequence,
            material.DirectoryFingerprint,
            material.Entry,
            files);

        await using var runtime = new PluginRuntime(new StaticProvider(withoutPrivate));
        var result = await runtime.LoadAndStartAsync(Neutral);

        Assert.False(result.Started);
        Assert.Equal(PluginRuntimeReasonCodes.LoadFailed, result.ReasonCode);
        Assert.Contains("not part of the verified package", result.Detail);
        Assert.Empty(S3Lab.ReadJournal(committed.JournalDirectory));
    }

    [Fact]
    public async Task P2_050_StartFailureIsIsolatedToTheFailingPlugin()
    {
        var lab = await S3Lab.GetAsync();
        var otherPackage = await lab.BuildPackageForPluginAsync(S3Lab.OtherPluginId, S3Lab.V1Version);
        var good = await lab.SeedAsync("isolation-good", lab.V1Package);
        var bad = await lab.SeedAsync("isolation-bad", otherPackage, S3Lab.V1Version, S3Lab.OtherPluginId);
        using var journal = lab.UseJournal(good.JournalDirectory);

        var provider = new RoutingProvider(new Dictionary<string, IVerifiedLoadMaterialProvider>(StringComparer.Ordinal)
        {
            [S3Lab.PluginId] = good.CreateProvider(),
            [S3Lab.OtherPluginId] = bad.CreateProvider(),
        });
        await using var runtime = new PluginRuntime(provider);

        var first = await runtime.LoadAndStartAsync(Neutral);
        Assert.True(first.Started, $"{first.ReasonCode}: {first.Detail}");

        Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_START", "1");
        try
        {
            var second = await runtime.LoadAndStartAsync(new PluginId(S3Lab.OtherPluginId));
            Assert.False(second.Started);
            Assert.Equal(PluginRuntimeReasonCodes.StartFailed, second.ReasonCode);
            Assert.Null(runtime.GetState(new PluginId(S3Lab.OtherPluginId)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_START", null);
        }

        Assert.Equal(PluginInstanceState.Started, runtime.GetState(Neutral));
        Assert.Contains(S3Lab.ReadJournal(good.JournalDirectory), item => item.Event == "started");
    }

    [Fact]
    public async Task P2_050_PageHoldAndStopAreMutuallyExclusive()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("hold-vs-stop", lab.V1Package);
        await using var runtime = new PluginRuntime(committed.CreateProvider());
        Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);

        var hold = await runtime.AcquirePageHoldAsync(Neutral);
        var blocked = await runtime.StopAsync(Neutral);
        Assert.False(blocked.Stopped);
        Assert.Equal(PluginRuntimeReasonCodes.PagesHeld, blocked.ReasonCode);
        Assert.Equal(PluginInstanceState.Started, runtime.GetState(Neutral));

        await hold.DisposeAsync();
        await WaitUntilAsync(() => runtime.Diagnostics.Unloads.Count > 0, TimeSpan.FromSeconds(20));
        Assert.Null(runtime.GetState(Neutral));
        Assert.Single(runtime.Diagnostics.Unloads);
    }

    [Fact]
    public async Task P2_050_UnpublishedRouteCannotAcquireAPageHold()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("not-published", lab.V1Package, routePublication: RoutePublication.Publishing);
        await using var runtime = new PluginRuntime(committed.CreateProvider());
        Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await runtime.AcquirePageHoldAsync(Neutral));
    }

    internal static string Describe(Assembly assembly)
    {
        var type = assembly.GetType("Neutral.Private.Helper.PrivateGreeting", throwOnError: true)!;
        return (string)type.GetMethod("Describe", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
    }

    internal static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
                return;
            await Task.Delay(50);
        }

        Assert.True(condition());
    }

    internal static bool TryCreateJunction(string linkPath, string targetPath)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("mklink");
        startInfo.ArgumentList.Add("/J");
        startInfo.ArgumentList.Add(linkPath);
        startInfo.ArgumentList.Add(targetPath);
        using var process = System.Diagnostics.Process.Start(startInfo);
        if (process is null)
            return false;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 && Directory.Exists(linkPath);
    }

    private static void CopyTrustMaterial(TestPki pki, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var name in new[] { "trust-anchors.json", "trust.json", "trust.cms", "revocation.json", "revocation.cms" })
            File.Copy(Path.Combine(pki.Directory, name), Path.Combine(destination, name), overwrite: true);
    }

    private sealed class PinnedProvider(IVerifiedLoadMaterialProvider inner, Func<Task> betweenResolveAndValidate) : IVerifiedLoadMaterialProvider
    {
        private bool _mutated;

        public async ValueTask<LoadMaterialResult> ResolveAsync(PluginId pluginId, CancellationToken cancellationToken = default)
        {
            var resolved = await inner.ResolveAsync(pluginId, cancellationToken);
            if (!_mutated)
            {
                _mutated = true;
                await betweenResolveAndValidate();
            }

            return resolved;
        }

        public ValueTask<LoadMaterialValidation> ValidateStillCurrentAsync(VerifiedLoadMaterial material, CancellationToken cancellationToken = default) =>
            inner.ValidateStillCurrentAsync(material, cancellationToken);
    }

    private sealed class StaticProvider(VerifiedLoadMaterial material) : IVerifiedLoadMaterialProvider
    {
        public ValueTask<LoadMaterialResult> ResolveAsync(PluginId pluginId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(LoadMaterialResult.Accept(material));

        public ValueTask<LoadMaterialValidation> ValidateStillCurrentAsync(VerifiedLoadMaterial candidate, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(LoadMaterialValidation.CurrentState);
    }

    private sealed class RoutingProvider(IReadOnlyDictionary<string, IVerifiedLoadMaterialProvider> providers) : IVerifiedLoadMaterialProvider
    {
        public ValueTask<LoadMaterialResult> ResolveAsync(PluginId pluginId, CancellationToken cancellationToken = default) =>
            providers[pluginId.Value].ResolveAsync(pluginId, cancellationToken);

        public ValueTask<LoadMaterialValidation> ValidateStillCurrentAsync(VerifiedLoadMaterial material, CancellationToken cancellationToken = default) =>
            providers[material.PluginId.Value].ValidateStillCurrentAsync(material, cancellationToken);
    }
}













