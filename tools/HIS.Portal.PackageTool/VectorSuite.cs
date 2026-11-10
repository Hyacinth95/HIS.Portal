using System.Text;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using HIS.Portal.Packaging;
using HIS.Portal.Packaging.Trust;
using HIS.Portal.SDK.Manifest;
using HIS.Portal.SDK.Packaging;

namespace HIS.Portal.PackageTool;

/// <summary>Fixed, injectable verification clock used by the vectors and tests.</summary>
public sealed class FixedTimeProvider : ITimeProvider
{
    public FixedTimeProvider(DateTimeOffset utcNow)
    {
        UtcNow = utcNow;
    }

    public DateTimeOffset UtcNow { get; set; }
}

/// <summary>Catalog stub for the dependency vectors (S2/S3 own the real installed catalog).</summary>
public sealed class InMemoryDependencyCatalog : IDependencyCatalog
{
    private readonly Dictionary<string, string> _versions;
    private readonly Dictionary<string, IReadOnlyList<PluginDependency>> _graph;

    public InMemoryDependencyCatalog(
        IReadOnlyDictionary<string, string>? versions = null,
        IReadOnlyDictionary<string, IReadOnlyList<PluginDependency>>? graph = null)
    {
        _versions = versions is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(versions, StringComparer.OrdinalIgnoreCase);
        _graph = graph is null
            ? new Dictionary<string, IReadOnlyList<PluginDependency>>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, IReadOnlyList<PluginDependency>>(graph, StringComparer.OrdinalIgnoreCase);
    }

    public bool TryGetInstalledVersion(string pluginId, out string version) =>
        _versions.TryGetValue(pluginId, out version!);

    public IReadOnlyList<PluginDependency> GetDependencies(string pluginId) =>
        _graph.TryGetValue(pluginId, out var dependencies) ? dependencies : Array.Empty<PluginDependency>();
}

/// <summary>Mutable inputs for one vector; <see cref="Configure"/> may replace any of them.</summary>
public sealed class VectorContext
{
    public VectorContext(TestPki pki, DateTimeOffset verificationTime)
    {
        Pki = pki;
        VerificationTime = verificationTime;
        Time = new FixedTimeProvider(verificationTime);
        Clock = new InMemoryClockHighWater();
    }

    public TestPki Pki { get; }

    public DateTimeOffset VerificationTime { get; }

    public ITimeProvider Time { get; set; }

    public InMemoryClockHighWater Clock { get; set; }

    public IInstallPolicy? Policy { get; set; } = new AllowListInstallPolicy(
        "s1-test-policy",
        ["sample.neutral", "sample.other", "sample.cycle.a"]);

    public IDependencyCatalog? Catalog { get; set; }

    public HostCompatibility Host { get; set; } = HostCompatibility.S1TestHost;

    public PackagePolicy PackagePolicy { get; set; } = PackagePolicy.TestDefault;

    public PackageVerificationPurpose Purpose { get; set; }

    public string? CurrentVersion { get; set; }

    public long TrustHighWater { get; set; }

    public long RevocationHighWater { get; set; }

    /// <summary>Overrides the default loaded trust material when set.</summary>
    public TrustMaterial? Material { get; set; }
}

/// <summary>One signature vector: a package file plus the exact context and expectation.</summary>
public sealed record VectorCase(
    string Id,
    string File,
    string Description,
    bool ExpectedAccepted,
    string? ExpectedReasonCode,
    DateTimeOffset VerificationTime,
    PackageVerificationPurpose Purpose = PackageVerificationPurpose.NewActivation,
    Action<VectorContext>? Configure = null);

/// <summary>Observed outcome of one vector.</summary>
public sealed record VectorCaseResult(
    string Id,
    string File,
    string Description,
    bool ExpectedAccepted,
    string? ExpectedReasonCode,
    bool Accepted,
    string? ReasonCode,
    string? PackageHash,
    string? SignerKeyId,
    string VerificationTime,
    string Purpose,
    bool Pass,
    IReadOnlyList<string> Diagnostics)
{
    public string Decision => Accepted ? "ACCEPT" : "REJECT";

    public string ExpectedDecision => ExpectedAccepted ? "ACCEPT" : "REJECT";
}

/// <summary>
/// P2-030 vector matrix: a neutral package signed with an isolated test PKI, then mutated into
/// every required negative case (unsigned, bad signature, tampered content, non-allowed publisher,
/// revoked, expired, stale revocation, rogue root) plus the revocation/time/policy/manifest and
/// container cases. Nothing here touches the OS trust store or the network.
/// </summary>
public sealed class VectorSuite
{
    private readonly string _directory;
    private readonly List<VectorCase> _cases = [];

    private VectorSuite(string directory, TestPki pki)
    {
        _directory = directory;
        Pki = pki;
    }

    public TestPki Pki { get; }

    public IReadOnlyList<VectorCase> Cases => _cases;

    public string PackagesDirectory => Path.Combine(_directory, "packages");

    public static async Task<VectorSuite> BuildAsync(string directory, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(directory);
        var pkiDirectory = Path.Combine(directory, "pki");
        var pki = TestPki.Create(pkiDirectory);
        var suite = new VectorSuite(directory, pki);
        await suite.BuildCasesAsync(cancellationToken).ConfigureAwait(false);
        return suite;
    }

    public async Task<IReadOnlyList<VectorCaseResult>> RunAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<VectorCaseResult>(_cases.Count);
        foreach (var testCase in _cases)
        {
            var context = new VectorContext(Pki, testCase.VerificationTime) { Purpose = testCase.Purpose };
            testCase.Configure?.Invoke(context);

            var material = context.Material ?? Pki.LoadTrust(context.Time, context.TrustHighWater, context.RevocationHighWater);
            var verifier = new PackageVerifier(
                material,
                context.Time,
                context.Clock,
                context.Policy,
                context.Catalog,
                context.Host,
                context.PackagePolicy);

            var packagePath = Path.Combine(PackagesDirectory, testCase.File);
            var request = new PackageVerificationRequest(packagePath, context.CurrentVersion, context.Purpose);

            PackageVerificationResult result;
            try
            {
                result = await verifier.VerifyAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                result = PackageVerificationResult.Reject(
                    "HarnessError",
                    context.VerificationTime,
                    [ex.ToString()]);
            }

            var pass = result.Accepted == testCase.ExpectedAccepted;
            if (pass && !testCase.ExpectedAccepted)
            {
                pass = string.Equals(result.ReasonCode, testCase.ExpectedReasonCode, StringComparison.Ordinal);
            }

            results.Add(new VectorCaseResult(
                testCase.Id,
                testCase.File,
                testCase.Description,
                testCase.ExpectedAccepted,
                testCase.ExpectedReasonCode,
                result.Accepted,
                result.ReasonCode,
                result.Package?.PackageHash,
                result.Signer?.KeyId,
                testCase.VerificationTime.ToString("O"),
                testCase.Purpose.ToString(),
                pass,
                result.Diagnostics));
        }

        return results;
    }

    /// <summary>Writes the vector metadata (no secrets) next to the packages.</summary>
    public void WriteManifest(string path)
    {
        var dto = new
        {
            generatedAt = DateTimeOffset.UtcNow,
            pki = new
            {
                rootThumbprint = Pki.Root.Thumbprint,
                rootSpkiSha256 = TestPki.SpkiHex(Pki.Root),
                allowedPublisherKeyId = TestPki.SpkiKeyId(Pki.Allowed),
                revokedSerial = Convert.ToHexString(Pki.Revoked.SerialNumberBytes.Span),
                trustSequence = Pki.TrustSequence,
                revocationSequence = Pki.RevocationSequence,
                revocationNextUpdate = Pki.Now.AddDays(7),
                trustNextUpdate = Pki.Now.AddDays(180),
                shortLivedNotAfter = Pki.ShortLived.NotAfter.ToUniversalTime(),
            },
            vectors = _cases.Select(testCase => new
            {
                id = testCase.Id,
                file = testCase.File,
                description = testCase.Description,
                expectedDecision = testCase.ExpectedAccepted ? "ACCEPT" : "REJECT",
                expectedReasonCode = testCase.ExpectedReasonCode,
                verificationTime = testCase.VerificationTime,
                purpose = testCase.Purpose.ToString(),
                packagePath = Path.Combine(PackagesDirectory, testCase.File),
                packageSha256 = File.Exists(Path.Combine(PackagesDirectory, testCase.File))
                    ? PackageFactory.Sha256File(Path.Combine(PackagesDirectory, testCase.File))
                    : null,
            }).ToArray(),
            limitations = new[]
            {
                "Certificates are temporary test material generated in the isolation lab; nothing is written to an OS trust store.",
                "Expiry and stale-revocation vectors use an injected verification clock; real wall-clock time is not advanced.",
                "No RFC3161 timestamp is used; offline grace policy is not implemented in S1.",
                "This is engineering acceptance of the S1 verifier, not a production PKI or RG-4 approval.",
            },
        };

        File.WriteAllText(
            path,
            JsonSerializer.Serialize(dto, new JsonSerializerOptions
            {
                WriteIndented = true,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            }));
    }

    private async Task BuildCasesAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(PackagesDirectory);
        var work = Path.Combine(_directory, "work");
        Directory.CreateDirectory(work);
        var now = Pki.Now;
        var baseManifest = PackageFactory.ManifestJson();
        var basePayload = PackageFactory.NeutralAssemblyBytes("valid");

        var basePackage = PackageFactory.CreatePackage(work, baseManifest, basePayload);
        var signedAllowed = await PackageFactory.SignAsync(basePackage, work, Pki.Allowed, Pki.Root, cancellationToken)
            .ConfigureAwait(false);

        Write("valid", signedAllowed);
        Add("valid", "valid.nupkg", "allowed publisher, trusted test chain, fresh signed revocation policy", true, null);

        var extensionManifest = PackageFactory.ManifestJson(
            extraRootFields: new Dictionary<string, string> { ["x-lab-note"] = "diagnostic only" });
        var extensionSigned = await SignAsync(
            PackageFactory.CreatePackage(work, extensionManifest, PackageFactory.NeutralAssemblyBytes("extension")),
            Pki.Allowed,
            cancellationToken).ConfigureAwait(false);
        Write("x-extension", extensionSigned);
        Add("x-extension", "x-extension.nupkg", "unknown x- field is accepted as diagnostics only", true, null);

        var unsigned = PackageFactory.CreatePackage(work, baseManifest, basePayload);
        Write("unsigned", unsigned);
        Add("unsigned", "unsigned.nupkg", "package has no .signature.p7s", false, PackageReasonCodes.Unsigned);

        var badSignature = PackageFactory.CorruptSignature(signedAllowed);
        Write("bad-signature", badSignature);
        Add("bad-signature", "bad-signature.nupkg", "CMS signature bytes corrupted after signing", false, PackageReasonCodes.SignatureInvalid);

        var tampered = PackageFactory.TamperPayload(signedAllowed);
        Write("content-tampered", tampered);
        Add("content-tampered", "content-tampered.nupkg", "payload changed after signing", false, PackageReasonCodes.IntegrityInvalid);

        var other = await SignAsync(
            PackageFactory.CreatePackage(work, baseManifest, PackageFactory.NeutralAssemblyBytes("other")),
            Pki.Other,
            cancellationToken).ConfigureAwait(false);
        Write("other-publisher", other);
        Add("other-publisher", "other-publisher.nupkg", "valid signature from a publisher outside the pin allow-list", false, PackageReasonCodes.PinMismatch);

        var revoked = await SignAsync(
            PackageFactory.CreatePackage(work, baseManifest, PackageFactory.NeutralAssemblyBytes("revoked")),
            Pki.Revoked,
            cancellationToken).ConfigureAwait(false);
        Write("revoked", revoked);
        Add("revoked", "revoked.nupkg", "signer serial is listed in the signed revocation table", false, PackageReasonCodes.RevocationKnown);

        var shortLived = await SignAsync(
            PackageFactory.CreatePackage(work, baseManifest, PackageFactory.NeutralAssemblyBytes("expired")),
            Pki.ShortLived,
            cancellationToken).ConfigureAwait(false);
        Write("expired", shortLived);
        Add(
            "expired",
            "expired.nupkg",
            "injected clock is past the signer certificate NotAfter",
            false,
            PackageReasonCodes.CertificateTimeInvalid,
            Pki.ShortLived.NotAfter.AddHours(1));

        Write("revocation-stale", signedAllowed);
        Add(
            "revocation-stale",
            "revocation-stale.nupkg",
            "injected clock is past the revocation nextUpdate",
            false,
            PackageReasonCodes.RevocationStale,
            now.AddDays(8));

        var rogue = await SignAsync(
            PackageFactory.CreatePackage(work, baseManifest, PackageFactory.NeutralAssemblyBytes("rogue")),
            Pki.Rogue,
            cancellationToken).ConfigureAwait(false);
        Write("rogue-root", rogue);
        Add("rogue-root", "rogue-root.nupkg", "valid CMS from a self-signed publisher outside the pinned root", false, PackageReasonCodes.ChainUntrusted);

        Write("retired-key", await SignAsync(
            PackageFactory.CreatePackage(work, baseManifest, PackageFactory.NeutralAssemblyBytes("retired")),
            Pki.Retired,
            cancellationToken).ConfigureAwait(false));
        Add("retired-key", "retired-key.nupkg", "retired key must not be used for a new activation", false, PackageReasonCodes.KeyRetired);

        Write("retained-retired", File.ReadAllBytes(Path.Combine(PackagesDirectory, "retired-key.nupkg")));
        Add(
            "retained-retired",
            "retained-retired.nupkg",
            "retired but unrevoked key may re-verify an already retained version",
            true,
            null,
            now,
            PackageVerificationPurpose.RetainedReverification);

        var manifestInvalid = PackageFactory.CreatePackage(
            work,
            PackageFactory.ManifestJson(extraRootFields: new Dictionary<string, string> { ["vendor"] = "unexpected" }),
            PackageFactory.NeutralAssemblyBytes("manifest-invalid"));
        Write("manifest-invalid", await SignAsync(manifestInvalid, Pki.Allowed, cancellationToken).ConfigureAwait(false));
        Add("manifest-invalid", "manifest-invalid.nupkg", "unknown manifest field is rejected", false, PackageReasonCodes.ManifestInvalid);

        var manifestTraversal = PackageFactory.CreatePackage(
            work,
            PackageFactory.ManifestJson(assembly: "../escape/Sample.Neutral.dll"),
            PackageFactory.NeutralAssemblyBytes("manifest-traversal"));
        Write("manifest-traversal", await SignAsync(manifestTraversal, Pki.Allowed, cancellationToken).ConfigureAwait(false));
        Add("manifest-traversal", "manifest-traversal.nupkg", "manifest entry path traversal is rejected", false, PackageReasonCodes.ManifestInvalid);

        var hostIncompatible = PackageFactory.CreatePackage(
            work,
            PackageFactory.ManifestJson(minHostVersion: "9.0.0", maxHostVersion: "9.1.0"),
            PackageFactory.NeutralAssemblyBytes("host-incompatible"));
        Write("host-incompatible", await SignAsync(hostIncompatible, Pki.Allowed, cancellationToken).ConfigureAwait(false));
        Add("host-incompatible", "host-incompatible.nupkg", "manifest host range excludes the host", false, PackageReasonCodes.HostOrSdkIncompatible);

        var dependencyMissing = PackageFactory.CreatePackage(
            work,
            PackageFactory.ManifestJson(dependencies: [("sample.absent", "1.0.0", "2.0.0")]),
            PackageFactory.NeutralAssemblyBytes("dependency-missing"));
        Write("dependency-missing", await SignAsync(dependencyMissing, Pki.Allowed, cancellationToken).ConfigureAwait(false));
        Add(
            "dependency-missing",
            "dependency-missing.nupkg",
            "required dependency is not installed",
            false,
            PackageReasonCodes.DependencyMissing,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.Catalog = new InMemoryDependencyCatalog());

        var dependencyCycle = PackageFactory.CreatePackage(
            work,
            PackageFactory.ManifestJson(dependencies: [("sample.cycle.a", "1.0.0", "2.0.0")]),
            PackageFactory.NeutralAssemblyBytes("dependency-cycle"));
        Write("dependency-cycle", await SignAsync(dependencyCycle, Pki.Allowed, cancellationToken).ConfigureAwait(false));
        Add(
            "dependency-cycle",
            "dependency-cycle.nupkg",
            "dependency graph contains a cycle back to the plugin",
            false,
            PackageReasonCodes.DependencyCycle,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.Catalog = new InMemoryDependencyCatalog(
                new Dictionary<string, string> { ["sample.cycle.a"] = "1.0.0" },
                new Dictionary<string, IReadOnlyList<PluginDependency>>
                {
                    ["sample.cycle.a"] = [new PluginDependency("sample.neutral", "1.0.0", "2.0.0")],
                }));

        Write("policy-denied", signedAllowed);
        Add(
            "policy-denied",
            "policy-denied.nupkg",
            "site install policy does not allow this plugin id",
            false,
            PackageReasonCodes.PolicyDenied,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.Policy = new AllowListInstallPolicy("deny-list", ["sample.other"]));

        Write("policy-missing", signedAllowed);
        Add(
            "policy-missing",
            "policy-missing.nupkg",
            "no install policy is configured, so the verifier fails closed",
            false,
            PackageReasonCodes.PolicyDenied,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.Policy = null);

        Write("downgrade-denied", signedAllowed);
        Add(
            "downgrade-denied",
            "downgrade-denied.nupkg",
            "downgrade is denied without an explicit policy allowance",
            false,
            PackageReasonCodes.PolicyDenied,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.CurrentVersion = "2.0.0");

        // Revocation variants that need a different signed revocation table.
        var keyIdRevocation = Pki.DefaultRevocation(entries:
        [
            new RevocationEntry(RevocationKind.KeyId, TestPki.SpkiKeyId(Pki.Revoked), "keyCompromise", now.AddHours(-1)),
        ]);
        var keyIdPaths = WriteCaseRevocation("keyid-revoked", keyIdRevocation);
        Write("keyid-revoked", revoked);
        Add(
            "keyid-revoked",
            "keyid-revoked.nupkg",
            "revocation entry of kind keyId matches the signer",
            false,
            PackageReasonCodes.RevocationKnown,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.Material = LoadMaterial("keyid-revoked", revocationJson: keyIdPaths.RevocationJson, revocationCms: keyIdPaths.RevocationCms));

        var packageHashPackage = await SignAsync(
            PackageFactory.CreatePackage(work, baseManifest, PackageFactory.NeutralAssemblyBytes("package-hash-revoked")),
            Pki.Allowed,
            cancellationToken).ConfigureAwait(false);
        Write("packagehash-revoked", packageHashPackage);
        var packageHash = PackageFactory.Sha256File(Path.Combine(PackagesDirectory, "packagehash-revoked.nupkg"));
        var packageHashRevocation = Pki.DefaultRevocation(entries:
        [
            new RevocationEntry(RevocationKind.PackageHash, packageHash, "malware", now.AddHours(-1)),
        ]);
        var packageHashPaths = WriteCaseRevocation("packagehash-revoked", packageHashRevocation);
        Add(
            "packagehash-revoked",
            "packagehash-revoked.nupkg",
            "revocation entry of kind packageHash matches the verified package hash",
            false,
            PackageReasonCodes.RevocationKnown,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.Material = LoadMaterial("packagehash-revoked", revocationJson: packageHashPaths.RevocationJson, revocationCms: packageHashPaths.RevocationCms));

        Write("revocation-missing", signedAllowed);
        Add(
            "revocation-missing",
            "revocation-missing.nupkg",
            "revocation table is absent, so a new activation is refused",
            false,
            PackageReasonCodes.RevocationMissing,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.Material = LoadMaterial("revocation-missing", omitRevocation: true));

        var revocationBadSignature = WriteCaseRevocationSignedWithRogue("revocation-signature-invalid");
        Write("revocation-signature-invalid", signedAllowed);
        Add(
            "revocation-signature-invalid",
            "revocation-signature-invalid.nupkg",
            "revocation table is signed outside the configured anchors",
            false,
            PackageReasonCodes.RevocationMissing,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.Material = LoadMaterial(
                "revocation-signature-invalid",
                revocationJson: revocationBadSignature.RevocationJson,
                revocationCms: revocationBadSignature.RevocationCms));

        var revocationExpired = Pki.DefaultRevocation(generatedAt: now.AddDays(-8), nextUpdate: now.AddDays(-1));
        var revocationExpiredPaths = WriteCaseRevocation("revocation-expired", revocationExpired);
        Write("revocation-expired", signedAllowed);
        Add(
            "revocation-expired",
            "revocation-expired.nupkg",
            "revocation nextUpdate is already past",
            false,
            PackageReasonCodes.RevocationStale,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.Material = LoadMaterial("revocation-expired", revocationJson: revocationExpiredPaths.RevocationJson, revocationCms: revocationExpiredPaths.RevocationCms));

        var revocationFuture = Pki.DefaultRevocation(generatedAt: now.AddDays(2));
        var revocationFuturePaths = WriteCaseRevocation("revocation-generated-future", revocationFuture);
        Write("revocation-generated-future", signedAllowed);
        Add(
            "revocation-generated-future",
            "revocation-generated-future.nupkg",
            "revocation generatedAt is in the future",
            false,
            PackageReasonCodes.RevocationStale,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.Material = LoadMaterial("revocation-generated-future", revocationJson: revocationFuturePaths.RevocationJson, revocationCms: revocationFuturePaths.RevocationCms));

        Write("revocation-sequence-rollback", signedAllowed);
        Add(
            "revocation-sequence-rollback",
            "revocation-sequence-rollback.nupkg",
            "revocation sequence is below the persisted high-water mark",
            false,
            PackageReasonCodes.RevocationStale,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.RevocationHighWater = Pki.RevocationSequence + 1);

        Write("trust-sequence-rollback", signedAllowed);
        Add(
            "trust-sequence-rollback",
            "trust-sequence-rollback.nupkg",
            "trust sequence is below the persisted high-water mark",
            false,
            PackageReasonCodes.TrustStale,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.TrustHighWater = Pki.TrustSequence + 1);

        var trustExpired = Pki.DefaultTrust(generatedAt: now.AddDays(-8), nextUpdate: now.AddDays(-1));
        var trustExpiredPaths = WriteCaseTrust("trust-expired", trustExpired);
        Write("trust-expired", signedAllowed);
        Add(
            "trust-expired",
            "trust-expired.nupkg",
            "trust nextUpdate is already past",
            false,
            PackageReasonCodes.TrustStale,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.Material = LoadMaterial("trust-expired", trustJson: trustExpiredPaths.TrustJson, trustCms: trustExpiredPaths.TrustCms));

        var trustBadSignature = WriteCaseTrustSignedWithRogue("trust-signature-invalid");
        Write("trust-signature-invalid", signedAllowed);
        Add(
            "trust-signature-invalid",
            "trust-signature-invalid.nupkg",
            "trust.json is signed outside the configured anchors",
            false,
            PackageReasonCodes.TrustStale,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.Material = LoadMaterial("trust-signature-invalid", trustJson: trustBadSignature.TrustJson, trustCms: trustBadSignature.TrustCms));

        Write("trust-missing", signedAllowed);
        Add(
            "trust-missing",
            "trust-missing.nupkg",
            "trust.json is absent, so a new activation is refused",
            false,
            PackageReasonCodes.TrustMissing,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.Material = LoadMaterial(
                "trust-missing",
                trustJson: Path.Combine(_directory, "cases", "trust-missing", "missing-trust.json"),
                trustCms: Path.Combine(_directory, "cases", "trust-missing", "missing-trust.cms")));

        // S1 R1: document-role and package-identity counterexamples.
        var publisherSignedTrust = WriteCaseTrustSignedBy("trust-publisher-signed", Pki.DefaultTrust(), Pki.Allowed);
        Write("trust-publisher-signed", signedAllowed);
        Add(
            "trust-publisher-signed",
            "trust-publisher-signed.nupkg",
            "trust.json signed by an ordinary publisher leaf, even with a Code Signing EKU",
            false,
            PackageReasonCodes.TrustStale,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.Material = LoadMaterial(
                "trust-publisher-signed",
                trustJson: publisherSignedTrust.TrustJson,
                trustCms: publisherSignedTrust.TrustCms));

        var publisherSignedRevocation = WriteCaseRevocationSignedBy(
            "revocation-publisher-signed",
            Pki.DefaultRevocation(),
            Pki.Allowed);
        Write("revocation-publisher-signed", signedAllowed);
        Add(
            "revocation-publisher-signed",
            "revocation-publisher-signed.nupkg",
            "revocation.json signed by an ordinary publisher leaf instead of an authorized CA",
            false,
            PackageReasonCodes.RevocationMissing,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.Material = LoadMaterial(
                "revocation-publisher-signed",
                revocationJson: publisherSignedRevocation.RevocationJson,
                revocationCms: publisherSignedRevocation.RevocationCms));

        var nuspecMismatch = await SignAsync(
            PackageFactory.CreatePackage(
                work,
                baseManifest,
                PackageFactory.NeutralAssemblyBytes("nuspec-mismatch"),
                id: "sample.other"),
            Pki.Allowed,
            cancellationToken).ConfigureAwait(false);
        Write("nuspec-id-mismatch", nuspecMismatch);
        Add(
            "nuspec-id-mismatch",
            "nuspec-id-mismatch.nupkg",
            "official nuspec id does not equal the manifest id",
            false,
            PackageReasonCodes.ManifestMismatch);

        var intermediateTrust = Pki.DefaultTrust(
            publishers:
            [
                Pki.Publisher("his.test.allowed", Pki.Allowed, TrustKeyState.Active),
                Pki.Publisher("his.test.intermediate", Pki.IntermediateLeaf, TrustKeyState.Active),
            ]);
        var intermediatePaths = WriteCaseTrust("intermediate-not-in-trust", intermediateTrust);
        var intermediatePackage = await PackageFactory.SignAsync(
            PackageFactory.CreatePackage(
                work,
                baseManifest,
                PackageFactory.NeutralAssemblyBytes("intermediate-not-in-trust")),
            work,
            Pki.IntermediateLeaf,
            Pki.IssuingCa,
            cancellationToken,
            [Pki.Root]).ConfigureAwait(false);
        Write("intermediate-not-in-trust", intermediatePackage);
        Add(
            "intermediate-not-in-trust",
            "intermediate-not-in-trust.nupkg",
            "package carries its own intermediate, but trust.json does not authorize it",
            false,
            PackageReasonCodes.ChainUntrusted,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.Material = LoadMaterial(
                "intermediate-not-in-trust",
                trustJson: intermediatePaths.TrustJson,
                trustCms: intermediatePaths.TrustCms));

        Write("clock-rollback", signedAllowed);
        Add(
            "clock-rollback",
            "clock-rollback.nupkg",
            "wall clock is clearly below the persisted high-water mark",
            false,
            PackageReasonCodes.ClockRollback,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.Clock = new InMemoryClockHighWater(now.AddDays(1)));

        Write("clock-invalid", signedAllowed);
        Add(
            "clock-invalid",
            "clock-invalid.nupkg",
            "verification clock is implausible",
            false,
            PackageReasonCodes.ClockInvalid,
            now,
            PackageVerificationPurpose.NewActivation,
            context => context.Time = new FixedTimeProvider(new DateTimeOffset(1990, 1, 1, 0, 0, 0, TimeSpan.Zero)));

        // Container-level vectors: rejected before any signature work.
        AddContainerCase(
            "traversal-entry",
            [
                ("manifest.json", Encoding.UTF8.GetBytes(baseManifest)),
                ("lib/../escape.dll", PackageFactory.NeutralAssemblyBytes("traversal")),
            ],
            "entry name escapes the package root",
            PackageReasonCodes.PackageInvalid);

        AddContainerCase(
            "absolute-entry",
            [
                ("manifest.json", Encoding.UTF8.GetBytes(baseManifest)),
                ("/etc/passwd", PackageFactory.NeutralAssemblyBytes("absolute")),
            ],
            "entry name is rooted",
            PackageReasonCodes.PackageInvalid);

        AddContainerCase(
            "drive-entry",
            [
                ("manifest.json", Encoding.UTF8.GetBytes(baseManifest)),
                ("C:/Windows/evil.dll", PackageFactory.NeutralAssemblyBytes("drive")),
            ],
            "entry name carries a drive letter",
            PackageReasonCodes.PackageInvalid);

        AddContainerCase(
            "unc-entry",
            [
                ("manifest.json", Encoding.UTF8.GetBytes(baseManifest)),
                ("//server/share/evil.dll", PackageFactory.NeutralAssemblyBytes("unc")),
            ],
            "entry name is a UNC path",
            PackageReasonCodes.PackageInvalid);

        AddContainerCase(
            "mixed-slash-entry",
            [
                ("manifest.json", Encoding.UTF8.GetBytes(baseManifest)),
                ("lib\\net10.0\\Sample.Neutral.dll", PackageFactory.NeutralAssemblyBytes("mixed")),
            ],
            "entry name mixes separators",
            PackageReasonCodes.PackageInvalid);

        AddContainerCase(
            "ads-entry",
            [
                ("manifest.json", Encoding.UTF8.GetBytes(baseManifest)),
                ("lib/net10.0/Sample.Neutral.dll:evil", PackageFactory.NeutralAssemblyBytes("ads")),
            ],
            "entry name uses an alternate data stream",
            PackageReasonCodes.PackageInvalid);

        AddContainerCase(
            "reserved-name-entry",
            [
                ("manifest.json", Encoding.UTF8.GetBytes(baseManifest)),
                ("lib/CON", PackageFactory.NeutralAssemblyBytes("reserved")),
            ],
            "entry name is a reserved device name",
            PackageReasonCodes.PackageInvalid);

        AddContainerCase(
            "duplicate-case-entry",
            [
                ("manifest.json", Encoding.UTF8.GetBytes(baseManifest)),
                ("lib/net10.0/Sample.Neutral.dll", PackageFactory.NeutralAssemblyBytes("dup-1")),
                ("lib/net10.0/sample.neutral.DLL", PackageFactory.NeutralAssemblyBytes("dup-2")),
            ],
            "entry names collide case-insensitively",
            PackageReasonCodes.PackageInvalid);

        AddContainerCase(
            "install-script-entry",
            [
                ("manifest.json", Encoding.UTF8.GetBytes(baseManifest)),
                ("tools/install.ps1", Encoding.UTF8.GetBytes("Write-Host 'not allowed'")),
            ],
            "package carries an install script",
            PackageReasonCodes.PackageInvalid);

        AddContainerCase(
            "shared-assembly-entry",
            [
                ("manifest.json", Encoding.UTF8.GetBytes(baseManifest)),
                ("lib/net10.0/HIS.Portal.SDK.dll", PackageFactory.NeutralAssemblyBytes("shared")),
            ],
            "package carries a host-shared assembly",
            PackageReasonCodes.PackageInvalid);

        AddContainerCase(
            "no-manifest",
            [
                ("lib/net10.0/Sample.Neutral.dll", PackageFactory.NeutralAssemblyBytes("no-manifest")),
            ],
            "package has no root manifest.json",
            PackageReasonCodes.PackageInvalid);

        var bombBytes = new byte[3 * 1024 * 1024];
        AddContainerCase(
            "zip-bomb",
            [
                ("manifest.json", Encoding.UTF8.GetBytes(baseManifest)),
                ("lib/net10.0/bomb.bin", bombBytes),
            ],
            "expanded size exceeds the configured quota",
            PackageReasonCodes.PackageTooLarge,
            context => context.PackagePolicy = new PackagePolicy(MaxExpandedBytes: 1024 * 1024));
    }

    private void AddContainerCase(
        string id,
        IReadOnlyList<(string Path, byte[] Bytes)> entries,
        string description,
        string expectedReason,
        Action<VectorContext>? configure = null)
    {
        Write(id, PackageFactory.CreateRawZip(entries));
        Add(id, $"{id}.nupkg", description, false, expectedReason, Pki.Now, PackageVerificationPurpose.NewActivation, configure);
    }

    private void Add(
        string id,
        string file,
        string description,
        bool expectedAccepted,
        string? expectedReasonCode,
        DateTimeOffset? verificationTime = null,
        PackageVerificationPurpose purpose = PackageVerificationPurpose.NewActivation,
        Action<VectorContext>? configure = null) =>
        _cases.Add(new VectorCase(
            id,
            file,
            description,
            expectedAccepted,
            expectedReasonCode,
            verificationTime ?? Pki.Now,
            purpose,
            configure));

    private void Write(string id, byte[] bytes)
    {
        Directory.CreateDirectory(PackagesDirectory);
        File.WriteAllBytes(Path.Combine(PackagesDirectory, $"{id}.nupkg"), bytes);
    }

    private Task<byte[]> SignAsync(byte[] package, X509Certificate2 certificate, CancellationToken cancellationToken) =>
        PackageFactory.SignAsync(package, Path.Combine(_directory, "work"), certificate, Pki.Root, cancellationToken);

    private (string RevocationJson, string RevocationCms) WriteCaseRevocation(string caseId, RevocationDocument document)
    {
        var directory = Path.Combine(_directory, "cases", caseId);
        Directory.CreateDirectory(directory);
        var json = TrustJson.Serialize(document);
        var jsonPath = Path.Combine(directory, "revocation.json");
        var cmsPath = Path.Combine(directory, "revocation.cms");
        File.WriteAllBytes(jsonPath, json);
        File.WriteAllBytes(cmsPath, DetachedCms.SignDetached(json, Pki.Root));
        return (jsonPath, cmsPath);
    }

    private (string RevocationJson, string RevocationCms) WriteCaseRevocationSignedWithRogue(string caseId)
    {
        var directory = Path.Combine(_directory, "cases", caseId);
        Directory.CreateDirectory(directory);
        var json = TrustJson.Serialize(Pki.DefaultRevocation());
        var jsonPath = Path.Combine(directory, "revocation.json");
        var cmsPath = Path.Combine(directory, "revocation.cms");
        File.WriteAllBytes(jsonPath, json);
        File.WriteAllBytes(cmsPath, DetachedCms.SignDetached(json, Pki.Rogue));
        return (jsonPath, cmsPath);
    }

    private (string TrustJson, string TrustCms) WriteCaseTrust(string caseId, TrustDocument document)
    {
        var directory = Path.Combine(_directory, "cases", caseId);
        Directory.CreateDirectory(directory);
        var json = TrustJson.Serialize(document);
        var jsonPath = Path.Combine(directory, "trust.json");
        var cmsPath = Path.Combine(directory, "trust.cms");
        File.WriteAllBytes(jsonPath, json);
        File.WriteAllBytes(cmsPath, DetachedCms.SignDetached(json, Pki.Root));
        return (jsonPath, cmsPath);
    }

    private (string TrustJson, string TrustCms) WriteCaseTrustSignedWithRogue(string caseId)
    {
        var directory = Path.Combine(_directory, "cases", caseId);
        Directory.CreateDirectory(directory);
        var json = TrustJson.Serialize(Pki.DefaultTrust());
        var jsonPath = Path.Combine(directory, "trust.json");
        var cmsPath = Path.Combine(directory, "trust.cms");
        File.WriteAllBytes(jsonPath, json);
        File.WriteAllBytes(cmsPath, DetachedCms.SignDetached(json, Pki.Rogue));
        return (jsonPath, cmsPath);
    }

    private (string TrustJson, string TrustCms) WriteCaseTrustSignedBy(
        string caseId,
        TrustDocument document,
        X509Certificate2 signer)
    {
        var directory = Path.Combine(_directory, "cases", caseId);
        Directory.CreateDirectory(directory);
        var json = TrustJson.Serialize(document);
        var jsonPath = Path.Combine(directory, "trust.json");
        var cmsPath = Path.Combine(directory, "trust.cms");
        File.WriteAllBytes(jsonPath, json);
        File.WriteAllBytes(cmsPath, DetachedCms.SignDetached(json, signer));
        return (jsonPath, cmsPath);
    }

    private (string RevocationJson, string RevocationCms) WriteCaseRevocationSignedBy(
        string caseId,
        RevocationDocument document,
        X509Certificate2 signer)
    {
        var directory = Path.Combine(_directory, "cases", caseId);
        Directory.CreateDirectory(directory);
        var json = TrustJson.Serialize(document);
        var jsonPath = Path.Combine(directory, "revocation.json");
        var cmsPath = Path.Combine(directory, "revocation.cms");
        File.WriteAllBytes(jsonPath, json);
        File.WriteAllBytes(cmsPath, DetachedCms.SignDetached(json, signer));
        return (jsonPath, cmsPath);
    }

    private TrustMaterial LoadMaterial(
        string caseId,
        string? trustJson = null,
        string? trustCms = null,
        string? revocationJson = null,
        string? revocationCms = null,
        bool omitRevocation = false) =>
        TrustMaterialLoader.Load(
            new TrustMaterialFiles(
                Pki.AnchorsPath,
                trustJson ?? Pki.TrustJsonPath,
                trustCms ?? Pki.TrustSignaturePath,
                omitRevocation ? null : revocationJson ?? Pki.RevocationJsonPath,
                omitRevocation ? null : revocationCms ?? Pki.RevocationSignaturePath),
            new FixedTimeProvider(Pki.Now));
}
