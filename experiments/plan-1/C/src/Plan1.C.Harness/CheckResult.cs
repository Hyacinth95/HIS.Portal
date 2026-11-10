using Plan1.C.Store;

namespace Plan1.C.Harness;

public sealed class CheckResult
{
    public CheckResult(string id, string title)
    {
        Id = id;
        Title = title;
    }

    public string Id { get; }
    public string Title { get; }
    public string Status { get; private set; } = "PASS";
    public string Detail { get; private set; } = "";
    public string AuthoritativeVersion { get; set; } = "n/a";
    public List<string> Failures { get; } = new();
    public List<string> Notes { get; } = new();
    public List<int> Pids { get; } = new();
    public List<int> ExitCodes { get; } = new();
    public List<object?> JournalTail { get; set; } = new();
    public Dictionary<string, string> Hashes { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, object?> Evidence { get; } = new(StringComparer.Ordinal);

    public void Require(bool condition, string what, string? observed = null)
    {
        if (condition)
        {
            return;
        }

        Failures.Add(observed is null ? what : $"{what} | observed: {observed}");
    }

    public void Fail(string message) => Failures.Add(message);

    public void Note(string text) => Notes.Add(text);

    public void Hash(string name, string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return;
        }

        try
        {
            Hashes[name] = Hashing.Sha256File(path);
        }
        catch (IOException)
        {
        }
    }

    public void Complete(string? passDetail = null)
    {
        Status = Failures.Count == 0 ? "PASS" : "FAIL";
        Detail = Failures.Count == 0
            ? passDetail ?? "all assertions passed"
            : string.Join(" ; ", Failures);

        var evidence = new Dictionary<string, object?>(Evidence, StringComparer.Ordinal)
        {
            ["pids"] = Pids,
            ["exitCodes"] = ExitCodes,
            ["journalTail"] = JournalTail,
            ["authoritativeVersion"] = AuthoritativeVersion,
            ["hashes"] = new Dictionary<string, string>(Hashes, StringComparer.Ordinal),
        };
        if (Notes.Count > 0)
        {
            evidence["notes"] = Notes;
        }

        Evidence.Clear();
        foreach (var (key, value) in evidence)
        {
            Evidence[key] = value;
        }
    }
}
