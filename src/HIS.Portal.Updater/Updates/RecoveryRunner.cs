using HIS.Portal.SDK.Packaging.Updates;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Updater.Updates;

public sealed record PluginRecoveryResult(
    string PluginId,
    string Outcome,
    string? ReasonCode,
    string Detail,
    int? Generation,
    string? ActiveVersion,
    bool AwaitingSession,
    IReadOnlyList<UpdateStep> Steps)
{
    public bool Succeeded => Outcome is "Ready" or "AlreadyRecovered" or "Disabled" or "Skipped";
}

public sealed record RecoveryReport(IReadOnlyList<PluginRecoveryResult> Results, DateTimeOffset At)
{
    public int Failed => Results.Count(result => !result.Succeeded);
}

/// <summary>
/// P2-072: maps the State R1 recovery plan (short locks) onto the real host ports. R2 starts outside
/// every store lock; R3 is a fresh CAS through the updater helpers. A recovery plan is only executed
/// with its exact expected binding; a conflict stops the instance that was just started and never
/// overwrites a concurrent winner. Repeated recovery of the same committed revision is a no-op.
/// </summary>
public sealed class RecoveryRunner
{
    private readonly string _storeRoot;
    private readonly PluginUpdater _updater;
    private readonly Action<string, string>? _log;
    private readonly object _sync = new();
    private readonly Dictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _completed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _awaiting = new(StringComparer.Ordinal);

    public RecoveryRunner(string storeRoot, PluginUpdater updater, Action<string, string>? log = null)
    {
        _storeRoot = StateStoreLayout.NormalizeRoot(storeRoot);
        _updater = updater ?? throw new ArgumentNullException(nameof(updater));
        _log = log;
    }

    public async ValueTask<RecoveryReport> RecoverAllAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<PluginRecoveryResult>();
        IReadOnlyList<string> ids;
        try
        {
            ids = new StateStore(_storeRoot).ListInitializedPlugins();
        }
        catch (Exception ex) when (ex is StateException or IOException or UnauthorizedAccessException)
        {
            _log?.Invoke("recovery", "index unreadable: " + ex.Message);
            return new RecoveryReport(results, DateTimeOffset.UtcNow);
        }

        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                results.Add(await RecoverAsync(new PluginId(id), cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log?.Invoke("recovery", $"plugin '{id}' recovery failed: {ex.GetBaseException().Message}");
                results.Add(new PluginRecoveryResult(id, "Failed", UpdateReasonCodes.RollbackFailed, ex.GetBaseException().Message, null, null, false, []));
            }
        }

        return new RecoveryReport(results, DateTimeOffset.UtcNow);
    }

    public async ValueTask<PluginRecoveryResult> RecoverAsync(PluginId pluginId, CancellationToken cancellationToken = default)
    {
        var gate = Gate(pluginId.Value);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var operationId = "recover-" + Guid.NewGuid().ToString("N");
        var operation = await BeginRecoveryOperationAsync(pluginId, operationId, gate, cancellationToken).ConfigureAwait(false);
        if (!operation.Acquired)
        {
            gate.Release();
            return new PluginRecoveryResult(pluginId.Value, "Busy", operation.ReasonCode ?? UpdateReasonCodes.StopGateBusy,
                "the shared S4 operation lease is busy: " + operation.Detail, null, null, false, []);
        }

        using var operationContext = _updater.EnterOperationContext(operationId);

        try
        {
            var plan = new StateStore(_storeRoot).Recover(pluginId);
            var steps = new List<UpdateStep>();
            switch (plan.Outcome)
            {
                case RecoveryOutcome.NotBootstrapped:
                case RecoveryOutcome.InitializedEmpty:
                case RecoveryOutcome.Tombstoned:
                    return new PluginRecoveryResult(pluginId.Value, "Skipped", plan.ReasonCode, plan.Message, plan.Snapshot?.Generation, plan.Snapshot?.CommittedActiveVersion, false, steps);

                case RecoveryOutcome.Disabled:
                    return new PluginRecoveryResult(pluginId.Value, "Disabled", plan.ReasonCode, plan.Message, plan.Snapshot?.Generation, plan.Snapshot?.CommittedActiveVersion, false, steps);

                case RecoveryOutcome.AwaitingSession:
                    lock (_sync)
                        _awaiting.Add(pluginId.Value);
                    return new PluginRecoveryResult(pluginId.Value, "AwaitingSession", plan.ReasonCode, plan.Message, plan.Snapshot?.Generation, plan.Snapshot?.CommittedActiveVersion, true, steps);

                case RecoveryOutcome.FailClosed:
                    if (plan.Snapshot is null)
                        return new PluginRecoveryResult(pluginId.Value, "FailedClosed", plan.ReasonCode, plan.Message, null, null, false, steps);
                    {
                        var disabled = await _updater.TryDisableFailClosedAsync(plan.Snapshot, plan.ReasonCode, plan.Message, steps, cancellationToken).ConfigureAwait(false);
                        return ToResult(pluginId.Value, disabled, steps);
                    }
            }

            var snapshot = plan.Snapshot;
            if (snapshot is null)
                return new PluginRecoveryResult(pluginId.Value, "Failed", UpdateReasonCodes.StateReadFailed, "recovery plan has no snapshot", null, null, false, steps);

            var key = Key(snapshot);
            lock (_sync)
            {
                if (_completed.TryGetValue(pluginId.Value, out var completed) && string.Equals(completed, key, StringComparison.Ordinal))
                {
                    return new PluginRecoveryResult(pluginId.Value, "AlreadyRecovered", UpdateReasonCodes.AlreadyRecovered,
                        "the same committed revision was already recovered", snapshot.Generation, snapshot.CommittedActiveVersion, false, steps);
                }
            }

            var outcome = plan.PlannedAction switch
            {
                "T12_CONTINUE_ROLLBACK" => await _updater.ContinueRollbackAsync(snapshot, steps, cancellationToken).ConfigureAwait(false),
                "ISOLATE_CANDIDATE_RESTORE_PRETRIAL" => await _updater.RecoverPreparedAsync(snapshot, steps, cancellationToken).ConfigureAwait(false),
                "T10A_SERVICE_READY_CAS" => await _updater.RecoverT10aAsync(snapshot, steps, cancellationToken).ConfigureAwait(false),
                "T12A_SERVICE_READY_CAS" => await _updater.RecoverT12aAsync(snapshot, steps, cancellationToken).ConfigureAwait(false),
                "COLD_START_INSTANCE_GATE" => await _updater.RecoverReadyAsync(snapshot, steps, cancellationToken).ConfigureAwait(false),
                "LOGIN_THEN_T10A" => await _updater.ResumeAwaitingSessionAsync(pluginId, steps, cancellationToken).ConfigureAwait(false),
                _ => PluginUpdateOutcome.Failure(snapshot.Transaction.Id, UpdateReasonCodes.RecoveryDisabled,
                    $"unhandled recovery action '{plan.PlannedAction}'", steps),
            };

            if (outcome.Succeeded || outcome.AwaitingSession)
            {
                lock (_sync)
                {
                    _completed[pluginId.Value] = key;
                    if (outcome.AwaitingSession)
                        _awaiting.Add(pluginId.Value);
                    else
                        _awaiting.Remove(pluginId.Value);
                }
            }

            return ToResult(pluginId.Value, outcome, steps);
        }
        catch (StateConflictException ex)
        {
            return new PluginRecoveryResult(pluginId.Value, "Conflict", UpdateReasonCodes.StateConflict, ex.Message, null, null, false, []);
        }
        catch (StateException ex)
        {
            return new PluginRecoveryResult(pluginId.Value, "FailedClosed", ex.Code, ex.Message, null, null, false, []);
        }
        finally
        {
            await _updater.EndOperationAsync(pluginId, operationId, CancellationToken.None).ConfigureAwait(false);
            gate.Release();
        }
    }

    /// <summary>
    /// Login/session event entry. Only plugins currently waiting are resumed, once; a concurrent
    /// second event is serialized by the per-plugin gate and then observes the committed result.
    /// </summary>
    public async ValueTask<IReadOnlyList<PluginRecoveryResult>> ResumeAllAwaitingAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<PluginRecoveryResult>();
        IReadOnlyList<string> ids;
        try
        {
            ids = new StateStore(_storeRoot).ListInitializedPlugins();
        }
        catch (Exception ex) when (ex is StateException or IOException or UnauthorizedAccessException)
        {
            _log?.Invoke("recovery", "login scan could not read the index: " + ex.Message);
            return results;
        }

        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await ResumeAwaitingAsync(new PluginId(id), cancellationToken).ConfigureAwait(false);
            if (result.Outcome is not "AlreadyRecovered")
                results.Add(result);
        }

        return results;
    }

    public async ValueTask<PluginRecoveryResult> ResumeAwaitingAsync(PluginId pluginId, CancellationToken cancellationToken = default)
    {
        PluginStateSnapshot? discovery;
        try
        {
            discovery = new StateStore(_storeRoot).ReadActiveSnapshot(pluginId);
        }
        catch (StateException ex)
        {
            return new PluginRecoveryResult(pluginId.Value, "FailedClosed", ex.Code, ex.Message, null, null, false, []);
        }

        lock (_sync)
        {
            if (discovery is null || discovery.Transaction.StartPhase != StartPhase.AwaitingSession)
            {
                if (!_awaiting.Contains(pluginId.Value))
                    return new PluginRecoveryResult(pluginId.Value, "AlreadyRecovered", UpdateReasonCodes.AlreadyRecovered, "plugin is not waiting for a session", null, null, false, []);
            }
            else
            {
                // The login event may arrive before the normal Apply path registered the in-memory
                // marker. The durable AwaitingSession phase is the authority, so discover it here.
                _awaiting.Add(pluginId.Value);
            }
        }

        var gate = Gate(pluginId.Value);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var operationId = "resume-" + Guid.NewGuid().ToString("N");
        var operation = await BeginRecoveryOperationAsync(pluginId, operationId, gate, cancellationToken).ConfigureAwait(false);
        if (!operation.Acquired)
        {
            gate.Release();
            return new PluginRecoveryResult(pluginId.Value, "Busy", operation.ReasonCode ?? UpdateReasonCodes.StopGateBusy,
                "the shared S4 operation lease is busy: " + operation.Detail, null, null, false, []);
        }

        using var operationContext = _updater.EnterOperationContext(operationId);

        try
        {
            PluginStateSnapshot? snapshot;
            try
            {
                snapshot = new StateStore(_storeRoot).ReadActiveSnapshot(pluginId);
            }
            catch (StateException ex)
            {
                return new PluginRecoveryResult(pluginId.Value, "FailedClosed", ex.Code, ex.Message, null, null, false, []);
            }

            if (snapshot is null)
                return new PluginRecoveryResult(pluginId.Value, "Skipped", UpdateReasonCodes.StateReadFailed, "no snapshot", null, null, false, []);

            var steps = new List<UpdateStep>();
            var outcome = await _updater.ResumeAwaitingSessionAsync(pluginId, steps, cancellationToken).ConfigureAwait(false);
            lock (_sync)
            {
                if (outcome.Succeeded && !outcome.AwaitingSession)
                    _awaiting.Remove(pluginId.Value);
            }

            if (outcome.Succeeded && !outcome.AwaitingSession)
            {
                lock (_sync)
                    _completed[pluginId.Value] = Key(snapshot);
            }

            return ToResult(pluginId.Value, outcome, steps);
        }
        catch (StateConflictException ex)
        {
            return new PluginRecoveryResult(pluginId.Value, "Conflict", UpdateReasonCodes.StateConflict, ex.Message, null, null, false, []);
        }
        finally
        {
            await _updater.EndOperationAsync(pluginId, operationId, CancellationToken.None).ConfigureAwait(false);
            gate.Release();
        }
    }

    public IReadOnlyList<string> AwaitingPlugins
    {
        get
        {
            lock (_sync)
                return _awaiting.ToArray();
        }
    }

    private SemaphoreSlim Gate(string pluginId)
    {
        lock (_sync)
        {
            if (!_gates.TryGetValue(pluginId, out var gate))
            {
                gate = new SemaphoreSlim(1, 1);
                _gates[pluginId] = gate;
            }

            return gate;
        }
    }

    private async ValueTask<OperationLeaseView> BeginRecoveryOperationAsync(
        PluginId pluginId,
        string operationId,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _updater.BeginOperationAsync(pluginId, operationId, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Cancellation/exception before entering the method body must not strand the per-plugin gate.
            gate.Release();
            throw;
        }
    }

    private static string Key(PluginStateSnapshot snapshot) =>
        $"{snapshot.SnapshotHash}|{snapshot.Generation}|{snapshot.Revision}";

    private static PluginRecoveryResult ToResult(string pluginId, PluginUpdateOutcome outcome, List<UpdateStep> steps) =>
        new(
            pluginId,
            outcome.Succeeded ? "Ready" : outcome.AwaitingSession ? "AwaitingSession" : outcome.RolledBack ? "RolledBack" : "Failed",
            outcome.ReasonCode,
            outcome.Detail,
            outcome.Generation,
            outcome.ActiveVersion,
            outcome.AwaitingSession,
            steps);
}
