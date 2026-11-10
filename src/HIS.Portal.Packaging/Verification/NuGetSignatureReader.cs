using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using NuGet.Packaging;
using NuGet.Packaging.Signing;

namespace HIS.Portal.Packaging.Verification;

/// <summary>Facts read from the official NuGet Author signature of a package.</summary>
internal sealed record NuGetSignatureFacts(
    bool IsSigned,
    SignatureType? DeclaredType,
    bool CmsValid,
    bool IntegrityValid,
    SignerIdentity? Signer,
    X509Certificate2? Certificate,
    string? Detail);

/// <summary>
/// Reads the official NuGet signature through <c>NuGet.Packaging</c>. The CMS check and the
/// package content-integrity check are separate steps so the failure code stays stable:
/// a modified signature is <c>SignatureInvalid</c>, modified content is <c>IntegrityInvalid</c>.
/// No trust decision is made here.
/// </summary>
internal static class NuGetSignatureReader
{
    public static async ValueTask<NuGetSignatureFacts> ReadAsync(byte[] packageBytes, CancellationToken cancellationToken)
    {
        try
        {
            using var stream = new MemoryStream(packageBytes, writable: false);
            using var reader = new PackageArchiveReader(stream, leaveStreamOpen: false);

            if (!await reader.IsSignedAsync(cancellationToken).ConfigureAwait(false))
            {
                return new NuGetSignatureFacts(false, null, false, false, null, null, "package has no .signature.p7s");
            }

            PrimarySignature? signature = null;
            try
            {
                signature = await reader.GetPrimarySignatureAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is CryptographicException or InvalidOperationException or SignatureException)
            {
                return new NuGetSignatureFacts(true, null, false, false, null, null, $"primary signature is unreadable: {ex.Message}");
            }

            if (signature is null)
            {
                return new NuGetSignatureFacts(true, null, false, false, null, null, "primary signature is missing");
            }

            var typeDetail = $"signatureType={signature.Type}";
            var signerCertificate = signature.SignerInfo?.Certificate;

            var cmsValid = false;
            string? cmsDetail = null;
            try
            {
                signature.SignedCms.CheckSignature(verifySignatureOnly: true);
                cmsValid = true;
            }
            catch (CryptographicException ex)
            {
                cmsDetail = $"CMS signature check failed: {ex.Message}";
            }

            var integrityValid = false;
            string? integrityDetail = null;
            try
            {
                await reader.ValidateIntegrityAsync(signature.SignatureContent, cancellationToken).ConfigureAwait(false);
                integrityValid = true;
            }
            catch (Exception ex) when (ex is CryptographicException or InvalidOperationException or SignatureException or InvalidDataException)
            {
                integrityDetail = $"package integrity check failed: {ex.Message}";
            }

            var signer = signerCertificate is null ? null : BuildSignerIdentity(signerCertificate);
            var detail = string.Join("; ", new[] { typeDetail, cmsDetail, integrityDetail }.Where(text => text is not null));

            return new NuGetSignatureFacts(
                true,
                signature.Type,
                cmsValid,
                integrityValid,
                signer,
                signerCertificate,
                detail.Length == 0 ? null : detail);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
        {
            return new NuGetSignatureFacts(false, null, false, false, null, null, $"package is not a readable nupkg: {ex.Message}");
        }
    }

    private static SignerIdentity BuildSignerIdentity(X509Certificate2 certificate)
    {
        var spki = certificate.PublicKey.ExportSubjectPublicKeyInfo();
        return new SignerIdentity(
            null,
            SignerIdentity.BuildKeyId(spki),
            SignerIdentity.BuildSpkiHex(spki),
            NormalizeSerial(Convert.ToHexString(certificate.SerialNumberBytes.Span)),
            certificate.NotBefore.ToUniversalTime(),
            certificate.NotAfter.ToUniversalTime(),
            certificate.Subject,
            certificate.Thumbprint);
    }

    internal static string NormalizeSerial(string serial)
    {
        var trimmed = serial.TrimStart('0');
        return (trimmed.Length == 0 ? "0" : trimmed).ToUpperInvariant();
    }
}

/// <summary>Result of building a chain against the in-process root anchors.</summary>
public sealed record ChainTrustResult(
    bool Trusted,
    bool CertificateTimeValid,
    IReadOnlyList<string> Statuses,
    string? Error)
{
    public static ChainTrustResult Fail(string error) => new(false, false, Array.Empty<string>(), error);
}

/// <summary>
/// Chain evaluation with <see cref="X509ChainTrustMode.CustomRootTrust"/>. Only in-process anchors
/// and trust.json issuers are trusted; certificates carried inside the package never become roots.
/// </summary>
public static class ChainTrustEvaluator
{
    private const string CodeSigningEkuOid = "1.3.6.1.5.5.7.3.3";

    public static ChainTrustResult Evaluate(
        X509Certificate2 signer,
        IReadOnlyList<X509Certificate2> trustedRoots,
        IReadOnlyList<X509Certificate2>? intermediateCandidates,
        DateTimeOffset verificationTime)
    {
        ArgumentNullException.ThrowIfNull(signer);
        ArgumentNullException.ThrowIfNull(trustedRoots);
        if (trustedRoots.Count == 0)
        {
            return ChainTrustResult.Fail("no trusted root anchors are configured");
        }

        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationTime = verificationTime.UtcDateTime;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid(CodeSigningEkuOid));
            foreach (var root in trustedRoots)
            {
                chain.ChainPolicy.CustomTrustStore.Add(root);
            }

            if (intermediateCandidates is not null)
            {
                foreach (var candidate in intermediateCandidates)
                {
                    chain.ChainPolicy.ExtraStore.Add(candidate);
                }
            }

            var built = chain.Build(signer);
            var statuses = chain.ChainStatus
                .Select(status => $"{status.Status}:{status.StatusInformation.Trim()}")
                .ToList();

            var blocking = chain.ChainStatus
                .Where(status => status.Status is not (X509ChainStatusFlags.NoError or X509ChainStatusFlags.NotTimeValid))
                .ToArray();

            var leafTimeValid = verificationTime >= signer.NotBefore && verificationTime <= signer.NotAfter;
            var nonLeafTimeValid = chain.ChainElements
                .Cast<X509ChainElement>()
                .Skip(1)
                .All(element => verificationTime >= element.Certificate.NotBefore
                                && verificationTime <= element.Certificate.NotAfter);

            // Only trust.json issuers may act as intermediates. A chain repaired from the machine
            // cache or from certificates embedded in the package must not become an authorized
            // chain, even if Windows could build it.
            var intermediatesAuthorized = true;
            var elements = chain.ChainElements.Cast<X509ChainElement>().ToArray();
            for (var index = 1; index < elements.Length - 1; index++)
            {
                var elementSpki = SHA256.HashData(elements[index].Certificate.PublicKey.ExportSubjectPublicKeyInfo());
                var authorized = intermediateCandidates is not null
                    && intermediateCandidates.Any(candidate => CryptographicOperations.FixedTimeEquals(
                        elementSpki,
                        SHA256.HashData(candidate.PublicKey.ExportSubjectPublicKeyInfo())));
                if (!authorized)
                {
                    intermediatesAuthorized = false;
                    statuses.Add("UntrustedIntermediate: chain contains an intermediate that trust.json does not authorize");
                    break;
                }
            }

            // The publisher certificate must carry the Code Signing EKU explicitly. A certificate
            // without an EKU extension is not "valid for all purposes" here: the design requires
            // the publisher role, and the package must not borrow a generic CA/client cert.
            if (!HasCodeSigningEku(signer))
            {
                statuses.Add("NotValidForUsage: publisher certificate has no Code Signing EKU");
                return new ChainTrustResult(false, leafTimeValid, statuses, null);
            }

            // An expired leaf is reported separately as CertificateTimeInvalid; every other chain
            // component (intermediate/root) must be time-valid, and any non-time chain failure is
            // respected. A package cannot repair a missing intermediate from its own CMS or the
            // machine cache: only the anchors and the authenticated trust issuers are in the chain.
            var trusted = blocking.Length == 0
                && intermediatesAuthorized
                && (built ? nonLeafTimeValid : (!leafTimeValid && nonLeafTimeValid));

            return new ChainTrustResult(trusted, leafTimeValid, statuses, null);
        }
        catch (CryptographicException ex)
        {
            return ChainTrustResult.Fail($"chain build failed: {ex.Message}");
        }
    }

    private static bool HasCodeSigningEku(X509Certificate2 certificate)
    {
        var eku = certificate.Extensions
            .OfType<X509EnhancedKeyUsageExtension>()
            .FirstOrDefault();
        if (eku is null)
        {
            return false;
        }

        foreach (var oid in eku.EnhancedKeyUsages)
        {
            if (oid.Value == CodeSigningEkuOid)
            {
                return true;
            }
        }

        return false;
    }
}
