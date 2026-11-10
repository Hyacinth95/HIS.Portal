using HIS.Portal.Host.Infrastructure;

namespace HIS.Portal.Host.Bootstrap;

/// <summary>
/// First-slice command line. Options are deliberately explicit: S0 does not implement plugin
/// loading, updates or a state store, so every accepted option is reflected in diagnostics and
/// never silently pretended to be implemented.
/// </summary>
public sealed record HostOptions
{
    public const string HelpText =
        """
        HIS.Portal.Host S0
          --no-plugins                 explicit empty-plugin startup (S0 never loads plugins)
          --safe-mode                  record safe-mode intent (plugin loading is not implemented in S0)
          --store-root <path>          store root used for the single-instance scope; S0 does not write it
          --diagnostics-dir <path>     directory for host diagnostics JSON
          --self-test [path]           run the real-window S0 self-test and write JSON evidence
          --help                       show this help

        Exit codes: 0 success/second instance, 1 host failure, 2 invalid command line,
                    3 self-test failure, 4 second-instance activation signal failure.
        """;

    public bool NoPlugins { get; init; }

    public bool SafeMode { get; init; }

    public string StoreRoot { get; init; } = string.Empty;

    public string DiagnosticsDirectory { get; init; } = string.Empty;

    public string? SelfTestPath { get; init; }

    public bool IsSelfTest => SelfTestPath is not null;

    public static bool TryParse(
        IReadOnlyList<string> args,
        string defaultStoreRoot,
        string defaultDiagnosticsDirectory,
        out HostOptions options,
        out IReadOnlyList<string> errors,
        out bool showHelp)
    {
        var problems = new List<string>();
        showHelp = false;

        var parsed = new HostOptions();
        if (PathSafety.TryGetFullPath(defaultStoreRoot, out var defaultStore, out var defaultStoreError))
            parsed = parsed with { StoreRoot = defaultStore };
        else
            problems.Add($"default store root: {defaultStoreError}");

        if (PathSafety.TryGetFullPath(defaultDiagnosticsDirectory, out var defaultDiagnostics, out var defaultDiagnosticsError))
            parsed = parsed with { DiagnosticsDirectory = defaultDiagnostics };
        else
            problems.Add($"default diagnostics directory: {defaultDiagnosticsError}");

        string? selfTestPath = null;
        var selfTestUsesDefaultPath = false;

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            switch (arg.ToLowerInvariant())
            {
                case "--help":
                case "-h":
                case "/?":
                    showHelp = true;
                    break;
                case "--no-plugins":
                    parsed = parsed with { NoPlugins = true };
                    break;
                case "--safe-mode":
                    parsed = parsed with { SafeMode = true };
                    break;
                case "--store-root":
                    if (!TryTakeValue(args, ref i, out var storeRoot))
                    {
                        problems.Add("--store-root requires a value.");
                    }
                    else if (PathSafety.TryGetFullPath(storeRoot, out var fullStoreRoot, out var storeRootError))
                    {
                        parsed = parsed with { StoreRoot = fullStoreRoot };
                    }
                    else
                    {
                        problems.Add($"--store-root: {storeRootError}");
                    }
                    break;
                case "--diagnostics-dir":
                    if (!TryTakeValue(args, ref i, out var diagnosticsDir))
                    {
                        problems.Add("--diagnostics-dir requires a value.");
                    }
                    else if (PathSafety.TryGetFullPath(diagnosticsDir, out var fullDiagnostics, out var diagnosticsError))
                    {
                        parsed = parsed with { DiagnosticsDirectory = fullDiagnostics };
                    }
                    else
                    {
                        problems.Add($"--diagnostics-dir: {diagnosticsError}");
                    }
                    break;
                case "--self-test":
                    if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        if (PathSafety.TryGetFullPath(args[++i], out var fullSelfTest, out var selfTestError))
                            selfTestPath = fullSelfTest;
                        else
                            problems.Add($"--self-test: {selfTestError}");
                    }
                    else
                    {
                        selfTestUsesDefaultPath = true;
                    }
                    break;
                default:
                    problems.Add($"Unknown option: {arg}");
                    break;
            }
        }

        if (problems.Count == 0)
        {
            if (selfTestUsesDefaultPath)
            {
                if (PathSafety.TryGetFullPath(
                        Path.Combine(parsed.DiagnosticsDirectory, "self-test.json"),
                        out var defaultSelfTest,
                        out var defaultSelfTestError))
                {
                    selfTestPath = defaultSelfTest;
                }
                else
                {
                    problems.Add($"--self-test default path: {defaultSelfTestError}");
                }
            }

            ValidatePaths(parsed, ref selfTestPath, problems);
            if (selfTestPath is not null)
                parsed = parsed with { SelfTestPath = selfTestPath };
        }

        options = parsed;
        errors = problems;
        return problems.Count == 0;
    }

    private static bool TryTakeValue(IReadOnlyList<string> args, ref int index, out string value)
    {
        if (index + 1 < args.Count && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            value = args[++index];
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static void ValidatePaths(
        HostOptions options,
        ref string? selfTestPath,
        ICollection<string> problems)
    {
        if (string.IsNullOrWhiteSpace(options.StoreRoot))
        {
            problems.Add("--store-root must not be empty.");
        }
        else
        {
            if (File.Exists(options.StoreRoot))
                problems.Add($"--store-root points at a file, not a directory: {options.StoreRoot}");
            if (PathSafety.ContainsReparsePoint(options.StoreRoot))
                problems.Add("--store-root must not contain a reparse point (junction/symlink).");
        }

        if (string.IsNullOrWhiteSpace(options.DiagnosticsDirectory))
        {
            problems.Add("Diagnostics directory must not be empty.");
        }
        else
        {
            if (File.Exists(options.DiagnosticsDirectory))
                problems.Add($"--diagnostics-dir points at a file, not a directory: {options.DiagnosticsDirectory}");
            if (PathSafety.ContainsReparsePoint(options.DiagnosticsDirectory))
                problems.Add("--diagnostics-dir must not contain a reparse point (junction/symlink).");

            if (!string.IsNullOrWhiteSpace(options.StoreRoot)
                && PathSafety.IsUnderRoot(options.DiagnosticsDirectory, options.StoreRoot))
            {
                problems.Add(
                    "--diagnostics-dir must not be inside --store-root: a second instance must never write the store.");
            }
        }

        if (selfTestPath is null)
            return;

        if (string.IsNullOrWhiteSpace(selfTestPath))
        {
            problems.Add("--self-test path must not be empty.");
            return;
        }

        if (Directory.Exists(selfTestPath))
        {
            problems.Add($"--self-test points at a directory, not a file: {selfTestPath}");
        }
        if (PathSafety.ContainsReparsePoint(selfTestPath))
        {
            problems.Add("--self-test path must not contain a reparse point (junction/symlink).");
        }
        if (!string.IsNullOrWhiteSpace(options.StoreRoot)
            && PathSafety.IsUnderRoot(selfTestPath, options.StoreRoot))
        {
            problems.Add("--self-test output must not be inside --store-root.");
        }
    }
}
