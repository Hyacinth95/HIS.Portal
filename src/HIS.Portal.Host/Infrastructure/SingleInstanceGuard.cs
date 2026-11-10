using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Runtime.Versioning;
using System.Text;

namespace HIS.Portal.Host.Infrastructure;

/// <summary>
/// Named-Mutex single-instance boundary plus a minimal same-user activation signal.
///
/// Scope is intentionally per store root and per user session:
/// - the mutex lives in the Local\ namespace (same Windows session, no Global\ crossover);
/// - its name is derived from the current user and the resolved store root, so isolated tests
///   and normal installations cannot disturb each other;
/// - the secondary instance never opens, creates or writes the store: it only opens the
///   activation event and sets it.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SingleInstanceGuard : IDisposable
{
    private readonly string _name;
    private readonly Mutex? _mutex;
    private readonly EventWaitHandle? _activationEvent;
    private RegisteredWaitHandle? _registration;
    private bool _ownsMutex;
    private bool _disposed;
    private int _activationRequestCount;

    // Named mutex ownership is recursive per thread, so a same-process second acquire would
    // otherwise look primary. This process-local admission map makes the guard's contract
    // consistent for both a second process and a second in-process host/test.
    private static readonly ConcurrentDictionary<string, byte> LiveNames = new(StringComparer.OrdinalIgnoreCase);

    private SingleInstanceGuard(
        string name,
        Mutex? mutex,
        EventWaitHandle? activationEvent,
        bool isPrimary,
        bool abandonedMutexRecovered)
    {
        _name = name;
        _mutex = mutex;
        _activationEvent = activationEvent;
        IsPrimary = isPrimary;
        IsAbandonedMutexRecovered = abandonedMutexRecovered;
        _ownsMutex = mutex is not null;
    }

    public bool IsPrimary { get; }

    /// <summary>True when the previous owner died while holding the mutex and this process recovered it.</summary>
    public bool IsAbandonedMutexRecovered { get; }

    public string Name => _name;

    public int ActivationRequestCount => Volatile.Read(ref _activationRequestCount);

    public event EventHandler? ActivationRequested;

    public static string CreateName(string storeRoot)
    {
        var user = Environment.UserName ?? "unknown-user";
        var normalizedRoot = PathSafety.NormalizeForIdentity(storeRoot);
        var hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(user + "|" + normalizedRoot)))[..16];
        return $"HIS.Portal.S0.Host.{hash}";
    }

    internal static int LiveNameCount => LiveNames.Count;

    public static SingleInstanceGuard Acquire(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Single-instance name must not be empty.", nameof(name));
        if (name.StartsWith("Global\\", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Global mutex names are not allowed; use same-session isolation.", nameof(name));

        var mutexName = NormalizeName(name);
        if (!LiveNames.TryAdd(mutexName, 0))
            return new SingleInstanceGuard(mutexName, null, null, isPrimary: false, abandonedMutexRecovered: false);

        Mutex? mutex = null;
        EventWaitHandle? activationEvent = null;
        try
        {
            mutex = new Mutex(initiallyOwned: false, mutexName, out var createdNew);
            var abandoned = false;
            var owns = false;

            if (createdNew)
            {
                owns = mutex.WaitOne(0);
            }
            else
            {
                try
                {
                    owns = mutex.WaitOne(0);
                }
                catch (AbandonedMutexException)
                {
                    owns = true;
                    abandoned = true;
                }
            }

            if (!owns)
            {
                LiveNames.TryRemove(mutexName, out _);
                mutex.Dispose();
                return new SingleInstanceGuard(mutexName, null, null, isPrimary: false, abandonedMutexRecovered: false);
            }

            activationEvent = new EventWaitHandle(
                initialState: false,
                EventResetMode.AutoReset,
                mutexName + ".activate");
            return new SingleInstanceGuard(mutexName, mutex, activationEvent, isPrimary: true, abandoned);
        }
        catch
        {
            LiveNames.TryRemove(mutexName, out _);
            activationEvent?.Dispose();
            mutex?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Starts listening for the secondary instance's activation signal. The auto-reset event also
    /// remembers a signal that arrives before the listener starts.
    /// </summary>
    public void StartActivationListener()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsPrimary || _activationEvent is null)
            throw new InvalidOperationException("Only the primary instance can listen for activation.");

        _registration ??= ThreadPool.RegisterWaitForSingleObject(
            _activationEvent,
            static (state, timedOut) =>
            {
                if (timedOut)
                    return;

                var guard = (SingleInstanceGuard)state!;
                Interlocked.Increment(ref guard._activationRequestCount);
                guard.ActivationRequested?.Invoke(guard, EventArgs.Empty);
            },
            this,
            Timeout.Infinite,
            executeOnlyOnce: false);
    }

    /// <summary>
    /// Secondary-instance path: signal the primary and exit. Returns false when the primary's
    /// activation event could not be opened within the timeout.
    /// </summary>
    public bool SignalPrimary(TimeSpan timeout)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsPrimary)
            throw new InvalidOperationException("The primary instance cannot signal itself.");

        var eventName = _name + ".activate";
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var activationEvent = EventWaitHandle.OpenExisting(eventName);
                activationEvent.Set();
                return true;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                Thread.Sleep(50);
            }
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _registration?.Unregister(null);
        _registration = null;

        if (IsPrimary)
            LiveNames.TryRemove(_name, out _);

        if (_activationEvent is not null)
        {
            _activationEvent.Dispose();
        }

        if (_mutex is not null)
        {
            if (_ownsMutex)
            {
                try
                {
                    _mutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    // The mutex was already released or abandoned; disposal must still proceed.
                }
                finally
                {
                    _ownsMutex = false;
                }
            }

            _mutex.Dispose();
        }
    }

    private static string NormalizeName(string name) =>
        name.StartsWith("Local\\", StringComparison.OrdinalIgnoreCase) ? name : "Local\\" + name;
}
