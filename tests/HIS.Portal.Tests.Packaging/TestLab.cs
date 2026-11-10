using HIS.Portal.PackageTool;
using HIS.Portal.Packaging;
using HIS.Portal.Packaging.Trust;

namespace HIS.Portal.Tests.Packaging;

/// <summary>
/// Resolves the isolation lab for this test assembly. The verification script sets
/// <c>HIS_PORTAL_S1_LAB</c>; without it a temp directory is used so a plain
/// <c>dotnet test</c> still works and still writes only outside the repository.
/// </summary>
public static class LabPaths
{
    private static readonly string RootDirectory = ResolveRoot();

    public static string Root => RootDirectory;

    public static string NewCase(string name)
    {
        var safeName = new string(name.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray());
        var caseName = $"{safeName}-{Guid.NewGuid():N}";
        if (caseName.Length > 96)
        {
            caseName = caseName[..96];
        }

        var directory = Path.Combine(RootDirectory, "cases", caseName);
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static string ResolveRoot()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("HIS_PORTAL_S1_LAB");
        var root = string.IsNullOrWhiteSpace(fromEnvironment)
            ? Path.Combine(Path.GetTempPath(), "his-portal-s1-tests")
            : fromEnvironment;
        Directory.CreateDirectory(root);
        return Path.GetFullPath(root);
    }

    /// <summary>Creates a Windows junction; used to prove reparse points are never followed.</summary>
    public static bool TryCreateJunction(string linkPath, string targetPath, out string output)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("/c");
        startInfo.ArgumentList.Add("mklink");
        startInfo.ArgumentList.Add("/J");
        startInfo.ArgumentList.Add(linkPath);
        startInfo.ArgumentList.Add(targetPath);

        using var process = System.Diagnostics.Process.Start(startInfo);
        if (process is null)
        {
            output = "process start failed";
            return false;
        }

        output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 && Directory.Exists(linkPath);
    }
}

/// <summary>
/// One shared vector suite for the whole test assembly: the test PKI and the signed vector
/// packages are built once, then every test reuses them. The suite is rebuilt per test run under
/// the isolation lab; nothing is written into the repository.
/// </summary>
public sealed class S1LabFixture : IAsyncLifetime
{
    private IReadOnlyList<VectorCaseResult>? _results;

    public string Root { get; private set; } = string.Empty;

    public VectorSuite Suite { get; private set; } = null!;

    public TestPki Pki => Suite.Pki;

    public async Task InitializeAsync()
    {
        // The package tool signs in a child process. Inside the test host its assembly has no
        // runtimeconfig, so hand the worker the test host's runtime configuration.
        var baseDirectory = AppContext.BaseDirectory;
        var runtimeConfig = Directory.EnumerateFiles(baseDirectory, "*.runtimeconfig.json").FirstOrDefault();
        var depsFile = Directory.EnumerateFiles(baseDirectory, "*.deps.json").FirstOrDefault();
        if (runtimeConfig is not null)
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_TOOL_RUNTIMECONFIG", runtimeConfig);
        }

        if (depsFile is not null)
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_TOOL_DEPSFILE", depsFile);
        }

        Root = Path.Combine(LabPaths.Root, "suite");
        if (Directory.Exists(Root))
        {
            Directory.Delete(Root, recursive: true);
        }

        Directory.CreateDirectory(Root);
        Suite = await VectorSuite.BuildAsync(Path.Combine(Root, "vectors"));
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public async Task<IReadOnlyList<VectorCaseResult>> ResultsAsync() => _results ??= await Suite.RunAsync();

    public string PackagePath(string vectorId) => Path.Combine(Suite.PackagesDirectory, vectorId + ".nupkg");

    public IInstallPolicy DefaultPolicy { get; } = new AllowListInstallPolicy(
        "s1-test-policy",
        ["sample.neutral", "sample.other", "sample.cycle.a"]);

    public PackageVerifier CreateVerifier(
        TrustMaterial? material = null,
        ITimeProvider? time = null,
        IVerificationClockHighWater? clock = null,
        IInstallPolicy? policy = null,
        IDependencyCatalog? catalog = null,
        PackagePolicy? packagePolicy = null,
        long trustHighWater = 0,
        long revocationHighWater = 0)
    {
        var clockValue = time ?? new FixedTimeProvider(Pki.Now);
        var trustMaterial = material ?? Pki.LoadTrust(clockValue, trustHighWater, revocationHighWater);
        return new PackageVerifier(
            trustMaterial,
            clockValue,
            clock ?? new InMemoryClockHighWater(),
            policy ?? DefaultPolicy,
            catalog,
            HostCompatibility.S1TestHost,
            packagePolicy);
    }

    public async Task<PackageVerificationOutcome> VerifyForImportAsync(string vectorId, bool allow = true)
    {
        var verifier = CreateVerifier(policy: allow ? DefaultPolicy : null);
        return await verifier.VerifyForImportAsync(PackageVerificationRequest.For(PackagePath(vectorId)));
    }

    public async Task<VerifiedPackage> VerifiedAsync(string vectorId)
    {
        var outcome = await VerifyForImportAsync(vectorId);
        Assert.True(outcome.Result.Accepted, $"vector '{vectorId}' must verify: {outcome.Result.ReasonCode}");
        Assert.NotNull(outcome.Package);
        return outcome.Package!;
    }
}

[CollectionDefinition("s1-package-suite")]
public sealed class S1PackageSuiteCollection : ICollectionFixture<S1LabFixture>;
