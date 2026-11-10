using System.Security.Cryptography.X509Certificates;
using NuGet.Common;
using NuGet.Packaging.Signing;

namespace Plan1.B.Signer;

/// <summary>
/// Signs a neutral .nupkg with a test certificate through the official NuGet.Packaging
/// author-signature path. The test root is supplied as an additional certificate and
/// AllowUntrustedRoot is enabled, so no OS trust store is read or written. The resulting
/// package is a genuine NuGet author-signed package, not a hand-made CMS blob.
/// </summary>
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("usage: Plan1.B.Signer <input.nupkg> <output.nupkg> <pfx> <password> [--self-signed]");
            return 2;
        }

        var input = args[0];
        var output = args[1];
        var pfx = args[2];
        var password = args[3];
        var selfSigned = args.Contains("--self-signed", StringComparer.OrdinalIgnoreCase);

        if (File.Exists(output))
        {
            File.Delete(output);
        }

        X509Certificate2 certificate;
        X509Certificate2Collection? pfxChain = null;
        try
        {
            pfxChain = X509CertificateLoader.LoadPkcs12CollectionFromFile(
                pfx, password, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet, null);
            certificate = pfxChain.Cast<X509Certificate2>()
                .First(c => c.HasPrivateKey);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"CERT_LOAD_FAILED {ex.GetType().Name}: {ex.Message}");
            return 3;
        }

        Console.WriteLine($"CERT {certificate.Subject} thumbprint={certificate.Thumbprint} " +
                          $"chainCount={pfxChain.Count} hasKey={certificate.HasPrivateKey}");

        using var request = new AuthorSignPackageRequest(certificate, NuGet.Common.HashAlgorithmName.SHA256)
        {
            AllowUntrustedRoot = true
        };

        var added = 0;
        if (!selfSigned)
        {
            foreach (var extra in pfxChain)
            {
                if (extra.Thumbprint == certificate.Thumbprint)
                {
                    continue;
                }

                request.AdditionalCertificates.Add(extra);
                added++;
            }
        }

        Console.WriteLine($"ADDITIONAL_CERTIFICATES {added}");

        var provider = new X509SignatureProvider(timestampProvider: null);
        var options = SigningOptions.CreateFromFilePaths(
            input,
            output,
            overwrite: true,
            provider,
            NullLogger.Instance);

        try
        {
            SigningUtility.Verify(request, NullLogger.Instance);
            await SigningUtility.SignAsync(options, request, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"SIGN_FAILED {ex.GetType().Name}: {ex.Message}");
            if (ex.InnerException is not null)
            {
                Console.Error.WriteLine($"INNER {ex.InnerException.GetType().Name}: {ex.InnerException.Message}");
            }

            return 4;
        }

        if (!File.Exists(output))
        {
            Console.Error.WriteLine("SIGN_NO_OUTPUT");
            return 5;
        }

        Console.WriteLine($"SIGNED {output} size={new FileInfo(output).Length}");
        return 0;
    }
}
