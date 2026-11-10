using System.Text;
using HIS.Portal.Packaging;
using HIS.Portal.PackageTool;

namespace HIS.Portal.Tests.Packaging;

/// <summary>
/// P2-033: safe extraction. Every case is a package that passed the verifier's shape checks or a
/// hostile ZIP aimed at the extractor directly; the extractor must reject without leaving a tree.
/// </summary>
public class SafeExtractionTests
{
    private static readonly string Manifest = PackageFactory.ManifestJson();

    private static byte[] Zip(params (string Path, string Content)[] entries) =>
        PackageFactory.CreateRawZip(entries.Select(entry => (entry.Path, Encoding.UTF8.GetBytes(entry.Content))));

    private static byte[] ZipWithAttack(string attackPath, byte[]? content = null) =>
        PackageFactory.CreateRawZip(
        [
            ("manifest.json", Encoding.UTF8.GetBytes(Manifest)),
            (attackPath, content ?? Encoding.UTF8.GetBytes("attack")),
        ]);

    private static async Task<ExtractionResult> ExtractAsync(byte[] package, string destination, PackagePolicy? policy = null) =>
        await SafePackageExtractor.ExtractAsync(package, destination, policy);

    [Fact]
    public async Task Valid_package_extracts_payload_with_matching_hashes()
    {
        var directory = LabPaths.NewCase("extract-valid");
        var destination = Path.Combine(directory, "stage");
        var package = Zip(
            ("manifest.json", Manifest),
            ("lib/net10.0/Sample.Neutral.dll", "payload"),
            ("assets/readme.txt", "readme"),
            ("assets/empty.bin", string.Empty));

        var result = await ExtractAsync(package, destination);

        Assert.True(result.Ok, result.Detail);
        Assert.Equal(5, result.Files.Count); // four payload files plus the root nuspec
        Assert.True(File.Exists(Path.Combine(destination, "lib", "net10.0", "Sample.Neutral.dll")));
        Assert.True(File.Exists(Path.Combine(destination, "assets", "readme.txt")));
        Assert.Equal(0, Assert.Single(result.Files, file => file.Path == "assets/empty.bin").Length);
        var expected = Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("payload")));
        Assert.Equal(expected, Assert.Single(result.Files, file => file.Path == "lib/net10.0/Sample.Neutral.dll").Sha256);
    }

    [Theory]
    [InlineData("../escape.dll")]
    [InlineData("lib/../../escape.dll")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/Windows/evil.dll")]
    [InlineData("//server/share/evil.dll")]
    [InlineData("lib\\net10.0\\evil.dll")]
    [InlineData("lib/evil.dll:stream")]
    [InlineData("lib/CON")]
    [InlineData("lib/NUL.dll")]
    [InlineData("lib/COM1")]
    [InlineData("lib/trailing.")]
    [InlineData("lib/trailing ")]
    [InlineData("lib/./evil.dll")]
    public async Task Unsafe_entry_name_is_rejected_and_cleaned_up(string attackPath)
    {
        var directory = LabPaths.NewCase("extract-path");
        var destination = Path.Combine(directory, "stage");

        var result = await ExtractAsync(ZipWithAttack(attackPath), destination);

        Assert.False(result.Ok);
        Assert.Equal(PackageReasonCodes.UnsafePath, result.ReasonCode);
        Assert.False(Directory.Exists(destination), "a failed extraction must not leave a staging tree");
    }

    [Fact]
    public async Task Case_colliding_entry_names_are_rejected()
    {
        var directory = LabPaths.NewCase("extract-duplicate-case");
        var destination = Path.Combine(directory, "stage");
        var package = Zip(
            ("manifest.json", Manifest),
            ("lib/net10.0/Sample.Neutral.dll", "one"),
            ("lib/net10.0/sample.neutral.DLL", "two"));

        var result = await ExtractAsync(package, destination);

        Assert.False(result.Ok);
        Assert.Equal(PackageReasonCodes.UnsafePath, result.ReasonCode);
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task Too_long_path_is_rejected()
    {
        var directory = LabPaths.NewCase("extract-long-path");
        var destination = Path.Combine(directory, "stage");
        var longName = "lib/" + new string('a', 250) + ".dll";

        var result = await ExtractAsync(ZipWithAttack(longName), destination);

        Assert.False(result.Ok);
        Assert.Equal(PackageReasonCodes.UnsafePath, result.ReasonCode);
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task Too_deep_path_is_rejected()
    {
        var directory = LabPaths.NewCase("extract-deep");
        var destination = Path.Combine(directory, "stage");
        var deep = string.Join('/', Enumerable.Repeat("d", 33)) + "/x.dll";

        var result = await ExtractAsync(ZipWithAttack(deep), destination);

        Assert.False(result.Ok);
        Assert.Equal(PackageReasonCodes.UnsafePath, result.ReasonCode);
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task File_count_quota_is_enforced()
    {
        var directory = LabPaths.NewCase("extract-count");
        var destination = Path.Combine(directory, "stage");
        var package = Zip(
            ("manifest.json", Manifest),
            ("lib/a.dll", "a"),
            ("lib/b.dll", "b"),
            ("lib/c.dll", "c"),
            ("lib/d.dll", "d"));

        var result = await ExtractAsync(package, destination, new PackagePolicy(MaxFiles: 3));

        Assert.False(result.Ok);
        Assert.Equal(PackageReasonCodes.PackageTooLarge, result.ReasonCode);
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task Expanded_size_quota_is_enforced()
    {
        var directory = LabPaths.NewCase("extract-size");
        var destination = Path.Combine(directory, "stage");
        var package = ZipWithAttack("lib/big.bin", new byte[2 * 1024 * 1024]);

        var result = await ExtractAsync(package, destination, new PackagePolicy(MaxExpandedBytes: 1024 * 1024));

        Assert.False(result.Ok);
        Assert.Equal(PackageReasonCodes.PackageTooLarge, result.ReasonCode);
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task Compression_ratio_bomb_is_rejected()
    {
        var directory = LabPaths.NewCase("extract-ratio");
        var destination = Path.Combine(directory, "stage");
        var package = ZipWithAttack("lib/bomb.bin", new byte[1024 * 1024]);

        var result = await ExtractAsync(
            package,
            destination,
            new PackagePolicy(MaxCompressionRatio: 2, MinRatioCheckBytes: 1024));

        Assert.False(result.Ok);
        Assert.Equal(PackageReasonCodes.PackageTooLarge, result.ReasonCode);
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task Unix_symlink_entry_is_rejected()
    {
        var directory = LabPaths.NewCase("extract-symlink");
        var destination = Path.Combine(directory, "stage");
        var package = PackageFactory.CreateRawZip(
        [
            ("manifest.json", Encoding.UTF8.GetBytes(Manifest), 0),
            ("lib/net10.0/link.dll", Encoding.UTF8.GetBytes("target"), unchecked((int)0xA1FF0000)),
        ]);

        var result = await ExtractAsync(package, destination);

        Assert.False(result.Ok);
        Assert.Equal(PackageReasonCodes.UnsafePath, result.ReasonCode);
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task Windows_reparse_point_entry_is_rejected()
    {
        var directory = LabPaths.NewCase("extract-reparse-entry");
        var destination = Path.Combine(directory, "stage");
        var package = PackageFactory.CreateRawZip(
        [
            ("manifest.json", Encoding.UTF8.GetBytes(Manifest), 0),
            ("lib/net10.0/link.dll", Encoding.UTF8.GetBytes("target"), 0x400),
        ]);

        var result = await ExtractAsync(package, destination);

        Assert.False(result.Ok);
        Assert.Equal(PackageReasonCodes.UnsafePath, result.ReasonCode);
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task Install_script_entry_is_rejected()
    {
        var directory = LabPaths.NewCase("extract-script");
        var destination = Path.Combine(directory, "stage");

        var result = await ExtractAsync(ZipWithAttack("tools/install.ps1"), destination);

        Assert.False(result.Ok);
        Assert.Equal(PackageReasonCodes.UnsafePath, result.ReasonCode);
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task Host_shared_assembly_entry_is_rejected()
    {
        var directory = LabPaths.NewCase("extract-shared");
        var destination = Path.Combine(directory, "stage");

        var result = await ExtractAsync(ZipWithAttack("lib/net10.0/HIS.Portal.SDK.dll"), destination);

        Assert.False(result.Ok);
        Assert.Equal(PackageReasonCodes.UnsafePath, result.ReasonCode);
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task Package_without_manifest_is_rejected()
    {
        var directory = LabPaths.NewCase("extract-no-manifest");
        var destination = Path.Combine(directory, "stage");
        var package = Zip(("lib/net10.0/Sample.Neutral.dll", "payload"));

        var result = await ExtractAsync(package, destination);

        Assert.False(result.Ok);
        Assert.Equal(PackageReasonCodes.UnsafePath, result.ReasonCode);
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public async Task Existing_destination_is_never_extracted_into()
    {
        var directory = LabPaths.NewCase("extract-existing");
        var destination = Path.Combine(directory, "stage");
        Directory.CreateDirectory(destination);
        var marker = Path.Combine(destination, "marker.txt");
        File.WriteAllText(marker, "keep");

        var result = await ExtractAsync(Zip(("manifest.json", Manifest)), destination);

        Assert.False(result.Ok);
        Assert.Equal(PackageReasonCodes.UnpackFailed, result.ReasonCode);
        Assert.True(File.Exists(marker));
        Assert.Equal("keep", File.ReadAllText(marker));
    }

    [Fact]
    public async Task Junction_destination_is_never_followed()
    {
        var directory = LabPaths.NewCase("extract-junction");
        var target = Path.Combine(directory, "target");
        var destination = Path.Combine(directory, "junction");
        Directory.CreateDirectory(target);
        if (!LabPaths.TryCreateJunction(destination, target, out var output))
        {
            Assert.Fail($"could not create a junction for the reparse-point test: {output}");
        }

        var result = await ExtractAsync(Zip(("manifest.json", Manifest)), destination);

        Assert.False(result.Ok);
        Assert.Equal(PackageReasonCodes.UnpackFailed, result.ReasonCode);
        Assert.Empty(Directory.GetFileSystemEntries(target));
    }

    [Fact]
    public async Task Non_zip_payload_is_rejected()
    {
        var directory = LabPaths.NewCase("extract-not-zip");
        var destination = Path.Combine(directory, "stage");

        var result = await ExtractAsync(Encoding.UTF8.GetBytes("this is not a zip"), destination);

        Assert.False(result.Ok);
        Assert.Equal(PackageReasonCodes.UnpackFailed, result.ReasonCode);
        Assert.False(Directory.Exists(destination));
    }
}
