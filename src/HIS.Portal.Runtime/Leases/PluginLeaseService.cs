using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Runtime.Leases;

public enum StopGateStatus
{
    Acquired,
    Busy,
    Refused,
    TimedOut,
    Cancelled,
}

public enum StopBlockReason
{
    None,
    Pages,
    DirtyPages,
    SavingPages,
    BackgroundWork,
    Subscriptions,
    Resources,
    Unloading,
}

/// <summary>
/// Occupancy of one plugin as seen by the stop gate. Pages/drafts/saving counters come from the
/// host's UI-thread snapshot; resources and background work come from the runtime registries.
/// </summary>
public sealed record PluginOccupancy(
    int Pages,
    int DirtyPages,
    int SavingPages,
    bool SubscriptionsActive,
    bool UnloadPending)
{
    public static PluginOccupancy Empty { get; } = new(0, 0, 0, false, false);
}

public interface IPluginOccupancyProbe
{
    PluginOccupancy Probe(string pluginId);
}

public sealed class EmptyOccupancyProbe : IPluginOccupancyProbe
{
    public static EmptyOccupancyProbe Instance { get; } = new();

    public PluginOccupancy Probe(string pluginId) => PluginOccupancy.Empty;
}

/// <summary>
/// One admitted navigation. Holding it keeps <see cref="PluginLeaseService.DrainAsync"/> waiting;
/// releasing it in a finally block is mandatory. It is bound to the instance generation it entered
/// under, so a late release can only decrement that generation's count.
/// </summary>
public sealed class NavigationAdmissionLease : IAsyncDisposable
{
    private readonly PluginLeaseService _owner;
    private readonly string _pluginId;
    private readonly long _generation;
    private int _disposed;

    internal NavigationAdmissionLease(PluginLeaseService owner, string pluginId, long generation)
    {
        _owner = owner;
        _pluginId = pluginId;
        _generation = generation;
    }

    public string PluginId => _pluginId;

    public long Generation => _generation;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _owner.ReleaseNavigation(this);
        return ValueTask.CompletedTask;
    }
}

/// <summary>A single-writer plugin operation lease (stop, activation, user switch, updater).</summary>
public sealed class PluginOperationLease : IAsyncDisposable
{
    private readonly PluginLeaseService _owner;
    private readonly string _pluginId;
    private readonly string _operationId;
    private int _disposed;

    internal PluginOperationLease(PluginLeaseService owner, string pluginId, string operationId)
    {
        _owner = owner;
        _pluginId = pluginId;
        _operationId = operationId;
    }

    public string PluginId => _pluginId;

    public string OperationId => _operationId;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _owner.ReleaseOperation(_pluginId, _operationId);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Background work registered by a plugin. Cancellation is a request, not a release: the count only
/// drops when the work actually ends.
/// </summary>
public sealed class BackgroundWorkLease : IAsyncDisposable
{
    private readonly PluginLeaseService _owner;
    private readonly string _pluginId;
    private readonly string _workId;
    private int _disposed;

    internal BackgroundWorkLease(PluginLeaseService owner, string pluginId, string workId, CancellationTokenSource cancellation)
    {
        _owner = owner;
        _pluginId = pluginId;
        _workId = workId;
        Cancellation = cancellation;
    }

    public CancellationTokenSource Cancellation { get; }

    public bool CancellationRequested
    {
        get
        {
            try
            {
                return Cancellation.IsCancellationRequested;
            }
            catch (ObjectDisposedException)
            {
                return true;
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
            _owner.ReleaseWork(_pluginId, _workId);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// A native/callback resource lease. It is bound to the exact instance generation; the count only
/// drops after an explicitly confirmed release, and a failure keeps the plugin blocked with a
/// diagnostic instead of pretending the resource is gone.
/// </summary>
public sealed class PluginResourceLease
{
    internal PluginResourceLease(
        PluginLeaseService owner,
        string pluginId,
        string leaseId,
        long slotId,
        int alcId,
        long generation)
    {
        Owner = owner;
        PluginId = pluginId;
        LeaseId = leaseId;
        SlotId = slotId;
        AlcId = alcId;
        Generation = generation;
    }

    public PluginLeaseService Owner { get; }

    public string PluginId { get; }

    public string LeaseId { get; }

    public long SlotId { get; }

    public int AlcId { get; }

    public long Generation { get; }

    public bool Released { get; private set; }

    public string? LastFailure { get; private set; }

    /// <summary>
    /// Releases the resource. The caller must supply the actual release confirmation; a missing
    /// confirmation, false or an exception leaves the lease active and keeps the stop blocked.
    /// </summary>
    public bool TryRelease(Func<bool>? actualRelease)
    {
        if (Released)
            return true;

        if (actualRelease is null)
        {
            LastFailure = "resource release requires an explicit confirmation";
            return false;
        }

        try
        {
            if (!actualRelease())
            {
                LastFailure = "resource release reported failure";
                return false;
            }
        }
        catch (Exception ex)
        {
            LastFailure = ex.GetBaseException().Message;
            return false;
        }

        Released = true;
        Owner.ReleaseResource(this);
        return true;
    }
}

public sealed record StopGateResult(
    StopGateStatus Status,
    StopBlockReason BlockReason,
    string? ReasonCode,
    string Detail,
    PluginOperationLease? Lease)
{
    public bool Acquired => Status == StopGateStatus.Acquired;
}

/// <summary>
/// The shared S4 lease/gate service. Every stop path (explicit stop, user switch, updater activation,
/// automatic stop) takes the same single-writer operation lease, closes new entries, waits for
/// navigation to drain, checks pages/drafts/saving/work/subscriptions/resources and only then lets
/// the caller run <c>CanStopAsync</c> → <c>StopAsync</c> → cleanup → unload.
///
/// Occupancy is kept per instance generation: adding a new generation never clears or signals drain
/// for a previous generation's live navigation/resource leases. A late release from an old generation
/// decrements only that generation; it can neither fake a drain nor release the new instance.
///
/// Closing reasons have owners. A gate may only be reopened by the owner that closed it, and only when
/// that close is the only remaining reason and version/session/permission are still valid.
/// </summary>
public sealed class PluginLeaseService
{
    private readonly object _sync = new();
    private readonly object _gateLock;
    private readonly Dictionary<string, PluginLeaseState> _states = new(StringComparer.Ordinal);
    private readonly IPluginOccupancyProbe _occupancy;
    private readonly TimeProvider _time;
    private readonly TimeSpan _drainTimeout;
    private readonly TimeSpan _operationTimeout;

    public PluginLeaseService(
        IPluginOccupancyProbe? occupancy = null,
        TimeProvider? time = null,
        TimeSpan? drainTimeout = null,
        TimeSpan? operationTimeout = null,
        object? gateLock = null)
    {
        _occupancy = occupancy ?? EmptyOccupancyProbe.Instance;
        _time = time ?? TimeProvider.System;
        _drainTimeout = drainTimeout ?? TimeSpan.FromSeconds(5);
        _operationTimeout = operationTimeout ?? TimeSpan.FromSeconds(10);
        _gateLock = gateLock ?? new object();
    }

    public int NavigationCount(string pluginId)
    {
        lock (_sync)
            return _states.TryGetValue(pluginId, out var state)
                ? state.Generations.Values.Sum(generation => generation.Navigation)
                : 0;
    }

    public int NavigationCount(string pluginId, long generation)
    {
        lock (_sync)
            return _states.TryGetValue(pluginId, out var state)
                   && state.Generations.TryGetValue(generation, out var occupancy)
                ? occupancy.Navigation
                : 0;
    }

    public bool IsGateClosed(string pluginId)
    {
        lock (_gateLock)
        {
            lock (_sync)
                return _states.TryGetValue(pluginId, out var state) && state.CloseReasons.Count > 0;
        }
    }

    public IReadOnlyList<string> CloseReasons(string pluginId)
    {
        lock (_gateLock)
        {
            lock (_sync)
                return _states.TryGetValue(pluginId, out var state) ? state.CloseReasons.Keys.ToArray() : Array.Empty<string>();
        }
    }

    /// <summary>
    /// Registers a new instance generation. It never clears live leases of previous generations and
    /// never signals a drain: an old generation must really drain/release first, otherwise the stop
    /// gate keeps seeing its occupancy.
    /// </summary>
    public void RegisterInstance(string pluginId, long generation)
    {
        lock (_sync)
        {
            var state = GetOrCreate(pluginId);
            state.CurrentGeneration = generation;
            if (!state.Generations.ContainsKey(generation))
                state.Generations[generation] = new GenerationOccupancy();
        }
    }

    public void UnregisterInstance(string pluginId, long generation)
    {
        lock (_sync)
        {
            if (!_states.TryGetValue(pluginId, out var state))
                return;

            if (state.Generations.TryGetValue(generation, out var occupancy)
                && occupancy.Navigation == 0
                && occupancy.Resources == 0)
            {
                state.Generations.Remove(generation);
            }
        }
    }

    public ValueTask<PluginOperationLease> AcquireOperationAsync(
        string pluginId,
        string operationId,
        CancellationToken cancellationToken = default)
        => AcquireOperationCoreAsync(pluginId, operationId, cancellationToken);

    private async ValueTask<PluginOperationLease> AcquireOperationCoreAsync(
        string pluginId,
        string operationId,
        CancellationToken cancellationToken)
    {
        PluginLeaseState state;
        lock (_sync)
            state = GetOrCreate(pluginId);

        using var timeout = new CancellationTokenSource(_operationTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await state.Operation.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw new LeaseBusyException(
                timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested
                    ? $"plugin '{pluginId}' is in another operation (timeout)"
                    : $"plugin '{pluginId}' operation was cancelled");
        }

        lock (_sync)
        {
            state.OperationOwner = operationId;
            return new PluginOperationLease(this, pluginId, operationId);
        }
    }

    private bool TryAcquireOperationCore(string pluginId, string operationId, out PluginOperationLease? lease)
    {
        lease = null;
        PluginLeaseState state;
        lock (_sync)
            state = GetOrCreate(pluginId);
        if (!state.Operation.Wait(0))
            return false;

        lock (_sync)
        {
            state.OperationOwner = operationId;
            lease = new PluginOperationLease(this, pluginId, operationId);
            return true;
        }
    }

    internal void ReleaseOperation(string pluginId, string operationId)
    {
        lock (_sync)
        {
            if (!_states.TryGetValue(pluginId, out var state))
                return;
            if (!string.Equals(state.OperationOwner, operationId, StringComparison.Ordinal))
                return;

            state.OperationOwner = null;
            state.Operation.Release();
        }
    }

    /// <summary>
    /// Enters the safe stop gate. Every refusal, timeout, cancellation or exception returns this
    /// operation's lease and its own close reason in a finally block; other owners' close reasons are
    /// never touched. Resources acquired by the caller are never force-released here.
    /// </summary>
    public async ValueTask<StopGateResult> TryBeginStopAsync(
        string pluginId,
        string operationId,
        CancellationToken cancellationToken = default,
        bool waitForLease = true)
    {
        PluginOperationLease? lease = null;
        var completed = false;
        try
        {
            try
            {
                if (waitForLease)
                {
                    lease = await AcquireOperationCoreAsync(pluginId, operationId, cancellationToken).ConfigureAwait(false);
                }
                else if (!TryAcquireOperationCore(pluginId, operationId, out lease))
                {
                    return new StopGateResult(StopGateStatus.Busy, StopBlockReason.None, "STOP_BUSY",
                        $"plugin '{pluginId}' is in another operation", null);
                }
            }
            catch (LeaseBusyException ex)
            {
                return new StopGateResult(StopGateStatus.Busy, StopBlockReason.None, "STOP_BUSY", ex.Message, null);
            }

            CloseGate(pluginId, operationId, "stop");

            var drain = await DrainAsync(pluginId, cancellationToken).ConfigureAwait(false);
            if (drain != DrainStatus.Drained)
            {
                var status = drain == DrainStatus.TimedOut ? StopGateStatus.TimedOut : StopGateStatus.Cancelled;
                return new StopGateResult(
                    status,
                    StopBlockReason.None,
                    drain == DrainStatus.TimedOut ? "STOP_DRAIN_TIMEOUT" : "STOP_CANCELLED",
                    $"navigation admission for '{pluginId}' did not drain ({drain})",
                    null);
            }

            var occupancy = _occupancy.Probe(pluginId);
            var block = BlockReason(occupancy);
            if (block != StopBlockReason.None)
            {
                return new StopGateResult(
                    StopGateStatus.Refused,
                    block,
                    "STOP_BLOCKED_" + block.ToString().ToUpperInvariant(),
                    $"plugin '{pluginId}' is still busy: {Describe(occupancy)}",
                    null);
            }

            lock (_sync)
            {
                if (_states.TryGetValue(pluginId, out var state))
                {
                    state.WorkCancellationRequested = true;
                    foreach (var work in state.Work.Values)
                    {
                        try
                        {
                            work.Cancellation.Cancel();
                        }
                        catch (ObjectDisposedException)
                        {
                            // The work completed concurrently; the count is authoritative.
                        }
                    }
                }
            }

            var deadline = _time.GetUtcNow() + _drainTimeout;
            while (true)
            {
                int work;
                lock (_sync)
                {
                    work = _states.TryGetValue(pluginId, out var state) ? state.Work.Count : 0;
                    if (work == 0)
                        break;
                }

                if (_time.GetUtcNow() >= deadline)
                {
                    return new StopGateResult(
                        StopGateStatus.Refused,
                        StopBlockReason.BackgroundWork,
                        "STOP_BLOCKED_BACKGROUNDWORK",
                        $"plugin '{pluginId}' still has {work} background work item(s)",
                        null);
                }

                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            }

            completed = true;
            return new StopGateResult(StopGateStatus.Acquired, StopBlockReason.None, null, string.Empty, lease);
        }
        catch (OperationCanceledException)
        {
            return new StopGateResult(StopGateStatus.Cancelled, StopBlockReason.None, "STOP_CANCELLED",
                "the stop gate was cancelled; the old instance keeps serving", null);
        }
        catch (Exception ex)
        {
            return new StopGateResult(StopGateStatus.Refused, StopBlockReason.None, "STOP_GATE_FAILED",
                ex.GetBaseException().Message, null);
        }
        finally
        {
            if (!completed)
            {
                // Return only this operation's ownership and close reason; a concurrent session or
                // activation close reason must remain in force.
                OpenGate(pluginId, operationId);
                if (lease is not null)
                {
                    lock (_sync)
                    {
                        if (_states.TryGetValue(pluginId, out var state))
                            state.WorkCancellationRequested = false;
                    }

                    await lease.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// Enters the stop gate when the caller already owns the operation lease for exactly this
    /// plugin/operation. The lease is never re-acquired, so an update/recovery holding it cannot
    /// deadlock against its own stop. Ownership and close reasons remain with the caller.
    /// </summary>
    public async ValueTask<StopGateResult> EnterStopUnderHeldOperationAsync(
        string pluginId,
        string operationId,
        PluginOperationLease held,
        CancellationToken cancellationToken = default)
    {
        if (held is null
            || held.IsDisposed
            || !string.Equals(held.PluginId, pluginId, StringComparison.Ordinal)
            || !string.Equals(held.OperationId, operationId, StringComparison.Ordinal))
        {
            return new StopGateResult(
                StopGateStatus.Refused,
                StopBlockReason.None,
                "OPERATION_LEASE_NOT_HELD",
                $"the caller did not present the live lease handle for '{pluginId}'",
                null);
        }

        lock (_sync)
        {
            if (!_states.TryGetValue(pluginId, out var owned)
                || !string.Equals(owned.OperationOwner, operationId, StringComparison.Ordinal))
            {
                return new StopGateResult(
                    StopGateStatus.Refused,
                    StopBlockReason.None,
                    "OPERATION_LEASE_NOT_HELD",
                    $"the presented lease is not the current operation owner for '{pluginId}'",
                    null);
            }
        }

        var completed = false;
        try
        {
        CloseGate(pluginId, operationId, "stop");

        var drain = await DrainAsync(pluginId, cancellationToken).ConfigureAwait(false);
        if (drain != DrainStatus.Drained)
        {
            return new StopGateResult(
                drain == DrainStatus.TimedOut ? StopGateStatus.TimedOut : StopGateStatus.Cancelled,
                StopBlockReason.None,
                drain == DrainStatus.TimedOut ? "STOP_DRAIN_TIMEOUT" : "STOP_CANCELLED",
                $"navigation admission for '{pluginId}' did not drain ({drain})",
                null);
        }

        var occupancy = _occupancy.Probe(pluginId);
        var block = BlockReason(occupancy);
        if (block != StopBlockReason.None)
        {
            return new StopGateResult(
                StopGateStatus.Refused,
                block,
                "STOP_BLOCKED_" + block.ToString().ToUpperInvariant(),
                $"plugin '{pluginId}' is still busy: {Describe(occupancy)}",
                null);
        }

        lock (_sync)
        {
            if (_states.TryGetValue(pluginId, out var state))
            {
                state.WorkCancellationRequested = true;
                foreach (var work in state.Work.Values)
                {
                    try
                    {
                        work.Cancellation.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // completed concurrently
                    }
                }
            }
        }

        var deadline = _time.GetUtcNow() + _drainTimeout;
        while (true)
        {
            int work;
            lock (_sync)
            {
                work = _states.TryGetValue(pluginId, out var state) ? state.Work.Count : 0;
                if (work == 0)
                    break;
            }

            if (_time.GetUtcNow() >= deadline)
            {
                return new StopGateResult(
                    StopGateStatus.Refused,
                    StopBlockReason.BackgroundWork,
                    "STOP_BLOCKED_BACKGROUNDWORK",
                    $"plugin '{pluginId}' still has {work} background work item(s)",
                    null);
            }

            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        }

        completed = true;
        return new StopGateResult(StopGateStatus.Acquired, StopBlockReason.None, null, string.Empty, null);
        }
        catch (OperationCanceledException)
        {
            return new StopGateResult(StopGateStatus.Cancelled, StopBlockReason.None, "STOP_CANCELLED",
                "the held stop gate was cancelled; the old instance keeps serving", null);
        }
        catch (Exception ex)
        {
            return new StopGateResult(StopGateStatus.Refused, StopBlockReason.None, "STOP_GATE_FAILED",
                ex.GetBaseException().Message, null);
        }
        finally
        {
            if (!completed)
            {
                OpenGate(pluginId, operationId);
                lock (_sync)
                {
                    if (_states.TryGetValue(pluginId, out var state))
                        state.WorkCancellationRequested = false;
                }
            }
        }
    }

    /// <summary>Marks the stop as completed and removes all close reasons owned by this operation.</summary>
    public void CompleteStop(string pluginId, string operationId)
    {
        lock (_sync)
        {
            if (!_states.TryGetValue(pluginId, out var state))
                return;
            state.CloseReasons.Remove(operationId);
            state.Stopped = true;
        }
    }

    public NavigationAdmissionLease BeginNavigation(string pluginId)
    {
        long generation;
        lock (_sync)
        {
            var state = GetOrCreate(pluginId);
            generation = state.CurrentGeneration;
            if (!state.Generations.TryGetValue(generation, out var occupancy))
            {
                occupancy = new GenerationOccupancy();
                state.Generations[generation] = occupancy;
            }

            occupancy.Navigation++;
        }

        return new NavigationAdmissionLease(this, pluginId, generation);
    }

    internal void ReleaseNavigation(NavigationAdmissionLease lease)
    {
        lock (_sync)
        {
            if (!_states.TryGetValue(lease.PluginId, out var state))
                return;
            if (!state.Generations.TryGetValue(lease.Generation, out var occupancy))
                return;
            if (occupancy.Navigation > 0)
                occupancy.Navigation--;

            if (occupancy.Navigation == 0
                && occupancy.Resources == 0
                && lease.Generation != state.CurrentGeneration)
            {
                state.Generations.Remove(lease.Generation);
            }

            if (state.Generations.Values.Sum(value => value.Navigation) == 0)
            {
                state.DrainCompletion?.TrySetResult();
                state.DrainCompletion = null;
            }
        }
    }

    public async ValueTask<DrainStatus> DrainAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        TaskCompletionSource? completion = null;
        lock (_sync)
        {
            var state = GetOrCreate(pluginId);
            if (state.Generations.Values.Sum(value => value.Navigation) == 0)
                return DrainStatus.Drained;
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            state.DrainCompletion = completion;
        }

        using var timeout = new CancellationTokenSource(_drainTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await completion.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            return DrainStatus.Drained;
        }
        catch (OperationCanceledException)
        {
            lock (_sync)
            {
                if (_states.TryGetValue(pluginId, out var state) && ReferenceEquals(state.DrainCompletion, completion))
                    state.DrainCompletion = null;
            }

            return timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested
                ? DrainStatus.TimedOut
                : DrainStatus.Cancelled;
        }
    }

    public BackgroundWorkLease RegisterWork(string pluginId, string workId)
    {
        lock (_sync)
        {
            var state = GetOrCreate(pluginId);
            if (state.Work.ContainsKey(workId))
            {
                throw new LeaseConflictException(
                    $"background work '{workId}' is already in flight for plugin '{pluginId}'; a duplicate registration must not overwrite it");
            }

            var work = new BackgroundWorkLease(this, pluginId, workId, new CancellationTokenSource());
            state.Work[workId] = work;
            return work;
        }
    }

    internal void ReleaseWork(string pluginId, string workId)
    {
        BackgroundWorkLease? work = null;
        lock (_sync)
        {
            if (_states.TryGetValue(pluginId, out var state) && state.Work.Remove(workId, out var removed))
                work = removed;
        }

        work?.Cancellation.Dispose();
    }

    public int WorkCount(string pluginId)
    {
        lock (_sync)
            return _states.TryGetValue(pluginId, out var state) ? state.Work.Count : 0;
    }

    public PluginResourceLease RegisterResource(string pluginId, long slotId, int alcId, long generation)
    {
        lock (_sync)
        {
            var state = GetOrCreate(pluginId);
            if (!state.Generations.TryGetValue(generation, out var occupancy))
            {
                occupancy = new GenerationOccupancy();
                state.Generations[generation] = occupancy;
            }

            occupancy.Resources++;
            var lease = new PluginResourceLease(
                this,
                pluginId,
                "res-" + Guid.NewGuid().ToString("N"),
                slotId,
                alcId,
                generation);
            state.Resources[lease.LeaseId] = lease;
            return lease;
        }
    }

    internal void ReleaseResource(PluginResourceLease lease)
    {
        lock (_sync)
        {
            if (!_states.TryGetValue(lease.PluginId, out var state))
                return;
            if (!state.Resources.Remove(lease.LeaseId))
                return;

            if (state.Generations.TryGetValue(lease.Generation, out var occupancy) && occupancy.Resources > 0)
                occupancy.Resources--;

            if (state.Generations.TryGetValue(lease.Generation, out occupancy)
                && occupancy.Navigation == 0
                && occupancy.Resources == 0
                && lease.Generation != state.CurrentGeneration)
            {
                state.Generations.Remove(lease.Generation);
            }
        }
    }

    public int ResourceCount(string pluginId)
    {
        lock (_sync)
            return _states.TryGetValue(pluginId, out var state) ? state.Resources.Count : 0;
    }

    public int ResourceCount(string pluginId, long generation)
    {
        lock (_sync)
            return _states.TryGetValue(pluginId, out var state)
                   && state.Generations.TryGetValue(generation, out var occupancy)
                ? occupancy.Resources
                : 0;
    }

    /// <summary>Closes the plugin's entry gate with a named owner. Multiple owners may coexist.</summary>
    public void CloseGate(string pluginId, string ownerId, string reasonCode)
    {
        lock (_gateLock)
        {
            lock (_sync)
            {
                var state = GetOrCreate(pluginId);
                state.CloseReasons[ownerId] = reasonCode;
            }
        }
    }

    /// <summary>
    /// Reopens the gate only when <paramref name="ownerId"/> owns the only remaining close reason and
    /// <paramref name="stillValid"/> confirms version/session/permission are still valid. A gate that
    /// was independently closed by a session/permission invalidation is never reopened here.
    /// </summary>
    public bool TryOpenGate(string pluginId, string ownerId, Func<bool> stillValid)
    {
        ArgumentNullException.ThrowIfNull(stillValid);
        lock (_gateLock)
        {
            lock (_sync)
            {
                if (!_states.TryGetValue(pluginId, out var state))
                    return false;
                if (state.CloseReasons.Count != 1 || !state.CloseReasons.ContainsKey(ownerId))
                    return false;
                if (!stillValid())
                    return false;

                state.CloseReasons.Remove(ownerId);
                return true;
            }
        }
    }

    public void OpenGate(string pluginId, string ownerId)
    {
        lock (_gateLock)
        {
            lock (_sync)
            {
                if (_states.TryGetValue(pluginId, out var state))
                    state.CloseReasons.Remove(ownerId);
            }
        }
    }

    private static StopBlockReason BlockReason(PluginOccupancy occupancy)
    {
        if (occupancy.UnloadPending)
            return StopBlockReason.Unloading;
        if (occupancy.SavingPages > 0)
            return StopBlockReason.SavingPages;
        if (occupancy.DirtyPages > 0)
            return StopBlockReason.DirtyPages;
        if (occupancy.Pages > 0)
            return StopBlockReason.Pages;
        if (occupancy.SubscriptionsActive)
            return StopBlockReason.Subscriptions;
        return StopBlockReason.None;
    }

    private static string Describe(PluginOccupancy occupancy) =>
        $"pages={occupancy.Pages}; dirty={occupancy.DirtyPages}; saving={occupancy.SavingPages}; "
        + $"subscriptions={occupancy.SubscriptionsActive}; unloadPending={occupancy.UnloadPending}";

    private PluginLeaseState GetOrCreate(string pluginId)
    {
        if (!_states.TryGetValue(pluginId, out var state))
        {
            state = new PluginLeaseState();
            _states[pluginId] = state;
        }

        return state;
    }

    private sealed class PluginLeaseState
    {
        public SemaphoreSlim Operation { get; } = new(1, 1);

        public string? OperationOwner { get; set; }

        public Dictionary<string, string> CloseReasons { get; } = new(StringComparer.Ordinal);

        public Dictionary<long, GenerationOccupancy> Generations { get; } = [];

        public long CurrentGeneration { get; set; }

        public TaskCompletionSource? DrainCompletion { get; set; }

        public Dictionary<string, BackgroundWorkLease> Work { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, PluginResourceLease> Resources { get; } = new(StringComparer.Ordinal);

        public bool WorkCancellationRequested { get; set; }

        public bool Stopped { get; set; }
    }

    private sealed class GenerationOccupancy
    {
        public int Navigation { get; set; }

        public int Resources { get; set; }
    }
}

public enum DrainStatus
{
    Drained,
    TimedOut,
    Cancelled,
}

public sealed class LeaseBusyException(string message) : InvalidOperationException(message);

public sealed class LeaseConflictException(string message) : InvalidOperationException(message);
