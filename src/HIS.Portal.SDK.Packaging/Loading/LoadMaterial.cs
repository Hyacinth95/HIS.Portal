using HIS.Portal.SDK.Packaging.Updates;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.SDK.Packaging;

/// <summary>
/// Stable rejection reasons for the controlled load material. They are host-side diagnostics, not a
/// frozen wire format; no plugin sees them.
/// </summary>
public static class LoadMaterialReasonCodes
{
    public const string StateInvalid = "StateInvalid";

    public const string StateNotInitialized = "StateNotInitialized";

    public const string PluginDisabled = "PluginDisabled";

    public const string ServiceNotReady = "ServiceNotReady";

    public const string RecoveryPending = "RecoveryPending";

    public const string NotCommitted = "NotCommitted";

    public const string PackageMissing = "PackageMissing";

    public const string PackageVerificationFailed = "PackageVerificationFailed";

    public const string PackageIdentityMismatch = "PackageIdentityMismatch";

    public const string ManifestMismatch = "ManifestMismatch";

    public const string VersionDirectoryMissing = "VersionDirectoryMissing";

    public const string VersionDirectoryMismatch = "VersionDirectoryMismatch";

    public const string FileHashMismatch = "FileHashMismatch";

    public const string ReparsePoint = "ReparsePoint";

    public const string UnsupportedPayload = "UnsupportedPayload";

    public const string EntryMissing = "EntryMissing";

    public const string SharedAssemblyOverride = "SharedAssemblyOverride";

    public const string StaleSnapshot = "StaleSnapshot";

    public const string FingerprintChanged = "FingerprintChanged";

    public const string MaterialReleased = "MaterialReleased";
}

/// <summary>
/// One file that was read exactly once from the committed version directory and hashed against the
/// S1 verified inventory. The bytes are held by this instance; <see cref="OpenRead"/> hands out a
/// fresh stream over the same immutable bytes so the runtime never re-opens a mutable path.
/// </summary>
public sealed class VerifiedLoadFile
{
    private readonly byte[] _content;

    public VerifiedLoadFile(string relativePath, string sha256, byte[] content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);
        ArgumentNullException.ThrowIfNull(content);
        RelativePath = relativePath.Replace('\\', '/');
        Sha256 = sha256;
        _content = content.ToArray();
    }

    /// <summary>Package-relative path with forward slashes, exactly as verified by S1.</summary>
    public string RelativePath { get; }

    public string Sha256 { get; }

    public long Length => _content.LongLength;


    /// <summary>A new read-only stream over the verified bytes.</summary>
    public Stream OpenRead() => new MemoryStream(_content.ToArray(), writable: false);
}

/// <summary>
/// The complete, immutable load material for one committed plugin version: the State identity
/// (generation/revision/snapshot hash/transaction) that was read before verification, the S1
/// package identity, and the bytes of every managed file. It deliberately contains no Packaging
/// types, no file-system handles and no verification callbacks.
/// </summary>
public sealed class VerifiedLoadMaterial
{
    public VerifiedLoadMaterial(
        PluginId pluginId,
        string version,
        string packageHash,
        string manifestHash,
        string manifestJson,
        string path,
        string versionDirectory,
        int generation,
        long revision,
        string snapshotHash,
        string transactionId,
        bool serviceReady,
        string routePublication,
        DateTimeOffset verifiedAt,
        string? trustSequence,
        string? revocationSequence,
        string directoryFingerprint,
        VerifiedLoadFile entry,
        IReadOnlyList<VerifiedLoadFile> files)
    {
        PluginId = pluginId;
        Version = version;
        PackageHash = packageHash;
        ManifestHash = manifestHash;
        ManifestJson = manifestJson;
        PackagePath = path;
        VersionDirectory = versionDirectory;
        Generation = generation;
        Revision = revision;
        SnapshotHash = snapshotHash;
        TransactionId = transactionId;
        ServiceReady = serviceReady;
        RoutePublication = routePublication;
        VerifiedAt = verifiedAt;
        TrustSequence = trustSequence;
        RevocationSequence = revocationSequence;
        DirectoryFingerprint = directoryFingerprint;
        Entry = entry;
        Files = Array.AsReadOnly(files.ToArray());
    }

    public PluginId PluginId { get; }

    public string Version { get; }

    public string PackageHash { get; }

    public string ManifestHash { get; }

    public string ManifestJson { get; }

    public string PackagePath { get; }

    public string VersionDirectory { get; }

    public int Generation { get; }

    public long Revision { get; }

    public string SnapshotHash { get; }

    public string TransactionId { get; }

    public bool ServiceReady { get; }

    public string RoutePublication { get; }

    public DateTimeOffset VerifiedAt { get; }

    public string? TrustSequence { get; }

    public string? RevocationSequence { get; }

    /// <summary>SHA-256 over the sorted <c>relativePath|sha256</c> lines of the version directory.</summary>
    public string DirectoryFingerprint { get; }

    public VerifiedLoadFile Entry { get; }

    public IReadOnlyList<VerifiedLoadFile> Files { get; }

    public PackageIdentity Identity => new(PluginId, Version, PackageHash);

    /// <summary>
    /// Returns a new immutable material with the authoritative service fields that were committed
    /// after this material was loaded. It changes no bytes and performs no I/O; P5 uses it for the
    /// in-memory gate swap so page admission sees <c>Published</c> without re-reading the store.
    /// </summary>
    public VerifiedLoadMaterial WithAuthoritativeService(
        int generation,
        long revision,
        string snapshotHash,
        string transactionId,
        bool serviceReady,
        string routePublication) =>
        new(
            PluginId,
            Version,
            PackageHash,
            ManifestHash,
            ManifestJson,
            PackagePath,
            VersionDirectory,
            generation,
            revision,
            snapshotHash,
            transactionId,
            serviceReady,
            routePublication,
            VerifiedAt,
            TrustSequence,
            RevocationSequence,
            DirectoryFingerprint,
            Entry,
            Files);
}

public sealed record LoadMaterialResult(
    bool Accepted,
    string? ReasonCode,
    string Detail,
    VerifiedLoadMaterial? Material)
{
    public static LoadMaterialResult Accept(VerifiedLoadMaterial material) =>
        new(true, null, string.Empty, material);

    public static LoadMaterialResult Reject(string reasonCode, string detail) =>
        new(false, reasonCode, detail, null);
}

public sealed record LoadMaterialValidation(bool Current, string? ReasonCode, string Detail)
{
    public static LoadMaterialValidation CurrentState { get; } = new(true, null, string.Empty);

    public static LoadMaterialValidation Stale(string reasonCode, string detail) =>
        new(false, reasonCode, detail);
}

/// <summary>
/// The single narrow port between host-side verification/state (S1/S2) and the runtime loader.
/// The runtime never sees a package verifier, a store, or a <c>VerifiedPackage</c>; the host
/// implementation must hold the exact bytes it verified and must fail closed on any doubt. The
/// material is re-validated at the execution boundary so a snapshot that changed while a
/// verification was in flight can never be started.
/// </summary>
public interface IVerifiedLoadMaterialProvider
{
    ValueTask<LoadMaterialResult> ResolveAsync(PluginId pluginId, CancellationToken cancellationToken = default);

    ValueTask<LoadMaterialValidation> ValidateStillCurrentAsync(
        VerifiedLoadMaterial material,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The isolated, non-plugin-visible formal-start material path (S5). It is implemented by the same
/// host adapter as <see cref="IVerifiedLoadMaterialProvider"/>, but every request carries the exact
/// authoritative binding that was re-verified by the updater (plugin/version/generation/revision/
/// txn/hash) plus the allowed transaction/start/publication phase. The ordinary load path keeps its
/// Committed + Started + serviceReady + Published requirement; this interface never widens it.
/// </summary>
public interface IFormalLoadMaterialProvider
{
    ValueTask<LoadMaterialResult> ResolveFormalStartAsync(
        FormalStartExpectation expectation,
        CancellationToken cancellationToken = default);

    ValueTask<LoadMaterialValidation> ValidateFormalStartAsync(
        VerifiedLoadMaterial material,
        FormalStartExpectation expectation,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The shared assembly names that must keep a single default-context identity. The list lives next
/// to the load-material contract so host-side verification and the runtime loader agree without the
/// runtime referencing Avalonia or the host.
/// </summary>
public static class PluginSharedAssemblyNames
{
    private static readonly HashSet<string> ExactNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "HIS.Portal.SDK",
        "HIS.Portal.SDK.Packaging",
        "HIS.Portal.UI.Avalonia",
        "netstandard",
        "mscorlib",
        "WindowsBase",
        "System",
        "System.Private.CoreLib",
        "CommunityToolkit.Mvvm",
    };

    private static readonly string[] Prefixes =
    [
        "Avalonia",
        "SkiaSharp",
        "HarfBuzzSharp",
        "MicroCom",
        "Tmds.",
        "System.",
        "Microsoft.",
    ];

    private static readonly HashSet<string> ContractAssemblyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "HIS.Portal.SDK",
        "HIS.Portal.SDK.Packaging",
        "HIS.Portal.UI.Avalonia",
    };

    public static bool IsContractAssembly(string simpleName) => ContractAssemblyNames.Contains(simpleName);

    public static bool IsShared(string simpleName)
    {
        if (string.IsNullOrWhiteSpace(simpleName))
            return false;

        return ExactNames.Contains(simpleName)
               || Prefixes.Any(prefix => simpleName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }
}

