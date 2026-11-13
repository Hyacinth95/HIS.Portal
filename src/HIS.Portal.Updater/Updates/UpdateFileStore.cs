using System.Security.Cryptography;
using HIS.Portal.Packaging;
using HIS.Portal.SDK.Manifest;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Updater.Updates;

/// <summary>
/// Candidate bytes and the exact verified package/version directory. The material keeps the bytes
/// that were read once and hashed; the Trial loader never re-opens a mutable path.
/// </summary>
public sealed record StagedCandidate(
    VerifiedPackage Package,
    string PackagePath,
    string VersionDirectory,
    string PackageHash,
    string ManifestHash,
    string DirectoryFingerprint,
    VerifiedLoadMaterial Material,
    IReadOnlyList<string> Diagnostics);

/// <summary>
/// Durable download/staging for one candidate: a bounded <c>.partial</c> write, an explicit length
/// and SHA-256 check, the atomic rename to <c>.nupkg</c>, the immutable package copy, S1 verification
/// and S1 safe extraction. Nothing here changes authoritative state.
/// </summary>
public sealed class UpdateFileStore
{
    public const long DefaultMaxPackageBytes = 128L * 1024 * 1024;

    private readonly string _storeRoot;
    private readonly PackageVerifier _verifier;
    private readonly PackageImporter _importer;
    private readonly long _maxBytes;
    private readonly UpdateSourcePolicy _sourcePolicy;

    public UpdateFileStore(
        string storeRoot,
        PackageVerifier verifier,
        PackageImporter? importer = null,
        long maxBytes = DefaultMaxPackageBytes,
        UpdateSourcePolicy? sourcePolicy = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeRoot);
        _storeRoot = StateStoreLayout.NormalizeRoot(storeRoot);
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        _importer = importer ?? new PackageImporter();
        _maxBytes = maxBytes;
        _sourcePolicy = sourcePolicy ?? UpdateSourcePolicy.DenyAll;
    }

    public async ValueTask<StagedCandidate> StageAsync(
        PluginId pluginId,
        string expectedVersion,
        string transactionId,
        string? localPackagePath,
        Uri? packageUri,
        string? expectedSha256,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedVersion);
        if (string.IsNullOrWhiteSpace(localPackagePath) == (packageUri is null))
            throw new ArgumentException("exactly one package source (local path or URI) is required");

        if (!ManifestSyntax.TryValidatePluginId(pluginId.Value, out var idReason))
            throw new UpdateException(UpdateFailure.Candidate, "plugin id is not canonical: " + idReason);
        if (!PortalVersion.TryParse(expectedVersion, out var parsedVersion)
            || !string.Equals(parsedVersion.Raw, expectedVersion, StringComparison.Ordinal)
            || !ManifestSyntax.IsSafeRelativePackagePath(expectedVersion, out var versionReason)
            || expectedVersion.Contains('/') || expectedVersion.Contains('\\') || expectedVersion.Contains("..", StringComparison.Ordinal))
        {
            throw new UpdateException(UpdateFailure.Candidate, $"version '{expectedVersion}' is not a canonical, safe package version");
        }

        if (localPackagePath is not null && !_sourcePolicy.AllowLocalFiles)
            throw new UpdateException(UpdateFailure.CandidateMissing, "local package files are not enabled by an explicit non-production source policy");
        if (packageUri is not null && !_sourcePolicy.Allows(packageUri))
            throw new UpdateException(UpdateFailure.CandidateMissing, $"package URI '{packageUri}' is not an explicitly configured HTTPS source");

        var safeTxn = new string(transactionId.Where(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_').ToArray());
        if (safeTxn.Length == 0)
            throw new ArgumentException("transaction id is not a safe path segment", nameof(transactionId));

        var layout = new StateStoreLayout(_storeRoot);
        layout.EnsureRoot();
        layout.EnsureGlobalDirectories();
        layout.ValidatePathSecurity(pluginId.Value);

        var stagingRoot = Path.Combine(layout.StagingRoot, safeTxn);
        Directory.CreateDirectory(stagingRoot);
        var partialPath = Path.Combine(stagingRoot, expectedVersion + ".partial");
        var packageName = expectedVersion + ".nupkg";
        var stagedPackagePath = Path.Combine(stagingRoot, packageName);

        try
        {
            if (File.Exists(partialPath))
                File.Delete(partialPath);

            var sha = packageUri is not null
                ? await DownloadAsync(packageUri, partialPath, cancellationToken).ConfigureAwait(false)
                : await CopyLocalAsync(localPackagePath!, partialPath, cancellationToken).ConfigureAwait(false);

            var actualHash = "sha256:" + sha;
            if (!string.IsNullOrWhiteSpace(expectedSha256)
                && !string.Equals(NormalizeHash(expectedSha256), actualHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new UpdateException(UpdateFailure.CandidateHash, $"candidate hash {actualHash} does not match the expected {expectedSha256}");
            }

            var length = new FileInfo(partialPath).Length;
            if (length <= 0)
                throw new UpdateException(UpdateFailure.CandidateTooLarge, "candidate package is empty");
            if (length > _maxBytes)
                throw new UpdateException(UpdateFailure.CandidateTooLarge, $"candidate package is {length} bytes, above the {_maxBytes} limit");

            if (File.Exists(stagedPackagePath))
                File.Delete(stagedPackagePath);
            File.Move(partialPath, stagedPackagePath);

            var verdict = await _verifier
                .VerifyForImportAsync(
                    new PackageVerificationRequest(stagedPackagePath, expectedVersion, PackageVerificationPurpose.NewActivation),
                    cancellationToken)
                .ConfigureAwait(false);
            if (!verdict.Result.Accepted || verdict.Package is null)
            {
                throw new UpdateException(
                    UpdateFailure.Verification,
                    $"package verification rejected: {verdict.Result.ReasonCode}: {string.Join("; ", verdict.Result.Diagnostics)}");
            }

            var package = verdict.Package;
            if (!string.Equals(package.Identity.PluginId.Value, pluginId.Value, StringComparison.Ordinal)
                || !string.Equals(package.Identity.Version, expectedVersion, StringComparison.Ordinal))
            {
                throw new UpdateException(
                    UpdateFailure.Verification,
                    $"verified package '{package.Identity.PluginId}/{package.Identity.Version}' does not match the requested '{pluginId}/{expectedVersion}'");
            }

            var immutablePath = Path.Combine(layout.PackagesRoot, pluginId.Value, expectedVersion + ".nupkg");
            Directory.CreateDirectory(Path.GetDirectoryName(immutablePath)!);
            if (File.Exists(immutablePath))
            {
                var existing = await HashFileAsync(immutablePath, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(existing, package.Identity.PackageHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new UpdateException(
                        UpdateFailure.Verification,
                        $"immutable package '{immutablePath}' has a different hash; it is never overwritten");
                }
            }
            else
            {
                await CopyFileDurableAsync(stagedPackagePath, immutablePath, cancellationToken).ConfigureAwait(false);
            }

            var imported = await _importer
                .ImportAsync(package, _storeRoot, safeTxn, cancellationToken)
                .ConfigureAwait(false);
            if (!imported.Imported || imported.VersionDirectory is null)
            {
                throw new UpdateException(
                    UpdateFailure.Import,
                    $"safe import failed: {imported.ReasonCode}: {string.Join("; ", imported.Diagnostics)}");
            }

            var material = await BuildMaterialAsync(package, immutablePath, imported.VersionDirectory, expectedVersion, cancellationToken)
                .ConfigureAwait(false);
            return new StagedCandidate(
                package,
                immutablePath,
                imported.VersionDirectory,
                package.Identity.PackageHash,
                package.Manifest.Sha256,
                material.DirectoryFingerprint,
                material,
                verdict.Result.Diagnostics);
        }
        catch (UpdateException)
        {
            TryDelete(partialPath);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            TryDelete(partialPath);
            throw new UpdateException(UpdateFailure.Candidate, ex.GetBaseException().Message, ex);
        }
    }

    private async ValueTask<VerifiedLoadMaterial> BuildMaterialAsync(
        VerifiedPackage package,
        string packagePath,
        string versionDirectory,
        string version,
        CancellationToken cancellationToken)
    {
        var expected = package.Files.ToDictionary(file => Normalize(file.Path), file => file, StringComparer.OrdinalIgnoreCase);
        var actual = new Dictionary<string, (string FullPath, string Hash, long Length)>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(versionDirectory, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(file);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new UpdateException(UpdateFailure.Import, $"'{file}' is a reparse point");
            var relative = Normalize(Path.GetRelativePath(versionDirectory, file));
            if (!expected.ContainsKey(relative))
                throw new UpdateException(UpdateFailure.Import, $"unverified file '{relative}' exists in the version directory");
            var hash = await HashFileAsync(file, cancellationToken).ConfigureAwait(false);
            actual[relative] = (file, hash, info.Length);
        }

        var files = new List<VerifiedLoadFile>(expected.Count);
        VerifiedLoadFile? entry = null;
        var entryPath = Normalize(package.Manifest.Model.Entry.Assembly);
        foreach (var (relative, verified) in expected)
        {
            if (!actual.TryGetValue(relative, out var onDisk))
                throw new UpdateException(UpdateFailure.Import, $"verified file '{relative}' is missing");
            if (!string.Equals(onDisk.Hash, verified.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new UpdateException(UpdateFailure.Import, $"'{relative}' hash does not match the verified package");
            byte[] bytes;
            try
            {
                // Execute the exact bytes from the immutable signed package buffer, not a re-opened
                // extracted file. The disk copy is only an inventory/fingerprint check.
                bytes = package.ReadVerifiedFileBytes(relative);
            }
            catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException or IOException)
            {
                throw new UpdateException(UpdateFailure.Verification, $"'{relative}' could not be read from the verified package bytes: {ex.Message}");
            }

            var file = new VerifiedLoadFile(relative, verified.Sha256, bytes);
            files.Add(file);
            if (string.Equals(relative, entryPath, StringComparison.OrdinalIgnoreCase))
                entry = file;
        }

        if (entry is null)
            throw new UpdateException(UpdateFailure.Import, "the verified entry assembly is missing");

        var fingerprintLines = actual
            .OrderBy(entryPair => entryPair.Key, StringComparer.Ordinal)
            .Select(entryPair => entryPair.Key + "|" + entryPair.Value.Hash + "\n");
        using var directoryHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var line in fingerprintLines)
            directoryHash.AppendData(System.Text.Encoding.UTF8.GetBytes(line));
        var fingerprint = "sha256:" + Convert.ToHexStringLower(directoryHash.GetHashAndReset());

        return new VerifiedLoadMaterial(
            new PluginId(package.Identity.PluginId.Value),
            version,
            package.Identity.PackageHash,
            package.Manifest.Sha256,
            package.Manifest.Json,
            packagePath,
            versionDirectory,
            generation: 0,
            revision: 0,
            snapshotHash: string.Empty,
            transactionId: string.Empty,
            serviceReady: false,
            routePublication: "None",
            verifiedAt: package.VerifiedAt,
            trustSequence: package.TrustSequence,
            revocationSequence: package.RevocationSequence,
            directoryFingerprint: fingerprint,
            entry: entry,
            files: files);
    }

    private async ValueTask<string> CopyLocalAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(sourcePath))
            throw new UpdateException(UpdateFailure.CandidateMissing, $"candidate package '{sourcePath}' does not exist");

        var info = new FileInfo(sourcePath);
        if (info.Length > _maxBytes)
            throw new UpdateException(UpdateFailure.CandidateTooLarge, $"candidate package is {info.Length} bytes, above the {_maxBytes} limit");

        await using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
        await using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.WriteThrough);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > _maxBytes)
                throw new UpdateException(UpdateFailure.CandidateTooLarge, $"candidate package exceeds the {_maxBytes} byte limit");
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        output.Flush(flushToDisk: true);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private async ValueTask<string> DownloadAsync(Uri uri, string destinationPath, CancellationToken cancellationToken)
    {
        if (uri.Scheme is not ("http" or "https"))
            throw new UpdateException(UpdateFailure.CandidateMissing, $"unsupported package URI scheme '{uri.Scheme}'");

        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromMinutes(5),
        };
        using var response = await client
            .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new UpdateException(UpdateFailure.CandidateMissing, $"package download returned {(int)response.StatusCode}");

        if (response.Content.Headers.ContentLength is { } length && length > _maxBytes)
            throw new UpdateException(UpdateFailure.CandidateTooLarge, $"package download declares {length} bytes, above the {_maxBytes} limit");

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.WriteThrough);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > _maxBytes)
                throw new UpdateException(UpdateFailure.CandidateTooLarge, $"package download exceeds the {_maxBytes} byte limit");
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        output.Flush(flushToDisk: true);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static async ValueTask CopyFileDurableAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        await using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
        await using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.WriteThrough);
        await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        output.Flush(flushToDisk: true);
    }

    private static async ValueTask<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            hash.AppendData(buffer, 0, read);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static async ValueTask<byte[]> ReadBoundedAsync(string path, long maxBytes, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new UpdateException(UpdateFailure.CandidateTooLarge, $"'{path}' exceeds the managed size limit");
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static string NormalizeHash(string hash) =>
        hash.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? hash : "sha256:" + hash;

    private static string Normalize(string path) => path.Replace('\\', '/');

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Staging is non-authoritative; a leftover .partial is diagnostic only.
        }
    }
}

public enum UpdateFailure
{
    CandidateMissing,
    CandidateTooLarge,
    CandidateHash,
    Candidate,
    Verification,
    Import,
}

public sealed class UpdateException : Exception
{
    public UpdateException(UpdateFailure failure, string message, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
    }

    public UpdateFailure Failure { get; }
}

/// <summary>
/// Explicit update source policy. Network downloads are fail closed unless the exact HTTPS origin was
/// configured; plaintext HTTP and arbitrary HTTPS are never accepted by default. Local fixture files
/// are a separate explicit non-production opt-in.
/// </summary>
public sealed record UpdateSourcePolicy(bool AllowLocalFiles, IReadOnlySet<string> HttpsOrigins)
{
    public static UpdateSourcePolicy DenyAll { get; } = new(false, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    public static UpdateSourcePolicy NonProductionLocal { get; } =
        new(true, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    public bool Allows(Uri uri) =>
        uri is not null
        && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && HttpsOrigins.Contains(uri.GetLeftPart(UriPartial.Authority));
}
