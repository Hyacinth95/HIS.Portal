using System.Globalization;
using System.Reflection;
using Plan1.C.Store;

namespace Plan1.C.Harness;

/// <summary>Minimal `--key value` / `--key=value` parser. Repeated `--dep` values are collected.</summary>
public sealed class Options
{
    private readonly Dictionary<string, string?> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _multi = new(StringComparer.OrdinalIgnoreCase);

    public static Options Parse(string[] args, int start)
    {
        var options = new Options();
        for (var i = start; i < args.Length; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"unexpected argument '{arg}'");
            }

            var key = arg[2..];
            string? value;
            var equals = key.IndexOf('=');
            if (equals >= 0)
            {
                value = key[(equals + 1)..];
                key = key[..equals];
            }
            else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = args[++i];
            }
            else
            {
                value = "true";
            }

            if (string.Equals(key, "dep", StringComparison.OrdinalIgnoreCase))
            {
                if (!options._multi.TryGetValue(key, out var list))
                {
                    list = new List<string>();
                    options._multi[key] = list;
                }

                list.Add(value ?? "");
            }
            else
            {
                options._values[key] = value;
            }
        }

        return options;
    }

    public string? Get(string key) => _values.TryGetValue(key, out var value) ? value : null;

    public string Require(string key) =>
        Get(key) ?? throw new ArgumentException($"missing required option --{key}");

    public int GetInt(string key, int fallback) =>
        Get(key) is { } text && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : fallback;

    public bool GetBool(string key) => string.Equals(Get(key), "true", StringComparison.OrdinalIgnoreCase);

    public List<string> Multi(string key) => _multi.TryGetValue(key, out var list) ? list : new List<string>();

    public List<string> GetCsv(string key) =>
        (Get(key) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
}

public sealed class HarnessContext
{
    public required string RunId { get; init; }
    public required string LabRoot { get; init; }
    public required string EvidenceRoot { get; init; }
    public required string ResultsPath { get; init; }
    public required string CanonicalStore { get; init; }
    public required string SelfExe { get; init; }
    public required List<string> SelfPrefix { get; init; }
    public required string DotnetExe { get; init; }
    public required string DotnetSdk { get; init; }
    public required string WorkingDirectory { get; init; }
    public int ChildTimeoutMs { get; init; } = 90000;
    public List<CheckResult> Checks { get; } = new();
}

public static class HarnessFactory
{
    public static HarnessContext Build(Options options)
    {
        var labRoot = options.Get("lab-root")
                      ?? Environment.GetEnvironmentVariable("PLAN1_LAB_ROOT")
                      ?? @"D:\HIS.Portal-Plan1-Lab";
        labRoot = Path.GetFullPath(labRoot);

        var runId = options.Get("run-id")
                    ?? DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" +
                    Guid.NewGuid().ToString("N")[..4];
        var evidenceRoot = Path.GetFullPath(
            options.Get("evidence-root") ?? Path.Combine(labRoot, "C", "evidence", runId));
        Directory.CreateDirectory(evidenceRoot);

        var resultsPath = ResolveResultsPath(options.Get("results"), labRoot);

        var dotnetExe = options.Get("dotnet-exe")
                        ?? Environment.GetEnvironmentVariable("DOTNET_EXE")
                        ?? Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                            "Microsoft", "dotnet", "dotnet.exe");
        if (!File.Exists(dotnetExe))
        {
            dotnetExe = "dotnet";
        }

        var selfExe = Environment.ProcessPath
                      ?? throw new InvalidOperationException("Environment.ProcessPath is unavailable");
        var selfPrefix = new List<string>();
        if (string.Equals(Path.GetFileNameWithoutExtension(selfExe), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var assembly = Assembly.GetEntryAssembly()?.Location
                           ?? throw new InvalidOperationException("entry assembly location is unavailable");
            selfPrefix.Add(assembly);
        }

        return new HarnessContext
        {
            RunId = runId,
            LabRoot = labRoot,
            EvidenceRoot = evidenceRoot,
            ResultsPath = resultsPath,
            CanonicalStore = Path.Combine(labRoot, "C", "store"),
            SelfExe = selfExe,
            SelfPrefix = selfPrefix,
            DotnetExe = dotnetExe,
            DotnetSdk = ProbeDotnetSdk(dotnetExe),
            WorkingDirectory = evidenceRoot,
        };
    }

    private static string ResolveResultsPath(string? provided, string labRoot)
    {
        if (!string.IsNullOrWhiteSpace(provided))
        {
            return Path.GetFullPath(provided);
        }

        var fromEnvironment = Environment.GetEnvironmentVariable("PLAN1_C_RESULTS");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return Path.GetFullPath(fromEnvironment);
        }

        var directory = new DirectoryInfo(Environment.CurrentDirectory);
        for (var depth = 0; depth < 10 && directory is not null; depth++, directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "experiments", "plan-1", "results");
            if (Directory.Exists(candidate))
            {
                return Path.Combine(candidate, "C.json");
            }
        }

        return Path.Combine(labRoot, "C", "results", "C.json");
    }

    public static string ProbeDotnetSdk(string dotnetExe)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = dotnetExe,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--version");
            psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            psi.Environment["DOTNET_NOLOGO"] = "1";
            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null)
            {
                return "unknown";
            }

            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit(15000);
            return output.Length > 0 ? output : "unknown";
        }
        catch
        {
            return "unknown";
        }
    }
}
