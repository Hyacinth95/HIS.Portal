using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HIS.Portal.Packaging.Trust;

/// <summary>Publisher key state from trust.json (design section 6.2.2).</summary>
public enum TrustKeyState
{
    Active,
    Next,
    Retired,
}

/// <summary>
/// One intermediate/issuer certificate carried by trust.json. An issuer may sign revocation.json
/// only when <see cref="CanSignRevocation"/> is explicitly set in the authenticated trust document.
/// </summary>
public sealed record TrustIssuer(
    string KeyId,
    string SpkiSha256,
    string CertificateBase64,
    DateTimeOffset? NotBefore,
    DateTimeOffset? NotAfter,
    bool CanSignRevocation = false);

/// <summary>One publisher pin entry. The publisher id is a label, not an identity proof.</summary>
public sealed record TrustPublisher(
    string PublisherId,
    string KeyId,
    string SpkiSha256,
    TrustKeyState State,
    DateTimeOffset NotBefore,
    DateTimeOffset NotAfter,
    IReadOnlyList<string> AllowedPluginIdPrefixes);

/// <summary>Signed trust configuration (trust.json).</summary>
public sealed record TrustDocument(
    int SchemaVersion,
    long Sequence,
    DateTimeOffset GeneratedAt,
    DateTimeOffset NextUpdate,
    IReadOnlyList<TrustIssuer> Issuers,
    IReadOnlyList<TrustPublisher> Publishers);

/// <summary>Revocation entry kinds (design section 6.2.3).</summary>
public enum RevocationKind
{
    KeyId,
    Serial,
    PackageHash,
}

/// <summary>One revocation entry; the value is interpreted according to <see cref="Kind"/>.</summary>
public sealed record RevocationEntry(RevocationKind Kind, string Value, string Reason, DateTimeOffset RevokedAt);

/// <summary>Signed revocation table (revocation.json).</summary>
public sealed record RevocationDocument(
    int SchemaVersion,
    long Sequence,
    DateTimeOffset GeneratedAt,
    DateTimeOffset NextUpdate,
    IReadOnlyList<RevocationEntry> Entries);

/// <summary>Parse result for a trust/revocation document.</summary>
public sealed record TrustDocumentParseResult<T>(T? Document, IReadOnlyList<string> Errors)
{
    public bool Ok => Document is not null && Errors.Count == 0;
}

/// <summary>
/// Strict reader for trust.json and revocation.json. Unknown members, a wrong schemaVersion, a
/// missing sequence/nextUpdate and malformed pins are rejected, never defaulted.
/// </summary>
public static class TrustDocumentReader
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
    };

    public static TrustDocumentParseResult<TrustDocument> ReadTrust(ReadOnlySpan<byte> utf8)
    {
        var errors = new List<string>();
        TrustDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<TrustDto>(utf8, Options);
        }
        catch (JsonException ex)
        {
            return new TrustDocumentParseResult<TrustDocument>(null, [$"trust.json is not valid: {ex.Message}"]);
        }

        if (dto is null)
        {
            return new TrustDocumentParseResult<TrustDocument>(null, ["trust.json is empty"]);
        }

        if (dto.SchemaVersion != 1)
        {
            errors.Add("trust.json schemaVersion must be 1");
        }

        if (dto.Sequence <= 0)
        {
            errors.Add("trust.json sequence must be positive");
        }

        if (dto.GeneratedAt == default)
        {
            errors.Add("trust.json generatedAt is required");
        }

        if (dto.NextUpdate == default)
        {
            errors.Add("trust.json nextUpdate is required");
        }
        else if (dto.NextUpdate <= dto.GeneratedAt)
        {
            errors.Add("trust.json nextUpdate must be after generatedAt");
        }

        var issuers = new List<TrustIssuer>();
        if (dto.Issuers is not null)
        {
            foreach (var issuer in dto.Issuers)
            {
                if (!IsKeyId(issuer.KeyId))
                {
                    errors.Add("trust.json issuer keyId must be 'spki-sha256:<base64url>'");
                }

                if (!IsSpkiSha256(issuer.SpkiSha256))
                {
                    errors.Add("trust.json issuer spkiSha256 must be 64 hex characters");
                }

                if (IsKeyId(issuer.KeyId) && IsSpkiSha256(issuer.SpkiSha256)
                    && !KeyIdMatchesSpki(issuer.KeyId, issuer.SpkiSha256))
                {
                    // The keyId is the base64url form of the same SPKI SHA-256. A document that
                    // binds keyId(A) to spkiSha256(B) must not be consumed at all (R1-01).
                    errors.Add("trust.json issuer keyId and spkiSha256 are not derived from the same public key");
                }

                if (!TryDecodeCertificate(issuer.Certificate, out var issuerDer))
                {
                    errors.Add("trust.json issuer certificate is not a decodable base64 certificate");
                }
                else
                {
                    try
                    {
                        using var issuerCertificate = X509CertificateLoader.LoadCertificate(issuerDer);
                        var actualSpki = Convert.ToHexStringLower(
                            SHA256.HashData(issuerCertificate.PublicKey.ExportSubjectPublicKeyInfo()));
                        if (IsSpkiSha256(issuer.SpkiSha256)
                            && !string.Equals(actualSpki, issuer.SpkiSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            errors.Add("trust.json issuer spkiSha256 does not match the carried certificate");
                        }

                        if (!IsCertificateAuthority(issuerCertificate))
                        {
                            errors.Add("trust.json issuer certificate must be a CA certificate with KeyCertSign");
                        }
                    }
                    catch (CryptographicException)
                    {
                        errors.Add("trust.json issuer certificate cannot be loaded");
                    }
                }

                issuers.Add(new TrustIssuer(
                    issuer.KeyId ?? string.Empty,
                    issuer.SpkiSha256 ?? string.Empty,
                    issuer.Certificate ?? string.Empty,
                    issuer.NotBefore,
                    issuer.NotAfter,
                    issuer.CanSignRevocation));
            }
        }

        var publishers = new List<TrustPublisher>();
        if (dto.Publishers is null || dto.Publishers.Count == 0)
        {
            errors.Add("trust.json publishers must not be empty");
        }
        else
        {
            foreach (var publisher in dto.Publishers)
            {
                if (!IsKeyId(publisher.KeyId))
                {
                    errors.Add("trust.json publisher keyId must be 'spki-sha256:<base64url>'");
                }

                if (!IsSpkiSha256(publisher.SpkiSha256))
                {
                    errors.Add("trust.json publisher spkiSha256 must be 64 hex characters");
                }

                if (IsKeyId(publisher.KeyId) && IsSpkiSha256(publisher.SpkiSha256)
                    && !KeyIdMatchesSpki(publisher.KeyId, publisher.SpkiSha256))
                {
                    errors.Add("trust.json publisher keyId and spkiSha256 are not derived from the same public key");
                }

                if (!TryParseState(publisher.State, out var state))
                {
                    errors.Add($"trust.json publisher state '{publisher.State}' is not Active/Next/Retired");
                }

                if (publisher.NotBefore == default || publisher.NotAfter == default || publisher.NotAfter <= publisher.NotBefore)
                {
                    errors.Add("trust.json publisher notBefore/notAfter are required and ordered");
                }

                var prefixes = publisher.AllowedPluginIdPrefixes ?? new List<string>();
                if (prefixes.Count == 0)
                {
                    errors.Add("trust.json publisher allowedPluginIdPrefixes must not be empty");
                }

                publishers.Add(new TrustPublisher(
                    publisher.PublisherId ?? string.Empty,
                    publisher.KeyId ?? string.Empty,
                    publisher.SpkiSha256 ?? string.Empty,
                    state,
                    publisher.NotBefore,
                    publisher.NotAfter,
                    Array.AsReadOnly(prefixes.ToArray())));
            }
        }

        if (errors.Count > 0)
        {
            return new TrustDocumentParseResult<TrustDocument>(null, errors);
        }

        return new TrustDocumentParseResult<TrustDocument>(
            new TrustDocument(dto.SchemaVersion, dto.Sequence, dto.GeneratedAt, dto.NextUpdate, issuers, publishers),
            Array.Empty<string>());
    }

    public static TrustDocumentParseResult<RevocationDocument> ReadRevocation(ReadOnlySpan<byte> utf8)
    {
        var errors = new List<string>();
        RevocationDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<RevocationDto>(utf8, Options);
        }
        catch (JsonException ex)
        {
            return new TrustDocumentParseResult<RevocationDocument>(null, [$"revocation.json is not valid: {ex.Message}"]);
        }

        if (dto is null)
        {
            return new TrustDocumentParseResult<RevocationDocument>(null, ["revocation.json is empty"]);
        }

        if (dto.SchemaVersion != 1)
        {
            errors.Add("revocation.json schemaVersion must be 1");
        }

        if (dto.Sequence <= 0)
        {
            errors.Add("revocation.json sequence must be positive");
        }

        if (dto.GeneratedAt == default)
        {
            errors.Add("revocation.json generatedAt is required");
        }

        if (dto.NextUpdate == default)
        {
            errors.Add("revocation.json nextUpdate is required");
        }
        else if (dto.NextUpdate <= dto.GeneratedAt)
        {
            errors.Add("revocation.json nextUpdate must be after generatedAt");
        }

        var entries = new List<RevocationEntry>();
        foreach (var entry in dto.Entries ?? new List<RevocationEntryDto>())
        {
            if (!TryParseKind(entry.Kind, out var kind))
            {
                errors.Add($"revocation.json entry kind '{entry.Kind}' is not keyId/serial/packageHash");
                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.Value))
            {
                errors.Add("revocation.json entry value is required");
                continue;
            }

            entries.Add(new RevocationEntry(kind, entry.Value, entry.Reason ?? string.Empty, entry.RevokedAt));
        }

        if (errors.Count > 0)
        {
            return new TrustDocumentParseResult<RevocationDocument>(null, errors);
        }

        return new TrustDocumentParseResult<RevocationDocument>(
            new RevocationDocument(dto.SchemaVersion, dto.Sequence, dto.GeneratedAt, dto.NextUpdate, entries),
            Array.Empty<string>());
    }

    public static bool IsKeyId(string? value)
    {
        const string prefix = "spki-sha256:";
        if (value is null || !value.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var encoded = value[prefix.Length..];
        if (encoded.Length is < 42 or > 44)
        {
            return false;
        }

        foreach (var c in encoded)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsSpkiSha256(string? value) =>
        value is not null && value.Length == 64 && value.All(char.IsAsciiHexDigit);

    /// <summary>Decodes the base64url SHA-256 carried after the <c>spki-sha256:</c> prefix.</summary>
    public static bool TryDecodeKeyIdHash(string? keyId, out byte[] hash)
    {
        hash = Array.Empty<byte>();
        const string prefix = "spki-sha256:";
        if (keyId is null || !keyId.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            hash = Base64Url.DecodeFromChars(keyId.AsSpan(prefix.Length));
            return hash.Length == SHA256.HashSizeInBytes;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Verifies that <paramref name="keyId"/> and <paramref name="spkiSha256"/> are two encodings of
    /// the same SPKI SHA-256. Format-valid but inconsistent pairs are rejected (R1-01).
    /// </summary>
    public static bool KeyIdMatchesSpki(string? keyId, string? spkiSha256)
    {
        if (!IsSpkiSha256(spkiSha256) || !TryDecodeKeyIdHash(keyId, out var keyIdHash))
        {
            return false;
        }

        var spkiHash = Convert.FromHexString(spkiSha256!);
        return CryptographicOperations.FixedTimeEquals(keyIdHash, spkiHash);
    }

    /// <summary>
    /// A trust issuer must be able to sign certificates: BasicConstraints CA=true and, when a key
    /// usage extension is present, KeyCertSign. A publisher leaf can never be an issuer role.
    /// </summary>
    public static bool IsCertificateAuthority(X509Certificate2 certificate)
    {
        var basicConstraints = certificate.Extensions
            .OfType<X509BasicConstraintsExtension>()
            .FirstOrDefault();
        if (basicConstraints is null || !basicConstraints.CertificateAuthority)
        {
            return false;
        }

        var keyUsage = certificate.Extensions
            .OfType<X509KeyUsageExtension>()
            .FirstOrDefault();
        return keyUsage is null || keyUsage.KeyUsages.HasFlag(X509KeyUsageFlags.KeyCertSign);
    }

    /// <summary>Accepts raw base64 or the <c>base64:</c> prefix used in design examples.</summary>
    public static bool TryDecodeCertificate(string? value, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var text = value.StartsWith("base64:", StringComparison.Ordinal) ? value["base64:".Length..] : value;
        try
        {
            bytes = Convert.FromBase64String(text);
            return bytes.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static bool TryParseState(string? value, out TrustKeyState state)
    {
        switch (value)
        {
            case "Active":
                state = TrustKeyState.Active;
                return true;
            case "Next":
                state = TrustKeyState.Next;
                return true;
            case "Retired":
                state = TrustKeyState.Retired;
                return true;
            default:
                state = default;
                return false;
        }
    }

    public static bool TryParseKind(string? value, out RevocationKind kind)
    {
        switch (value)
        {
            case "keyId":
                kind = RevocationKind.KeyId;
                return true;
            case "serial":
                kind = RevocationKind.Serial;
                return true;
            case "packageHash":
                kind = RevocationKind.PackageHash;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    private sealed class TrustDto
    {
        [JsonPropertyName("schemaVersion")]
        public int SchemaVersion { get; set; }

        [JsonPropertyName("sequence")]
        public long Sequence { get; set; }

        [JsonPropertyName("generatedAt")]
        public DateTimeOffset GeneratedAt { get; set; }

        [JsonPropertyName("nextUpdate")]
        public DateTimeOffset NextUpdate { get; set; }

        [JsonPropertyName("issuers")]
        public List<IssuerDto>? Issuers { get; set; }

        [JsonPropertyName("publishers")]
        public List<PublisherDto>? Publishers { get; set; }
    }

    private sealed class IssuerDto
    {
        [JsonPropertyName("keyId")]
        public string? KeyId { get; set; }

        [JsonPropertyName("spkiSha256")]
        public string? SpkiSha256 { get; set; }

        [JsonPropertyName("certificate")]
        public string? Certificate { get; set; }

        [JsonPropertyName("notBefore")]
        public DateTimeOffset? NotBefore { get; set; }

        [JsonPropertyName("notAfter")]
        public DateTimeOffset? NotAfter { get; set; }

        [JsonPropertyName("canSignRevocation")]
        public bool CanSignRevocation { get; set; }
    }

    private sealed class PublisherDto
    {
        [JsonPropertyName("publisherId")]
        public string? PublisherId { get; set; }

        [JsonPropertyName("keyId")]
        public string? KeyId { get; set; }

        [JsonPropertyName("spkiSha256")]
        public string? SpkiSha256 { get; set; }

        [JsonPropertyName("state")]
        public string? State { get; set; }

        [JsonPropertyName("notBefore")]
        public DateTimeOffset NotBefore { get; set; }

        [JsonPropertyName("notAfter")]
        public DateTimeOffset NotAfter { get; set; }

        [JsonPropertyName("allowedPluginIdPrefixes")]
        public List<string>? AllowedPluginIdPrefixes { get; set; }
    }

    private sealed class RevocationDto
    {
        [JsonPropertyName("schemaVersion")]
        public int SchemaVersion { get; set; }

        [JsonPropertyName("sequence")]
        public long Sequence { get; set; }

        [JsonPropertyName("generatedAt")]
        public DateTimeOffset GeneratedAt { get; set; }

        [JsonPropertyName("nextUpdate")]
        public DateTimeOffset NextUpdate { get; set; }

        [JsonPropertyName("entries")]
        public List<RevocationEntryDto>? Entries { get; set; }
    }

    private sealed class RevocationEntryDto
    {
        [JsonPropertyName("kind")]
        public string? Kind { get; set; }

        [JsonPropertyName("value")]
        public string? Value { get; set; }

        [JsonPropertyName("reason")]
        public string? Reason { get; set; }

        [JsonPropertyName("revokedAt")]
        public DateTimeOffset RevokedAt { get; set; }
    }
}
