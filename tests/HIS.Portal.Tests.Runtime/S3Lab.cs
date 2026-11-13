using System.IO.Compression;
using System.Security.Cryptography;
using HIS.Portal.PackageTool;
using HIS.Portal.Packaging;
using HIS.Portal.Packaging.Trust;
using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;
using HIS.Portal.Updater.Loading;

namespace HIS.Portal.Tests.Runtime;

/// <summary>
/// Isolation lab for the S3 slice. Every run writes only under <see cref="Root"/> (outside the
/// repository): the temporary test PKI, signed neutral packages, NTFS stores, journals, diagnostics
/// and screenshots. Nothing here installs a trust anchor, writes the repository, or claims
/// production trust.
/// </summary>
public sealed class S3Lab
{
    public const string PluginId = "sample.neutral";

    public const string OtherPluginId = "sample.other";

    public const string V1Version = "1.0.0";

    public const string V2Version = "2.0.0";

    public const string V1Assembly = "HIS.Portal.Fixtures.Neutral.V1";

    public const string V2Assembly = "HIS.Portal.Fixtures.Neutral.V2";

    public const string V1Type = "HIS.Portal.Fixtures.Neutral.V1.NeutralPlugin";

    public const string V2Type = "HIS.Portal.Fixtures.Neutral.V2.NeutralPlugin";

    public const string EntryRelativeV1 = "lib/net10.0/HIS.Portal.Fixtures.Neutral.V1.dll";

    public const string EntryRelativeV2 = "lib/net10.0/HIS.Portal.Fixtures.Neutral.V2.dll";

    public const string PrivateRelative = "lib/net10.0/Neutral.Private.Helper.dll";

    private static readonly SemaphoreSlim CreateGate = new(1, 1);
    private static S3Lab? _instance;

    private S3Lab(
        string root,
        string evidenceDirectory,
        TestPki pki,
        FixedTimeProvider time,
        IInstallPolicy policy,
        byte[] v1,
        byte[] v2,
        byte[] v1Revoked,
        byte[] v1ShortLived)
    {
        Root = root;
        EvidenceDirectory = evidenceDirectory;
        Pki = pki;
        Time = time;
        Policy = policy;
        V1Package = v1;
        V2Package = v2;
        V1RevokedPackage = v1Revoked;
        V1ShortLivedPackage = v1ShortLived;
    }

    public string Root { get; }

    public string EvidenceDirectory { get; }

    public TestPki Pki { get; }

    public FixedTimeProvider Time { get; }

    public IInstallPolicy Policy { get; }

    public byte[] V1Package { get; }

    public byte[] V2Package { get; }

    public byte[] V1RevokedPackage { get; }

    public byte[] V1ShortLivedPackage { get; }

    public static async Task<S3Lab> GetAsync()
    {
        if (_instance is not null)
            return _instance;

        await CreateGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _instance ??= await CreateAsync().ConfigureAwait(false);
            return _instance;
        }
        finally
        {
            CreateGate.Release();
        }
    }

    public static string ResolveLabRoot()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("HIS_PORTAL_S3_LAB");
        var root = string.IsNullOrWhiteSpace(fromEnvironment)
            ? Path.Combine(Path.GetTempPath(), "his-portal-s3-tests", DateTime.Now.ToString("yyyyMMdd-HHmmss"))
            : fromEnvironment;
        Directory.CreateDirectory(root);
        return Path.GetFullPath(root);
    }

    public string NewCase(string name)
    {
        var safe = new string(name.Where(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_').ToArray());
        var directory = Path.Combine(Root, "cases", $"{safe}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    /// <summary>Sets the fixture journal directory for the duration of a test (serial collection).</summary>
    public IDisposable UseJournal(string directory)
    {
        Directory.CreateDirectory(directory);
        var previous = Environment.GetEnvironmentVariable("HIS_PORTAL_FIXTURE_STATE_DIR");
        Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_STATE_DIR", directory);
        return new Restore(() => Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_STATE_DIR", previous));
    }

    public static IReadOnlyList<(string Event, string Detail)> ReadJournal(string directory, string pluginId = PluginId)
    {
        var path = Path.Combine(directory, pluginId + ".log");
        if (!File.Exists(path))
            return Array.Empty<(string, string)>();

        var lines = File.ReadAllLines(path);
        var events = new List<(string, string)>();
        foreach (var line in lines)
        {
            var parts = line.Split('\t');
            if (parts.Length >= 2)
                events.Add((parts[1], parts.Length > 2 ? parts[2] : string.Empty));
        }

        return events;
    }

    /// <summary>Creates a store with one committed, started, published neutral version.</summary>
    public async Task<CommittedCase> SeedAsync(
        string name,
        byte[] packageBytes,
        string version = V1Version,
        string pluginId = PluginId,
        Func<PluginStateSnapshot, PluginStateSnapshot>? mutateSnapshot = null,
        Action<StateStore, CommittedCase>? afterCommit = null,
        bool serviceReady = true,
        bool disabled = false,
        StartPhase? startPhase = StartPhase.Started,
        RoutePublication? routePublication = RoutePublication.Published,
        TransactionState transactionState = TransactionState.Committed)
    {
        var root = NewCase(name);
        var storeRoot = Path.Combine(root, "store");
        var caseFiles = new CommittedCase(this, root, storeRoot, pluginId, version);
        Directory.CreateDirectory(storeRoot);
        await caseFiles.WritePackageAsync(packageBytes).ConfigureAwait(false);

        var verifier = CreateVerifier();
        var outcome = await verifier
            .VerifyForImportAsync(PackageVerificationRequest.For(caseFiles.PackagePath))
            .ConfigureAwait(false);
        if (!outcome.Result.Accepted || outcome.Package is null)
            throw new InvalidOperationException($"seed package rejected: {outcome.Result.ReasonCode}: {string.Join("; ", outcome.Result.Diagnostics)}");

        // State bootstrap must happen before the package import creates plugins/<id>/versions:
        // an existing plugin namespace without an index entry is a fail-closed state.
        var store = new StateStore(storeRoot);
        var bootstrap = store.BootstrapPlugin(new PluginId(pluginId));

        var importer = new PackageImporter();
        var imported = await importer
            .ImportAsync(outcome.Package, storeRoot, "s3seed" + Guid.NewGuid().ToString("N")[..8])
            .ConfigureAwait(false);
        if (!imported.Imported || imported.VersionDirectory is null)
            throw new InvalidOperationException($"seed import failed: {imported.ReasonCode}: {string.Join("; ", imported.Diagnostics)}");
        var read = store.ReadAuthoritativeState(new PluginId(pluginId));
        var current = read.Current;
        var signerKeyId = outcome.Result.Signer?.KeyId ?? string.Empty;
        var now = DateTime.UtcNow;

        var next = current with
        {
            Generation = current.Generation + 1,
            Revision = current.Revision + 1,
            CommittedActiveVersion = version,
            CommittedPackageHash = outcome.Package.Identity.PackageHash,
            CommittedManifestHash = outcome.Package.Manifest.Sha256,
            Versions = new Dictionary<string, PluginVersionInfo>(StringComparer.Ordinal)
            {
                [version] = new PluginVersionInfo(PluginVersionState.Active, outcome.Package.Identity.PackageHash, signerKeyId),
            },
            Transaction = new PluginTransactionInfo(
                "txn-s3-" + Guid.NewGuid().ToString("N")[..12],
                transactionState,
                serviceReady,
                startPhase,
                routePublication,
                current.Generation,
                current.Generation + 1,
                null),
            Trust = new PluginTrustInfo(
                long.TryParse(outcome.Result.TrustSequence, out var trustSequence) ? trustSequence : 0,
                long.TryParse(outcome.Result.RevocationSequence, out var revocationSequence) ? revocationSequence : 0,
                outcome.Result.VerifiedAt.UtcDateTime),
            Disabled = disabled,
            UpdatedAt = now,
        };

        if (mutateSnapshot is not null)
            next = mutateSnapshot(next);

        store.Commit(new StateCasRequest
        {
            PluginId = pluginId,
            ExpectedGeneration = current.Generation,
            ExpectedRevision = current.Revision,
            ExpectedTxnId = current.Transaction.Id,
            ExpectedCommittedVersion = ExpectedValue<string?>.MustBeNull,
            ExpectedPackageHash = ExpectedValue<string?>.MustBeNull,
            ExpectedStartPhase = ExpectedValue<string?>.MustBeNull,
            ExpectedRoutePublication = ExpectedValue<string?>.MustBeNull,
            Next = next,
            JournalEvent = JournalEvents.Committed,
        });

        caseFiles.Attach(
            store,
            bootstrap.IndexSequence,
            imported.VersionDirectory,
            outcome.Package.Identity.PackageHash,
            outcome.Package.Manifest.Sha256,
            store.ReadAuthoritativeState(new PluginId(pluginId)).Current);

        afterCommit?.Invoke(store, caseFiles);
        return caseFiles;
    }

    /// <summary>Commits a second version into an existing store (generation +1, old version Retained).</summary>
    public async Task<PluginStateSnapshot> CommitSecondVersionAsync(
        CommittedCase committed,
        byte[] packageBytes,
        string version = V2Version)
    {
        await committed.WritePackageAsync(packageBytes, version).ConfigureAwait(false);
        var verifier = CreateVerifier();
        var outcome = await verifier
            .VerifyForImportAsync(PackageVerificationRequest.For(committed.PackagePathFor(version)))
            .ConfigureAwait(false);
        if (!outcome.Result.Accepted || outcome.Package is null)
            throw new InvalidOperationException($"second package rejected: {outcome.Result.ReasonCode}");

        var imported = await new PackageImporter()
            .ImportAsync(outcome.Package, committed.StoreRoot, "s3next" + Guid.NewGuid().ToString("N")[..8])
            .ConfigureAwait(false);
        if (!imported.Imported || imported.VersionDirectory is null)
            throw new InvalidOperationException($"second import failed: {imported.ReasonCode}");

        var read = committed.Store!.ReadAuthoritativeState(new PluginId(committed.PluginId));
        var current = read.Current;
        var versions = new Dictionary<string, PluginVersionInfo>(StringComparer.Ordinal);
        foreach (var (key, value) in current.Versions)
            versions[key] = key == current.CommittedActiveVersion ? value with { State = PluginVersionState.Retained } : value;
        versions[version] = new PluginVersionInfo(PluginVersionState.Active, outcome.Package.Identity.PackageHash, outcome.Result.Signer?.KeyId);

        var next = current with
        {
            Generation = current.Generation + 1,
            Revision = current.Revision + 1,
            CommittedActiveVersion = version,
            CommittedPackageHash = outcome.Package.Identity.PackageHash,
            CommittedManifestHash = outcome.Package.Manifest.Sha256,
            PreviousGoodVersion = current.CommittedActiveVersion,
            Versions = versions,
            Transaction = new PluginTransactionInfo(
                "txn-s3-" + Guid.NewGuid().ToString("N")[..12],
                TransactionState.Committed,
                true,
                StartPhase.Started,
                RoutePublication.Published,
                current.Generation,
                current.Generation + 1,
                null),
            UpdatedAt = DateTime.UtcNow,
        };

        committed.Store.Commit(new StateCasRequest
        {
            PluginId = committed.PluginId,
            ExpectedGeneration = current.Generation,
            ExpectedRevision = current.Revision,
            ExpectedTxnId = current.Transaction.Id,
            ExpectedCommittedVersion = ExpectedValue<string?>.EqualTo(current.CommittedActiveVersion),
            ExpectedPackageHash = ExpectedValue<string?>.EqualTo(current.CommittedPackageHash),
            ExpectedStartPhase = ExpectedValue<string?>.EqualTo(current.Transaction.StartPhase?.ToString()),
            ExpectedRoutePublication = ExpectedValue<string?>.EqualTo(current.Transaction.RoutePublication?.ToString()),
            Next = next,
            JournalEvent = JournalEvents.Committed,
        });

        var snapshot = committed.Store.ReadAuthoritativeState(new PluginId(committed.PluginId)).Current;
        committed.UpdateSnapshot(snapshot);
        return snapshot;
    }

    /// <summary>Builds an additional signed neutral package for a second plugin id (isolation tests).</summary>
    public async Task<byte[]> BuildPackageForPluginAsync(
        string pluginId,
        string version,
        IReadOnlyList<string>? capabilities = null,
        bool acceptsExternalOpen = false,
        IReadOnlyList<(string Id, string? Min, string? Max)>? dependencies = null)
    {
        var fixtures = await NeutralFixtureBuilder.EnsureAsync().ConfigureAwait(false);
        return await BuildPackageAsync(
            fixtures.V1Entry,
            fixtures.V1Private,
            V1Assembly,
            V1Type,
            pluginId,
            version,
            Pki,
            capabilities: capabilities,
            acceptsExternalOpen: acceptsExternalOpen,
            dependencies: dependencies).ConfigureAwait(false);
    }

    public PackageVerifier CreateVerifier(
        ITimeProvider? time = null,
        IInstallPolicy? policy = null,
        TrustMaterial? trust = null,
        IDependencyCatalog? dependencies = null)
    {
        var clock = time ?? Time;
        return new PackageVerifier(
            trust ?? Pki.LoadTrust(clock),
            clock,
            new InMemoryClockHighWater(),
            policy ?? Policy,
            dependencyCatalog: dependencies,
            host: HostCompatibility.S1TestHost);
    }

    /// <summary>
    /// Creates the neutral S4 session used by the S3 regression harness. S3 pages are only admitted
    /// while an authenticated, unlocked session exists; the S3 tests are layered on that S4 rule
    /// instead of disabling it.
    /// </summary>
    public static HIS.Portal.Runtime.Sessions.RuntimeSessionManager CreateTestSessionManager()
    {
        var sessions = new HIS.Portal.Runtime.Sessions.RuntimeSessionManager();
        sessions.Begin(new HIS.Portal.Runtime.Sessions.SessionPrincipal
        {
            SubjectId = "subject-neutral-regression",
            OrganizationId = "org-neutral",
            DepartmentId = "dept-neutral",
            DisplayName = "中性测试用户",
            JobTitles = ["neutral.tester"],
            ApprovedScopes = new HashSet<string>(StringComparer.Ordinal)
            {
                "sample.neutral.open",
                "sample.other.open",
                "notifications.publish",
                "events.publish",
            },
            PolicyVersion = "neutral-policy-v1",
        });
        return sessions;
    }

    /// <summary>Runtime factory that seeds the neutral regression session.</summary>
    public static PluginRuntime NewRuntime(
        IVerifiedLoadMaterialProvider provider,
        PluginRuntimeDiagnostics? diagnostics = null,
        PluginRuntimeOptions? options = null,
        bool autoStopOnLastPageRelease = true)
        => new(provider, diagnostics, options, CreateTestSessionManager())
        {
            AutoStopOnLastPageRelease = autoStopOnLastPageRelease,
        };

    private static async Task<S3Lab> CreateAsync()
    {
        var root = ResolveLabRoot();
        var evidence = Path.Combine(root, "evidence");
        Directory.CreateDirectory(evidence);

        var baseDirectory = AppContext.BaseDirectory;
        var runtimeConfig = Directory.EnumerateFiles(baseDirectory, "*.runtimeconfig.json").FirstOrDefault();
        var depsFile = Directory.EnumerateFiles(baseDirectory, "*.deps.json").FirstOrDefault();
        if (runtimeConfig is not null)
            Environment.SetEnvironmentVariable("HIS_PORTAL_TOOL_RUNTIMECONFIG", runtimeConfig);
        if (depsFile is not null)
            Environment.SetEnvironmentVariable("HIS_PORTAL_TOOL_DEPSFILE", depsFile);

        var pki = TestPki.Create(Path.Combine(root, "pki"));
        var time = new FixedTimeProvider(pki.Now);
        var policy = new AllowListInstallPolicy("s3-test-policy", [PluginId, OtherPluginId]);
        var fixtures = await NeutralFixtureBuilder.EnsureAsync().ConfigureAwait(false);

        var v1 = await BuildPackageAsync(fixtures.V1Entry, fixtures.V1Private, V1Assembly, V1Type, PluginId, V1Version, pki).ConfigureAwait(false);
        var v2 = await BuildPackageAsync(fixtures.V2Entry, fixtures.V2Private, V2Assembly, V2Type, PluginId, V2Version, pki).ConfigureAwait(false);
        var v1Revoked = await BuildPackageAsync(fixtures.V1Entry, fixtures.V1Private, V1Assembly, V1Type, PluginId, V1Version, pki, pki.Revoked).ConfigureAwait(false);
        var v1ShortLived = await BuildPackageAsync(fixtures.V1Entry, fixtures.V1Private, V1Assembly, V1Type, PluginId, V1Version, pki, pki.ShortLived).ConfigureAwait(false);

        return new S3Lab(root, evidence, pki, time, policy, v1, v2, v1Revoked, v1ShortLived);
    }

    private static async Task<byte[]> BuildPackageAsync(
        string entryAssembly,
        string privateAssembly,
        string assemblyName,
        string entryType,
        string pluginId,
        string version,
        TestPki pki,
        System.Security.Cryptography.X509Certificates.X509Certificate2? signer = null,
        IReadOnlyList<string>? capabilities = null,
        bool acceptsExternalOpen = false,
        IReadOnlyList<(string Id, string? Min, string? Max)>? dependencies = null)
    {
        var entryRelative = $"lib/net10.0/{assemblyName}.dll";
        var manifest = PackageFactory.ManifestJson(
            id: pluginId,
            version: version,
            assembly: entryRelative,
            type: entryType,
            capabilities: capabilities ?? [],
            routes: [("main", "中性插件测试", "singleton", null)],
            displayName: "中性插件测试",
            acceptsExternalOpen: acceptsExternalOpen,
            dependencies: dependencies);
        var work = Path.Combine(pki.Directory, "pack-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var package = PackageFactory.CreatePackageFromFiles(
            work,
            manifest,
            [(entryAssembly, entryRelative), (privateAssembly, PrivateRelative)],
            pluginId,
            version);
        return await PackageFactory.SignAsync(package, work, signer ?? pki.Allowed, issuer: pki.Root).ConfigureAwait(false);
    }

    private sealed class Restore(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}

/// <summary>One committed store used by a test, with the provider factory bound to the lab PKI.</summary>
public sealed class CommittedCase
{
    public CommittedCase(S3Lab lab, string root, string storeRoot, string pluginId, string version)
    {
        Lab = lab;
        Root = root;
        StoreRoot = storeRoot;
        PluginId = pluginId;
        Version = version;
        JournalDirectory = Path.Combine(root, "journal");
        Directory.CreateDirectory(JournalDirectory);
    }

    public S3Lab Lab { get; }

    public string Root { get; }

    public string StoreRoot { get; }

    public string PluginId { get; }

    public string Version { get; }

    public string JournalDirectory { get; }

    public StateStore? Store { get; private set; }

    public long IndexSequence { get; private set; }

    public string? VersionDirectory { get; private set; }

    public string PackageHash { get; private set; } = string.Empty;

    public string ManifestHash { get; private set; } = string.Empty;

    public PluginStateSnapshot? Snapshot { get; private set; }

    public string PackagePath => PackagePathFor(Version);

    public string PackagePathFor(string version) =>
        Path.Combine(StoreRoot, "packages", PluginId, version + ".nupkg");

    public string VersionDirectoryFor(string version) =>
        Path.Combine(StoreRoot, "plugins", PluginId, "versions", version);

    internal void Attach(
        StateStore store,
        long indexSequence,
        string versionDirectory,
        string packageHash,
        string manifestHash,
        PluginStateSnapshot snapshot)
    {
        Store = store;
        IndexSequence = indexSequence;
        VersionDirectory = versionDirectory;
        PackageHash = packageHash;
        ManifestHash = manifestHash;
        Snapshot = snapshot;
    }

    internal void UpdateSnapshot(PluginStateSnapshot snapshot) => Snapshot = snapshot;

    internal async Task WritePackageAsync(byte[] bytes, string? version = null)
    {
        var path = PackagePathFor(version ?? Version);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes).ConfigureAwait(false);
    }

    public HIS.Portal.Updater.Loading.CommittedPackageMaterialProvider CreateProvider(
        ITimeProvider? time = null,
        IInstallPolicy? policy = null,
        string? trustDirectory = null,
        Action<string>? afterBytesRead = null,
        bool noPolicy = false)
    {
        var clock = time ?? Lab.Time;
        var directory = trustDirectory ?? Lab.Pki.Directory;
        var trust = trustDirectory is null
            ? Lab.Pki.LoadTrust(clock)
            : HIS.Portal.Packaging.Trust.TrustMaterialLoader.Load(
                new HIS.Portal.Packaging.Trust.TrustMaterialFiles(
                    Path.Combine(directory, "trust-anchors.json"),
                    Path.Combine(directory, "trust.json"),
                    Path.Combine(directory, "trust.cms"),
                    Path.Combine(directory, "revocation.json"),
                    Path.Combine(directory, "revocation.cms")),
                clock);
        var provider = new HIS.Portal.Updater.Loading.CommittedPackageMaterialProvider(
            StoreRoot,
            trust,
            clock,
            new HIS.Portal.Packaging.Trust.InMemoryClockHighWater(),
            noPolicy ? null : policy ?? Lab.Policy,
            HIS.Portal.Packaging.HostCompatibility.S1TestHost)
        {
            AfterBytesRead = afterBytesRead,
        };
        return provider;
    }
}



