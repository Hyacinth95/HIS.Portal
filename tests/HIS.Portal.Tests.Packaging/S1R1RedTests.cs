using System.Runtime.InteropServices;
using HIS.Portal.PackageTool;
using HIS.Portal.Packaging;
using HIS.Portal.Packaging.Trust;
using HIS.Portal.SDK.Manifest;

namespace HIS.Portal.Tests.Packaging;

/// <summary>
/// S1 R1 red/green regressions for the source-review counterexamples. The same tests are kept
/// green after the fix; their first run against the pre-fix code is recorded in the R1 evidence.
/// </summary>
[Collection("s1-package-suite")]
public class S1R1RedTests
{
    private readonly S1LabFixture _lab;

    public S1R1RedTests(S1LabFixture lab)
    {
        _lab = lab;
    }

    [Fact]
    public void R1_01_trust_document_with_mismatched_keyid_and_spki_is_rejected()
    {
        var allowed = _lab.Pki.Allowed;
        var document = new TrustDocument(
            1,
            _lab.Pki.TrustSequence,
            _lab.Pki.Now,
            _lab.Pki.Now.AddDays(30),
            Array.Empty<TrustIssuer>(),
            [
                new TrustPublisher(
                    "his.test.allowed",
                    TestPki.SpkiKeyId(allowed),
                    TestPki.SpkiHex(_lab.Pki.Other), // SPKI belongs to a different key than keyId
                    TrustKeyState.Active,
                    allowed.NotBefore.ToUniversalTime(),
                    allowed.NotAfter.ToUniversalTime(),
                    ["sample."]),
            ]);

        var parsed = TrustDocumentReader.ReadTrust(TrustJson.Serialize(document));

        Assert.False(parsed.Ok);
    }

    [Fact]
    public void R1_01_issuer_record_with_mismatched_certificate_is_rejected()
    {
        var allowed = _lab.Pki.Allowed;
        var document = new TrustDocument(
            1,
            _lab.Pki.TrustSequence,
            _lab.Pki.Now,
            _lab.Pki.Now.AddDays(30),
            [
                new TrustIssuer(
                    TestPki.SpkiKeyId(allowed),          // keyId of the publisher leaf
                    TestPki.SpkiHex(_lab.Pki.Root),      // SPKI of the root
                    Convert.ToBase64String(allowed.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Cert)),
                    allowed.NotBefore.ToUniversalTime(),
                    allowed.NotAfter.ToUniversalTime()),
            ],
            [new TrustPublisher("his.test.allowed", TestPki.SpkiKeyId(allowed), TestPki.SpkiHex(allowed), TrustKeyState.Active, allowed.NotBefore.ToUniversalTime(), allowed.NotAfter.ToUniversalTime(), ["sample."])]);

        var parsed = TrustDocumentReader.ReadTrust(TrustJson.Serialize(document));

        Assert.False(parsed.Ok);
    }

    [Fact]
    public void R1_role_publisher_leaf_cannot_sign_trust_document()
    {
        var directory = LabPaths.NewCase("r1-trust-role");
        var pki = TestPki.Create(directory);
        pki.WriteTrustSignatureWith(pki.Allowed);

        var material = pki.LoadTrust(new FixedTimeProvider(pki.Now));

        Assert.False(material.TrustSignatureValid);
    }

    [Fact]
    public void R1_role_publisher_leaf_cannot_sign_revocation_document()
    {
        var directory = LabPaths.NewCase("r1-revocation-role");
        var pki = TestPki.Create(directory);
        pki.WriteRevocationSignatureWith(pki.Allowed);

        var material = pki.LoadTrust(new FixedTimeProvider(pki.Now));

        Assert.False(material.RevocationSignatureValid);
    }

    [Fact]
    public async Task R1_06_nuspec_identity_mismatch_is_rejected()
    {
        var directory = LabPaths.NewCase("r1-nuspec");
        var manifest = PackageFactory.ManifestJson();
        var package = PackageFactory.CreatePackage(
            directory,
            manifest,
            PackageFactory.NeutralAssemblyBytes("nuspec-mismatch"),
            id: "sample.other");
        var signed = await PackageFactory.SignAsync(package, directory, _lab.Pki.Allowed, _lab.Pki.Root);
        var path = Path.Combine(directory, "nuspec-mismatch.nupkg");
        await File.WriteAllBytesAsync(path, signed);

        var result = await _lab.CreateVerifier().VerifyAsync(new PackageVerificationRequest(path));

        Assert.False(result.Accepted);
        Assert.Equal(PackageReasonCodes.ManifestMismatch, result.ReasonCode);
    }

    [Fact]
    public async Task R1_05_store_parent_junction_is_not_written_through()
    {
        var directory = LabPaths.NewCase("r1-store-parent-junction");
        var outside = Path.Combine(directory, "outside");
        Directory.CreateDirectory(outside);
        var junction = Path.Combine(directory, "junction");
        if (!LabPaths.TryCreateJunction(junction, outside, out var output))
        {
            Assert.Fail($"could not create the junction: {output}");
        }

        var package = await _lab.VerifiedAsync("valid");
        var result = await new PackageImporter().ImportAsync(package, Path.Combine(junction, "store"), "txnr1");

        Assert.False(result.Imported);
        Assert.Empty(Directory.GetFileSystemEntries(outside));
    }

    [Fact]
    public async Task R1_contract_verified_package_is_not_mutable_through_public_surface()
    {
        var package = await _lab.VerifiedAsync("valid");

        var bytesProperty = typeof(VerifiedPackage).GetProperty(nameof(VerifiedPackage.Bytes))!;
        Assert.NotEqual(typeof(ReadOnlyMemory<byte>), bytesProperty.PropertyType);
        Assert.False((object)package.Files is List<VerifiedFile>);
        Assert.False((object)package.Manifest.Model.Routes is List<RouteManifest>);
        Assert.False((object)package.Manifest.Model.Capabilities is List<string>);
    }

    [Fact]
    public void R1_contract_readonly_memory_exposes_no_backing_array()
    {
        // Guard for the old shape: once Bytes is a span this test is replaced by the surface test.
        var property = typeof(VerifiedPackage).GetProperty(nameof(VerifiedPackage.Bytes))!;
        var memoryShape = property.PropertyType == typeof(ReadOnlyMemory<byte>);
        if (memoryShape)
        {
            Assert.Fail("VerifiedPackage.Bytes still exposes ReadOnlyMemory<byte>, whose backing array can be retrieved with MemoryMarshal.TryGetArray.");
        }
    }
}
