using System.IO.Compression;
using HIS.Portal.SDK.Manifest;

namespace HIS.Portal.Packaging;

/// <summary>One file inside the package, with the metadata needed for path and quota checks.</summary>
internal sealed record ArchiveEntryInfo(
    string Name,
    long Length,
    long CompressedLength,
    int ExternalAttributes,
    bool IsDirectory);

/// <summary>Outcome of inspecting the package container without extracting it.</summary>
internal sealed record ArchiveInspection(
    bool Ok,
    string? ReasonCode,
    string? Detail,
    IReadOnlyList<ArchiveEntryInfo> PayloadEntries,
    long ExpandedBytes,
    IReadOnlyList<string> Diagnostics)
{
    public static ArchiveInspection Fail(string reasonCode, string detail) =>
        new(false, reasonCode, detail, Array.Empty<ArchiveEntryInfo>(), 0, [detail]);
}

/// <summary>
/// Container inspection shared by the verifier precheck and the extractor. It never writes to
/// disk: paths, layout bans, duplicate names and quotas are checked from the ZIP central directory.
/// </summary>
internal static class PackageArchiveInspector
{
    private static readonly string[] ForbiddenDirectories = ["build/", "buildTransitive/", "tools/"];

    private static readonly string[] ForbiddenExtensions = [".ps1", ".psm1", ".bat", ".cmd", ".vbs", ".reg", ".exe"];

    /// <summary>Root-level nupkg metadata that is not plugin payload.</summary>
    public static bool IsMetadataEntry(string name) =>
        name.Equals(".signature.p7s", StringComparison.OrdinalIgnoreCase)
        || name.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("_rels/", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("package/", StringComparison.OrdinalIgnoreCase);

    public static bool TryOpen(byte[] bytes, out ZipArchive? archive)
    {
        archive = null;
        try
        {
            archive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read, leaveOpen: false);
            // Touch the entry list so a corrupt central directory fails here, not mid-extract.
            _ = archive.Entries.Count;
            return true;
        }
        catch (InvalidDataException)
        {
            archive?.Dispose();
            archive = null;
            return false;
        }
    }

    public static ArchiveInspection Inspect(ZipArchive archive, PackagePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(policy);

        var diagnostics = new List<string>();
        var payload = new List<ArchiveEntryInfo>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long expanded = 0;
        long compressed = 0;
        var fileCount = 0;
        var hasManifest = false;
        var nuspecCount = 0;

        foreach (var entry in archive.Entries)
        {
            var rawName = entry.FullName;
            var isDirectory = rawName.EndsWith('/');
            var name = isDirectory ? rawName[..^1] : rawName;

            if (name.Length == 0)
            {
                return ArchiveInspection.Fail(PackageReasonCodes.PackageInvalid, "package contains an empty entry name");
            }

            if (!ManifestSyntax.IsSafeRelativePackagePath(name, out var pathReason))
            {
                return ArchiveInspection.Fail(PackageReasonCodes.PackageInvalid, $"entry '{rawName}' is unsafe: {pathReason}");
            }

            if (name.Split('/').Length > policy.MaxPathSegments)
            {
                return ArchiveInspection.Fail(
                    PackageReasonCodes.PackageInvalid,
                    $"entry '{rawName}' is deeper than {policy.MaxPathSegments} segments");
            }

            if (!names.Add(name))
            {
                return ArchiveInspection.Fail(
                    PackageReasonCodes.PackageInvalid,
                    $"package contains duplicate or case-colliding entry '{name}'");
            }

            if (name.Contains('\\', StringComparison.Ordinal) || rawName.Contains('\\', StringComparison.Ordinal))
            {
                return ArchiveInspection.Fail(PackageReasonCodes.PackageInvalid, $"entry '{rawName}' uses a backslash separator");
            }

            foreach (var forbidden in ForbiddenDirectories)
            {
                if (name.StartsWith(forbidden, StringComparison.OrdinalIgnoreCase))
                {
                    return ArchiveInspection.Fail(
                        PackageReasonCodes.PackageInvalid,
                        $"entry '{name}' is under a forbidden auto-execution directory '{forbidden}'");
                }
            }

            var extension = Path.GetExtension(name);
            if (ForbiddenExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
            {
                return ArchiveInspection.Fail(
                    PackageReasonCodes.PackageInvalid,
                    $"entry '{name}' is an executable/install script and is not allowed in a plugin package");
            }

            if (ManifestSyntax.IsForbiddenSharedAssembly(name))
            {
                return ArchiveInspection.Fail(
                    PackageReasonCodes.PackageInvalid,
                    $"entry '{name}' is a host-shared assembly and must not be packaged with a plugin");
            }

            if (isDirectory)
            {
                continue;
            }

            fileCount++;
            if (fileCount > policy.MaxFiles)
            {
                return ArchiveInspection.Fail(
                    PackageReasonCodes.PackageTooLarge,
                    $"package contains more than {policy.MaxFiles} files");
            }

            if (entry.Length < 0 || entry.CompressedLength < 0)
            {
                return ArchiveInspection.Fail(PackageReasonCodes.PackageInvalid, $"entry '{name}' reports a negative size");
            }

            expanded += entry.Length;
            compressed += entry.CompressedLength;

            if (expanded > policy.MaxExpandedBytes)
            {
                return ArchiveInspection.Fail(
                    PackageReasonCodes.PackageTooLarge,
                    $"package expands beyond {policy.MaxExpandedBytes} bytes");
            }

            if (!IsMetadataEntry(name))
            {
                payload.Add(new ArchiveEntryInfo(name, entry.Length, entry.CompressedLength, entry.ExternalAttributes, false));
            }

            if (name.Equals("manifest.json", StringComparison.Ordinal))
            {
                hasManifest = true;
            }

            if (name.IndexOf('/') < 0 && name.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase))
            {
                nuspecCount++;
            }

            if (entry.ExternalAttributes != 0 && IsLinkLike(entry))
            {
                return ArchiveInspection.Fail(
                    PackageReasonCodes.PackageInvalid,
                    $"entry '{name}' is a symbolic link or reparse point");
            }
        }

        if (!hasManifest)
        {
            return ArchiveInspection.Fail(PackageReasonCodes.PackageInvalid, "package has no root manifest.json");
        }

        if (nuspecCount != 1)
        {
            return ArchiveInspection.Fail(
                PackageReasonCodes.PackageInvalid,
                $"package must contain exactly one root .nuspec, found {nuspecCount}");
        }

        if (compressed > 0
            && expanded >= policy.MinRatioCheckBytes
            && (double)expanded / compressed > policy.MaxCompressionRatio)
        {
            return ArchiveInspection.Fail(
                PackageReasonCodes.PackageTooLarge,
                $"package compression ratio {(double)expanded / compressed:F1} exceeds {policy.MaxCompressionRatio}");
        }

        diagnostics.Add($"entries={fileCount} expanded={expanded} compressed={compressed}");
        return new ArchiveInspection(true, null, null, payload, expanded, diagnostics);
    }

    /// <summary>True when the entry is a Unix symlink or carries the Windows reparse-point bit.</summary>
    public static bool IsLinkLike(ZipArchiveEntry entry)
    {
        var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
        if (unixMode == 0xA000)
        {
            return true;
        }

        const int fileAttributeReparsePoint = 0x400;
        return (entry.ExternalAttributes & fileAttributeReparsePoint) != 0;
    }
}
