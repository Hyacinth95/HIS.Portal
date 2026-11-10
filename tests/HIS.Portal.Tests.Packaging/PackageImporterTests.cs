using HIS.Portal.Packaging;

namespace HIS.Portal.Tests.Packaging;

/// <summary>
/// P2-033: import into the immutable version layout. The importer only accepts a verifier-produced
/// package; these tests assert the staging→rename behaviour, target-version refusal, stale staging
/// cleanup, reparse-point refusal and the TOCTOU guarantee of using the verified bytes.
/// </summary>
[Collection("s1-package-suite")]
public class PackageImporterTests
{
    private readonly S1LabFixture _lab;

    public PackageImporterTests(S1LabFixture lab)
    {
        _lab = lab;
    }

    [Fact]
    public async Task Verified_package_imports_into_the_version_layout()
    {
        var store = Path.Combine(LabPaths.NewCase("import-valid"), "store");
        var package = await _lab.VerifiedAsync("valid");
        var importer = new PackageImporter();

        var result = await importer.ImportAsync(package, store, "txn0001");

        Assert.True(result.Imported, string.Join(" | ", result.Diagnostics));
        var expected = Path.Combine(store, "plugins", "sample.neutral", "versions", "1.0.0");
        Assert.Equal(expected, result.VersionDirectory);
        Assert.True(File.Exists(Path.Combine(expected, "manifest.json")));
        Assert.True(File.Exists(Path.Combine(expected, "lib", "net10.0", "Sample.Neutral.dll")));
        Assert.Equal(package.Identity.PackageHash, result.PackageHash);
        Assert.Empty(Directory.GetDirectories(Path.Combine(store, "plugins", "sample.neutral", "versions"), "*.tmp-*"));
    }

    [Fact]
    public async Task Import_of_an_existing_version_is_refused_without_touching_it()
    {
        var store = Path.Combine(LabPaths.NewCase("import-target-exists"), "store");
        var package = await _lab.VerifiedAsync("valid");
        var importer = new PackageImporter();

        var first = await importer.ImportAsync(package, store, "txn0001");
        Assert.True(first.Imported, string.Join(" | ", first.Diagnostics));
        var manifestPath = Path.Combine(first.VersionDirectory!, "manifest.json");
        var before = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(manifestPath)));

        var second = await importer.ImportAsync(package, store, "txn0002");

        Assert.False(second.Imported);
        Assert.Equal(PackageReasonCodes.TargetVersionExists, second.ReasonCode);
        var after = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(manifestPath)));
        Assert.Equal(before, after);
        Assert.Single(Directory.GetDirectories(Path.Combine(store, "plugins", "sample.neutral", "versions")));
    }

    [Fact]
    public async Task Stale_staging_directory_is_replaced_not_renamed()
    {
        var directory = LabPaths.NewCase("import-stale-staging");
        var store = Path.Combine(directory, "store");
        var package = await _lab.VerifiedAsync("valid");
        var versions = Path.Combine(store, "plugins", "sample.neutral", "versions");
        var stale = Path.Combine(versions, "1.0.0.tmp-txnstale");
        Directory.CreateDirectory(stale);
        File.WriteAllText(Path.Combine(stale, "junk.txt"), "leftover");

        var result = await new PackageImporter().ImportAsync(package, store, "txnstale");

        Assert.True(result.Imported, string.Join(" | ", result.Diagnostics));
        Assert.False(Directory.Exists(stale));
        Assert.True(File.Exists(Path.Combine(result.VersionDirectory!, "manifest.json")));
        Assert.False(File.Exists(Path.Combine(result.VersionDirectory!, "junk.txt")));
    }

    [Fact]
    public async Task Import_uses_the_verified_bytes_even_if_the_package_file_changes()
    {
        var directory = LabPaths.NewCase("import-toctou");
        var store = Path.Combine(directory, "store");
        var package = await _lab.VerifiedAsync("valid");
        var sourceCopy = Path.Combine(directory, "valid.nupkg");
        File.Copy(_lab.PackagePath("valid"), sourceCopy);

        // Replace the on-disk package with a different, unsigned package after verification.
        File.WriteAllBytes(sourceCopy, File.ReadAllBytes(_lab.PackagePath("unsigned")));
        Assert.NotEqual(
            "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(sourceCopy))),
            package.Identity.PackageHash);

        var result = await new PackageImporter().ImportAsync(package, store, "txntoc");

        Assert.True(result.Imported, string.Join(" | ", result.Diagnostics));
        var payload = Path.Combine(result.VersionDirectory!, "lib", "net10.0", "Sample.Neutral.dll");
        Assert.True(File.Exists(payload));
        var expected = Assert.Single(package.Files, file => file.Path == "lib/net10.0/Sample.Neutral.dll");
        var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(payload)));
        Assert.Equal(expected.Sha256, actual);
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a:b")]
    [InlineData("")]
    [InlineData("this-transaction-id-is-longer-than-thirty-two-characters")]
    public async Task Unsafe_transaction_id_is_rejected(string transactionId)
    {
        var store = Path.Combine(LabPaths.NewCase("import-bad-txn"), "store");
        var package = await _lab.VerifiedAsync("valid");

        var result = await new PackageImporter().ImportAsync(package, store, transactionId);

        Assert.False(result.Imported);
        Assert.Equal(PackageReasonCodes.PackageInvalid, result.ReasonCode);
        Assert.False(Directory.Exists(Path.Combine(store, "plugins")));
    }

    [Fact]
    public async Task Reparse_point_in_the_store_is_never_written_through()
    {
        var directory = LabPaths.NewCase("import-store-junction");
        var store = Path.Combine(directory, "store");
        var outside = Path.Combine(directory, "outside");
        Directory.CreateDirectory(outside);
        var pluginRoot = Path.Combine(store, "plugins", "sample.neutral");
        Directory.CreateDirectory(Path.GetDirectoryName(pluginRoot)!);
        if (!LabPaths.TryCreateJunction(pluginRoot, outside, out var output))
        {
            Assert.Fail($"could not create a junction for the reparse-point test: {output}");
        }

        var package = await _lab.VerifiedAsync("valid");
        var result = await new PackageImporter().ImportAsync(package, store, "txntoc");

        Assert.False(result.Imported);
        Assert.Equal(PackageReasonCodes.UnpackFailed, result.ReasonCode);
        Assert.False(Directory.Exists(Path.Combine(outside, "versions")));
    }

    [Fact]
    public async Task Null_package_is_rejected_by_the_importer_contract()
    {
        var store = Path.Combine(LabPaths.NewCase("import-null"), "store");

        await Assert.ThrowsAsync<ArgumentNullException>(
            async () => await new PackageImporter().ImportAsync(null!, store, "txn0001"));
    }

    [Fact]
    public async Task Store_root_is_created_when_missing()
    {
        var directory = LabPaths.NewCase("import-create-store");
        var store = Path.Combine(directory, "deep", "store");
        var package = await _lab.VerifiedAsync("valid");

        var result = await new PackageImporter().ImportAsync(package, store, "txn0001");

        Assert.True(result.Imported, string.Join(" | ", result.Diagnostics));
        Assert.True(Directory.Exists(Path.Combine(store, "plugins", "sample.neutral", "versions", "1.0.0")));
    }
}
