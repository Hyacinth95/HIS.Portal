using System.Collections.Concurrent;

namespace HIS.Portal.State;

/// <summary>
/// In-process commit gate (design §6.4.5). The gate serializes commits for one store root; the
/// cross-process boundary is <c>store.lock</c> inside the gate. Lock order is gate → store lock.
/// </summary>
public sealed class GlobalCommitGate
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates =
        new(StringComparer.OrdinalIgnoreCase);

    private GlobalCommitGate(SemaphoreSlim semaphore)
    {
        Semaphore = semaphore;
    }

    private SemaphoreSlim Semaphore { get; }

    public static IDisposable Acquire(string storeRoot, TimeSpan timeout)
    {
        var key = StateStoreLayout.NormalizeRoot(storeRoot);
        var semaphore = Gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        if (timeout < TimeSpan.Zero)
        {
            timeout = TimeSpan.Zero;
        }

        if (!semaphore.Wait(timeout))
        {
            throw new StateBusyException(
                $"GlobalCommitGate for '{key}' was busy after {timeout.TotalMilliseconds:0} ms.");
        }

        return new Releaser(semaphore);
    }

    private sealed class Releaser : IDisposable
    {
        private SemaphoreSlim? _semaphore;

        public Releaser(SemaphoreSlim semaphore)
        {
            _semaphore = semaphore;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _semaphore, null)?.Release();
        }
    }
}

/// <summary>Cross-process exclusive writer lock: FileShare.None; a dead process releases it via the OS.</summary>
internal sealed class StoreLock : IDisposable
{
    private FileStream? _stream;

    private StoreLock(FileStream stream)
    {
        _stream = stream;
    }

    public static StoreLock Acquire(string path, TimeSpan timeout)
    {
        var start = TimeProvider.System.GetTimestamp();
        Exception? last = null;

        while (true)
        {
            try
            {
                var stream = new FileStream(
                    path,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);
                return new StoreLock(stream);
            }
            catch (IOException ex)
            {
                last = ex;
            }
            catch (UnauthorizedAccessException ex)
            {
                last = ex;
            }

            if (timeout <= TimeSpan.Zero || TimeProvider.System.GetElapsedTime(start) >= timeout)
            {
                throw new StateBusyException(
                    $"store.lock '{path}' is held by another writer: {last?.Message}");
            }

            Thread.Sleep(10);
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _stream, null)?.Dispose();
    }
}
