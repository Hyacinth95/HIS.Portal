using System.Text.Json;

namespace HIS.Portal.Gates;

public sealed record GateFinding(string Code, string Detail);

public sealed record GateReport(
    string Gate,
    bool Passed,
    string Root,
    string? Artifacts,
    string? Assemblies,
    string? Publish,
    string? Design,
    DateTimeOffset GeneratedAtUtc,
    IReadOnlyList<GateFinding> Findings,
    IReadOnlyList<string> Notes);

public sealed class GateContext
{
    public required string Root { get; init; }

    public string? Artifacts { get; init; }

    public string? Assemblies { get; init; }

    public string? Publish { get; init; }

    public string? Design { get; init; }

    public IReadOnlyList<string> Projects { get; init; } = [];

    public string? JsonPath { get; init; }

    public string Resolve(string path) => Path.GetFullPath(path, Root);
}

public static class GateOutput
{
    public static GateReport Report(
        string gate,
        GateContext context,
        IEnumerable<GateFinding> findings,
        IEnumerable<string>? notes = null)
    {
        var findingList = findings.ToArray();
        return new GateReport(
            gate,
            findingList.Length == 0,
            context.Root,
            context.Artifacts,
            context.Assemblies,
            context.Publish,
            context.Design,
            DateTimeOffset.UtcNow,
            findingList,
            notes?.ToArray() ?? []);
    }

    public static void Print(GateReport report)
    {
        Console.WriteLine($"{report.Gate}: {(report.Passed ? "PASS" : "FAIL")}");
        foreach (var note in report.Notes)
            Console.WriteLine($"  note: {note}");
        foreach (var finding in report.Findings)
            Console.WriteLine($"  [FAIL] {finding.Code}: {finding.Detail}");
    }

    public static void WriteJson(GateReport report, string path)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        File.WriteAllText(
            fullPath,
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    }
}
