using System.Security.Cryptography;
using HIS.Portal.SDK.Manifest;

namespace HIS.Portal.Packaging;

/// <summary>Outcome of re-reading a staged tree from disk.</summary>
internal sealed record StagingInventoryResult(bool Ok, string? Code, string? Detail)
{
    public static StagingInventoryResult Fail(string code, string detail) => new(false, code, detail);

    public static StagingInventoryResult Success { get; } = new(true, null, null);
}

/// <summary>
/// Re-reads the staged files from disk and compares the exact inventory against the authenticated
/// package (S1 R1-04). Extraction-time hashes are not evidence: this walks the real tree, rejects
/// links/hard links/extra or missing entries, rehashes every file and checks manifest.json. The
/// importer runs it immediately before the atomic rename, so a change after extraction is caught.
/// </summary>
internal static class StagingInventory
{
    public static StagingInventoryResult Verify(
        string stagingRoot,
        IReadOnlyList<VerifiedFile> expected,
        string manifestSha256)
    {
        var expectedFiles = new Dictionary<string, VerifiedFile>(StringComparer.OrdinalIgnoreCase);
        var expectedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in expected)
        {
            if (!expectedFiles.TryAdd(file.Path, file))
            {
                return StagingInventoryResult.Fail(PackageReasonCodes.PackageInvalid, $"duplicate expected path '{file.Path}'");
            }

            var slash = file.Path.LastIndexOf('/');
            while (slash > 0)
            {
                expectedDirectories.Add(file.Path[..slash]);
                slash = file.Path.LastIndexOf('/', slash - 1);
            }
        }

        var actualFiles = new Dictionary<string, VerifiedFile>(StringComparer.OrdinalIgnoreCase);
        var actualDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(string.Empty);

        while (pending.Count > 0)
        {
            var relativeDirectory = pending.Pop();
            var directory = relativeDirectory.Length == 0
                ? stagingRoot
                : Path.Combine(stagingRoot, relativeDirectory.Replace('/', Path.DirectorySeparatorChar));

            if (!Directory.Exists(directory))
            {
                return StagingInventoryResult.Fail(PackageReasonCodes.UnpackFailed, $"staged directory '{directory}' is missing");
            }

            if (SecurePath.IsReparsePoint(directory))
            {
                return StagingInventoryResult.Fail(PackageReasonCodes.UnsafePath, $"staged directory '{relativeDirectory}' is a reparse point");
            }

            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                var childRelative = relativeDirectory.Length == 0
                    ? entry.Name
                    : relativeDirectory + "/" + entry.Name;

                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return StagingInventoryResult.Fail(PackageReasonCodes.UnsafePath, $"staged entry '{childRelative}' is a reparse point");
                }

                if (entry is DirectoryInfo)
                {
                    actualDirectories.Add(childRelative);
                    pending.Push(childRelative);
                    continue;
                }

                if (!expectedFiles.TryGetValue(childRelative, out var expectedFile))
                {
                    return StagingInventoryResult.Fail(PackageReasonCodes.IntegrityInvalid, $"staging contains an unexpected file '{childRelative}'");
                }

                if (SecurePath.GetLinkCount(entry.FullName) > 1)
                {
                    return StagingInventoryResult.Fail(PackageReasonCodes.UnsafePath, $"staged file '{childRelative}' is a hard link");
                }

                var fileResult = HashFile(entry.FullName, childRelative, expectedFile.Length);
                if (!fileResult.Ok)
                {
                    return fileResult;
                }

                if (!string.Equals(fileResult.Detail, expectedFile.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    return StagingInventoryResult.Fail(
                        PackageReasonCodes.IntegrityInvalid,
                        $"staged file '{childRelative}' hash does not match the verified package");
                }

                actualFiles.Add(childRelative, new VerifiedFile(childRelative, expectedFile.Length, fileResult.Detail!));
            }
        }

        foreach (var expectedFile in expectedFiles.Values)
        {
            if (!actualFiles.ContainsKey(expectedFile.Path))
            {
                return StagingInventoryResult.Fail(PackageReasonCodes.IntegrityInvalid, $"staged file '{expectedFile.Path}' is missing");
            }
        }

        foreach (var directory in actualDirectories)
        {
            if (!expectedDirectories.Contains(directory))
            {
                return StagingInventoryResult.Fail(PackageReasonCodes.IntegrityInvalid, $"staging contains an unexpected directory '{directory}'");
            }
        }

        if (actualFiles.Count != expectedFiles.Count)
        {
            return StagingInventoryResult.Fail(
                PackageReasonCodes.IntegrityInvalid,
                $"staging contains {actualFiles.Count} files but the verified package declares {expectedFiles.Count}");
        }

        if (!actualFiles.TryGetValue("manifest.json", out var manifestFile))
        {
            return StagingInventoryResult.Fail(PackageReasonCodes.ManifestMismatch, "staged manifest.json is missing");
        }

        if (!string.Equals(manifestFile.Sha256, manifestSha256, StringComparison.OrdinalIgnoreCase))
        {
            return StagingInventoryResult.Fail(PackageReasonCodes.ManifestMismatch, "staged manifest.json differs from the authenticated manifest");
        }

        return StagingInventoryResult.Success;
    }

    /// <summary>Hashes a file whose length is capped by the expected length (actual bytes decide).</summary>
    private static StagingInventoryResult HashFile(string path, string relativePath, long expectedLength)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 81920,
                FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long length = 0;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                length += read;
                if (length > expectedLength)
                {
                    return StagingInventoryResult.Fail(
                        PackageReasonCodes.IntegrityInvalid,
                        $"staged file '{relativePath}' is longer than the verified length");
                }

                hash.AppendData(buffer, 0, read);
            }

            if (length != expectedLength)
            {
                return StagingInventoryResult.Fail(
                    PackageReasonCodes.IntegrityInvalid,
                    $"staged file '{relativePath}' length {length} does not match the verified length {expectedLength}");
            }

            return new StagingInventoryResult(true, null, Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
        catch (IOException ex)
        {
            return StagingInventoryResult.Fail(PackageReasonCodes.UnpackFailed, $"staged file '{relativePath}' could not be read: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            return StagingInventoryResult.Fail(PackageReasonCodes.UnpackFailed, $"staged file '{relativePath}' could not be read: {ex.Message}");
        }
    }
}
