using System.Buffers;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using HIS.Portal.SDK.Manifest;

namespace HIS.Portal.Packaging;

/// <summary>Result of a safe extraction into a fresh directory.</summary>
public sealed record ExtractionResult(
    bool Ok,
    string? ReasonCode,
    string? Detail,
    IReadOnlyList<VerifiedFile> Files,
    IReadOnlyList<string> Diagnostics)
{
    public static ExtractionResult Fail(string reasonCode, string detail, IEnumerable<string>? diagnostics = null) =>
        new(false, reasonCode, detail, Array.Empty<VerifiedFile>(), diagnostics?.ToArray() ?? [detail]);
}

/// <summary>
/// Safe package extraction (design section 6.1.5, task P2-033; S1 R1-05 hardened). It validates
/// every entry again, refuses links/reparse points, creates files with <see cref="FileMode.CreateNew"/>
/// and deletes only what it created on failure. Every existing path component is checked from the
/// volume root; directories are created one segment at a time and re-checked; the immediate parent
/// is validated again after the test hook and immediately before the file is opened.
/// </summary>
public static class SafePackageExtractor
{
    public static ValueTask<ExtractionResult> ExtractAsync(
        ReadOnlyMemory<byte> packageBytes,
        string destinationRoot,
        PackagePolicy? policy = null,
        CancellationToken cancellationToken = default) =>
        ExtractCoreAsync(packageBytes, destinationRoot, policy, beforeFileCreate: null, cancellationToken);

    /// <summary>Test-only seam: invoked after the parent check and before the re-check + open.</summary>
    internal static ValueTask<ExtractionResult> ExtractAsync(
        ReadOnlyMemory<byte> packageBytes,
        string destinationRoot,
        PackagePolicy? policy,
        Action<string>? beforeFileCreate,
        CancellationToken cancellationToken) =>
        ExtractCoreAsync(packageBytes, destinationRoot, policy, beforeFileCreate, cancellationToken);

    private static async ValueTask<ExtractionResult> ExtractCoreAsync(
        ReadOnlyMemory<byte> packageBytes,
        string destinationRoot,
        PackagePolicy? policy,
        Action<string>? beforeFileCreate,
        CancellationToken cancellationToken)
    {
        policy ??= PackagePolicy.TestDefault;
        var bytes = GetBackingArray(packageBytes);
        if (bytes is null)
        {
            return ExtractionResult.Fail(PackageReasonCodes.UnpackFailed, "package bytes are not backed by a byte array");
        }

        if (string.IsNullOrWhiteSpace(destinationRoot))
        {
            return ExtractionResult.Fail(PackageReasonCodes.UnpackFailed, "destination root is empty");
        }

        var fullDestination = Path.GetFullPath(destinationRoot);
        if (!Path.IsPathRooted(fullDestination))
        {
            return ExtractionResult.Fail(PackageReasonCodes.UnpackFailed, "destination root is not absolute");
        }

        if (Directory.Exists(fullDestination) || File.Exists(fullDestination))
        {
            return ExtractionResult.Fail(
                PackageReasonCodes.UnpackFailed,
                "destination root already exists; extraction requires a fresh staging directory");
        }

        var destinationParent = Path.GetDirectoryName(fullDestination);
        if (string.IsNullOrEmpty(destinationParent))
        {
            return ExtractionResult.Fail(PackageReasonCodes.UnpackFailed, "destination root has no parent directory");
        }

        try
        {
            SecurePath.EnsureExistingAncestorsAreReal(fullDestination);
            SecurePath.EnsureRealDirectory(destinationParent);
        }
        catch (IOException ex)
        {
            return ExtractionResult.Fail(PackageReasonCodes.UnsafePath, $"destination parent is not a real directory: {ex.Message}");
        }

        if (!PackageArchiveInspector.TryOpen(bytes, out var archive) || archive is null)
        {
            return ExtractionResult.Fail(PackageReasonCodes.UnpackFailed, "package is not a readable ZIP container");
        }

        using (archive)
        {
            var inspection = PackageArchiveInspector.Inspect(archive, policy);
            if (!inspection.Ok)
            {
                // The extractor reports path/layout problems as UnsafePath (step 14), while the
                // verifier precheck reports the same package as PackageInvalid (step 1).
                var reason = inspection.ReasonCode == PackageReasonCodes.PackageTooLarge
                    ? PackageReasonCodes.PackageTooLarge
                    : PackageReasonCodes.UnsafePath;
                return ExtractionResult.Fail(reason, inspection.Detail ?? "package inspection failed");
            }

            var diagnostics = new List<string>(inspection.Diagnostics);
            var files = new List<VerifiedFile>();
            long written = 0;

            try
            {
                Directory.CreateDirectory(fullDestination);
                SecurePath.EnsureRealDirectory(fullDestination);

                foreach (var info in inspection.PayloadEntries)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var target = Path.Combine(
                        fullDestination,
                        info.Name.Replace('/', Path.DirectorySeparatorChar));
                    if (!SecurePath.IsUnder(fullDestination, target))
                    {
                        throw new InvalidDataException($"entry '{info.Name}' escapes the staging directory");
                    }

                    var relativeDirectory = Path.GetDirectoryName(info.Name.Replace('/', Path.DirectorySeparatorChar));
                    var parent = fullDestination;
                    if (!string.IsNullOrEmpty(relativeDirectory))
                    {
                        foreach (var segment in relativeDirectory.Split(
                                     Path.DirectorySeparatorChar,
                                     StringSplitOptions.RemoveEmptyEntries))
                        {
                            parent = SecurePath.EnsureChildDirectory(parent, segment);
                        }
                    }

                    var entry = archive.GetEntry(info.Name)
                                ?? throw new InvalidDataException($"entry '{info.Name}' disappeared from the archive");

                    beforeFileCreate?.Invoke(target);

                    // Re-validate after the test hook and immediately before the open: a parent that
                    // was swapped for a junction between the first check and the open is rejected.
                    SecurePath.EnsureChain(fullDestination, parent);

                    var guards = new List<Microsoft.Win32.SafeHandles.SafeFileHandle>();
                    try
                    {
                        // Hold the staging root and every parent directory without sharing delete,
                        // so no component can be renamed/replaced while this file is written.
                        guards.Add(SecurePath.OpenDirectoryGuard(fullDestination));
                        var relativeParent = Path.GetRelativePath(fullDestination, parent);
                        if (!string.Equals(relativeParent, ".", StringComparison.Ordinal))
                        {
                            var guarded = fullDestination;
                            foreach (var segment in relativeParent.Split(
                                         Path.DirectorySeparatorChar,
                                         StringSplitOptions.RemoveEmptyEntries))
                            {
                                guarded = Path.Combine(guarded, segment);
                                guards.Add(SecurePath.OpenDirectoryGuard(guarded));
                            }
                        }

                        if (Directory.Exists(target) || File.Exists(target))
                        {
                            throw new InvalidDataException($"target '{info.Name}' already exists in staging");
                        }

                        using var input = entry.Open();
                        using var output = new FileStream(
                            target,
                            FileMode.CreateNew,
                            FileAccess.Write,
                            FileShare.None,
                            bufferSize: 81920,
                            FileOptions.SequentialScan);

                        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        var buffer = new byte[81920];
                        var entryWritten = 0L;
                        int read;
                        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                        {
                            entryWritten += read;
                            written += read;
                            if (entryWritten > info.Length)
                            {
                                throw new InvalidDataException($"entry '{info.Name}' is larger than its declared size");
                            }

                            if (written > policy.MaxExpandedBytes)
                            {
                                throw new InvalidDataException("package expands beyond the configured limit");
                            }

                            hash.AppendData(buffer, 0, read);
                            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        }

                        if (entryWritten != info.Length)
                        {
                            throw new InvalidDataException($"entry '{info.Name}' size does not match the archive declaration");
                        }

                        files.Add(new VerifiedFile(info.Name, entryWritten, Convert.ToHexStringLower(hash.GetHashAndReset())));
                    }
                    finally
                    {
                        foreach (var guard in guards)
                        {
                            guard.Dispose();
                        }
                    }
                }

                SecurePath.EnsureNoReparsePointInTree(destinationParent, fullDestination);
                SecurePath.VerifyFinalPath(fullDestination, fullDestination);
                diagnostics.Add($"extracted={files.Count} bytes={written}");
                return new ExtractionResult(true, null, null, Array.AsReadOnly(files.ToArray()), diagnostics);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or CryptographicException)
            {
                TryDelete(destinationParent, fullDestination);
                var reason = ex is InvalidDataException ? PackageReasonCodes.PackageInvalid : PackageReasonCodes.UnpackFailed;
                return ExtractionResult.Fail(reason, ex.Message, diagnostics);
            }
        }
    }

    private static void TryDelete(string trustedParent, string destination)
    {
        try
        {
            SecurePath.DeleteTree(trustedParent, destination);
        }
        catch (IOException)
        {
            // Best effort only; a leftover staging directory is inert and cleaned by the caller.
        }
        catch (UnauthorizedAccessException)
        {
            // Same as above.
        }
    }

    /// <summary>Uses the caller's array when the memory is a whole array, avoiding a large copy.</summary>
    private static byte[]? GetBackingArray(ReadOnlyMemory<byte> memory)
    {
        if (MemoryMarshal.TryGetArray(memory, out var segment)
            && segment.Array is not null
            && segment.Offset == 0
            && segment.Count == segment.Array.Length)
        {
            return segment.Array;
        }

        return memory.IsEmpty ? null : memory.ToArray();
    }
}
