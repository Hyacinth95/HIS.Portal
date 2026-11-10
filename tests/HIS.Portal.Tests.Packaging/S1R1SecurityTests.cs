using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using HIS.Portal.PackageTool;
using HIS.Portal.Packaging;
using HIS.Portal.Packaging.Trust;
using HIS.Portal.Packaging.Verification;
using HIS.Portal.SDK.Manifest;

namespace HIS.Portal.Tests.Packaging;

/// <summary>S1 R1 trust identity, document role and full-chain validity regressions.</summary>
[Collection("s1-package-suite")]
public class S1R1TrustTests
{
    private readonly S1LabFixture _lab;

    public S1R1TrustTests(S1LabFixture lab)
    {
        _lab = lab;
    }

    private static TestPki NewPki(string name) =>
        TestPki.Create(LabPaths.NewCase(name));

    [Fact]
    public void Trust_signed_by_an_authorized_issuing_ca_is_rejected()
    {
        var pki = NewPki("r1-trust-issuer-signer");
        pki.WriteTrustSignedBy(pki.DefaultTrust(), pki.IssuingCa);

        var material = pki.LoadTrust(new FixedTimeProvider(pki.Now));

        Assert.False(material.TrustSignatureValid);
        Assert.Contains(material.Diagnostics, line => line.Contains("not authorized", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Revocation_signed_by_an_authorized_issuing_ca_is_accepted()
    {
        var pki = NewPki("r1-revocation-authorized-ca");
        var trust = pki.DefaultTrust(issuers: [TestPki.IssuerRecord(pki.IssuingCa, canSignRevocation: true)]);
        pki.WriteTrust(trust);
        pki.WriteRevocationSignedBy(pki.DefaultRevocation(), pki.IssuingCa);

        var material = pki.LoadTrust(new FixedTimeProvider(pki.Now));

        Assert.True(material.TrustSignatureValid, string.Join("; ", material.Diagnostics));
        Assert.True(material.RevocationSignatureValid, string.Join("; ", material.Diagnostics));
    }

    [Fact]
    public void Revocation_signed_by_an_unauthorized_issuing_ca_is_rejected()
    {
        var pki = NewPki("r1-revocation-unauthorized-ca");
        var trust = pki.DefaultTrust(issuers: [TestPki.IssuerRecord(pki.IssuingCa, canSignRevocation: false)]);
        pki.WriteTrust(trust);
        pki.WriteRevocationSignedBy(pki.DefaultRevocation(), pki.IssuingCa);

        var material = pki.LoadTrust(new FixedTimeProvider(pki.Now));

        Assert.True(material.TrustSignatureValid);
        Assert.False(material.RevocationSignatureValid);
    }

    [Fact]
    public void Revocation_signed_by_an_issuer_not_in_trust_is_rejected()
    {
        var pki = NewPki("r1-revocation-foreign-ca");
        pki.WriteTrust(pki.DefaultTrust());
        pki.WriteRevocationSignedBy(pki.DefaultRevocation(), pki.ForeignCa);

        var material = pki.LoadTrust(new FixedTimeProvider(pki.Now));

        Assert.True(material.TrustSignatureValid);
        Assert.False(material.RevocationSignatureValid);
    }

    [Fact]
    public void Trust_signed_by_a_foreign_root_is_rejected()
    {
        var pki = NewPki("r1-trust-foreign-root");
        pki.WriteTrustSignedBy(pki.DefaultTrust(), pki.ForeignCa);

        var material = pki.LoadTrust(new FixedTimeProvider(pki.Now));

        Assert.False(material.TrustSignatureValid);
    }

    [Fact]
    public void Anchor_that_is_not_a_ca_is_rejected()
    {
        var pki = NewPki("r1-anchor-not-ca");
        var anchors = Path.Combine(pki.Directory, "leaf-anchors.json");
        File.WriteAllText(
            anchors,
            $$"""
            {
              "schemaVersion": 1,
              "roots": [
                { "slot": "current", "certificate": "base64:{{Convert.ToBase64String(pki.Allowed.Export(X509ContentType.Cert))}}" }
              ]
            }
            """);

        var material = TrustMaterialLoader.Load(
            new TrustMaterialFiles(anchors, pki.TrustJsonPath, pki.TrustSignaturePath, pki.RevocationJsonPath, pki.RevocationSignaturePath),
            new FixedTimeProvider(pki.Now));

        Assert.Empty(material.RootAnchors);
        Assert.False(material.TrustSignatureValid);
    }

    [Fact]
    public void Expired_intermediate_certificate_is_rejected()
    {
        var pki = NewPki("r1-expired-intermediate");

        var result = ChainTrustEvaluator.Evaluate(
            pki.ExpiredIntermediateLeaf,
            [pki.Root],
            [pki.ExpiredIntermediate],
            pki.Now);

        Assert.False(result.Trusted);
    }

    [Fact]
    public void Valid_intermediate_certificate_authorizes_its_leaf()
    {
        var pki = NewPki("r1-valid-intermediate");

        var result = ChainTrustEvaluator.Evaluate(
            pki.IntermediateLeaf,
            [pki.Root],
            [pki.IssuingCa],
            pki.Now);

        Assert.True(result.Trusted, string.Join("; ", result.Statuses));
        Assert.True(result.CertificateTimeValid);
    }

    [Fact]
    public void Expired_root_certificate_is_rejected()
    {
        var pki = NewPki("r1-expired-root");
        using var rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest(
            "CN=S1 Expired Root",
            rootKey,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
            true));
        rootRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(rootRequest.PublicKey, false));
        using var expiredRoot = rootRequest.CreateSelfSigned(pki.Now.AddDays(-30), pki.Now.AddDays(-1));

        using var leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest(
            "CN=S1 Leaf Under Expired Root",
            leafKey,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.3") },
            false));
        leafRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(leafRequest.PublicKey, false));
        leafRequest.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(expiredRoot, true, false));
        using var leaf = leafRequest
            .Create(expiredRoot, pki.Now.AddDays(-30), pki.Now.AddDays(-1), [0x31, 0x01])
            .CopyWithPrivateKey(leafKey);

        var result = ChainTrustEvaluator.Evaluate(leaf, [expiredRoot], null, pki.Now);

        Assert.False(result.Trusted);
    }

    [Fact]
    public void Publisher_certificate_without_eku_is_rejected()
    {
        var pki = NewPki("r1-no-eku");

        var result = ChainTrustEvaluator.Evaluate(pki.NoEkuLeaf, [pki.Root], null, pki.Now);

        Assert.False(result.Trusted);
        Assert.Contains(result.Statuses, status => status.Contains("NotValidForUsage", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Intermediate_embedded_in_the_package_does_not_complete_the_chain()
    {
        var pki = NewPki("r1-cms-intermediate");
        var directory = pki.Directory;
        var package = PackageFactory.CreatePackage(
            directory,
            PackageFactory.ManifestJson(),
            PackageFactory.NeutralAssemblyBytes("cms-intermediate"));
        var signed = await PackageFactory.SignAsync(package, directory, pki.IntermediateLeaf, pki.IssuingCa, default, [pki.Root]);
        var path = Path.Combine(directory, "cms-intermediate.nupkg");
        await File.WriteAllBytesAsync(path, signed);

        var publisher = pki.Publisher("his.test.intermediate", pki.IntermediateLeaf, TrustKeyState.Active);
        pki.WriteTrust(pki.DefaultTrust(publishers: [publisher]));
        var material = pki.LoadTrust(new FixedTimeProvider(pki.Now));

        var result = await _lab.CreateVerifier(material).VerifyAsync(PackageVerificationRequest.For(path));

        Assert.False(result.Accepted);
        Assert.Equal(PackageReasonCodes.ChainUntrusted, result.ReasonCode);
    }

    [Fact]
    public async Task Trust_issuer_completes_the_intermediate_chain_end_to_end()
    {
        var pki = NewPki("r1-trust-issuer-chain");
        var directory = pki.Directory;
        var package = PackageFactory.CreatePackage(
            directory,
            PackageFactory.ManifestJson(),
            PackageFactory.NeutralAssemblyBytes("issuer-chain"));
        var signed = await PackageFactory.SignAsync(package, directory, pki.IntermediateLeaf, pki.IssuingCa, default, [pki.Root]);
        var path = Path.Combine(directory, "issuer-chain.nupkg");
        await File.WriteAllBytesAsync(path, signed);

        var publisher = pki.Publisher("his.test.intermediate", pki.IntermediateLeaf, TrustKeyState.Active);
        pki.WriteTrust(pki.DefaultTrust(
            publishers: [publisher],
            issuers: [TestPki.IssuerRecord(pki.IssuingCa, canSignRevocation: true)]));
        var material = pki.LoadTrust(new FixedTimeProvider(pki.Now));

        var result = await _lab.CreateVerifier(material).VerifyAsync(PackageVerificationRequest.For(path));

        Assert.True(result.Accepted, $"{result.ReasonCode}: {string.Join("; ", result.Diagnostics)}");
        Assert.True(material.RevocationSignatureValid);
    }

    [Fact]
    public async Task Issuers_from_an_unauthenticated_trust_document_are_not_consumed()
    {
        var pki = NewPki("r1-unauthenticated-issuer");
        var directory = pki.Directory;
        var package = PackageFactory.CreatePackage(
            directory,
            PackageFactory.ManifestJson(),
            PackageFactory.NeutralAssemblyBytes("unauthenticated-issuer"));
        var signed = await PackageFactory.SignAsync(package, directory, pki.IntermediateLeaf, pki.IssuingCa, default, [pki.Root]);
        var path = Path.Combine(directory, "unauthenticated-issuer.nupkg");
        await File.WriteAllBytesAsync(path, signed);

        var publisher = pki.Publisher("his.test.intermediate", pki.IntermediateLeaf, TrustKeyState.Active);
        var document = pki.DefaultTrust(
            publishers: [publisher],
            issuers: [TestPki.IssuerRecord(pki.IssuingCa, canSignRevocation: true)]);
        pki.WriteTrustSignedBy(document, pki.Rogue);
        var material = pki.LoadTrust(new FixedTimeProvider(pki.Now));
        Assert.False(material.TrustSignatureValid);

        var result = await _lab.CreateVerifier(material).VerifyAsync(PackageVerificationRequest.For(path));

        Assert.False(result.Accepted);
        Assert.Equal(PackageReasonCodes.ChainUntrusted, result.ReasonCode);
    }
}

/// <summary>S1 R1 import staging integrity, path containment and contract immutability.</summary>
[Collection("s1-package-suite")]
public class S1R1ImportTests
{
    private readonly S1LabFixture _lab;

    public S1R1ImportTests(S1LabFixture lab)
    {
        _lab = lab;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newFileName, string existingFileName, IntPtr securityAttributes);

    private static string DllEntry(VerifiedPackage package) =>
        Assert.Single(package.Files, file => file.Path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).Path;

    [Fact]
    public async Task Tampered_staged_payload_is_rejected_before_publication()
    {
        var package = await _lab.VerifiedAsync("valid");
        var store = Path.Combine(LabPaths.NewCase("r1-inventory-tamper"), "store");
        var dll = DllEntry(package);
        var result = await new PackageImporter().ImportAsync(
            package,
            store,
            "txnr1",
            beforeInventoryCheck: staging =>
                File.WriteAllText(Path.Combine(staging, dll.Replace('/', Path.DirectorySeparatorChar)), "tampered"),
            beforeMove: null,
            CancellationToken.None);

        Assert.False(result.Imported);
        Assert.Equal(PackageReasonCodes.IntegrityInvalid, result.ReasonCode);
        Assert.False(Directory.Exists(Path.Combine(store, "plugins", "sample.neutral", "versions", "1.0.0")));
    }

    [Fact]
    public async Task Extra_file_in_staging_is_rejected()
    {
        var package = await _lab.VerifiedAsync("valid");
        var store = Path.Combine(LabPaths.NewCase("r1-inventory-extra"), "store");
        var result = await new PackageImporter().ImportAsync(
            package,
            store,
            "txnr1",
            beforeInventoryCheck: staging => File.WriteAllText(Path.Combine(staging, "extra.bin"), "extra"),
            beforeMove: null,
            CancellationToken.None);

        Assert.False(result.Imported);
        Assert.Equal(PackageReasonCodes.IntegrityInvalid, result.ReasonCode);
    }

    [Fact]
    public async Task Missing_staged_file_is_rejected()
    {
        var package = await _lab.VerifiedAsync("valid");
        var store = Path.Combine(LabPaths.NewCase("r1-inventory-missing"), "store");
        var dll = DllEntry(package);
        var result = await new PackageImporter().ImportAsync(
            package,
            store,
            "txnr1",
            beforeInventoryCheck: staging => File.Delete(Path.Combine(staging, dll.Replace('/', Path.DirectorySeparatorChar))),
            beforeMove: null,
            CancellationToken.None);

        Assert.False(result.Imported);
        Assert.Equal(PackageReasonCodes.IntegrityInvalid, result.ReasonCode);
    }

    [Fact]
    public async Task Manifest_tamper_in_staging_is_rejected()
    {
        var package = await _lab.VerifiedAsync("valid");
        var store = Path.Combine(LabPaths.NewCase("r1-inventory-manifest"), "store");
        var result = await new PackageImporter().ImportAsync(
            package,
            store,
            "txnr1",
            beforeInventoryCheck: staging => File.WriteAllText(Path.Combine(staging, "manifest.json"), "{}"),
            beforeMove: null,
            CancellationToken.None);

        Assert.False(result.Imported);
        Assert.Equal(PackageReasonCodes.IntegrityInvalid, result.ReasonCode);
    }

    [Fact]
    public async Task Hard_link_in_staging_is_rejected()
    {
        var package = await _lab.VerifiedAsync("valid");
        var directory = LabPaths.NewCase("r1-inventory-hardlink");
        var store = Path.Combine(directory, "store");
        var outside = Path.Combine(directory, "outside.bin");
        File.WriteAllText(outside, "outside content");
        var dll = DllEntry(package);
        var result = await new PackageImporter().ImportAsync(
            package,
            store,
            "txnr1",
            beforeInventoryCheck: staging =>
            {
                var staged = Path.Combine(staging, dll.Replace('/', Path.DirectorySeparatorChar));
                File.Delete(staged);
                Assert.True(CreateHardLinkW(staged, outside, IntPtr.Zero), "could not create the hard link");
            },
            beforeMove: null,
            CancellationToken.None);

        Assert.False(result.Imported);
        Assert.Equal(PackageReasonCodes.UnsafePath, result.ReasonCode);
        Assert.Equal("outside content", File.ReadAllText(outside));
    }

    [Fact]
    public async Task Staging_replaced_with_a_junction_before_move_is_rejected_and_target_untouched()
    {
        var package = await _lab.VerifiedAsync("valid");
        var directory = LabPaths.NewCase("r1-inventory-junction");
        var store = Path.Combine(directory, "store");
        var outside = Path.Combine(directory, "outside");
        Directory.CreateDirectory(outside);
        var sentinel = Path.Combine(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "sentinel");

        var result = await new PackageImporter().ImportAsync(
            package,
            store,
            "txnr1",
            beforeInventoryCheck: null,
            beforeMove: staging =>
            {
                Directory.Delete(staging, recursive: true);
                Assert.True(LabPaths.TryCreateJunction(staging, outside, out var output), output);
            },
            CancellationToken.None);

        Assert.False(result.Imported);
        Assert.True(File.Exists(sentinel), "the junction target must not be deleted");
        Assert.False(Directory.Exists(Path.Combine(store, "plugins", "sample.neutral", "versions", "1.0.0")));
    }

    [Fact]
    public async Task Stale_staging_junction_is_removed_without_deleting_its_target()
    {
        var package = await _lab.VerifiedAsync("valid");
        var directory = LabPaths.NewCase("r1-stale-junction");
        var store = Path.Combine(directory, "store");
        var versions = Path.Combine(store, "plugins", "sample.neutral", "versions");
        Directory.CreateDirectory(versions);
        var outside = Path.Combine(directory, "outside");
        Directory.CreateDirectory(outside);
        var sentinel = Path.Combine(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "sentinel");
        var stale = Path.Combine(versions, "1.0.0.tmp-stale");
        Assert.True(LabPaths.TryCreateJunction(stale, outside, out var output), output);

        var result = await new PackageImporter().ImportAsync(package, store, "txnr1");

        Assert.True(result.Imported, result.ReasonCode);
        Assert.True(File.Exists(sentinel), "the stale junction target must survive cleanup");
        Assert.False(Directory.Exists(stale));
    }

    [Fact]
    public async Task Store_root_itself_as_a_junction_is_rejected_without_writing_through()
    {
        var package = await _lab.VerifiedAsync("valid");
        var directory = LabPaths.NewCase("r1-store-root-junction");
        var outside = Path.Combine(directory, "outside");
        Directory.CreateDirectory(outside);
        var storeLink = Path.Combine(directory, "store-link");
        Assert.True(LabPaths.TryCreateJunction(storeLink, outside, out var output), output);

        var result = await new PackageImporter().ImportAsync(package, storeLink, "txnr1");

        Assert.False(result.Imported);
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    [Fact]
    public async Task Nested_parent_junction_created_between_check_and_open_is_rejected()
    {
        var package = await _lab.VerifiedAsync("valid");
        var directory = LabPaths.NewCase("r1-extract-junction");
        var staging = Path.Combine(directory, "stage");
        var outside = Path.Combine(directory, "outside");
        Directory.CreateDirectory(outside);
        var sentinel = Path.Combine(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "sentinel");
        var dll = DllEntry(package);
        var swapped = false;

        var result = await SafePackageExtractor.ExtractAsync(
            package.BytesMemory,
            staging,
            null,
            target =>
            {
                if (swapped || !target.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                swapped = true;
                var parent = Path.GetDirectoryName(target)!;
                Directory.Delete(parent, recursive: true);
                Assert.True(LabPaths.TryCreateJunction(parent, outside, out var output), output);
            },
            CancellationToken.None);

        Assert.True(swapped);
        Assert.False(result.Ok);
        Assert.Equal(PackageReasonCodes.UnpackFailed, result.ReasonCode);
        Assert.True(File.Exists(sentinel), "the junction target must not be written through or deleted");
        Assert.False(Directory.Exists(staging));
    }

    [Fact]
    public async Task Verified_package_public_surface_cannot_be_mutated()
    {
        var package = await _lab.VerifiedAsync("valid");

        Assert.Equal(typeof(ReadOnlySpan<byte>), typeof(VerifiedPackage).GetProperty(nameof(VerifiedPackage.Bytes))!.PropertyType);
        Assert.False((object)package.Files is List<VerifiedFile>);
        Assert.False((object)package.Files is VerifiedFile[]);
        Assert.False((object)package.Manifest.Model.Routes is List<RouteManifest>);
        Assert.False((object)package.Manifest.Model.Capabilities is List<string>);
        Assert.False((object)package.Manifest.Model.Dependencies is List<PluginDependency>);
        Assert.Throws<NotSupportedException>(() =>
            ((IList<VerifiedFile>)package.Files).Add(new VerifiedFile("evil", 1, "00")));
    }

    [Fact]
    public async Task Manifest_is_read_only_after_content_integrity_and_before_nuspec()
    {
        var steps = new List<string>();
        var verifier = new PackageVerifier(
            _lab.Pki.LoadTrust(new FixedTimeProvider(_lab.Pki.Now)),
            new FixedTimeProvider(_lab.Pki.Now),
            new InMemoryClockHighWater(),
            _lab.DefaultPolicy)
        {
            StepObserver = steps.Add,
        };

        var result = await verifier.VerifyAsync(PackageVerificationRequest.For(_lab.PackagePath("valid")));

        Assert.True(result.Accepted, result.ReasonCode);
        Assert.True(steps.IndexOf("content-integrity") < steps.IndexOf("manifest"));
        Assert.True(steps.IndexOf("manifest") < steps.IndexOf("nuspec"));
        Assert.True(steps.IndexOf("nuspec") < steps.IndexOf("publisher-prefix"));
    }

    [Fact]
    public async Task Manifest_actual_size_over_the_limit_is_rejected_after_authentication()
    {
        var directory = LabPaths.NewCase("r1-manifest-size");
        var manifest = PackageFactory.ManifestJson(
            extraRootFields: new Dictionary<string, string> { ["x-big"] = new string('a', 70_000) });
        var package = PackageFactory.CreatePackage(directory, manifest, PackageFactory.NeutralAssemblyBytes("big-manifest"));
        var signed = await PackageFactory.SignAsync(package, directory, _lab.Pki.Allowed, _lab.Pki.Root);
        var path = Path.Combine(directory, "big-manifest.nupkg");
        await File.WriteAllBytesAsync(path, signed);

        var result = await _lab.CreateVerifier().VerifyAsync(PackageVerificationRequest.For(path));

        Assert.False(result.Accepted);
        Assert.Equal(PackageReasonCodes.ManifestInvalid, result.ReasonCode);
    }

    [Fact]
    public async Task Package_is_rejected_when_actual_read_exceeds_the_limit()
    {
        var directory = LabPaths.NewCase("r1-package-size");
        var path = Path.Combine(directory, "oversized.nupkg");
        await File.WriteAllBytesAsync(path, new byte[4096]);

        var result = await _lab.CreateVerifier(packagePolicy: new PackagePolicy(MaxPackageBytes: 1024))
            .VerifyAsync(PackageVerificationRequest.For(path));

        Assert.False(result.Accepted);
        Assert.Equal(PackageReasonCodes.PackageTooLarge, result.ReasonCode);
    }

    [Fact]
    public async Task Package_with_multiple_root_nuspecs_is_rejected()
    {
        var directory = LabPaths.NewCase("r1-multiple-nuspec");
        var path = Path.Combine(directory, "two-nuspec.nupkg");
        var bytes = PackageFactory.CreateRawZip(
        [
            ("manifest.json", Encoding.UTF8.GetBytes(PackageFactory.ManifestJson())),
            ("one.nuspec", Encoding.UTF8.GetBytes(PackageFactory.NeutralNuspec)),
            ("two.nuspec", Encoding.UTF8.GetBytes(PackageFactory.NeutralNuspec)),
            ("lib/net10.0/Sample.Neutral.dll", Encoding.UTF8.GetBytes("payload")),
        ]);
        await File.WriteAllBytesAsync(path, bytes);

        var result = await _lab.CreateVerifier().VerifyAsync(PackageVerificationRequest.For(path));

        Assert.False(result.Accepted);
        Assert.Equal(PackageReasonCodes.PackageInvalid, result.ReasonCode);
        Assert.Contains(result.Diagnostics, line => line.Contains("exactly one root .nuspec", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Nuspec_version_is_compared_after_nuget_normalization()
    {
        var directory = LabPaths.NewCase("r1-nuspec-normalize");
        var package = PackageFactory.CreatePackage(
            directory,
            PackageFactory.ManifestJson(),
            PackageFactory.NeutralAssemblyBytes("normalize"),
            version: "1.0");
        var signed = await PackageFactory.SignAsync(package, directory, _lab.Pki.Allowed, _lab.Pki.Root);
        var path = Path.Combine(directory, "normalize.nupkg");
        await File.WriteAllBytesAsync(path, signed);

        var result = await _lab.CreateVerifier().VerifyAsync(PackageVerificationRequest.For(path));

        Assert.True(result.Accepted, $"{result.ReasonCode}: {string.Join("; ", result.Diagnostics)}");
    }

    [Fact]
    public async Task Nuspec_version_mismatch_is_rejected()
    {
        var directory = LabPaths.NewCase("r1-nuspec-version");
        var package = PackageFactory.CreatePackage(
            directory,
            PackageFactory.ManifestJson(),
            PackageFactory.NeutralAssemblyBytes("version-mismatch"),
            version: "1.0.1");
        var signed = await PackageFactory.SignAsync(package, directory, _lab.Pki.Allowed, _lab.Pki.Root);
        var path = Path.Combine(directory, "version-mismatch.nupkg");
        await File.WriteAllBytesAsync(path, signed);

        var result = await _lab.CreateVerifier().VerifyAsync(PackageVerificationRequest.For(path));

        Assert.False(result.Accepted);
        Assert.Equal(PackageReasonCodes.ManifestMismatch, result.ReasonCode);
    }

    [Fact]
    public async Task Publisher_prefix_is_enforced_after_manifest_and_nuspec()
    {
        var directory = LabPaths.NewCase("r1-publisher-prefix");
        var manifest = PackageFactory.ManifestJson(id: "other.neutral");
        var package = PackageFactory.CreatePackage(
            directory,
            manifest,
            PackageFactory.NeutralAssemblyBytes("prefix"),
            id: "other.neutral");
        var signed = await PackageFactory.SignAsync(package, directory, _lab.Pki.Allowed, _lab.Pki.Root);
        var path = Path.Combine(directory, "prefix.nupkg");
        await File.WriteAllBytesAsync(path, signed);

        var policy = new AllowListInstallPolicy("prefix-policy", ["other.neutral"]);
        var result = await _lab.CreateVerifier(policy: policy).VerifyAsync(PackageVerificationRequest.For(path));

        Assert.False(result.Accepted);
        Assert.Equal(PackageReasonCodes.PinMismatch, result.ReasonCode);
    }
}
