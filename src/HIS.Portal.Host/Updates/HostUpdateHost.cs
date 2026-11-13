using HIS.Portal.Host.Diagnostics;
using HIS.Portal.Host.Security;
using HIS.Portal.Runtime.Leases;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.Runtime.Loading;
using HIS.Portal.Runtime.Routing;
using HIS.Portal.Runtime.Security;
using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Manifest;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Packaging.Updates;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;
using HIS.Portal.Updater.Loading;

namespace HIS.Portal.Host.Updates;

/// <summary>
/// Real host implementation of the S5 ports. It composes the accepted S4 services (authority lease,
/// route gate/commit boundary, shared operation leases, stop coordinator, session manager, instance
/// registry and audit) with the real runtime loader and the S1 trust/verification adapter. The Updater
/// itself never sees Runtime, Host, Avalonia or a business type.
/// </summary>
public sealed class HostUpdateHost : IPluginUpdateHost, IAsyncDisposable
{
    private readonly HostSecurityComposition _security;
    private readonly PluginRuntime _runtime;
    private readonly CommittedPackageMaterialProvider _provider;
    private readonly PluginTrialHost _trials;
    private readonly ISitePolicySource _policySource;
    private readonly HostDiagnostics _diagnostics;
    private readonly object _sync = new();
    private readonly Dictionary<string, (string OperationId, string CloseOwner)> _closeOwners = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PluginOperationLease> _operationLeases = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _authorityHandoff = new(1, 1);

    /// <summary>Test-only: make P3 route preparation fail after P1/P2; never set in production.</summary>
    public bool TestFailPrepare { get; set; }

    public HostUpdateHost(
        HostSecurityComposition security,
        PluginRuntime runtime,
        CommittedPackageMaterialProvider provider,
        PluginTrialHost trials,
        ISitePolicySource policySource,
        HostDiagnostics diagnostics)
    {
        _security = security ?? throw new ArgumentNullException(nameof(security));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _trials = trials ?? throw new ArgumentNullException(nameof(trials));
        _policySource = policySource ?? throw new ArgumentNullException(nameof(policySource));
        _diagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));

        Ownership = new OwnershipPort(this);
        StopGate = new StopGatePort(this);
        Trials = new TrialPort(this);
        Formal = new FormalPort(this);
        Publication = new PublicationPort(this);
        Policy = new PolicyPort(this);
        Sessions = new SessionPort(security.Sessions, security.Security);
    }

    public IStoreOwnershipPort Ownership { get; }

    public IPluginStopGate StopGate { get; }

    public IPluginTrialHost Trials { get; }

    public IFormalPluginStartHost Formal { get; }

    public IRoutePublicationHost Publication { get; }

    public IUpdatePolicyGate Policy { get; }

    public IUpdateSessionState Sessions { get; }

    public PluginTrialHost TrialHost => _trials;

    public event Action<PluginId, string>? AwaitingSessionPersisted;

    public ValueTask OnAwaitingSessionPersistedAsync(PluginId pluginId, string transactionId, CancellationToken cancellationToken = default)
    {
        AwaitingSessionPersisted?.Invoke(pluginId, transactionId);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _trials.DisposeAsync();

    private async ValueTask<bool> AuditAsync(string pluginId, string? version, string resource, string decision, string reason, CancellationToken cancellationToken)
    {
        try
        {
            var session = _security.Sessions.Current;
            var record = new AuditRecord
            {
                AuditId = "s5-" + Guid.NewGuid().ToString("N"),
                TimestampUtc = DateTimeOffset.UtcNow,
                CorrelationId = AuditHash.SafeCorrelation(Guid.NewGuid().ToString("N")),
                SessionIdHash = session.SessionId is { Length: > 0 } sid ? AuditHash.SafeCorrelation(sid) : string.Empty,
                UserIdHash = session.Principal is { } principal ? AuditHash.SafeCorrelation(principal.SubjectDigest) : string.Empty,
                PluginId = pluginId,
                PluginVersion = version,
                Resource = AuditHash.OpaqueResource(resource),
                Decision = decision,
                ReasonCode = reason,
                ActorType = S4AuditActorTypes.System,
            };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var pending = _security.Audit.AppendAsync(record, timeout.Token).AsTask();
            AuditWriteResult result;
            try
            {
                // A sink that ignores its cancellation token can never be bounded by CancelAfter alone.
                result = await pending.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _ = pending.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                _diagnostics.Record("s5", "required audit exceeded the hard wait limit");
                return false;
            }
            if (!result.Written)
            {
                _diagnostics.Record("s5", $"required audit was not written: {result.Status} {result.Detail}");
                return false;
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            _diagnostics.Record("s5", "required audit timed out");
            return false;
        }
        catch (Exception ex)
        {
            _diagnostics.Record("s5", "required audit threw: " + ex.GetBaseException().Message);
            return false;
        }
    }

    private PluginOperationLease? LeaseFor(PluginId pluginId, string operationId)
    {
        lock (_sync)
        {
            return _operationLeases.TryGetValue(pluginId.Value + "|" + operationId, out var lease) && !lease.IsDisposed
                ? lease
                : null;
        }
    }

    private sealed class OwnershipPort(HostUpdateHost owner) : IStoreOwnershipPort
    {
        public async ValueTask<StoreOwnershipResult> ReleaseForWriteAsync(string reason, CancellationToken cancellationToken = default)
        {
            await owner._authorityHandoff.WaitAsync(cancellationToken).ConfigureAwait(false);
            var result = owner._security.ReleaseStoreOwnership();
            if (!result.Ok)
                owner._authorityHandoff.Release();
            owner._diagnostics.Record("s5", "store ownership release: " + (result.Ok ? "ok" : result.Detail));
            return result;
        }

        public ValueTask<StoreOwnershipResult> ReacquireAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                var result = owner._security.ReacquireStoreOwnership();
                if (!result.Ok)
                {
                    owner._diagnostics.Record("s5", "store ownership reacquire failed: " + result.Detail);
                    return ValueTask.FromResult(result);
                }

                // Re-read each ready instance against the new authority. A stale instance is faulted and
                // its gate closed; the rest of the host and other plugins keep running.
                foreach (var record in owner._security.Registry.Instances.Where(instance => instance.State == RegisteredInstanceState.Ready))
                {
                    try
                    {
                        var snapshot = new StateStore(owner._security.StoreRoot).ReadActiveSnapshot(record.PluginId);
                        if (snapshot is not null
                            && snapshot.Transaction.State is TransactionState.Prepared or TransactionState.RunningTrial)
                        {
                            // An update owns this transition; the stop gate will stop/unload the old
                            // instance or the Prepared abort restores its exact committed state.
                            continue;
                        }

                    if (snapshot is null
                        || snapshot.Disabled
                        || !string.Equals(snapshot.CommittedActiveVersion, record.Version, StringComparison.Ordinal)
                        || snapshot.Generation != record.CommitGeneration
                        || !string.Equals(snapshot.CommittedPackageHash, record.PackageHash, StringComparison.Ordinal)
                        || snapshot.Transaction.State is not (TransactionState.Committed or TransactionState.RolledBack)
                        || !snapshot.Transaction.ServiceReady
                        || snapshot.Transaction.RoutePublication != RoutePublication.Published)
                    {
                        // Faulting is enough: the registry is the in-process admission source and a
                        // non-Ready/non-matching record is denied. No extra close reason is left that
                        // a later successful publish would have to guess and remove.
                        owner._security.Registry.MarkFaulted(record.PluginId, record.AlcId, "AUTHORITY_REVALIDATION_FAILED");
                        owner._diagnostics.Record("s5", $"instance '{record.PluginId}' faulted after authority revalidation");
                    }
                }
                catch (Exception ex)
                {
                    owner._security.Registry.MarkFaulted(record.PluginId, record.AlcId, "AUTHORITY_REVALIDATION_FAILED");
                    owner._diagnostics.Record("s5", $"instance '{record.PluginId}' revalidation failed closed: {ex.GetBaseException().Message}");
                }
            }

            return ValueTask.FromResult(StoreOwnershipResult.Success);
            }
            finally
            {
                owner._authorityHandoff.Release();
            }
        }
    }

    private sealed class StopGatePort(HostUpdateHost owner) : IPluginStopGate
    {
        public async ValueTask<OperationLeaseView> BeginOperationAsync(PluginId pluginId, string operationId, CancellationToken cancellationToken = default)
        {
            var key = Key(pluginId, operationId);
            lock (owner._sync)
            {
                if (owner._operationLeases.ContainsKey(key))
                    return OperationLeaseView.Refused("DUPLICATE_OPERATION", "this exact operation already owns a live lease handle");
            }

            try
            {
                var lease = await owner._security.Leases.AcquireOperationAsync(pluginId.Value, operationId, cancellationToken).ConfigureAwait(false);
                lock (owner._sync)
                    owner._operationLeases[key] = lease;
                return OperationLeaseView.Ok;
            }
            catch (LeaseBusyException ex)
            {
                return OperationLeaseView.BusyResult(ex.Message);
            }
        }

        public async ValueTask EndOperationAsync(PluginId pluginId, string operationId, CancellationToken cancellationToken = default)
        {
            PluginOperationLease? lease = null;
            var key = Key(pluginId, operationId);
            lock (owner._sync)
            {
                if (owner._operationLeases.Remove(key, out var found))
                    lease = found;
            }

            if (lease is not null)
                await lease.DisposeAsync().ConfigureAwait(false);
        }

        private static string Key(PluginId pluginId, string operationId) => pluginId.Value + "|" + operationId;

        public async ValueTask<StopGateView> CloseAndStopAsync(PluginId pluginId, string operationId, CancellationToken cancellationToken = default)
        {
            var held = owner.LeaseFor(pluginId, operationId);
            if (held is null)
                return StopGateView.RefusedResult("OPERATION_LEASE_NOT_HELD", "no live operation lease handle for this entry");

            var closeOwner = operationId + "-close";
            lock (owner._sync)
            {
                if (owner._closeOwners.TryGetValue(pluginId.Value, out var existing)
                    && !string.Equals(existing.OperationId, operationId, StringComparison.Ordinal))
                {
                    return StopGateView.RefusedResult(UpdateReasonCodes.StopGateRefused, "another update operation owns the close/gate token");
                }

                owner._closeOwners[pluginId.Value] = (operationId, closeOwner);
            }

            var close = await owner._security.Boundary
                .CloseAndDrainAsync(
                    pluginId.Value,
                    closeOwner,
                    () => owner._security.Sessions.Current.IsInteractive,
                    independentInvalidation: false,
                    cancellationToken)
                .ConfigureAwait(false);

            // Only an explicit Drained result may continue. ReopenedForOldVersion, KeptClosedByInvalidation,
            // timeouts and cancellations are all fail closed for the update operation.
            if (close.Status != GateCloseStatus.Drained)
            {
                owner._security.Leases.OpenGate(pluginId.Value, closeOwner);
                owner._diagnostics.Record("s5", $"update drain did not complete for '{pluginId}': {close.Status} {close.Detail}");
                return close.Status is GateCloseStatus.DrainTimedOut or GateCloseStatus.DrainCancelled
                    ? StopGateView.BusyResult(close.Detail)
                    : StopGateView.RefusedResult(UpdateReasonCodes.StopGateRefused, $"the gate is not drained ({close.Status})");
            }

            if (!owner._runtime.TryGetInstanceBinding(pluginId, out _))
            {
                // First install or an already stopped instance: the close/drain above is the whole
                // gate. There is nothing to stop and no reason to ask the stop coordinator to fail.
                owner._diagnostics.Record("s5", $"update gate closed for '{pluginId}' with no running instance");
                return StopGateView.Ok;
            }

            if (owner._security.StopCoordinator is null)
                return StopGateView.RefusedResult(UpdateReasonCodes.StopGateRefused, "the S4 stop coordinator is not attached");

            var stop = await owner._security.StopCoordinator
                .StopUnderHeldOperationAsync(pluginId, operationId, held, cancellationToken)
                .ConfigureAwait(false);
            if (!stop.Stopped)
            {
                owner._diagnostics.Record("s5", $"stop outcome: stopped={stop.Stopped} pending={stop.Pending} reason={stop.ReasonCode ?? "<null>"} detail={stop.Detail} block={stop.BlockReason}");
                // The old instance was not stopped. Return this operation's close reason and leave the
                // old version serving exactly as before; the updater restores the Prepared marker.
                owner._security.Leases.OpenGate(pluginId.Value, closeOwner);
                owner._diagnostics.Record("s5", $"update stop refused for '{pluginId}': {stop.Detail}");
                return stop.BlockReason == StopBlockReason.None
                    ? StopGateView.RefusedResult(stop.ReasonCode ?? UpdateReasonCodes.StopGateRefused, stop.Detail)
                    : StopGateView.BusyResult(stop.Detail);
            }

            if (stop.Pending)
            {
                owner._diagnostics.Record("s5", $"update stop for '{pluginId}' is still pending; Trial/T10 must not start");
                return StopGateView.PendingResult("STOP_UNLOAD_PENDING");
            }

            owner._diagnostics.Record("s5", $"update stop gate acquired for '{pluginId}'; old instance stopped and unloaded");
            return StopGateView.Ok;
        }

        public async ValueTask AbortAsync(PluginId pluginId, string operationId, string reason, CancellationToken cancellationToken = default)
        {
            string? closeOwner = null;
            lock (owner._sync)
            {
                if (owner._closeOwners.TryGetValue(pluginId.Value, out var stored)
                    && string.Equals(stored.OperationId, operationId, StringComparison.Ordinal))
                {
                    closeOwner = stored.CloseOwner;
                    owner._closeOwners.Remove(pluginId.Value);
                }
            }

            if (closeOwner is not null)
            {
                owner._security.Leases.OpenGate(pluginId.Value, closeOwner);
                owner._diagnostics.Record("s5", $"update gate reopened for '{pluginId}' after {reason}");

                // The old instance was never stopped: it is the same live ALC. Rebase its published
                // token to the historical snapshot that AbortPrepared restored, so RouteGate sees the
                // same transaction/generation/revision/material it actually serves.
                if (owner._runtime.TryGetInstanceBinding(pluginId, out var binding)
                    && owner._runtime.TryGetSlotMaterial(pluginId) is { } material)
                {
                    var snapshot = new StateStore(owner._security.StoreRoot).ReadActiveSnapshot(pluginId);
                    if (snapshot is not null
                        && snapshot.Transaction.State is TransactionState.Committed or TransactionState.RolledBack
                        && snapshot.Transaction.ServiceReady
                        && snapshot.Transaction.RoutePublication == RoutePublication.Published
                        && string.Equals(snapshot.CommittedActiveVersion, material.Version, StringComparison.Ordinal)
                        && string.Equals(snapshot.CommittedPackageHash, material.PackageHash, StringComparison.OrdinalIgnoreCase))
                    {
                        var restoredMaterial = material.WithAuthoritativeService(
                            snapshot.Generation,
                            snapshot.Revision,
                            snapshot.SnapshotHash,
                            snapshot.Transaction.Id,
                            true,
                            "Published");
                        if (owner._runtime.UpdatePublishedMaterial(pluginId, restoredMaterial))
                        {
                            var ready = owner._security.Registry.MarkReady(pluginId, binding, snapshot);
                            owner._diagnostics.Record("s5", $"old instance rebased after {reason}: {ready.Ready} {ready.Detail}");
                        }
                    }
                }
            }
            else
            {
                owner._diagnostics.Record("s5", $"update abort for '{pluginId}' did not own the gate token; left it untouched");
            }
        }
    }

    private sealed class TrialPort(HostUpdateHost owner) : IPluginTrialHost
    {
        public async ValueTask<TrialStartResult> StartTrialAsync(TrialStartRequest request, CancellationToken cancellationToken = default)
        {
            if (!await owner.AuditAsync(request.PluginId.Value, request.Version, "trial-start", S4AuditDecisions.Allow,
                    "TRIAL_ISOLATED_NO_FORMAL_PERMISSIONS", cancellationToken).ConfigureAwait(false))
            {
                return TrialStartResult.Reject(UpdateReasonCodes.AuditRequired, "the required Trial start audit was not written");
            }

            var result = await owner._trials.StartTrialAsync(request, cancellationToken).ConfigureAwait(false);
            if (result.Started)
            {
                if (!await owner.AuditAsync(request.PluginId.Value, request.Version, "trial-health",
                        result.Healthy ? S4AuditDecisions.Allow : S4AuditDecisions.Deny,
                        result.Healthy ? "TRIAL_HEALTHY" : result.ReasonCode ?? UpdateReasonCodes.TrialUnhealthy,
                        cancellationToken).ConfigureAwait(false))
                {
                    var release = await owner._trials.ReleaseTrialAsync(result.TrialId, cancellationToken).ConfigureAwait(false);
                    return TrialStartResult.Reject(UpdateReasonCodes.AuditRequired,
                        "the required Trial health audit was not written; the Trial was released",
                        cleanupPending: release.Pending || !release.Released);
                }
            }

            owner._diagnostics.Record("s5", $"trial start for '{request.PluginId}': {(result.Started && result.Healthy ? "healthy" : result.Detail)}");
            return result;
        }

        public ValueTask<PluginHealthResult> CheckHealthAsync(string trialId, CancellationToken cancellationToken = default) =>
            owner._trials.CheckHealthAsync(trialId, cancellationToken);

        public async ValueTask<TrialReleaseResult> ReleaseTrialAsync(string trialId, CancellationToken cancellationToken = default)
        {
            var result = await owner._trials.ReleaseTrialAsync(trialId, cancellationToken).ConfigureAwait(false);
            owner._diagnostics.Record("s5", $"trial release '{trialId}': released={result.Released}; pending={result.Pending}; {result.Detail}");
            return result;
        }
    }

    private sealed class FormalPort(HostUpdateHost owner) : IFormalPluginStartHost
    {
        public async ValueTask<FormalStartResult> StartFormalAsync(FormalStartRequest request, CancellationToken cancellationToken = default)
        {
            var expectation = request.Expectation;
            if (expectation.RequiresSession && !owner._security.Sessions.Current.IsInteractive)
                return FormalStartResult.AwaitSession("no current interactive session");

            if (owner._runtime.TryGetInstanceBinding(expectation.PluginId, out var existing)
                && string.Equals(existing.Version, expectation.Version, StringComparison.Ordinal)
                && string.Equals(existing.PackageHash, expectation.PackageHash, StringComparison.OrdinalIgnoreCase))
            {
                var authority = await owner._security.Authority.ReadAsync(expectation.PluginId, cancellationToken).ConfigureAwait(false);
                if (!authority.Proven || authority.State is null)
                    return FormalStartResult.Reject(UpdateReasonCodes.OwnershipUnproven, authority.ReasonCode + ": " + authority.Detail);

                if (!owner._security.Registry.TryGet(expectation.PluginId, out var existingRecord) || existingRecord is null)
                    return FormalStartResult.Reject("STALE_INSTANCE", "the running instance has no registry record");
                if (!existingRecord.IsCurrentProcess
                    || existingRecord.State is not (RegisteredInstanceState.Starting or RegisteredInstanceState.Ready)
                    || existingRecord.Binding.AlcId != existing.AlcId
                    || existingRecord.Binding.Generation != existing.Generation
                    || !string.Equals(existingRecord.PackageHash, expectation.PackageHash, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(existingRecord.TransactionId, expectation.TransactionId, StringComparison.Ordinal)
                    || !string.Equals(existingRecord.SnapshotHash, expectation.SnapshotHash, StringComparison.Ordinal)
                    || existingRecord.CommitGeneration != expectation.Generation
                    || existingRecord.CommitRevision != expectation.Revision
                    || !string.Equals(existingRecord.ManifestHash, expectation.ManifestHash, StringComparison.OrdinalIgnoreCase))
                {
                    return FormalStartResult.Reject("STALE_INSTANCE", "the running instance's actual load identity does not belong to this exact transaction chain");
                }

                var snapshot = authority.State.Snapshot;
                if (!string.Equals(snapshot.Transaction.Id, expectation.TransactionId, StringComparison.Ordinal)
                    || snapshot.Generation != expectation.Generation
                    || snapshot.Revision != expectation.Revision
                    || !string.Equals(snapshot.SnapshotHash, expectation.SnapshotHash, StringComparison.Ordinal)
                    || !string.Equals(snapshot.CommittedActiveVersion, expectation.Version, StringComparison.Ordinal)
                    || !string.Equals(snapshot.CommittedPackageHash, expectation.PackageHash, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(snapshot.CommittedManifestHash, expectation.ManifestHash, StringComparison.OrdinalIgnoreCase)
                    || snapshot.Transaction.ServiceReady != expectation.RequiredServiceReady
                    || !string.Equals(snapshot.Transaction.RoutePublication?.ToString() ?? "None", expectation.RequiredRoutePublication, StringComparison.Ordinal)
                    || !expectation.AllowedTransactionStates.Contains(snapshot.Transaction.State.ToString(), StringComparer.Ordinal)
                    || !expectation.AllowedStartPhases.Contains(snapshot.Transaction.StartPhase?.ToString() ?? string.Empty, StringComparer.Ordinal))
                {
                    return FormalStartResult.Reject("STALE_INSTANCE",
                        "the already-running instance does not belong to this exact transaction/generation/revision/snapshot chain");
                }

                owner._diagnostics.Record("s5", $"formal instance already owns the exact expectation for '{expectation.PluginId}'");
                return FormalStartResult.Ok(existing.Version, existing.AlcId, expectation.Generation, expectation.Revision,
                    expectation.PackageHash, alreadyRunning: true, expectation.TransactionId, existing.Generation);
            }

            var resolved = await owner._provider.ResolveFormalStartAsync(expectation, cancellationToken).ConfigureAwait(false);
            if (!resolved.Accepted || resolved.Material is null)
                return FormalStartResult.Reject(resolved.ReasonCode ?? UpdateReasonCodes.CandidateMaterialFailed, resolved.Detail);

            var load = await owner._runtime
                .LoadAndStartVerifiedAsync(
                    expectation.PluginId,
                    _ => ValueTask.FromResult(resolved),
                    (material, token) => owner._provider.ValidateFormalStartAsync(material, expectation, token),
                    cancellationToken)
                .ConfigureAwait(false);
            if (!load.Started)
                return FormalStartResult.Reject(load.ReasonCode ?? UpdateReasonCodes.FormalStartFailed, load.Detail);

            if (!owner._runtime.TryGetInstanceBinding(expectation.PluginId, out var binding))
                return FormalStartResult.Reject(UpdateReasonCodes.FormalStartFailed, "the started instance has no binding");

            owner._diagnostics.Record("s5", $"formal instance started for '{expectation.PluginId}' ({expectation.Version}, alc {binding.AlcId}, local gen {binding.Generation})");
            return FormalStartResult.Ok(binding.Version, binding.AlcId, expectation.Generation, expectation.Revision, expectation.PackageHash, false, expectation.TransactionId, binding.Generation);
        }

        public async ValueTask<FormalStopResult> StopFormalAsync(
            PluginId pluginId,
            string operationId,
            string reason,
            int? expectedAlcId = null,
            string? expectedVersion = null,
            int? expectedGeneration = null,
            string? expectedPackageHash = null,
            CancellationToken cancellationToken = default)
        {
            if (expectedAlcId is null || expectedVersion is null || expectedGeneration is null || expectedPackageHash is null)
                return FormalStopResult.Reject(UpdateReasonCodes.FormalStartFailed, "MISSING_INSTANCE_IDENTITY: refusing to stop a plugin by id alone");

            if (!owner._runtime.TryGetInstanceBinding(pluginId, out var binding))
                return FormalStopResult.Reject("STALE_INSTANCE", "no current instance binding; nothing of ours is running");

            if (binding.AlcId != expectedAlcId.Value
                || !string.Equals(binding.Version, expectedVersion, StringComparison.Ordinal)
                || binding.Generation != expectedGeneration.Value
                || !string.Equals(binding.PackageHash, expectedPackageHash, StringComparison.OrdinalIgnoreCase))
            {
                return FormalStopResult.Reject("STALE_INSTANCE", "the current instance is not the exact instance owned by this operation");
            }

            if (owner._security.StopCoordinator is null)
                return FormalStopResult.Reject(UpdateReasonCodes.FormalStartFailed, "the stop coordinator is not attached");

            var held = owner.LeaseFor(pluginId, operationId);
            if (held is null)
                return FormalStopResult.Reject("OPERATION_LEASE_NOT_HELD", "no live operation lease handle for this exact stop");

            var stop = await owner._security.StopCoordinator
                .StopExactUnderHeldOperationAsync(pluginId, operationId, held, binding, cancellationToken)
                .ConfigureAwait(false);
            if (!stop.Stopped)
                return FormalStopResult.Reject(stop.ReasonCode ?? "EXACT_STOP_REFUSED", stop.Detail);

            owner._diagnostics.Record("s5", $"exact formal instance stopped for '{pluginId}' alc={binding.AlcId}");
            return FormalStopResult.Ok(stop.Pending);
        }
    }

    private sealed class PublicationPort(HostUpdateHost owner) : IRoutePublicationHost
    {
        public async ValueTask<RoutePrepareResult> PrepareAsync(PublishedServiceView view, CancellationToken cancellationToken = default)
        {
#if S5_TEST_HOOKS
            if (owner.TestFailPrepare
                && string.Equals(Environment.GetEnvironmentVariable("HIS_PORTAL_S5_FAULT_HOOK"), "1", StringComparison.Ordinal))
                return RoutePrepareResult.Reject(UpdateReasonCodes.RoutePrepareFailed, "UP-120 forced P3 route preparation failure");
#endif
            var material = owner._runtime.TryGetSlotMaterial(view.PluginId);
            if (material is null)
                return RoutePrepareResult.Reject(UpdateReasonCodes.RoutePrepareFailed, "no verified material for the started instance");

            var parsed = ManifestJson.Parse(material.ManifestJson);
            if (parsed.Manifest is null)
                return RoutePrepareResult.Reject(UpdateReasonCodes.RoutePrepareFailed, "the manifest no longer parses");

            var evaluation = await owner._policySource.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (!evaluation.Valid || evaluation.Policy is null)
                return RoutePrepareResult.Reject(UpdateReasonCodes.PolicyDenied, evaluation.ReasonCode ?? "the site policy is unavailable");

            foreach (var route in parsed.Manifest.Routes)
            {
                if (evaluation.Policy.FindRouteRequirement(view.PluginId.Value, route.Id) is null)
                    return RoutePrepareResult.Reject(UpdateReasonCodes.RoutePrepareFailed, $"route '{route.Id}' has no site requirement");
            }

            return RoutePrepareResult.Ok(parsed.Manifest.Routes.Count);
        }

        public async ValueTask<PublicationResult> PublishAsync(PublicationRequest request, CancellationToken cancellationToken = default)
        {
            var view = request.View;
            if (!owner._security.Registry.TryGet(view.PluginId, out var record) || record is null)
                return PublicationResult.Reject(UpdateReasonCodes.RoutePublishFailed,
                    "no registered instance; registry=" + string.Join(",", owner._security.Registry.Instances.Select(i => i.PluginId + "@" + i.Version + ":" + i.State)));

            if (!Enum.TryParse<TransactionState>(view.TransactionState, out var transactionState)
                || !Enum.TryParse<StartPhase>(view.StartPhase, out var startPhase)
                || !Enum.TryParse<RoutePublication>(view.RoutePublication, out var routePublication))
            {
                return PublicationResult.Reject(UpdateReasonCodes.RoutePublishFailed, "the published view has an unknown phase");
            }

            if (!view.ServiceReady || routePublication != RoutePublication.Published || startPhase == StartPhase.AwaitingSession)
                return PublicationResult.Reject(UpdateReasonCodes.RoutePublishFailed, "the published view is not service-ready/published/started");

            // P5 uses the complete authoritative snapshot that actually exists, never a synthetic one.
            var read = await owner._security.Authority.ReadAsync(view.PluginId, cancellationToken).ConfigureAwait(false);
            if (!read.Proven || read.State is null)
                return PublicationResult.Reject(UpdateReasonCodes.OwnershipUnproven, read.ReasonCode + ": " + read.Detail);

            var snapshot = read.State.Snapshot;
            if (snapshot.Generation != view.Generation
                || snapshot.Revision != view.Revision
                || !string.Equals(snapshot.SnapshotHash, view.SnapshotHash, StringComparison.Ordinal)
                || !string.Equals(snapshot.Transaction.Id, view.TransactionId, StringComparison.Ordinal)
                || !string.Equals(snapshot.CommittedActiveVersion, view.Version, StringComparison.Ordinal)
                || !string.Equals(snapshot.CommittedPackageHash, view.PackageHash, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(snapshot.CommittedManifestHash, view.ManifestHash, StringComparison.OrdinalIgnoreCase)
                || !snapshot.Transaction.ServiceReady
                || snapshot.Transaction.RoutePublication != RoutePublication.Published
                || snapshot.Transaction.StartPhase != startPhase)
            {
                return PublicationResult.Reject(UpdateReasonCodes.RoutePublishFailed, "the authoritative snapshot no longer matches the P5 view");
            }

            if (!owner._runtime.TryGetInstanceBinding(view.PluginId, out var binding))
                return PublicationResult.Reject(UpdateReasonCodes.RoutePublishFailed, "no instance binding for P5");
            if (record.Binding.AlcId != binding.AlcId
                || record.Binding.Generation != binding.Generation
                || !string.Equals(record.Version, view.Version, StringComparison.Ordinal)
                || record.CommitGeneration != view.Generation
                || !string.Equals(record.PackageHash, view.PackageHash, StringComparison.OrdinalIgnoreCase))
            {
                return PublicationResult.Reject(UpdateReasonCodes.RoutePublishFailed, "the instance does not match the published view");
            }

            var material = owner._runtime.TryGetSlotMaterial(view.PluginId);
            if (material is null)
                return PublicationResult.Reject(UpdateReasonCodes.RoutePublishFailed, "no material for the instance");
            var updatedMaterial = material.WithAuthoritativeService(
                view.Generation,
                view.Revision,
                view.SnapshotHash,
                view.TransactionId,
                view.ServiceReady,
                view.RoutePublication);

            var session = owner._security.Sessions.CaptureBinding();
            var authorizationVersion = owner._security.Sessions.Current.AuthorizationVersion;
            var policyRevision = owner._security.Security.PolicyRevision;
            if (view.SessionEpoch != 0 && view.SessionEpoch != owner._security.Sessions.Epoch)
                return PublicationResult.Reject(UpdateReasonCodes.RoutePublishFailed, "the P5 session epoch no longer matches");
            if (view.AuthorizationVersion != 0 && view.AuthorizationVersion != authorizationVersion)
                return PublicationResult.Reject(UpdateReasonCodes.RoutePublishFailed, "the P5 authorization version no longer matches");
            if (view.PolicyRevision != 0 && view.PolicyRevision != policyRevision)
                return PublicationResult.Reject(UpdateReasonCodes.RoutePublishFailed, "the P5 policy revision no longer matches");

            string? closeOwner = null;
            lock (owner._sync)
            {
                if (owner._closeOwners.TryGetValue(view.PluginId.Value, out var stored)
                    && string.Equals(stored.OperationId, request.OperationId, StringComparison.Ordinal))
                {
                    closeOwner = stored.CloseOwner;
                }
            }

            var readyPrebuild = owner._security.Registry.PrepareReady(view.PluginId, binding, snapshot, out var preparedRecord);
            if (!readyPrebuild.Ready || preparedRecord is null)
                return PublicationResult.Reject(UpdateReasonCodes.RoutePublishFailed, readyPrebuild.Detail);

            if (!owner._runtime.UpdatePublishedMaterial(view.PluginId, updatedMaterial))
                return PublicationResult.Reject(UpdateReasonCodes.RoutePublishFailed, "the runtime material could not be prepared before P5");

            var result = owner._security.Boundary.PublishInMemory(
                read.State,
                binding,
                session,
                authorizationVersion,
                policyRevision,
                () => owner._security.Registry.PublishPrepared(preparedRecord, updatedMaterial).Ready);

            if (!result.Published)
                return PublicationResult.Reject(UpdateReasonCodes.RoutePublishFailed, result.Detail);

            if (closeOwner is not null)
                owner._security.Leases.OpenGate(view.PluginId.Value, closeOwner);
            lock (owner._sync)
            {
                if (owner._closeOwners.TryGetValue(view.PluginId.Value, out var stored)
                    && string.Equals(stored.OperationId, request.OperationId, StringComparison.Ordinal))
                {
                    owner._closeOwners.Remove(view.PluginId.Value);
                }
            }

            if (!result.Published)
                return PublicationResult.Reject(UpdateReasonCodes.RoutePublishFailed, result.Detail);

            owner._diagnostics.Record("s5", $"route gate opened for '{view.PluginId}' at generation {view.Generation} (P5 boundary)");
            return PublicationResult.Ok;
        }
    }

    private sealed class PolicyPort(HostUpdateHost owner) : IUpdatePolicyGate
    {
        public async ValueTask<PolicyCheckResult> CheckInstallationAsync(PluginId pluginId, string version, string signerKeyId, CancellationToken cancellationToken = default)
        {
            var evaluation = await owner._policySource.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (!evaluation.Valid || evaluation.Policy is null)
                return PolicyCheckResult.Deny(evaluation.ReasonCode ?? S4ReasonCodes.PolicyInvalid, "the site policy is missing, invalid or unverified");

            var rule = evaluation.Policy.FindInstallationRule(pluginId.Value);
            if (rule is null)
                return PolicyCheckResult.Deny(S4ReasonCodes.InstallationNotApproved, "no installation rule for the plugin");
            if (!VersionRange.TrySatisfies(rule.VersionRange, version, out var satisfies) || !satisfies)
                return PolicyCheckResult.Deny(S4ReasonCodes.VersionNotApproved, $"version '{version}' is outside '{rule.VersionRange}'");

            try
            {
                var snapshot = new StateStore(owner._security.StoreRoot).ReadActiveSnapshot(pluginId);
                if (snapshot?.CommittedActiveVersion is { } current
                    && PortalVersion.TryParse(current, out var currentVersion)
                    && PortalVersion.TryParse(version, out var candidateVersion)
                    && candidateVersion.CompareTo(currentVersion) < 0
                    && !evaluation.Policy.AllowDowngrade)
                {
                    return PolicyCheckResult.Deny(S4ReasonCodes.DowngradeNotApproved, $"downgrade from '{current}' to '{version}' is not allowed");
                }
            }
            catch (StateException)
            {
                // A not-yet-initialized plugin has no current version; the installation rule above
                // still applies and the updater bootstraps under the exclusive writer.
            }

            return PolicyCheckResult.Ok;
        }

        public async ValueTask<PolicyCheckResult> CheckServiceAsync(PluginId pluginId, string version, CancellationToken cancellationToken = default)
        {
            var evaluation = await owner._policySource.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (!evaluation.Valid || evaluation.Policy is null)
                return PolicyCheckResult.Deny(evaluation.ReasonCode ?? S4ReasonCodes.PolicyInvalid, "the site policy is unavailable");
            var rule = evaluation.Policy.FindInstallationRule(pluginId.Value);
            if (rule is null || !VersionRange.TrySatisfies(rule.VersionRange, version, out var satisfies) || !satisfies)
                return PolicyCheckResult.Deny(S4ReasonCodes.VersionNotApproved, "the current version is no longer approved");
            return PolicyCheckResult.Ok;
        }
    }

    private sealed class SessionPort(RuntimeSessionManager sessions, PluginSecurityService security) : IUpdateSessionState
    {
        public bool IsInteractive => sessions.Current.IsInteractive;

        public long Epoch => sessions.Epoch;

        public long AuthorizationVersion => sessions.Current.AuthorizationVersion;

        public long PolicyRevision => security.PolicyRevision;

        public SessionAvailability Current()
        {
            var snapshot = sessions.Current;
            return snapshot.IsInteractive
                ? SessionAvailability.Available(snapshot.Epoch)
                : SessionAvailability.Unavailable(snapshot.State.ToString());
        }
    }
}
