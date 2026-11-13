using System.Security.Cryptography;
using HIS.Portal.Packaging;
using HIS.Portal.Packaging.Trust;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Packaging.Updates;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Updater.Loading;

/// <summary>
/// Host-side implementation of the narrow load-material port. It is the only place inside the S3
/// slice that combines S2 authority, S1 package verification and the on-disk version directory.
///
/// Order (fixed): read the complete authoritative state (index/tombstone/fences/active/journal),
/// require a committed/ started/ service-ready/ published plugin, verify the raw stored .nupkg with
/// the current trust/revocation/time/site policy, bind the verified identity and manifest hash to the
/// committed snapshot, re-enumerate the actual version directory (exact set, no reparse points, no
/// unsupported payloads), hash every file, and read the entry/private bytes exactly once. The bytes
/// that are returned are the bytes that were hashed; a later path change can never change them.
/// </summary>
public sealed class CommittedPackageMaterialProvider : IVerifiedLoadMaterialProvider, IFormalLoadMaterialProvider
{
    private const string ManifestFileName = "manifest.json";
    private const long MaxVerifiedFileBytes = 64L * 1024 * 1024;

    private readonly string _storeRoot;
    private readonly TrustMaterial _trust;
    private readonly ITimeProvider _time;
    private readonly IVerificationClockHighWater _clock;
    private readonly IInstallPolicy? _policy;
    private readonly HostCompatibility _host;

    public CommittedPackageMaterialProvider(
        string storeRoot,
        TrustMaterial trust,
        ITimeProvider time,
        IVerificationClockHighWater? clock = null,
        IInstallPolicy? installPolicy = null,
        HostCompatibility? host = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeRoot);
        ArgumentNullException.ThrowIfNull(trust);
        ArgumentNullException.ThrowIfNull(time);
        _storeRoot = StateStoreLayout.NormalizeRoot(storeRoot);
        _trust = trust;
        _time = time;
        _clock = clock ?? new InMemoryClockHighWater();
        _policy = installPolicy;
        _host = host ?? HostCompatibility.S1TestHost;
    }

    /// <summary>Test-only seam: runs after the bytes were read and before they are returned.</summary>
    internal Action<string>? AfterBytesRead { get; init; }

    public static CommittedPackageMaterialProvider FromTrustDirectory(
        string storeRoot,
        string trustDirectory,
        ITimeProvider time,
        IVerificationClockHighWater? clock = null,
        IInstallPolicy? installPolicy = null,
        HostCompatibility? host = null,
        long trustSequenceHighWater = 0,
        long revocationSequenceHighWater = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trustDirectory);
        var files = new TrustMaterialFiles(
            Path.Combine(trustDirectory, "trust-anchors.json"),
            Path.Combine(trustDirectory, "trust.json"),
            Path.Combine(trustDirectory, "trust.cms"),
            Path.Combine(trustDirectory, "revocation.json"),
            Path.Combine(trustDirectory, "revocation.cms"));
        var material = TrustMaterialLoader.Load(files, time, trustSequenceHighWater, revocationSequenceHighWater);
        return new CommittedPackageMaterialProvider(storeRoot, material, time, clock, installPolicy, host);
    }

    public async ValueTask<LoadMaterialResult> ResolveAsync(
        PluginId pluginId,
        CancellationToken cancellationToken = default)
    {
        var snapshotResult = ReadSnapshot(pluginId, out var snapshot);
        if (snapshotResult is not null)
            return snapshotResult;

        var gate = CheckSnapshotReady(pluginId, snapshot!);
        if (gate is not null)
            return gate;

        var binding = new MaterialBinding(
            pluginId,
            snapshot!.CommittedActiveVersion!,
            snapshot.CommittedPackageHash!,
            snapshot.CommittedManifestHash!,
            snapshot.Generation,
            snapshot.Revision,
            snapshot.SnapshotHash,
            snapshot.Transaction.Id,
            snapshot.Transaction.ServiceReady,
            snapshot.Transaction.RoutePublication?.ToString() ?? "None");
        return await ResolveBoundAsync(binding, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Isolated formal-start path. It is never reachable from the ordinary published/started load:
    /// the caller must present the exact binding and an explicit set of allowed phases, and every
    /// identity/trust/revocation/dependency/host check still runs before bytes are returned.
    /// </summary>
    public async ValueTask<LoadMaterialResult> ResolveFormalStartAsync(
        FormalStartExpectation expectation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expectation);

        var snapshotResult = ReadSnapshot(expectation.PluginId, out var snapshot);
        if (snapshotResult is not null)
            return snapshotResult;

        var gate = CheckFormalExpectation(expectation, snapshot!);
        if (gate is not null)
            return gate;

        var binding = new MaterialBinding(
            expectation.PluginId,
            expectation.Version,
            expectation.PackageHash,
            expectation.ManifestHash,
            expectation.Generation,
            expectation.Revision,
            expectation.SnapshotHash,
            expectation.TransactionId,
            expectation.RequiredServiceReady ?? snapshot!.Transaction.ServiceReady,
            expectation.RequiredRoutePublication ?? snapshot!.Transaction.RoutePublication?.ToString() ?? "None");
        return await ResolveBoundAsync(binding, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<LoadMaterialResult> ResolveBoundAsync(
        MaterialBinding binding,
        CancellationToken cancellationToken)
    {
        var pluginId = binding.PluginId;
        var version = binding.Version;
        var versionDirectory = Path.Combine(_storeRoot, "plugins", pluginId.Value, "versions", version);
        if (!Directory.Exists(versionDirectory))
            return LoadMaterialResult.Reject(LoadMaterialReasonCodes.VersionDirectoryMissing, versionDirectory);

        var packagePath = Path.Combine(_storeRoot, "packages", pluginId.Value, version + ".nupkg");
        if (!File.Exists(packagePath))
            return LoadMaterialResult.Reject(LoadMaterialReasonCodes.PackageMissing, packagePath);

        var verifier = new PackageVerifier(_trust, _time, _clock, _policy, host: _host);
        var outcome = await verifier
            .VerifyForImportAsync(
                new PackageVerificationRequest(packagePath, version, PackageVerificationPurpose.RetainedReverification),
                cancellationToken)
            .ConfigureAwait(false);

        if (!outcome.Result.Accepted || outcome.Package is null)
        {
            return LoadMaterialResult.Reject(
                LoadMaterialReasonCodes.PackageVerificationFailed,
                $"package verification rejected: {outcome.Result.ReasonCode}: {string.Join("; ", outcome.Result.Diagnostics)}");
        }

        var package = outcome.Package;
        if (!string.Equals(package.Identity.PluginId.Value, pluginId.Value, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(package.Identity.Version, version, StringComparison.Ordinal)
            || !string.Equals(package.Identity.PackageHash, binding.PackageHash, StringComparison.OrdinalIgnoreCase))
        {
            return LoadMaterialResult.Reject(
                LoadMaterialReasonCodes.PackageIdentityMismatch,
                $"verified package '{package.Identity.PluginId}/{package.Identity.Version}/{package.Identity.PackageHash}' does not match the bound '{pluginId}/{version}/{binding.PackageHash}'");
        }

        if (!string.Equals(package.Manifest.Sha256, binding.ManifestHash, StringComparison.OrdinalIgnoreCase))
        {
            return LoadMaterialResult.Reject(
                LoadMaterialReasonCodes.ManifestMismatch,
                $"verified manifest hash '{package.Manifest.Sha256}' does not match bound '{binding.ManifestHash}'");
        }

        var expectedFiles = package.Files
            .ToDictionary(file => Normalize(file.Path), file => file, StringComparer.OrdinalIgnoreCase);
        if (!expectedFiles.ContainsKey(ManifestFileName))
            return LoadMaterialResult.Reject(LoadMaterialReasonCodes.ManifestMismatch, "verified package has no manifest.json");

        var shared = expectedFiles.Keys
            .Where(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .FirstOrDefault(PluginSharedAssemblyNames.IsShared);
        if (shared is not null)
        {
            return LoadMaterialResult.Reject(
                LoadMaterialReasonCodes.SharedAssemblyOverride,
                $"package ships a private copy of shared assembly '{shared}'");
        }

        var layout = await ReadVersionDirectoryAsync(versionDirectory, expectedFiles, cancellationToken).ConfigureAwait(false);
        if (layout.Rejection is not null)
            return layout.Rejection;

        AfterBytesRead?.Invoke(versionDirectory);

        var entryPath = Normalize(package.Manifest.Model.Entry.Assembly);
        if (!expectedFiles.TryGetValue(entryPath, out var entryInventory))
            return LoadMaterialResult.Reject(LoadMaterialReasonCodes.EntryMissing, $"entry '{entryPath}' is not in the verified package");

        var files = new List<VerifiedLoadFile>(layout.Files.Count);
        VerifiedLoadFile? entry = null;
        foreach (var record in layout.Files)
        {
            byte[] bytes;
            try
            {
                // The bytes handed to the runtime are the exact bytes from the signature-checked
                // package buffer. The extracted directory was only compared for inventory/hash.
                bytes = package.ReadVerifiedFileBytes(record.RelativePath);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or FileNotFoundException)
            {
                return LoadMaterialResult.Reject(LoadMaterialReasonCodes.FileHashMismatch, $"'{record.RelativePath}' could not be read from the verified package bytes: {ex.Message}");
            }

            var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(actual, record.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return LoadMaterialResult.Reject(
                    LoadMaterialReasonCodes.FileHashMismatch,
                    $"'{record.RelativePath}' changed between verification and read (expected {record.Sha256}, got {actual})");
            }

            var file = new VerifiedLoadFile(record.RelativePath, record.Sha256, bytes);
            files.Add(file);
            if (string.Equals(record.RelativePath, entryPath, StringComparison.OrdinalIgnoreCase))
                entry = file;
        }

        if (entry is null)
            return LoadMaterialResult.Reject(LoadMaterialReasonCodes.EntryMissing, $"entry bytes for '{entryPath}' are missing");

        var trustSequence = package.TrustSequence;
        var revocationSequence = package.RevocationSequence;
        var material = new VerifiedLoadMaterial(
            pluginId,
            version,
            package.Identity.PackageHash,
            package.Manifest.Sha256,
            package.Manifest.Json,
            packagePath,
            versionDirectory,
            binding.Generation,
            binding.Revision,
            binding.SnapshotHash,
            binding.TransactionId,
            binding.ServiceReady,
            binding.RoutePublication,
            package.VerifiedAt,
            trustSequence,
            revocationSequence,
            layout.Fingerprint,
            entry,
            files);

        _ = entryInventory;
        return LoadMaterialResult.Accept(material);
    }

    public async ValueTask<LoadMaterialValidation> ValidateStillCurrentAsync(
        VerifiedLoadMaterial material,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(material);

        var snapshotResult = ReadSnapshot(material.PluginId, out var snapshot);
        if (snapshotResult is not null)
            return LoadMaterialValidation.Stale(snapshotResult.ReasonCode ?? LoadMaterialReasonCodes.StaleSnapshot, snapshotResult.Detail);

        var gate = CheckSnapshotReady(material.PluginId, snapshot!);
        if (gate is not null)
            return LoadMaterialValidation.Stale(gate.ReasonCode ?? LoadMaterialReasonCodes.StaleSnapshot, gate.Detail);

        if (snapshot!.Generation != material.Generation
            || snapshot.Revision != material.Revision
            || !string.Equals(snapshot.SnapshotHash, material.SnapshotHash, StringComparison.Ordinal)
            || !string.Equals(snapshot.Transaction.Id, material.TransactionId, StringComparison.Ordinal)
            || !string.Equals(snapshot.CommittedActiveVersion, material.Version, StringComparison.Ordinal)
            || !string.Equals(snapshot.CommittedPackageHash, material.PackageHash, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(snapshot.CommittedManifestHash, material.ManifestHash, StringComparison.OrdinalIgnoreCase))
        {
            return LoadMaterialValidation.Stale(
                LoadMaterialReasonCodes.StaleSnapshot,
                $"state moved: gen {snapshot.Generation}/{snapshot.Revision} vs material {material.Generation}/{material.Revision}");
        }

        var expected = material.Files.ToDictionary(
            file => file.RelativePath,
            file => new VerifiedFile(file.RelativePath, file.Length, file.Sha256),
            StringComparer.OrdinalIgnoreCase);
        var layout = await ReadVersionDirectoryAsync(material.VersionDirectory, expected, cancellationToken).ConfigureAwait(false);
        if (layout.Rejection is not null)
            return LoadMaterialValidation.Stale(layout.Rejection.ReasonCode ?? LoadMaterialReasonCodes.FingerprintChanged, layout.Rejection.Detail);

        if (!string.Equals(layout.Fingerprint, material.DirectoryFingerprint, StringComparison.Ordinal))
        {
            return LoadMaterialValidation.Stale(
                LoadMaterialReasonCodes.FingerprintChanged,
                $"version directory fingerprint '{layout.Fingerprint}' != material '{material.DirectoryFingerprint}'");
        }

        return LoadMaterialValidation.CurrentState;
    }

    public async ValueTask<LoadMaterialValidation> ValidateFormalStartAsync(
        VerifiedLoadMaterial material,
        FormalStartExpectation expectation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(material);
        ArgumentNullException.ThrowIfNull(expectation);

        var snapshotResult = ReadSnapshot(material.PluginId, out var snapshot);
        if (snapshotResult is not null)
            return LoadMaterialValidation.Stale(snapshotResult.ReasonCode ?? LoadMaterialReasonCodes.StaleSnapshot, snapshotResult.Detail);

        var gate = CheckFormalExpectation(expectation, snapshot!);
        if (gate is not null)
            return LoadMaterialValidation.Stale(gate.ReasonCode ?? LoadMaterialReasonCodes.StaleSnapshot, gate.Detail);

        if (snapshot!.Generation != material.Generation
            || snapshot.Revision != material.Revision
            || !string.Equals(snapshot.SnapshotHash, material.SnapshotHash, StringComparison.Ordinal)
            || !string.Equals(snapshot.Transaction.Id, material.TransactionId, StringComparison.Ordinal)
            || !string.Equals(snapshot.CommittedActiveVersion, material.Version, StringComparison.Ordinal)
            || !string.Equals(snapshot.CommittedPackageHash, material.PackageHash, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(snapshot.CommittedManifestHash, material.ManifestHash, StringComparison.OrdinalIgnoreCase))
        {
            return LoadMaterialValidation.Stale(
                LoadMaterialReasonCodes.StaleSnapshot,
                $"state moved: gen {snapshot.Generation}/{snapshot.Revision} vs material {material.Generation}/{material.Revision}");
        }

        var expected = material.Files.ToDictionary(
            file => file.RelativePath,
            file => new VerifiedFile(file.RelativePath, file.Length, file.Sha256),
            StringComparer.OrdinalIgnoreCase);
        var layout = await ReadVersionDirectoryAsync(material.VersionDirectory, expected, cancellationToken).ConfigureAwait(false);
        if (layout.Rejection is not null)
            return LoadMaterialValidation.Stale(layout.Rejection.ReasonCode ?? LoadMaterialReasonCodes.FingerprintChanged, layout.Rejection.Detail);

        if (!string.Equals(layout.Fingerprint, material.DirectoryFingerprint, StringComparison.Ordinal))
        {
            return LoadMaterialValidation.Stale(
                LoadMaterialReasonCodes.FingerprintChanged,
                $"version directory fingerprint '{layout.Fingerprint}' != material '{material.DirectoryFingerprint}'");
        }

        return LoadMaterialValidation.CurrentState;
    }

    private static LoadMaterialResult? CheckFormalExpectation(FormalStartExpectation expectation, PluginStateSnapshot snapshot)
    {
        var pluginId = expectation.PluginId;
        if (!string.Equals(snapshot.PluginId, pluginId.Value, StringComparison.Ordinal))
            return LoadMaterialResult.Reject(LoadMaterialReasonCodes.PackageIdentityMismatch, $"snapshot plugin id '{snapshot.PluginId}' != '{pluginId}'");

        if (snapshot.Disabled)
            return LoadMaterialResult.Reject(LoadMaterialReasonCodes.PluginDisabled, "plugin is disabled");

        if (snapshot.Generation != expectation.Generation
            || snapshot.Revision != expectation.Revision
            || !string.Equals(snapshot.SnapshotHash, expectation.SnapshotHash, StringComparison.Ordinal)
            || !string.Equals(snapshot.Transaction.Id, expectation.TransactionId, StringComparison.Ordinal))
        {
            return LoadMaterialResult.Reject(
                LoadMaterialReasonCodes.StaleSnapshot,
                $"authoritative state gen {snapshot.Generation}/rev {snapshot.Revision}/txn '{snapshot.Transaction.Id}'/hash '{snapshot.SnapshotHash}' does not match the formal-start expectation gen {expectation.Generation}/rev {expectation.Revision}/txn '{expectation.TransactionId}'/hash '{expectation.SnapshotHash}'");
        }

        if (!string.Equals(snapshot.CommittedActiveVersion, expectation.Version, StringComparison.Ordinal)
            || !string.Equals(snapshot.CommittedPackageHash, expectation.PackageHash, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(snapshot.CommittedManifestHash, expectation.ManifestHash, StringComparison.OrdinalIgnoreCase))
        {
            return LoadMaterialResult.Reject(
                LoadMaterialReasonCodes.PackageIdentityMismatch,
                "committed version/package/manifest do not match the formal-start expectation");
        }

        if (!expectation.AllowedTransactionStates.Contains(snapshot.Transaction.State.ToString(), StringComparer.Ordinal))
        {
            return LoadMaterialResult.Reject(
                LoadMaterialReasonCodes.RecoveryPending,
                $"transaction state '{snapshot.Transaction.State}' is not allowed for this formal start");
        }

        var startPhase = snapshot.Transaction.StartPhase?.ToString();
        if (startPhase is null || !expectation.AllowedStartPhases.Contains(startPhase, StringComparer.Ordinal))
        {
            return LoadMaterialResult.Reject(
                LoadMaterialReasonCodes.ServiceNotReady,
                $"startPhase '{startPhase ?? "<null>"}' is not allowed for this formal start");
        }

        if (expectation.RequiredServiceReady is { } required && snapshot.Transaction.ServiceReady != required)
        {
            return LoadMaterialResult.Reject(
                LoadMaterialReasonCodes.ServiceNotReady,
                $"serviceReady is {snapshot.Transaction.ServiceReady}, expected {required}");
        }

        if (expectation.RequiredRoutePublication is { } route
            && !string.Equals(snapshot.Transaction.RoutePublication?.ToString() ?? "None", route, StringComparison.Ordinal))
        {
            return LoadMaterialResult.Reject(
                LoadMaterialReasonCodes.ServiceNotReady,
                $"routePublication is {snapshot.Transaction.RoutePublication?.ToString() ?? "None"}, expected {route}");
        }

        return null;
    }

    private sealed record MaterialBinding(
        PluginId PluginId,
        string Version,
        string PackageHash,
        string ManifestHash,
        int Generation,
        long Revision,
        string SnapshotHash,
        string TransactionId,
        bool ServiceReady,
        string RoutePublication);

    private LoadMaterialResult? ReadSnapshot(PluginId pluginId, out PluginStateSnapshot? snapshot)
    {
        snapshot = null;
        try
        {
            var store = new StateStore(_storeRoot);
            var read = store.ReadAuthoritativeState(pluginId);
            if (read.IsInitializedEmpty)
                return LoadMaterialResult.Reject(LoadMaterialReasonCodes.NotCommitted, "plugin has no committed version");

            snapshot = read.Current;
            return null;
        }
        catch (StateException ex)
        {
            return LoadMaterialResult.Reject(
                ex.Code == StateReasonCodes.PluginNotInitialized ? LoadMaterialReasonCodes.StateNotInitialized : LoadMaterialReasonCodes.StateInvalid,
                $"{ex.Code}: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return LoadMaterialResult.Reject(LoadMaterialReasonCodes.StateInvalid, ex.Message);
        }
    }

    private static LoadMaterialResult? CheckSnapshotReady(PluginId pluginId, PluginStateSnapshot snapshot)
    {
        if (!string.Equals(snapshot.PluginId, pluginId.Value, StringComparison.Ordinal))
        {
            return LoadMaterialResult.Reject(
                LoadMaterialReasonCodes.PackageIdentityMismatch,
                $"snapshot plugin id '{snapshot.PluginId}' != '{pluginId}'");
        }

        if (snapshot.Disabled)
            return LoadMaterialResult.Reject(LoadMaterialReasonCodes.PluginDisabled, "plugin is disabled");

        if (snapshot.Transaction.State is not (TransactionState.Committed or TransactionState.RolledBack))
        {
            return LoadMaterialResult.Reject(
                LoadMaterialReasonCodes.RecoveryPending,
                $"transaction state is {snapshot.Transaction.State}");
        }

        if (string.IsNullOrWhiteSpace(snapshot.CommittedActiveVersion) || string.IsNullOrWhiteSpace(snapshot.CommittedPackageHash))
            return LoadMaterialResult.Reject(LoadMaterialReasonCodes.NotCommitted, "no committed version");

        if (!snapshot.Transaction.ServiceReady)
            return LoadMaterialResult.Reject(LoadMaterialReasonCodes.ServiceNotReady, "serviceReady is false");

        if (snapshot.Transaction.StartPhase != StartPhase.Started)
        {
            return LoadMaterialResult.Reject(
                LoadMaterialReasonCodes.ServiceNotReady,
                $"startPhase is {snapshot.Transaction.StartPhase?.ToString() ?? "<null>"}");
        }

        return null;
    }

    private static async Task<DirectoryLayout> ReadVersionDirectoryAsync(
        string versionDirectory,
        IReadOnlyDictionary<string, VerifiedFile> expected,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(versionDirectory))
            return DirectoryLayout.Reject(LoadMaterialReasonCodes.VersionDirectoryMissing, versionDirectory);

        var actual = new Dictionary<string, (string FullPath, string Sha256, long Length)>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(versionDirectory, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = new FileInfo(file);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                return DirectoryLayout.Reject(LoadMaterialReasonCodes.ReparsePoint, $"'{file}' is a reparse point");
            if ((info.Attributes & FileAttributes.Directory) != 0)
                return DirectoryLayout.Reject(LoadMaterialReasonCodes.UnsupportedPayload, $"'{file}' is not a regular file");

            var relative = Normalize(Path.GetRelativePath(versionDirectory, file));
            if (!IsSupportedLayout(relative))
                return DirectoryLayout.Reject(LoadMaterialReasonCodes.UnsupportedPayload, $"'{relative}' is outside manifest.json + lib/**/*.dll");

            if (!expected.ContainsKey(relative))
                return DirectoryLayout.Reject(LoadMaterialReasonCodes.VersionDirectoryMismatch, $"unverified file '{relative}' exists in the version directory");

            string sha;
            try
            {
                await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[81920];
                int read;
                long total = 0;
                while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > MaxVerifiedFileBytes)
                        return DirectoryLayout.Reject(LoadMaterialReasonCodes.UnsupportedPayload, $"'{relative}' is larger than the S3 managed limit");
                    hash.AppendData(buffer, 0, read);
                }

                sha = Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return DirectoryLayout.Reject(LoadMaterialReasonCodes.FileHashMismatch, $"'{relative}' could not be read: {ex.Message}");
            }

            actual[relative] = (file, sha, info.Length);
        }

        foreach (var directory in Directory.EnumerateDirectories(versionDirectory, "*", SearchOption.AllDirectories))
        {
            var info = new DirectoryInfo(directory);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                return DirectoryLayout.Reject(LoadMaterialReasonCodes.ReparsePoint, $"directory '{directory}' is a reparse point");
        }

        foreach (var (path, verified) in expected)
        {
            if (!actual.ContainsKey(path))
                return DirectoryLayout.Reject(LoadMaterialReasonCodes.VersionDirectoryMismatch, $"verified file '{path}' is missing from the version directory");

            var onDisk = actual[path];
            if (!string.Equals(onDisk.Sha256, verified.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return DirectoryLayout.Reject(
                    LoadMaterialReasonCodes.FileHashMismatch,
                    $"'{path}' hash {onDisk.Sha256} != verified {verified.Sha256}");
            }
        }

        var fingerprintLines = actual
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => entry.Key + "|" + entry.Value.Sha256 + "\n");
        using var directoryHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var line in fingerprintLines)
            directoryHash.AppendData(System.Text.Encoding.UTF8.GetBytes(line));
        var fingerprint = "sha256:" + Convert.ToHexStringLower(directoryHash.GetHashAndReset());

        var files = actual
            .Select(entry => new FileRecord(entry.Key, entry.Value.FullPath, entry.Value.Sha256, entry.Value.Length))
            .ToArray();
        return new DirectoryLayout(files, fingerprint, null);
    }

    private static bool IsSupportedLayout(string relative)
    {
        if (string.Equals(relative, ManifestFileName, StringComparison.OrdinalIgnoreCase))
            return true;

        // The official NuGet nuspec is immutable package metadata; it is verified and hashed with
        // the rest of the payload but is never an executable entry.
        if (!relative.Contains('/') && relative.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase))
            return true;

        return relative.StartsWith("lib/", StringComparison.OrdinalIgnoreCase)
               && relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
               && relative.Count(character => character == '/') == 2;
    }

    private static string Normalize(string path) => path.Replace('\\', '/');

    private static async Task<byte[]> ReadBoundedAsync(string path, long maxBytes, CancellationToken cancellationToken)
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
                throw new IOException($"'{path}' exceeds the S3 managed file limit");
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private sealed record FileRecord(string RelativePath, string FullPath, string Sha256, long Length);

    private sealed record DirectoryLayout(
        IReadOnlyList<FileRecord> Files,
        string Fingerprint,
        LoadMaterialResult? Rejection)
    {
        public static DirectoryLayout Reject(string code, string detail) =>
            new(Array.Empty<FileRecord>(), string.Empty, LoadMaterialResult.Reject(code, detail));
    }
}

