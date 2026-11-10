using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NuGet.Common;
using NuGet.Packaging;
using NuGet.Packaging.Signing;
using NuGetHashAlgorithmName = NuGet.Common.HashAlgorithmName;

namespace Plan1.B.Verify;

/// <summary>
/// Independent PLAN-1-B verification. It uses the official NuGet verifier for the
/// author-signature/integrity semantics, then adds the pieces the built-in verifier
/// intentionally delegates to machine trust: a custom test root, publisher SPKI pinning,
/// an explicitly signed test revocation policy, and an injectable verification clock.
/// It never reads or writes an OS trust store and never contacts a network service.
/// </summary>
internal static class Program
{
    private const string CodeSigningEkuOid = "1.3.6.1.5.5.7.3.3";

    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length >= 3 && args[0] == "--corrupt-signature")
            {
                CorruptSignature(args[1], args[2]);
                return 0;
            }

            if (args.Length >= 3 && args[0] == "--tamper-content")
            {
                TamperContent(args[1], args[2]);
                return 0;
            }

            var certsDir = GetArg(args, "--certs") ?? @"D:\HIS.Portal-Plan1-Lab\certs";
            var vectorsDir = GetArg(args, "--vectors") ?? @"D:\HIS.Portal-Plan1-Lab\artifacts\vectors";
            var output = GetArg(args, "--out") ?? Path.Combine(
                AppContext.BaseDirectory, "..", "..", "..", "..", "..", "results", "B.json");

            var metadata = JsonSerializer.Deserialize<CertificateMetadata>(
                File.ReadAllBytes(Path.Combine(certsDir, "certs.json")),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidOperationException("certs.json missing");

            var root = X509CertificateLoader.LoadCertificateFromFile(
                Path.Combine(certsDir, "root.cer"));
            var allowedPins = new HashSet<string>(StringComparer.Ordinal)
            {
                metadata.Publishers.Single(p => p.Name == "allowed").SpkiSha256,
                metadata.Publishers.Single(p => p.Name == "revoked").SpkiSha256,
                metadata.Publishers.Single(p => p.Name == "shortlived").SpkiSha256
            };

            var revocation = LoadRevocationPolicy(
                Path.Combine(certsDir, "revocation.json"),
                Path.Combine(certsDir, "revocation.json.p7s"),
                root);

            var now = DateTimeOffset.UtcNow;
            var shortLived = metadata.Publishers.Single(p => p.Name == "shortlived");
            var vectors = new List<Vector>
            {
                new("valid", "allowed.nupkg", now, "allowed publisher, trusted test chain, fresh signed revocation policy"),
                new("unsigned", "unsigned.nupkg", now, "no .signature.p7s"),
                new("bad-signature", "bad-signature.nupkg", now, "CMS signature bytes corrupted after signing"),
                new("content-tampered", "content-tampered.nupkg", now, "package content changed after signing"),
                new("other-publisher", "other-publisher.nupkg", now, "valid signature from a publisher not in the pin allow-list"),
                new("revoked", "revoked.nupkg", now, "signer serial listed as revoked by the signed test policy"),
                new("offline-expired", "offline-expired.nupkg", shortLived.NotAfter.AddMinutes(1), "verification clock moved past the signer certificate NotAfter"),
                new("revocation-stale", "revocation-stale.nupkg", revocation.Document.NextUpdate.AddDays(1), "verification clock moved past the revocation policy NextUpdate"),
                new("untrusted-rogue-root", "rogue-root.nupkg", now, "valid CMS from a self-signed publisher outside the pinned test root")
            };

            var checks = new List<object>();
            var pass = 0;
            var fail = 0;

            foreach (var vector in vectors)
            {
                var path = Path.Combine(vectorsDir, vector.File);
                if (!File.Exists(path))
                {
                    checks.Add(new
                    {
                        id = vector.Id,
                        status = "BLOCKED",
                        reason = "missing vector package",
                        package = path
                    });
                    fail++;
                    continue;
                }

                var result = await EvaluateAsync(vector, path, root, allowedPins, revocation);
                var decision = result.Reasons.Count == 0 ? "ACCEPT" : "REJECT";
                var expected = vector.Id is "valid" ? "ACCEPT" : "REJECT";
                var status = decision == expected ? "PASS" : "FAIL";
                if (status == "PASS")
                {
                    pass++;
                }
                else
                {
                    fail++;
                }

                checks.Add(new
                {
                    id = vector.Id,
                    status,
                    description = vector.Description,
                    expectedDecision = expected,
                    decision,
                    reasons = result.Reasons,
                    package = path,
                    packageSha256 = Sha256File(path),
                    officialNuGet = result.Official,
                    cms = result.Cms,
                    chain = result.Chain,
                    publisher = result.Publisher,
                    revocation = result.Revocation,
                    verificationTime = vector.VerificationTime,
                    notes = result.Notes
                });

                Console.WriteLine($"VECTOR {vector.Id,-22} expected={expected,-6} decision={decision,-6} status={status} reasons=[{string.Join(",", result.Reasons)}]");
            }

            var summary = new
            {
                workstream = "B",
                generatedAt = DateTimeOffset.UtcNow,
                environment = new
                {
                    os = Environment.OSVersion.VersionString,
                    dotnet = Environment.Version.ToString(),
                    nugetPackaging = typeof(PackageArchiveReader).Assembly.GetName().Version?.ToString(),
                    networkUsedForVerification = false,
                    osTrustStoreWritten = false
                },
                signerPolicy = new
                {
                    testRootThumbprint = root.Thumbprint,
                    testRootSha256 = Convert.ToHexString(SHA256.HashData(root.RawData)),
                    pinnedPublisherSpkiSha256 = allowedPins,
                    revocationPolicy = new
                    {
                        signatureValid = revocation.SignatureValid,
                        issuerMatchesRoot = revocation.IssuerMatchesRoot,
                        nextUpdate = revocation.Document.NextUpdate,
                        revokedSerials = revocation.Document.Revoked.Select(r => r.SerialNumber).ToArray()
                    },
                    allowUntrustedOfficialVerifier = true,
                    note = "AllowUntrusted only disables machine-root trust in the official verifier; it is not a trust decision. The custom chain + pin + signed revocation policy is the decision."
                },
                summary = new { pass, fail, blocked = 0, total = vectors.Count },
                checks,
                limitations = new[]
                {
                    "Verification clock is injected for the expiry and stale-revocation vectors; real wall-clock time was not advanced.",
                    "No RFC3161 timestamp was used; offline expiry of a timestamped signature was not tested.",
                    "The test root is supplied only in-process as a CustomRootTrust anchor; nothing was written to the OS trust store.",
                    "process-level capability restrictions are not claimed for package signatures; this is cryptographic policy verification only."
                }
            };

            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            var json = JsonSerializer.Serialize(summary, new JsonSerializerOptions
            {
                WriteIndented = true,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            });
            File.WriteAllText(output, json);
            Console.WriteLine($"RESULT pass={pass} fail={fail} out={output}");
            return fail == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FATAL {ex}");
            return 2;
        }
    }

    private static async Task<VectorResult> EvaluateAsync(
        Vector vector,
        string packagePath,
        X509Certificate2 root,
        HashSet<string> allowedPins,
        RevocationState revocation)
    {
        var reasons = new List<string>();
        var notes = new List<string>();

        using var reader = new PackageArchiveReader(File.OpenRead(packagePath));
        var signed = await reader.IsSignedAsync(CancellationToken.None);
        PrimarySignature? signature = null;
        X509Certificate2? signer = null;
        var cmsValid = false;
        var integrityValid = false;
        var integrityError = (string?)null;

        if (signed)
        {
            try
            {
                signature = await reader.GetPrimarySignatureAsync(CancellationToken.None);
                signature.SignedCms.CheckSignature(verifySignatureOnly: true);
                cmsValid = true;
                signer = signature.SignerInfo.Certificate;
            }
            catch (Exception ex)
            {
                notes.Add($"signature-load: {ex.GetType().Name}: {ex.Message}");
            }

            if (signature is not null)
            {
                try
                {
                    await reader.ValidateIntegrityAsync(signature.SignatureContent, CancellationToken.None);
                    integrityValid = true;
                }
                catch (Exception ex)
                {
                    integrityError = $"{ex.GetType().Name}: {ex.Message}";
                }
            }
        }

        using var verifyReader = new PackageArchiveReader(File.OpenRead(packagePath));
        var official = await VerifyOfficialAsync(verifyReader);

        var trusted = false;
        var chainBuildSucceeded = false;
        var chainStatuses = Array.Empty<string>();
        var chainError = (string?)null;
        var timeValid = false;
        if (signer is not null)
        {
            timeValid = vector.VerificationTime >= signer.NotBefore &&
                        vector.VerificationTime <= signer.NotAfter;
            try
            {
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(root);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                chain.ChainPolicy.VerificationTime = vector.VerificationTime.UtcDateTime;
                chain.ChainPolicy.ApplicationPolicy.Add(new Oid(CodeSigningEkuOid));
                var built = chain.Build(signer);
                chainBuildSucceeded = built;
                chainStatuses = chain.ChainStatus
                    .Select(s => $"{s.Status}:{s.StatusInformation.Trim()}")
                    .ToArray();
                // NotTimeValid is evaluated separately against the injected clock. A chain
                // that terminates at the pinned custom root is still a trusted chain even
                // when the leaf is outside its validity window.
                var blocking = chain.ChainStatus
                    .Any(s => s.Status is not (X509ChainStatusFlags.NoError or X509ChainStatusFlags.NotTimeValid));
                trusted = !blocking;
            }
            catch (Exception ex)
            {
                chainError = $"{ex.GetType().Name}: {ex.Message}";
            }
        }

        var pin = signer is null ? null : SpkiPin(signer);
        var pinned = pin is not null && allowedPins.Contains(pin);

        var revocationStatus = "NotChecked";
        var revocationReason = (string?)null;
        var policySignatureValid = revocation.SignatureValid;
        if (signer is not null)
        {
            if (!revocation.SignatureValid || !revocation.IssuerMatchesRoot)
            {
                revocationStatus = "PolicyInvalid";
                revocationReason = "detached revocation policy signature/issuer invalid";
            }
            else
            {
                var serial = NormalizeSerial(Convert.ToHexString(signer.SerialNumberBytes.Span));
                var entry = revocation.Document.Revoked.FirstOrDefault(r =>
                    string.Equals(NormalizeSerial(r.SerialNumber), serial, StringComparison.OrdinalIgnoreCase));
                if (entry is not null)
                {
                    revocationStatus = "Revoked";
                    revocationReason = entry.Reason;
                }
                else if (vector.VerificationTime > revocation.Document.NextUpdate)
                {
                    revocationStatus = "Stale";
                    revocationReason = $"verification time {vector.VerificationTime:O} > nextUpdate {revocation.Document.NextUpdate:O}";
                }
                else
                {
                    revocationStatus = "Good";
                }
            }
        }

        if (!signed)
        {
            reasons.Add("UNSIGNED");
        }
        else
        {
            if (!cmsValid)
            {
                reasons.Add("SIGNATURE_INVALID");
            }

            if (!integrityValid)
            {
                reasons.Add("INTEGRITY_INVALID");
            }

            if (!trusted)
            {
                reasons.Add("UNTRUSTED_ROOT");
            }

            if (!timeValid)
            {
                reasons.Add("CERTIFICATE_TIME_INVALID");
            }

            if (!pinned)
            {
                reasons.Add("PUBLISHER_NOT_ALLOWED");
            }

            if (revocationStatus == "Revoked")
            {
                reasons.Add("REVOKED");
            }
            else if (revocationStatus == "Stale")
            {
                reasons.Add("REVOCATION_STALE");
            }
            else if (revocationStatus == "PolicyInvalid")
            {
                reasons.Add("REVOCATION_POLICY_INVALID");
            }

            if (!official.IsValid && reasons.Count == 0)
            {
                reasons.Add("OFFICIAL_NUGET_INVALID");
            }
        }

        return new VectorResult
        {
            Reasons = reasons,
            Notes = notes,
            Official = new
            {
                isSigned = official.IsSigned,
                isValid = official.IsValid,
                results = official.Results.Select(r => new
                {
                    trust = r.Trust.ToString(),
                    type = r.GetType().Name,
                    issues = r.Issues.Select(i => new { code = i.Code.ToString(), message = i.Message }).ToArray()
                }).ToArray()
            },
            Cms = new
            {
                valid = cmsValid,
                signatureType = signature?.Type.ToString(),
                signerSubject = signer?.Subject,
                signerThumbprint = signer?.Thumbprint,
                hashAlgorithm = signature?.SignatureContent.HashAlgorithm.ToString()
            },
            Chain = new
            {
                trusted,
                buildSucceeded = chainBuildSucceeded,
                customRootThumbprint = root.Thumbprint,
                verificationTime = vector.VerificationTime,
                certificateTimeValid = timeValid,
                statuses = chainStatuses,
                error = chainError
            },
            Publisher = new
            {
                spkiSha256 = pin,
                pinned,
                allowListCount = allowedPins.Count
            },
            Revocation = new
            {
                status = revocationStatus,
                reason = revocationReason,
                policySignatureValid,
                issuerMatchesRoot = revocation.IssuerMatchesRoot,
                nextUpdate = revocation.Document.NextUpdate
            },
            Integrity = new { valid = integrityValid, error = integrityError }
        };
    }

    private static async Task<VerifySignaturesResult> VerifyOfficialAsync(PackageArchiveReader reader)
    {
        var providers = new ISignatureVerificationProvider[]
        {
            new IntegrityVerificationProvider(),
            new SignatureTrustAndValidityVerificationProvider()
        };
        var verifier = new PackageSignatureVerifier(providers);
        var settings = new SignedPackageVerifierSettings(
            allowUnsigned: false,
            allowIllegal: false,
            allowUntrusted: true,
            allowIgnoreTimestamp: true,
            allowMultipleTimestamps: true,
            allowNoTimestamp: true,
            allowUnknownRevocation: true,
            reportUnknownRevocation: false,
            verificationTarget: VerificationTarget.Author,
            signaturePlacement: SignaturePlacement.PrimarySignature,
            repositoryCountersignatureVerificationBehavior: SignatureVerificationBehavior.Never,
            revocationMode: RevocationMode.Offline);

        return await verifier.VerifySignaturesAsync(reader, settings, CancellationToken.None);
    }

    private static RevocationState LoadRevocationPolicy(string jsonPath, string signaturePath, X509Certificate2 root)
    {
        var json = File.ReadAllBytes(jsonPath);
        var document = JsonSerializer.Deserialize<RevocationDocument>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? throw new InvalidOperationException("revocation.json unreadable");

        var cms = new SignedCms(new ContentInfo(json), detached: true);
        cms.Decode(File.ReadAllBytes(signaturePath));
        cms.CheckSignature(verifySignatureOnly: true);
        var signer = cms.SignerInfos[0].Certificate;
        var signatureValid = signer is not null;
        var issuerMatches = signer is not null &&
                            string.Equals(signer.Thumbprint, root.Thumbprint, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(document.IssuerSha256, Convert.ToHexString(SHA256.HashData(root.RawData)), StringComparison.OrdinalIgnoreCase);

        return new RevocationState(document, signatureValid, issuerMatches);
    }

    private static void CorruptSignature(string source, string destination)
    {
        File.Copy(source, destination, overwrite: true);
        using var zip = ZipFile.Open(destination, ZipArchiveMode.Update);
        var entry = zip.GetEntry(".signature.p7s") ?? throw new InvalidOperationException("no signature entry");
        byte[] bytes;
        using (var input = entry.Open())
        using (var buffer = new MemoryStream())
        {
            input.CopyTo(buffer);
            bytes = buffer.ToArray();
        }

        bytes[bytes.Length / 2] ^= 0xFF;
        entry.Delete();
        var replacement = zip.CreateEntry(".signature.p7s", CompressionLevel.NoCompression);
        using var output = replacement.Open();
        output.Write(bytes);
        Console.WriteLine($"CORRUPTED_SIGNATURE bytes={bytes.Length}");
    }

    private static void TamperContent(string source, string destination)
    {
        File.Copy(source, destination, overwrite: true);
        using var zip = ZipFile.Open(destination, ZipArchiveMode.Update);
        var entry = zip.Entries.First(e => e.FullName.StartsWith("lib/", StringComparison.OrdinalIgnoreCase) &&
                                           e.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
        byte[] bytes;
        using (var input = entry.Open())
        using (var buffer = new MemoryStream())
        {
            input.CopyTo(buffer);
            bytes = buffer.ToArray();
        }

        bytes[bytes.Length / 2] ^= 0xFF;
        entry.Delete();
        var replacement = zip.CreateEntry(entry.FullName, CompressionLevel.NoCompression);
        using var output = replacement.Open();
        output.Write(bytes);
        Console.WriteLine($"TAMPERED_CONTENT entry={entry.FullName} bytes={bytes.Length}");
    }

    private static string? GetArg(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static string NormalizeSerial(string serial) =>
        serial.TrimStart('0').ToUpperInvariant();

    private static string SpkiPin(X509Certificate2 certificate) =>
        Convert.ToBase64String(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));

    private static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private sealed record Vector(string Id, string File, DateTimeOffset VerificationTime, string Description);

    private sealed class VectorResult
    {
        public List<string> Reasons { get; init; } = [];
        public List<string> Notes { get; init; } = [];
        public object Official { get; init; } = new();
        public object Cms { get; init; } = new();
        public object Chain { get; init; } = new();
        public object Publisher { get; init; } = new();
        public object Revocation { get; init; } = new();
        public object Integrity { get; init; } = new();
    }

    private sealed record RevocationState(
        RevocationDocument Document,
        bool SignatureValid,
        bool IssuerMatchesRoot);

    private sealed class CertificateMetadata
    {
        public CertInfo TrustRoot { get; set; } = new();
        public List<CertInfo> Publishers { get; set; } = [];
        public RevocationPolicyInfo RevocationPolicy { get; set; } = new();
    }

    private sealed class CertInfo
    {
        public string Name { get; set; } = "";
        public string SerialNumber { get; set; } = "";
        public string SpkiSha256 { get; set; } = "";
        public DateTimeOffset NotBefore { get; set; }
        public DateTimeOffset NotAfter { get; set; }
    }

    private sealed class RevocationPolicyInfo
    {
        public DateTimeOffset NextUpdate { get; set; }
        public string RevokedSerial { get; set; } = "";
    }

    private sealed class RevocationDocument
    {
        public int Version { get; set; }
        public string IssuerSha256 { get; set; } = "";
        public DateTimeOffset GeneratedAt { get; set; }
        public DateTimeOffset NextUpdate { get; set; }
        public List<RevokedCertificate> Revoked { get; set; } = [];
    }

    private sealed class RevokedCertificate
    {
        public string SerialNumber { get; set; } = "";
        public string Reason { get; set; } = "";
        public DateTimeOffset RevokedAt { get; set; }
    }
}
