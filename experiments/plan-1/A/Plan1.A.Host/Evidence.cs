using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Plan1.A.Host;

internal sealed class CheckRecord
{
    public string Id { get; init; } = "";

    public string Title { get; init; } = "";

    public string Status { get; set; } = "BLOCKED";

    public string Detail { get; set; } = "";

    public Dictionary<string, object?> Evidence { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Collects assertions for one check. Failures never throw: the host must finish all checks
/// and write real evidence even when an assertion does not hold.
/// </summary>
internal sealed class CheckScope
{
    private readonly List<string> _failures = new();
    private bool _blocked;
    private bool _failed;

    public CheckScope(string id, string title)
    {
        Record = new CheckRecord { Id = id, Title = title };
    }

    public CheckRecord Record { get; }

    public string? PassDetail { get; set; }

    public int Assertions { get; private set; }

    public void Ev(string key, object? value) => Record.Evidence[key] = value;

    public void Assert(bool condition, string assertion, string? observed = null)
    {
        Assertions++;
        if (condition)
        {
            return;
        }

        var text = assertion + (observed is null ? string.Empty : " [observed: " + observed + "]");
        _failures.Add(text);
        Console.WriteLine("[A]   ASSERT-FAIL " + text);
    }

    public void Block(string reason)
    {
        _blocked = true;
        Record.Status = "BLOCKED";
        Record.Detail = reason;
        Record.Evidence["blockedReason"] = reason;
        Console.WriteLine("[A]   BLOCKED " + reason);
    }

    public void Fail(string reason)
    {
        _failed = true;
        Record.Status = "FAIL";
        Record.Detail = reason;
        Record.Evidence["failureReason"] = reason;
        Console.WriteLine("[A]   FAIL " + reason);
    }

    public void Complete()
    {
        Record.Evidence["assertionCount"] = Assertions;

        if (_blocked)
        {
            Record.Status = "BLOCKED";
            return;
        }

        if (_failed)
        {
            Record.Status = "FAIL";
            return;
        }

        if (_failures.Count > 0)
        {
            Record.Status = "FAIL";
            Record.Detail = "failed assertions (" + _failures.Count + "): " + string.Join(" | ", _failures);
            Record.Evidence["failedAssertions"] = _failures.ToArray();
            return;
        }

        Record.Status = "PASS";
        Record.Detail = PassDetail ?? "all assertions passed";
    }
}

internal static class EvidenceWriter
{
    public static readonly string[] CanonicalOrder =
    {
        "DESKTOP-HOST",
        "TYPE-IDENTITY-DEFAULT",
        "TWO-PLUGIN-VERSIONS",
        "TAB-MOUNT-REMOVE",
        "UNLOAD",
        "PAGE-STATE-AND-SAVE",
        "LEASES",
        "ENTRY-POINTS",
    };

    public static readonly string[] Limitations =
    {
        "ALC is an isolation mechanism for assembly loading, unloading and type identity ONLY. It is not a security sandbox: plugin code runs in-process with full trust and can read/write files, open sockets and call Win32 APIs directly.",
        "The default AssemblyLoadContext cannot unload assemblies and cannot host two versions of the same simple assembly name. That limitation is demonstrated here, not fixed.",
        "A collectible AssemblyLoadContext unloads only when no reference to its objects, types or assemblies survives anywhere in the process. One surviving static/event-bus reference keeps the whole context alive, as the deliberate counterexample shows.",
        "Native-resource leases are synthetic markers in this spike. No real OS handle, certificate store, production service, patient data or production configuration is touched.",
        "Background work is a synthetic 25/40 ms polling loop. No network, database or file-system I/O is performed by the plugins.",
        "Save/draft persistence is simulated in memory through PageSaveGate. No file or database write occurs, so 'draft loss' is measured by a SHA-256 of a synthetic JSON draft, not by real persistence.",
        "The three navigation entry points are simulated in-process calls to the same TryActivate policy. No real menu, shell activation or session-restore integration is implemented.",
        "Only the Win32 desktop backend is exercised. Avalonia.Headless is not used anywhere in this workstream; a headless run produces no HWND, so it could not evidence real visual-tree attach/detach.",
        "A TabControl hosts one selected content at a time. The check records each plugin control as attached while its own tab is selected (and detached after removal), rather than claiming both controls are attached simultaneously.",
        "This is a technical spike, not production code, and its contracts must not be frozen as a production SDK without a separate review.",
    };

    public static string Write(
        string runId,
        HostOptions options,
        IReadOnlyList<CheckRecord> records,
        int exitCode,
        IReadOnlyDictionary<string, object?> extraEnvironment,
        string? fatal)
    {
        var ordered = records
            .OrderBy(r => Array.IndexOf(CanonicalOrder, r.Id) is var index && index >= 0 ? index : 99)
            .ToArray();

        var pass = ordered.Count(r => r.Status == "PASS");
        var fail = ordered.Count(r => r.Status == "FAIL");
        var blocked = ordered.Count(r => r.Status == "BLOCKED");
        var sessionId = Process.GetCurrentProcess().SessionId;
        var avaloniaVersion = typeof(Avalonia.Application).Assembly.GetName().Version?.ToString() ?? "<unknown>";

        var environment = new Dictionary<string, object?>
        {
            ["os"] = RuntimeInformation.OSDescription,
            ["osVersion"] = Environment.OSVersion.VersionString,
            ["sessionId"] = sessionId,
            ["dotnet"] = RuntimeInformation.FrameworkDescription,
            ["dotnetVersion"] = Environment.Version.ToString(),
            ["avalonia"] = "12.1.2",
            ["avaloniaAssemblyVersion"] = avaloniaVersion,
            ["architecture"] = RuntimeInformation.ProcessArchitecture.ToString(),
            ["processId"] = Environment.ProcessId,
            ["commandLine"] = Environment.CommandLine,
            ["userInteractive"] = Environment.UserInteractive,
            ["alphaBundle"] = options.AlphaBundle,
            ["betaBundle"] = options.BetaBundle,
        };

        foreach (var pair in extraEnvironment)
        {
            environment[pair.Key] = pair.Value;
        }

        var root = new Dictionary<string, object?>
        {
            ["workstream"] = "A",
            ["generatedAt"] = DateTimeOffset.Now.ToString("O"),
            ["runId"] = runId,
            ["environment"] = environment,
            ["summary"] = new Dictionary<string, object?>
            {
                ["pass"] = pass,
                ["fail"] = fail,
                ["blocked"] = blocked,
                ["exitCode"] = exitCode,
            },
            ["checks"] = ordered.Select(r => new Dictionary<string, object?>
            {
                ["id"] = r.Id,
                ["title"] = r.Title,
                ["status"] = r.Status,
                ["detail"] = r.Detail,
                ["evidence"] = r.Evidence,
            }).ToArray(),
            ["limitations"] = Limitations,
            ["rawHostJsonPath"] = options.EvidencePath,
            ["hostLogNote"] = "The full host stdout/stderr transcript is written by run.ps1 under D:\\HIS.Portal-Plan1-Lab\\logs\\A-*.log and the raw stdout/stderr files under D:\\HIS.Portal-Plan1-Lab\\A\\artifacts\\.",
        };

        if (fatal is not null)
        {
            root["fatal"] = fatal;
        }

        var json = JsonSerializer.Serialize(root, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        });

        var directory = Path.GetDirectoryName(Path.GetFullPath(options.EvidencePath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(options.EvidencePath, json + Environment.NewLine, new UTF8Encoding(false));
        return options.EvidencePath;
    }

    public static string WriteFatal(HostOptions options, string runId, Exception exception)
    {
        var record = new CheckRecord
        {
            Id = "HOST-CRASH",
            Title = "Host crashed before completing the scenario",
            Status = "FAIL",
            Detail = exception.GetType().FullName + ": " + exception.Message,
        };
        record.Evidence["exception"] = exception.ToString();
        return Write(runId, options, new[] { record }, 3, new Dictionary<string, object?>(), exception.ToString());
    }
}
