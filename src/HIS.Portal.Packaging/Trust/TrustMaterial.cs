using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HIS.Portal.Packaging.Trust;

/// <summary>
/// The trust material a verifier needs: in-process root anchors (two slots maximum), the signed
/// trust/revocation documents, their signature validity and the persisted sequence high-water
/// marks. Nothing here is read from the OS certificate store or from a package.
/// </summary>
public sealed class TrustMaterial
{
    public TrustMaterial(
        IReadOnlyList<X509Certificate2> rootAnchors,
        TrustDocument? trust,
        RevocationDocument? revocation,
        bool trustSignatureValid,
        bool revocationSignatureValid,
        long trustSequenceHighWater = 0,
        long revocationSequenceHighWater = 0,
        IReadOnlyList<X509Certificate2>? issuers = null,
        IReadOnlyList<string>? diagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(rootAnchors);
        RootAnchors = rootAnchors;
        Trust = trust;
        Revocation = revocation;
        TrustSignatureValid = trustSignatureValid;
        RevocationSignatureValid = revocationSignatureValid;
        TrustSequenceHighWater = trustSequenceHighWater;
        RevocationSequenceHighWater = revocationSequenceHighWater;
        Issuers = issuers ?? Array.Empty<X509Certificate2>();
        Diagnostics = diagnostics ?? Array.Empty<string>();
    }

    public IReadOnlyList<X509Certificate2> RootAnchors { get; }

    public IReadOnlyList<X509Certificate2> Issuers { get; }

    public TrustDocument? Trust { get; }

    public RevocationDocument? Revocation { get; }

    public bool TrustSignatureValid { get; }

    public bool RevocationSignatureValid { get; }

    public long TrustSequenceHighWater { get; }

    public long RevocationSequenceHighWater { get; }

    public IReadOnlyList<string> Diagnostics { get; }
}

/// <summary>File locations of the trust inputs for <see cref="TrustMaterialLoader"/>.</summary>
public sealed record TrustMaterialFiles(
    string RootAnchorsPath,
    string? TrustJsonPath,
    string? TrustSignaturePath,
    string? RevocationJsonPath,
    string? RevocationSignaturePath);

/// <summary>
/// Loads trust material from files. Role is checked before the document is consumed:
/// trust.json must be signed by a configured root anchor; revocation.json must be signed by a root
/// anchor or by an issuing CA that the <b>authenticated</b> trust.json explicitly authorizes with
/// <c>canSignRevocation=true</c>. A publisher leaf with a Code Signing EKU is not an authority for
/// either document, even when it chains to the root. The production file location/ACL is RG-4.
/// </summary>
public static class TrustMaterialLoader
{
    private static readonly JsonSerializerOptions AnchorJsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public static TrustMaterial Load(
        TrustMaterialFiles files,
        ITimeProvider time,
        long trustSequenceHighWater = 0,
        long revocationSequenceHighWater = 0)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(time);
        var diagnostics = new List<string>();

        var roots = ReadAnchors(files.RootAnchorsPath, diagnostics);
        var issuers = new List<X509Certificate2>();

        var trust = (TrustDocument?)null;
        var trustSignatureValid = false;
        if (!string.IsNullOrWhiteSpace(files.TrustJsonPath) && File.Exists(files.TrustJsonPath))
        {
            var trustBytes = File.ReadAllBytes(files.TrustJsonPath);
            var parsed = TrustDocumentReader.ReadTrust(trustBytes);
            diagnostics.AddRange(parsed.Errors);
            trust = parsed.Document;
            if (trust is not null)
            {
                foreach (var issuer in trust.Issuers)
                {
                    if (TrustDocumentReader.TryDecodeCertificate(issuer.CertificateBase64, out var der))
                    {
                        issuers.Add(X509CertificateLoader.LoadCertificate(der));
                    }
                }

                trustSignatureValid = VerifyDocumentSignature(
                    "trust.json",
                    trustBytes,
                    files.TrustSignaturePath,
                    roots,
                    intermediateCandidates: null,
                    signer => IsConfiguredRoot(signer, roots),
                    time,
                    diagnostics);
            }
        }
        else
        {
            diagnostics.Add("trust.json is missing");
        }

        var revocation = (RevocationDocument?)null;
        var revocationSignatureValid = false;
        if (!string.IsNullOrWhiteSpace(files.RevocationJsonPath) && File.Exists(files.RevocationJsonPath))
        {
            var revocationBytes = File.ReadAllBytes(files.RevocationJsonPath);
            var parsed = TrustDocumentReader.ReadRevocation(revocationBytes);
            diagnostics.AddRange(parsed.Errors);
            revocation = parsed.Document;
            if (revocation is not null)
            {
                // Only an authenticated trust document can authorize an issuing CA. When the
                // trust document is missing/invalid, only a root-signed revocation is accepted.
                IReadOnlyList<X509Certificate2> authorizedIssuers = trust is not null && trustSignatureValid
                    ? issuers
                    : Array.Empty<X509Certificate2>();

                revocationSignatureValid = VerifyDocumentSignature(
                    "revocation.json",
                    revocationBytes,
                    files.RevocationSignaturePath,
                    roots,
                    authorizedIssuers,
                    signer => IsConfiguredRoot(signer, roots)
                              || IsAuthorizedRevocationIssuer(signer, trust, trustSignatureValid, issuers, time),
                    time,
                    diagnostics);
            }
        }
        else
        {
            diagnostics.Add("revocation.json is missing");
        }

        return new TrustMaterial(
            roots,
            trust,
            revocation,
            trustSignatureValid,
            revocationSignatureValid,
            trustSequenceHighWater,
            revocationSequenceHighWater,
            issuers,
            diagnostics);
    }

    private static bool VerifyDocumentSignature(
        string documentName,
        byte[] payload,
        string? signaturePath,
        IReadOnlyList<X509Certificate2> roots,
        IReadOnlyList<X509Certificate2>? intermediateCandidates,
        Func<X509Certificate2, bool> roleAuthorized,
        ITimeProvider time,
        List<string> diagnostics)
    {
        if (roots.Count == 0)
        {
            diagnostics.Add($"{documentName} cannot be trusted: no root anchors are configured");
            return false;
        }

        if (!string.IsNullOrWhiteSpace(signaturePath) && File.Exists(signaturePath))
        {
            var verification = DetachedCms.VerifyDetached(
                payload,
                File.ReadAllBytes(signaturePath),
                roots,
                time.UtcNow,
                intermediateCandidates);
            diagnostics.AddRange(verification.Diagnostics);

            if (!verification.SignatureValid)
            {
                diagnostics.Add($"{documentName} CMS signature is not valid");
                return false;
            }

            if (verification.Signer is null)
            {
                diagnostics.Add($"{documentName} signer certificate is missing");
                return false;
            }

            if (!verification.ChainTrusted)
            {
                diagnostics.Add($"{documentName} signer does not chain to a configured anchor");
                return false;
            }

            if (!verification.SignerTimeValid)
            {
                diagnostics.Add($"{documentName} signer certificate is outside its validity window");
                return false;
            }

            if (!roleAuthorized(verification.Signer))
            {
                diagnostics.Add($"{documentName} signer is not authorized for this document role");
                return false;
            }

            return true;
        }

        diagnostics.Add($"{documentName} signature file is missing");
        return false;
    }

    private static bool IsConfiguredRoot(X509Certificate2 signer, IReadOnlyList<X509Certificate2> roots)
    {
        var signerSpki = SHA256.HashData(signer.PublicKey.ExportSubjectPublicKeyInfo());
        foreach (var root in roots)
        {
            var rootSpki = SHA256.HashData(root.PublicKey.ExportSubjectPublicKeyInfo());
            if (CryptographicOperations.FixedTimeEquals(signerSpki, rootSpki))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAuthorizedRevocationIssuer(
        X509Certificate2 signer,
        TrustDocument? trust,
        bool trustSignatureValid,
        IReadOnlyList<X509Certificate2> decodedIssuers,
        ITimeProvider time)
    {
        if (trust is null || !trustSignatureValid)
        {
            return false;
        }

        var now = time.UtcNow;
        for (var index = 0; index < trust.Issuers.Count && index < decodedIssuers.Count; index++)
        {
            var issuer = trust.Issuers[index];
            if (!issuer.CanSignRevocation)
            {
                continue;
            }

            var issuerCertificate = decodedIssuers[index];
            if (!CryptographicOperations.FixedTimeEquals(signer.RawData, issuerCertificate.RawData))
            {
                continue;
            }

            if (now < issuerCertificate.NotBefore || now > issuerCertificate.NotAfter)
            {
                continue;
            }

            if (issuer.NotBefore is not null && now < issuer.NotBefore.Value)
            {
                continue;
            }

            if (issuer.NotAfter is not null && now > issuer.NotAfter.Value)
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static List<X509Certificate2> ReadAnchors(string path, List<string> diagnostics)
    {
        var roots = new List<X509Certificate2>();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            diagnostics.Add("trust-anchors.json is missing");
            return roots;
        }

        AnchorFileDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<AnchorFileDto>(File.ReadAllBytes(path), AnchorJsonOptions);
        }
        catch (JsonException ex)
        {
            diagnostics.Add($"trust-anchors.json is not valid: {ex.Message}");
            return roots;
        }

        if (dto?.Roots is null || dto.Roots.Count == 0)
        {
            diagnostics.Add("trust-anchors.json has no root anchors");
            return roots;
        }

        if (dto.Roots.Count > 2)
        {
            diagnostics.Add("trust-anchors.json must not contain more than two root slots");
            return roots;
        }

        foreach (var root in dto.Roots)
        {
            if (!TrustDocumentReader.TryDecodeCertificate(root.Certificate, out var der))
            {
                diagnostics.Add("trust-anchors.json contains an undecodable certificate");
                continue;
            }

            var certificate = X509CertificateLoader.LoadCertificate(der);
            if (!TrustDocumentReader.IsCertificateAuthority(certificate))
            {
                diagnostics.Add("trust-anchors.json contains a certificate that is not a CA anchor");
                continue;
            }

            roots.Add(certificate);
        }

        return roots;
    }

    private sealed class AnchorFileDto
    {
        [JsonPropertyName("schemaVersion")]
        public int SchemaVersion { get; set; }

        [JsonPropertyName("roots")]
        public List<AnchorDto>? Roots { get; set; }
    }

    private sealed class AnchorDto
    {
        [JsonPropertyName("slot")]
        public string? Slot { get; set; }

        [JsonPropertyName("certificate")]
        public string? Certificate { get; set; }
    }
}
