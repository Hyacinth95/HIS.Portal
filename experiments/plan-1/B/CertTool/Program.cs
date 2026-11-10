using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Plan1.B.CertTool;

/// <summary>
/// Generates an in-memory test PKI and writes only PFX/CER/JSON files to the D: lab.
/// It never opens or writes an OS certificate store, never installs a trust anchor,
/// and never contacts a CA, OCSP responder, CRL endpoint, or timestamp authority.
/// </summary>
internal static class Program
{
    private const string CodeSigningEku = "1.3.6.1.5.5.7.3.3";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static int Main(string[] args)
    {
        var outDir = args.Length > 0 ? args[0] : @"D:\HIS.Portal-Plan1-Lab\certs";
        var password = args.Length > 1 ? args[1] : "Plan1Test!234";
        Directory.CreateDirectory(outDir);

        var now = DateTimeOffset.UtcNow;
        var notBefore = now.AddDays(-1);

        using var rootKey = RSA.Create(3072);
        var rootReq = new CertificateRequest(
            "CN=PLAN1 Test Root CA, O=PLAN1 Lab, C=CN",
            rootKey,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        rootReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootReq.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        rootReq.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(rootReq.PublicKey, false));
        using var root = rootReq.CreateSelfSigned(notBefore, now.AddYears(5));

        var certs = new List<CertInfo>();

        var allowedSerial = RandomNumberGenerator.GetBytes(16);
        var allowed = CreateLeaf(
            "CN=PLAN1 Allowed Publisher, O=PLAN1 Lab, C=CN",
            notBefore,
            now.AddMonths(12),
            allowedSerial,
            root,
            out var allowedKey);
        certs.Add(ExportLeaf("allowed", allowed, root, allowedKey, outDir, password));

        var otherSerial = RandomNumberGenerator.GetBytes(16);
        var other = CreateLeaf(
            "CN=PLAN1 Other Publisher, O=PLAN1 Lab, C=CN",
            notBefore,
            now.AddMonths(12),
            otherSerial,
            root,
            out var otherKey);
        certs.Add(ExportLeaf("other", other, root, otherKey, outDir, password));

        var revokedSerial = RandomNumberGenerator.GetBytes(16);
        var revoked = CreateLeaf(
            "CN=PLAN1 Revoked Publisher, O=PLAN1 Lab, C=CN",
            notBefore,
            now.AddMonths(12),
            revokedSerial,
            root,
            out var revokedKey);
        certs.Add(ExportLeaf("revoked", revoked, root, revokedKey, outDir, password));

        var shortSerial = RandomNumberGenerator.GetBytes(16);
        var shortLived = CreateLeaf(
            "CN=PLAN1 Short-Lived Publisher, O=PLAN1 Lab, C=CN",
            notBefore,
            now.AddMinutes(60),
            shortSerial,
            root,
            out var shortKey);
        certs.Add(ExportLeaf("shortlived", shortLived, root, shortKey, outDir, password));

        // A publisher that chains only to its own self-signed root. Used to prove
        // that a valid CMS signature does not imply an allowed trust anchor.
        using var rogueKey = RSA.Create(3072);
        var rogueReq = new CertificateRequest(
            "CN=PLAN1 Rogue Publisher, O=PLAN1 Lab, C=CN",
            rogueKey,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        rogueReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        rogueReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        rogueReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid(CodeSigningEku) }, false));
        rogueReq.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(rogueReq.PublicKey, false));
        var rogueSerial = RandomNumberGenerator.GetBytes(16);
        using var rogue = rogueReq.CreateSelfSigned(notBefore, now.AddMonths(12));
        certs.Add(ExportLeaf("rogue", rogue, rogue, rogueKey, outDir, password));

        ExportCertificate(root, Path.Combine(outDir, "root.cer"));
        File.WriteAllBytes(
            Path.Combine(outDir, "root.pfx"),
            new X509Certificate2Collection { root }.Export(X509ContentType.Pfx, password));

        // A signed revocation policy. The verifier checks this detached CMS with the
        // pinned root public key before trusting any serial-number decision.
        var revocation = new RevocationDocument
        {
            Version = 1,
            IssuerSha256 = Convert.ToHexString(SHA256.HashData(root.RawData)),
            GeneratedAt = now,
            NextUpdate = now.AddDays(7),
            Revoked =
            [
                new RevokedCertificate
                {
                    SerialNumber = Convert.ToHexString(revoked.SerialNumberBytes.Span),
                    Reason = "keyCompromise",
                    RevokedAt = now.AddHours(-1)
                }
            ]
        };
        var revocationJson = JsonSerializer.SerializeToUtf8Bytes(revocation, JsonOptions);
        File.WriteAllBytes(Path.Combine(outDir, "revocation.json"), revocationJson);

        var detached = new SignedCms(new ContentInfo(revocationJson), detached: true);
        var cmsSigner = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, root)
        {
            IncludeOption = X509IncludeOption.EndCertOnly
        };
        detached.ComputeSignature(cmsSigner);
        File.WriteAllBytes(Path.Combine(outDir, "revocation.json.p7s"), detached.Encode());

        var metadata = new CertificateMetadata
        {
            GeneratedAt = now,
            Password = password,
            TrustRoot = new CertInfo
            {
                Name = "root",
                Subject = root.Subject,
                SerialNumber = Convert.ToHexString(root.SerialNumberBytes.Span),
                ThumbprintSha1 = root.Thumbprint,
                ThumbprintSha256 = Convert.ToHexString(SHA256.HashData(root.RawData)),
                SpkiSha256 = SpkiPin(root),
                NotBefore = root.NotBefore.ToUniversalTime(),
                NotAfter = root.NotAfter.ToUniversalTime(),
                Pfx = Path.Combine(outDir, "root.pfx"),
                Cer = Path.Combine(outDir, "root.cer")
            },
            Publishers = certs,
            RevocationPolicy = new RevocationPolicyInfo
            {
                Json = Path.Combine(outDir, "revocation.json"),
                DetachedSignature = Path.Combine(outDir, "revocation.json.p7s"),
                NextUpdate = revocation.NextUpdate,
                RevokedSerial = Convert.ToHexString(revoked.SerialNumberBytes.Span)
            }
        };
        File.WriteAllBytes(
            Path.Combine(outDir, "certs.json"),
            JsonSerializer.SerializeToUtf8Bytes(metadata, JsonOptions));

        foreach (var c in certs)
        {
            Console.WriteLine($"CERT {c.Name,-12} serial={c.SerialNumber} notAfter={c.NotAfter:O} pin={c.SpkiSha256[..16]}...");
        }

        Console.WriteLine($"ROOT {root.Thumbprint} serial={Convert.ToHexString(root.SerialNumberBytes.Span)}");
        Console.WriteLine($"REVOCATION nextUpdate={revocation.NextUpdate:O} revoked={Convert.ToHexString(revokedSerial)}");
        Console.WriteLine($"OUT {outDir}");
        return 0;
    }

    private static X509Certificate2 CreateLeaf(
        string subject,
        DateTimeOffset notBefore,
        DateTimeOffset notAfter,
        byte[] serial,
        X509Certificate2 issuer,
        out RSA key)
    {
        key = RSA.Create(3072);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid(CodeSigningEku) }, false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(
            issuer, true, false));

        var certificate = request.Create(issuer, notBefore, notAfter, serial);
        return RSACertificateExtensions.CopyWithPrivateKey(certificate, key);
    }

    private static CertInfo ExportLeaf(
        string name,
        X509Certificate2 leaf,
        X509Certificate2 issuer,
        RSA key,
        string outDir,
        string password)
    {
        var pfxPath = Path.Combine(outDir, $"{name}.pfx");
        var cerPath = Path.Combine(outDir, $"{name}.cer");

        // Include the issuer so the signing client can build the structure chain even
        // though the root is deliberately not in the OS trust store.
        var collection = new X509Certificate2Collection { leaf };
        if (!ReferenceEquals(leaf, issuer))
        {
            collection.Add(issuer);
        }

        File.WriteAllBytes(pfxPath, collection.Export(X509ContentType.Pfx, password));
        ExportCertificate(leaf, cerPath);

        // Reload with the same API the signer will use and verify the chain survived.
        var reloaded = X509CertificateLoader.LoadPkcs12Collection(
            File.ReadAllBytes(pfxPath), password, X509KeyStorageFlags.Exportable, null);
        var leafReloaded = reloaded.Cast<X509Certificate2>().First(c => c.Subject == leaf.Subject);
        if (!leafReloaded.HasPrivateKey)
        {
            throw new InvalidOperationException($"PFX for {name} lost the private key");
        }

        return new CertInfo
        {
            Name = name,
            Subject = leaf.Subject,
            SerialNumber = Convert.ToHexString(leaf.SerialNumberBytes.Span),
            ThumbprintSha1 = leaf.Thumbprint,
            ThumbprintSha256 = Convert.ToHexString(SHA256.HashData(leaf.RawData)),
            SpkiSha256 = SpkiPin(leaf),
            NotBefore = leaf.NotBefore.ToUniversalTime(),
            NotAfter = leaf.NotAfter.ToUniversalTime(),
            Pfx = pfxPath,
            Cer = cerPath,
            ChainCertificateCount = reloaded.Count
        };
    }

    private static void ExportCertificate(X509Certificate2 certificate, string path) =>
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Cert));

    private static string SpkiPin(X509Certificate2 certificate) =>
        Convert.ToBase64String(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));

    internal sealed class CertificateMetadata
    {
        public DateTimeOffset GeneratedAt { get; set; }
        public string Password { get; set; } = "";
        public CertInfo TrustRoot { get; set; } = new();
        public List<CertInfo> Publishers { get; set; } = [];
        public RevocationPolicyInfo RevocationPolicy { get; set; } = new();
    }

    internal sealed class CertInfo
    {
        public string Name { get; set; } = "";
        public string Subject { get; set; } = "";
        public string SerialNumber { get; set; } = "";
        public string ThumbprintSha1 { get; set; } = "";
        public string ThumbprintSha256 { get; set; } = "";
        public string SpkiSha256 { get; set; } = "";
        public DateTimeOffset NotBefore { get; set; }
        public DateTimeOffset NotAfter { get; set; }
        public string Pfx { get; set; } = "";
        public string Cer { get; set; } = "";
        public int ChainCertificateCount { get; set; }
    }

    internal sealed class RevocationPolicyInfo
    {
        public string Json { get; set; } = "";
        public string DetachedSignature { get; set; } = "";
        public DateTimeOffset NextUpdate { get; set; }
        public string RevokedSerial { get; set; } = "";
    }

    internal sealed class RevocationDocument
    {
        public int Version { get; set; }
        public string IssuerSha256 { get; set; } = "";
        public DateTimeOffset GeneratedAt { get; set; }
        public DateTimeOffset NextUpdate { get; set; }
        public List<RevokedCertificate> Revoked { get; set; } = [];
    }

    internal sealed class RevokedCertificate
    {
        public string SerialNumber { get; set; } = "";
        public string Reason { get; set; } = "";
        public DateTimeOffset RevokedAt { get; set; }
    }
}
