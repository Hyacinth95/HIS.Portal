using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HIS.Portal.Packaging.Trust;

namespace HIS.Portal.PackageTool;

/// <summary>
/// Writes trust.json / revocation.json in the exact document shape the verifier reads
/// (design section 6.2.2 / 6.2.3). Serialization is explicit so enum names stay stable.
/// </summary>
public static class TrustJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] Serialize(TrustDocument document)
    {
        var dto = new
        {
            schemaVersion = document.SchemaVersion,
            sequence = document.Sequence,
            generatedAt = document.GeneratedAt,
            nextUpdate = document.NextUpdate,
            issuers = document.Issuers.Select(issuer => new
            {
                keyId = issuer.KeyId,
                spkiSha256 = issuer.SpkiSha256,
                certificate = issuer.CertificateBase64,
                notBefore = issuer.NotBefore,
                notAfter = issuer.NotAfter,
                canSignRevocation = issuer.CanSignRevocation,
            }).ToArray(),
            publishers = document.Publishers.Select(publisher => new
            {
                publisherId = publisher.PublisherId,
                keyId = publisher.KeyId,
                spkiSha256 = publisher.SpkiSha256,
                state = publisher.State.ToString(),
                notBefore = publisher.NotBefore,
                notAfter = publisher.NotAfter,
                allowedPluginIdPrefixes = publisher.AllowedPluginIdPrefixes,
            }).ToArray(),
        };

        return JsonSerializer.SerializeToUtf8Bytes(dto, Options);
    }

    public static byte[] Serialize(RevocationDocument document)
    {
        var dto = new
        {
            schemaVersion = document.SchemaVersion,
            sequence = document.Sequence,
            generatedAt = document.GeneratedAt,
            nextUpdate = document.NextUpdate,
            entries = document.Entries.Select(entry => new
            {
                kind = entry.Kind switch
                {
                    RevocationKind.KeyId => "keyId",
                    RevocationKind.Serial => "serial",
                    RevocationKind.PackageHash => "packageHash",
                    _ => "unknown",
                },
                value = entry.Value,
                reason = entry.Reason,
                revokedAt = entry.RevokedAt,
            }).ToArray(),
        };

        return JsonSerializer.SerializeToUtf8Bytes(dto, Options);
    }

    public static string Utf8(byte[] bytes) => Encoding.UTF8.GetString(bytes);
}
