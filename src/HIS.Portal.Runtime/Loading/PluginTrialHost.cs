using System.Diagnostics;
using HIS.Portal.SDK.Packaging.Updates;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Runtime.Loading;

/// <summary>
/// Trial A host. Each candidate gets its own collectible ALC and a restricted context that exposes
/// only PluginId/Version; there is no session, navigation, capability, storage, notification or
/// event surface and nothing is registered with the instance registry or route gate. A Trial is
/// collected and released before the formal instance is created in a fresh ALC.
/// </summary>
public sealed class PluginTrialHost : IPluginTrialHost, IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly Dictionary<string, TrialSlot> _slots = new(StringComparer.Ordinal);
    private readonly TimeSpan _initializeTimeout;
    private readonly TimeSpan _healthTimeout;
    private readonly TimeSpan _releaseTimeout;
    private int _alcSequence;
    private int _disposed;

    /// <summary>Internal observation only: a weak reference cannot keep a Trial ALC alive.</summary>
    internal WeakReference? TestLastTrialWeakContext { get; private set; }

    /// <summary>Internal test observer; does not itself retain the ALC.</summary>
    internal Action<WeakReference>? TestTrialContextObserver { get; set; }

    public PluginTrialHost(
        TimeSpan? initializeTimeout = null,
        TimeSpan? healthTimeout = null,
        TimeSpan? releaseTimeout = null)
    {
        _initializeTimeout = initializeTimeout ?? TimeSpan.FromSeconds(10);
        _healthTimeout = healthTimeout ?? TimeSpan.FromSeconds(5);
        _releaseTimeout = releaseTimeout ?? TimeSpan.FromSeconds(5);
    }

    public IReadOnlyList<string> ActiveTrialIds
    {
        get
        {
            lock (_sync)
                return _slots.Keys.ToArray();
        }
    }

    public async ValueTask<TrialStartResult> StartTrialAsync(
        TrialStartRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var alcId = Interlocked.Increment(ref _alcSequence);
        var alcName = $"trial:{request.PluginId.Value}:{request.Version}:{alcId}";
        var attempt = await TrialPluginLoader
            .LoadAsync(request.Material, alcName, alcId, cancellationToken)
            .ConfigureAwait(false);
        if (!attempt.Loaded || attempt.Plugin is null)
            return TrialStartResult.Reject(attempt.ReasonCode ?? UpdateReasonCodes.TrialStartFailed, attempt.Detail);

        var plugin = attempt.Plugin;
        var trialId = $"{request.PluginId.Value}:{request.TransactionId}:{alcId}";
        TestLastTrialWeakContext = attempt.Plugin!.ContextReference;
        TestTrialContextObserver?.Invoke(attempt.Plugin.ContextReference);
        var context = new RestrictedTrialContext(request.PluginId, request.Version);

        var initialize = await RunBoundedAsync(
            token => plugin.Instance.InitializeTrialAsync(context, token),
            request.InitializeTimeout ?? _initializeTimeout,
            cancellationToken,
            "InitializeTrialAsync").ConfigureAwait(false);
        if (!initialize.Completed)
        {
            // A still-running callback keeps lifecycle ownership. The candidate is never committed;
            // the ALC stays tracked until the process exits instead of being force-unloaded.
            Track(trialId, plugin);
            return new TrialStartResult(false, false, UpdateReasonCodes.TrialStartFailed, initialize.Detail, trialId, alcId);
        }

        if (initialize.Error is not null)
        {
            Unload(plugin);
            return TrialStartResult.Reject(UpdateReasonCodes.TrialStartFailed, initialize.Error.GetBaseException().Message);
        }

        var health = await CheckHealthCoreAsync(plugin, request.HealthTimeout ?? _healthTimeout, cancellationToken).ConfigureAwait(false);
        Track(trialId, plugin);
        if (!health.Completed)
            return new TrialStartResult(false, false, UpdateReasonCodes.TrialUnhealthy, health.Detail, trialId, alcId);

        if (health.Error is not null)
            return new TrialStartResult(false, false, UpdateReasonCodes.TrialUnhealthy, health.Error.GetBaseException().Message, trialId, alcId);

        if (health.Result is null || !health.Result.IsHealthy)
        {
            return new TrialStartResult(
                false,
                false,
                UpdateReasonCodes.TrialUnhealthy,
                health.Result?.ReasonCode + ": " + health.Result?.Message,
                trialId,
                alcId);
        }

        return TrialStartResult.Ok(trialId, alcId);
    }

    public async ValueTask<PluginHealthResult> CheckHealthAsync(
        string trialId,
        CancellationToken cancellationToken = default)
    {
        TrialSlot slot;
        lock (_sync)
        {
            if (!_slots.TryGetValue(trialId, out slot!))
                return PluginHealthResult.Unhealthy(UpdateReasonCodes.TrialStartFailed, "the trial is not active");
        }

        var health = await CheckHealthCoreAsync(slot.Plugin, _healthTimeout, cancellationToken).ConfigureAwait(false);
        if (!health.Completed || health.Error is not null || health.Result is null)
        {
            return PluginHealthResult.Unhealthy(
                UpdateReasonCodes.TrialUnhealthy,
                health.Error?.GetBaseException().Message ?? health.Detail);
        }

        return health.Result;
    }

    public async ValueTask<TrialReleaseResult> ReleaseTrialAsync(
        string trialId,
        CancellationToken cancellationToken = default)
    {
        TrialSlot? slot;
        lock (_sync)
        {
            if (!_slots.Remove(trialId, out slot))
                return TrialReleaseResult.Ok(pending: false);
        }

        var plugin = slot.Plugin;
        var release = await RunBoundedAsync(
            token => plugin.Instance.ReleaseTrialAsync(token),
            _releaseTimeout,
            cancellationToken,
            "ReleaseTrialAsync").ConfigureAwait(false);

        // Drop every strong reference before asking for collection. The ALC/instance weak references
        // are the only remaining observation; the formal instance never reuses them.
        slot.DropReferences();
        var contextReference = plugin.ContextReference;
        var instanceReference = plugin.InstanceReference;
        try
        {
            plugin.Context.Unload();
        }
        catch
        {
            // Unload only initiates collection; the weak-reference observation is the evidence.
        }

        plugin = null!;
        var reclaimed = await ObserveWeakUnloadAsync(contextReference, instanceReference).ConfigureAwait(false);

        if (!release.Completed)
            return TrialReleaseResult.Reject(UpdateReasonCodes.TrialReleaseFailed, release.Detail);

        if (release.Error is not null)
            return TrialReleaseResult.Reject(UpdateReasonCodes.TrialReleaseFailed, release.Error.GetBaseException().Message);

        return reclaimed
            ? TrialReleaseResult.Ok(pending: false)
            : new TrialReleaseResult(true, true, UpdateReasonCodes.TrialReleaseFailed, "ReleaseTrialAsync returned but the ALC/instance is still alive");
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        string[] ids;
        lock (_sync)
            ids = _slots.Keys.ToArray();
        foreach (var id in ids)
            await ReleaseTrialAsync(id).ConfigureAwait(false);
    }

    private void Track(string trialId, LoadedTrialPlugin plugin)
    {
        lock (_sync)
            _slots[trialId] = new TrialSlot(plugin);
    }

    private static async ValueTask<BoundedCall> RunBoundedAsync(
        Func<CancellationToken, ValueTask> action,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string phase)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        var call = action(timeoutSource.Token).AsTask();
        try
        {
            await call.WaitAsync(timeoutSource.Token).ConfigureAwait(false);
            return new BoundedCall(true, null, phase + " completed");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new BoundedCall(false, null, $"{phase} did not complete within {timeout}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new BoundedCall(true, ex, ex.GetBaseException().Message);
        }
    }

    private static async ValueTask<HealthCall> CheckHealthCoreAsync(
        LoadedTrialPlugin plugin,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            var result = await plugin.Instance
                .CheckHealthAsync(new TrialHealthContext(), timeoutSource.Token)
                .AsTask()
                .WaitAsync(timeoutSource.Token)
                .ConfigureAwait(false);
            return new HealthCall(true, null, result, "CheckHealthAsync completed");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new HealthCall(false, null, null, $"CheckHealthAsync did not complete within {timeout}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new HealthCall(true, ex, null, ex.GetBaseException().Message);
        }
    }

    private static void Unload(LoadedTrialPlugin plugin)
    {
        try
        {
            plugin.Context.Unload();
        }
        catch
        {
            // Unload only initiates collection; the weak-reference observation is the evidence.
        }
    }

    private static async ValueTask<bool> ObserveWeakUnloadAsync(WeakReference context, WeakReference instance)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            if (!context.IsAlive && !instance.IsAlive)
                return true;

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(50).ConfigureAwait(false);
        }

        return !context.IsAlive && !instance.IsAlive;
    }

    private sealed class TrialSlot(LoadedTrialPlugin plugin)
    {
        private LoadedTrialPlugin? _plugin = plugin;

        public LoadedTrialPlugin Plugin => _plugin
            ?? throw new InvalidOperationException("the trial was already released");

        public void DropReferences() => _plugin = null;
    }

    private sealed class RestrictedTrialContext(PluginId pluginId, string version) : ITrialPluginContext
    {
        public PluginId PluginId { get; } = pluginId;

        public string Version { get; } = version;
    }

    private sealed class TrialHealthContext : IPluginHealthContext
    {
        public DateTimeOffset UtcNow { get; } = DateTimeOffset.UtcNow;
    }

    private readonly record struct BoundedCall(bool Completed, Exception? Error, string Detail);

    private readonly record struct HealthCall(bool Completed, Exception? Error, PluginHealthResult? Result, string Detail);
}
