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
        HIS.Portal.Host S0/S5 non-production lab
          --no-plugins                 explicit empty-plugin startup
          --safe-mode                  record safe-mode intent
          --store-root <path>          canonical store root
          --diagnostics-dir <path>     directory for host diagnostics JSON
          --self-test [path]           run the real-window S0 self-test and write JSON evidence
          --nonproduction-lab          explicit non-production switch; no production trust is used
          --trust-dir <path>           test trust material (trust-anchors/trust/revocation + CMS)
          --policy-file <path>         explicit operator-supplied non-production site policy
          --enable-plugin-updates      compose the real S5 update/recovery host
          --auto-start-plugins         recover/start every initialized plugin after the window opens
          --apply-package <path>       ordinary non-production local signed package update on login
          --apply-version <version>    version for --apply-package
          --neutral-session            explicit non-production neutral login for the ordinary entry
          --s5-scenario <path>         run the explicit signed-neutral S5 E2E scenario JSON
          --help                       show this help

        Exit codes: 0 success/second instance, 1 host failure, 2 invalid command line,
                    3 self-test/scenario failure, 4 second-instance activation signal failure.
        """;

    public bool NoPlugins { get; init; }

    public bool SafeMode { get; init; }

    public string StoreRoot { get; init; } = string.Empty;

    public string DiagnosticsDirectory { get; init; } = string.Empty;

    public string? SelfTestPath { get; init; }

    public bool NonProductionLab { get; init; }

    public string? TrustDirectory { get; init; }

    public string? PolicyFile { get; init; }

    public bool EnablePluginUpdates { get; init; }

    public bool AutoStartPlugins { get; init; }

    public string? S5ScenarioPath { get; init; }

    public string? ApplyPackagePath { get; init; }

    public string? ApplyVersion { get; init; }

    public bool NeutralSession { get; init; }

    public bool IsSelfTest => SelfTestPath is not null;

    public bool IsS5Scenario => S5ScenarioPath is not null;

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
                case "--nonproduction-lab":
                    parsed = parsed with { NonProductionLab = true };
                    break;
                case "--enable-plugin-updates":
                    parsed = parsed with { EnablePluginUpdates = true };
                    break;
                case "--auto-start-plugins":
                    parsed = parsed with { AutoStartPlugins = true };
                    break;
                case "--trust-dir":
                    if (!TryTakeValue(args, ref i, out var trustDir))
                    {
                        problems.Add("--trust-dir requires a value.");
                    }
                    else if (PathSafety.TryGetFullPath(trustDir, out var fullTrustDir, out var trustError))
                    {
                        parsed = parsed with { TrustDirectory = fullTrustDir };
                    }
                    else
                    {
                        problems.Add($"--trust-dir: {trustError}");
                    }
                    break;
                case "--policy-file":
                    if (!TryTakeValue(args, ref i, out var policyFile))
                    {
                        problems.Add("--policy-file requires a value.");
                    }
                    else if (PathSafety.TryGetFullPath(policyFile, out var fullPolicy, out var policyError))
                    {
                        parsed = parsed with { PolicyFile = fullPolicy };
                    }
                    else
                    {
                        problems.Add($"--policy-file: {policyError}");
                    }
                    break;
                case "--s5-scenario":
                    if (!TryTakeValue(args, ref i, out var scenario))
                    {
                        problems.Add("--s5-scenario requires a value.");
                    }
                    else if (PathSafety.TryGetFullPath(scenario, out var fullScenario, out var scenarioError))
                    {
                        parsed = parsed with { S5ScenarioPath = fullScenario };
                    }
                    else
                    {
                        problems.Add($"--s5-scenario: {scenarioError}");
                    }
                    break;
                case "--neutral-session":
                    parsed = parsed with { NeutralSession = true };
                    break;
                case "--apply-package":
                    if (!TryTakeValue(args, ref i, out var applyPackage))
                    {
                        problems.Add("--apply-package requires a value.");
                    }
                    else if (PathSafety.TryGetFullPath(applyPackage, out var fullApplyPackage, out var applyError))
                    {
                        parsed = parsed with { ApplyPackagePath = fullApplyPackage };
                    }
                    else
                    {
                        problems.Add($"--apply-package: {applyError}");
                    }
                    break;
                case "--apply-version":
                    if (!TryTakeValue(args, ref i, out var applyVersion))
                        problems.Add("--apply-version requires a value.");
                    else
                        parsed = parsed with { ApplyVersion = applyVersion };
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
        var requestsLab = options.EnablePluginUpdates || options.S5ScenarioPath is not null
                          || options.TrustDirectory is not null || options.PolicyFile is not null;
        if (requestsLab && !options.NonProductionLab)
            problems.Add("--enable-plugin-updates/--s5-scenario/--trust-dir/--policy-file require --nonproduction-lab.");
        if (options.EnablePluginUpdates && !options.NonProductionLab)
            problems.Add("--enable-plugin-updates is non-production only.");
        if (options.TrustDirectory is not null && !Directory.Exists(options.TrustDirectory))
            problems.Add($"--trust-dir does not exist: {options.TrustDirectory}");
        if (options.PolicyFile is not null && !File.Exists(options.PolicyFile))
            problems.Add($"--policy-file does not exist: {options.PolicyFile}");
        if (options.S5ScenarioPath is not null && !File.Exists(options.S5ScenarioPath))
            problems.Add($"--s5-scenario does not exist: {options.S5ScenarioPath}");
        if (options.ApplyPackagePath is not null)
        {
            if (!options.EnablePluginUpdates || !options.NonProductionLab)
                problems.Add("--apply-package requires --enable-plugin-updates and --nonproduction-lab.");
            if (!File.Exists(options.ApplyPackagePath))
                problems.Add($"--apply-package does not exist: {options.ApplyPackagePath}");
            if (string.IsNullOrWhiteSpace(options.ApplyVersion))
                problems.Add("--apply-package requires --apply-version.");
        }
        else if (options.ApplyVersion is not null)
        {
            problems.Add("--apply-version requires --apply-package.");
        }
        if ((options.EnablePluginUpdates || options.S5ScenarioPath is not null)
            && (string.IsNullOrWhiteSpace(options.TrustDirectory) || string.IsNullOrWhiteSpace(options.PolicyFile)))
        {
            problems.Add("--enable-plugin-updates/--s5-scenario require --trust-dir and --policy-file.");
        }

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
