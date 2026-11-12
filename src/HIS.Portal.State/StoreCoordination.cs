using System.Diagnostics;

namespace HIS.Portal.State;

public enum StoreCoordinationMode
{
    /// <summary>One writer transaction; excludes every other writer and every shared owner.</summary>
    ExclusiveWriter,

    /// <summary>
    /// Provable read ownership held by the S4 host while plugin routes are open. It excludes any
    /// authoritative writer for the whole lifetime of the lease, so a committed snapshot cannot
    /// change underneath a validated route candidate.
    /// </summary>
    SharedReader,
}

/// <summary>
/// Cross-process coordination handle for one canonical store root. It is deliberately implemented in
/// the State layer: every authoritative write path (bootstrap, commit, tombstone) must take the same
/// exclusive handle before its complete S2 transaction, and the S4 host holds the shared handle while
/// routes are open. If either cannot be acquired, the caller fails closed (Busy / deny) instead of
/// proceeding and relying on a watcher, a double read, a cache or a named mutex.
///
/// OS file sharing provides the exclusion:
/// * exclusive = <c>FileAccess.ReadWrite + FileShare.None</c>;
/// * shared = <c>FileAccess.Read + FileShare.Read</c>.
/// A shared handle and an exclusive handle cannot coexist, and two exclusive handles cannot coexist.
/// </summary>
public sealed class StoreCoordinationLease : IDisposable
{
    public const string FileName = "store.coordination.lock";

    private FileStream? _stream;

    private StoreCoordinationLease(string storeRoot, string lockPath, StoreCoordinationMode mode, FileStream stream)
    {
        StoreRoot = storeRoot;
        LockPath = lockPath;
        Mode = mode;
        _stream = stream;
    }

    public string StoreRoot { get; }

    public string LockPath { get; }

    public StoreCoordinationMode Mode { get; }

    public bool IsHeld => Volatile.Read(ref _stream) is not null;

    public static StoreCoordinationLease Acquire(
        string storeRoot,
        StoreCoordinationMode mode,
        TimeSpan timeout)
    {
        if (!TryAcquire(storeRoot, mode, timeout, out var lease, out var error))
            throw new StateBusyException($"Store coordination '{storeRoot}' is not available ({mode}): {error}");

        return lease!;
    }

    public static bool TryAcquire(
        string storeRoot,
        StoreCoordinationMode mode,
        TimeSpan timeout,
        out StoreCoordinationLease? lease,
        out string error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeRoot);
        lease = null;
        error = string.Empty;

        string root;
        try
        {
            root = StateStoreLayout.NormalizeRoot(storeRoot);
        }
        catch (Exception ex)
        {
            error = "COORDINATION_ROOT_INVALID: " + ex.GetBaseException().Message;
            return false;
        }

        if (!Directory.Exists(root))
        {
            error = "COORDINATION_ROOT_MISSING";
            return false;
        }

        var path = Path.Combine(root, FileName);
        var started = Stopwatch.GetTimestamp();
        Exception? last = null;
        while (true)
        {
            try
            {
                EnsureFileExists(path);
                var stream = mode == StoreCoordinationMode.ExclusiveWriter
                    ? new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.WriteThrough)
                    : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.None);
                lease = new StoreCoordinationLease(root, path, mode, stream);
                return true;
            }
            catch (IOException ex)
            {
                last = ex;
            }
            catch (UnauthorizedAccessException ex)
            {
                last = ex;
            }

            if (timeout <= TimeSpan.Zero || Stopwatch.GetElapsedTime(started) >= timeout)
            {
                error = last is null ? "COORDINATION_UNAVAILABLE" : last.GetBaseException().Message;
                return false;
            }

            Thread.Sleep(10);
        }
    }

    private static void EnsureFileExists(string path)
    {
        if (File.Exists(path))
            return;

        try
        {
            using var created = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 1, FileOptions.None);
        }
        catch (IOException)
        {
            // Another process created it concurrently; the subsequent open decides ownership.
        }
    }

    public void Dispose() => Interlocked.Exchange(ref _stream, null)?.Dispose();
}
