using System.Text.Json;
using System.Text.Json.Serialization;
using HIS.Portal.Packaging;
using HIS.Portal.Packaging.Trust;
using HIS.Portal.SDK.Manifest;

namespace HIS.Portal.PackageTool;

/// <summary>
/// Entry point for the S1 package tooling. Exit codes: 0 = success/accepted, 1 = verification
/// rejected or a vector differed from its expectation, 2 = usage error, 3 = unexpected failure.
/// The tool never publishes, never installs a trust anchor and never contacts a package feed.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 2;
        }

        try
        {
            return args[0] switch
            {
                "gen-pki" => GeneratePki(args),
                "pack" => Pack(args),
                "sign" => await SignAsync(args).ConfigureAwait(false),
                "sign-worker" => await SignWorkerAsync(args).ConfigureAwait(false),
                "verify" => await VerifyAsync(args).ConfigureAwait(false),
                "import" => await ImportAsync(args).ConfigureAwait(false),
                "make-vectors" => await MakeVectorsAsync(args).ConfigureAwait(false),
                "vectors" => await RunVectorsAsync(args).ConfigureAwait(false),
                "--help" or "-h" or "help" => PrintUsage(),
                _ => Unknown(args[0]),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ERROR {ex.GetType().Name}: {ex.Message}");
            Console.Error.WriteLine(ex.StackTrace);
            return 3;
        }
    }

    private static int PrintUsage()
    {
        Console.WriteLine(
            """
            HIS.Portal.PackageTool (S1 engineering tool, not for client release)

              gen-pki      --out <dir>                          generate the temporary test PKI and signed trust material
              pack         --manifest <file> --payload <file> --out <file> [--entry <package path>] [--id <id>] [--version <v>]
              sign         --in <nupkg> --out <nupkg> --pfx <file> --password <p> [--issuer-cer <file>]
              verify       --package <nupkg> --pki <dir> [--time <iso>] [--allow <ids>] [--current <version>]
                           [--purpose new|retained] [--trust-seq <n>] [--revocation-seq <n>] [--json <file>]
              import       --package <nupkg> --pki <dir> --store <dir> [--txn <id>] [--time <iso>]
              make-vectors --out <dir>                          generate the vector packages and vectors.json
              vectors      --out <dir> [--json <file>]          generate and verify every vector; exit 1 on mismatch
            """);
        return 2;
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"unknown command '{command}'");
        PrintUsage();
        return 2;
    }

    private static int GeneratePki(string[] args)
    {
        var output = Require(args, "--out");
        var pki = TestPki.Create(output);
        var metadata = new
        {
            pkiDirectory = pki.Directory,
            root = new { subject = pki.Root.Subject, thumbprint = pki.Root.Thumbprint, spkiSha256 = TestPki.SpkiHex(pki.Root) },
            publishers = new[]
            {
                new { name = "allowed", keyId = TestPki.SpkiKeyId(pki.Allowed), serial = Convert.ToHexString(pki.Allowed.SerialNumberBytes.Span), notAfter = pki.Allowed.NotAfter.ToUniversalTime() },
                new { name = "other", keyId = TestPki.SpkiKeyId(pki.Other), serial = Convert.ToHexString(pki.Other.SerialNumberBytes.Span), notAfter = pki.Other.NotAfter.ToUniversalTime() },
                new { name = "revoked", keyId = TestPki.SpkiKeyId(pki.Revoked), serial = Convert.ToHexString(pki.Revoked.SerialNumberBytes.Span), notAfter = pki.Revoked.NotAfter.ToUniversalTime() },
                new { name = "shortlived", keyId = TestPki.SpkiKeyId(pki.ShortLived), serial = Convert.ToHexString(pki.ShortLived.SerialNumberBytes.Span), notAfter = pki.ShortLived.NotAfter.ToUniversalTime() },
                new { name = "retired", keyId = TestPki.SpkiKeyId(pki.Retired), serial = Convert.ToHexString(pki.Retired.SerialNumberBytes.Span), notAfter = pki.Retired.NotAfter.ToUniversalTime() },
                new { name = "rogue", keyId = TestPki.SpkiKeyId(pki.Rogue), serial = Convert.ToHexString(pki.Rogue.SerialNumberBytes.Span), notAfter = pki.Rogue.NotAfter.ToUniversalTime() },
            },
            trust = new { sequence = pki.TrustSequence, nextUpdate = pki.Now.AddDays(180) },
            revocation = new { sequence = pki.RevocationSequence, nextUpdate = pki.Now.AddDays(7) },
            note = "temporary test material; not written to any OS trust store",
        };

        var json = JsonSerializer.Serialize(metadata, JsonOptions);
        File.WriteAllText(Path.Combine(output, "pki.json"), json);
        Console.WriteLine(json);
        return 0;
    }

    private static int Pack(string[] args)
    {
        var manifestPath = Require(args, "--manifest");
        var payloadPath = Require(args, "--payload");
        var output = Require(args, "--out");
        var entry = Get(args, "--entry") ?? PackageFactory.DefaultAssemblyEntry;
        var id = Get(args, "--id") ?? PackageFactory.DefaultPluginId;
        var version = Get(args, "--version") ?? "1.0.0";

        var manifestText = File.ReadAllText(manifestPath);
        var validation = ManifestValidator.Validate(manifestText);
        if (!validation.IsValid)
        {
            Console.Error.WriteLine($"MANIFEST_INVALID {validation.Describe()}");
            return 1;
        }

        var work = Path.Combine(Path.GetTempPath(), "his-portal-s1-pack-" + Guid.NewGuid().ToString("N"));
        try
        {
            var package = PackageFactory.CreatePackage(work, manifestText, File.ReadAllBytes(payloadPath), entry, id, version);
            File.WriteAllBytes(output, package);
            Console.WriteLine($"PACKED {output} size={package.Length} sha256={PackageFactory.Sha256File(output)}");
            return 0;
        }
        finally
        {
            TryDeleteDirectory(work);
        }
    }

    private static async Task<int> SignAsync(string[] args)
    {
        var input = Require(args, "--in");
        var output = Require(args, "--out");
        var pfx = Require(args, "--pfx");
        var password = Require(args, "--password");
        var issuerCer = Get(args, "--issuer-cer");

        var collection = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12CollectionFromFile(
            pfx,
            password,
            System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.Exportable
            | System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.EphemeralKeySet,
            null);
        var certificate = collection.Cast<System.Security.Cryptography.X509Certificates.X509Certificate2>()
            .First(cert => cert.HasPrivateKey);
        var issuer = issuerCer is null
            ? null
            : System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(issuerCer);

        var work = Path.Combine(Path.GetTempPath(), "his-portal-s1-sign-" + Guid.NewGuid().ToString("N"));
        try
        {
            var signed = await PackageFactory.SignAsync(File.ReadAllBytes(input), work, certificate, issuer).ConfigureAwait(false);
            File.WriteAllBytes(output, signed);
            Console.WriteLine($"SIGNED {output} size={signed.Length} sha256={PackageFactory.Sha256File(output)}");
            return 0;
        }
        finally
        {
            TryDeleteDirectory(work);
        }
    }

    private static async Task<int> SignWorkerAsync(string[] args)
    {
        var input = Require(args, "--in");
        var output = Require(args, "--out");
        var pfx = Require(args, "--pfx");
        var password = Require(args, "--password");
        var issuerCer = Get(args, "--issuer-cer");

        var certificate = LoadSigningCertificate(pfx, password);
        var issuer = issuerCer is null
            ? null
            : System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(issuerCer);
        var extraCertificates = GetAll(args, "--extra-cert")
            .Select(path => System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(path))
            .ToArray();

        await PackageFactory.SignFileDirectAsync(input, output, certificate, issuer, default, extraCertificates).ConfigureAwait(false);
        if (!File.Exists(output))
        {
            Console.Error.WriteLine("SIGN_WORKER_NO_OUTPUT");
            return 1;
        }

        Console.WriteLine($"SIGN_WORKER_OK {output}");
        return 0;
    }

    private static System.Security.Cryptography.X509Certificates.X509Certificate2 LoadSigningCertificate(string pfx, string password)
    {
        var collection = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12CollectionFromFile(
            pfx,
            password,
            System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.Exportable
            | System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.EphemeralKeySet,
            null);
        return collection.Cast<System.Security.Cryptography.X509Certificates.X509Certificate2>()
            .First(cert => cert.HasPrivateKey);
    }

    private static async Task<int> VerifyAsync(string[] args)
    {
        var package = Require(args, "--package");
        var pkiDirectory = Require(args, "--pki");
        var time = Get(args, "--time") is { } timeText
            ? DateTimeOffset.Parse(timeText, System.Globalization.CultureInfo.InvariantCulture)
            : DateTimeOffset.UtcNow;
        var allow = Get(args, "--allow")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var current = Get(args, "--current");
        var purpose = (Get(args, "--purpose") ?? "new").Equals("retained", StringComparison.OrdinalIgnoreCase)
            ? PackageVerificationPurpose.RetainedReverification
            : PackageVerificationPurpose.NewActivation;
        var trustHighWater = long.TryParse(Get(args, "--trust-seq"), out var trustSequence) ? trustSequence : 0;
        var revocationHighWater = long.TryParse(Get(args, "--revocation-seq"), out var revocationSequence) ? revocationSequence : 0;

        var material = LoadPkiMaterial(pkiDirectory, time, trustHighWater, revocationHighWater);
        var policy = allow is null
            ? null
            : new AllowListInstallPolicy("cli-policy", allow);
        var verifier = new PackageVerifier(
            material,
            new FixedTimeProvider(time),
            new InMemoryClockHighWater(),
            policy);

        var result = await verifier.VerifyAsync(new PackageVerificationRequest(package, current, purpose)).ConfigureAwait(false);
        var json = JsonSerializer.Serialize(result, JsonOptions);
        var jsonPath = Get(args, "--json");
        if (jsonPath is not null)
        {
            File.WriteAllText(jsonPath, json);
        }

        Console.WriteLine(json);
        return result.Accepted ? 0 : 1;
    }

    private static async Task<int> ImportAsync(string[] args)
    {
        var package = Require(args, "--package");
        var pkiDirectory = Require(args, "--pki");
        var store = Require(args, "--store");
        var transaction = Get(args, "--txn") ?? "cli-" + Guid.NewGuid().ToString("N")[..12];
        var time = Get(args, "--time") is { } timeText
            ? DateTimeOffset.Parse(timeText, System.Globalization.CultureInfo.InvariantCulture)
            : DateTimeOffset.UtcNow;
        var allow = Get(args, "--allow")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var material = LoadPkiMaterial(pkiDirectory, time, 0, 0);
        var verifier = new PackageVerifier(
            material,
            new FixedTimeProvider(time),
            new InMemoryClockHighWater(),
            allow is null ? null : new AllowListInstallPolicy("cli-policy", allow));

        var outcome = await verifier.VerifyForImportAsync(PackageVerificationRequest.For(package)).ConfigureAwait(false);
        if (!outcome.Result.Accepted || outcome.Package is null)
        {
            Console.WriteLine(JsonSerializer.Serialize(outcome.Result, JsonOptions));
            return 1;
        }

        var importer = new PackageImporter();
        var import = await importer.ImportAsync(outcome.Package, store, transaction).ConfigureAwait(false);
        Console.WriteLine(JsonSerializer.Serialize(new { verification = outcome.Result, import }, JsonOptions));
        return import.Imported ? 0 : 1;
    }

    private static async Task<int> MakeVectorsAsync(string[] args)
    {
        var output = Require(args, "--out");
        var suite = await VectorSuite.BuildAsync(output).ConfigureAwait(false);
        var manifestPath = Path.Combine(output, "vectors.json");
        suite.WriteManifest(manifestPath);
        Console.WriteLine($"VECTORS {suite.Cases.Count} packages={suite.PackagesDirectory} manifest={manifestPath}");
        return 0;
    }

    private static async Task<int> RunVectorsAsync(string[] args)
    {
        var output = Require(args, "--out");
        var jsonPath = Get(args, "--json") ?? Path.Combine(output, "vectors-results.json");
        var suite = await VectorSuite.BuildAsync(output).ConfigureAwait(false);
        suite.WriteManifest(Path.Combine(output, "vectors.json"));
        var results = await suite.RunAsync().ConfigureAwait(false);

        var pass = results.Count(result => result.Pass);
        var fail = results.Count - pass;
        var report = new
        {
            suite = "HIS.Portal S1 signature vectors",
            generatedAt = DateTimeOffset.UtcNow,
            packagesDirectory = suite.PackagesDirectory,
            pki = new
            {
                rootThumbprint = suite.Pki.Root.Thumbprint,
                rootSpkiSha256 = TestPki.SpkiHex(suite.Pki.Root),
                allowedKeyId = TestPki.SpkiKeyId(suite.Pki.Allowed),
                revokedSerial = Convert.ToHexString(suite.Pki.Revoked.SerialNumberBytes.Span),
            },
            summary = new { total = results.Count, pass, fail },
            results,
            limitations = new[]
            {
                "Temporary test PKI; no OS trust store write and no production PKI.",
                "Expiry/staleness/rollback vectors use an injected clock.",
                "No RFC3161 timestamp; offline grace policy is S6 work.",
                "Engineering evidence for S1, not FG-4/RG-4 approval.",
            },
        };

        File.WriteAllText(jsonPath, JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        }));

        foreach (var result in results)
        {
            Console.WriteLine(
                $"VECTOR {result.Id,-28} expected={result.ExpectedDecision,-6} decision={result.Decision,-6} reason={result.ReasonCode ?? "-",-24} {(result.Pass ? "PASS" : "FAIL")}");
        }

        Console.WriteLine($"SUMMARY total={results.Count} pass={pass} fail={fail} json={jsonPath}");
        return fail == 0 ? 0 : 1;
    }

    private static TrustMaterial LoadPkiMaterial(string pkiDirectory, DateTimeOffset time, long trustHighWater, long revocationHighWater) =>
        TrustMaterialLoader.Load(
            new TrustMaterialFiles(
                Path.Combine(pkiDirectory, "trust-anchors.json"),
                Path.Combine(pkiDirectory, "trust.json"),
                Path.Combine(pkiDirectory, "trust.cms"),
                Path.Combine(pkiDirectory, "revocation.json"),
                Path.Combine(pkiDirectory, "revocation.cms")),
            new FixedTimeProvider(time),
            trustHighWater,
            revocationHighWater);

    private static string Require(string[] args, string name) =>
        Get(args, name) ?? throw new ArgumentException($"missing required option {name}");

    private static string? Get(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static IReadOnlyList<string> GetAll(string[] args, string name)
    {
        var values = new List<string>();
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index] == name && index + 1 < args.Length)
            {
                values.Add(args[index + 1]);
            }
        }

        return values;
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // Lab cleanup only.
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
