using HIS.Portal.PackageTool;
using HIS.Portal.Packaging;
using HIS.Portal.Packaging.Trust;
using HIS.Portal.SDK.Packaging;

namespace HIS.Portal.Tests.Packaging;

/// <summary>
/// P2-030 / P2-031 / P2-032: the pre-agreed signature vector matrix. The nine required vector
/// classes are asserted by id, and the whole matrix must match its expectation exactly.
/// </summary>
[Collection("s1-package-suite")]
public class PackageVectorTests
{
    private static readonly string[] RequiredVectorIds =
    [
        "valid",
        "unsigned",
        "bad-signature",
        "content-tampered",
        "other-publisher",
        "revoked",
        "expired",
        "revocation-stale",
        "rogue-root",
    ];

    private readonly S1LabFixture _lab;

    public PackageVectorTests(S1LabFixture lab)
    {
        _lab = lab;
    }

    [Fact]
    public async Task Every_vector_matches_its_expectation()
    {
        var results = await _lab.ResultsAsync();
        var failures = results.Where(result => !result.Pass).ToArray();

        Assert.True(
            failures.Length == 0,
            string.Join(
                Environment.NewLine,
                failures.Select(failure =>
                    $"{failure.Id}: expected {(failure.ExpectedAccepted ? "ACCEPT" : failure.ExpectedReasonCode)} but got {(failure.Accepted ? "ACCEPT" : failure.ReasonCode)} [{string.Join(" | ", failure.Diagnostics)}]")));
        Assert.True(results.Count >= 40, $"vector suite has only {results.Count} cases");
    }

    [Theory]
    [MemberData(nameof(RequiredVectorIdsData))]
    public async Task Required_vector_class_passes(string id)
    {
        var results = await _lab.ResultsAsync();
        var result = Assert.Single(results, candidate => candidate.Id == id);

        Assert.True(result.Pass, $"{id}: expected {result.ExpectedDecision}/{result.ExpectedReasonCode} but got {result.Decision}/{result.ReasonCode}");
    }

    [Fact]
    public async Task Required_vector_ids_are_all_present()
    {
        var results = await _lab.ResultsAsync();
        var ids = results.Select(result => result.Id).ToHashSet(StringComparer.Ordinal);

        foreach (var required in RequiredVectorIds)
        {
            Assert.Contains(required, ids);
        }
    }

    [Fact]
    public async Task Rejected_verification_never_returns_a_verified_package()
    {
        var outcome = await _lab.VerifyForImportAsync("content-tampered");

        Assert.False(outcome.Result.Accepted);
        Assert.Equal(PackageReasonCodes.IntegrityInvalid, outcome.Result.ReasonCode);
        Assert.Null(outcome.Package);
    }

    [Fact]
    public async Task Accepted_package_hash_is_the_hash_of_the_verified_bytes()
    {
        var outcome = await _lab.VerifyForImportAsync("valid");

        Assert.True(outcome.Result.Accepted);
        Assert.NotNull(outcome.Package);
        var expected = "sha256:" + Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(outcome.Package!.Bytes));
        Assert.Equal(expected, outcome.Result.Package!.PackageHash);
        Assert.Equal(expected, outcome.Package.Identity.PackageHash);
        Assert.Equal("sample.neutral", outcome.Package.Identity.PluginId.Value);
        Assert.Equal("1.0.0", outcome.Package.Identity.Version);
    }

    [Fact]
    public async Task Verified_package_exposes_signer_identity_and_trust_sequences()
    {
        var outcome = await _lab.VerifyForImportAsync("valid");

        var signer = outcome.Result.Signer!;
        Assert.Equal("his.test.allowed", signer.PublisherId);
        Assert.StartsWith("spki-sha256:", signer.KeyId, StringComparison.Ordinal);
        Assert.Equal("1001", signer.SerialNumber);
        Assert.Equal(TestPki.SpkiHex(_lab.Pki.Allowed), signer.SpkiSha256);
        Assert.Equal(_lab.Pki.TrustSequence.ToString(System.Globalization.CultureInfo.InvariantCulture), outcome.Result.TrustSequence);
        Assert.Equal(_lab.Pki.RevocationSequence.ToString(System.Globalization.CultureInfo.InvariantCulture), outcome.Result.RevocationSequence);
    }

    [Fact]
    public async Task Verified_files_match_the_extracted_payload_hashes()
    {
        var package = await _lab.VerifiedAsync("valid");
        var directory = LabPaths.NewCase("verified-payload");
        var extraction = await SafePackageExtractor.ExtractAsync(package.BytesMemory, Path.Combine(directory, "stage"));

        Assert.True(extraction.Ok, extraction.Detail);
        Assert.Equal(package.Files.Count, extraction.Files.Count);
        foreach (var expected in package.Files)
        {
            var actual = Assert.Single(extraction.Files, file => string.Equals(file.Path, expected.Path, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(expected.Length, actual.Length);
            Assert.Equal(expected.Sha256, actual.Sha256);
        }
    }

    [Fact]
    public async Task Manifest_in_the_verified_package_is_the_signed_manifest()
    {
        var package = await _lab.VerifiedAsync("valid");

        Assert.Equal("sample.neutral", package.Manifest.Model.Id);
        Assert.Equal(
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(package.Manifest.Json))),
            package.Manifest.Sha256);
    }

    [Fact]
    public async Task Publisher_pin_is_bound_to_the_certificate_spki_and_key_id()
    {
        var outcome = await _lab.VerifyForImportAsync("valid");
        var publisher = _lab.Pki.Publisher("his.test.allowed", _lab.Pki.Allowed, TrustKeyState.Active);

        Assert.Equal(publisher.KeyId, outcome.Result.Signer!.KeyId);
        Assert.Equal(publisher.SpkiSha256, outcome.Result.Signer.SpkiSha256);
        Assert.True(TrustDocumentReader.IsKeyId(outcome.Result.Signer.KeyId));
    }

    public static IEnumerable<object[]> RequiredVectorIdsData() =>
        RequiredVectorIds.Select(id => new object[] { id });
}
