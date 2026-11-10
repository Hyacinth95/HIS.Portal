using Plan1.C.Store;
using System.Text.Json;

namespace Plan1.C.Harness;

internal static class Program
{
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0)
            {
                PrintUsage();
                return 2;
            }

            return args[0].ToLowerInvariant() switch
            {
                "run-all" => RunAll(args),
                "t10-run" => RunT10(args),
                "update" => ChildCommands.Update(args),
                "recover" => ChildCommands.Recover(args),
                "status" => ChildCommands.Status(args),
                "probe" => ChildCommands.Probe(args),
                "init" => ChildCommands.Init(args),
                "t10-update" => ChildCommands.T10Update(args),
                "t10-recover" => ChildCommands.T10Recover(args),
                "t10-status" => ChildCommands.T10Status(args),
                _ => Unknown(args[0]),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return Plan1ExitCodes.Unhandled;
        }
    }

    private static int RunAll(string[] args)
    {        var options = Options.Parse(args, 1);
        var context = HarnessFactory.Build(options);
        var started = DateTime.UtcNow;

        Console.WriteLine($"PLAN-1-C harness run {context.RunId}");
        Console.WriteLine($"lab={context.LabRoot}");
        Console.WriteLine($"evidence={context.EvidenceRoot}");
        Console.WriteLine($"results={context.ResultsPath}");

        var environment = EnvironmentProbe.Capture(context.CanonicalStore, context.EvidenceRoot, context.LabRoot);
        ResultWriter.WriteJson(Path.Combine(context.EvidenceRoot, "environment.json"), environment);

        var runner = new ScenarioRunner(context);
        var checks = runner.RunAll();
        var completed = DateTime.UtcNow;

        ResultWriter.Write(context, environment, checks, started, completed);

        Console.WriteLine();
        Console.WriteLine("id   status  detail");
        foreach (var check in checks)
        {
            Console.WriteLine($"{check.Id,-4} {check.Status,-7} {Truncate(check.Detail, 220)}");
        }

        var pass = checks.Count(c => c.Status == "PASS");
        var fail = checks.Count(c => c.Status == "FAIL");
        var blocked = checks.Count(c => c.Status == "BLOCKED");
        Console.WriteLine();
        Console.WriteLine($"SUMMARY pass={pass} fail={fail} blocked={blocked} total={checks.Count}");
        Console.WriteLine($"duration={Math.Round((completed - started).TotalSeconds, 1)}s");
        Console.WriteLine($"evidence={context.EvidenceRoot}");
        Console.WriteLine($"results={context.ResultsPath}");

        return fail == 0 && blocked == 0 ? 0 : 2;
    }

    private static string Truncate(string value, int length) =>
        value.Length <= length ? value : value[..length] + "...";

    private static int RunT10(string[] args)
    {
        var options = Options.Parse(args, 1);
        var context = HarnessFactory.Build(options);
        var started = DateTime.UtcNow;
        var environment = EnvironmentProbe.Capture(context.CanonicalStore, context.EvidenceRoot, context.LabRoot);
        ResultWriter.WriteJson(Path.Combine(context.EvidenceRoot, "environment.json"), environment);

        var runner = new T10ScenarioRunner(context);
        var checks = runner.RunAll();
        var completed = DateTime.UtcNow;

        object? regression = null;
        var regressionPath = options.Get("regression-results");
        if (!string.IsNullOrEmpty(regressionPath) && File.Exists(regressionPath))
        {
            try
            {
                regression = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(regressionPath));
            }
            catch (JsonException)
            {
                regression = new { error = "regression result is not valid JSON", path = regressionPath };
            }
        }

        var pass = checks.Count(c => c.Status == "PASS");
        var fail = checks.Count(c => c.Status == "FAIL");
        var blocked = checks.Count(c => c.Status == "BLOCKED");
        var document = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["workstream"] = "C-T10",
            ["generatedAt"] = completed.ToString("o"),
            ["runId"] = context.RunId,
            ["environment"] = environment,
            ["summary"] = new Dictionary<string, object?>
            {
                ["pass"] = pass,
                ["fail"] = fail,
                ["blocked"] = blocked,
                ["total"] = checks.Count,
            },
            ["checks"] = checks.Select(check => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = check.Id,
                ["title"] = check.Title,
                ["status"] = check.Status,
                ["detail"] = check.Detail,
                ["evidence"] = check.Evidence,
            }).ToList(),
            ["regression"] = regression,
            ["limitations"] = T10ScenarioRunner.Limitations,
            ["durationSeconds"] = Math.Round((completed - started).TotalSeconds, 1),
            ["evidenceRoot"] = context.EvidenceRoot,
        };

        ResultWriter.WriteJson(context.ResultsPath, document);
        ResultWriter.WriteJson(Path.Combine(context.EvidenceRoot, "t10-summary.json"), document);

        Console.WriteLine();
        Console.WriteLine("id   status  detail");
        foreach (var check in checks)
        {
            Console.WriteLine($"{check.Id,-12} {check.Status,-7} {Truncate(check.Detail, 220)}");
        }

        Console.WriteLine();
        Console.WriteLine($"SUMMARY pass={pass} fail={fail} blocked={blocked} total={checks.Count}");
        Console.WriteLine($"duration={Math.Round((completed - started).TotalSeconds, 1)}s");
        Console.WriteLine($"evidence={context.EvidenceRoot}");
        Console.WriteLine($"results={context.ResultsPath}");
        return fail == 0 && blocked == 0 ? 0 : 2;
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"unknown command '{command}'");
        PrintUsage();
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            PLAN-1-C synthetic persistence/concurrency experiment
            Usage:
              Plan1.C.Harness run-all [--results <C.json>] [--evidence-root <dir>] [--lab-root <dir>]
                                      [--run-id <id>] [--dotnet-exe <path>]
              Plan1.C.Harness update   --store <root> --plugin <id> --version <ver>
                                      [--payload <text>] [--routes r1,r2] [--dep id:majors:min]
                                      [--health-fail] [--lock-timeout-ms N] [--graph-gate-timeout-ms N]
                                      [--hold-lock-ms N] [--notify-file <path>] [--start-file <path>]
                                      [--fault <intent|trial|replace|rollback|cleanup>] [--fault-dir <dir>]
                                      [--report <path>]
              Plan1.C.Harness recover  --store <root> --plugin <id> [--lock-timeout-ms N] [--report <path>]
              Plan1.C.Harness status   --store <root> --plugin <id> [--report <path>]
              Plan1.C.Harness init     --store <root>
              Plan1.C.Harness probe    [--store <root>] [--evidence-root <dir>] [--report <path>]
            """);
    }
}
