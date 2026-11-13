using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Packaging;

/// <summary>
/// Stable rejection reasons (implementation design section 6.1.4). Every rejection produced by
/// this assembly uses one of these codes; free text only ever appears in diagnostics.
/// </summary>
public static class PackageReasonCodes
{
    public const string PackageInvalid = "PackageInvalid";

    public const string PackageTooLarge = "PackageTooLarge";

    public const string Unsigned = "Unsigned";

    public const string RepositoryOnlySignature = "RepositoryOnlySignature";

    public const string SignatureInvalid = "SignatureInvalid";

    public const string IntegrityInvalid = "IntegrityInvalid";

    public const string ChainUntrusted = "ChainUntrusted";

    public const string PinMismatch = "PinMismatch";

    public const string KeyRetired = "KeyRetired";

    public const string CertificateTimeInvalid = "CertificateTimeInvalid";

    public const string RevocationKnown = "RevocationKnown";

    public const string RevocationMissing = "RevocationMissing";

    public const string RevocationStale = "RevocationStale";

    public const string TrustMissing = "TrustMissing";

    public const string TrustStale = "TrustStale";

    public const string ClockRollback = "ClockRollback";

    public const string ClockInvalid = "ClockInvalid";

    public const string ManifestInvalid = "ManifestInvalid";

    public const string ManifestMismatch = "ManifestMismatch";

    public const string HostOrSdkIncompatible = "HostOrSdkIncompatible";

    public const string DependencyMissing = "DependencyMissing";

    public const string DependencyCycle = "DependencyCycle";

    public const string PolicyDenied = "PolicyDenied";

    public const string UnsafePath = "UnsafePath";

    public const string UnpackFailed = "UnpackFailed";

    public const string TargetVersionExists = "TargetVersionExists";
}

/// <summary>Why a package is being verified. Retention may accept a retired but unrevoked key.</summary>
public enum PackageVerificationPurpose
{
    NewActivation,
    RetainedReverification,
}

/// <summary>Signer facts derived from the Author signature certificate, never from the manifest.</summary>
public sealed record SignerIdentity(
    string? PublisherId,
    string KeyId,
    string SpkiSha256,
    string SerialNumber,
    DateTimeOffset NotBefore,
    DateTimeOffset NotAfter,
    string Subject,
    string Thumbprint)
{
    /// <summary><c>keyId = "spki-sha256:" + base64url(SHA-256(SPKI))</c> per design section 6.2.2.</summary>
    public static string BuildKeyId(ReadOnlySpan<byte> subjectPublicKeyInfo)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(subjectPublicKeyInfo);
        return "spki-sha256:" + System.Buffers.Text.Base64Url.EncodeToString(hash);
    }

    /// <summary>Lowercase hex SHA-256 of the SPKI, the diagnostic pin stored in trust.json.</summary>
    public static string BuildSpkiHex(ReadOnlySpan<byte> subjectPublicKeyInfo) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(subjectPublicKeyInfo));
}

/// <summary>
/// Verification result shape from the implementation design. It carries no plugin instance and no
/// mutable state; an accepted result still needs state commit (S2) before anything is activated.
/// </summary>
public sealed record PackageVerificationResult(
    bool Accepted,
    string? ReasonCode,
    PackageIdentity? Package,
    SignerIdentity? Signer,
    string? TrustSequence,
    string? RevocationSequence,
    DateTimeOffset VerifiedAt,
    IReadOnlyList<string> Diagnostics)
{
    public static PackageVerificationResult Reject(
        string reasonCode,
        DateTimeOffset verifiedAt,
        IEnumerable<string>? diagnostics = null,
        PackageIdentity? package = null,
        SignerIdentity? signer = null,
        string? trustSequence = null,
        string? revocationSequence = null) =>
        new(
            false,
            reasonCode,
            package,
            signer,
            trustSequence,
            revocationSequence,
            verifiedAt,
            diagnostics?.ToArray() ?? Array.Empty<string>());

    public static PackageVerificationResult Accept(
        PackageIdentity package,
        SignerIdentity signer,
        DateTimeOffset verifiedAt,
        string? trustSequence,
        string? revocationSequence,
        IEnumerable<string>? diagnostics = null) =>
        new(
            true,
            null,
            package,
            signer,
            trustSequence,
            revocationSequence,
            verifiedAt,
            diagnostics?.ToArray() ?? Array.Empty<string>());
}

/// <summary>Input for verification. The path is read exactly once into an immutable buffer.</summary>
public sealed record PackageVerificationRequest(
    string PackagePath,
    string? CurrentVersion = null,
    PackageVerificationPurpose Purpose = PackageVerificationPurpose.NewActivation)
{
    public static PackageVerificationRequest For(string packagePath) => new(packagePath);
}

/// <summary>Verifier port. The implementation is <see cref="PackageVerifier"/>.</summary>
public interface IPackageVerifier
{
    ValueTask<PackageVerificationResult> VerifyAsync(
        PackageVerificationRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Result of a verification that may proceed to import. <see cref="Package"/> is non-null only
/// when every pre-extraction step passed, and it carries the exact verified bytes.
/// </summary>
public sealed record PackageVerificationOutcome(
    PackageVerificationResult Result,
    VerifiedPackage? Package);

/// <summary>Importer port. It only accepts a package that a verifier produced.</summary>
public interface IPackageImporter
{
    ValueTask<PackageImportResult> ImportAsync(
        VerifiedPackage package,
        string storeRoot,
        string transactionId,
        CancellationToken cancellationToken = default);
}

/// <summary>One file of a verified package: relative path, length and lowercase SHA-256.</summary>
public sealed record VerifiedFile(string Path, long Length, string Sha256);

/// <summary>
/// The verified package handed from verification to import. The payload bytes are the same
/// immutable buffer that was hashed and signature-checked, so a changed file on disk after
/// verification can never reach extraction (TOCTOU). The public surface exposes the bytes only as
/// a <see cref="ReadOnlySpan{T}"/> and the file list as a read-only collection, so a caller cannot
/// retrieve a mutable backing array/list and alter what import will use (S1 R1 contract fix).
/// </summary>
public sealed class VerifiedPackage
{
    private readonly byte[] _bytes;
    private readonly System.Collections.ObjectModel.ReadOnlyCollection<VerifiedFile> _files;

    internal VerifiedPackage(
        PackageIdentity identity,
        byte[] bytes,
        PluginManifestDocument manifest,
        IReadOnlyList<VerifiedFile> files,
        SignerIdentity signer,
        DateTimeOffset verifiedAt,
        string? trustSequence,
        string? revocationSequence)
    {
        _bytes = bytes;
        _files = Array.AsReadOnly(files.ToArray());
        Identity = identity;
        Manifest = manifest;
        Signer = signer;
        VerifiedAt = verifiedAt;
        TrustSequence = trustSequence;
        RevocationSequence = revocationSequence;
    }

    public PackageIdentity Identity { get; }

    /// <summary>The exact verified package bytes as a read-only span (no mutable array escape).</summary>
    public ReadOnlySpan<byte> Bytes => _bytes;

    /// <summary>Number of verified package bytes.</summary>
    public int Length => _bytes.Length;

    /// <summary>Internal handoff buffer used by the importer/extractor on the same immutable bytes.</summary>
    internal ReadOnlyMemory<byte> BytesMemory => _bytes;

    public PluginManifestDocument Manifest { get; }

    public System.Collections.ObjectModel.ReadOnlyCollection<VerifiedFile> Files => _files;

    public SignerIdentity Signer { get; }

    public DateTimeOffset VerifiedAt { get; }

    public string? TrustSequence { get; }

    public string? RevocationSequence { get; }

    /// <summary>
    /// Returns the bytes of one verified package-relative file from the same immutable package buffer
    /// that was signature-checked. The caller executes these bytes; it never re-opens a mutable path
    /// after verification.
    /// </summary>
    public byte[] ReadVerifiedFileBytes(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        var normalized = relativePath.Replace('\\', '/');
        using var stream = new MemoryStream(_bytes, writable: false);
        using var archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Read, leaveOpen: false);
        var entry = archive.GetEntry(normalized)
                    ?? archive.Entries.FirstOrDefault(item =>
                        string.Equals(item.FullName.Replace('\\', '/'), normalized, StringComparison.OrdinalIgnoreCase));
        if (entry is null || entry.FullName.EndsWith("/", StringComparison.Ordinal))
            throw new FileNotFoundException($"verified package file '{normalized}' is missing from the immutable package bytes");

        using var input = entry.Open();
        using var output = new MemoryStream((int)Math.Min(int.MaxValue, entry.Length));
        input.CopyTo(output);
        var bytes = output.ToArray();
        var expected = _files.FirstOrDefault(file => string.Equals(file.Path, normalized, StringComparison.OrdinalIgnoreCase));
        if (expected is not null)
        {
            var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            if (!string.Equals(actual, expected.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"verified package bytes for '{normalized}' changed the signed inventory hash");
        }

        return bytes;
    }
}

/// <summary>Manifest text and hash exactly as read from the signed package.</summary>
public sealed record PluginManifestDocument(string Json, string Sha256, HIS.Portal.SDK.Manifest.PluginManifest Model);

/// <summary>Result of an import. No partially written version directory survives a failure.</summary>
public sealed record PackageImportResult(
    bool Imported,
    string? ReasonCode,
    string? VersionDirectory,
    string? StagingDirectory,
    string? PackageHash,
    IReadOnlyList<string> Diagnostics)
{
    public static PackageImportResult Reject(
        string reasonCode,
        IEnumerable<string>? diagnostics = null,
        string? stagingDirectory = null,
        string? packageHash = null) =>
        new(false, reasonCode, null, stagingDirectory, packageHash, diagnostics?.ToArray() ?? Array.Empty<string>());

    public static PackageImportResult Success(
        string versionDirectory,
        string packageHash,
        IEnumerable<string>? diagnostics = null) =>
        new(true, null, versionDirectory, null, packageHash, diagnostics?.ToArray() ?? Array.Empty<string>());
}
