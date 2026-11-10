using System.Text;
using HIS.Portal.Packaging;
using HIS.Portal.Packaging.Trust;
using HIS.Portal.Packaging.Verification;
using HIS.Portal.PackageTool;

namespace HIS.Portal.Tests.Packaging;

/// <summary>
/// P2-031 / P2-032: strict trust/revocation document parsing, detached CMS validation, SPKI/keyId
/// identity and the injected clock/sequence seams that decide a new activation.
/// </summary>
[Collection("s1-package-suite")]
public class TrustPolicyTests
{
    private readonly S1LabFixture _lab;

    public TrustPolicyTests(S1LabFixture lab)
    {
        _lab = lab;
    }

    [Fact]
    public void Trust_document_round_trips_through_the_writer_and_reader()
    {
        var document = _lab.Pki.DefaultTrust();
        var bytes = TrustJson.Serialize(document);
        var parsed = TrustDocumentReader.ReadTrust(bytes);

        Assert.True(parsed.Ok, string.Join("; ", parsed.Errors));
        Assert.Equal(document.Sequence, parsed.Document!.Sequence);
        Assert.Equal(document.Publishers.Count, parsed.Document.Publishers.Count);
        Assert.Equal(TrustKeyState.Retired, parsed.Document.Publishers.Single(p => p.PublisherId == "his.test.retired").State);
    }

    [Fact]
    public void Trust_document_rejects_unknown_members()
    {
        var bytes = Encoding.UTF8.GetBytes(
            $$"""
            {
              "schemaVersion": 1,
              "sequence": 1,
              "generatedAt": "{{_lab.Pki.Now:O}}",
              "nextUpdate": "{{_lab.Pki.Now.AddDays(1):O}}",
              "publishers": [],
              "unexpected": true
            }
            """);

        var parsed = TrustDocumentReader.ReadTrust(bytes);

        Assert.False(parsed.Ok);
        Assert.NotEmpty(parsed.Errors);
    }

    [Theory]
    [InlineData("\"sequence\": 0")]
    [InlineData("\"nextUpdate\": \"2000-01-01T00:00:00+00:00\"")]
    public void Trust_document_rejects_missing_sequence_or_expired_window(string replacement)
    {
        var now = _lab.Pki.Now;
        var json =
            $$"""
            {
              "schemaVersion": 1,
              "sequence": 5,
              "generatedAt": "{{now:O}}",
              "nextUpdate": "{{now.AddDays(1):O}}",
              "publishers": [
                {
                  "publisherId": "his.test.allowed",
                  "keyId": "{{TestPki.SpkiKeyId(_lab.Pki.Allowed)}}",
                  "spkiSha256": "{{TestPki.SpkiHex(_lab.Pki.Allowed)}}",
                  "state": "Active",
                  "notBefore": "{{now.AddDays(-1):O}}",
                  "notAfter": "{{now.AddDays(1):O}}",
                  "allowedPluginIdPrefixes": ["sample."]
                }
              ]
            }
            """;

        if (replacement.Contains("sequence", StringComparison.Ordinal))
        {
            json = json.Replace("\"sequence\": 5", replacement, StringComparison.Ordinal);
        }
        else
        {
            json = json.Replace($"\"nextUpdate\": \"{now.AddDays(1):O}\"", replacement, StringComparison.Ordinal);
        }

        var parsed = TrustDocumentReader.ReadTrust(Encoding.UTF8.GetBytes(json));

        Assert.False(parsed.Ok);
        Assert.NotEmpty(parsed.Errors);
    }

    [Theory]
    [InlineData("spki-sha256:short")]
    [InlineData("sha256:abcdef")]
    [InlineData("")]
    public void Trust_document_rejects_invalid_key_id(string keyId)
    {
        var now = _lab.Pki.Now;
        var json =
            $$"""
            {
              "schemaVersion": 1,
              "sequence": 5,
              "generatedAt": "{{now:O}}",
              "nextUpdate": "{{now.AddDays(1):O}}",
              "publishers": [
                {
                  "publisherId": "his.test.allowed",
                  "keyId": "{{keyId}}",
                  "spkiSha256": "{{TestPki.SpkiHex(_lab.Pki.Allowed)}}",
                  "state": "Active",
                  "notBefore": "{{now.AddDays(-1):O}}",
                  "notAfter": "{{now.AddDays(1):O}}",
                  "allowedPluginIdPrefixes": ["sample."]
                }
              ]
            }
            """;

        var parsed = TrustDocumentReader.ReadTrust(Encoding.UTF8.GetBytes(json));

        Assert.False(parsed.Ok);
        Assert.Contains(parsed.Errors, error => error.Contains("keyId", StringComparison.Ordinal));
    }

    [Fact]
    public void Trust_document_rejects_unknown_publisher_state()
    {
        var now = _lab.Pki.Now;
        var json =
            $$"""
            {
              "schemaVersion": 1,
              "sequence": 5,
              "generatedAt": "{{now:O}}",
              "nextUpdate": "{{now.AddDays(1):O}}",
              "publishers": [
                {
                  "publisherId": "his.test.allowed",
                  "keyId": "{{TestPki.SpkiKeyId(_lab.Pki.Allowed)}}",
                  "spkiSha256": "{{TestPki.SpkiHex(_lab.Pki.Allowed)}}",
                  "state": "active",
                  "notBefore": "{{now.AddDays(-1):O}}",
                  "notAfter": "{{now.AddDays(1):O}}",
                  "allowedPluginIdPrefixes": ["sample."]
                }
              ]
            }
            """;

        var parsed = TrustDocumentReader.ReadTrust(Encoding.UTF8.GetBytes(json));

        Assert.False(parsed.Ok);
        Assert.Contains(parsed.Errors, error => error.Contains("state", StringComparison.Ordinal));
    }

    [Fact]
    public void Revocation_document_rejects_unknown_kind()
    {
        var now = _lab.Pki.Now;
        var json =
            $$"""
            {
              "schemaVersion": 1,
              "sequence": 3,
              "generatedAt": "{{now:O}}",
              "nextUpdate": "{{now.AddDays(1):O}}",
              "entries": [ { "kind": "publisher", "value": "x", "reason": "test", "revokedAt": "{{now:O}}" } ]
            }
            """;

        var parsed = TrustDocumentReader.ReadRevocation(Encoding.UTF8.GetBytes(json));

        Assert.False(parsed.Ok);
        Assert.Contains(parsed.Errors, error => error.Contains("kind", StringComparison.Ordinal));
    }

    [Fact]
    public void Detached_cms_accepts_the_signed_payload_and_rejects_tampering()
    {
        var payload = Encoding.UTF8.GetBytes("{\"sequence\":1}");
        var signature = DetachedCms.SignDetached(payload, _lab.Pki.Root);

        var valid = DetachedCms.VerifyDetached(payload, signature, [_lab.Pki.Root], _lab.Pki.Now);
        Assert.True(valid.SignatureValid);
        Assert.True(valid.ChainTrusted);
        Assert.True(valid.SignerTimeValid);
        Assert.True(valid.Trusted);

        var tampered = DetachedCms.VerifyDetached(Encoding.UTF8.GetBytes("{\"sequence\":2}"), signature, [_lab.Pki.Root], _lab.Pki.Now);
        Assert.False(tampered.SignatureValid);
        Assert.False(tampered.Trusted);
    }

    [Fact]
    public void Detached_cms_signed_outside_the_anchors_is_not_trusted()
    {
        var payload = Encoding.UTF8.GetBytes("{\"sequence\":1}");
        var signature = DetachedCms.SignDetached(payload, _lab.Pki.Rogue);

        var verification = DetachedCms.VerifyDetached(payload, signature, [_lab.Pki.Root], _lab.Pki.Now);

        Assert.True(verification.SignatureValid);
        Assert.False(verification.ChainTrusted);
        Assert.False(verification.Trusted);
    }

    [Fact]
    public async Task Small_clock_skew_is_tolerated_and_large_rollback_is_rejected()
    {
        var package = new PackageVerificationRequest(_lab.PackagePath("valid"));

        var tolerated = await _lab.CreateVerifier(clock: new InMemoryClockHighWater(_lab.Pki.Now.AddMinutes(3)))
            .VerifyAsync(package);
        Assert.True(tolerated.Accepted, tolerated.ReasonCode);

        var rejected = await _lab.CreateVerifier(clock: new InMemoryClockHighWater(_lab.Pki.Now.AddMinutes(6)))
            .VerifyAsync(package);
        Assert.False(rejected.Accepted);
        Assert.Equal(PackageReasonCodes.ClockRollback, rejected.ReasonCode);
    }

    [Fact]
    public async Task Implausible_clock_is_rejected_before_any_package_work()
    {
        var verifier = _lab.CreateVerifier(time: new FixedTimeProvider(new DateTimeOffset(1990, 1, 1, 0, 0, 0, TimeSpan.Zero)));

        var result = await verifier.VerifyAsync(new PackageVerificationRequest(_lab.PackagePath("valid")));

        Assert.False(result.Accepted);
        Assert.Equal(PackageReasonCodes.ClockInvalid, result.ReasonCode);
    }

    [Fact]
    public async Task Revocation_sequence_boundary_is_enforced()
    {
        var atBoundary = await _lab.CreateVerifier(revocationHighWater: _lab.Pki.RevocationSequence)
            .VerifyAsync(new PackageVerificationRequest(_lab.PackagePath("valid")));
        Assert.True(atBoundary.Accepted, atBoundary.ReasonCode);

        var aboveBoundary = await _lab.CreateVerifier(revocationHighWater: _lab.Pki.RevocationSequence + 1)
            .VerifyAsync(new PackageVerificationRequest(_lab.PackagePath("valid")));
        Assert.False(aboveBoundary.Accepted);
        Assert.Equal(PackageReasonCodes.RevocationStale, aboveBoundary.ReasonCode);
    }

    [Fact]
    public async Task Trust_sequence_boundary_is_enforced()
    {
        var atBoundary = await _lab.CreateVerifier(trustHighWater: _lab.Pki.TrustSequence)
            .VerifyAsync(new PackageVerificationRequest(_lab.PackagePath("valid")));
        Assert.True(atBoundary.Accepted, atBoundary.ReasonCode);

        var aboveBoundary = await _lab.CreateVerifier(trustHighWater: _lab.Pki.TrustSequence + 1)
            .VerifyAsync(new PackageVerificationRequest(_lab.PackagePath("valid")));
        Assert.False(aboveBoundary.Accepted);
        Assert.Equal(PackageReasonCodes.TrustStale, aboveBoundary.ReasonCode);
    }

    [Fact]
    public async Task Revocation_missing_signature_is_rejected_even_when_the_document_parses()
    {
        var directory = LabPaths.NewCase("revocation-no-signature");
        File.Copy(_lab.Pki.RevocationJsonPath, Path.Combine(directory, "revocation.json"));
        var material = TrustMaterialLoader.Load(
            new TrustMaterialFiles(
                _lab.Pki.AnchorsPath,
                _lab.Pki.TrustJsonPath,
                _lab.Pki.TrustSignaturePath,
                Path.Combine(directory, "revocation.json"),
                Path.Combine(directory, "revocation.cms")),
            new FixedTimeProvider(_lab.Pki.Now));

        var result = await _lab.CreateVerifier(material: material)
            .VerifyAsync(new PackageVerificationRequest(_lab.PackagePath("valid")));

        Assert.False(result.Accepted);
        Assert.Equal(PackageReasonCodes.RevocationMissing, result.ReasonCode);
    }

    [Fact]
    public void Trust_anchors_are_limited_to_the_configured_slots()
    {
        var directory = LabPaths.NewCase("anchors");
        var certificate = "base64:" + Convert.ToBase64String(_lab.Pki.Root.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Cert));
        var json =
            $$"""
            {
              "schemaVersion": 1,
              "roots": [
                { "slot": "current", "certificate": "{{certificate}}" },
                { "slot": "next", "certificate": "{{certificate}}" },
                { "slot": "old", "certificate": "{{certificate}}" }
              ]
            }
            """;
        var anchorsPath = Path.Combine(directory, "trust-anchors.json");
        File.WriteAllText(anchorsPath, json);

        var material = TrustMaterialLoader.Load(
            new TrustMaterialFiles(anchorsPath, null, null, null, null),
            new FixedTimeProvider(_lab.Pki.Now));

        Assert.Empty(material.RootAnchors);
        Assert.Contains(material.Diagnostics, diagnostic => diagnostic.Contains("two root slots", StringComparison.Ordinal));
    }

    [Fact]
    public void Key_id_is_derived_from_the_spki_not_the_certificate_thumbprint()
    {
        var keyId = TestPki.SpkiKeyId(_lab.Pki.Allowed);
        var spkiHex = TestPki.SpkiHex(_lab.Pki.Allowed);

        Assert.True(TrustDocumentReader.IsKeyId(keyId));
        Assert.Equal(64, spkiHex.Length);
        Assert.DoesNotContain(_lab.Pki.Allowed.Thumbprint, keyId, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Missing_trust_document_refuses_a_new_activation()
    {
        var directory = LabPaths.NewCase("trust-missing");
        var material = TrustMaterialLoader.Load(
            new TrustMaterialFiles(
                _lab.Pki.AnchorsPath,
                Path.Combine(directory, "missing-trust.json"),
                Path.Combine(directory, "missing-trust.cms"),
                _lab.Pki.RevocationJsonPath,
                _lab.Pki.RevocationSignaturePath),
            new FixedTimeProvider(_lab.Pki.Now));

        var result = await _lab.CreateVerifier(material: material)
            .VerifyAsync(new PackageVerificationRequest(_lab.PackagePath("valid")));

        Assert.False(result.Accepted);
        Assert.Equal(PackageReasonCodes.TrustMissing, result.ReasonCode);
    }

    [Fact]
    public void Certificate_purpose_is_enforced_by_the_chain_evaluator()
    {
        var wrongPurpose = _lab.Pki.CreatePublisherWithServerAuthEku("CN=S1 Wrong EKU Publisher", [0x10, 0x77]);
        var chain = ChainTrustEvaluator.Evaluate(wrongPurpose, [_lab.Pki.Root], null, _lab.Pki.Now);

        Assert.False(chain.Trusted);
        Assert.Contains(chain.Statuses, status => status.Contains("NotValidForUsage", StringComparison.OrdinalIgnoreCase));
    }
}
