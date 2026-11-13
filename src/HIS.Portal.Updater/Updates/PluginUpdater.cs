using System.Security.Cryptography;
using HIS.Portal.Packaging;
using HIS.Portal.Packaging.Trust;
using HIS.Portal.SDK.Manifest;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Packaging.Updates;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Updater.Updates;

public sealed record PluginUpdateRequest
{
    public required PluginId PluginId { get; init; }

    public required string Version { get; init; }

    public string? TransactionId { get; init; }

    public string? LocalPackagePath { get; init; }

    public Uri? PackageUri { get; init; }

    public string? ExpectedSha256 { get; init; }

    /// <summary>Non-production neutral policy: every formal start, including T10a, needs a session.</summary>
    public bool RequiresSession { get; init; } = true;
}

public sealed record UpdateStep(string Name, bool Ok, string Detail, DateTimeOffset At);

public sealed record PluginUpdateOutcome(
    bool Succeeded,
    bool AwaitingSession,
    bool RolledBack,
    string? ReasonCode,
    string Detail,
    string TransactionId,
    int? Generation,
    string? ActiveVersion,
    string? RoutePublication,
    bool ServiceReady,
    IReadOnlyList<UpdateStep> Steps)
{
    public static PluginUpdateOutcome Failure(string txn, string reasonCode, string detail, IReadOnlyList<UpdateStep> steps, bool rolledBack = false) =>
        new(false, false, rolledBack, reasonCode, detail, txn, null, null, null, false, steps);
}

/// <summary>
/// P2-070/P2-071 orchestration: bounded staging → S1 verification/import → Prepared capture →
/// stop/drain gate → Trial A/health → RunningTrial → global-gate revalidation → T10 → Trial release
/// → formal start → Publishing/true/Prepared/Published CAS → in-memory gate swap. Every authoritative
/// write is a State CAS with the complete expected binding and is performed only while the Host has
/// released its shared store ownership.
/// </summary>
public sealed class PluginUpdater
{
    private readonly string _storeRoot;
    private readonly IPluginUpdateHost _host;
    private readonly PackageVerifier _verifier;
    private readonly ITimeProvider _time;
    private readonly DependencyRevalidator _dependencies;
    private readonly UpdateFileStore _files;
    private readonly Action<string, string>? _log;
    private readonly TimeSpan _ownershipTimeout;
    private readonly AsyncLocal<string?> _operationContext = new();

    internal IDisposable EnterOperationContext(string operationId)
    {
        var previous = _operationContext.Value;
        _operationContext.Value = operationId;
        return new OperationContextScope(this, previous);
    }

    private string OperationIdFor(string txnId) => _operationContext.Value ?? "update-" + txnId;

    private sealed class OperationContextScope(PluginUpdater owner, string? previous) : IDisposable
    {
        public void Dispose() => owner._operationContext.Value = previous;
    }

    /// <summary>
    /// Explicit non-production fault injection used by the Windows kill/restart E2E. Production never
    /// sets it and the orchestration has no environment-variable branch.
    /// </summary>
    public Func<string, CancellationToken, ValueTask>? FaultHook { get; set; }

    /// <summary>Raised after ApplyCoreAsync has fully returned and its operation lease/finally ran.</summary>
    public event Action<PluginId>? OperationCompleted;

    /// <summary>Test-only T10 precheck probe; never set by production composition.</summary>
    internal Func<PluginStateSnapshot, IReadOnlyDictionary<string, PluginStateSnapshot>, (bool Ok, string Detail)>? TestT10Precheck { get; set; }

    /// <summary>Test-only T10b probe; never set by production composition.</summary>
    public Func<PluginStateSnapshot, IReadOnlyDictionary<string, PluginStateSnapshot>, (bool Ok, string Detail)>? TestT10bPrecheck { get; set; }

    /// <summary>Test-only async barrier after T12 fallback evidence is built, before its CAS.</summary>
    internal Func<Task>? TestAfterT12Evidence { get; set; }

    /// <summary>Test-only async barrier after AwaitingSession preconditions are observed, before its CAS.</summary>
    internal Func<Task>? TestBeforeAwaitingSessionCas { get; set; }

    /// <summary>Test-only durable-commit barrier; never set by production composition.</summary>
    public Func<PluginStateSnapshot, CancellationToken, ValueTask>? TestAfterDurableCommit { get; set; }

    public PluginUpdater(
        string storeRoot,
        IPluginUpdateHost host,
        PackageVerifier verifier,
        ITimeProvider time,
        DependencyRevalidator? dependencies = null,
        UpdateFileStore? files = null,
        Action<string, string>? log = null,
        TimeSpan? ownershipTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeRoot);
        _storeRoot = StateStoreLayout.NormalizeRoot(storeRoot);
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _dependencies = dependencies ?? new DependencyRevalidator(_storeRoot);
        _files = files ?? new UpdateFileStore(_storeRoot, verifier);
        _log = log;
        _ownershipTimeout = ownershipTimeout ?? TimeSpan.FromSeconds(10);
    }

    public async ValueTask<PluginUpdateOutcome> ApplyAsync(
        PluginUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await ApplyCoreAsync(request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            OperationCompleted?.Invoke(request.PluginId);
        }
    }

    private async ValueTask<PluginUpdateOutcome> ApplyCoreAsync(
        PluginUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var txnId = string.IsNullOrWhiteSpace(request.TransactionId)
            ? "s5-" + DateTime.UtcNow.ToString("yyMMddHHmmssfff") + "-" + Guid.NewGuid().ToString("N")[..6]
            : request.TransactionId;
        var steps = new List<UpdateStep>();
        void Step(string name, bool ok, string detail) =>
            steps.Add(new UpdateStep(name, ok, detail, _time.UtcNow));

        var operationId = "update-" + txnId;
        var prepared = false;
        var trialId = string.Empty;
        var trialReleased = false;
        StagedCandidate? staged = null;
        PluginStateSnapshot? beforePrepared = null;

        var operationLease = await _host.StopGate.BeginOperationAsync(request.PluginId, operationId, cancellationToken).ConfigureAwait(false);
        if (!operationLease.Acquired)
        {
            return PluginUpdateOutcome.Failure(
                txnId,
                operationLease.ReasonCode ?? UpdateReasonCodes.StopGateBusy,
                "the shared S4 operation lease is busy; no update state was touched: " + operationLease.Detail,
                steps);
        }

        using var operationScope = EnterOperationContext(operationId);

        try
        {
            // Bootstrap is an authoritative write. It happens before import so the namespace is
            // registered before versions/ exists; otherwise the store correctly fails closed.
            var bootstrap = await EnsureBootstrappedAsync(request.PluginId, txnId, Step, cancellationToken).ConfigureAwait(false);
            if (!bootstrap.Ok)
                return PluginUpdateOutcome.Failure(txnId, bootstrap.ReasonCode!, bootstrap.Detail, steps);

            beforePrepared = await ReadCurrentAsync(request.PluginId, cancellationToken).ConfigureAwait(false);
            if (beforePrepared is null)
                return PluginUpdateOutcome.Failure(txnId, UpdateReasonCodes.StateReadFailed, "the plugin has no initialized snapshot after bootstrap", steps);

            staged = await _files.StageAsync(
                request.PluginId,
                request.Version,
                txnId,
                request.LocalPackagePath,
                request.PackageUri,
                request.ExpectedSha256,
                cancellationToken).ConfigureAwait(false);
            Step("staged", true, $"{staged.Package.Identity.PluginId}/{staged.Package.Identity.Version} {staged.PackageHash}");

            var policy = await _host.Policy
                .CheckInstallationAsync(request.PluginId, staged.Package.Identity.Version, staged.Package.Signer.KeyId, cancellationToken)
                .ConfigureAwait(false);
            if (!policy.Allowed)
                return PluginUpdateOutcome.Failure(txnId, policy.ReasonCode ?? UpdateReasonCodes.PolicyDenied, policy.Detail, steps);

            var abortOriginal = beforePrepared;
            var preparedNext = BuildPrepared(beforePrepared, staged, txnId);
            var preparedResult = await CommitAsync(
                BuildCas(beforePrepared, preparedNext, JournalEvents.Intent),
                cancellationToken).ConfigureAwait(false);
            if (!preparedResult.Ok)
                return PluginUpdateOutcome.Failure(txnId, preparedResult.ReasonCode!, preparedResult.Detail, steps, rolledBack: false);
            prepared = true;
            Step("prepared", true, $"preTrialService={(preparedNext.PreTrialService is null ? "null" : preparedNext.PreTrialService.SourceVersion)}");

            // The old version stays running while Prepared is captured; now close the gate and drain.
            var stop = await _host.StopGate
                .CloseAndStopAsync(request.PluginId, operationId, cancellationToken)
                .ConfigureAwait(false);
            if (!stop.Acquired)
            {
                Step("stop-gate", false, stop.Detail);
                if (stop.Disposition == StopGateDisposition.UnloadPending)
                {
                    // The old instance may still hold its ALC/irreversible stop work. Never reopen it as
                    // Published and never start Trial/T10 over a pending unload; leave the Prepared marker
                    // and closed gate for controlled recovery/next start.
                    return PluginUpdateOutcome.Failure(txnId, UpdateReasonCodes.StopUnloadPending,
                        "the old instance stop/unload is pending; Trial/T10 did not start and the old route stays closed",
                        steps, rolledBack: false);
                }

                var abort = await AbortPreparedAsync(request.PluginId, abortOriginal, txnId, stop.ReasonCode ?? UpdateReasonCodes.StopGateBusy, oldInstanceStopped: false, cancellationToken)
                    .ConfigureAwait(false);
                await _host.StopGate.AbortAsync(request.PluginId, operationId, "prepared-aborted", cancellationToken).ConfigureAwait(false);
                if (abort.Awaiting)
                    return new PluginUpdateOutcome(false, true, false, UpdateReasonCodes.AwaitingSession, abort.Detail, (await ReadCurrentAsync(request.PluginId, cancellationToken).ConfigureAwait(false))?.Transaction.Id ?? txnId,
                        abortOriginal.Generation, abortOriginal.CommittedActiveVersion, abortOriginal.Transaction.RoutePublication?.ToString(), false, steps);
                return PluginUpdateOutcome.Failure(txnId, abort.ReasonCode ?? stop.ReasonCode ?? UpdateReasonCodes.StopGateBusy, abort.Detail, steps);
            }

            Step("stop-gate", true, "gate closed, navigation drained, old instance stopped/unloaded");

            var trial = await _host.Trials
                .StartTrialAsync(
                    new TrialStartRequest
                    {
                        PluginId = request.PluginId,
                        Version = staged.Package.Identity.Version,
                        TransactionId = txnId,
                        Material = staged.Material,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(trial.TrialId))
                trialId = trial.TrialId;

            if (!trial.Started || !trial.Healthy)
            {
                Step("trial", false, trial.Detail);
                if (trial.CleanupPending)
                {
                    return PluginUpdateOutcome.Failure(txnId, UpdateReasonCodes.TrialReleaseFailed,
                        "the rejected Trial ALC is still pending unload; the old version is not recovered and the gate stays closed",
                        steps, rolledBack: false);
                }

                var abort = await AbortPreparedAsync(request.PluginId, abortOriginal, txnId, trial.ReasonCode ?? UpdateReasonCodes.TrialStartFailed, oldInstanceStopped: true, cancellationToken)
                    .ConfigureAwait(false);
                await _host.StopGate.AbortAsync(request.PluginId, operationId, "trial-failed", cancellationToken).ConfigureAwait(false);
                if (abort.Awaiting)
                    return new PluginUpdateOutcome(false, true, false, UpdateReasonCodes.AwaitingSession, abort.Detail, (await ReadCurrentAsync(request.PluginId, cancellationToken).ConfigureAwait(false))?.Transaction.Id ?? txnId,
                        abortOriginal.Generation, abortOriginal.CommittedActiveVersion, abortOriginal.Transaction.RoutePublication?.ToString(), false, steps);
                return PluginUpdateOutcome.Failure(txnId, abort.ReasonCode ?? trial.ReasonCode ?? UpdateReasonCodes.TrialStartFailed, abort.Detail, steps);
            }

            Step("trial", true, $"trial {trialId} healthy");

            var running = await ReadCurrentAsync(request.PluginId, cancellationToken).ConfigureAwait(false);
            if (running is null)
                return PluginUpdateOutcome.Failure(txnId, UpdateReasonCodes.StateReadFailed, "snapshot disappeared after Trial start", steps);

            if (!string.Equals(running.Transaction.Id, txnId, StringComparison.Ordinal)
                || running.Transaction.State != TransactionState.Prepared
                || !string.Equals(running.CandidateVersion, staged.Package.Identity.Version, StringComparison.Ordinal))
            {
                // A concurrent owner changed the snapshot while the Trial was starting. Stop only our
                // Trial and never adopt or overwrite the winner.
                await _host.Trials.ReleaseTrialAsync(trialId, cancellationToken).ConfigureAwait(false);
                trialReleased = true;
                return PluginUpdateOutcome.Failure(txnId, UpdateReasonCodes.StateConflict,
                    "the Prepared transaction was superseded while the Trial was starting", steps);
            }

            var runningNext = WithTransaction(running, TransactionState.RunningTrial, running.Transaction.ServiceReady, running.Transaction.StartPhase, running.Transaction.RoutePublication, "RunningTrial");
            var runningResult = await CommitAsync(
                BuildCas(running, runningNext, JournalEvents.TrialStarted),
                cancellationToken).ConfigureAwait(false);
            if (!runningResult.Ok)
                return await TrialFailureAsync(request, txnId, operationId, trialId, running, UpdateReasonCodes.StateConflict, runningResult.Detail, steps, cancellationToken).ConfigureAwait(false);

            // Global gate: re-verify the candidate trust/revocation/host compatibility and dependencies
            // immediately before T10, so a concurrent dependency drift cannot slip through.
            var revalidate = await RevalidateCandidateAsync(staged, cancellationToken).ConfigureAwait(false);
            if (!revalidate.Ok)
                return await TrialFailureAsync(request, txnId, operationId, trialId, running, revalidate.ReasonCode!, revalidate.Detail, steps, cancellationToken).ConfigureAwait(false);

            var policyAgain = await _host.Policy
                .CheckInstallationAsync(request.PluginId, staged.Package.Identity.Version, staged.Package.Signer.KeyId, cancellationToken)
                .ConfigureAwait(false);
            if (!policyAgain.Allowed)
                return await TrialFailureAsync(request, txnId, operationId, trialId, running, policyAgain.ReasonCode ?? UpdateReasonCodes.PolicyDenied, policyAgain.Detail, steps, cancellationToken).ConfigureAwait(false);

            var currentForT10 = await ReadCurrentAsync(request.PluginId, cancellationToken).ConfigureAwait(false);
            if (currentForT10 is null)
                return PluginUpdateOutcome.Failure(txnId, UpdateReasonCodes.StateReadFailed, "snapshot disappeared before T10", steps);

            if (!string.Equals(currentForT10.Transaction.Id, txnId, StringComparison.Ordinal)
                || currentForT10.Transaction.State != TransactionState.RunningTrial)
            {
                await _host.Trials.ReleaseTrialAsync(trialId, cancellationToken).ConfigureAwait(false);
                trialReleased = true;
                return PluginUpdateOutcome.Failure(txnId, UpdateReasonCodes.StateConflict,
                    "the RunningTrial transaction was superseded before T10", steps);
            }

            var t10 = BuildT10(currentForT10, staged, txnId);
            var dependencyEvidence = revalidate.Evidence;
            var t10Result = await CommitAsync(
                BuildCas(currentForT10, t10, JournalEvents.Committed),
                cancellationToken,
                dependencyEvidence is null
                    ? null
                    : (current, snapshots) =>
                    {
                        if (TestT10Precheck is { } test)
                        {
                            var probe = test(current, snapshots);
                            if (!probe.Ok)
                                return probe;
                        }

                        if (!string.Equals(current.Transaction.Id, currentForT10.Transaction.Id, StringComparison.Ordinal)
                            || current.Generation != currentForT10.Generation
                            || current.Revision != currentForT10.Revision
                            || !string.Equals(current.SnapshotHash, currentForT10.SnapshotHash, StringComparison.Ordinal))
                        {
                            return (false, "the target transaction changed before T10");
                        }

                        var dependencies = DependencyRevalidator.CheckSnapshots(dependencyEvidence, snapshots);
                        return (dependencies.Ok, dependencies.Detail);
                    }).ConfigureAwait(false);
            if (!t10Result.Ok)
            {
                // A concurrent winner exists. Stop only our Trial and never overwrite the winner.
                await _host.Trials.ReleaseTrialAsync(trialId, cancellationToken).ConfigureAwait(false);
                trialReleased = true;
                var abort = await AbortPreparedAsync(request.PluginId, abortOriginal, txnId,
                    t10Result.ReasonCode ?? UpdateReasonCodes.StateConflict, oldInstanceStopped: true, cancellationToken).ConfigureAwait(false);
                if (abort.Awaiting)
                    return new PluginUpdateOutcome(false, true, false, UpdateReasonCodes.AwaitingSession, abort.Detail, (await ReadCurrentAsync(request.PluginId, cancellationToken).ConfigureAwait(false))?.Transaction.Id ?? txnId,
                        abortOriginal.Generation, abortOriginal.CommittedActiveVersion, abortOriginal.Transaction.RoutePublication?.ToString(), false, steps);
                return PluginUpdateOutcome.Failure(txnId, abort.ReasonCode ?? t10Result.ReasonCode ?? UpdateReasonCodes.StateConflict,
                    abort.Detail, steps, rolledBack: abort.Ok);
            }

            prepared = false;
            t10 = t10Result.Next!;
            Step("t10", true, $"generation {t10.Generation}, committed {t10.CommittedActiveVersion}");
            await InvokeFaultAsync("after-t10", cancellationToken).ConfigureAwait(false);

            var release = await _host.Trials.ReleaseTrialAsync(trialId, cancellationToken).ConfigureAwait(false);
            trialReleased = true;
            if (!release.Released)
            {
                Step("trial-release", false, release.Detail);
                return await RollbackAsync(request.PluginId, txnId, t10, UpdateReasonCodes.TrialReleaseFailed, release.Detail, steps, cancellationToken).ConfigureAwait(false);
            }

            Step("trial-release", true, release.Pending ? "release returned but the ALC is still alive" : "released and collected");
            if (release.Pending)
            {
                // §6.5.3 A4: a Trial ALC that cannot be proven collected must not move on to the
                // formal A5 start. T10b/isolate and recover the old version, or stay closed.
                return await RollbackAsync(request.PluginId, txnId, t10, UpdateReasonCodes.TrialReleaseFailed,
                    "the Trial ALC/instance was still alive after ReleaseTrialAsync; the formal A5 start was not attempted",
                    steps, cancellationToken).ConfigureAwait(false);
            }

            if (request.RequiresSession && !_host.Sessions.IsInteractive)
            {
                var waiting = await SetAwaitingSessionAsync(request.PluginId, t10, txnId, cancellationToken).ConfigureAwait(false);
                if (!waiting.Ok)
                    return await RollbackAsync(request.PluginId, txnId, t10, waiting.ReasonCode!, waiting.Detail, steps, cancellationToken).ConfigureAwait(false);

                if (!_host.Sessions.IsInteractive)
                {
                    Step("awaiting-session", true, "T10a waits for a current interactive session; no rollback");
                    return new PluginUpdateOutcome(
                        true,
                        true,
                        false,
                        UpdateReasonCodes.AwaitingSession,
                        "the committed version waits for login",
                        txnId,
                        t10.Generation,
                        t10.CommittedActiveVersion,
                        t10.Transaction.RoutePublication?.ToString() ?? "None",
                        false,
                        steps);
                }

                // A normal login event won between the no-session observation and the Awaiting CAS.
                // Use the just-persisted snapshot (not the pre-CAS revision) and continue this same
                // Apply; do not return Awaiting and do not rely on a second recovery to start.
                t10 = await ReadCurrentAsync(request.PluginId, cancellationToken).ConfigureAwait(false) ?? t10;
                Step("awaiting-session", true, "login won before the Awaiting CAS; continuing the same operation");
            }

            var start = await StartFormalAsync(t10, txnId, cancellationToken).ConfigureAwait(false);
            if (start.AwaitingSession)
            {
                var waiting = await SetAwaitingSessionAsync(request.PluginId, t10, txnId, cancellationToken).ConfigureAwait(false);
                if (!waiting.Ok)
                    return await RollbackAsync(request.PluginId, txnId, t10, waiting.ReasonCode!, waiting.Detail, steps, cancellationToken).ConfigureAwait(false);

                Step("awaiting-session", true, "formal start requires login; no rollback");
                return new PluginUpdateOutcome(
                    true,
                    true,
                    false,
                    UpdateReasonCodes.AwaitingSession,
                    "the committed version waits for login",
                    txnId,
                    t10.Generation,
                    t10.CommittedActiveVersion,
                    t10.Transaction.RoutePublication?.ToString() ?? "None",
                    false,
                    steps);
            }

            if (!start.Started)
            {
                Step("formal-start", false, start.Detail);
                return await RollbackAsync(request.PluginId, txnId, t10, start.ReasonCode ?? UpdateReasonCodes.FormalStartFailed, start.Detail, steps, cancellationToken).ConfigureAwait(false);
            }

            Step("formal-start", true, $"version {start.Version}, alc {start.AlcId}");

            var publish = await PublishSequenceAsync(request.PluginId, txnId, start, steps, cancellationToken).ConfigureAwait(false);
            if (!publish.Succeeded)
            {
                if (publish.Superseded)
                {
                    await StopOwnedInstanceAsync(request.PluginId, txnId, publish.Instance, UpdateReasonCodes.StateConflict, cancellationToken).ConfigureAwait(false);
                    return PluginUpdateOutcome.Failure(txnId, UpdateReasonCodes.StateConflict, publish.Detail, steps);
                }

                return await RollbackAsync(request.PluginId, txnId, publish.Snapshot!, publish.ReasonCode!, publish.Detail, steps, cancellationToken, publish.Instance ?? start).ConfigureAwait(false);
            }

            return new PluginUpdateOutcome(
                true,
                false,
                false,
                null,
                "update published",
                txnId,
                publish.Snapshot!.Generation,
                publish.Snapshot.CommittedActiveVersion,
                publish.Snapshot.Transaction.RoutePublication?.ToString(),
                publish.Snapshot.Transaction.ServiceReady,
                steps);
        }
        catch (StateOwnershipLostException ex)
        {
            Step("authority-reacquire-failed", false, ex.Message);
            return PluginUpdateOutcome.Failure(txnId, UpdateReasonCodes.StateOwnershipReacquireFailed, ex.Message, steps, rolledBack: false);
        }
        catch (UpdateException ex)
        {
            Step("stage-failed", false, ex.Message);
            return PluginUpdateOutcome.Failure(txnId, ex.Failure switch
            {
                UpdateFailure.CandidateMissing => UpdateReasonCodes.CandidateMissing,
                UpdateFailure.CandidateTooLarge => UpdateReasonCodes.CandidateTooLarge,
                UpdateFailure.CandidateHash => UpdateReasonCodes.CandidateHashMismatch,
                UpdateFailure.Verification => UpdateReasonCodes.CandidateVerificationFailed,
                UpdateFailure.Import => UpdateReasonCodes.CandidateImportFailed,
                _ => UpdateReasonCodes.CandidateMaterialFailed,
            }, ex.Message, steps);
        }
        catch (OperationCanceledException)
        {
            return PluginUpdateOutcome.Failure(txnId, "Cancelled", "the update was cancelled", steps);
        }
        catch (Exception ex)
        {
            Step("update-failed", false, ex.GetBaseException().Message);
            return PluginUpdateOutcome.Failure(txnId, "UpdateFailed", ex.GetBaseException().Message, steps);
        }
        finally
        {
            if (prepared)
            {
                // Leftover Prepared/RunningTrial from an unexpected exception stays visible as a
                // recovery plan; the gate remains closed rather than silently reopening.
                _log?.Invoke("s5", $"unfinished Prepared/RunningTrial transaction {txnId}; recovery is required");
            }

            if (!string.IsNullOrEmpty(trialId) && !trialReleased)
            {
                try
                {
                    await _host.Trials.ReleaseTrialAsync(trialId, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Trial cleanup is best effort; it can never publish or grant formal permissions.
                }
            }

            // AwaitingSession has already been persisted and this method is returning: the lease is
            // released before any login wait, so the normal login event can start recovery.
            await _host.StopGate.EndOperationAsync(request.PluginId, operationId, CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal ValueTask<OperationLeaseView> BeginOperationAsync(PluginId pluginId, string operationId, CancellationToken cancellationToken) =>
        _host.StopGate.BeginOperationAsync(pluginId, operationId, cancellationToken);

    internal ValueTask EndOperationAsync(PluginId pluginId, string operationId, CancellationToken cancellationToken) =>
        _host.StopGate.EndOperationAsync(pluginId, operationId, cancellationToken);

    private async ValueTask<PluginUpdateOutcome> TrialFailureAsync(
        PluginUpdateRequest request,
        string txnId,
        string operationId,
        string trialId,
        PluginStateSnapshot running,
        string reasonCode,
        string detail,
        List<UpdateStep> steps,
        CancellationToken cancellationToken)
    {
        await _host.Trials.ReleaseTrialAsync(trialId, cancellationToken).ConfigureAwait(false);
        var abort = await AbortPreparedAsync(request.PluginId, running, txnId, reasonCode, oldInstanceStopped: true, cancellationToken).ConfigureAwait(false);
        await _host.StopGate.AbortAsync(request.PluginId, operationId, reasonCode, cancellationToken).ConfigureAwait(false);
        if (abort.Awaiting)
            return new PluginUpdateOutcome(false, true, false, UpdateReasonCodes.AwaitingSession, abort.Detail, (await ReadCurrentAsync(request.PluginId, cancellationToken).ConfigureAwait(false))?.Transaction.Id ?? txnId,
                running.Generation, running.CommittedActiveVersion, running.Transaction.RoutePublication?.ToString(), false, steps);
        return PluginUpdateOutcome.Failure(txnId, abort.ReasonCode ?? reasonCode, abort.Detail, steps);
    }

    private PluginStateSnapshot BuildPrepared(PluginStateSnapshot current, StagedCandidate staged, string txnId)
    {
        // The pointer does not move in Prepared: the old version must stay Active. Only T10 moves it
        // to Retained and makes the candidate Active.
        return current with
        {
            Revision = current.Revision + 1,
            CandidateVersion = staged.Package.Identity.Version,
            PreTrialService = current.CommittedActiveVersion is null ? null : CapturePreTrial(current),
            Transaction = current.Transaction with
            {
                Id = txnId,
                State = TransactionState.Prepared,
                Reason = "Prepared",
            },
            UpdatedAt = _time.UtcNow.UtcDateTime,
        };
    }

    private PreTrialServiceInfo CapturePreTrial(PluginStateSnapshot current) =>
        new(
            current.Generation,
            current.CommittedActiveVersion!,
            current.CommittedPackageHash!,
            current.CommittedManifestHash!,
            current.Transaction.Id,
            current.Transaction.State.ToString(),
            current.Transaction.ServiceReady,
            current.Transaction.RoutePublication?.ToString() ?? "None",
            current.SnapshotHash,
            _time.UtcNow.UtcDateTime);

    private PluginStateSnapshot BuildT10(PluginStateSnapshot current, StagedCandidate staged, string txnId)
    {
        var versions = new Dictionary<string, PluginVersionInfo>(current.Versions, StringComparer.Ordinal);
        if (current.CommittedActiveVersion is { } active && versions.TryGetValue(active, out var old))
            versions[active] = old with { State = PluginVersionState.Retained };

        versions[staged.Package.Identity.Version] = new PluginVersionInfo(
            PluginVersionState.Active,
            staged.PackageHash,
            staged.Package.Signer.KeyId);

        return current with
        {
            Generation = current.Generation + 1,
            Revision = current.Revision + 1,
            CommittedActiveVersion = staged.Package.Identity.Version,
            CommittedPackageHash = staged.PackageHash,
            CommittedManifestHash = staged.ManifestHash,
            PreviousGoodVersion = current.CommittedActiveVersion,
            CandidateVersion = null,
            PreTrialService = null,
            Disabled = false,
            Versions = versions,
            Transaction = new PluginTransactionInfo(
                txnId,
                TransactionState.Committed,
                false,
                StartPhase.Starting,
                RoutePublication.None,
                current.Generation,
                current.Generation + 1,
                "T10"),
            Trust = new PluginTrustInfo(
                ParseSequence(staged.Package.TrustSequence),
                ParseSequence(staged.Package.RevocationSequence),
                staged.Package.VerifiedAt.UtcDateTime),
            UpdatedAt = _time.UtcNow.UtcDateTime,
        };
    }

    private static long ParseSequence(string? value) => long.TryParse(value, out var parsed) ? parsed : 0;

    private static PluginStateSnapshot WithTransaction(
        PluginStateSnapshot snapshot,
        TransactionState? state,
        bool? serviceReady,
        StartPhase? startPhase,
        RoutePublication? routePublication,
        string reason) =>
        snapshot with
        {
            Revision = snapshot.Revision + 1,
            Transaction = snapshot.Transaction with
            {
                State = state ?? snapshot.Transaction.State,
                ServiceReady = serviceReady ?? snapshot.Transaction.ServiceReady,
                StartPhase = startPhase ?? snapshot.Transaction.StartPhase,
                RoutePublication = routePublication ?? snapshot.Transaction.RoutePublication,
                Reason = reason,
            },
            UpdatedAt = DateTime.UtcNow,
        };

    private async ValueTask<(bool Ok, string? ReasonCode, string Detail)> EnsureBootstrappedAsync(
        PluginId pluginId,
        string txnId,
        Action<string, bool, string> step,
        CancellationToken cancellationToken)
    {
        try
        {
            var index = new StateStore(_storeRoot).ReadPluginIndex();
            if (index is not null && index.Plugins.ContainsKey(pluginId.Value))
                return (true, null, string.Empty);
        }
        catch (StateException ex)
        {
            return (false, UpdateReasonCodes.StateReadFailed, ex.Message);
        }

        var release = await _host.Ownership.ReleaseForWriteAsync("bootstrap", cancellationToken).ConfigureAwait(false);
        if (!release.Ok)
            return (false, release.ReasonCode ?? UpdateReasonCodes.StateOwnershipReleaseFailed, release.Detail);

        var committed = false;
        var failureCode = string.Empty;
        var failureDetail = string.Empty;
        Exception? unexpected = null;
        StoreOwnershipResult reacquire;
        try
        {
            try
            {
                var result = new StateStore(_storeRoot).BootstrapPlugin(pluginId);
                step("bootstrap", true, result.Status.ToString());
                committed = true;
            }
            catch (StateException ex)
            {
                step("bootstrap", false, ex.Message);
                failureCode = UpdateReasonCodes.StateReadFailed;
                failureDetail = $"{ex.Code}: {ex.Message}";
            }
            catch (Exception ex)
            {
                unexpected = ex;
            }
        }
        finally
        {
            // Every successful Release must attempt Reacquire and release the Host handoff, even on
            // cancellation/competition/unexpected exceptions or a failed commit.
            reacquire = await _host.Ownership.ReacquireAsync(CancellationToken.None).ConfigureAwait(false);
        }

        if (unexpected is not null)
            throw unexpected;

        if (!reacquire.Ok)
            return (false, reacquire.ReasonCode ?? UpdateReasonCodes.StateOwnershipReacquireFailed, reacquire.Detail);

        return committed ? (true, null, string.Empty) : (false, failureCode, failureDetail);
    }

    private async ValueTask<PluginStateSnapshot?> ReadCurrentAsync(PluginId pluginId, CancellationToken cancellationToken)
    {
        try
        {
            var read = new StateStore(_storeRoot).ReadAuthoritativeState(pluginId);
            return read.Current;
        }
        catch (StateValidationException ex) when (ex.Code == StateReasonCodes.PluginNotInitialized)
        {
            return null;
        }
    }

    private async ValueTask<(bool Ok, string? ReasonCode, string Detail, PluginStateSnapshot? Next)> CommitAsync(
        StateCasRequest request,
        CancellationToken cancellationToken,
        Func<PluginStateSnapshot, IReadOnlyDictionary<string, PluginStateSnapshot>, (bool Ok, string Detail)>? precheck = null)
    {
        var release = await _host.Ownership.ReleaseForWriteAsync("cas", cancellationToken).ConfigureAwait(false);
        if (!release.Ok)
            return (false, release.ReasonCode ?? UpdateReasonCodes.StateOwnershipReleaseFailed, release.Detail, null);

        PluginStateSnapshot? committed = null;
        var ok = false;
        string? reason = null;
        var detail = string.Empty;
        Exception? unexpected = null;
        StoreOwnershipResult reacquire;
        try
        {
            try
            {
                var result = precheck is null
                    ? new StateStore(_storeRoot).Commit(request)
                    : new StateStore(_storeRoot).CommitWithPrecheck(request, precheck);
                committed = result.Next;
                ok = true;
#if S5_TEST_HOOKS
                if (TestAfterDurableCommit is { } barrier
                    && string.Equals(Environment.GetEnvironmentVariable("HIS_PORTAL_S5_FAULT_HOOK"), "1", StringComparison.Ordinal))
                    await barrier(committed, cancellationToken).ConfigureAwait(false);
#endif
            }
            catch (StateConflictException ex)
            {
                reason = UpdateReasonCodes.StateConflict;
                detail = ex.Message;
            }
            catch (StateException ex)
            {
                reason = UpdateReasonCodes.StateReadFailed;
                detail = $"{ex.Code}: {ex.Message}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                reason = UpdateReasonCodes.StateReadFailed;
                detail = ex.Message;
            }
            catch (Exception ex)
            {
                unexpected = ex;
            }
        }
        finally
        {
            // The Host handoff is released for every path after a successful Release. Cleanup uses a
            // non-cancelled token so caller cancellation cannot strand authority ownership.
            reacquire = await _host.Ownership.ReacquireAsync(CancellationToken.None).ConfigureAwait(false);
        }

        if (unexpected is not null)
            throw unexpected;

        if (!reacquire.Ok)
        {
            if (committed is not null)
            {
                // The durable write is committed, but the Host did not regain authoritative read
                // ownership. Callers must not continue activation/publish or attempt a speculative
                // rollback; only report the actual committed snapshot identity.
                throw new StateOwnershipLostException(
                    committed,
                    $"durable snapshot gen {committed.Generation}/rev {committed.Revision}/txn '{committed.Transaction.Id}' was committed, but authority reacquire failed: {reacquire.Detail}");
            }

            return (false, reacquire.ReasonCode ?? UpdateReasonCodes.StateOwnershipReacquireFailed,
                "authority stayed unproven after the failed CAS: " + reacquire.Detail, null);
        }

        return (ok, reason, detail, committed);
    }

    private static StateCasRequest BuildCas(PluginStateSnapshot current, PluginStateSnapshot next, string journalEvent) =>
        new()
        {
            PluginId = current.PluginId,
            ExpectedGeneration = current.Generation,
            ExpectedRevision = current.Revision,
            ExpectedTxnId = current.Transaction.Id,
            ExpectedCommittedVersion = ExpectedValue<string?>.EqualTo(current.CommittedActiveVersion),
            ExpectedPackageHash = ExpectedValue<string?>.EqualTo(current.CommittedPackageHash),
            ExpectedStartPhase = ExpectedValue<string?>.EqualTo(current.Transaction.StartPhase?.ToString()),
            ExpectedRoutePublication = ExpectedValue<string?>.EqualTo(current.Transaction.RoutePublication?.ToString()),
            Next = next,
            JournalEvent = journalEvent,
        };

    private async ValueTask<(bool Ok, string? ReasonCode, string Detail, DependencyEvidence? Evidence)> RevalidateCandidateAsync(
        StagedCandidate staged,
        CancellationToken cancellationToken)
    {
        var reverified = await _verifier
            .VerifyForImportAsync(
                new PackageVerificationRequest(staged.PackagePath, staged.Package.Identity.Version, PackageVerificationPurpose.NewActivation),
                cancellationToken)
            .ConfigureAwait(false);
        if (!reverified.Result.Accepted || reverified.Package is null)
        {
            return (false, UpdateReasonCodes.RevalidationFailed,
                $"re-verification rejected: {reverified.Result.ReasonCode}: {string.Join("; ", reverified.Result.Diagnostics)}", null);
        }

        if (!string.Equals(reverified.Package.Identity.PackageHash, staged.PackageHash, StringComparison.OrdinalIgnoreCase))
            return (false, UpdateReasonCodes.CandidateHashMismatch, "re-verified package hash changed", null);

        var (dependencies, evidence) = await _dependencies
            .BuildEvidenceAsync(staged.Package.Identity.PluginId, staged.Package.Identity.Version, reverified.Package.Manifest.Model, cancellationToken)
            .ConfigureAwait(false);
        if (!dependencies.Ok)
            return (false, dependencies.ReasonCode!, dependencies.Detail, null);

        return (true, null, string.Empty, evidence);
    }

    private async ValueTask<(bool Ok, bool Awaiting, string? ReasonCode, string Detail)> AbortPreparedAsync(
        PluginId pluginId,
        PluginStateSnapshot original,
        string txnId,
        string reason,
        bool oldInstanceStopped,
        CancellationToken cancellationToken)
    {
        var current = await ReadCurrentAsync(pluginId, cancellationToken).ConfigureAwait(false);
        if (current is null)
            return (false, false, UpdateReasonCodes.StateReadFailed, "no snapshot to abort");

        if (!string.Equals(current.Transaction.Id, txnId, StringComparison.Ordinal))
            return (false, false, UpdateReasonCodes.StateConflict, "the Prepared/RunningTrial transaction was superseded; no abort write was made");

        if (current.Transaction.State is not (TransactionState.Prepared or TransactionState.RunningTrial))
            return (true, false, null, "already restored by a concurrent owner");

        var preTrial = current.PreTrialService;
        if (current.CommittedActiveVersion is not null)
        {
            if (preTrial is null)
                return (false, false, UpdateReasonCodes.RecoveryConflict, "the commit has no preTrialService marker; refusing to invent historical service");
            if (string.IsNullOrWhiteSpace(preTrial.SourceTransactionId)
                || string.IsNullOrWhiteSpace(preTrial.SourceSnapshotHash)
                || string.Equals(preTrial.SourceSnapshotHash, current.SnapshotHash, StringComparison.Ordinal))
            {
                return (false, false, UpdateReasonCodes.RecoveryConflict, "the preTrialService historical source identity is missing or equals the current Prepared snapshot");
            }
        }
        else if (preTrial is not null)
        {
            return (false, false, UpdateReasonCodes.RecoveryConflict, "a first-install snapshot must not carry a preTrialService marker");
        }

        if (!oldInstanceStopped)
        {
            // The old instance is still alive, under the same authority and identity. Restore the
            // historical transaction exactly and let the Host reopen only its own gate.
            var restoredTransaction = original.Transaction;
            if (preTrial is { } marker)
            {
                restoredTransaction = current.Transaction with
                {
                    Id = marker.SourceTransactionId,
                    State = Enum.TryParse<TransactionState>(marker.SourceTransactionState, out var state) ? state : TransactionState.Committed,
                    ServiceReady = marker.SourceServiceReady,
                    StartPhase = marker.SourceServiceReady ? StartPhase.Started : StartPhase.Starting,
                    RoutePublication = Enum.TryParse<RoutePublication>(marker.SourceRoutePublication, out var route) ? route : RoutePublication.None,
                    Reason = reason,
                };
            }

            var historical = current with
            {
                Revision = current.Revision + 1,
                CandidateVersion = null,
                PreTrialService = null,
                Transaction = restoredTransaction,
                UpdatedAt = _time.UtcNow.UtcDateTime,
            };
            var restore = await CommitAsync(BuildCas(current, historical, JournalEvents.TrialFailed), cancellationToken).ConfigureAwait(false);
            return (restore.Ok, false, restore.ReasonCode, restore.Detail);
        }

        // The old instance is gone. §6.4.7 recovery: same generation, serviceReady=false, route=None,
        // startPhase=Starting, marker cleared; the old package is then revalidated outside the lock,
        // a new instance is cold-started and P1–P5 publish it.
        var recovered = current with
        {
            Revision = current.Revision + 1,
            CandidateVersion = null,
            PreTrialService = null,
            Transaction = current.Transaction with
            {
                Id = preTrial?.SourceTransactionId ?? current.Transaction.Id,
                State = preTrial is { } source
                    ? (Enum.TryParse<TransactionState>(source.SourceTransactionState, out var restoredState) ? restoredState : TransactionState.Committed)
                    : (original.Transaction.State is TransactionState.RolledBack ? TransactionState.RolledBack : TransactionState.Committed),
                ServiceReady = false,
                StartPhase = StartPhase.Starting,
                RoutePublication = RoutePublication.None,
                Reason = reason,
            },
            UpdatedAt = _time.UtcNow.UtcDateTime,
        };
        var cas = await CommitAsync(BuildCas(current, recovered, JournalEvents.TrialFailed), cancellationToken).ConfigureAwait(false);
        if (!cas.Ok)
            return (false, false, cas.ReasonCode, cas.Detail);

        var restoredSnapshot = cas.Next!;
        var start = await StartFallbackAsync(restoredSnapshot, cancellationToken).ConfigureAwait(false);
        if (start.AwaitingSession)
        {
            var waiting = await SetAwaitingSessionAsync(pluginId, restoredSnapshot, restoredSnapshot.Transaction.Id, cancellationToken).ConfigureAwait(false);
            return waiting.Ok
                ? (true, true, UpdateReasonCodes.AwaitingSession,
                    "the old pointer/generation is preserved; a new process instance waits for a normal login")
                : (false, false, waiting.ReasonCode!, waiting.Detail);
        }

        if (!start.Started)
            return (false, false, start.ReasonCode ?? UpdateReasonCodes.FormalStartFailed, start.Detail);

        var publish = await PublishSequenceAsync(pluginId, txnId, start, [], cancellationToken).ConfigureAwait(false);
        if (!publish.Succeeded)
        {
            await StopOwnedInstanceAsync(pluginId, txnId, publish.Instance ?? start, reason, cancellationToken).ConfigureAwait(false);
            return (false, false, publish.ReasonCode ?? UpdateReasonCodes.RoutePublishFailed, publish.Detail);
        }

        return (true, false, null, "recovered old version with a new instance and P1–P5");
    }

    private async ValueTask<(bool Ok, string? ReasonCode, string Detail)> SetAwaitingSessionAsync(
        PluginId pluginId,
        PluginStateSnapshot expected,
        string txnId,
        CancellationToken cancellationToken)
    {
        var current = await ReadCurrentAsync(pluginId, cancellationToken).ConfigureAwait(false);
        if (current is null)
            return (false, UpdateReasonCodes.StateReadFailed, "no committed snapshot");

        if (!string.Equals(current.Transaction.Id, txnId, StringComparison.Ordinal)
            || current.Generation != expected.Generation
            || !string.Equals(current.CommittedActiveVersion, expected.CommittedActiveVersion, StringComparison.Ordinal)
            || !string.Equals(current.CommittedPackageHash, expected.CommittedPackageHash, StringComparison.OrdinalIgnoreCase))
        {
            return (false, UpdateReasonCodes.StateConflict, "the awaiting-session transition no longer owns the expected snapshot");
        }

        if (current.Transaction.State is not (TransactionState.Committed or TransactionState.RolledBack))
            return (false, UpdateReasonCodes.StateConflict, $"transaction state is {current.Transaction.State}; refusing to mark AwaitingSession");

        if (TestBeforeAwaitingSessionCas is { } awaitingBarrier)
            await awaitingBarrier().ConfigureAwait(false);

        var next = WithTransaction(current, current.Transaction.State, current.Transaction.ServiceReady, StartPhase.AwaitingSession, current.Transaction.RoutePublication, "AwaitingSession");
        var result = await CommitAsync(BuildCas(current, next, JournalEvents.Committed), cancellationToken).ConfigureAwait(false);
        if (result.Ok)
            await _host.OnAwaitingSessionPersistedAsync(pluginId, txnId, cancellationToken).ConfigureAwait(false);
        return (result.Ok, result.ReasonCode, result.Detail);
    }

    private async ValueTask<FormalStartResult> StartFormalAsync(
        PluginStateSnapshot snapshot,
        string txnId,
        CancellationToken cancellationToken)
    {
        var expectation = new FormalStartExpectation
        {
            PluginId = new PluginId(snapshot.PluginId),
            Version = snapshot.CommittedActiveVersion!,
            Generation = snapshot.Generation,
            Revision = snapshot.Revision,
            SnapshotHash = snapshot.SnapshotHash,
            TransactionId = snapshot.Transaction.Id,
            PackageHash = snapshot.CommittedPackageHash!,
            ManifestHash = snapshot.CommittedManifestHash!,
            AllowedTransactionStates = [snapshot.Transaction.State.ToString()],
            AllowedStartPhases = [snapshot.Transaction.StartPhase?.ToString() ?? StartPhase.Starting.ToString()],
            RequiredRoutePublication = snapshot.Transaction.RoutePublication?.ToString() ?? "None",
            RequiredServiceReady = snapshot.Transaction.ServiceReady,
        };

        return await _host.Formal
            .StartFormalAsync(new FormalStartRequest { Expectation = expectation, Reason = "T10-formal-start" }, cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<FormalStartResult> StartFallbackAsync(
        PluginStateSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var expectation = new FormalStartExpectation
        {
            PluginId = new PluginId(snapshot.PluginId),
            Version = snapshot.CommittedActiveVersion!,
            Generation = snapshot.Generation,
            Revision = snapshot.Revision,
            SnapshotHash = snapshot.SnapshotHash,
            TransactionId = snapshot.Transaction.Id,
            PackageHash = snapshot.CommittedPackageHash!,
            ManifestHash = snapshot.CommittedManifestHash!,
            AllowedTransactionStates = [snapshot.Transaction.State.ToString()],
            AllowedStartPhases = [snapshot.Transaction.StartPhase?.ToString() ?? StartPhase.Starting.ToString()],
            RequiredRoutePublication = snapshot.Transaction.RoutePublication?.ToString() ?? "None",
            RequiredServiceReady = snapshot.Transaction.ServiceReady,
        };

        return await _host.Formal
            .StartFormalAsync(new FormalStartRequest { Expectation = expectation, Reason = "T12-formal-start" }, cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<PublishSequenceResult> PublishSequenceAsync(
        PluginId pluginId,
        string txnId,
        FormalStartResult start,
        List<UpdateStep> steps,
        CancellationToken cancellationToken)
    {
        var current = await ReadCurrentAsync(pluginId, cancellationToken).ConfigureAwait(false);
        if (current is null)
            return PublishSequenceResult.Fail(null, start, UpdateReasonCodes.StateReadFailed, "no committed snapshot before publishing", false);

        if (!string.Equals(current.Transaction.Id, start.TransactionId, StringComparison.Ordinal)
            || current.Generation != start.Generation
            || !string.Equals(current.CommittedActiveVersion, start.Version, StringComparison.Ordinal)
            || !string.Equals(current.CommittedPackageHash, start.PackageHash, StringComparison.OrdinalIgnoreCase))
        {
            return PublishSequenceResult.Fail(current, start, UpdateReasonCodes.StateConflict,
                "the committed snapshot no longer belongs to this transaction/instance", true);
        }

        var policy = await _host.Policy.CheckServiceAsync(pluginId, start.Version, cancellationToken).ConfigureAwait(false);
        if (!policy.Allowed || !_host.Sessions.IsInteractive)
        {
            return PublishSequenceResult.Fail(current, start,
                policy.Allowed ? UpdateReasonCodes.SessionRequired : policy.ReasonCode ?? UpdateReasonCodes.PolicyDenied,
                policy.Allowed ? "no current interactive session before P1" : policy.Detail, false);
        }

        var p1 = WithTransaction(current, current.Transaction.State, false, StartPhase.Starting, RoutePublication.Publishing, "T10a-P1");
        var p1Result = await CommitAsync(BuildCas(current, p1, JournalEvents.Intent), cancellationToken).ConfigureAwait(false);
        if (!p1Result.Ok)
            return PublishSequenceResult.Fail(current, start, p1Result.ReasonCode!, p1Result.Detail, false);
        steps.Add(new UpdateStep("p1-publishing", true, "routePublication=Publishing", _time.UtcNow));

        current = p1Result.Next!;
        await InvokeFaultAsync("after-p1", cancellationToken).ConfigureAwait(false);
        var p2 = WithTransaction(current, current.Transaction.State, true, StartPhase.Started, RoutePublication.Publishing, "T10a-P2");
        var p2Result = await CommitAsync(BuildCas(current, p2, JournalEvents.ServiceReady), cancellationToken).ConfigureAwait(false);
        if (!p2Result.Ok)
            return PublishSequenceResult.Fail(current, start, p2Result.ReasonCode!, p2Result.Detail, false);
        steps.Add(new UpdateStep("p2-ready", true, "serviceReady=true (still Publishing)", _time.UtcNow));

        current = p2Result.Next!;
        var view = ToView(current);
        var prepared = await _host.Publication.PrepareAsync(view, cancellationToken).ConfigureAwait(false);
        if (!prepared.Prepared)
            return PublishSequenceResult.Fail(current, start, prepared.ReasonCode!, prepared.Detail, false);

        var p3 = WithTransaction(current, current.Transaction.State, current.Transaction.ServiceReady, current.Transaction.StartPhase, RoutePublication.Prepared, "T10a-P3");
        var p3Result = await CommitAsync(BuildCas(current, p3, JournalEvents.ServiceReady), cancellationToken).ConfigureAwait(false);
        if (!p3Result.Ok)
            return PublishSequenceResult.Fail(current, start, p3Result.ReasonCode!, p3Result.Detail, false);
        steps.Add(new UpdateStep("p3-prepared", true, $"{prepared.RouteCount} route(s) prepared invisibly", _time.UtcNow));

        current = p3Result.Next!;
        policy = await _host.Policy.CheckServiceAsync(pluginId, start.Version, cancellationToken).ConfigureAwait(false);
        if (!policy.Allowed || !_host.Sessions.IsInteractive)
        {
            return PublishSequenceResult.Fail(current, start,
                policy.Allowed ? UpdateReasonCodes.SessionRequired : policy.ReasonCode ?? UpdateReasonCodes.PolicyDenied,
                policy.Allowed ? "no current interactive session before P4" : policy.Detail, false);
        }

        var p4 = WithTransaction(current, current.Transaction.State, current.Transaction.ServiceReady, current.Transaction.StartPhase, RoutePublication.Published, "T10a-P4");
        var p4Result = await CommitAsync(BuildCas(current, p4, JournalEvents.ServiceReady), cancellationToken).ConfigureAwait(false);
        if (!p4Result.Ok)
            return PublishSequenceResult.Fail(current, start, p4Result.ReasonCode!, p4Result.Detail, false);
        steps.Add(new UpdateStep("p4-published", true, "routePublication=Published", _time.UtcNow));

        current = p4Result.Next!;
        await InvokeFaultAsync("after-p4", cancellationToken).ConfigureAwait(false);
        await InvokeFaultAsync("before-p5", cancellationToken).ConfigureAwait(false);
        var publish = await _host.Publication
            .PublishAsync(new PublicationRequest(ToView(current), OperationIdFor(txnId)), cancellationToken)
            .ConfigureAwait(false);
        await InvokeFaultAsync("after-p5", cancellationToken).ConfigureAwait(false);
        if (!publish.Published)
            return PublishSequenceResult.Fail(current, start, publish.ReasonCode!, publish.Detail, false);

        steps.Add(new UpdateStep("p5-gate-swap", true, "instance gate swapped in memory; gate opened", _time.UtcNow));
        return PublishSequenceResult.Ok(current, start);
    }

    private async ValueTask<PluginUpdateOutcome> RollbackAsync(
        PluginId pluginId,
        string txnId,
        PluginStateSnapshot failed,
        string reasonCode,
        string detail,
        List<UpdateStep> steps,
        CancellationToken cancellationToken,
        FormalStartResult? instance = null)
    {
        // T10b: mark the rollback intent and close the route. If this CAS fails, the gate stays
        // closed and the restarted process still fails closed on Publishing/Prepared/Failed. A
        // conflicted T10b must not be followed by T12: the current snapshot belongs to a concurrent
        // winner, so overwriting it with our old version would roll back the winner.
        var current = await ReadCurrentAsync(pluginId, cancellationToken).ConfigureAwait(false) ?? failed;
        if (!string.Equals(current.Transaction.Id, txnId, StringComparison.Ordinal))
        {
            // A concurrent transaction already owns the authoritative snapshot. Rollback must stop
            // only our instance and never write T10b/T12 over the winner.
            await StopOwnedInstanceAsync(pluginId, txnId, instance, reasonCode, cancellationToken).ConfigureAwait(false);
            await _host.StopGate.AbortAsync(pluginId, OperationIdFor(txnId), reasonCode, cancellationToken).ConfigureAwait(false);
            return PluginUpdateOutcome.Failure(
                txnId,
                UpdateReasonCodes.StateConflict,
                $"rollback superseded by transaction '{current.Transaction.Id}'; the gate stays closed and the winner is not overwritten",
                steps,
                rolledBack: false);
        }

        var t10bAttempted = false;
        var t10bOk = true;
        string? t10bDetail = null;
        if (current.Transaction.State == TransactionState.Committed
            && current.Transaction.RoutePublication is RoutePublication.Publishing or RoutePublication.Prepared or RoutePublication.Published or RoutePublication.None)
        {
            t10bAttempted = true;
            var t10b = WithTransaction(current, TransactionState.RollbackPending, false, StartPhase.Starting, RoutePublication.Failed, "T10b");
            var t10bResult = await CommitAsync(
                BuildCas(current, t10b, JournalEvents.RollbackStarted),
                cancellationToken,
#if S5_TEST_HOOKS
                TestT10bPrecheck is null
                    ? null
                    : (next, snapshots) => (string.Equals(Environment.GetEnvironmentVariable("HIS_PORTAL_S5_FAULT_HOOK"), "1", StringComparison.Ordinal)
                        ? TestT10bPrecheck(next, snapshots)
                        : (true, string.Empty))
#else
                null
#endif
                ).ConfigureAwait(false);
            if (t10bResult.Ok)
            {
                current = t10bResult.Next!;
            }
            else
            {
                t10bOk = false;
                t10bDetail = t10bResult.Detail;
                steps.Add(new UpdateStep("t10b", false, t10bResult.Detail, _time.UtcNow));
                await InvokeFaultAsync("after-t10b-failed", cancellationToken).ConfigureAwait(false);
            }
        }

        if (t10bAttempted && t10bOk)
            steps.Add(new UpdateStep("t10b", true, "rollback intent recorded", _time.UtcNow));

        await StopOwnedInstanceAsync(pluginId, txnId, instance, reasonCode, cancellationToken).ConfigureAwait(false);
        await _host.StopGate.AbortAsync(pluginId, OperationIdFor(txnId), reasonCode, cancellationToken).ConfigureAwait(false);

        if (t10bAttempted && !t10bOk)
        {
            return PluginUpdateOutcome.Failure(
                txnId,
                UpdateReasonCodes.StateConflict,
                "T10b could not be written; the gate stays closed and T12 does not overwrite the concurrent winner: " + t10bDetail,
                steps,
                rolledBack: false);
        }

        return await ExecuteT12Async(pluginId, txnId, current, reasonCode, detail, steps, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask StopOwnedInstanceAsync(
        PluginId pluginId,
        string txnId,
        FormalStartResult? instance,
        string reason,
        CancellationToken cancellationToken)
    {
        if (instance is null || instance.AlcId == 0)
            return;

        var stopped = await _host.Formal.StopFormalAsync(
            pluginId,
            OperationIdFor(txnId),
            reason,
            instance.AlcId,
            instance.Version,
            instance.LocalGeneration == 0 ? instance.Generation : (int)instance.LocalGeneration,
            instance.PackageHash,
            cancellationToken).ConfigureAwait(false);

        if (!stopped.Stopped)
        {
            // A stale identity means the winner replaced our instance: do not touch it.
            _log?.Invoke("s5", $"owned instance stop refused for '{pluginId}': {stopped.ReasonCode} {stopped.Detail}");
        }
    }

    private async ValueTask<PluginUpdateOutcome> ExecuteT12Async(
        PluginId pluginId,
        string txnId,
        PluginStateSnapshot expected,
        string reasonCode,
        string detail,
        List<UpdateStep> steps,
        CancellationToken cancellationToken)
    {
        var current = await ReadCurrentAsync(pluginId, cancellationToken).ConfigureAwait(false);
        if (current is null)
            return PluginUpdateOutcome.Failure(txnId, UpdateReasonCodes.RollbackFailed, "no snapshot for T12", steps, rolledBack: true);

        if (!string.Equals(current.Transaction.Id, expected.Transaction.Id, StringComparison.Ordinal)
            || current.Generation != expected.Generation
            || current.Revision != expected.Revision
            || !string.Equals(current.SnapshotHash, expected.SnapshotHash, StringComparison.Ordinal)
            || current.Transaction.State != expected.Transaction.State)
        {
            return PluginUpdateOutcome.Failure(
                txnId,
                UpdateReasonCodes.StateConflict,
                $"T12 expected txn '{expected.Transaction.Id}' gen {expected.Generation}/rev {expected.Revision} but found '{current.Transaction.Id}' gen {current.Generation}/rev {current.Revision}; no winner was overwritten",
                steps,
                rolledBack: false);
        }

        var failedVersion = current.CommittedActiveVersion;
        var fallback = SelectFallback(current, failedVersion);
        DependencyEvidence? fallbackEvidence = null;
        if (fallback is not null)
        {
            var verified = await VerifyFallbackAsync(pluginId, fallback.Value.Version, fallback.Value.Info.PackageHash, cancellationToken).ConfigureAwait(false);
            fallbackEvidence = verified.Evidence;
            if (!verified.Ok)
            {
                fallback = SelectFallback(current, failedVersion, fallback.Value.Version);
                if (fallback is not null)
                {
                    verified = await VerifyFallbackAsync(pluginId, fallback.Value.Version, fallback.Value.Info.PackageHash, cancellationToken).ConfigureAwait(false);
                    fallbackEvidence = verified.Evidence;
                }

                if (!verified.Ok)
                {
                    fallback = null;
                    fallbackEvidence = null;
                }
            }
        }

        if (fallback is null)
        {
            var cleared = await ClearAndDisableAsync(current, txnId, reasonCode, detail, cancellationToken).ConfigureAwait(false);
            steps.Add(new UpdateStep("t12-disable", cleared.Ok, cleared.Detail, _time.UtcNow));
            return new PluginUpdateOutcome(
                false,
                false,
                true,
                UpdateReasonCodes.NoPreviousGood,
                $"no eligible previousGood version ({reasonCode}: {detail}); the plugin is disabled and its route stays closed",
                txnId,
                cleared.Next?.Generation,
                null,
                "Failed",
                false,
                steps);
        }

        var manifestHash = await ReadManifestHashAsync(pluginId, fallback.Value.Version, cancellationToken).ConfigureAwait(false);
        if (manifestHash is null)
            return PluginUpdateOutcome.Failure(txnId, UpdateReasonCodes.RollbackFailed, "fallback manifest is missing", steps, rolledBack: true);

        var versions = new Dictionary<string, PluginVersionInfo>(current.Versions, StringComparer.Ordinal);
        if (failedVersion is not null && versions.TryGetValue(failedVersion, out var failedEntry))
            versions[failedVersion] = failedEntry with { State = PluginVersionState.Quarantined };
        versions[fallback.Value.Version] = fallback.Value.Info with { State = PluginVersionState.Active };

        var previousGood = SelectOlderGood(current, fallback.Value.Version, failedVersion);
        var next = current with
        {
            Generation = current.Generation + 1,
            Revision = current.Revision + 1,
            CommittedActiveVersion = fallback.Value.Version,
            CommittedPackageHash = fallback.Value.Info.PackageHash,
            CommittedManifestHash = manifestHash,
            PreviousGoodVersion = previousGood,
            CandidateVersion = null,
            PreTrialService = null,
            Disabled = false,
            Versions = versions,
            Transaction = new PluginTransactionInfo(
                txnId,
                TransactionState.RolledBack,
                false,
                StartPhase.Starting,
                RoutePublication.None,
                current.Generation,
                current.Generation + 1,
                "T12"),
            UpdatedAt = _time.UtcNow.UtcDateTime,
        };

        if (fallbackEvidence is null)
        {
            var cleared = await ClearAndDisableAsync(current, txnId, UpdateReasonCodes.RevalidationFailed,
                "T12 has no trusted dependency evidence for the fallback; route stays closed", cancellationToken).ConfigureAwait(false);
            steps.Add(new UpdateStep("t12-no-evidence", cleared.Ok, cleared.Detail, _time.UtcNow));
            return PluginUpdateOutcome.Failure(txnId, UpdateReasonCodes.RevalidationFailed,
                "T12 dependency evidence is missing; no pointer change was made", steps, rolledBack: true);
        }

        if (TestAfterT12Evidence is { } t12Barrier)
            await t12Barrier().ConfigureAwait(false);

        var result = await CommitAsync(
            BuildCas(current, next, JournalEvents.RolledBack),
            cancellationToken,
            (authoritative, snapshots) =>
            {
                if (!string.Equals(authoritative.Transaction.Id, current.Transaction.Id, StringComparison.Ordinal)
                    || authoritative.Generation != current.Generation
                    || authoritative.Revision != current.Revision
                    || !string.Equals(authoritative.SnapshotHash, current.SnapshotHash, StringComparison.Ordinal))
                {
                    return (false, "the T12 target changed before the atomic rollback decision");
                }

                var dependencies = DependencyRevalidator.CheckSnapshots(fallbackEvidence, snapshots);
                return (dependencies.Ok, dependencies.Detail);
            }).ConfigureAwait(false);
        if (!result.Ok)
        {
            steps.Add(new UpdateStep("t12", false, result.Detail, _time.UtcNow));
            var cleared = await ClearAndDisableAsync(current, txnId, UpdateReasonCodes.RevalidationFailed,
                "T12 atomic dependency precheck refused the rollback: " + result.Detail, cancellationToken).ConfigureAwait(false);
            steps.Add(new UpdateStep("t12-fail-closed", cleared.Ok, cleared.Detail, _time.UtcNow));
            return PluginUpdateOutcome.Failure(txnId, UpdateReasonCodes.StateConflict, result.Detail, steps, rolledBack: true);
        }

        steps.Add(new UpdateStep("t12", true, $"restored {fallback.Value.Version} at generation {next.Generation}", _time.UtcNow));
        var committed = result.Next!;
        try
        {
            new StateStore(_storeRoot).WriteQuarantineEvidence(
                pluginId,
                txnId,
                failedVersion ?? "unknown",
                current.CommittedPackageHash ?? "unknown",
                reasonCode,
                detail);
        }
        catch (Exception ex)
        {
            steps.Add(new UpdateStep("quarantine-evidence", false, ex.GetBaseException().Message, _time.UtcNow));
        }

        var start = await StartFallbackAsync(committed, cancellationToken).ConfigureAwait(false);
        if (start.AwaitingSession)
        {
            var waiting = await SetAwaitingSessionAsync(pluginId, committed, txnId, cancellationToken).ConfigureAwait(false);
            steps.Add(new UpdateStep("t12-awaiting-session", waiting.Ok, waiting.Detail, _time.UtcNow));
            return waiting.Ok
                ? new PluginUpdateOutcome(false, true, true, UpdateReasonCodes.AwaitingSession,
                    "T12 kept the historical pointer and waits for a normal login", txnId,
                    committed.Generation, committed.CommittedActiveVersion,
                    committed.Transaction.RoutePublication?.ToString(), false, steps)
                : PluginUpdateOutcome.Failure(txnId, waiting.ReasonCode!, waiting.Detail, steps, rolledBack: true);
        }

        if (!start.Started)
        {
            steps.Add(new UpdateStep("t12a-start", false, start.Detail, _time.UtcNow));
            var cleared = await ClearAndDisableAsync(committed, txnId, start.ReasonCode ?? UpdateReasonCodes.FormalStartFailed, start.Detail, cancellationToken).ConfigureAwait(false);
            return new PluginUpdateOutcome(
                false, false, true, start.ReasonCode ?? UpdateReasonCodes.FormalStartFailed, start.Detail,
                txnId, cleared.Next?.Generation, null, "Failed", false, steps);
        }

        steps.Add(new UpdateStep("t12a-start", true, $"restored instance {start.Version}", _time.UtcNow));
        var publish = await PublishSequenceAsync(pluginId, txnId, start, steps, cancellationToken).ConfigureAwait(false);
        if (!publish.Succeeded)
        {
            steps.Add(new UpdateStep("t12a-publish", false, publish.Detail, _time.UtcNow));
            return PluginUpdateOutcome.Failure(txnId, publish.ReasonCode!, publish.Detail, steps, rolledBack: true);
        }

        return new PluginUpdateOutcome(
            true,
            false,
            true,
            null,
            "rolled back to " + fallback.Value.Version,
            txnId,
            publish.Snapshot!.Generation,
            fallback.Value.Version,
            publish.Snapshot.Transaction.RoutePublication?.ToString(),
            publish.Snapshot.Transaction.ServiceReady,
            steps);
    }

    private async ValueTask<(bool Ok, PluginStateSnapshot? Next, string? ReasonCode, string Detail)> ClearAndDisableAsync(
        PluginStateSnapshot current,
        string txnId,
        string reasonCode,
        string detail,
        CancellationToken cancellationToken)
    {
        var versions = new Dictionary<string, PluginVersionInfo>(current.Versions, StringComparer.Ordinal);
        foreach (var (version, info) in versions.ToArray())
            versions[version] = info with { State = info.State == PluginVersionState.Active ? PluginVersionState.Quarantined : info.State };

        var next = current with
        {
            Generation = current.Generation + (current.CommittedActiveVersion is null ? 0 : 1),
            Revision = current.Revision + 1,
            CommittedActiveVersion = null,
            CommittedPackageHash = null,
            CommittedManifestHash = null,
            PreviousGoodVersion = null,
            CandidateVersion = null,
            PreTrialService = null,
            Disabled = true,
            Versions = versions,
            Transaction = new PluginTransactionInfo(
                txnId,
                TransactionState.RolledBack,
                false,
                StartPhase.Starting,
                RoutePublication.Failed,
                current.Generation,
                current.Generation + (current.CommittedActiveVersion is null ? 0 : 1),
                reasonCode),
            UpdatedAt = _time.UtcNow.UtcDateTime,
        };

        var result = await CommitAsync(BuildCas(current, next, JournalEvents.Disabled), cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
            return (false, null, result.ReasonCode, result.Detail);

        try
        {
            new StateStore(_storeRoot).WriteQuarantineEvidence(
                new PluginId(current.PluginId),
                txnId,
                current.CommittedActiveVersion ?? "none",
                current.CommittedPackageHash ?? "none",
                reasonCode,
                detail);
        }
        catch
        {
            // Evidence failure never reopens the route.
        }

        return (true, next, null, string.Empty);
    }

    private async ValueTask<(bool Ok, string? ReasonCode, string Detail, DependencyEvidence? Evidence)> VerifyFallbackAsync(
        PluginId pluginId,
        string version,
        string packageHash,
        CancellationToken cancellationToken)
    {
        var packagePath = Path.Combine(_storeRoot, "packages", pluginId.Value, version + ".nupkg");
        if (!File.Exists(packagePath))
            return (false, UpdateReasonCodes.NoPreviousGood, "fallback package is missing", null);

        var verified = await _verifier
            .VerifyForImportAsync(new PackageVerificationRequest(packagePath, version, PackageVerificationPurpose.RetainedReverification), cancellationToken)
            .ConfigureAwait(false);
        if (!verified.Result.Accepted || verified.Package is null)
            return (false, UpdateReasonCodes.RevalidationFailed, $"fallback verification rejected: {verified.Result.ReasonCode}", null);

        if (!string.Equals(verified.Package.Identity.PackageHash, packageHash, StringComparison.OrdinalIgnoreCase))
            return (false, UpdateReasonCodes.CandidateHashMismatch, "fallback package hash changed", null);

        var (deps, evidence) = await _dependencies
            .BuildEvidenceAsync(pluginId, version, verified.Package.Manifest.Model, cancellationToken)
            .ConfigureAwait(false);
        return (deps.Ok, deps.ReasonCode, deps.Detail, evidence);
    }

    private (string Version, PluginVersionInfo Info)? SelectFallback(PluginStateSnapshot snapshot, string? exclude, string? alsoExclude = null)
    {
        if (snapshot.PreviousGoodVersion is { } previous
            && !string.Equals(previous, exclude, StringComparison.Ordinal)
            && !string.Equals(previous, alsoExclude, StringComparison.Ordinal)
            && snapshot.Versions.TryGetValue(previous, out var info)
            && info.State is PluginVersionState.Retained or PluginVersionState.Quarantined)
        {
            return (previous, info);
        }

        return snapshot.Versions
            .Where(pair => pair.Value.State == PluginVersionState.Retained
                           && !string.Equals(pair.Key, exclude, StringComparison.Ordinal)
                           && !string.Equals(pair.Key, alsoExclude, StringComparison.Ordinal))
            .OrderByDescending(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => ((string Version, PluginVersionInfo Info)?)(pair.Key, pair.Value))
            .FirstOrDefault();
    }

    private static string? SelectOlderGood(PluginStateSnapshot snapshot, string restored, string? failed)
    {
        return snapshot.Versions
            .Where(pair => pair.Value.State == PluginVersionState.Retained
                           && !string.Equals(pair.Key, restored, StringComparison.Ordinal)
                           && !string.Equals(pair.Key, failed, StringComparison.Ordinal))
            .OrderByDescending(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Key)
            .FirstOrDefault();
    }

    private async ValueTask<string?> ReadManifestHashAsync(PluginId pluginId, string version, CancellationToken cancellationToken)
    {
        var path = Path.Combine(_storeRoot, "plugins", pluginId.Value, "versions", version, "manifest.json");
        if (!File.Exists(path))
            return null;
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private async ValueTask InvokeFaultAsync(string point, CancellationToken cancellationToken)
    {
#if S5_TEST_HOOKS
        // Test-only injection is compiled in only for the dedicated E2E build and additionally
        // requires an explicit environment switch. A normal Debug/Release Host has no way to arm it.
        if (FaultHook is not { } hook
            || !string.Equals(Environment.GetEnvironmentVariable("HIS_PORTAL_S5_FAULT_HOOK"), "1", StringComparison.Ordinal))
        {
            return;
        }

        _log?.Invoke("s5", "fault injection at " + point);
        await hook(point, cancellationToken).ConfigureAwait(false);
#else
        _ = point;
        _ = cancellationToken;
        await Task.CompletedTask.ConfigureAwait(false);
#endif
    }

    // ---- P2-072 recovery entry points (called by RecoveryRunner after the State R1 plan) ----

    internal async ValueTask<PluginUpdateOutcome> RecoverReadyAsync(
        PluginStateSnapshot snapshot,
        List<UpdateStep> steps,
        CancellationToken cancellationToken)
    {
        if (!_host.Sessions.IsInteractive)
        {
            var waiting = await SetAwaitingSessionAsync(new PluginId(snapshot.PluginId), snapshot, snapshot.Transaction.Id, cancellationToken).ConfigureAwait(false);
            steps.Add(new UpdateStep("awaiting-session", waiting.Ok, waiting.Detail, _time.UtcNow));
            return new PluginUpdateOutcome(false, true, false, UpdateReasonCodes.AwaitingSession,
                "historical Published retained; waiting for login", snapshot.Transaction.Id, snapshot.Generation,
                snapshot.CommittedActiveVersion, "Published", snapshot.Transaction.ServiceReady, steps);
        }

        var start = await StartFormalAsync(snapshot, snapshot.Transaction.Id, cancellationToken).ConfigureAwait(false);
        if (start.AwaitingSession)
        {
            var waiting = await SetAwaitingSessionAsync(new PluginId(snapshot.PluginId), snapshot, snapshot.Transaction.Id, cancellationToken).ConfigureAwait(false);
            steps.Add(new UpdateStep("awaiting-session", waiting.Ok, waiting.Detail, _time.UtcNow));
            return waiting.Ok
                ? new PluginUpdateOutcome(false, true, false, UpdateReasonCodes.AwaitingSession, "cold start waits for login", snapshot.Transaction.Id, snapshot.Generation, snapshot.CommittedActiveVersion, snapshot.Transaction.RoutePublication?.ToString(), snapshot.Transaction.ServiceReady, steps)
                : PluginUpdateOutcome.Failure(snapshot.Transaction.Id, waiting.ReasonCode!, waiting.Detail, steps);
        }

        if (!start.Started)
        {
            steps.Add(new UpdateStep("cold-start", false, start.Detail, _time.UtcNow));
            return await TryDisableFailClosedAsync(snapshot, start.ReasonCode ?? UpdateReasonCodes.FormalStartFailed, start.Detail, steps, cancellationToken).ConfigureAwait(false);
        }

        var current = snapshot;
        if (snapshot.Transaction.StartPhase == StartPhase.AwaitingSession)
        {
            var started = WithTransaction(snapshot, snapshot.Transaction.State, snapshot.Transaction.ServiceReady, StartPhase.Started, snapshot.Transaction.RoutePublication, "logged-in");
            var startedResult = await CommitAsync(BuildCas(snapshot, started, JournalEvents.ServiceReady), cancellationToken).ConfigureAwait(false);
            if (!startedResult.Ok)
                return PluginUpdateOutcome.Failure(snapshot.Transaction.Id, startedResult.ReasonCode!, startedResult.Detail, steps, rolledBack: true);
            current = startedResult.Next!;
        }

        var prepared = await _host.Publication.PrepareAsync(ToView(current), cancellationToken).ConfigureAwait(false);
        if (!prepared.Prepared)
        {
            steps.Add(new UpdateStep("p3-reprepare", false, prepared.Detail, _time.UtcNow));
            return PluginUpdateOutcome.Failure(current.Transaction.Id, prepared.ReasonCode ?? UpdateReasonCodes.RoutePublishFailed,
                "historical Published could not rebuild trusted P3 material/routes; every entry stays closed", steps, rolledBack: true);
        }

        steps.Add(new UpdateStep("p3-reprepare", true, $"{prepared.RouteCount} route(s) re-prepared before P5", _time.UtcNow));

        var publish = await _host.Publication
            .PublishAsync(new PublicationRequest(ToView(current), OperationIdFor(snapshot.Transaction.Id)), cancellationToken)
            .ConfigureAwait(false);
        steps.Add(new UpdateStep("p5-gate-swap", publish.Published, publish.Detail, _time.UtcNow));
        if (!publish.Published)
            return await TryDisableFailClosedAsync(current, publish.ReasonCode ?? UpdateReasonCodes.RoutePublishFailed, publish.Detail, steps, cancellationToken).ConfigureAwait(false);

        return new PluginUpdateOutcome(true, false, false, null, "cold start published", current.Transaction.Id,
            current.Generation, current.CommittedActiveVersion, "Published", current.Transaction.ServiceReady, steps);
    }

    internal async ValueTask<PluginUpdateOutcome> RecoverT10aAsync(
        PluginStateSnapshot snapshot,
        List<UpdateStep> steps,
        CancellationToken cancellationToken)
    {
        if (!_host.Sessions.IsInteractive)
        {
            var waiting = await SetAwaitingSessionAsync(new PluginId(snapshot.PluginId), snapshot, snapshot.Transaction.Id, cancellationToken).ConfigureAwait(false);
            steps.Add(new UpdateStep("awaiting-session", waiting.Ok, waiting.Detail, _time.UtcNow));
            return waiting.Ok
                ? new PluginUpdateOutcome(false, true, false, UpdateReasonCodes.AwaitingSession, "T10a waits for login", snapshot.Transaction.Id, snapshot.Generation, snapshot.CommittedActiveVersion, "None", false, steps)
                : PluginUpdateOutcome.Failure(snapshot.Transaction.Id, waiting.ReasonCode!, waiting.Detail, steps);
        }

        var start = await StartFormalAsync(snapshot, snapshot.Transaction.Id, cancellationToken).ConfigureAwait(false);
        if (start.AwaitingSession)
        {
            var waiting = await SetAwaitingSessionAsync(new PluginId(snapshot.PluginId), snapshot, snapshot.Transaction.Id, cancellationToken).ConfigureAwait(false);
            steps.Add(new UpdateStep("awaiting-session", waiting.Ok, waiting.Detail, _time.UtcNow));
            return waiting.Ok
                ? new PluginUpdateOutcome(false, true, false, UpdateReasonCodes.AwaitingSession, "T10a waits for login", snapshot.Transaction.Id, snapshot.Generation, snapshot.CommittedActiveVersion, "None", false, steps)
                : PluginUpdateOutcome.Failure(snapshot.Transaction.Id, waiting.ReasonCode!, waiting.Detail, steps);
        }

        if (!start.Started)
        {
            steps.Add(new UpdateStep("formal-start", false, start.Detail, _time.UtcNow));
            return await RollbackAsync(new PluginId(snapshot.PluginId), snapshot.Transaction.Id, snapshot,
                start.ReasonCode ?? UpdateReasonCodes.FormalStartFailed, start.Detail, steps, cancellationToken, instance: null).ConfigureAwait(false);
        }

        var publish = await PublishSequenceAsync(new PluginId(snapshot.PluginId), snapshot.Transaction.Id, start, steps, cancellationToken).ConfigureAwait(false);
        if (!publish.Succeeded)
        {
            if (publish.Superseded)
            {
                await StopOwnedInstanceAsync(new PluginId(snapshot.PluginId), snapshot.Transaction.Id, publish.Instance ?? start, UpdateReasonCodes.StateConflict, cancellationToken).ConfigureAwait(false);
                return PluginUpdateOutcome.Failure(snapshot.Transaction.Id, UpdateReasonCodes.StateConflict, publish.Detail, steps);
            }

            return await RollbackAsync(new PluginId(snapshot.PluginId), snapshot.Transaction.Id, publish.Snapshot ?? snapshot,
                publish.ReasonCode!, publish.Detail, steps, cancellationToken, publish.Instance ?? start).ConfigureAwait(false);
        }

        return new PluginUpdateOutcome(true, false, false, null, "T10a recovered", snapshot.Transaction.Id,
            publish.Snapshot!.Generation, publish.Snapshot.CommittedActiveVersion, "Published", true, steps);
    }

    internal ValueTask<PluginUpdateOutcome> RecoverT12aAsync(
        PluginStateSnapshot snapshot,
        List<UpdateStep> steps,
        CancellationToken cancellationToken) =>
        RecoverT10aAsync(snapshot, steps, cancellationToken);

    internal async ValueTask<PluginUpdateOutcome> ResumeAwaitingSessionAsync(
        PluginId pluginId,
        List<UpdateStep> steps,
        CancellationToken cancellationToken)
    {
        var current = await ReadCurrentAsync(pluginId, cancellationToken).ConfigureAwait(false);
        if (current is null)
            return PluginUpdateOutcome.Failure("recovery", UpdateReasonCodes.StateReadFailed, "no snapshot", steps);

        if (current.Transaction.StartPhase != StartPhase.AwaitingSession)
        {
            steps.Add(new UpdateStep("awaiting-session", true, "already resumed by another owner", _time.UtcNow));
            return new PluginUpdateOutcome(true, false, false, UpdateReasonCodes.AlreadyRecovered, "not waiting",
                current.Transaction.Id, current.Generation, current.CommittedActiveVersion,
                current.Transaction.RoutePublication?.ToString(), current.Transaction.ServiceReady, steps);
        }

        if (!_host.Sessions.IsInteractive)
        {
            steps.Add(new UpdateStep("awaiting-session", true, "no interactive session; remains waiting", _time.UtcNow));
            return new PluginUpdateOutcome(false, true, false, UpdateReasonCodes.AwaitingSession, "still waiting",
                current.Transaction.Id, current.Generation, current.CommittedActiveVersion,
                current.Transaction.RoutePublication?.ToString(), current.Transaction.ServiceReady, steps);
        }

        if (current.Transaction.ServiceReady && current.Transaction.RoutePublication == RoutePublication.Published)
            return await RecoverReadyAsync(current, steps, cancellationToken).ConfigureAwait(false);

        var started = WithTransaction(current, current.Transaction.State, false, StartPhase.Starting, RoutePublication.None, "T10a-login");
        var result = await CommitAsync(BuildCas(current, started, JournalEvents.Intent), cancellationToken).ConfigureAwait(false);
        if (!result.Ok)
            return PluginUpdateOutcome.Failure(current.Transaction.Id, result.ReasonCode!, result.Detail, steps);

        return await RecoverT10aAsync(result.Next!, steps, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<PluginUpdateOutcome> RecoverPreparedAsync(
        PluginStateSnapshot snapshot,
        List<UpdateStep> steps,
        CancellationToken cancellationToken)
    {
        var marker = snapshot.PreTrialService;
        if (marker is null)
        {
            // First install: there is no old committed version. Quarantine the candidate and disable
            // the namespace rather than inventing an old identity.
            if (snapshot.CommittedActiveVersion is null)
            {
                var cleared = await ClearAndDisableAsync(snapshot, snapshot.Transaction.Id, UpdateReasonCodes.NoPreviousGood,
                    "first-install candidate isolation with no committed version", cancellationToken).ConfigureAwait(false);
                steps.Add(new UpdateStep("pretrial-no-old-version", cleared.Ok, cleared.Detail, _time.UtcNow));
                return PluginUpdateOutcome.Failure(snapshot.Transaction.Id, UpdateReasonCodes.NoPreviousGood,
                    "first install did not complete; candidate isolated and plugin disabled", steps, rolledBack: true);
            }

            return await TryDisableFailClosedAsync(snapshot, UpdateReasonCodes.RecoveryConflict,
                "preTrialService is missing but a committed version exists", steps, cancellationToken).ConfigureAwait(false);
        }

        var markerValid = marker.SourceGeneration == snapshot.Generation
                          && string.Equals(marker.SourceVersion, snapshot.CommittedActiveVersion, StringComparison.Ordinal)
                          && string.Equals(marker.SourcePackageHash, snapshot.CommittedPackageHash, StringComparison.OrdinalIgnoreCase)
                          && string.Equals(marker.SourceManifestHash, snapshot.CommittedManifestHash, StringComparison.OrdinalIgnoreCase)
                          && !string.IsNullOrWhiteSpace(marker.SourceTransactionId)
                          && !string.IsNullOrWhiteSpace(marker.SourceSnapshotHash)
                          && !string.Equals(marker.SourceSnapshotHash, snapshot.SnapshotHash, StringComparison.Ordinal)
                          && (marker.SourceTransactionState is "Committed" or "RolledBack");
        if (!markerValid)
        {
            return await TryDisableFailClosedAsync(snapshot, UpdateReasonCodes.RecoveryConflict,
                "preTrialService does not match the old committed identity", steps, cancellationToken).ConfigureAwait(false);
        }

        var verify = await VerifyFallbackAsync(new PluginId(snapshot.PluginId), marker.SourceVersion, marker.SourcePackageHash, cancellationToken).ConfigureAwait(false);
        if (!verify.Ok)
        {
            steps.Add(new UpdateStep("pretrial-verify", false, verify.Detail, _time.UtcNow));
            return await ExecuteT12Async(new PluginId(snapshot.PluginId), marker.SourceTransactionId, snapshot,
                verify.ReasonCode ?? UpdateReasonCodes.RevalidationFailed, verify.Detail, steps, cancellationToken).ConfigureAwait(false);
        }

        var state = Enum.TryParse<TransactionState>(marker.SourceTransactionState, out var parsedState) ? parsedState : TransactionState.Committed;
        var restored = snapshot with
        {
            Revision = snapshot.Revision + 1,
            CandidateVersion = null,
            PreTrialService = null,
            Transaction = snapshot.Transaction with
            {
                Id = marker.SourceTransactionId,
                State = state,
                ServiceReady = false,
                StartPhase = StartPhase.Starting,
                RoutePublication = RoutePublication.None,
                Reason = "pretrial-restore",
            },
            UpdatedAt = _time.UtcNow.UtcDateTime,
        };
        var restore = await CommitAsync(BuildCas(snapshot, restored, JournalEvents.TrialFailed), cancellationToken).ConfigureAwait(false);
        if (!restore.Ok)
            return PluginUpdateOutcome.Failure(snapshot.Transaction.Id, restore.ReasonCode!, restore.Detail, steps, rolledBack: true);
        steps.Add(new UpdateStep("pretrial-restore", true, $"restored {marker.SourceVersion} without a generation change", _time.UtcNow));

        var start = await StartFallbackAsync(restore.Next!, cancellationToken).ConfigureAwait(false);
        if (start.AwaitingSession)
        {
            var waiting = await SetAwaitingSessionAsync(new PluginId(snapshot.PluginId), restore.Next!, restore.Next!.Transaction.Id, cancellationToken).ConfigureAwait(false);
            steps.Add(new UpdateStep("pretrial-awaiting-session", waiting.Ok, waiting.Detail, _time.UtcNow));
            return waiting.Ok
                ? new PluginUpdateOutcome(false, true, true, UpdateReasonCodes.AwaitingSession,
                    "pre-Trial recovery preserved the old pointer and waits for a normal login",
                    restore.Next!.Transaction.Id, restore.Next.Generation, marker.SourceVersion, "None", false, steps)
                : PluginUpdateOutcome.Failure(restore.Next!.Transaction.Id, waiting.ReasonCode!, waiting.Detail, steps, rolledBack: true);
        }

        if (!start.Started)
        {
            steps.Add(new UpdateStep("pretrial-start", false, start.Detail, _time.UtcNow));
            return await ExecuteT12Async(new PluginId(snapshot.PluginId), restore.Next!.Transaction.Id, restore.Next!,
                start.ReasonCode ?? UpdateReasonCodes.FormalStartFailed, start.Detail, steps, cancellationToken).ConfigureAwait(false);
        }

        var publish = await PublishSequenceAsync(new PluginId(snapshot.PluginId), snapshot.Transaction.Id, start, steps, cancellationToken).ConfigureAwait(false);
        if (!publish.Succeeded)
        {
            await StopOwnedInstanceAsync(new PluginId(snapshot.PluginId), snapshot.Transaction.Id, publish.Instance ?? start, UpdateReasonCodes.RoutePublishFailed, cancellationToken).ConfigureAwait(false);
            return await ExecuteT12Async(new PluginId(snapshot.PluginId), snapshot.Transaction.Id, publish.Snapshot ?? restore.Next!,
                publish.ReasonCode ?? UpdateReasonCodes.RoutePublishFailed, publish.Detail, steps, cancellationToken).ConfigureAwait(false);
        }

        return new PluginUpdateOutcome(true, false, true, null, "pre-Trial transaction recovered",
            publish.Snapshot!.Transaction.Id, publish.Snapshot.Generation, publish.Snapshot.CommittedActiveVersion, "Published", true, steps);
    }

    internal async ValueTask<PluginUpdateOutcome> ContinueRollbackAsync(
        PluginStateSnapshot snapshot,
        List<UpdateStep> steps,
        CancellationToken cancellationToken) =>
        await ExecuteT12Async(new PluginId(snapshot.PluginId), snapshot.Transaction.Id, snapshot,
            UpdateReasonCodes.RecoveryConflict, "RollbackPending continuation", steps, cancellationToken).ConfigureAwait(false);

    internal async ValueTask<PluginUpdateOutcome> TryDisableFailClosedAsync(
        PluginStateSnapshot snapshot,
        string reasonCode,
        string detail,
        List<UpdateStep> steps,
        CancellationToken cancellationToken)
    {
        var next = snapshot with
        {
            Revision = snapshot.Revision + 1,
            Disabled = true,
            CandidateVersion = null,
            PreTrialService = null,
            Transaction = snapshot.Transaction with
            {
                State = TransactionState.RollbackPending,
                ServiceReady = false,
                StartPhase = StartPhase.Starting,
                RoutePublication = RoutePublication.Failed,
                Reason = reasonCode,
            },
            UpdatedAt = _time.UtcNow.UtcDateTime,
        };
        var result = await CommitAsync(BuildCas(snapshot, next, JournalEvents.Disabled), cancellationToken).ConfigureAwait(false);
        steps.Add(new UpdateStep("fail-closed-disable", result.Ok, result.Ok ? "disabled evidence recorded" : result.Detail, _time.UtcNow));
        return new PluginUpdateOutcome(false, false, false, reasonCode, detail, snapshot.Transaction.Id,
            snapshot.Generation, null, "Failed", false, steps);
    }

    // ---- end recovery entry points ----

    private PublishedServiceView ToView(PluginStateSnapshot snapshot) =>
        new(
            new PluginId(snapshot.PluginId),
            snapshot.CommittedActiveVersion ?? string.Empty,
            snapshot.Generation,
            snapshot.Revision,
            snapshot.Transaction.Id,
            snapshot.CommittedPackageHash ?? string.Empty,
            snapshot.CommittedManifestHash ?? string.Empty,
            snapshot.Transaction.State.ToString(),
            snapshot.Transaction.ServiceReady,
            snapshot.Transaction.RoutePublication?.ToString() ?? "None",
            snapshot.Transaction.StartPhase?.ToString() ?? string.Empty,
            snapshot.SnapshotHash,
            _host.Sessions.Epoch,
            _host.Sessions.AuthorizationVersion,
            _host.Sessions.PolicyRevision);

    private sealed record PublishSequenceResult(
        bool Succeeded,
        PluginStateSnapshot? Snapshot,
        string? ReasonCode,
        string Detail,
        FormalStartResult? Instance,
        bool Superseded)
    {
        public static PublishSequenceResult Ok(PluginStateSnapshot snapshot, FormalStartResult instance) =>
            new(true, snapshot, null, string.Empty, instance, false);

        public static PublishSequenceResult Fail(PluginStateSnapshot? snapshot, FormalStartResult? instance, string reasonCode, string detail, bool superseded) =>
            new(false, snapshot, reasonCode, detail, instance, superseded);
    }
}

/// <summary>
/// The durable CAS committed, but the Host could not regain the shared authoritative read ownership.
/// The committed snapshot identity is carried so no caller guesses or repeats the transaction.
/// </summary>
public sealed class StateOwnershipLostException : Exception
{
    public StateOwnershipLostException(PluginStateSnapshot committed, string message)
        : base(message)
    {
        Committed = committed;
    }

    public PluginStateSnapshot Committed { get; }
}
