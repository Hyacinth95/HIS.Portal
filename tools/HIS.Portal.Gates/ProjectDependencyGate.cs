using System.Text.Json;
using System.Xml.Linq;

namespace HIS.Portal.Gates;

/// <summary>
/// G1: production project references and the exact project.assets.json files produced for this
/// build must not reach the M1 app, tests, fixtures, experiments, plugins, or data-access
/// packages. Assets are bound by restore.projectPath, not by a recursively found project name,
/// so a stale same-name assets file cannot mask the current project.
/// </summary>
public static class ProjectDependencyGate
{
    private static readonly Dictionary<string, string[]> ExpectedProjects = new(StringComparer.OrdinalIgnoreCase)
    {
        ["HIS.Portal.SDK"] = ["src/HIS.Portal.SDK/HIS.Portal.SDK.csproj"],
        ["HIS.Portal.SDK.Packaging"] = ["src/HIS.Portal.SDK.Packaging/HIS.Portal.SDK.Packaging.csproj"],
        ["HIS.Portal.UI.Avalonia"] = ["src/HIS.Portal.UI.Avalonia/HIS.Portal.UI.Avalonia.csproj"],
        ["HIS.Portal.State"] = ["src/HIS.Portal.State/HIS.Portal.State.csproj"],
        ["HIS.Portal.Packaging"] = ["src/HIS.Portal.Packaging/HIS.Portal.Packaging.csproj"],
        ["HIS.Portal.Updater"] = ["src/HIS.Portal.Updater/HIS.Portal.Updater.csproj"],
        ["HIS.Portal.Runtime"] = ["src/HIS.Portal.Runtime/HIS.Portal.Runtime.csproj"],
        ["HIS.Portal.Host"] = ["src/HIS.Portal.Host/HIS.Portal.Host.csproj"],
    };

    private static readonly Dictionary<string, string[]> AllowedProjectReferences = new(StringComparer.OrdinalIgnoreCase)
    {
        ["HIS.Portal.SDK"] = [],
        ["HIS.Portal.SDK.Packaging"] = ["HIS.Portal.SDK"],
        ["HIS.Portal.UI.Avalonia"] = ["HIS.Portal.SDK"],
        ["HIS.Portal.State"] = ["HIS.Portal.SDK.Packaging"],
        ["HIS.Portal.Packaging"] = ["HIS.Portal.SDK", "HIS.Portal.SDK.Packaging"],
        ["HIS.Portal.Updater"] = ["HIS.Portal.SDK", "HIS.Portal.SDK.Packaging", "HIS.Portal.State", "HIS.Portal.Packaging"],
        ["HIS.Portal.Runtime"] = ["HIS.Portal.SDK", "HIS.Portal.SDK.Packaging", "HIS.Portal.State"],
        ["HIS.Portal.Host"] = ["HIS.Portal.SDK", "HIS.Portal.UI.Avalonia", "HIS.Portal.Runtime", "HIS.Portal.Updater", "AvaloniaFluentUI"],
    };

    private static readonly string[] ForbiddenPackagePrefixes =
    [
        "oracle",
        "npgsql",
        "microsoft.data.sqlclient",
        "system.data.sqlclient",
        "microsoft.entityframeworkcore",
        "entityframework",
        "his.portal.app",
        "his.plugins",
        "his.portal.modules",
        "his.portal.fixtures",
        "his.portal.tests",
    ];

    public static GateReport Run(GateContext context)
    {
        var findings = new List<GateFinding>();
        var notes = new List<string>();
        var projects = ResolveProjects(context, findings);

        foreach (var projectPath in projects)
        {
            if (!File.Exists(projectPath))
            {
                findings.Add(new GateFinding("ProjectMissing", projectPath));
                continue;
            }

            InspectProject(context, projectPath, findings);
        }

        InspectAssets(context, projects, findings, notes);
        return GateOutput.Report("G1", context, findings, notes);
    }

    private static IReadOnlyList<string> ResolveProjects(GateContext context, ICollection<GateFinding> findings)
    {
        if (context.Projects.Count > 0)
            return context.Projects.Select(context.Resolve).ToArray();

        var projects = new List<string>();
        foreach (var (name, relativePaths) in ExpectedProjects)
        {
            var fullPath = context.Resolve(relativePaths[0]);
            if (!File.Exists(fullPath))
                findings.Add(new GateFinding("ExpectedProjectMissing", $"{name}: {fullPath}"));
            else
                projects.Add(fullPath);
        }

        return projects;
    }

    private static void InspectProject(
        GateContext context,
        string projectPath,
        ICollection<GateFinding> findings)
    {
        XDocument document;
        try
        {
            document = XDocument.Load(projectPath);
        }
        catch (Exception ex)
        {
            findings.Add(new GateFinding("ProjectUnreadable", $"{projectPath}: {ex.GetBaseException().Message}"));
            return;
        }

        var projectName = Path.GetFileNameWithoutExtension(projectPath);
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        var allowed = AllowedProjectReferences.GetValueOrDefault(projectName, []);
        var allowedSet = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);

        foreach (var reference in document.Descendants().Where(element => element.Name.LocalName == "ProjectReference"))
        {
            var include = reference.Attribute("Include")?.Value;
            if (string.IsNullOrWhiteSpace(include))
                continue;

            var referencedPath = Path.GetFullPath(Path.Combine(projectDirectory, include));
            var referencedName = Path.GetFileNameWithoutExtension(referencedPath);

            if (IsForbiddenPath(referencedPath))
                findings.Add(new GateFinding(
                    "ForbiddenProjectReference",
                    $"{projectPath} -> {include} ({referencedPath})"));

            if (referencedName.Equals("HIS.Portal.Gates", StringComparison.OrdinalIgnoreCase))
            {
                // The only permitted edge is Host -> tools/HIS.Portal.Gates with build-only
                // metadata. It must never become a production/runtime reference.
                if (!IsValidGateEdge(context.Root, projectPath, referencedPath, reference, findings))
                    continue;
                continue;
            }

            if (!allowedSet.Contains(referencedName))
                findings.Add(new GateFinding(
                    "UnexpectedProjectReference",
                    $"{projectName} -> {referencedName} is outside the S0 dependency table."));
        }

        foreach (var package in document.Descendants().Where(element => element.Name.LocalName == "PackageReference"))
        {
            var include = package.Attribute("Include")?.Value;
            if (string.IsNullOrWhiteSpace(include))
                continue;

            if (IsForbiddenPackage(include))
                findings.Add(new GateFinding("ForbiddenPackageReference", $"{projectPath} -> {include}"));
        }
    }

    private static bool IsValidGateEdge(
        string root,
        string projectPath,
        string referencedPath,
        XElement reference,
        ICollection<GateFinding> findings)
    {
        var projectName = Path.GetFileNameWithoutExtension(projectPath);
        var expectedPath = NormalizeProjectPath(
            Path.Combine(root, "tools", "HIS.Portal.Gates", "HIS.Portal.Gates.csproj"));

        if (!projectName.Equals("HIS.Portal.Host", StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(new GateFinding(
                "GateReferenceOnlyFromHost",
                $"{projectPath} references {referencedPath}; only Host may have the build-only Gates edge."));
            return false;
        }

        if (!string.Equals(NormalizeProjectPath(referencedPath), expectedPath, StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(new GateFinding(
                "GateReferencePathInvalid",
                $"{projectPath} -> {referencedPath}; expected {expectedPath}."));
            return false;
        }

        var referenceOutput = reference.Attribute("ReferenceOutputAssembly")?.Value;
        var privateCopy = reference.Attribute("Private")?.Value;
        var privateAssets = reference.Attribute("PrivateAssets")?.Value;
        var excludeAssets = reference.Attribute("ExcludeAssets")?.Value;
        if (!string.Equals(referenceOutput, "false", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(privateCopy, "false", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(privateAssets, "all", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(excludeAssets, "all", StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(new GateFinding(
                "GateReferenceMetadataInvalid",
                $"{projectPath} -> Gates requires ReferenceOutputAssembly=false, Private=false, PrivateAssets=all, ExcludeAssets=all."));
            return false;
        }

        return true;
    }

    private static void InspectAssets(
        GateContext context,
        IReadOnlyList<string> projects,
        ICollection<GateFinding> findings,
        ICollection<string> notes)
    {
        if (string.IsNullOrWhiteSpace(context.Artifacts) || !Directory.Exists(context.Artifacts))
        {
            findings.Add(new GateFinding(
                "ArtifactsMissing",
                $"Artifacts directory is required for project.assets.json inspection: {context.Artifacts}"));
            return;
        }

        var records = new List<AssetRecord>();
        foreach (var assetsPath in Directory.EnumerateFiles(context.Artifacts, "project.assets.json", SearchOption.AllDirectories))
        {
            try
            {
                records.Add(ReadAssetRecord(assetsPath));
            }
            catch (Exception ex)
            {
                findings.Add(new GateFinding(
                    "AssetsUnreadable",
                    $"{assetsPath}: {ex.GetBaseException().Message}"));
            }
        }

        foreach (var duplicate in records
                     .GroupBy(record => record.ProjectPath, StringComparer.OrdinalIgnoreCase)
                     .Where(group => group.Count() > 1))
        {
            findings.Add(new GateFinding(
                "DuplicateAssetsForProject",
                $"{duplicate.Key}: {string.Join(", ", duplicate.Select(record => record.AssetsPath))}"));
        }

        foreach (var duplicate in records
                     .GroupBy(record => record.ProjectName, StringComparer.OrdinalIgnoreCase)
                     .Where(group => group.Count() > 1))
        {
            findings.Add(new GateFinding(
                "SameNameAssetsOverride",
                $"{duplicate.Key}: {string.Join(", ", duplicate.Select(record => record.AssetsPath))}"));
        }

        foreach (var projectPath in projects)
        {
            var expectedName = Path.GetFileNameWithoutExtension(projectPath);
            var expectedPath = NormalizeProjectPath(projectPath);
            var matches = records
                .Where(record => string.Equals(record.ProjectPath, expectedPath, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            if (matches.Length == 0)
            {
                findings.Add(new GateFinding(
                    "AssetsMissingForProject",
                    $"{expectedName}: no project.assets.json with restore.projectPath={expectedPath} under {context.Artifacts}"));
                continue;
            }

            if (matches.Length > 1)
            {
                findings.Add(new GateFinding(
                    "DuplicateAssetsForProject",
                    $"{expectedName}: {string.Join(", ", matches.Select(record => record.AssetsPath))}"));
                continue;
            }

            var record = matches[0];
            if (!string.Equals(record.ProjectName, expectedName, StringComparison.OrdinalIgnoreCase))
            {
                findings.Add(new GateFinding(
                    "ProjectNameMismatch",
                    $"{record.AssetsPath}: restore.projectName={record.ProjectName}, expected {expectedName}"));
            }

            if (!record.HasTargets || !record.HasLibraries || !record.HasFrameworks)
            {
                findings.Add(new GateFinding(
                    "AssetsIncomplete",
                    $"{record.AssetsPath}: targets/libraries/frameworks must be present and non-empty."));
            }

            try
            {
                InspectAssetsFile(expectedName, record.AssetsPath, findings);
            }
            catch (Exception ex)
            {
                findings.Add(new GateFinding(
                    "AssetsUnreadable",
                    $"{expectedName} ({record.AssetsPath}): {ex.GetBaseException().Message}"));
            }
        }

        notes.Add($"assetsFiles={records.Count}; assetsDirectory={context.Artifacts}");
    }

    private static AssetRecord ReadAssetRecord(string assetsPath)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(assetsPath));
        var root = document.RootElement;
        if (!root.TryGetProperty("project", out var project)
            || !project.TryGetProperty("restore", out var restore)
            || !restore.TryGetProperty("projectName", out var nameElement)
            || !restore.TryGetProperty("projectPath", out var pathElement))
        {
            throw new InvalidDataException("project.restore.projectName/projectPath is missing.");
        }

        var projectName = nameElement.GetString();
        var projectPath = pathElement.GetString();
        if (string.IsNullOrWhiteSpace(projectName) || string.IsNullOrWhiteSpace(projectPath))
            throw new InvalidDataException("project.restore.projectName/projectPath is empty.");
        if (!Path.IsPathFullyQualified(projectPath))
            throw new InvalidDataException($"project.restore.projectPath is not absolute: {projectPath}");

        var hasTargets = root.TryGetProperty("targets", out var targets)
                         && targets.ValueKind == JsonValueKind.Object
                         && targets.EnumerateObject().Any();
        var hasLibraries = root.TryGetProperty("libraries", out var libraries)
                           && libraries.ValueKind == JsonValueKind.Object;
        var hasFrameworks = project.TryGetProperty("frameworks", out var frameworks)
                            && frameworks.ValueKind == JsonValueKind.Object
                            && frameworks.EnumerateObject().Any();

        return new AssetRecord(
            assetsPath,
            NormalizeProjectPath(projectPath),
            projectName,
            hasTargets,
            hasLibraries,
            hasFrameworks);
    }

    private static void InspectAssetsFile(string projectName, string assetsPath, ICollection<GateFinding> findings)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(assetsPath));
        var root = document.RootElement;

        if (root.TryGetProperty("libraries", out var libraries))
        {
            foreach (var library in libraries.EnumerateObject())
                InspectRestoreKey(projectName, "libraries", library.Name, library.Value, findings);
        }

        if (root.TryGetProperty("targets", out var targets))
        {
            foreach (var target in targets.EnumerateObject())
            {
                if (target.Value.ValueKind != JsonValueKind.Object)
                    continue;

                foreach (var library in target.Value.EnumerateObject())
                    InspectRestoreKey(projectName, "targets", library.Name, library.Value, findings);
            }
        }

        if (root.TryGetProperty("project", out var project)
            && project.TryGetProperty("frameworks", out var frameworks)
            && frameworks.ValueKind == JsonValueKind.Object)
        {
            foreach (var framework in frameworks.EnumerateObject())
            {
                if (framework.Value.TryGetProperty("dependencies", out var dependencies)
                    && dependencies.ValueKind == JsonValueKind.Object)
                {
                    foreach (var dependency in dependencies.EnumerateObject())
                    {
                        if (IsForbiddenPackage(dependency.Name))
                        {
                            findings.Add(new GateFinding(
                                "ForbiddenTransitivePackage",
                                $"{projectName} ({assetsPath}) framework {framework.Name}: {dependency.Name}"));
                        }
                    }
                }
            }
        }
    }

    private static void InspectRestoreKey(
        string projectName,
        string section,
        string key,
        JsonElement value,
        ICollection<GateFinding> findings)
    {
        var packageId = key.Split('/', 2)[0];
        if (IsForbiddenPackage(packageId))
        {
            findings.Add(new GateFinding(
                "ForbiddenTransitivePackage",
                $"{projectName} {section}: {key}"));
        }

        if (value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty("type", out var type)
            && string.Equals(type.GetString(), "project", StringComparison.OrdinalIgnoreCase)
            && IsForbiddenPath(key))
        {
            findings.Add(new GateFinding(
                "ForbiddenTransitiveProject",
                $"{projectName} {section}: {key}"));
        }
    }

    private static string NormalizeProjectPath(string path) =>
        Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool IsForbiddenPath(string path)
    {
        var normalized = path.Replace('/', '\\');
        var segments = normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => segment.Equals("plugins", StringComparison.OrdinalIgnoreCase)
                                    || segment.Equals("tests", StringComparison.OrdinalIgnoreCase)
                                    || segment.Equals("experiments", StringComparison.OrdinalIgnoreCase)
                                    || segment.Equals("fixtures", StringComparison.OrdinalIgnoreCase)))
            return true;

        var fileName = Path.GetFileNameWithoutExtension(normalized);
        return fileName.Equals("HIS.Portal.App", StringComparison.OrdinalIgnoreCase)
               || fileName.StartsWith("HIS.Plugins.", StringComparison.OrdinalIgnoreCase)
               || fileName.StartsWith("HIS.Portal.Tests", StringComparison.OrdinalIgnoreCase)
               || fileName.StartsWith("HIS.Portal.Fixtures", StringComparison.OrdinalIgnoreCase)
               || fileName.StartsWith("HIS.Portal.Modules", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsForbiddenPackage(string packageId)
    {
        var normalized = packageId.Trim().ToLowerInvariant();
        return ForbiddenPackagePrefixes.Any(prefix =>
            normalized.Equals(prefix, StringComparison.Ordinal)
            || normalized.StartsWith(prefix + ".", StringComparison.Ordinal)
            || normalized.StartsWith(prefix + "/", StringComparison.Ordinal));
    }

    private sealed record AssetRecord(
        string AssetsPath,
        string ProjectPath,
        string ProjectName,
        bool HasTargets,
        bool HasLibraries,
        bool HasFrameworks);
}
