using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HIS.Portal.Runtime.Security;

/// <summary>
/// One audit record. It never contains patient data, tokens, connection strings, route parameters or
/// human-readable identity: <see cref="SessionIdHash"/> and <see cref="UserIdHash"/> are opaque
/// digests and <see cref="Resource"/> must be an opaque identifier.
/// </summary>
public sealed record AuditRecord
{
    public required string AuditId { get; init; }

    public required DateTimeOffset TimestampUtc { get; init; }

    public required string CorrelationId { get; init; }

    public required string SessionIdHash { get; init; }

    public required string UserIdHash { get; init; }

    public required string PluginId { get; init; }

    public string? PluginVersion { get; init; }

    public string? Capability { get; init; }

    public required string Resource { get; init; }

    public required string Decision { get; init; }

    public required string ReasonCode { get; init; }

    public required string ActorType { get; init; }

    public string? ApproverUserId { get; init; }

    public string? PolicyId { get; init; }

    /// <summary>Hash of the previous record in this file chain (empty for the first record).</summary>
    public string PrevHash { get; init; } = string.Empty;

    /// <summary>Hash over every other field of this record.</summary>
    public string RecordHash { get; init; } = string.Empty;

    public AuditRecord WithChain(string prevHash) => this with
    {
        PrevHash = prevHash,
        RecordHash = AuditHash.Compute(this with { RecordHash = string.Empty, PrevHash = prevHash }),
    };
}

public enum AuditWriteStatus
{
    Written,
    Failed,
    Timeout,
    Unavailable,
}

public sealed record AuditWriteResult(AuditWriteStatus Status, string? Detail = null)
{
    public bool Written => Status == AuditWriteStatus.Written;

    public static AuditWriteResult Ok { get; } = new(AuditWriteStatus.Written);

    public static AuditWriteResult Failed(string detail) => new(AuditWriteStatus.Failed, detail);

    public static AuditWriteResult Timeout(string detail) => new(AuditWriteStatus.Timeout, detail);

    public static AuditWriteResult Unavailable(string detail) => new(AuditWriteStatus.Unavailable, detail);
}

/// <summary>
/// Audit sink port. Authorization/approval/installation/activation decisions are only allowed to
/// proceed after <see cref="AppendAsync"/> reports <see cref="AuditWriteStatus.Written"/>. Diagnostic
/// events may degrade, but mandatory decisions never do.
/// </summary>
public interface IAuditSink
{
    ValueTask<AuditWriteResult> AppendAsync(AuditRecord record, CancellationToken cancellationToken = default);
}

/// <summary>Deterministic hash chain: recordHash covers every field except itself.</summary>
public static class AuditHash
{
    public static string Compute(AuditRecord record)
    {
        var builder = new StringBuilder(512);
        void Field(string name, string? value)
        {
            builder.Append(name).Append('=').Append(value ?? string.Empty).Append('\n');
        }

        Field("auditId", record.AuditId);
        Field("timestampUtc", record.TimestampUtc.UtcDateTime.ToString("O"));
        Field("correlationId", record.CorrelationId);
        Field("sessionIdHash", record.SessionIdHash);
        Field("userIdHash", record.UserIdHash);
        Field("pluginId", record.PluginId);
        Field("pluginVersion", record.PluginVersion);
        Field("capability", record.Capability);
        Field("resource", record.Resource);
        Field("decision", record.Decision);
        Field("reasonCode", record.ReasonCode);
        Field("actorType", record.ActorType);
        Field("approverUserId", record.ApproverUserId);
        Field("policyId", record.PolicyId);
        Field("prevHash", record.PrevHash);

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return "sha256:" + Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>
    /// Resource identifier is always opaque, regardless of whether the input happens to look like a
    /// safe identifier: raw route/query/user text never reaches the JSONL.
    /// </summary>
    public static string OpaqueResource(string? resource)
    {
        if (string.IsNullOrWhiteSpace(resource))
            return "resource:none";

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(resource));
        return "resource:sha256:" + Convert.ToHexString(digest).ToLowerInvariant();
    }

    /// <summary>Host-generated correlation id: opaque hex/GUID only; anything else becomes a digest.</summary>
    public static string SafeCorrelation(string? correlationId)
    {
        if (string.IsNullOrWhiteSpace(correlationId))
            return Guid.NewGuid().ToString("N");

        var trimmed = correlationId.Trim();
        if (trimmed.Length is >= 16 and <= 64 && trimmed.All(char.IsAsciiHexDigit))
            return trimmed.ToLowerInvariant();

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    /// <summary>Structured identity field: bounded safe identifier or a digest; never raw user text.</summary>
    public static string? SafeField(string? value, string prefix = "value")
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var trimmed = value.Trim();
        if (trimmed.Length <= 64
            && trimmed.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-'))
        {
            return trimmed;
        }

        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
        return prefix + ":sha256:" + Convert.ToHexString(digest).ToLowerInvariant();
    }
}

public sealed class InMemoryAuditSink : IAuditSink
{
    private readonly List<AuditRecord> _records = [];
    private readonly object _sync = new();
    private string _lastHash = string.Empty;

    public IReadOnlyList<AuditRecord> Records
    {
        get
        {
            lock (_sync)
                return _records.ToArray();
        }
    }

    public long Count
    {
        get
        {
            lock (_sync)
                return _records.Count;
        }
    }

    public ValueTask<AuditWriteResult> AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var chained = record.WithChain(_lastHash);
            _records.Add(chained);
            _lastHash = chained.RecordHash;
        }

        return ValueTask.FromResult(AuditWriteResult.Ok);
    }
}

/// <summary>
/// Append-only JSONL audit sink with a per-file hash chain and day/size rotation. It holds no lock
/// during a decision; the caller only proceeds when the append has been flushed.
/// </summary>
public sealed class JsonlAuditSink : IAuditSink, IDisposable
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false,
    };

    private readonly object _sync = new();
    private readonly string _directory;
    private readonly long _maxBytesPerFile;
    private readonly TimeProvider _time;
    private readonly int _maxFilesToScan;
    private string _lastHash = string.Empty;
    private DateOnly _currentDay;
    private int _currentPart;

    public JsonlAuditSink(
        string directory,
        long maxBytesPerFile = 16 * 1024 * 1024,
        TimeProvider? time = null,
        int maxFilesToScan = 64)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        _maxBytesPerFile = Math.Max(4096, maxBytesPerFile);
        _time = time ?? TimeProvider.System;
        _maxFilesToScan = Math.Max(1, maxFilesToScan);
        Directory.CreateDirectory(_directory);
        InitializeFromExistingTail();
    }

    public string DirectoryPath => _directory;

    public string CurrentPath { get; private set; } = string.Empty;

    public ValueTask<AuditWriteResult> AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                RotateIfNeeded(record.TimestampUtc);
                var chained = record.WithChain(_lastHash);
                var line = JsonSerializer.Serialize(chained, SerializerOptions);
                var path = CurrentPath;
                using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
                {
                    var bytes = Encoding.UTF8.GetBytes(line + "\n");
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }

                _lastHash = chained.RecordHash;
            }

            return ValueTask.FromResult(AuditWriteResult.Ok);
        }
        catch (IOException ex)
        {
            return ValueTask.FromResult(AuditWriteResult.Failed(ex.Message));
        }
        catch (UnauthorizedAccessException ex)
        {
            return ValueTask.FromResult(AuditWriteResult.Unavailable(ex.Message));
        }
    }

    /// <summary>Reads every record from every file in deterministic name order.</summary>
    public IReadOnlyList<AuditRecord> ReadAll()
    {
        var records = new List<AuditRecord>();
        foreach (var path in System.IO.Directory.GetFiles(_directory, "audit-*.jsonl").OrderBy(path => path, StringComparer.Ordinal))
        {
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                records.Add(JsonSerializer.Deserialize<AuditRecord>(line, SerializerOptions)!);
            }
        }

        return records;
    }

    public void Dispose()
    {
    }

    private void InitializeFromExistingTail()
    {
        var latest = System.IO.Directory.GetFiles(_directory, "audit-*.jsonl")
            .OrderByDescending(path => path, StringComparer.Ordinal)
            .FirstOrDefault();
        var now = _time.GetUtcNow();
        _currentDay = DateOnly.FromDateTime(now.UtcDateTime);
        _currentPart = 0;
        CurrentPath = PathFor(_currentDay, _currentPart);

        if (latest is null)
            return;

        var lastLine = File.ReadLines(latest).LastOrDefault(line => !string.IsNullOrWhiteSpace(line));
        if (lastLine is null)
            return;

        var last = JsonSerializer.Deserialize<AuditRecord>(lastLine, SerializerOptions);
        _lastHash = last?.RecordHash ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(latest);
        if (name.StartsWith("audit-", StringComparison.Ordinal) && name.Length >= 16)
        {
            DateOnly.TryParseExact(name.Substring(6, 8), "yyyyMMdd", out var day);
            _currentDay = day;
            var partText = name.Length > 15 ? name.Substring(15) : "0000";
            _currentPart = int.TryParse(partText, out var part) ? part : 0;
        }

        CurrentPath = latest;
    }

    private void RotateIfNeeded(DateTimeOffset timestamp)
    {
        var day = DateOnly.FromDateTime(timestamp.UtcDateTime);
        if (day != _currentDay)
        {
            _currentDay = day;
            _currentPart = 0;
            CurrentPath = PathFor(_currentDay, _currentPart);
            _lastHash = string.Empty;
            return;
        }

        if (!File.Exists(CurrentPath))
        {
            CurrentPath = PathFor(_currentDay, _currentPart);
            return;
        }

        if (new FileInfo(CurrentPath).Length < _maxBytesPerFile)
            return;

        _currentPart++;
        CurrentPath = PathFor(_currentDay, _currentPart);
    }

    private string PathFor(DateOnly day, int part) =>
        Path.Combine(_directory, $"audit-{day:yyyyMMdd}-{part:0000}.jsonl");

    /// <summary>Verifies the chain of every file; returns the first broken index or -1.</summary>
    public static int VerifyChain(IReadOnlyList<AuditRecord> records)
    {
        var previous = string.Empty;
        for (var index = 0; index < records.Count; index++)
        {
            var record = records[index];
            if (!string.Equals(record.PrevHash, previous, StringComparison.Ordinal))
                return index;
            var computed = AuditHash.Compute(record);
            if (!string.Equals(computed, record.RecordHash, StringComparison.Ordinal))
                return index;
            previous = record.RecordHash;
        }

        return -1;
    }
}
