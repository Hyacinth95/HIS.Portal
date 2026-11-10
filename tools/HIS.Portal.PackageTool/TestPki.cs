using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HIS.Portal.Packaging;
using HIS.Portal.Packaging.Trust;

namespace HIS.Portal.PackageTool;

/// <summary>
/// In-process test PKI for S1. Certificates and private keys are generated into a temporary lab
/// directory only: nothing is written to an OS certificate store, no CA/OCSP/CRL/TSA is contacted
/// and no production trust material is claimed.
/// </summary>
public sealed class TestPki
{
    private const string CodeSigningEkuOid = "1.3.6.1.5.5.7.3.3";

    private TestPki(string directory, DateTimeOffset now)
    {
        Directory = directory;
        Now = now;
    }

    public string Directory { get; }

    public DateTimeOffset Now { get; }

    public X509Certificate2 Root { get; private set; } = null!;

    public X509Certificate2 Allowed { get; private set; } = null!;

    public X509Certificate2 Other { get; private set; } = null!;

    public X509Certificate2 Revoked { get; private set; } = null!;

    public X509Certificate2 ShortLived { get; private set; } = null!;

    public X509Certificate2 Retired { get; private set; } = null!;

    public X509Certificate2 Rogue { get; private set; } = null!;

    /// <summary>CA issued by the root and explicitly authorized for revocation in trust.json.</summary>
    public X509Certificate2 IssuingCa { get; private set; } = null!;

    /// <summary>CA issued by the root but not authorized to sign any document.</summary>
    public X509Certificate2 UnauthorizedIssuingCa { get; private set; } = null!;

    /// <summary>CA issued by the root whose validity window ended before <see cref="Now"/>.</summary>
    public X509Certificate2 ExpiredIntermediate { get; private set; } = null!;

    /// <summary>Self-signed CA that is not anchored; a foreign intermediate.</summary>
    public X509Certificate2 ForeignCa { get; private set; } = null!;

    /// <summary>Code-signing publisher issued by <see cref="IssuingCa"/> (chain needs the issuer).</summary>
    public X509Certificate2 IntermediateLeaf { get; private set; } = null!;

    /// <summary>Code-signing publisher under <see cref="ExpiredIntermediate"/>.</summary>
    public X509Certificate2 ExpiredIntermediateLeaf { get; private set; } = null!;

    /// <summary>Publisher certificate without any EKU extension (not valid for code signing here).</summary>
    public X509Certificate2 NoEkuLeaf { get; private set; } = null!;

    public long TrustSequence { get; private set; } = 12;

    public long RevocationSequence { get; private set; } = 34;

    public string RootCerPath => Path.Combine(Directory, "root.cer");

    public string RootPfxPath => Path.Combine(Directory, "root.pfx");

    public string AnchorsPath => Path.Combine(Directory, "trust-anchors.json");

    public string TrustJsonPath => Path.Combine(Directory, "trust.json");

    public string TrustSignaturePath => Path.Combine(Directory, "trust.cms");

    public string RevocationJsonPath => Path.Combine(Directory, "revocation.json");

    public string RevocationSignaturePath => Path.Combine(Directory, "revocation.cms");

    public static TestPki Create(string directory, DateTimeOffset? now = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        System.IO.Directory.CreateDirectory(directory);
        var pki = new TestPki(directory, (now ?? DateTimeOffset.UtcNow).ToUniversalTime());
        pki.Build();
        return pki;
    }

    /// <summary>Loads the default, signed trust material for a verification clock.</summary>
    public TrustMaterial LoadTrust(ITimeProvider time, long trustHighWater = 0, long revocationHighWater = 0) =>
        TrustMaterialLoader.Load(
            new TrustMaterialFiles(AnchorsPath, TrustJsonPath, TrustSignaturePath, RevocationJsonPath, RevocationSignaturePath),
            time,
            trustHighWater,
            revocationHighWater);

    public TrustDocument DefaultTrust(
        DateTimeOffset? generatedAt = null,
        DateTimeOffset? nextUpdate = null,
        IEnumerable<TrustPublisher>? publishers = null,
        long? sequence = null,
        IEnumerable<TrustIssuer>? issuers = null) =>
        new(
            1,
            sequence ?? TrustSequence,
            generatedAt ?? Now,
            nextUpdate ?? Now.AddDays(180),
            issuers?.ToArray() ?? Array.Empty<TrustIssuer>(),
            publishers?.ToArray() ??
            [
                Publisher("his.test.allowed", Allowed, TrustKeyState.Active),
                Publisher("his.test.shortlived", ShortLived, TrustKeyState.Active),
                Publisher("his.test.revoked", Revoked, TrustKeyState.Active),
                Publisher("his.test.retired", Retired, TrustKeyState.Retired),
            ]);

    public RevocationDocument DefaultRevocation(
        DateTimeOffset? generatedAt = null,
        DateTimeOffset? nextUpdate = null,
        IEnumerable<RevocationEntry>? entries = null,
        long? sequence = null) =>
        new(
            1,
            sequence ?? RevocationSequence,
            generatedAt ?? Now,
            nextUpdate ?? Now.AddDays(7),
            entries?.ToArray() ??
            [
                new RevocationEntry(
                    RevocationKind.Serial,
                    Convert.ToHexString(Revoked.SerialNumberBytes.Span),
                    "keyCompromise",
                    Now.AddHours(-1)),
            ]);

    /// <summary>Writes trust.json and its detached CMS over the exact JSON bytes.</summary>
    public void WriteTrust(TrustDocument document)
    {
        WriteTrustSignedBy(document, Root);
    }

    /// <summary>Writes revocation.json and its detached CMS over the exact JSON bytes.</summary>
    public void WriteRevocation(RevocationDocument document)
    {
        WriteRevocationSignedBy(document, Root);
    }

    public void WriteTrustSignedBy(TrustDocument document, X509Certificate2 signer)
    {
        var bytes = TrustJson.Serialize(document);
        File.WriteAllBytes(TrustJsonPath, bytes);
        File.WriteAllBytes(TrustSignaturePath, DetachedCms.SignDetached(bytes, signer));
    }

    public void WriteRevocationSignedBy(RevocationDocument document, X509Certificate2 signer)
    {
        var bytes = TrustJson.Serialize(document);
        File.WriteAllBytes(RevocationJsonPath, bytes);
        File.WriteAllBytes(RevocationSignaturePath, DetachedCms.SignDetached(bytes, signer));
    }

    public void WriteTrustSignatureWith(X509Certificate2 signer)
    {
        var bytes = File.ReadAllBytes(TrustJsonPath);
        File.WriteAllBytes(TrustSignaturePath, DetachedCms.SignDetached(bytes, signer));
    }

    public void WriteRevocationSignatureWith(X509Certificate2 signer)
    {
        var bytes = File.ReadAllBytes(RevocationJsonPath);
        File.WriteAllBytes(RevocationSignaturePath, DetachedCms.SignDetached(bytes, signer));
    }

    public TrustPublisher Publisher(string publisherId, X509Certificate2 certificate, TrustKeyState state) =>
        new(
            publisherId,
            SpkiKeyId(certificate),
            SpkiHex(certificate),
            state,
            certificate.NotBefore.ToUniversalTime(),
            certificate.NotAfter.ToUniversalTime(),
            ["sample."]);

    private void Build()
    {
        Root = CreateRoot(Now.AddDays(-1), Now.AddYears(5));
        Allowed = CreateLeaf("CN=S1 Allowed Publisher", Now.AddDays(-1), Now.AddDays(365), [0x10, 0x01], out _);
        Other = CreateLeaf("CN=S1 Other Publisher", Now.AddDays(-1), Now.AddDays(365), [0x10, 0x02], out _);
        Revoked = CreateLeaf("CN=S1 Revoked Publisher", Now.AddDays(-1), Now.AddDays(365), [0x10, 0x03], out _);
        ShortLived = CreateLeaf("CN=S1 Short-Lived Publisher", Now.AddDays(-1), Now.AddDays(1), [0x10, 0x04], out _);
        Retired = CreateLeaf("CN=S1 Retired Publisher", Now.AddDays(-1), Now.AddDays(365), [0x10, 0x05], out _);
        Rogue = CreateRogue("CN=S1 Rogue Publisher", Now.AddDays(-1), Now.AddDays(365));

        IssuingCa = CreateIntermediate("CN=S1 Authorized Issuing CA", Now.AddDays(-1), Now.AddDays(730), [0x20, 0x01]);
        UnauthorizedIssuingCa = CreateIntermediate("CN=S1 Unauthorized Issuing CA", Now.AddDays(-1), Now.AddDays(730), [0x20, 0x02]);
        ExpiredIntermediate = CreateIntermediate("CN=S1 Expired Intermediate CA", Now.AddDays(-1), Now.AddHours(-1), [0x20, 0x03]);
        ForeignCa = CreateRogueCa("CN=S1 Foreign Intermediate CA", Now.AddDays(-1), Now.AddDays(730));
        IntermediateLeaf = CreateLeafUnder(IssuingCa, "CN=S1 Intermediate Publisher", Now.AddDays(-1), Now.AddDays(365), [0x30, 0x01]);
        ExpiredIntermediateLeaf = CreateLeafUnder(ExpiredIntermediate, "CN=S1 Expired-Chain Publisher", Now.AddDays(-1), Now.AddHours(-1), [0x30, 0x02]);
        NoEkuLeaf = CreateLeafWithoutEku("CN=S1 No-EKU Publisher", Now.AddDays(-1), Now.AddDays(365), [0x30, 0x03]);

        File.WriteAllBytes(RootCerPath, Root.Export(X509ContentType.Cert));
        File.WriteAllBytes(RootPfxPath, new X509Certificate2Collection { Root }.Export(X509ContentType.Pfx, Password)!);
        ExportPfx("allowed", Allowed, Root);
        ExportPfx("other", Other, Root);
        ExportPfx("revoked", Revoked, Root);
        ExportPfx("shortlived", ShortLived, Root);
        ExportPfx("retired", Retired, Root);
        ExportPfx("rogue", Rogue, null);
        ExportPfx("issuingca", IssuingCa, Root);
        ExportPfx("unauthorizedca", UnauthorizedIssuingCa, Root);
        ExportPfx("expiredintermediate", ExpiredIntermediate, Root);
        ExportPfx("foreignca", ForeignCa, null);
        ExportPfx("intermediateleaf", IntermediateLeaf, IssuingCa);
        ExportPfx("expiredintermediateleaf", ExpiredIntermediateLeaf, ExpiredIntermediate);
        WriteAnchors();
        WriteTrust(DefaultTrust());
        WriteRevocation(DefaultRevocation());
    }

    public const string Password = "S1Test!234";

    private void ExportPfx(string name, X509Certificate2 leaf, X509Certificate2? issuer)
    {
        var collection = new X509Certificate2Collection { leaf };
        if (issuer is not null && !ReferenceEquals(leaf, issuer))
        {
            collection.Add(issuer);
        }

        File.WriteAllBytes(Path.Combine(Directory, name + ".pfx"), collection.Export(X509ContentType.Pfx, Password)!);
        File.WriteAllBytes(Path.Combine(Directory, name + ".cer"), leaf.Export(X509ContentType.Cert));
    }

    private void WriteAnchors()
    {
        var certificate = "base64:" + Convert.ToBase64String(Root.Export(X509ContentType.Cert));
        var json = $$"""
        {
          "schemaVersion": 1,
          "roots": [
            { "slot": "current", "certificate": "{{certificate}}" }
          ]
        }
        """;
        File.WriteAllText(AnchorsPath, json);
    }

    private X509Certificate2 CreateRoot(DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        var key = RSA.Create(3072);
        var request = new CertificateRequest(
            "CN=S1 Test Root CA, O=S1 Isolation Lab",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature,
            true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(notBefore, notAfter);
    }

    private X509Certificate2 CreateLeaf(
        string subject,
        DateTimeOffset notBefore,
        DateTimeOffset notAfter,
        byte[] serial,
        out RSA key)
    {
        key = RSA.Create(3072);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid(CodeSigningEkuOid) },
            false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(Root, true, false));

        var certificate = request.Create(Root, notBefore, notAfter, serial);
        return certificate.CopyWithPrivateKey(key);
    }

    private X509Certificate2 CreateRogue(string subject, DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        var key = RSA.Create(3072);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid(CodeSigningEkuOid) },
            false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(notBefore, notAfter);
    }

    private X509Certificate2 CreateIntermediate(
        string subject,
        DateTimeOffset notBefore,
        DateTimeOffset notAfter,
        byte[] serial)
    {
        var key = RSA.Create(3072);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
            true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(Root, true, false));

        var certificate = request.Create(Root, notBefore, notAfter, serial);
        return certificate.CopyWithPrivateKey(key);
    }

    private static X509Certificate2 CreateRogueCa(string subject, DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        var key = RSA.Create(3072);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign,
            true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(notBefore, notAfter);
    }

    private static X509Certificate2 CreateLeafUnder(
        X509Certificate2 issuer,
        string subject,
        DateTimeOffset notBefore,
        DateTimeOffset notAfter,
        byte[] serial)
    {
        var key = RSA.Create(3072);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid(CodeSigningEkuOid) },
            false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(issuer, true, false));

        var certificate = request.Create(issuer, notBefore, notAfter, serial);
        return certificate.CopyWithPrivateKey(key);
    }

    private X509Certificate2 CreateLeafWithoutEku(
        string subject,
        DateTimeOffset notBefore,
        DateTimeOffset notAfter,
        byte[] serial)
    {
        var key = RSA.Create(3072);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(Root, true, false));

        var certificate = request.Create(Root, notBefore, notAfter, serial);
        return certificate.CopyWithPrivateKey(key);
    }

    /// <summary>Builds the trust.json issuer record for a CA certificate.</summary>
    public static TrustIssuer IssuerRecord(X509Certificate2 certificate, bool canSignRevocation = false) =>
        new(
            SpkiKeyId(certificate),
            SpkiHex(certificate),
            "base64:" + Convert.ToBase64String(certificate.Export(X509ContentType.Cert)),
            certificate.NotBefore.ToUniversalTime(),
            certificate.NotAfter.ToUniversalTime(),
            canSignRevocation);

    /// <summary>
    /// A publisher certificate issued by the trusted root but carrying the Server Authentication
    /// EKU instead of Code Signing. It cannot sign a NuGet author signature, so it is used to test
    /// the chain's purpose (EKU) check directly.
    /// </summary>
    public X509Certificate2 CreatePublisherWithServerAuthEku(string subject, byte[] serial)
    {
        var key = RSA.Create(3072);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") },
            false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(Root, true, false));

        var certificate = request.Create(Root, Now.AddDays(-1), Now.AddDays(365), serial);
        return certificate.CopyWithPrivateKey(key);
    }

    public static string SpkiHex(X509Certificate2 certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));

    public static string SpkiKeyId(X509Certificate2 certificate) =>
        SignerIdentity.BuildKeyId(certificate.PublicKey.ExportSubjectPublicKeyInfo());
}
