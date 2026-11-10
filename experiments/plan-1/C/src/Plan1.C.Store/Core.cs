using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Plan1.C.Store;

/// <summary>JSON settings shared by every artifact written by the experiment.</summary>
public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Indented = Create(true);
    public static readonly JsonSerializerOptions Compact = Create(false);

    private static JsonSerializerOptions Create(bool indented)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = indented,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    public static string Serialize<T>(T value, bool indented = true) =>
        JsonSerializer.Serialize(value, indented ? Indented : Compact);

    public static T Deserialize<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, Indented)
        ?? throw new JsonException($"Deserialized document was null for type {typeof(T).Name}");
}

public static class Hashing
{
    public static string Sha256Hex(byte[] data) => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(data));

    public static string Sha256Hex(string text) => Sha256Hex(Encoding.UTF8.GetBytes(text));

    public static string Sha256File(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Sha256Hex(SHA256.HashData(stream));
    }
}

public static class Clock
{
    public static string NowUtc() => DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
}

/// <summary>Thrown when the authoritative pointer or its snapshot cannot be verified.</summary>
public sealed class StoreCorruptionException : Exception
{
    public StoreCorruptionException(string code, string detail) : base($"{code}: {detail}")
    {
        Code = code;
        Detail = detail;
    }

    public string Code { get; }
    public string Detail { get; }
}

public sealed class JournalCorruptException : Exception
{
    public JournalCorruptException(string detail) : base(detail) => Detail = detail;
    public string Detail { get; }
}

public static class Canonical
{
    private const string Sep = "\u001F";

    private static string Clean(string value) =>
        value.Replace(Sep, " ", StringComparison.Ordinal)
             .Replace("\r", " ", StringComparison.Ordinal)
             .Replace("\n", " ", StringComparison.Ordinal);

    /// <summary>Canonical material covered by a snapshot content hash.</summary>
    public static string SnapshotMaterial(SnapshotRecord snapshot)
    {
        var dependencies = snapshot.DependsOn
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair =>
                $"{Clean(pair.Key)}={string.Join(",", pair.Value.CompatibleMajors.OrderBy(major => major))}" +
                $"@{Clean(pair.Value.MinVersion)}");
        var routes = snapshot.Routes
            .Select(Clean)
            .OrderBy(route => route, StringComparer.Ordinal);

        return string.Join(Sep,
            "snapshot-v1",
            snapshot.Schema.ToString(CultureInfo.InvariantCulture),
            Clean(snapshot.PluginId),
            snapshot.Generation.ToString(CultureInfo.InvariantCulture),
            Clean(snapshot.Version),
            Clean(snapshot.Payload),
            "deps:" + string.Join(";", dependencies),
            "routes:" + string.Join(";", routes),
            Clean(snapshot.CreatedAtUtc));
    }

    /// <summary>Canonical material covered by the pointer hash (no self reference).</summary>
    public static string PointerMaterial(PointerRecord pointer) =>
        string.Join(Sep,
            "pointer-v1",
            pointer.Schema.ToString(CultureInfo.InvariantCulture),
            Clean(pointer.PluginId),
            pointer.Generation.ToString(CultureInfo.InvariantCulture),
            Clean(pointer.Version),
            Clean(pointer.SnapshotFile),
            Clean(pointer.SnapshotContentHash),
            Clean(pointer.SnapshotFileSha256),
            Clean(pointer.TxnId),
            Clean(pointer.CommittedAtUtc));

    public static string ComputeSnapshotContentHash(SnapshotRecord snapshot) =>
        Hashing.Sha256Hex(SnapshotMaterial(snapshot));

    public static string ComputePointerHash(PointerRecord pointer) =>
        Hashing.Sha256Hex(PointerMaterial(pointer));

    /// <summary>Canonical material covered by the authoritative readiness record.</summary>
    public static string ReadinessMaterial(ReadinessRecord readiness) =>
        string.Join(Sep,
            "readiness-v1",
            readiness.Schema.ToString(CultureInfo.InvariantCulture),
            Clean(readiness.PluginId),
            readiness.Generation.ToString(CultureInfo.InvariantCulture),
            Clean(readiness.Version),
            Clean(readiness.SnapshotContentHash),
            readiness.ServiceReady ? "ready" : "not-ready",
            Clean(readiness.TxnId),
            Clean(readiness.UpdatedAtUtc));

    public static string ComputeReadinessHash(ReadinessRecord readiness) =>
        Hashing.Sha256Hex(ReadinessMaterial(readiness));
}

public sealed class DependencyConstraint
{
    public List<int> CompatibleMajors { get; set; } = new();
    public string MinVersion { get; set; } = "0.0.0";

    public override string ToString() =>
        $"[compatibleMajors:{string.Join(",", CompatibleMajors)} min:{MinVersion}]";
}

public sealed class SnapshotRecord
{
    public int Schema { get; set; } = 1;
    public string PluginId { get; set; } = "";
    public int Generation { get; set; }
    public string Version { get; set; } = "";
    public string Payload { get; set; } = "";
    public Dictionary<string, DependencyConstraint> DependsOn { get; set; } = new(StringComparer.Ordinal);
    public List<string> Routes { get; set; } = new();
    public string CreatedAtUtc { get; set; } = "";
    public string ContentHash { get; set; } = "";
}

public sealed class PointerRecord
{
    public int Schema { get; set; } = 1;
    public string PluginId { get; set; } = "";
    public int Generation { get; set; }
    public string Version { get; set; } = "";
    public string SnapshotFile { get; set; } = "";
    public string SnapshotContentHash { get; set; } = "";
    public string SnapshotFileSha256 { get; set; } = "";
    public string TxnId { get; set; } = "";
    public string CommittedAtUtc { get; set; } = "";
    public string PointerHash { get; set; } = "";
}

/// <summary>
/// Authoritative T10/T10a readiness record. The minimal JSON simulation keeps the
/// serviceReady flag in a separately verifiable sidecar rather than rewriting the immutable
/// version snapshot; it is still durable, hash-covered, and checked together with the
/// committed pointer/generation/version before the route gate can expose routes.
/// </summary>
public sealed class ReadinessRecord
{
    public int Schema { get; set; } = 1;
    public string PluginId { get; set; } = "";
    public int Generation { get; set; }
    public string Version { get; set; } = "";
    public string SnapshotContentHash { get; set; } = "";
    public bool ServiceReady { get; set; }
    public string TxnId { get; set; } = "";
    public string UpdatedAtUtc { get; set; } = "";
    public string ReadyHash { get; set; } = "";
}

public sealed class JournalRecord
{
    public long Seq { get; set; }
    public string TsUtc { get; set; } = "";
    public string TxnId { get; set; } = "";
    public string PluginId { get; set; } = "";
    public string Event { get; set; } = "";
    public int? FromGeneration { get; set; }
    public int? ToGeneration { get; set; }
    public string? Version { get; set; }
    public int Pid { get; set; }
    public string Reason { get; set; } = "";
    public string? Detail { get; set; }
    public string? SnapshotFile { get; set; }
    public string? SnapshotFileSha256 { get; set; }
    public string? PointerSha256 { get; set; }
    public List<DenialRecord>? Denials { get; set; }
    public List<string>? VisibleRoutes { get; set; }
    public List<string>? CandidateRoutes { get; set; }
    public bool? ServiceReady { get; set; }
}

public sealed class DenialRecord
{
    public int Sequence { get; set; }
    public string Capability { get; set; } = "";
    public string Operation { get; set; } = "";
    public string Code { get; set; } = "CAPABILITY_DENIED_TRIAL";
    public string Effect { get; set; } = "no-op";
    public string PluginId { get; set; } = "";
    public string TxnId { get; set; } = "";
    public string TsUtc { get; set; } = "";
}

public sealed class PluginStateRecord
{
    public int Schema { get; set; } = 1;
    public string PluginId { get; set; } = "";
    public string State { get; set; } = "Active";
    public string Reason { get; set; } = "";
    public string Detail { get; set; } = "";
    public string SinceUtc { get; set; } = "";
    public int AuthoritativeGeneration { get; set; }
    public string AuthoritativeVersion { get; set; } = "";
    public string PointerSha256 { get; set; } = "";
    public string LastTxnId { get; set; } = "";
    public string LastOutcome { get; set; } = "";

    [JsonIgnore]
    public bool IsQuarantined =>
        string.Equals(State, "Disabled", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(State, "Quarantined", StringComparison.OrdinalIgnoreCase);
}

public sealed class TrialReport
{
    public string TxnId { get; set; } = "";
    public string PluginId { get; set; } = "";
    public string CandidateVersion { get; set; } = "";
    public string StartedAtUtc { get; set; } = "";
    public string CompletedAtUtc { get; set; } = "";
    public string Probe { get; set; } = "synthetic.no-side-effect.health.v1";
    public bool Healthy { get; set; }
    public string HealthDetail { get; set; } = "";
    public List<DenialRecord> Denials { get; set; } = new();
    public List<string> CommittedRoutes { get; set; } = new();
    public List<string> CandidateRoutes { get; set; } = new();
    public List<string> VisibleRoutesDuringTrial { get; set; } = new();
    public bool CandidateRouteVisibleDuringTrial { get; set; }
    public bool AllCapabilitiesDenied { get; set; }
    public List<string> PostCommitVisibleRoutes { get; set; } = new();
    public bool Passed { get; set; }
    public string Reason { get; set; } = "";
}

public sealed class LockReport
{
    public string Name { get; set; } = "";
    public string Mode { get; set; } = "named-mutex + lock-file(FileShare.None)";
    public string LockFilePath { get; set; } = "";
    public bool Acquired { get; set; }
    public long WaitedMs { get; set; }
    public int Pid { get; set; }
    public string Failure { get; set; } = "";
}

public sealed class JournalSummary
{
    public long Seq { get; set; }
    public string Event { get; set; } = "";
    public string TxnId { get; set; } = "";
    public string Reason { get; set; } = "";
    public int? FromGeneration { get; set; }
    public int? ToGeneration { get; set; }
    public string? Version { get; set; }
    public bool? ServiceReady { get; set; }
}

public sealed class UpdateReport
{
    public string PluginId { get; set; } = "";
    public string Outcome { get; set; } = "failed";
    public int ExitCode { get; set; }
    public int Pid { get; set; }
    public string TxnId { get; set; } = "";
    public string RequestedVersion { get; set; } = "";
    public int? FromGeneration { get; set; }
    public int? ToGeneration { get; set; }
    public string FromVersion { get; set; } = "";
    public int? AuthoritativeGeneration { get; set; }
    public string AuthoritativeVersion { get; set; } = "";
    public string SnapshotFile { get; set; } = "";
    public string SnapshotFileSha256 { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public string PointerSha256 { get; set; } = "";
    public TrialReport? Trial { get; set; }
    public CandidateValidation? DependencyValidation { get; set; }
    public LockReport? Lock { get; set; }
    public List<string> Actions { get; set; } = new();
    public List<JournalSummary> Journal { get; set; } = new();
    public string Reason { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Error { get; set; } = "";
    public string StartedAtUtc { get; set; } = "";
    public string CompletedAtUtc { get; set; } = "";
    public int DurableFlushCount { get; set; }
    public bool ServiceReady { get; set; } = true;
    public bool T10Commit { get; set; }
}

public sealed class RecoveryReport
{
    public string PluginId { get; set; } = "";
    public string Outcome { get; set; } = "failed";
    public string Reason { get; set; } = "";
    public string Detail { get; set; } = "";
    public string State { get; set; } = "";
    public bool Disabled { get; set; }
    public bool AuthoritativeVerified { get; set; }
    public int? AuthoritativeGeneration { get; set; }
    public string AuthoritativeVersion { get; set; } = "";
    public string SnapshotFile { get; set; } = "";
    public string PointerFileSha256 { get; set; } = "";
    public string SnapshotFileSha256 { get; set; } = "";
    public string PointerHash { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public bool BackupAvailable { get; set; }
    public bool BackupUsed { get; set; }
    public bool GraphValid { get; set; } = true;
    public List<string> GraphIssues { get; set; } = new();
    public List<string> VisibleRoutes { get; set; } = new();
    public List<string> StagingCleaned { get; set; } = new();
    public List<string> OrphanSnapshotsRemoved { get; set; } = new();
    public List<string> Actions { get; set; } = new();
    public List<JournalSummary> JournalAppended { get; set; } = new();
    public List<JournalSummary> JournalTail { get; set; } = new();
    public int CommitsCreated { get; set; }
    public int PendingTransactions { get; set; }
    public LockReport? Lock { get; set; }
    public string StartedAtUtc { get; set; } = "";
    public string CompletedAtUtc { get; set; } = "";
    public string? Error { get; set; }
}

public sealed class FaultMarker
{
    public string Stage { get; set; } = "";
    public int Pid { get; set; }
    public string TxnId { get; set; } = "";
    public string PluginId { get; set; } = "";
    public int FromGeneration { get; set; }
    public int ToGeneration { get; set; }
    public string FromVersion { get; set; } = "";
    public string ToVersion { get; set; } = "";
    public string StoreRoot { get; set; } = "";
    public string TimestampUtc { get; set; } = "";
    public string? SnapshotFile { get; set; }
    public string? PointerFileSha256 { get; set; }
}

public sealed class CandidateValidation
{
    public bool Ok { get; set; }
    public string Code { get; set; } = "";
    public string Detail { get; set; } = "";
    public List<string> Issues { get; set; } = new();
    public List<DependentRevalidation> ReverseDependents { get; set; } = new();
}

public sealed class DependentRevalidation
{
    public string PluginId { get; set; } = "";
    public int Generation { get; set; }
    public string Version { get; set; } = "";
    public string Constraint { get; set; } = "";
    public bool Compatible { get; set; }
    public bool Healthy { get; set; }
    public string HealthDetail { get; set; } = "";
}

public static class ReportFactory
{
    public static JournalSummary Summarize(JournalRecord record) => new()
    {
        Seq = record.Seq,
        Event = record.Event,
        TxnId = record.TxnId,
        Reason = record.Reason,
        FromGeneration = record.FromGeneration,
        ToGeneration = record.ToGeneration,
        Version = record.Version,
        ServiceReady = record.ServiceReady,
    };
}
