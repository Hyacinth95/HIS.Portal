using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HIS.Portal.Packaging.Trust;
using HIS.Portal.Packaging.Verification;
using HIS.Portal.SDK.Manifest;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Routing;
using NuGet.Packaging;
using NuGet.Versioning;

namespace HIS.Portal.Packaging;

/// <summary>
/// The package verifier (tasks P2-031 / P2-032, S1 R1 fixes). It implements the fixed order from
/// design section 6.1.4: container, Author signature, CMS, content integrity, internal chain,
/// publisher pin, certificate time, revocation, trust freshness, manifest/nuspec, host/SDK/RID,
/// dependencies and site policy. Manifest bytes are only read after the content is authenticated.
/// Nothing is extracted here; only steps 1-13 decide, and a verified package is returned with the
/// exact bytes that were checked.
/// </summary>
public sealed class PackageVerifier : IPackageVerifier
{
    private readonly TrustMaterial _trust;
    private readonly ITimeProvider _time;
    private readonly IVerificationClockHighWater _clock;
    private readonly IInstallPolicy? _installPolicy;
    private readonly IDependencyCatalog _dependencies;
    private readonly HostCompatibility _host;
    private readonly PackagePolicy _packagePolicy;
    private readonly PackageTimePolicy _timePolicy;

    public PackageVerifier(
        TrustMaterial trust,
        ITimeProvider time,
        IVerificationClockHighWater clock,
        IInstallPolicy? installPolicy,
        IDependencyCatalog? dependencyCatalog = null,
        HostCompatibility? host = null,
        PackagePolicy? packagePolicy = null,
        PackageTimePolicy? timePolicy = null)
    {
        ArgumentNullException.ThrowIfNull(trust);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(clock);
        _trust = trust;
        _time = time;
        _clock = clock;
        _installPolicy = installPolicy;
        _dependencies = dependencyCatalog ?? EmptyDependencyCatalog.Instance;
        _host = host ?? HostCompatibility.S1TestHost;
        _packagePolicy = packagePolicy ?? PackagePolicy.TestDefault;
        _timePolicy = timePolicy ?? PackageTimePolicy.TestDefault;
    }

    /// <summary>Test-only structural trace; production consumers never set it.</summary>
    internal Action<string>? StepObserver { get; init; }

    public async ValueTask<PackageVerificationResult> VerifyAsync(
        PackageVerificationRequest request,
        CancellationToken cancellationToken = default)
    {
        var outcome = await VerifyForImportAsync(request, cancellationToken).ConfigureAwait(false);
        return outcome.Result;
    }

    public async ValueTask<PackageVerificationOutcome> VerifyForImportAsync(
        PackageVerificationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var now = _time.UtcNow.ToUniversalTime();
        var diagnostics = new List<string>();
        var verifiedAt = now;

        if (now == default
            || now.Year < _timePolicy.MinPlausibleYear
            || now.Year > _timePolicy.MaxPlausibleYear)
        {
            return new PackageVerificationOutcome(
                PackageVerificationResult.Reject(
                    PackageReasonCodes.ClockInvalid,
                    verifiedAt,
                    [$"verification time '{now:O}' is not plausible"]),
                null);
        }

        var lastSeen = _clock.LastSeenUtc;
        if (lastSeen is not null && verifiedAt < lastSeen.Value - _timePolicy.RollbackTolerance)
        {
            return new PackageVerificationOutcome(
                PackageVerificationResult.Reject(
                    PackageReasonCodes.ClockRollback,
                    verifiedAt,
                    [$"verification time '{verifiedAt:O}' is below the last seen high-water '{lastSeen.Value:O}'"]),
                null);
        }

        _clock.Observe(verifiedAt);

        // 1. Container precheck: extension, ZIP structure, names, layout bans, nuspec count and
        //    declared quotas. No payload byte is decompressed in this step.
        if (string.IsNullOrWhiteSpace(request.PackagePath))
        {
            return Reject(PackageReasonCodes.PackageInvalid, "package path is empty");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(request.PackagePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Reject(PackageReasonCodes.PackageInvalid, $"package path is invalid: {ex.Message}");
        }

        if (!fullPath.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase))
        {
            return Reject(PackageReasonCodes.PackageInvalid, "package must be a .nupkg file");
        }

        if (!File.Exists(fullPath))
        {
            return Reject(PackageReasonCodes.PackageInvalid, $"package '{fullPath}' does not exist");
        }

        StepObserver?.Invoke("container");

        var packageBytes = await ReadPackageBytesAsync(fullPath, _packagePolicy.MaxPackageBytes, cancellationToken)
            .ConfigureAwait(false);
        if (packageBytes is null)
        {
            return Reject(
                PackageReasonCodes.PackageTooLarge,
                $"package exceeds {_packagePolicy.MaxPackageBytes} bytes while reading");
        }

        var bytes = packageBytes;
        var packageHash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));

        IReadOnlyList<ArchiveEntryInfo> payloadEntries;
        long payloadExpanded;
        using (var archive = OpenArchive(bytes))
        {
            if (archive is null)
            {
                return Reject(PackageReasonCodes.PackageInvalid, "package is not a readable ZIP container");
            }

            var inspection = PackageArchiveInspector.Inspect(archive, _packagePolicy);
            if (!inspection.Ok)
            {
                return Reject(inspection.ReasonCode ?? PackageReasonCodes.PackageInvalid, inspection.Detail ?? "container precheck failed");
            }

            diagnostics.AddRange(inspection.Diagnostics);
            payloadEntries = inspection.PayloadEntries;
            payloadExpanded = inspection.ExpandedBytes;
        }

        if (payloadExpanded > _packagePolicy.MaxExpandedBytes)
        {
            return Reject(PackageReasonCodes.PackageTooLarge, "package expands beyond the configured limit");
        }

        // 2-4. Author signature presence, CMS validity and content integrity.
        StepObserver?.Invoke("signature");
        var signature = await NuGetSignatureReader.ReadAsync(bytes, cancellationToken).ConfigureAwait(false);
        if (!signature.IsSigned)
        {
            return Reject(PackageReasonCodes.Unsigned, "package is not signed");
        }

        if (signature.DeclaredType is null)
        {
            return Reject(PackageReasonCodes.SignatureInvalid, signature.Detail ?? "signature type is unreadable");
        }

        if (signature.DeclaredType != NuGet.Packaging.Signing.SignatureType.Author)
        {
            return Reject(
                PackageReasonCodes.RepositoryOnlySignature,
                signature.Detail ?? "signature is not an Author signature");
        }

        if (!signature.CmsValid)
        {
            return Reject(PackageReasonCodes.SignatureInvalid, signature.Detail ?? "CMS signature is invalid");
        }

        if (!signature.IntegrityValid)
        {
            return Reject(PackageReasonCodes.IntegrityInvalid, signature.Detail ?? "package content integrity failed");
        }

        if (signature.Signer is null)
        {
            return Reject(PackageReasonCodes.SignatureInvalid, "signature has no signer certificate");
        }

        var signerCertificate = signature.Certificate;
        if (signerCertificate is null)
        {
            return Reject(PackageReasonCodes.SignatureInvalid, "signer certificate could not be read");
        }

        StepObserver?.Invoke("content-integrity");

        // Only authenticated content is hashed for the handoff inventory.
        var files = ComputePayloadHashes(bytes, payloadEntries, _packagePolicy, out var hashFailure);
        if (files is null)
        {
            return Reject(hashFailure?.Code ?? PackageReasonCodes.PackageInvalid, hashFailure?.Detail ?? "package payload could not be read");
        }

        StepObserver?.Invoke("payload-inventory");

        // 5. Internal chain (in-process anchors only). Issuers from an unauthenticated trust.json
        //    are never consumed: role/authenticity must be established before chain material.
        StepObserver?.Invoke("chain");
        var authorizedIssuers = _trust.TrustSignatureValid
            ? _trust.Issuers
            : Array.Empty<X509Certificate2>();
        var chain = ChainTrustEvaluator.Evaluate(signerCertificate, _trust.RootAnchors, authorizedIssuers, verifiedAt);
        if (!chain.Trusted)
        {
            return Reject(
                PackageReasonCodes.ChainUntrusted,
                chain.Error ?? string.Join("; ", chain.Statuses.DefaultIfEmpty("certificate does not chain to a trusted root")));
        }

        // 6. Publisher pin: both keyId and SPKI must match the same entry.
        StepObserver?.Invoke("pin");
        var publisherMatch = MatchPublisher(signature.Signer, request.Purpose, verifiedAt, out var publisherReason);
        if (publisherMatch is null)
        {
            return Reject(publisherReason ?? PackageReasonCodes.PinMismatch, "publisher pin does not match");
        }

        var signer = signature.Signer with { PublisherId = publisherMatch.PublisherId };

        // 7. Certificate validity window against the injected clock (leaf reason stays stable).
        StepObserver?.Invoke("certificate-time");
        if (verifiedAt < signerCertificate.NotBefore.ToUniversalTime() || verifiedAt > signerCertificate.NotAfter.ToUniversalTime())
        {
            return Reject(
                PackageReasonCodes.CertificateTimeInvalid,
                $"certificate is valid {signerCertificate.NotBefore:O}..{signerCertificate.NotAfter:O}, verification time {verifiedAt:O}",
                signerIdentity: signer);
        }

        // 8. Revocation table: known revocation, missing/invalid signature, sequence rollback, staleness.
        StepObserver?.Invoke("revocation");
        var revocation = _trust.Revocation;
        if (revocation is null)
        {
            return Reject(PackageReasonCodes.RevocationMissing, "revocation.json is missing", signerIdentity: signer);
        }

        if (!_trust.RevocationSignatureValid)
        {
            return Reject(
                PackageReasonCodes.RevocationMissing,
                "revocation.json signature is not valid for the configured anchors and roles",
                signerIdentity: signer);
        }

        var revokedEntry = FindRevocationEntry(revocation, signer, packageHash);
        if (revokedEntry is not null)
        {
            return Reject(
                PackageReasonCodes.RevocationKnown,
                $"revocation entry '{revokedEntry.Kind}:{revokedEntry.Value}' ({revokedEntry.Reason})",
                signerIdentity: signer);
        }

        if (revocation.Sequence < _trust.RevocationSequenceHighWater)
        {
            return Reject(
                PackageReasonCodes.RevocationStale,
                $"revocation sequence {revocation.Sequence} is below the high-water {_trust.RevocationSequenceHighWater}",
                signerIdentity: signer);
        }

        if (verifiedAt > revocation.NextUpdate)
        {
            return Reject(
                PackageReasonCodes.RevocationStale,
                $"revocation nextUpdate {revocation.NextUpdate:O} is before verification time {verifiedAt:O}",
                signerIdentity: signer);
        }

        if (verifiedAt < revocation.GeneratedAt - _timePolicy.SkewTolerance)
        {
            return Reject(
                PackageReasonCodes.RevocationStale,
                $"revocation generatedAt {revocation.GeneratedAt:O} is in the future",
                signerIdentity: signer);
        }

        // 9. Trust configuration freshness and sequence high-water.
        StepObserver?.Invoke("trust");
        var trust = _trust.Trust;
        if (trust is null)
        {
            return Reject(PackageReasonCodes.TrustMissing, "trust.json is missing", signerIdentity: signer);
        }

        if (!_trust.TrustSignatureValid)
        {
            return Reject(PackageReasonCodes.TrustStale, "trust.json signature/role is not valid for the configured anchors", signerIdentity: signer);
        }

        if (trust.Sequence < _trust.TrustSequenceHighWater)
        {
            return Reject(
                PackageReasonCodes.TrustStale,
                $"trust sequence {trust.Sequence} is below the high-water {_trust.TrustSequenceHighWater}",
                signerIdentity: signer);
        }

        if (verifiedAt > trust.NextUpdate)
        {
            return Reject(
                PackageReasonCodes.TrustStale,
                $"trust nextUpdate {trust.NextUpdate:O} is before verification time {verifiedAt:O}",
                signerIdentity: signer);
        }

        if (verifiedAt < trust.GeneratedAt - _timePolicy.SkewTolerance)
        {
            return Reject(PackageReasonCodes.TrustStale, "trust generatedAt is in the future", signerIdentity: signer);
        }

        // 10. Manifest is read only after content authentication, then validated and bound to the
        //     package's official NuGet identity (single nuspec id/version).
        StepObserver?.Invoke("manifest");
        var manifestBytes = ReadManifestBounded(bytes, ManifestJson.MaxManifestBytes);
        if (manifestBytes is null)
        {
            return Reject(
                PackageReasonCodes.ManifestInvalid,
                "manifest.json is missing or larger than the actual-read manifest limit",
                signerIdentity: signer);
        }

        var validation = ManifestValidator.Validate(manifestBytes, ManifestValidationOptions.Empty);
        if (!validation.IsValid || validation.Manifest is null)
        {
            diagnostics.Add($"manifest: {validation.Describe()}");
            return Reject(PackageReasonCodes.ManifestInvalid, $"manifest is invalid: {validation.Describe()}", signerIdentity: signer);
        }

        var manifest = validation.Manifest;
        var identity = new PackageIdentity(new PluginId(manifest.Id), manifest.Version, packageHash);

        StepObserver?.Invoke("nuspec");
        var identityCheck = PackageIdentityConsistency.Check(bytes, manifest);
        if (!identityCheck.Ok)
        {
            return Reject(identityCheck.Code, identityCheck.Detail, signerIdentity: signer, identityOverride: identity);
        }

        StepObserver?.Invoke("publisher-prefix");
        if (publisherMatch.AllowedPluginIdPrefixes.Count > 0
            && !publisherMatch.AllowedPluginIdPrefixes.Any(prefix =>
                manifest.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return Reject(
                PackageReasonCodes.PinMismatch,
                $"plugin id '{manifest.Id}' is outside the publisher's allowed prefixes",
                signerIdentity: signer,
                identityOverride: identity);
        }

        // 11. Host/SDK/RID compatibility.
        StepObserver?.Invoke("host");
        if (!IsHostCompatible(manifest, _host, out var compatibilityDetail))
        {
            return Reject(PackageReasonCodes.HostOrSdkIncompatible, compatibilityDetail, signerIdentity: signer, identityOverride: identity);
        }

        // 12. Dependencies resolvable, range satisfied and acyclic.
        StepObserver?.Invoke("dependencies");
        foreach (var dependency in manifest.Dependencies)
        {
            if (!_dependencies.TryGetInstalledVersion(dependency.Id, out var installedVersion))
            {
                return Reject(
                    PackageReasonCodes.DependencyMissing,
                    $"dependency '{dependency.Id}' is not installed",
                    signerIdentity: signer,
                    identityOverride: identity);
            }

            if (!SatisfiesRange(installedVersion, dependency.MinVersion, dependency.MaxVersion, out var rangeDetail))
            {
                return Reject(
                    PackageReasonCodes.DependencyMissing,
                    $"dependency '{dependency.Id}' version {installedVersion} does not satisfy the range: {rangeDetail}",
                    signerIdentity: signer,
                    identityOverride: identity);
            }
        }

        if (HasDependencyCycle(manifest))
        {
            return Reject(PackageReasonCodes.DependencyCycle, "dependency graph contains a cycle", signerIdentity: signer, identityOverride: identity);
        }

        // 13. Site policy: install allow list and downgrade rule.
        StepObserver?.Invoke("policy");
        if (_installPolicy is null)
        {
            return Reject(PackageReasonCodes.PolicyDenied, "no install policy is configured; failing closed", signerIdentity: signer, identityOverride: identity);
        }

        if (!_installPolicy.IsPluginAllowed(manifest.Id))
        {
            return Reject(
                PackageReasonCodes.PolicyDenied,
                $"plugin '{manifest.Id}' is not in install policy '{_installPolicy.PolicyId}'",
                signerIdentity: signer,
                identityOverride: identity);
        }

        if (!string.IsNullOrWhiteSpace(request.CurrentVersion)
            && PortalVersion.TryParse(request.CurrentVersion, out var current)
            && PortalVersion.TryParse(manifest.Version, out var incoming)
            && incoming < current
            && !_installPolicy.AllowsDowngrade(manifest.Id))
        {
            return Reject(
                PackageReasonCodes.PolicyDenied,
                $"downgrade from {current} to {incoming} is not allowed by policy '{_installPolicy.PolicyId}'",
                signerIdentity: signer,
                identityOverride: identity);
        }

        var trustSequence = trust.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var revocationSequence = revocation.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var verified = PackageVerificationResult.Accept(identity, signer, verifiedAt, trustSequence, revocationSequence, diagnostics);

        var manifestDocument = new PluginManifestDocument(
            System.Text.Encoding.UTF8.GetString(manifestBytes),
            Convert.ToHexStringLower(SHA256.HashData(manifestBytes)),
            manifest);

        var verifiedPackage = new VerifiedPackage(
            identity,
            bytes,
            manifestDocument,
            files,
            signer,
            verifiedAt,
            trustSequence,
            revocationSequence);

        return new PackageVerificationOutcome(verified, verifiedPackage);

        PackageVerificationOutcome Reject(
            string code,
            string detail,
            SignerIdentity? signerIdentity = null,
            PackageIdentity? identityOverride = null)
        {
            diagnostics.Add(detail);
            return new PackageVerificationOutcome(
                PackageVerificationResult.Reject(
                    code,
                    verifiedAt,
                    diagnostics,
                    identityOverride,
                    signerIdentity),
                null);
        }
    }

    private static ZipArchive? OpenArchive(byte[] bytes)
    {
        try
        {
            return new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read, leaveOpen: false);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Reads at most <paramref name="maxBytes"/>+1 from the opened stream; actual bytes decide.</summary>
    private static async Task<byte[]?> ReadPackageBytesAsync(
        string path,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            FileOptions.SequentialScan);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static byte[]? ReadManifestBounded(byte[] packageBytes, int limit)
    {
        using var archive = OpenArchive(packageBytes);
        var entry = archive?.GetEntry("manifest.json");
        if (entry is null)
        {
            return null;
        }

        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        var total = 0;
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            total += read;
            if (total > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static ReadOnlyCollection<VerifiedFile>? ComputePayloadHashes(
        byte[] bytes,
        IReadOnlyList<ArchiveEntryInfo> entries,
        PackagePolicy policy,
        out (string Code, string Detail)? failure)
    {
        failure = null;
        using var archive = OpenArchive(bytes);
        if (archive is null)
        {
            failure = (PackageReasonCodes.PackageInvalid, "package payload could not be read");
            return null;
        }

        var files = new List<VerifiedFile>(entries.Count);
        long actualTotal = 0;
        foreach (var info in entries)
        {
            var entry = archive.GetEntry(info.Name);
            if (entry is null)
            {
                failure = (PackageReasonCodes.PackageInvalid, $"package entry '{info.Name}' is missing");
                return null;
            }

            using var stream = entry.Open();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long length = 0;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                length += read;
                actualTotal += read;
                if (length > info.Length)
                {
                    failure = (PackageReasonCodes.PackageInvalid, $"entry '{info.Name}' is larger than its declared size");
                    return null;
                }

                if (actualTotal > policy.MaxExpandedBytes)
                {
                    failure = (PackageReasonCodes.PackageTooLarge, "package expands beyond the configured limit while hashing");
                    return null;
                }

                hash.AppendData(buffer, 0, read);
            }

            if (length != info.Length)
            {
                failure = (PackageReasonCodes.PackageInvalid, $"entry '{info.Name}' size does not match the archive declaration");
                return null;
            }

            files.Add(new VerifiedFile(info.Name, length, Convert.ToHexStringLower(hash.GetHashAndReset())));
        }

        return Array.AsReadOnly(files.ToArray());
    }

    private TrustPublisher? MatchPublisher(
        SignerIdentity signer,
        PackageVerificationPurpose purpose,
        DateTimeOffset now,
        out string? reason)
    {
        reason = null;
        var trust = _trust.Trust;
        if (trust is null)
        {
            reason = PackageReasonCodes.TrustMissing;
            return null;
        }

        if (!_trust.TrustSignatureValid)
        {
            reason = PackageReasonCodes.TrustStale;
            return null;
        }

        // Both encodings of the signer identity must match the same entry. An OR match would let a
        // document that binds keyId(A) to spki(B) authorize signer A (R1-01).
        var matches = trust.Publishers
            .Where(publisher => string.Equals(publisher.KeyId, signer.KeyId, StringComparison.Ordinal)
                                && string.Equals(publisher.SpkiSha256, signer.SpkiSha256, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (matches.Length == 0)
        {
            reason = PackageReasonCodes.PinMismatch;
            return null;
        }

        foreach (var publisher in matches)
        {
            if (publisher.State == TrustKeyState.Retired)
            {
                if (purpose == PackageVerificationPurpose.NewActivation)
                {
                    reason = PackageReasonCodes.KeyRetired;
                    continue;
                }

                if (now > publisher.NotAfter)
                {
                    reason = PackageReasonCodes.KeyRetired;
                    continue;
                }
            }

            // The Active/Next validity window is deliberately not re-checked here: the signer
            // certificate window is step 7 (CertificateTimeInvalid), and duplicating it here would
            // shadow that stable reason code. Retired entries keep their retention window above.
            return publisher;
        }

        return null;
    }

    private static RevocationEntry? FindRevocationEntry(RevocationDocument revocation, SignerIdentity signer, string packageHash)
    {
        foreach (var entry in revocation.Entries)
        {
            var matches = entry.Kind switch
            {
                RevocationKind.KeyId => string.Equals(entry.Value, signer.KeyId, StringComparison.Ordinal),
                RevocationKind.Serial => string.Equals(
                    NuGetSignatureReader.NormalizeSerial(entry.Value),
                    NuGetSignatureReader.NormalizeSerial(signer.SerialNumber),
                    StringComparison.OrdinalIgnoreCase),
                RevocationKind.PackageHash => string.Equals(entry.Value, packageHash, StringComparison.OrdinalIgnoreCase),
                _ => false,
            };

            if (matches)
            {
                return entry;
            }
        }

        return null;
    }

    private static bool IsHostCompatible(PluginManifest manifest, HostCompatibility host, out string detail)
    {
        if (!PortalVersion.TryParse(host.HostVersion, out var hostVersion)
            || !PortalVersion.TryParse(manifest.Sdk.MinHostVersion, out var minHost)
            || !PortalVersion.TryParse(manifest.Sdk.MaxHostVersion, out var maxHost))
        {
            detail = "host or manifest version is not parseable";
            return false;
        }

        if (hostVersion < minHost || hostVersion > maxHost)
        {
            detail = $"host version {hostVersion} is outside {minHost}..{maxHost}";
            return false;
        }

        if (!string.Equals(manifest.Sdk.ApiVersion, host.SdkApiVersion, StringComparison.Ordinal))
        {
            detail = $"plugin SDK apiVersion '{manifest.Sdk.ApiVersion}' does not match host '{host.SdkApiVersion}'";
            return false;
        }

        if (!string.Equals(manifest.Runtime.Framework, host.Framework, StringComparison.OrdinalIgnoreCase))
        {
            detail = $"plugin framework '{manifest.Runtime.Framework}' does not match host '{host.Framework}'";
            return false;
        }

        if (!string.Equals(manifest.Runtime.Rid, host.Rid, StringComparison.OrdinalIgnoreCase))
        {
            detail = $"plugin rid '{manifest.Runtime.Rid}' does not match host '{host.Rid}'";
            return false;
        }

        detail = "compatible";
        return true;
    }

    private bool HasDependencyCycle(PluginManifest manifest)
    {
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        return Visit(manifest.Id);

        bool Visit(string pluginId)
        {
            if (state.TryGetValue(pluginId, out var current))
            {
                return current == 1;
            }

            state[pluginId] = 1;
            var edges = string.Equals(pluginId, manifest.Id, StringComparison.OrdinalIgnoreCase)
                ? manifest.Dependencies
                : _dependencies.GetDependencies(pluginId);

            foreach (var edge in edges)
            {
                if (edge is not null && Visit(edge.Id))
                {
                    return true;
                }
            }

            state[pluginId] = 2;
            return false;
        }
    }

    private static bool SatisfiesRange(string version, string? minVersion, string? maxVersion, out string detail)
    {
        detail = "any version";
        if (!PortalVersion.TryParse(version, out var parsed))
        {
            detail = $"installed version '{version}' is not parseable";
            return false;
        }

        if (minVersion is not null)
        {
            if (!PortalVersion.TryParse(minVersion, out var min))
            {
                detail = $"minimum version '{minVersion}' is not parseable";
                return false;
            }

            if (parsed < min)
            {
                detail = $"below minimum {min}";
                return false;
            }
        }

        if (maxVersion is not null)
        {
            if (!PortalVersion.TryParse(maxVersion, out var max))
            {
                detail = $"maximum version '{maxVersion}' is not parseable";
                return false;
            }

            if (parsed > max)
            {
                detail = $"above maximum {max}";
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Official NuGet identity check (R1-06). The package must carry exactly one root nuspec (the
    /// container precheck enforces that); its id must equal the manifest id case-insensitively and
    /// its version must equal the manifest version after NuGet normalization.
    /// </summary>
    private static class PackageIdentityConsistency
    {
        public static (bool Ok, string Code, string Detail) Check(byte[] packageBytes, PluginManifest manifest)
        {
            try
            {
                using var stream = new MemoryStream(packageBytes, writable: false);
                using var reader = new PackageArchiveReader(stream, leaveStreamOpen: false);
                var identity = reader.GetIdentity();

                if (string.IsNullOrWhiteSpace(identity.Id) || !PackageIdValidator.IsValidPackageId(identity.Id))
                {
                    return (false, PackageReasonCodes.PackageInvalid, "nuspec package id is missing or invalid");
                }

                if (!string.Equals(identity.Id, manifest.Id, StringComparison.OrdinalIgnoreCase))
                {
                    return (
                        false,
                        PackageReasonCodes.ManifestMismatch,
                        $"nuspec id '{identity.Id}' does not match manifest id '{manifest.Id}'");
                }

                if (!NuGetVersion.TryParse(manifest.Version, out var manifestVersion))
                {
                    return (false, PackageReasonCodes.ManifestInvalid, $"manifest version '{manifest.Version}' is not a valid NuGet version");
                }

                var manifestNormalized = manifestVersion.ToNormalizedString();
                var nuspecNormalized = identity.Version.ToNormalizedString();
                if (!string.Equals(manifestNormalized, nuspecNormalized, StringComparison.OrdinalIgnoreCase))
                {
                    return (
                        false,
                        PackageReasonCodes.ManifestMismatch,
                        $"nuspec version '{nuspecNormalized}' does not match manifest version '{manifestNormalized}'");
                }

                return (true, string.Empty, string.Empty);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidOperationException or ArgumentException or FormatException or NotSupportedException)
            {
                return (false, PackageReasonCodes.PackageInvalid, $"nuspec identity could not be read: {ex.Message}");
            }
        }
    }
}
