using System.Security.Cryptography;
using HIS.Portal.SDK.Manifest;

namespace HIS.Portal.Packaging;

/// <summary>
/// Imports a verified package into the immutable version layout
/// <c>&lt;storeRoot&gt;/plugins/&lt;pluginId&gt;/versions/&lt;version&gt;</c> (task P2-033; S1 R1
/// hardened). Extraction happens only in a unique <c>&lt;version&gt;.tmp-&lt;txnId&gt;-&lt;rand&gt;</c>
/// directory and the final directory appears through a single same-volume directory rename. Before
/// the rename the staged files are re-read from disk and compared byte-for-byte with the verified
/// inventory; a failed import never leaves a discoverable half version, and deletion never recurses
/// through a link.
/// </summary>
public sealed class PackageImporter : IPackageImporter
{
    public const string StagingInfix = ".tmp-";

    private static readonly char[] InvalidTransactionCharacters = ['/', '\\', ':', '.', ' '];

    private readonly PackagePolicy _policy;

    public PackageImporter(PackagePolicy? policy = null)
    {
        _policy = policy ?? PackagePolicy.TestDefault;
    }

    public ValueTask<PackageImportResult> ImportAsync(
        VerifiedPackage package,
        string storeRoot,
        string transactionId,
        CancellationToken cancellationToken = default) =>
        ImportCoreAsync(package, storeRoot, transactionId, beforeInventoryCheck: null, beforeMove: null, cancellationToken);

    /// <summary>Test-only seams: deterministic tamper windows between extraction, check and rename.</summary>
    internal ValueTask<PackageImportResult> ImportAsync(
        VerifiedPackage package,
        string storeRoot,
        string transactionId,
        Action<string>? beforeInventoryCheck,
        Action<string>? beforeMove,
        CancellationToken cancellationToken) =>
        ImportCoreAsync(package, storeRoot, transactionId, beforeInventoryCheck, beforeMove, cancellationToken);

    private async ValueTask<PackageImportResult> ImportCoreAsync(
        VerifiedPackage package,
        string storeRoot,
        string transactionId,
        Action<string>? beforeInventoryCheck,
        Action<string>? beforeMove,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrWhiteSpace(storeRoot);

        if (!IsValidTransactionId(transactionId))
        {
            return PackageImportResult.Reject(
                PackageReasonCodes.PackageInvalid,
                [$"transaction id '{transactionId}' is not a safe path segment"]);
        }

        var identity = package.Identity;
        var packageHash = ComputePackageHash(package.BytesMemory.Span);
        if (!string.Equals(packageHash, identity.PackageHash, StringComparison.OrdinalIgnoreCase))
        {
            return PackageImportResult.Reject(
                PackageReasonCodes.IntegrityInvalid,
                [$"verified package hash '{identity.PackageHash}' does not match the verified bytes '{packageHash}'"],
                packageHash: packageHash);
        }

        if (!ManifestSyntax.TryValidatePluginId(identity.PluginId.Value, out var idReason))
        {
            return PackageImportResult.Reject(PackageReasonCodes.PackageInvalid, [$"plugin id is not a safe directory name: {idReason}"]);
        }

        var root = Path.GetFullPath(storeRoot);
        if (!Path.IsPathRooted(root))
        {
            return PackageImportResult.Reject(PackageReasonCodes.UnpackFailed, ["store root is not absolute"]);
        }

        var version = identity.Version;
        if (!ManifestSyntax.IsSafeRelativePackagePath(version, out var versionReason) || version.Contains('/', StringComparison.Ordinal))
        {
            return PackageImportResult.Reject(PackageReasonCodes.PackageInvalid, [$"version is not a safe directory name: {versionReason}"]);
        }

        var staging = string.Empty;
        var versionsRoot = string.Empty;
        try
        {
            // Validate every existing component from the volume root before creating anything: a
            // junction above the store root must not be written through (R1-05).
            SecurePath.EnsureDirectory(root);

            var pluginsRoot = SecurePath.EnsureChildDirectory(root, "plugins");
            var pluginRoot = SecurePath.EnsureChildDirectory(pluginsRoot, identity.PluginId.Value);
            versionsRoot = SecurePath.EnsureChildDirectory(pluginRoot, "versions");

            var finalDirectory = Path.Combine(versionsRoot, version);
            if (Directory.Exists(finalDirectory) || File.Exists(finalDirectory))
            {
                if (Directory.Exists(finalDirectory) && SecurePath.IsReparsePoint(finalDirectory))
                {
                    return PackageImportResult.Reject(PackageReasonCodes.UnsafePath, [$"final version path '{finalDirectory}' is a reparse point"], packageHash: packageHash);
                }

                return PackageImportResult.Reject(
                    PackageReasonCodes.TargetVersionExists,
                    [$"version directory '{finalDirectory}' already exists"],
                    packageHash: packageHash);
            }

            // Remove only inert staging siblings; the delete helper refuses to follow links.
            foreach (var stale in Directory.EnumerateDirectories(versionsRoot, version + StagingInfix + "*"))
            {
                TryDeleteStaging(versionsRoot, stale);
            }

            // The extractor creates the staging directory itself (exclusive fresh directory) after
            // validating its parent chain; a random suffix keeps concurrent imports apart.
            var stagingName = version + StagingInfix + transactionId + "-" + RandomSuffix();
            staging = Path.Combine(versionsRoot, stagingName);
            if (!SecurePath.IsUnder(versionsRoot, staging)
                || Directory.Exists(staging)
                || File.Exists(staging))
            {
                throw new IOException($"staging path '{staging}' is not a fresh path under the versions root");
            }

            var extraction = await SafePackageExtractor
                .ExtractAsync(package.BytesMemory, staging, _policy, cancellationToken)
                .ConfigureAwait(false);
            if (!extraction.Ok)
            {
                TryDeleteStaging(versionsRoot, staging);
                return PackageImportResult.Reject(
                    extraction.ReasonCode ?? PackageReasonCodes.UnpackFailed,
                    extraction.Diagnostics,
                    stagingDirectory: staging,
                    packageHash: packageHash);
            }

            beforeInventoryCheck?.Invoke(staging);

            // Disk is the evidence, not the extraction stream: re-read and compare the exact tree.
            // The handle-resolved final path proves staging still names this directory, not a link.
            SecurePath.EnsureChain(versionsRoot, staging);
            SecurePath.VerifyFinalPath(staging, staging);
            var inventory = StagingInventory.Verify(staging, package.Files, package.Manifest.Sha256);
            if (!inventory.Ok)
            {
                TryDeleteStaging(versionsRoot, staging);
                return PackageImportResult.Reject(
                    inventory.Code ?? PackageReasonCodes.IntegrityInvalid,
                    [inventory.Detail ?? "staged inventory does not match the verified package"],
                    stagingDirectory: staging,
                    packageHash: packageHash);
            }

            beforeMove?.Invoke(staging);

            // Final pre-commit re-check: staging is still a real directory under this versions root
            // and still matches the authenticated inventory. Nothing may change between here and
            // the rename (no awaits in this region).
            SecurePath.EnsureChain(versionsRoot, staging);
            SecurePath.VerifyFinalPath(staging, staging);
            var finalInventory = StagingInventory.Verify(staging, package.Files, package.Manifest.Sha256);
            if (!finalInventory.Ok)
            {
                TryDeleteStaging(versionsRoot, staging);
                return PackageImportResult.Reject(
                    finalInventory.Code ?? PackageReasonCodes.IntegrityInvalid,
                    [finalInventory.Detail ?? "staged inventory changed before publication"],
                    stagingDirectory: staging,
                    packageHash: packageHash);
            }

            if (Directory.Exists(finalDirectory) || File.Exists(finalDirectory))
            {
                TryDeleteStaging(versionsRoot, staging);
                return PackageImportResult.Reject(
                    PackageReasonCodes.TargetVersionExists,
                    [$"version directory '{finalDirectory}' appeared during import"],
                    stagingDirectory: staging,
                    packageHash: packageHash);
            }

            Directory.Move(staging, finalDirectory);
            return PackageImportResult.Success(finalDirectory, packageHash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (staging.Length > 0 && versionsRoot.Length > 0)
            {
                TryDeleteStaging(versionsRoot, staging);
            }

            return PackageImportResult.Reject(
                ex is InvalidDataException ? PackageReasonCodes.PackageInvalid : PackageReasonCodes.UnpackFailed,
                [ex.Message],
                packageHash: packageHash);
        }
    }

    private static bool IsValidTransactionId(string transactionId)
    {
        if (string.IsNullOrWhiteSpace(transactionId) || transactionId.Length > 32)
        {
            return false;
        }

        foreach (var character in transactionId)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_'))
            {
                return false;
            }
        }

        return !transactionId.StartsWith('-');
    }

    private static string RandomSuffix() =>
        Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));

    private static string ComputePackageHash(ReadOnlySpan<byte> bytes) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static void TryDeleteStaging(string trustedVersionsRoot, string staging)
    {
        try
        {
            SecurePath.DeleteTree(trustedVersionsRoot, staging);
        }
        catch (IOException)
        {
            // A leftover .tmp- directory is inert and will be replaced by the next import.
        }
        catch (UnauthorizedAccessException)
        {
            // Same as above; never hide the original failure.
        }
    }
}
