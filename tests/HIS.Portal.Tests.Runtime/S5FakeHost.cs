using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Packaging.Updates;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Tests.Runtime;

public enum S5StopBehavior
{
    Acquire,
    Busy,
    Refused,
    Pending,
}

public enum S5TrialBehavior
{
    Healthy,
    Unhealthy,
    StartFail,
    ReleasePending,
}

/// <summary>
/// Controlled host for the S5 orchestration tests. It is deliberately not the real runtime: the real
/// Host/Runtime path is exercised separately by <c>S5_R3_HostIntegrationTests</c>. This fake lets the
/// state/T10/T12/recovery tests force stop, health, start and publication failures deterministically.
/// </summary>
public sealed class S5FakeHost : IPluginUpdateHost
{
    private readonly object _sync = new();
    private readonly List<string> _started = [];
    private readonly List<string> _published = [];
    private int _trialSeq;

    public S5FakeHost(string storeRoot)
    {
        StoreRoot = storeRoot;
        Ownership = new NoopOwnership();
        StopGate = new FakeStopGate(this);
        Trials = new FakeTrials(this);
        Formal = new FakeFormal(this);
        Publication = new FakePublication(this);
        Policy = new FakePolicy(this);
        Sessions = new FakeSessions(this);
    }

    public string StoreRoot { get; }

    public IStoreOwnershipPort Ownership { get; }

    public IPluginStopGate StopGate { get; }

    public IPluginTrialHost Trials { get; }

    public IFormalPluginStartHost Formal { get; }

    public IRoutePublicationHost Publication { get; }

    public IUpdatePolicyGate Policy { get; }

    public IUpdateSessionState Sessions { get; }

    public ValueTask OnAwaitingSessionPersistedAsync(PluginId pluginId, string transactionId, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;

    public S5StopBehavior StopBehavior { get; set; } = S5StopBehavior.Acquire;

    public S5TrialBehavior TrialBehavior { get; set; } = S5TrialBehavior.Healthy;

    public Func<PluginId, string, FormalStartResult?>? FormalOverride { get; set; }

    public bool PolicyAllowed { get; set; } = true;

    public bool Interactive { get; set; } = true;

    public Action? DuringStop { get; set; }

    public bool PublishFails { get; set; }

    public int StopCalls { get; private set; }

    public int AbortCalls { get; private set; }

    public int TrialStartCalls { get; private set; }

    public int TrialReleaseCalls { get; private set; }

    public IReadOnlyList<string> StartedVersions
    {
        get
        {
            lock (_sync)
                return _started.ToArray();
        }
    }

    public IReadOnlyList<string> PublishedVersions
    {
        get
        {
            lock (_sync)
                return _published.ToArray();
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _started.Clear();
            _published.Clear();
        }

        StopCalls = 0;
        AbortCalls = 0;
        TrialStartCalls = 0;
        TrialReleaseCalls = 0;
    }

    private sealed class NoopOwnership : IStoreOwnershipPort
    {
        public ValueTask<StoreOwnershipResult> ReleaseForWriteAsync(string reason, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(StoreOwnershipResult.Success);

        public ValueTask<StoreOwnershipResult> ReacquireAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(StoreOwnershipResult.Success);
    }

    private sealed class FakeStopGate(S5FakeHost host) : IPluginStopGate
    {
        public ValueTask<OperationLeaseView> BeginOperationAsync(PluginId pluginId, string operationId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(OperationLeaseView.Ok);

        public ValueTask EndOperationAsync(PluginId pluginId, string operationId, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public async ValueTask<StopGateView> CloseAndStopAsync(PluginId pluginId, string operationId, CancellationToken cancellationToken = default)
        {
            host.StopCalls++;
            switch (host.StopBehavior)
            {
                case S5StopBehavior.Busy:
                    return StopGateView.BusyResult("fake stop gate is busy");
                case S5StopBehavior.Refused:
                    return StopGateView.RefusedResult(UpdateReasonCodes.StopGateRefused, "fake stop gate refused");
                case S5StopBehavior.Pending:
                    return StopGateView.PendingResult("fake unload is pending");
            }

            host.DuringStop?.Invoke();
            await Task.CompletedTask.ConfigureAwait(false);
            return StopGateView.Ok;
        }

        public ValueTask AbortAsync(PluginId pluginId, string operationId, string reason, CancellationToken cancellationToken = default)
        {
            host.AbortCalls++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeTrials(S5FakeHost host) : IPluginTrialHost
    {
        public ValueTask<TrialStartResult> StartTrialAsync(TrialStartRequest request, CancellationToken cancellationToken = default)
        {
            host.TrialStartCalls++;
            return host.TrialBehavior switch
            {
                S5TrialBehavior.StartFail => ValueTask.FromResult(TrialStartResult.Reject(UpdateReasonCodes.TrialStartFailed, "fake trial start failure")),
                S5TrialBehavior.Unhealthy => ValueTask.FromResult(TrialStartResult.Reject(UpdateReasonCodes.TrialUnhealthy, "fake trial health failure")),
                _ => ValueTask.FromResult(TrialStartResult.Ok("trial-" + Interlocked.Increment(ref host._trialSeq), host._trialSeq)),
            };
        }

        public ValueTask<PluginHealthResult> CheckHealthAsync(string trialId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(host.TrialBehavior == S5TrialBehavior.Unhealthy
                ? PluginHealthResult.Unhealthy("FAKE_UNHEALTHY", "fake unhealthy")
                : PluginHealthResult.Ok);

        public ValueTask<TrialReleaseResult> ReleaseTrialAsync(string trialId, CancellationToken cancellationToken = default)
        {
            host.TrialReleaseCalls++;
            return ValueTask.FromResult(TrialReleaseResult.Ok(host.TrialBehavior == S5TrialBehavior.ReleasePending));
        }
    }

    private sealed class FakeFormal(S5FakeHost host) : IFormalPluginStartHost
    {
        public ValueTask<FormalStartResult> StartFormalAsync(FormalStartRequest request, CancellationToken cancellationToken = default)
        {
            var expectation = request.Expectation;
            var overridden = host.FormalOverride?.Invoke(expectation.PluginId, expectation.Version);
            if (overridden is not null)
                return ValueTask.FromResult(overridden);

            lock (host._sync)
                host._started.Add(expectation.Version);
            return ValueTask.FromResult(FormalStartResult.Ok(
                expectation.Version,
                Random.Shared.Next(1, 10_000),
                expectation.Generation,
                expectation.Revision,
                expectation.PackageHash,
                transactionId: expectation.TransactionId,
                localGeneration: expectation.Generation));
        }

        public ValueTask<FormalStopResult> StopFormalAsync(PluginId pluginId, string operationId, string reason, int? expectedAlcId = null, string? expectedVersion = null, int? expectedGeneration = null, string? expectedPackageHash = null, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(FormalStopResult.Ok(pending: false));
    }

    private sealed class FakePublication(S5FakeHost host) : IRoutePublicationHost
    {
        public ValueTask<RoutePrepareResult> PrepareAsync(PublishedServiceView view, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(host.PublishFails
                ? RoutePrepareResult.Reject(UpdateReasonCodes.RoutePrepareFailed, "fake prepare failure")
                : RoutePrepareResult.Ok(1));

        public ValueTask<PublicationResult> PublishAsync(PublicationRequest request, CancellationToken cancellationToken = default)
        {
            if (host.PublishFails)
                return ValueTask.FromResult(PublicationResult.Reject(UpdateReasonCodes.RoutePublishFailed, "fake publish failure"));
            lock (host._sync)
                host._published.Add(request.View.Version);
            return ValueTask.FromResult(PublicationResult.Ok);
        }
    }

    private sealed class FakePolicy(S5FakeHost host) : IUpdatePolicyGate
    {
        public ValueTask<PolicyCheckResult> CheckInstallationAsync(PluginId pluginId, string version, string signerKeyId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(host.PolicyAllowed
                ? PolicyCheckResult.Ok
                : PolicyCheckResult.Deny(UpdateReasonCodes.PolicyDenied, "fake policy denial"));

        public ValueTask<PolicyCheckResult> CheckServiceAsync(PluginId pluginId, string version, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(host.PolicyAllowed
                ? PolicyCheckResult.Ok
                : PolicyCheckResult.Deny(UpdateReasonCodes.PolicyDenied, "fake policy denial"));
    }

    private sealed class FakeSessions(S5FakeHost host) : IUpdateSessionState
    {
        public bool IsInteractive => host.Interactive;

        public long Epoch => 1;

        public long AuthorizationVersion => 1;

        public long PolicyRevision => 1;

        public SessionAvailability Current() => host.Interactive
            ? SessionAvailability.Available(1)
            : SessionAvailability.Unavailable("no session");
    }
}
