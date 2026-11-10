using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Plan1.C.Store;

public sealed class VolumeInfo
{
    public string InputPath { get; set; } = "";
    public string VolumeRoot { get; set; } = "";
    public string DriveLetter { get; set; } = "";
    public string FileSystem { get; set; } = "";
    public string VolumeName { get; set; } = "";
    public uint SerialNumber { get; set; }
}

public static class VolumeProbe
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNameW(string lpszFileName, StringBuilder lpszVolumePathName, int cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(
        string lpRootPathName,
        StringBuilder? lpVolumeNameBuffer,
        int nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        StringBuilder? lpFileSystemNameBuffer,
        int nFileSystemNameSize);

    public static VolumeInfo Get(string path)
    {
        var full = Path.GetFullPath(path);
        var buffer = new StringBuilder(261);
        if (!GetVolumePathNameW(full, buffer, buffer.Capacity))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"GetVolumePathNameW failed for '{full}'");
        }

        var volumeRoot = buffer.ToString();
        var nameBuffer = new StringBuilder(261);
        var fsBuffer = new StringBuilder(261);
        var ok = GetVolumeInformationW(
            volumeRoot, nameBuffer, nameBuffer.Capacity, out var serial, out _, out _, fsBuffer, fsBuffer.Capacity);

        var drive = volumeRoot.Length >= 2 && volumeRoot[1] == ':' ? volumeRoot[..2] : volumeRoot;
        return new VolumeInfo
        {
            InputPath = full,
            VolumeRoot = volumeRoot,
            DriveLetter = drive,
            FileSystem = ok ? fsBuffer.ToString() : "",
            VolumeName = ok ? nameBuffer.ToString() : "",
            SerialNumber = ok ? serial : 0,
        };
    }

    public static bool SameVolume(string first, string second) =>
        string.Equals(Get(first).VolumeRoot, Get(second).VolumeRoot, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Fixed store layout. Every mutation path is derived from the root, so the whole
/// transaction set stays on one volume.</summary>
public sealed class StoreLayout
{
    public StoreLayout(string root)
    {
        Root = Path.GetFullPath(root);
    }

    public string Root { get; }
    public string PluginsRoot => Path.Combine(Root, "plugins");
    public string EventsPath => Path.Combine(Root, "events.jsonl");
    public string GraphLockPath => Path.Combine(Root, "graph.lock");

    public static string SafePluginId(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            throw new ArgumentException("plugin id must not be empty", nameof(pluginId));
        }

        foreach (var ch in pluginId)
        {
            if (!char.IsLetterOrDigit(ch) && ch is not ('.' or '_' or '-'))
            {
                throw new ArgumentException($"plugin id '{pluginId}' contains unsupported character '{ch}'", nameof(pluginId));
            }
        }

        return pluginId;
    }

    public string PluginDir(string pluginId) => Path.Combine(PluginsRoot, SafePluginId(pluginId));
    public string SnapshotsDir(string pluginId) => Path.Combine(PluginDir(pluginId), "snapshots");
    public string StagingDir(string pluginId) => Path.Combine(PluginDir(pluginId), "staging");
    public string StagingTxnDir(string pluginId, string txnId) => Path.Combine(StagingDir(pluginId), txnId);
    public string JournalPath(string pluginId) => Path.Combine(PluginDir(pluginId), "journal.jsonl");
    public string PointerPath(string pluginId) => Path.Combine(PluginDir(pluginId), "active.json");
    public string PointerBackupPath(string pluginId) => Path.Combine(PluginDir(pluginId), "active.json.bak");
    public string PointerNextPath(string pluginId) => Path.Combine(PluginDir(pluginId), "active.json.next");
    public string ReadinessPath(string pluginId) => Path.Combine(PluginDir(pluginId), "readiness.json");
    public string ReadinessBackupPath(string pluginId) => Path.Combine(PluginDir(pluginId), "readiness.json.bak");
    public string ReadinessNextPath(string pluginId) => Path.Combine(PluginDir(pluginId), "readiness.json.next");
    public string QuarantinePath(string pluginId, int generation, string txnId) =>
        Path.Combine(PluginDir(pluginId), $"quarantine-g{generation:D4}-{txnId}.json");
    public string StatePath(string pluginId) => Path.Combine(PluginDir(pluginId), "state.json");
    public string LockPath(string pluginId) => Path.Combine(PluginDir(pluginId), "lock");
    public string SnapshotPath(string pluginId, int generation) =>
        Path.Combine(SnapshotsDir(pluginId), $"gen-{generation:D4}.json");
    public string SnapshotRelativePath(int generation) => $"snapshots/gen-{generation:D4}.json";

    public void EnsurePluginDirectories(string pluginId)
    {
        Directory.CreateDirectory(PluginDir(pluginId));
        Directory.CreateDirectory(SnapshotsDir(pluginId));
        Directory.CreateDirectory(StagingDir(pluginId));
    }

    public IReadOnlyList<string> ListPluginIds()
    {
        if (!Directory.Exists(PluginsRoot))
        {
            return Array.Empty<string>();
        }

        return Directory.GetDirectories(PluginsRoot)
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrEmpty(name))
            .Select(name => name!)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
    }
}

public static class DurableFile
{
    /// <summary>Writes the whole file and calls FlushFileBuffers (FileStream.Flush(true)) before returning.</summary>
    public static void WriteAllBytes(string path, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var stream = new FileStream(
            path, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.WriteThrough);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(true);
    }

    public static void WriteAllText(string path, string text) =>
        WriteAllBytes(path, new UTF8Encoding(false).GetBytes(text));

    /// <summary>Append one line and flush to the device. The caller must serialise appends.</summary>
    public static void AppendLine(string path, string line)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var stream = new FileStream(
            path, FileMode.Append, FileAccess.Write, FileShare.Read, 64 * 1024, FileOptions.WriteThrough);
        var bytes = new UTF8Encoding(false).GetBytes(line + "\n");
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(true);
    }

    /// <summary>
    /// True atomic pointer replacement on NTFS, same volume:
    /// File.Replace -&gt; Win32 ReplaceFile, which swaps the directory entry and keeps the
    /// previous destination as the backup file. When no destination exists yet (first seed)
    /// a same-volume File.Move (rename) is used instead.
    /// </summary>
    public static void AtomicReplace(string source, string destination, string backup)
    {
        if (!VolumeProbe.SameVolume(source, destination))
        {
            throw new InvalidOperationException(
                $"File.Replace requires source and destination on the same volume: '{source}' vs '{destination}'");
        }

        var directory = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (File.Exists(destination))
        {
            File.Replace(source, destination, backup, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(source, destination);
        }
    }
}

public sealed class LockHandle : IDisposable
{
    private Mutex? _mutex;
    private FileStream? _file;
    private bool _mutexHeld;

    internal LockHandle(string name, string lockFilePath, long waitedMs, Mutex mutex, FileStream file)
    {
        Name = name;
        LockFilePath = lockFilePath;
        WaitedMs = waitedMs;
        _mutex = mutex;
        _file = file;
        _mutexHeld = true;
    }

    public string Name { get; }
    public string LockFilePath { get; }
    public long WaitedMs { get; }
    public string Mode => "named-mutex(session) + lock-file(FileShare.None)";

    public void Dispose()
    {
        _file?.Dispose();
        _file = null;
        if (_mutex is not null && _mutexHeld)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Not owned (e.g. abandoned acquisition was already released); nothing to do.
            }

            _mutexHeld = false;
        }

        _mutex?.Dispose();
        _mutex = null;
    }
}

public static class CrossProcessLock
{
    public static string MutexName(string scope) => "HIS.Portal.Plan1.C." + Sanitize(scope);

    private static string Sanitize(string value) =>
        new(value.Select(ch => char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-' ? ch : '_').ToArray());

    /// <summary>
    /// Acquire a cross-process writer lock: a session-local named Mutex plus a lock file held
    /// with FileShare.None. The mutex gives fast hand-off and abandoned-mutex detection; the
    /// lock file is the OS-enforced sharing guarantee and is also what a killed process releases.
    /// </summary>
    public static LockHandle? TryAcquire(
        string scope,
        string lockFilePath,
        int timeoutMs,
        out string failure,
        out long waitedMs)
    {
        var stopwatch = Stopwatch.StartNew();
        var mutexName = MutexName(scope);
        var mutex = new Mutex(false, mutexName);
        var lastFailure = "unavailable";

        try
        {
            while (true)
            {
                var remaining = timeoutMs - (int)stopwatch.ElapsedMilliseconds;
                if (remaining <= 0)
                {
                    lastFailure = "mutex-wait-timeout";
                    failure = lastFailure;
                    waitedMs = stopwatch.ElapsedMilliseconds;
                    return null;
                }

                var acquired = false;
                try
                {
                    acquired = mutex.WaitOne(Math.Min(remaining, 200));
                }
                catch (AbandonedMutexException)
                {
                    // Previous owner was terminated while holding the mutex. We now own it.
                    acquired = true;
                }

                if (!acquired)
                {
                    continue;
                }

                try
                {
                    var directory = Path.GetDirectoryName(lockFilePath);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    var file = new FileStream(
                        lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.WriteThrough);
                    try
                    {
                        var holder = new UTF8Encoding(false).GetBytes(
                            $"pid={Environment.ProcessId};acquiredUtc={Clock.NowUtc()};mutex={mutexName}\n");
                        file.SetLength(0);
                        file.Write(holder, 0, holder.Length);
                        file.Flush(true);
                        failure = "";
                        waitedMs = stopwatch.ElapsedMilliseconds;
                        return new LockHandle(mutexName, lockFilePath, waitedMs, mutex, file);
                    }
                    catch
                    {
                        file.Dispose();
                        throw;
                    }
                }
                catch (IOException)
                {
                    lastFailure = "lockfile-sharing-violation";
                    mutex.ReleaseMutex();
                    Thread.Sleep(10);
                }
                catch (UnauthorizedAccessException)
                {
                    lastFailure = "lockfile-unauthorized";
                    mutex.ReleaseMutex();
                    Thread.Sleep(10);
                }
            }
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    public static LockReport BusyReport(string scope, string lockFilePath, int timeoutMs, string failure)
    {
        return new LockReport
        {
            Name = MutexName(scope),
            LockFilePath = lockFilePath,
            Acquired = false,
            WaitedMs = timeoutMs,
            Pid = Environment.ProcessId,
            Failure = failure,
        };
    }
}

public sealed class StoreEvent
{
    public string TsUtc { get; set; } = Clock.NowUtc();
    public int Pid { get; set; } = Environment.ProcessId;
    public string Kind { get; set; } = "";
    public string PluginId { get; set; } = "";
    public string TxnId { get; set; } = "";
    public string Reason { get; set; } = "";
    public string? Detail { get; set; }
}

/// <summary>Store-wide coordination audit log (lock contention, gate timeouts, recovery attempts).
/// Plugin journals are the transaction record; this file is only for cross-plugin process facts.</summary>
public sealed class StoreEventLog
{
    private readonly StoreLayout _layout;

    public StoreEventLog(StoreLayout layout) => _layout = layout;

    public void Append(StoreEvent ev)
    {
        var name = "HIS.Portal.Plan1.C.events";
        using var mutex = new Mutex(false, name);
        var held = false;
        try
        {
            try
            {
                held = mutex.WaitOne(5000);
            }
            catch (AbandonedMutexException)
            {
                held = true;
            }

            DurableFile.AppendLine(_layout.EventsPath, JsonDefaults.Serialize(ev, indented: false));
        }
        catch (IOException)
        {
            // Audit-only; never fail a transaction because the coordination log is unavailable.
        }
        finally
        {
            if (held)
            {
                try
                {
                    mutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                }
            }
        }
    }
}

public sealed class JournalReadResult
{
    public List<JournalRecord> Records { get; } = new();
    public List<string> Issues { get; } = new();
    public bool TruncatedTail { get; set; }
}

public sealed class Journal
{
    private readonly StoreLayout _layout;

    public Journal(StoreLayout layout) => _layout = layout;

    public JournalRecord Append(JournalRecord record)
    {
        record.Seq = NextSequence(record.PluginId);
        record.TsUtc = string.IsNullOrEmpty(record.TsUtc) ? Clock.NowUtc() : record.TsUtc;
        record.Pid = record.Pid == 0 ? Environment.ProcessId : record.Pid;
        DurableFile.AppendLine(_layout.JournalPath(record.PluginId), JsonDefaults.Serialize(record, indented: false));
        return record;
    }

    public long NextSequence(string pluginId)
    {
        var result = ReadAll(pluginId);
        return result.Records.Count == 0 ? 1 : result.Records[^1].Seq + 1;
    }

    /// <summary>
    /// Reads the append-only journal. A malformed final line is treated as a torn append from a
    /// terminated writer and reported as TruncatedTail; any malformed interior line is corruption.
    /// </summary>
    public JournalReadResult ReadAll(string pluginId)
    {
        var result = new JournalReadResult();
        var path = _layout.JournalPath(pluginId);
        if (!File.Exists(path))
        {
            return result;
        }

        byte[] bytes;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            bytes = memory.ToArray();
        }

        var text = Encoding.UTF8.GetString(bytes);
        var lines = text.Split('\n');
        var endsWithNewline = text.EndsWith('\n');
        var lastIndex = lines.Length - 1;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            try
            {
                var record = JsonDefaults.Deserialize<JournalRecord>(line);
                result.Records.Add(record);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                var isTrailingFragment = i == lastIndex && !endsWithNewline;
                if (isTrailingFragment)
                {
                    result.TruncatedTail = true;
                    result.Issues.Add($"torn final journal line ignored (seq unknown): {Truncate(line)}");
                }
                else
                {
                    throw new JournalCorruptException($"journal line {i + 1} is not valid JSON: {Truncate(line)}");
                }
            }
        }

        return result;
    }

    private static string Truncate(string value) => value.Length <= 120 ? value : value[..120] + "...";
}
