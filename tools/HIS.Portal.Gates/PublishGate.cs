using System.Text.RegularExpressions;

namespace HIS.Portal.Gates;

/// <summary>
/// G5 checks a real Host publish directory. It rejects M1, tests, fixtures, experiments, plugins
/// and business assemblies/files; it also requires the Host apphost to be present.
/// </summary>
public static class PublishGate
{
    private static readonly string[] ForbiddenDirectories =
    [
        "plugins",
        "tests",
        "test",
        "fixtures",
        "experiments",
    ];

    private static readonly string[] ForbiddenFilePrefixes =
    [
        "HIS.Portal.App",
        "HIS.Portal.Tests",
        "HIS.Portal.Fixtures",
        "HIS.Plugins.",
        "HIS.Portal.Modules",
        "HIS.Portal.Contracts",
        "HIS.Portal.Gates",
        "DemoModuleFactory",
        "VisitRecord",
        "PageKind",
    ];

    private static readonly Regex ForbiddenDependencyName = new(
        @"HIS\.Portal\.App|HIS\.Portal\.Tests|HIS\.Portal\.Fixtures|HIS\.Plugins\.|HIS\.Portal\.Modules|HIS\.Portal\.Contracts|HIS\.Portal\.Gates|DemoModuleFactory|VisitRecord|PageKind",
        RegexOptions.CultureInvariant);

    public static GateReport Run(GateContext context)
    {
        var findings = new List<GateFinding>();
        var notes = new List<string>();
        var publish = context.Publish;
        if (string.IsNullOrWhiteSpace(publish) || !Directory.Exists(publish))
        {
            findings.Add(new GateFinding("PublishMissing", $"No publish directory: {publish}"));
            return GateOutput.Report("G5", context, findings, notes);
        }

        var hostAppHost = Directory.EnumerateFiles(publish, "HIS.Portal.Host.exe", SearchOption.TopDirectoryOnly)
            .FirstOrDefault();
        if (hostAppHost is null)
            findings.Add(new GateFinding("HostAppHostMissing", $"HIS.Portal.Host.exe not found in {publish}"));

        var files = Directory.EnumerateFiles(publish, "*", SearchOption.AllDirectories).ToArray();
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(publish, file);
            var fileName = Path.GetFileName(file);
            var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            foreach (var directory in segments.Take(segments.Length - 1))
            {
                if (ForbiddenDirectories.Contains(directory, StringComparer.OrdinalIgnoreCase))
                    findings.Add(new GateFinding("ForbiddenPublishDirectory", $"{relative} (directory '{directory}')"));
            }

            if (ForbiddenFilePrefixes.Any(prefix =>
                    fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                findings.Add(new GateFinding("ForbiddenPublishFile", relative));

            if (fileName.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase))
                findings.Add(new GateFinding("ForbiddenPublishPackage", relative));

            if (fileName.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase))
            {
                var text = File.ReadAllText(file);
                var match = ForbiddenDependencyName.Match(text);
                if (match.Success)
                    findings.Add(new GateFinding("ForbiddenDependencyInDepsJson", $"{relative}: {match.Value}"));
            }
        }

        notes.Add($"files={files.Length}; publish={publish}");
        return GateOutput.Report("G5", context, findings, notes);
    }
}
