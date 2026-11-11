using System.Diagnostics;

namespace HIS.Portal.Tests.Runtime;

public sealed record NeutralFixtureArtifacts(
    string V1Entry,
    string V1Private,
    string V2Entry,
    string V2Private);

/// <summary>
/// Builds the two neutral fixture versions on demand when the verification script did not pre-build
/// them. Fixtures are separate projects and are never referenced by this test assembly, so the host
/// output can never resolve a fixture or its private dependency from the default context.
/// </summary>
public static class NeutralFixtureBuilder
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static NeutralFixtureArtifacts? _cached;

    public static async Task<NeutralFixtureArtifacts> EnsureAsync()
    {
        if (_cached is not null)
            return _cached;

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _cached ??= await BuildAsync().ConfigureAwait(false);
            return _cached;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<NeutralFixtureArtifacts> BuildAsync()
    {
        var repoRoot = FindRepositoryRoot();
        var configuration = Environment.GetEnvironmentVariable("HIS_PORTAL_S3_CONFIG") ?? "Debug";
        var artifacts = Environment.GetEnvironmentVariable("HIS_PORTAL_S3_FIXTURE_ARTIFACTS");
        var preBuilt = !string.IsNullOrWhiteSpace(artifacts);

        if (!preBuilt)
        {
            artifacts = Path.Combine(S3Lab.ResolveLabRoot(), "fixtures-artifacts");
            var nuGetConfig = CreateNuGetConfig(Path.GetDirectoryName(artifacts)!);
            foreach (var project in new[]
                     {
                         Path.Combine(repoRoot, "tests", "fixtures", "HIS.Portal.Fixtures.Neutral.V1", "HIS.Portal.Fixtures.Neutral.V1.csproj"),
                         Path.Combine(repoRoot, "tests", "fixtures", "HIS.Portal.Fixtures.Neutral.V2", "HIS.Portal.Fixtures.Neutral.V2.csproj"),
                     })
            {
                await RunDotnetAsync(
                    ["restore", project, "--configfile", nuGetConfig, "-p:Platform=x64", "-p:ArtifactsPath=" + artifacts, "-p:RuntimeIdentifier=win-x64", "--disable-parallel"],
                    repoRoot).ConfigureAwait(false);
                await RunDotnetAsync(
                    ["build", project, "-c", configuration, "--no-restore", "-p:Platform=x64", "-p:ArtifactsPath=" + artifacts, "-p:RuntimeIdentifier=win-x64", "-m:1"],
                    repoRoot).ConfigureAwait(false);
            }
        }

        var v1Entry = FindAssembly(artifacts!, "HIS.Portal.Fixtures.Neutral.V1", "HIS.Portal.Fixtures.Neutral.V1.dll");
        var v2Entry = FindAssembly(artifacts!, "HIS.Portal.Fixtures.Neutral.V2", "HIS.Portal.Fixtures.Neutral.V2.dll");
        var v1Private = Path.Combine(Path.GetDirectoryName(v1Entry)!, "Neutral.Private.Helper.dll");
        var v2Private = Path.Combine(Path.GetDirectoryName(v2Entry)!, "Neutral.Private.Helper.dll");
        if (!File.Exists(v1Private) || !File.Exists(v2Private))
            throw new FileNotFoundException($"fixture private dependency was not copied next to the fixture assembly: {v1Private}; {v2Private}");

        return new NeutralFixtureArtifacts(v1Entry, v1Private, v2Entry, v2Private);
    }

    private static string FindAssembly(string artifacts, string projectName, string fileName)
    {
        var directory = Path.Combine(artifacts, "bin", projectName);
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"fixture output '{directory}' does not exist; build the fixtures first");

        var candidates = Directory.GetFiles(directory, fileName, SearchOption.AllDirectories);
        if (candidates.Length == 0)
            throw new FileNotFoundException($"'{fileName}' was not produced under '{directory}'");

        return candidates.OrderByDescending(File.GetLastWriteTimeUtc).First();
    }

    private static string CreateNuGetConfig(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "fixtures-nuget.config");
        var fallback = Environment.GetEnvironmentVariable("HIS_PORTAL_S3_NUGET_FALLBACK")
                       ?? Path.Combine("F:", "nuget", ".nuget", "packages");
        var fallbackElement = Directory.Exists(fallback)
            ? $"<fallbackPackageFolders><clear /><add key=\"read-only-archive\" value=\"{fallback}\" /></fallbackPackageFolders>"
            : string.Empty;
        File.WriteAllText(
            path,
            $"""
             <?xml version="1.0" encoding="utf-8"?>
             <configuration>
               <packageSources><clear /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" /></packageSources>
               <config><add key="globalPackagesFolder" value="{Path.Combine(directory, "nuget", "packages")}" /></config>
               {fallbackElement}
             </configuration>
             """);
        return path;
    }

    private static async Task RunDotnetAsync(IReadOnlyList<string> arguments, string workingDirectory)
    {
        var dotnet = ResolveDotnet();
        var startInfo = new ProcessStartInfo
        {
            FileName = dotnet,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException("could not start dotnet for the fixture build");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"fixture build failed ({process.ExitCode}): dotnet {string.Join(' ', arguments)}{Environment.NewLine}{await output}{Environment.NewLine}{await error}");
        }
    }

    private static string ResolveDotnet()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(fromEnvironment) && File.Exists(fromEnvironment))
            return fromEnvironment;

        var local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "dotnet",
            "dotnet.exe");
        return File.Exists(local) ? local : "dotnet";
    }

    public static string FindRepositoryRoot()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("HIS_PORTAL_S3_ROOT");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
            return Path.GetFullPath(fromEnvironment);

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "HIS.Portal.slnx")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("HIS.Portal.slnx was not found above the test output directory");
    }
}
