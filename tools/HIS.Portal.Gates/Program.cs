using HIS.Portal.Gates;

var arguments = args;
if (arguments.Length == 0)
{
    PrintUsage();
    return 2;
}

var gateName = arguments[0].Trim().ToUpperInvariant();
if (gateName is "DG1" or "DG-1")
    gateName = "DG-1";

if (gateName is not ("G1" or "G2" or "G3" or "G4" or "G5" or "DG-1" or "ALL"))
{
    Console.Error.WriteLine($"Unknown gate: {arguments[0]}");
    PrintUsage();
    return 2;
}

var root = Directory.GetCurrentDirectory();
string? artifacts = null;
string? assemblies = null;
string? publish = null;
string? design = null;
string? json = null;
var projects = new List<string>();

for (var i = 1; i < arguments.Length; i++)
{
    var option = arguments[i];
    switch (option)
    {
        case "--root":
            if (!TakeValue(arguments, ref i, out var rootValue))
                return UsageError("--root requires a value.");
            root = Path.GetFullPath(rootValue);
            break;
        case "--artifacts":
            if (!TakeValue(arguments, ref i, out var artifactsValue))
                return UsageError("--artifacts requires a value.");
            artifacts = Path.GetFullPath(artifactsValue);
            break;
        case "--assemblies":
            if (!TakeValue(arguments, ref i, out var assembliesValue))
                return UsageError("--assemblies requires a value.");
            assemblies = Path.GetFullPath(assembliesValue);
            break;
        case "--publish":
            if (!TakeValue(arguments, ref i, out var publishValue))
                return UsageError("--publish requires a value.");
            publish = Path.GetFullPath(publishValue);
            break;
        case "--design":
            if (!TakeValue(arguments, ref i, out var designValue))
                return UsageError("--design requires a value.");
            design = Path.GetFullPath(designValue);
            break;
        case "--json":
            if (!TakeValue(arguments, ref i, out var jsonValue))
                return UsageError("--json requires a value.");
            json = Path.GetFullPath(jsonValue);
            break;
        case "--project":
            if (!TakeValue(arguments, ref i, out var projectValue))
                return UsageError("--project requires a value.");
            projects.Add(Path.GetFullPath(projectValue, root));
            break;
        default:
            return UsageError($"Unknown option: {option}");
    }
}

var context = new GateContext
{
    Root = root,
    Artifacts = artifacts,
    Assemblies = assemblies,
    Publish = publish,
    Design = design,
    Projects = projects,
    JsonPath = json,
};

try
{
    if (gateName == "ALL")
    {
        var reports = new List<GateReport>
        {
            ProjectDependencyGate.Run(context),
            MetadataGate.RunG2(context),
            MetadataGate.RunG3(context),
            SourceStringGate.Run(context),
            PublishGate.Run(context),
            DesignTaskGraphGate.Run(context),
        };

        foreach (var report in reports)
            GateOutput.Print(report);

        var passed = reports.All(report => report.Passed);
        Console.WriteLine($"ALL: {(passed ? "PASS" : "FAIL")}");
        if (json is not null)
        {
            var directory = Path.GetDirectoryName(json);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            File.WriteAllText(
                json,
                System.Text.Json.JsonSerializer.Serialize(
                    new { Passed = passed, Reports = reports },
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }

        return passed ? 0 : 1;
    }

    var single = gateName switch
    {
        "G1" => ProjectDependencyGate.Run(context),
        "G2" => MetadataGate.RunG2(context),
        "G3" => MetadataGate.RunG3(context),
        "G4" => SourceStringGate.Run(context),
        "G5" => PublishGate.Run(context),
        "DG-1" => DesignTaskGraphGate.Run(context),
        _ => throw new InvalidOperationException(gateName),
    };

    GateOutput.Print(single);
    if (json is not null)
        GateOutput.WriteJson(single, json);
    return single.Passed ? 0 : 1;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"{gateName}: ERROR {ex.GetBaseException()}");
    return 2;
}

static bool TakeValue(string[] arguments, ref int index, out string value)
{
    if (index + 1 < arguments.Length && !arguments[index + 1].StartsWith("--", StringComparison.Ordinal))
    {
        value = arguments[++index];
        return true;
    }

    value = string.Empty;
    return false;
}

static int UsageError(string message)
{
    Console.Error.WriteLine(message);
    PrintUsage();
    return 2;
}

static void PrintUsage()
{
    Console.Error.WriteLine(
        """
        HIS.Portal S0 gates
          HIS.Portal.Gates <G1|G2|G3|G4|G5|DG-1|ALL> [options]

          --root <dir>          repository root (default: current directory)
          --artifacts <dir>     artifacts root containing project.assets.json (G1)
          --assemblies <dir>    compiled assembly directory (G2/G3; default: --publish)
          --publish <dir>       real Host publish directory (G5, G2/G3 default)
          --design <file>       implementation design markdown (DG-1)
          --project <csproj>    explicit project for a G1 negative sample (repeatable)
          --json <file>         write a machine-readable report

        Exit codes: 0 pass, 1 gate violation, 2 usage/IO error.
        """);
}
