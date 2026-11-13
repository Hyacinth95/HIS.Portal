using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.Runtime.Routing;
using HIS.Portal.Runtime.Security;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Runtime.Leases;

public sealed record PluginStopOutcome(
    bool Stopped,
    bool Pending,
    string? ReasonCode,
    StopBlockReason BlockReason,
    string Detail)
{
    public static PluginStopOutcome Ok(bool pending, string detail) => new(true, pending, null, StopBlockReason.None, detail);

    public static PluginStopOutcome Reject(string reasonCode, string detail, StopBlockReason block = StopBlockReason.None) =>
        new(false, false, reasonCode, block, detail);
}

/// <summary>
/// The one stop sequence used by explicit stop, activation, user switch, updater and automatic stop:
/// shared operation lease → close new entries → drain navigation → check pages/drafts/saving/work/
/// subscriptions/resources → <c>CanStopAsync</c>/<c>StopAsync</c> (inside the runtime) → cleanup →
/// unload. A refusal or timeout restores the gate and keeps the old instance serving; nothing is
/// released early.
/// </summary>
public sealed class PluginStopCoordinator(
    PluginRuntime runtime,
    PluginLeaseService leases,
    PluginInstanceRegistry? registry = null)
{
    public ValueTask<PluginStopOutcome> StopAndUnloadAsync(
        PluginId pluginId,
        string operationId,
        CancellationToken cancellationToken = default)
        => StopCoreAsync(pluginId, operationId, transitionHeld: false, operationHeld: false, heldLease: null, waitForLease: true, cancellationToken);

    /// <summary>
    /// Entry for an update/recovery that already owns the shared operation lease from its outer
    /// entry. The coordinator still performs the S4 gate/drain/occupancy/work checks and the
    /// controlled stop, but it never re-acquires the same lease.
    /// </summary>
    public ValueTask<PluginStopOutcome> StopUnderHeldOperationAsync(
        PluginId pluginId,
        string operationId,
        PluginOperationLease heldLease,
        CancellationToken cancellationToken = default)
        => StopCoreAsync(pluginId, operationId, transitionHeld: false, operationHeld: true, heldLease, waitForLease: true, cancellationToken);

    /// <summary>Stops only the exact expected formal instance while the caller holds the operation lease.</summary>
    public async ValueTask<PluginStopOutcome> StopExactUnderHeldOperationAsync(
        PluginId pluginId,
        string operationId,
        PluginOperationLease heldLease,
        PluginInstanceBinding expected,
        CancellationToken cancellationToken = default)
    {
        var gate = await leases.EnterStopUnderHeldOperationAsync(pluginId.Value, operationId, heldLease, cancellationToken).ConfigureAwait(false);
        if (!gate.Acquired)
            return PluginStopOutcome.Reject("GATE_" + (gate.ReasonCode ?? "STOP_REFUSED"), gate.Detail, gate.BlockReason);

        var stopping = false;
        var actuallyStopped = false;
        try
        {
            registry?.MarkStopping(pluginId, expected.AlcId);
            stopping = true;
            using (PluginRuntime.EnterCoordinatedStop(pluginId))
            {
                var result = await runtime.StopAndUnloadExactAsync(expected, cancellationToken).ConfigureAwait(false);
                if (!result.Unloaded && !result.Pending)
                    return PluginStopOutcome.Reject("STALE_INSTANCE", result.Detail);

                actuallyStopped = true;
                leases.CompleteStop(pluginId.Value, operationId);
                return PluginStopOutcome.Ok(result.Pending, result.Detail);
            }
        }
        catch (OperationCanceledException)
        {
            return PluginStopOutcome.Reject("STOP_CANCELLED", "the exact stop was cancelled");
        }
        catch (Exception ex)
        {
            return PluginStopOutcome.Reject("STOP_FAILED", ex.GetBaseException().Message);
        }
        finally
        {
            if (stopping && !actuallyStopped)
            {
                var runtimeState = runtime.GetState(pluginId);
                if (runtimeState == PluginInstanceState.Started)
                    registry?.TryRestoreReady(pluginId, expected, "exact-stop-refused");
                leases.OpenGate(pluginId.Value, operationId);
            }
        }
    }

    /// <summary>
    /// Auto-stop entry: the runtime's automatic worker already owns <c>slot.Transition</c>, so the
    /// shared coordinator performs the same gate/work/resource checks and the same unload without
    /// re-waiting for that transition.
    /// </summary>
    public ValueTask<PluginStopOutcome> StopHeldInstanceAsync(
        PluginId pluginId,
        string operationId,
        CancellationToken cancellationToken = default)
        => StopCoreAsync(pluginId, operationId, transitionHeld: true, operationHeld: false, heldLease: null, waitForLease: false, cancellationToken);

    private async ValueTask<PluginStopOutcome> StopCoreAsync(
        PluginId pluginId,
        string operationId,
        bool transitionHeld,
        bool operationHeld,
        PluginOperationLease? heldLease,
        bool waitForLease,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);

        var gate = operationHeld
            ? await leases.EnterStopUnderHeldOperationAsync(pluginId.Value, operationId, heldLease!, cancellationToken).ConfigureAwait(false)
            : await leases.TryBeginStopAsync(pluginId.Value, operationId, cancellationToken, waitForLease).ConfigureAwait(false);
        if (!gate.Acquired)
            return PluginStopOutcome.Reject("GATE_" + (gate.ReasonCode ?? "STOP_REFUSED"), gate.Detail, gate.BlockReason);

        var lease = gate.Lease!;
        PluginInstanceBinding? binding = null;
        var stopping = false;
        var actuallyStopped = false;
        try
        {
            if (runtime.TryGetInstanceBinding(pluginId, out var current))
            {
                binding = current;
                registry?.MarkStopping(pluginId, current.AlcId);
                stopping = true;
            }

            using (PluginRuntime.EnterCoordinatedStop(pluginId))
            {
                var result = transitionHeld
                    ? await runtime.StopAndUnloadHeldAsync(pluginId, cancellationToken).ConfigureAwait(false)
                    : await runtime.StopAndUnloadAsync(pluginId, cancellationToken).ConfigureAwait(false);
                if (!result.Unloaded && !result.Pending)
                    return PluginStopOutcome.Reject("RUNTIME_STOP_REFUSED",
                        string.IsNullOrWhiteSpace(result.Detail)
                            ? $"runtime stop returned unloaded={result.Unloaded} pending={result.Pending}"
                            : result.Detail);

                actuallyStopped = true;
                leases.CompleteStop(pluginId.Value, operationId);
                return PluginStopOutcome.Ok(result.Pending, result.Detail);
            }
        }
        catch (OperationCanceledException)
        {
            return PluginStopOutcome.Reject("STOP_CANCELLED", "the stop was cancelled; the old instance keeps serving");
        }
        catch (Exception ex)
        {
            return PluginStopOutcome.Reject("STOP_FAILED", ex.GetBaseException().Message);
        }
        finally
        {
            // A Stopping record that never actually stopped must return to Ready for the same
            // instance. An irreversible stop / pending ALC keeps the irreversible state and is never
            // resurrected; a removed (winning) record is never re-added.
            if (stopping && !actuallyStopped && binding is { } original)
            {
                var runtimeState = runtime.GetState(pluginId);
                if (runtimeState == PluginInstanceState.Started)
                    registry?.TryRestoreReady(pluginId, original, "stop-refused");
            }

            if (lease is not null)
                await lease.DisposeAsync().ConfigureAwait(false);
        }
    }
}
