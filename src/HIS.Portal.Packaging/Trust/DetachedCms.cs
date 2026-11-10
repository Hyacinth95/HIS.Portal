using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;

namespace HIS.Portal.Packaging.Trust;

/// <summary>Outcome of verifying a detached CMS signature against internal root anchors.</summary>
public sealed record DetachedCmsVerification(
    bool SignatureValid,
    bool ChainTrusted,
    bool SignerTimeValid,
    X509Certificate2? Signer,
    IReadOnlyList<string> Diagnostics)
{
    public bool Trusted => SignatureValid && ChainTrusted && SignerTimeValid;

    public static DetachedCmsVerification Fail(string diagnostic) =>
        new(false, false, false, null, [diagnostic]);
}

/// <summary>
/// Detached CMS (PKCS#7) signing and verification for trust/revocation documents.
/// The signature is real CMS produced by <see cref="SignedCms"/>; only the trust decision is local
/// and rooted in the in-process anchors, never in the OS certificate store. The caller must still
/// authorize the signer's role: a valid chain is not an authorization to sign trust documents.
/// </summary>
public static class DetachedCms
{
    public static byte[] SignDetached(ReadOnlySpan<byte> payload, X509Certificate2 signerCertificate)
    {
        ArgumentNullException.ThrowIfNull(signerCertificate);
        if (!signerCertificate.HasPrivateKey)
        {
            throw new ArgumentException("signing certificate has no private key", nameof(signerCertificate));
        }

        var cms = new SignedCms(new ContentInfo(payload.ToArray()), detached: true);
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, signerCertificate)
        {
            IncludeOption = X509IncludeOption.WholeChain,
            DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"),
        };

        cms.ComputeSignature(signer);
        return cms.Encode();
    }

    public static DetachedCmsVerification VerifyDetached(
        ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> signature,
        IReadOnlyList<X509Certificate2> trustedRoots,
        DateTimeOffset verificationTime,
        IReadOnlyList<X509Certificate2>? intermediateCandidates = null)
    {
        ArgumentNullException.ThrowIfNull(trustedRoots);
        if (trustedRoots.Count == 0)
        {
            return DetachedCmsVerification.Fail("no trusted root anchors are configured");
        }

        SignedCms cms;
        try
        {
            cms = new SignedCms(new ContentInfo(payload.ToArray()), detached: true);
            cms.Decode(signature.ToArray());
        }
        catch (CryptographicException ex)
        {
            return DetachedCmsVerification.Fail($"CMS decode failed: {ex.Message}");
        }

        try
        {
            cms.CheckSignature(verifySignatureOnly: true);
        }
        catch (CryptographicException ex)
        {
            return new DetachedCmsVerification(false, false, false, null, [$"CMS signature check failed: {ex.Message}"]);
        }

        if (cms.SignerInfos.Count != 1)
        {
            return new DetachedCmsVerification(false, false, false, null, [$"CMS must contain exactly one signer, found {cms.SignerInfos.Count}"]);
        }

        var signer = cms.SignerInfos[0].Certificate;
        if (signer is null)
        {
            return new DetachedCmsVerification(false, false, false, null, ["CMS signer certificate is missing"]);
        }

        var timeValid = verificationTime >= signer.NotBefore && verificationTime <= signer.NotAfter;

        var diagnostics = new List<string>();
        var chainTrusted = false;
        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationTime = verificationTime.UtcDateTime;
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
            var blocking = chain.ChainStatus
                .Where(status => status.Status is not (X509ChainStatusFlags.NoError or X509ChainStatusFlags.NotTimeValid))
                .Select(status => $"{status.Status}:{status.StatusInformation.Trim()}")
                .ToArray();

            foreach (var status in blocking)
            {
                diagnostics.Add($"chain {status}");
            }

            // A document signer must have a fully time-valid chain at the verification time: an
            // expired intermediate/root is a chain failure, not a leaf-only exception.
            var allElementsTimeValid = chain.ChainElements
                .Cast<X509ChainElement>()
                .All(element => verificationTime >= element.Certificate.NotBefore
                                && verificationTime <= element.Certificate.NotAfter);

            chainTrusted = built && blocking.Length == 0 && allElementsTimeValid;
            if (!allElementsTimeValid)
            {
                diagnostics.Add("chain contains a certificate outside its validity window");
            }
        }
        catch (CryptographicException ex)
        {
            diagnostics.Add($"chain build failed: {ex.Message}");
        }

        return new DetachedCmsVerification(true, chainTrusted, timeValid, signer, diagnostics);
    }
}
