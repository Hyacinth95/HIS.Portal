using System.Text.RegularExpressions;

namespace HIS.Portal.Gates;

/// <summary>
/// G4 scans production source/resources for business identifiers, old data-access markers and
/// connection-string fragments. The whitelist is intentionally empty by default.
/// </summary>
public static class SourceStringGate
{
    private static readonly string[] ProductionDirectories =
    [
        "src/HIS.Portal.SDK",
        "src/HIS.Portal.SDK.Packaging",
        "src/HIS.Portal.UI.Avalonia",
        "src/HIS.Portal.State",
        "src/HIS.Portal.Packaging",
        "src/HIS.Portal.Updater",
        "src/HIS.Portal.Runtime",
        "src/HIS.Portal.Host",
    ];

    private static readonly HashSet<string> ScannedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs",
        ".axaml",
        ".xaml",
        ".json",
        ".resx",
        ".xml",
        ".props",
        ".targets",
        ".manifest",
        ".config",
    };

    private static readonly (string Name, Regex Pattern)[] ForbiddenPatterns =
    [
        ("Oracle", new Regex(@"\bOracle\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("OraOLEDB", new Regex(@"OraOLEDB", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("Data Source=", new Regex(@"Data\s+Source\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("User Id=", new Regex(@"User\s+Id\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("Password=", new Regex(@"Password\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)),
        ("VisitRecord", new Regex(@"\bVisitRecord\b", RegexOptions.CultureInvariant)),
        ("IVisitRepository", new Regex(@"\bIVisitRepository\b", RegexOptions.CultureInvariant)),
        ("DemoModuleFactory", new Regex(@"\bDemoModuleFactory\b", RegexOptions.CultureInvariant)),
        ("PageKind", new Regex(@"\bPageKind\b", RegexOptions.CultureInvariant)),
        ("VisitList", new Regex(@"\bVisitList\b", RegexOptions.CultureInvariant)),
        ("VisitDetail", new Regex(@"\bVisitDetail\b", RegexOptions.CultureInvariant)),
        ("WebDemo", new Regex(@"\bWebDemo\b", RegexOptions.CultureInvariant)),
        ("HIS.Portal.App", new Regex(@"HIS\.Portal\.App", RegexOptions.CultureInvariant)),
        ("HIS.Portal.Modules", new Regex(@"HIS\.Portal\.Modules", RegexOptions.CultureInvariant)),
        ("HIS.Plugins", new Regex(@"HIS\.Plugins", RegexOptions.CultureInvariant)),
        ("门诊", new Regex("门诊", RegexOptions.CultureInvariant)),
        ("患者", new Regex("患者", RegexOptions.CultureInvariant)),
        ("接诊", new Regex("接诊", RegexOptions.CultureInvariant)),
        ("就诊", new Regex("就诊", RegexOptions.CultureInvariant)),
        ("临床", new Regex("临床", RegexOptions.CultureInvariant)),
        ("医生", new Regex("医生", RegexOptions.CultureInvariant)),
    ];

    private static readonly Dictionary<string, HashSet<string>> Whitelist = new(StringComparer.OrdinalIgnoreCase)
    {
        // Keep this empty unless a reviewed, exact file/pattern exception is required.
    };

    public static GateReport Run(GateContext context)
    {
        var findings = new List<GateFinding>();
        var notes = new List<string>();
        var root = context.Root;
        var scannedFiles = 0;

        foreach (var relativeDirectory in ProductionDirectories)
        {
            var directory = Path.Combine(root, relativeDirectory);
            if (!Directory.Exists(directory))
                continue;

            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                         .Where(path => ScannedExtensions.Contains(Path.GetExtension(path)))
                         .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                if (HasIgnoredSegment(file))
                    continue;

                scannedFiles++;
                var relativePath = Path.GetRelativePath(root, file);
                var lineNumber = 0;
                foreach (var line in File.ReadLines(file))
                {
                    lineNumber++;
                    foreach (var (name, pattern) in ForbiddenPatterns)
                    {
                        if (!pattern.IsMatch(line))
                            continue;
                        if (IsWhitelisted(relativePath, name))
                            continue;

                        findings.Add(new GateFinding(
                            "ForbiddenBusinessString",
                            $"{relativePath}:{lineNumber} [{name}] {line.Trim()}"));
                        if (findings.Count >= 100)
                            break;
                    }

                    if (findings.Count >= 100)
                        break;
                }

                if (findings.Count >= 100)
                    break;
            }

            if (findings.Count >= 100)
                break;
        }

        if (scannedFiles == 0)
            findings.Add(new GateFinding("ProductionSourcesMissing", $"No production source files under {root}."));

        notes.Add($"scannedFiles={scannedFiles}; whitelistEntries={Whitelist.Count}");
        return GateOutput.Report("G4", context, findings, notes);
    }

    private static bool HasIgnoredSegment(string path)
    {
        var segments = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return segments.Any(segment =>
            segment.Equals("bin", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("obj", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsWhitelisted(string relativePath, string patternName) =>
        Whitelist.TryGetValue(relativePath, out var patterns) && patterns.Contains(patternName);
}
