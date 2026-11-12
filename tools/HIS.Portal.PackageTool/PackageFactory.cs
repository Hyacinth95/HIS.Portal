using System.IO.Compression;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using NuGet.Common;
using NuGet.Packaging;
using NuGet.Packaging.Signing;
using NuGet.Versioning;

namespace HIS.Portal.PackageTool;

/// <summary>
/// Builds neutral test packages: a real nupkg through the official <see cref="PackageBuilder"/>,
/// a genuine NuGet Author signature through <see cref="SigningUtility"/>, and byte-level variants
/// for the negative vectors. Everything is written under the caller's lab directory.
/// </summary>
public static class PackageFactory
{
    public const string DefaultPluginId = "sample.neutral";

    public const string DefaultAssemblyEntry = "lib/net10.0/Sample.Neutral.dll";

    public const string DefaultEntryType = "Sample.Neutral.NeutralPlugin";

    public static string ManifestJson(
        string id = DefaultPluginId,
        string version = "1.0.0",
        string assembly = DefaultAssemblyEntry,
        string type = DefaultEntryType,
        string apiVersion = "1.0",
        string minHostVersion = "0.1.0",
        string maxHostVersion = "0.2.0",
        string framework = "net10.0",
        string rid = "win-x64",
        IReadOnlyList<(string Id, string Title, string Instance, string? Permission)>? routes = null,
        IReadOnlyList<string>? capabilities = null,
        IReadOnlyList<(string Id, string? Min, string? Max)>? dependencies = null,
        IReadOnlyDictionary<string, string>? extraRootFields = null,
        string? displayName = "Neutral Test Plugin",
        int schemaVersion = 1,
        bool acceptsExternalOpen = false)
    {
        var root = new JsonObject
        {
            ["schemaVersion"] = schemaVersion,
            ["id"] = id,
            ["version"] = version,
            ["displayName"] = displayName,
            ["entry"] = new JsonObject
            {
                ["assembly"] = assembly,
                ["type"] = type,
            },
            ["sdk"] = new JsonObject
            {
                ["apiVersion"] = apiVersion,
                ["minHostVersion"] = minHostVersion,
                ["maxHostVersion"] = maxHostVersion,
            },
            ["runtime"] = new JsonObject
            {
                ["framework"] = framework,
                ["rid"] = rid,
            },
            ["routes"] = new JsonArray(
                (routes ?? [("main", "Neutral Test", "singleton", null)])
                .Select(route =>
                {
                    var routeObject = new JsonObject
                    {
                        ["id"] = route.Id,
                        ["title"] = route.Title,
                        ["instance"] = route.Instance,
                    };
                    if (route.Permission is not null)
                    {
                        routeObject["requestedPermission"] = route.Permission;
                    }

                    if (acceptsExternalOpen)
                    {
                        routeObject["acceptsExternalOpen"] = true;
                    }

                    return (JsonNode)routeObject;
                })
                .ToArray()),
            ["capabilities"] = new JsonArray(
                (capabilities ?? ["notifications.publish", "events.publish"])
                .Select(capability => (JsonNode)JsonValue.Create(capability)!)
                .ToArray()),
            ["dependencies"] = new JsonArray(
                (dependencies ?? [])
                .Select(dependency =>
                {
                    var dependencyObject = new JsonObject { ["id"] = dependency.Id };
                    if (dependency.Min is not null)
                    {
                        dependencyObject["minVersion"] = dependency.Min;
                    }

                    if (dependency.Max is not null)
                    {
                        dependencyObject["maxVersion"] = dependency.Max;
                    }

                    return (JsonNode)dependencyObject;
                })
                .ToArray()),
        };

        if (extraRootFields is not null)
        {
            foreach (var (key, value) in extraRootFields)
            {
                root[key] = value;
            }
        }

        return root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Neutral payload bytes; content identity matters, the bytes are not executed.</summary>
    public static byte[] NeutralAssemblyBytes(string marker = "sample.neutral") =>
        Encoding.UTF8.GetBytes($"S1 NEUTRAL TEST PAYLOAD {marker} (not a real assembly)");

    /// <summary>Creates a real nupkg with manifest.json at the root and one payload assembly.</summary>
    public static byte[] CreatePackage(
        string workDirectory,
        string manifestJson,
        byte[] assemblyBytes,
        string assemblyEntry = DefaultAssemblyEntry,
        string id = DefaultPluginId,
        string version = "1.0.0")
    {
        Directory.CreateDirectory(workDirectory);
        var assemblyPath = Path.Combine(workDirectory, $"payload-{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(assemblyPath, assemblyBytes);
        try
        {
            return CreatePackageFromFiles(
                workDirectory,
                manifestJson,
                [(assemblyPath, assemblyEntry)],
                id,
                version);
        }
        finally
        {
            TryDelete(assemblyPath);
        }
    }

    /// <summary>
    /// Creates a real nupkg from explicit source files. S3 fixtures use it for multi-DLL payloads
    /// (entry assembly + a private same-name dependency). Only the test packaging tool is extended;
    /// the production verifier is unchanged.
    /// </summary>
    public static byte[] CreatePackageFromFiles(
        string workDirectory,
        string manifestJson,
        IReadOnlyList<(string SourcePath, string TargetPath)> files,
        string id = DefaultPluginId,
        string version = "1.0.0")
    {
        ArgumentNullException.ThrowIfNull(files);
        Directory.CreateDirectory(workDirectory);
        var manifestPath = Path.Combine(workDirectory, $"manifest-{Guid.NewGuid():N}.json");
        File.WriteAllText(manifestPath, manifestJson);

        try
        {
            var builder = new PackageBuilder
            {
                Id = id,
                Version = NuGetVersion.Parse(version),
                Description = "HIS.Portal S1 neutral test package (not for production)",
            };
            builder.Authors.Add("S1 Isolation Lab");
            builder.Files.Add(new PhysicalPackageFile { SourcePath = manifestPath, TargetPath = "manifest.json" });
            foreach (var (sourcePath, targetPath) in files)
            {
                if (!File.Exists(sourcePath))
                    throw new FileNotFoundException($"package payload '{sourcePath}' does not exist", sourcePath);
                builder.Files.Add(new PhysicalPackageFile { SourcePath = sourcePath, TargetPath = targetPath });
            }

            using var stream = new MemoryStream();
            builder.Save(stream);
            return stream.ToArray();
        }
        finally
        {
            TryDelete(manifestPath);
        }
    }

    /// <summary>
    /// Official NuGet Author signature produced in a short-lived child process. NuGet 7.9's
    /// SigningUtility keeps the output file handle open after the awaited call returns, so signing
    /// runs in the package tool's own <c>sign-worker</c> mode: the child exits, the handle closes,
    /// and the parent reads the finished package. The signature itself is the official NuGet CMS,
    /// not a hand-built blob.
    /// </summary>
    public static async Task<byte[]> SignAsync(
        byte[] package,
        string workDirectory,
        X509Certificate2 certificate,
        X509Certificate2? issuer = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<X509Certificate2>? extraCertificates = null)
    {
        Directory.CreateDirectory(workDirectory);
        var input = Path.Combine(workDirectory, $"in-{Guid.NewGuid():N}.nupkg");
        var output = Path.Combine(workDirectory, $"out-{Guid.NewGuid():N}.nupkg");
        var pfx = Path.Combine(workDirectory, $"signer-{Guid.NewGuid():N}.pfx");
        var issuerCer = issuer is null ? null : Path.Combine(workDirectory, $"issuer-{Guid.NewGuid():N}.cer");
        File.WriteAllBytes(input, package);
        File.WriteAllBytes(pfx, new X509Certificate2Collection { certificate }.Export(X509ContentType.Pfx, TestPki.Password)!);
        if (issuer is not null && issuerCer is not null)
        {
            File.WriteAllBytes(issuerCer, issuer.Export(X509ContentType.Cert));
        }

        var extraCerPaths = new List<string>();
        if (extraCertificates is not null)
        {
            foreach (var extra in extraCertificates)
            {
                var extraPath = Path.Combine(workDirectory, $"extra-{Guid.NewGuid():N}.cer");
                File.WriteAllBytes(extraPath, extra.Export(X509ContentType.Cert));
                extraCerPaths.Add(extraPath);
            }
        }

        try
        {
            var arguments = new List<string>
            {
                "sign-worker",
                "--in", input,
                "--out", output,
                "--pfx", pfx,
                "--password", TestPki.Password,
            };
            if (issuerCer is not null)
            {
                arguments.Add("--issuer-cer");
                arguments.Add(issuerCer);
            }

            foreach (var extraPath in extraCerPaths)
            {
                arguments.Add("--extra-cert");
                arguments.Add(extraPath);
            }

            var exitCode = await RunToolChildAsync(arguments, cancellationToken).ConfigureAwait(false);
            if (exitCode != 0)
            {
                throw new InvalidOperationException($"sign-worker failed with exit code {exitCode}");
            }

            return await File.ReadAllBytesAsync(output, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(input);
            TryDelete(output);
            TryDelete(pfx);
            if (issuerCer is not null)
            {
                TryDelete(issuerCer);
            }

            foreach (var extraPath in extraCerPaths)
            {
                TryDelete(extraPath);
            }
        }
    }

    /// <summary>Actual NuGet signing call; only the sign-worker process uses it.</summary>
    public static async Task SignFileDirectAsync(
        string input,
        string output,
        X509Certificate2 certificate,
        X509Certificate2? issuer,
        CancellationToken cancellationToken = default,
        IReadOnlyList<X509Certificate2>? extraCertificates = null)
    {
        using var request = new AuthorSignPackageRequest(certificate, HashAlgorithmName.SHA256)
        {
            AllowUntrustedRoot = true,
        };

        if (issuer is not null)
        {
            request.AdditionalCertificates.Add(issuer);
        }

        if (extraCertificates is not null)
        {
            foreach (var extra in extraCertificates)
            {
                request.AdditionalCertificates.Add(extra);
            }
        }

        var provider = new X509SignatureProvider(timestampProvider: null);
        var options = SigningOptions.CreateFromFilePaths(input, output, overwrite: true, provider, NullLogger.Instance);

        SigningUtility.Verify(request, NullLogger.Instance);
        await SigningUtility.SignAsync(options, request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs this tool assembly as a child process and returns its exit code.</summary>
    private static async Task<int> RunToolChildAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var assemblyPath = typeof(PackageFactory).Assembly.Location;
        var hostPath = ResolveDotnetHost();
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = hostPath,
            UseShellExecute = false,
        };

        // When the tool assembly is loaded from a test output directory it has no runtimeconfig of
        // its own; the test fixture supplies the host runtimeconfig/depsfile through environment
        // variables so the worker can still start with the same runtime and dependency graph.
        var toolRuntimeConfig = Path.ChangeExtension(assemblyPath, ".runtimeconfig.json");
        if (!File.Exists(toolRuntimeConfig))
        {
            var hostRuntimeConfig = Environment.GetEnvironmentVariable("HIS_PORTAL_TOOL_RUNTIMECONFIG");
            var hostDepsFile = Environment.GetEnvironmentVariable("HIS_PORTAL_TOOL_DEPSFILE");
            if (!string.IsNullOrEmpty(hostRuntimeConfig)
                && File.Exists(hostRuntimeConfig)
                && !string.IsNullOrEmpty(hostDepsFile)
                && File.Exists(hostDepsFile))
            {
                startInfo.ArgumentList.Add("exec");
                startInfo.ArgumentList.Add("--runtimeconfig");
                startInfo.ArgumentList.Add(hostRuntimeConfig);
                startInfo.ArgumentList.Add("--depsfile");
                startInfo.ArgumentList.Add(hostDepsFile);
            }
        }

        startInfo.ArgumentList.Add(assemblyPath);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = System.Diagnostics.Process.Start(startInfo)
            ?? throw new InvalidOperationException("could not start the package tool child process");
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return process.ExitCode;
    }

    private static string ResolveDotnetHost()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrEmpty(fromEnvironment) && File.Exists(fromEnvironment))
        {
            return fromEnvironment;
        }

        var local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "dotnet",
            "dotnet.exe");
        return File.Exists(local) ? local : "dotnet";
    }

    /// <summary>Creates a plain ZIP for container-level negative vectors (never signed).</summary>
    public static byte[] CreateRawZip(IEnumerable<(string Path, byte[] Bytes)> entries) =>
        CreateRawZip(entries.Select(entry => (entry.Path, entry.Bytes, 0)));

    /// <summary>Creates a plain ZIP with explicit external attributes (link/reparse/null tests).</summary>
    public static byte[] CreateRawZip(IEnumerable<(string Path, byte[] Bytes, int ExternalAttributes)> entries)
    {
        var materialized = entries.ToList();
        if (!materialized.Any(entry =>
                entry.Path.IndexOf('/') < 0
                && entry.Path.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)))
        {
            // Every nupkg must carry exactly one root nuspec; container tests get the neutral one
            // unless the test is explicitly supplying (or omitting) nuspec files.
            materialized.Insert(
                0,
                ("sample.neutral.nuspec", Encoding.UTF8.GetBytes(NeutralNuspec), 0));
        }

        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, bytes, externalAttributes) in materialized)
            {
                var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
                entry.LastWriteTime = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
                entry.ExternalAttributes = externalAttributes;
                using var entryStream = entry.Open();
                entryStream.Write(bytes);
            }
        }

        return stream.ToArray();
    }

    public const string NeutralNuspec = """
        <?xml version="1.0" encoding="utf-8"?>
        <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
          <metadata>
            <id>sample.neutral</id>
            <version>1.0.0</version>
            <authors>S1 Test</authors>
            <description>S1 neutral test package (not for production)</description>
          </metadata>
        </package>
        """;

    /// <summary>Copies the ZIP while transforming exactly one entry; used by tamper/corrupt vectors.</summary>
    public static byte[] RewriteEntry(byte[] package, string entryName, Func<byte[], byte[]> transform)
    {
        using var input = new MemoryStream(package, writable: false);
        using var output = new MemoryStream();
        using (var source = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true))
        using (var target = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var found = false;
            foreach (var entry in source.Entries)
            {
                var isTarget = string.Equals(entry.FullName, entryName, StringComparison.OrdinalIgnoreCase);
                // NuGet requires .signature.p7s to be stored uncompressed; other entries may be recompressed.
                var compression = entry.FullName.Equals(".signature.p7s", StringComparison.OrdinalIgnoreCase)
                    ? CompressionLevel.NoCompression
                    : CompressionLevel.Optimal;
                var created = target.CreateEntry(entry.FullName, compression);
                created.LastWriteTime = entry.LastWriteTime;
                using var entryStream = entry.Open();
                using var targetStream = created.Open();
                if (isTarget)
                {
                    found = true;
                    using var buffer = new MemoryStream();
                    entryStream.CopyTo(buffer);
                    targetStream.Write(transform(buffer.ToArray()));
                }
                else
                {
                    entryStream.CopyTo(targetStream);
                }
            }

            if (!found)
            {
                throw new InvalidOperationException($"package has no entry '{entryName}'");
            }
        }

        return output.ToArray();
    }

    /// <summary>Flips bytes inside .signature.p7s so the CMS check fails while the ZIP stays valid.</summary>
    public static byte[] CorruptSignature(byte[] package) =>
        RewriteEntry(
            package,
            ".signature.p7s",
            bytes =>
            {
                bytes[bytes.Length / 2] ^= 0xFF;
                return bytes;
            });

    /// <summary>Flips a payload byte after signing, so the signature stays valid but content does not.</summary>
    public static byte[] TamperPayload(byte[] package)
    {
        string? payloadName = null;
        using (var archive = new ZipArchive(new MemoryStream(package, writable: false), ZipArchiveMode.Read))
        {
            foreach (var entry in archive.Entries)
            {
                if (entry.FullName.StartsWith("lib/", StringComparison.OrdinalIgnoreCase)
                    && entry.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    payloadName = entry.FullName;
                    break;
                }
            }
        }

        if (payloadName is null)
        {
            throw new InvalidOperationException("package has no payload assembly to tamper with");
        }

        return RewriteEntry(
            package,
            payloadName,
            bytes =>
            {
                bytes[bytes.Length / 2] ^= 0xFF;
                return bytes;
            });
    }

    public static string Sha256File(string path)
    {
        using var stream = File.OpenRead(path);
        return "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Lab cleanup only.
        }
    }
}
