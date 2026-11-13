using HIS.Portal.Host.Bootstrap;
using HIS.Portal.Host.Diagnostics;
using HIS.Portal.Host.Navigation;
using HIS.Portal.Host.Security;
using HIS.Portal.Host.Updates;
using HIS.Portal.Packaging;
using HIS.Portal.Packaging.Trust;
using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.Runtime.Loading;
using HIS.Portal.Runtime.Routing;
using HIS.Portal.Runtime.Security;
using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Capabilities;
using HIS.Portal.SDK.Packaging.Updates;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;
using HIS.Portal.Updater.Loading;
using HIS.Portal.Updater.Updates;
using Xunit;

namespace HIS.Portal.Tests.Runtime;

/// <summary>
/// Real Host/Runtime integration for P2-073: the same composition types used by the shipped host
/// (store ownership handoff, S4 gate/boundary/leases/stop coordinator, real ALC load, real trust
/// verification, real instance registry). No fake load material provider or mock route gate is used.
/// </summary>
public sealed class S5_R3_HostIntegrationTests
{
    [Fact]
    public async Task Real_host_first_install_handoff_publishes_and_gate_allows()
    {
        var lab = await S3Lab.GetAsync();
        var root = lab.NewCase("s5-host-first");
        var storeRoot = Path.Combine(root, "store");
        Directory.CreateDirectory(storeRoot);
        await using var harness = CreateHost(lab, storeRoot, out var updater, out var security, out var runtime);
        security.Sessions.Begin(S4Harness.NeutralPrincipal());
        var package = S5TestSupport.WritePackage(lab.V1Package, root, "v1");

        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V1Version,
            LocalPackagePath = package,
            RequiresSession = true,
        });

        Assert.True(outcome.Succeeded, outcome.ReasonCode + ": " + outcome.Detail);
        Assert.True(security.Authority.Proven, security.Authority.OwnershipError);
        var snapshot = S5TestSupport.Read(new StateStore(storeRoot), S3Lab.PluginId);
        Assert.Equal(1, snapshot.Generation);
        Assert.Equal(RoutePublication.Published, snapshot.Transaction.RoutePublication);
        Assert.True(snapshot.Transaction.ServiceReady);
        Assert.True(security.Registry.TryGet(new PluginId(S3Lab.PluginId), out var record));
        Assert.Equal(RegisteredInstanceState.Ready, record!.State);
        Assert.Equal(S3Lab.V1Version, record.Version);

        var decision = await security.Gate.CheckAsync(
            new RouteGateRequest(PageKey.Create(S3Lab.PluginId, "main", "default")),
            "s5-integration");
        Assert.True(decision.Allowed, decision.ReasonCode + ": " + decision.Detail);

        var audit = Assert.IsType<InMemoryAuditSink>(security.Audit);
        Assert.Contains(audit.Records, record => record.ReasonCode == "TRIAL_ISOLATED_NO_FORMAL_PERMISSIONS");
        Assert.Contains(audit.Records, record => record.ReasonCode == "TRIAL_HEALTHY");

        var hold = await runtime.AcquirePageHoldAsync(new PluginId(S3Lab.PluginId));
        await hold.DisposeAsync();
    }

    [Fact]
    public async Task Real_host_stops_old_instance_and_updates_v1_to_v2()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-host-update", lab.V1Package);
        await using var harness = CreateHost(lab, committed.StoreRoot, out var updater, out var security, out var runtime);
        security.Sessions.Begin(S4Harness.NeutralPrincipal());

        var loaded = await runtime.LoadAndStartAsync(new PluginId(S3Lab.PluginId));
        Assert.True(loaded.Started, loaded.ReasonCode + ": " + loaded.Detail);
        Assert.True(runtime.TryGetInstanceBinding(new PluginId(S3Lab.PluginId), out var binding));
        var authority = await security.Authority.ReadAsync(new PluginId(S3Lab.PluginId));
        Assert.True(authority.Proven);
        var ready = security.Registry.MarkReady(new PluginId(S3Lab.PluginId), binding, authority.State!.Snapshot);
        Assert.True(ready.Ready, ready.ReasonCode + ": " + ready.Detail);

        var package = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");
        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V2Version,
            LocalPackagePath = package,
            RequiresSession = true,
        });

        Assert.True(outcome.Succeeded, outcome.ReasonCode + ": " + outcome.Detail);
        var snapshot = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
        Assert.Equal(2, snapshot.Generation);
        Assert.Equal(S3Lab.V2Version, snapshot.CommittedActiveVersion);
        Assert.Equal(S3Lab.V1Version, snapshot.PreviousGoodVersion);
        Assert.Equal(RegisteredInstanceState.Ready, security.Registry.Instances.Single(record => record.PluginId.Value == S3Lab.PluginId).State);
        Assert.Equal(S3Lab.V2Version, security.Registry.Instances.Single(record => record.PluginId.Value == S3Lab.PluginId).Version);

        var decision = await security.Gate.CheckAsync(
            new RouteGateRequest(PageKey.Create(S3Lab.PluginId, "main", "default")),
            "s5-integration-update");
        Assert.True(decision.Allowed, decision.ReasonCode + ": " + decision.Detail);
    }

    [Fact]
    public async Task Busy_shared_operation_lease_blocks_update_without_touching_state()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-host-lease-busy", lab.V1Package);
        await using var harness = CreateHost(lab, committed.StoreRoot, out var updater, out var security, out _);
        security.Sessions.Begin(S4Harness.NeutralPrincipal());
        await using var blocker = await security.Leases.AcquireOperationAsync(S3Lab.PluginId, "blocker-operation");

        var package = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");
        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V2Version,
            LocalPackagePath = package,
            RequiresSession = true,
        });

        Assert.False(outcome.Succeeded);
        Assert.Equal(UpdateReasonCodes.StopGateBusy, outcome.ReasonCode);
        var snapshot = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
        Assert.Equal(1, snapshot.Generation);
        Assert.Equal(S3Lab.V1Version, snapshot.CommittedActiveVersion);
    }

    [Fact]
    public async Task Other_plugin_operation_lease_does_not_block_this_update()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-host-lease-other", lab.V1Package);
        await using var harness = CreateHost(lab, committed.StoreRoot, out var updater, out var security, out var runtime);
        security.Sessions.Begin(S4Harness.NeutralPrincipal());
        var loaded = await runtime.LoadAndStartAsync(new PluginId(S3Lab.PluginId));
        Assert.True(loaded.Started);
        Assert.True(runtime.TryGetInstanceBinding(new PluginId(S3Lab.PluginId), out var binding));
        var authority = await security.Authority.ReadAsync(new PluginId(S3Lab.PluginId));
        Assert.True(security.Registry.MarkReady(new PluginId(S3Lab.PluginId), binding, authority.State!.Snapshot).Ready);

        await using var other = await security.Leases.AcquireOperationAsync("other.plugin", "other-operation");
        var package = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");
        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V2Version,
            LocalPackagePath = package,
            RequiresSession = true,
        });

        Assert.True(outcome.Succeeded, outcome.ReasonCode + ": " + outcome.Detail);
        Assert.Equal(S3Lab.V2Version, S5TestSupport.Read(committed.Store!, S3Lab.PluginId).CommittedActiveVersion);
    }

    [Fact]
    public async Task Required_trial_audit_failure_blocks_T10_and_recovers_old_version()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-host-audit-fail", lab.V1Package);
        await using var harness = CreateHost(lab, committed.StoreRoot, out var updater, out var security, out var runtime, new FailingAuditSink());
        security.Sessions.Begin(S4Harness.NeutralPrincipal());
        var loaded = await runtime.LoadAndStartAsync(new PluginId(S3Lab.PluginId));
        Assert.True(loaded.Started);
        Assert.True(runtime.TryGetInstanceBinding(new PluginId(S3Lab.PluginId), out var binding));
        var authority = await security.Authority.ReadAsync(new PluginId(S3Lab.PluginId));
        Assert.True(security.Registry.MarkReady(new PluginId(S3Lab.PluginId), binding, authority.State!.Snapshot).Ready);

        var package = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");
        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V2Version,
            LocalPackagePath = package,
            RequiresSession = true,
        });

        Assert.False(outcome.Succeeded);
        Assert.Equal(UpdateReasonCodes.AuditRequired, outcome.ReasonCode);
        var snapshot = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
        Assert.Equal(S3Lab.V1Version, snapshot.CommittedActiveVersion);
        Assert.Equal(1, snapshot.Generation);
        Assert.NotEqual(TransactionState.RunningTrial, snapshot.Transaction.State);
    }

    [Fact]
    public async Task Unexpected_precheck_exception_still_reacquires_and_releases_handoff()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-host-precheck-throw", lab.V1Package);
        await using var harness = CreateHost(lab, committed.StoreRoot, out var updater, out var security, out var runtime);
        security.Sessions.Begin(S4Harness.NeutralPrincipal());
        var pluginId = new PluginId(S3Lab.PluginId);
        var loaded = await runtime.LoadAndStartAsync(pluginId);
        Assert.True(loaded.Started);
        Assert.True(runtime.TryGetInstanceBinding(pluginId, out var binding));
        var authority = await security.Authority.ReadAsync(pluginId);
        Assert.True(security.Registry.MarkReady(pluginId, binding, authority.State!.Snapshot).Ready);
        updater.TestT10Precheck = (_, _) => throw new InvalidOperationException("precheck boom");

        var package = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");
        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = pluginId,
            Version = S3Lab.V2Version,
            LocalPackagePath = package,
            RequiresSession = true,
        });

        Assert.False(outcome.Succeeded);
        var next = await harness.UpdateHost.StopGate.BeginOperationAsync(pluginId, "after-precheck-throw");
        Assert.True(next.Acquired, next.ReasonCode + ": " + next.Detail);
        await harness.UpdateHost.StopGate.EndOperationAsync(pluginId, "after-precheck-throw");
        var other = await harness.UpdateHost.StopGate.BeginOperationAsync(new PluginId("other.plugin"), "after-precheck-other");
        Assert.True(other.Acquired, other.ReasonCode + ": " + other.Detail);
        await harness.UpdateHost.StopGate.EndOperationAsync(new PluginId("other.plugin"), "after-precheck-other");
    }

    [Fact]
    public async Task Historical_published_starting_token_denies_page_and_capability_before_P5()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-host-pre-p5", lab.V1Package);
        await using var harness = CreateHost(lab, committed.StoreRoot, out _, out var security, out var runtime);
        security.Sessions.Begin(S4Harness.NeutralPrincipal());
        var pluginId = new PluginId(S3Lab.PluginId);

        var loaded = await runtime.LoadAndStartAsync(pluginId);
        Assert.True(loaded.Started, loaded.ReasonCode + ": " + loaded.Detail);

        var pageError = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await runtime.AcquirePageHoldAsync(pluginId));
        Assert.Contains("P5 published token", pageError.Message);

        var capability = runtime.TryGetCapabilityPort(pluginId);
        Assert.NotNull(capability);
        var decision = await capability!.InvokeAsync(new AuthorizationRequest("sample.neutral.open", "sample.neutral/main"));
        Assert.False(decision.Allowed);
        Assert.Equal("CAPABILITY_NOT_PUBLISHED", decision.ReasonCode);

        var gate = await security.Gate.CheckAsync(
            new RouteGateRequest(PageKey.Create(S3Lab.PluginId, "main", "default")),
            "pre-p5");
        Assert.False(gate.Allowed);
        Assert.Equal(RouteEligibility.InstanceStarting, gate.Eligibility);
    }

    [Fact]
    public async Task Duplicate_operation_id_cannot_borrow_the_first_live_handle()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-host-duplicate-op", lab.V1Package);
        await using var harness = CreateHost(lab, committed.StoreRoot, out _, out _, out _);
        var pluginId = new PluginId(S3Lab.PluginId);

        var first = await harness.UpdateHost.StopGate.BeginOperationAsync(pluginId, "same-transaction");
        Assert.True(first.Acquired, first.ReasonCode + ": " + first.Detail);
        var second = await harness.UpdateHost.StopGate.BeginOperationAsync(pluginId, "same-transaction");
        Assert.False(second.Acquired);
        Assert.Equal("DUPLICATE_OPERATION", second.ReasonCode);

        await harness.UpdateHost.StopGate.EndOperationAsync(pluginId, "same-transaction");
        var third = await harness.UpdateHost.StopGate.BeginOperationAsync(pluginId, "same-transaction");
        Assert.True(third.Acquired, third.ReasonCode + ": " + third.Detail);
        await harness.UpdateHost.StopGate.EndOperationAsync(pluginId, "same-transaction");
    }

    [Fact]
    public async Task Health_audit_failure_after_trial_start_blocks_T10()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-host-health-audit", lab.V1Package);
        await using var harness = CreateHost(lab, committed.StoreRoot, out var updater, out var security, out var runtime, new SecondCallFailsAuditSink());
        security.Sessions.Begin(S4Harness.NeutralPrincipal());
        var loaded = await runtime.LoadAndStartAsync(new PluginId(S3Lab.PluginId));
        Assert.True(loaded.Started);
        Assert.True(runtime.TryGetInstanceBinding(new PluginId(S3Lab.PluginId), out var binding));
        var authority = await security.Authority.ReadAsync(new PluginId(S3Lab.PluginId));
        Assert.True(security.Registry.MarkReady(new PluginId(S3Lab.PluginId), binding, authority.State!.Snapshot).Ready);

        var package = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");
        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V2Version,
            LocalPackagePath = package,
            RequiresSession = true,
        });

        Assert.False(outcome.Succeeded);
        Assert.Equal(UpdateReasonCodes.AuditRequired, outcome.ReasonCode);
        var snapshot = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
        Assert.NotEqual(S3Lab.V2Version, snapshot.CommittedActiveVersion);
        Assert.NotEqual(TransactionState.RunningTrial, snapshot.Transaction.State);
        Assert.DoesNotContain(S3Lab.V2Version, security.Registry.Instances.Select(record => record.Version));
    }

    [Fact]
    public async Task Audit_sink_that_never_completes_times_out_and_releases_operation_lease()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-host-audit-hang", lab.V1Package);
        await using var harness = CreateHost(lab, committed.StoreRoot, out var updater, out var security, out var runtime, new HangingAuditSink());
        security.Sessions.Begin(S4Harness.NeutralPrincipal());
        var pluginId = new PluginId(S3Lab.PluginId);
        var loaded = await runtime.LoadAndStartAsync(pluginId);
        Assert.True(loaded.Started);
        Assert.True(runtime.TryGetInstanceBinding(pluginId, out var binding));
        var authority = await security.Authority.ReadAsync(pluginId);
        Assert.True(security.Registry.MarkReady(pluginId, binding, authority.State!.Snapshot).Ready);

        var package = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = pluginId,
            Version = S3Lab.V2Version,
            LocalPackagePath = package,
            RequiresSession = true,
        });
        clock.Stop();

        Assert.False(outcome.Succeeded);
        Assert.Equal(UpdateReasonCodes.AuditRequired, outcome.ReasonCode);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"audit wait was not bounded: {clock.Elapsed}");
        var subsequent = await harness.UpdateHost.StopGate.BeginOperationAsync(pluginId, "after-audit-timeout");
        Assert.True(subsequent.Acquired, subsequent.ReasonCode + ": " + subsequent.Detail);
        await harness.UpdateHost.StopGate.EndOperationAsync(pluginId, "after-audit-timeout");
    }

    private sealed class HangingAuditSink : IAuditSink
    {
        public ValueTask<AuditWriteResult> AppendAsync(AuditRecord record, CancellationToken cancellationToken = default) =>
            new(new TaskCompletionSource<AuditWriteResult>().Task);
    }

    private sealed class SecondCallFailsAuditSink : IAuditSink
    {
        private int _calls;

        public ValueTask<AuditWriteResult> AppendAsync(AuditRecord record, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Interlocked.Increment(ref _calls) == 1
                ? AuditWriteResult.Ok
                : AuditWriteResult.Failed("health audit sink unavailable"));
    }

    private sealed class FailingAuditSink : IAuditSink
    {
        public ValueTask<AuditWriteResult> AppendAsync(AuditRecord record, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(AuditWriteResult.Failed("mandatory audit sink unavailable"));
    }

    [Fact]
    public async Task Shared_ownership_blocks_writer_and_release_allows_CAS_then_reacquire_invalidates_candidate()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-host-ownership", lab.V1Package);
        await using var harness = CreateHost(lab, committed.StoreRoot, out _, out var security, out _);
        security.Sessions.Begin(S4Harness.NeutralPrincipal());

        var candidate = await security.Authority.ReadAsync(new PluginId(S3Lab.PluginId));
        Assert.True(candidate.Proven);
        Assert.True(security.Authority.IsCandidateCurrent(candidate.State!));

        var current = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
        var revisionOnly = current with
        {
            Revision = current.Revision + 1,
            Transaction = current.Transaction with { Reason = "ownership-test" },
            UpdatedAt = DateTime.UtcNow,
        };
        var blocked = Assert.ThrowsAny<StateException>(() => committed.Store!.Commit(S5TestSupport.Cas(current, revisionOnly)));
        Assert.Contains("coordination", blocked.Message, StringComparison.OrdinalIgnoreCase);

        var released = security.ReleaseStoreOwnership();
        Assert.True(released.Ok, released.Detail);
        Assert.False(security.Authority.Proven);
        Assert.False(security.Authority.IsCandidateCurrent(candidate.State!));
        _ = committed.Store!.Commit(S5TestSupport.Cas(current, revisionOnly));

        var reacquired = security.ReacquireStoreOwnership();
        Assert.True(reacquired.Ok, reacquired.Detail);
        Assert.True(security.Authority.Proven, security.Authority.OwnershipError);
        Assert.False(security.Authority.IsCandidateCurrent(candidate.State!));
        var fresh = await security.Authority.ReadAsync(new PluginId(S3Lab.PluginId));
        Assert.True(fresh.Proven);
    }

    [Fact]
    public async Task S01_authority_release_denies_page_capability_and_route_until_exact_reacquire()
    {
        var lab = await S3Lab.GetAsync();
        var capabilityPackage = await lab.BuildPackageForPluginAsync(S3Lab.PluginId, S3Lab.V1Version, ["notifications.publish"]);
        var committed = await lab.SeedAsync("s5-s01-authority", capabilityPackage);
        await using var harness = CreateHost(lab, committed.StoreRoot, out _, out var security, out var runtime);
        security.Sessions.Begin(S4Harness.NeutralPrincipal());
        var pluginId = new PluginId(S3Lab.PluginId);
        var loaded = await runtime.LoadAndStartAsync(pluginId);
        Assert.True(loaded.Started);
        Assert.True(runtime.TryGetInstanceBinding(pluginId, out var binding));
        var authority = await security.Authority.ReadAsync(pluginId);
        Assert.True(security.Registry.MarkReady(pluginId, binding, authority.State!.Snapshot).Ready);

        var baseline = await runtime.AcquirePageHoldAsync(pluginId);
        await baseline.DisposeAsync();
        var capability = runtime.TryGetCapabilityPort(pluginId);
        Assert.NotNull(capability);
        var baselineCapability = await capability!.InvokeAsync(new AuthorizationRequest("notifications.publish", "resource:neutral"));
        Assert.True(baselineCapability.Allowed, baselineCapability.ReasonCode);

        var released = security.ReleaseStoreOwnership();
        Assert.True(released.Ok, released.Detail);
        var deniedPage = await Assert.ThrowsAsync<InvalidOperationException>(async () => await runtime.AcquirePageHoldAsync(pluginId));
        Assert.Contains("P5 publication/authority witness", deniedPage.Message);
        var deniedCapability = await capability!.InvokeAsync(new AuthorizationRequest("sample.neutral.open", "sample.neutral/main"));
        Assert.False(deniedCapability.Allowed);
        Assert.Equal("AUTHORITY_UNPROVEN", deniedCapability.ReasonCode);
        var deniedGate = await security.Gate.CheckAsync(new RouteGateRequest(PageKey.Create(S3Lab.PluginId, "main", "default")), "s01-release");
        Assert.False(deniedGate.Allowed);

        var reacquired = security.ReacquireStoreOwnership();
        Assert.True(reacquired.Ok, reacquired.Detail);
        var allowed = await runtime.AcquirePageHoldAsync(pluginId);
        await allowed.DisposeAsync();

        Assert.True(security.ReleaseStoreOwnership().Ok);
        var current = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
        var changed = current with
        {
            Revision = current.Revision + 1,
            Transaction = current.Transaction with { Reason = "s01-other-process" },
            UpdatedAt = DateTime.UtcNow,
        };
        _ = committed.Store!.Commit(S5TestSupport.Cas(current, changed));
        Assert.True(security.ReacquireStoreOwnership().Ok);
        var changedPage = await Assert.ThrowsAsync<InvalidOperationException>(async () => await runtime.AcquirePageHoldAsync(pluginId));
        Assert.True(
            changedPage.Message.Contains("PUBLICATION_IDENTITY_MISMATCH", StringComparison.Ordinal)
            || changedPage.Message.Contains("no longer authoritative", StringComparison.Ordinal),
            changedPage.Message);
        var changedCapability = await capability.InvokeAsync(new AuthorizationRequest("sample.neutral.open", "sample.neutral/main"));
        Assert.False(changedCapability.Allowed);
        Assert.Equal("PUBLICATION_IDENTITY_MISMATCH", changedCapability.ReasonCode);
    }

    [Fact]
    public async Task S01_page_hold_from_old_session_epoch_cannot_revalidate()
    {
        var lab = await S3Lab.GetAsync();
        var capabilityPackage = await lab.BuildPackageForPluginAsync(S3Lab.PluginId, S3Lab.V1Version, ["notifications.publish"]);
        var committed = await lab.SeedAsync("s5-s01-hold-epoch", capabilityPackage);
        await using var harness = CreateHost(lab, committed.StoreRoot, out _, out var security, out var runtime);
        security.Sessions.Begin(S4Harness.NeutralPrincipal());
        var pluginId = new PluginId(S3Lab.PluginId);
        Assert.True((await runtime.LoadAndStartAsync(pluginId)).Started);
        Assert.True(runtime.TryGetInstanceBinding(pluginId, out var binding));
        var authority = await security.Authority.ReadAsync(pluginId);
        Assert.True(security.Registry.MarkReady(pluginId, binding, authority.State!.Snapshot).Ready);

        var hold = await runtime.AcquirePageHoldAsync(pluginId);
        Assert.True(security.Sessions.Expire());
        _ = security.Sessions.CompleteReauthentication(S4Harness.NeutralPrincipal("after-epoch"));
        Assert.False(await runtime.RevalidatePageHoldAsync(hold));
        await hold.DisposeAsync();
    }

    [Fact]
    public async Task B4_late_A_cannot_claim_or_stop_published_B_and_B_still_navigates()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-b4-late-a", lab.V1Package);
        await using var harness = CreateHost(lab, committed.StoreRoot, out var updater, out var security, out var runtime);
        security.Sessions.Begin(S4Harness.NeutralPrincipal());
        var pluginId = new PluginId(S3Lab.PluginId);
        Assert.True((await runtime.LoadAndStartAsync(pluginId)).Started);
        Assert.True(runtime.TryGetInstanceBinding(pluginId, out var binding));
        var authority = await security.Authority.ReadAsync(pluginId);
        Assert.True(security.Registry.MarkReady(pluginId, binding, authority.State!.Snapshot).Ready);

        var package = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");
        var b = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = pluginId,
            Version = S3Lab.V2Version,
            LocalPackagePath = package,
            RequiresSession = true,
            TransactionId = "s5-b4-winner-b",
        });
        Assert.True(b.Succeeded, b.ReasonCode + ": " + b.Detail);
        var bState = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
        Assert.True(security.Registry.TryGetPublished(pluginId, out var bPublished));
        var bToken = bPublished!;
        Assert.True(runtime.TryGetInstanceBinding(pluginId, out var bBinding));

        var lateA = await harness.UpdateHost.Formal.StartFormalAsync(new FormalStartRequest
        {
            Reason = "late-A",
            Expectation = new FormalStartExpectation
            {
                PluginId = pluginId,
                Version = bState.CommittedActiveVersion!,
                Generation = bState.Generation,
                Revision = bState.Revision,
                SnapshotHash = bState.SnapshotHash,
                TransactionId = "s5-b4-late-a",
                PackageHash = bState.CommittedPackageHash!,
                ManifestHash = bState.CommittedManifestHash!,
                AllowedTransactionStates = ["Committed", "RolledBack"],
                AllowedStartPhases = ["Started", "Starting"],
                RequiredRoutePublication = "Published",
                RequiredServiceReady = true,
                RequiresSession = true,
            },
        });
        Assert.False(lateA.Started);
        Assert.Equal("STALE_INSTANCE", lateA.ReasonCode);

        var lease = await harness.UpdateHost.StopGate.BeginOperationAsync(pluginId, "s5-b4-late-a");
        Assert.True(lease.Acquired, lease.ReasonCode + ": " + lease.Detail);
        var stop = await harness.UpdateHost.Formal.StopFormalAsync(
            pluginId,
            "s5-b4-late-a",
            "late-A cleanup",
            bBinding.AlcId + 1,
            bBinding.Version,
            (int)bBinding.Generation,
            bBinding.PackageHash);
        Assert.False(stop.Stopped);
        Assert.Equal("STALE_INSTANCE", stop.ReasonCode);
        await harness.UpdateHost.StopGate.EndOperationAsync(pluginId, "s5-b4-late-a");

        Assert.True(runtime.TryGetInstanceBinding(pluginId, out var afterBinding));
        Assert.Equal(bBinding.AlcId, afterBinding.AlcId);
        Assert.Equal(bBinding.Generation, afterBinding.Generation);
        Assert.True(security.Registry.TryGetPublished(pluginId, out var afterPublished));
        Assert.Same(bToken, afterPublished);
        var afterState = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
        Assert.Equal(bState.Generation, afterState.Generation);
        Assert.Equal(bState.Revision, afterState.Revision);
        Assert.Equal("s5-b4-winner-b", afterState.Transaction.Id);
        var decision = await security.Gate.CheckAsync(new RouteGateRequest(PageKey.Create(S3Lab.PluginId, "main", "default")), "b4-b-after");
        Assert.True(decision.Allowed, decision.ReasonCode + ": " + decision.Detail);
    }

    [Fact]
    public async Task S01_page_final_transaction_is_serialized_with_release_and_counts_inside_the_commit()
    {
        var lab = await S3Lab.GetAsync();
        var capabilityPackage = await lab.BuildPackageForPluginAsync(S3Lab.PluginId, S3Lab.V1Version, ["notifications.publish"]);
        var committed = await lab.SeedAsync("s5-s01-page-final-tx", capabilityPackage);
        await using var harness = CreateHost(lab, committed.StoreRoot, out _, out var security, out var runtime);
        security.Sessions.Begin(S4Harness.NeutralPrincipal());
        var pluginId = new PluginId(S3Lab.PluginId);
        Assert.True((await runtime.LoadAndStartAsync(pluginId)).Started);
        Assert.True(runtime.TryGetInstanceBinding(pluginId, out var binding));
        var authority = await security.Authority.ReadAsync(pluginId);
        Assert.True(security.Registry.MarkReady(pluginId, binding, authority.State!.Snapshot).Ready);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.TestInsidePageFinalTransaction = () =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        };

        var acquire = Task.Run(async () => await runtime.AcquirePageHoldAsync(pluginId));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var releaseTask = Task.Run(() => security.ReleaseStoreOwnership());
        await Task.Delay(200);
        Assert.False(releaseTask.IsCompleted, "release must wait for the S4 final transaction");
        release.TrySetResult();
        var hold = await acquire;
        var released = await releaseTask;
        Assert.True(released.Ok, released.Detail);
        Assert.False(await runtime.RevalidatePageHoldAsync(hold));
        await hold.DisposeAsync();
    }

    [Fact]
    public async Task S01_audit_await_authority_reacquire_rejects_the_original_capability_call()
    {
        var lab = await S3Lab.GetAsync();
        var capabilityPackage = await lab.BuildPackageForPluginAsync(S3Lab.PluginId, S3Lab.V1Version, ["notifications.publish"]);
        var committed = await lab.SeedAsync("s5-s01-audit-race", capabilityPackage);
        var sink = new BlockingAuditSink();
        await using var harness = CreateHost(lab, committed.StoreRoot, out _, out var security, out var runtime, sink);
        security.Sessions.Begin(S4Harness.NeutralPrincipal());
        var pluginId = new PluginId(S3Lab.PluginId);
        var loaded = await runtime.LoadAndStartAsync(pluginId);
        Assert.True(loaded.Started);
        Assert.True(runtime.TryGetInstanceBinding(pluginId, out var binding));
        var authority = await security.Authority.ReadAsync(pluginId);
        Assert.True(security.Registry.MarkReady(pluginId, binding, authority.State!.Snapshot).Ready);
        var capability = runtime.TryGetCapabilityPort(pluginId);
        Assert.NotNull(capability);

        var call = capability!.InvokeAsync(new AuthorizationRequest("notifications.publish", "resource:neutral")).AsTask();
        Assert.True(await sink.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(security.ReleaseStoreOwnership().Ok);
        Assert.True(security.ReacquireStoreOwnership().Ok);
        sink.Release.TrySetResult();

        var decision = await call;
        Assert.False(decision.Allowed);
        Assert.Equal("AUTHORITY_INVALIDATED_AFTER_AUDIT", decision.ReasonCode);
    }

    [Fact]
    public async Task B6_health_audit_failure_with_real_held_trial_alc_returns_pending_without_t10()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("b6-trial-pending-real", lab.V1Package);
        var oldHook = Environment.GetEnvironmentVariable("HIS_PORTAL_S5_FAULT_HOOK");
        Environment.SetEnvironmentVariable("HIS_PORTAL_S5_FAULT_HOOK", "1");
        var harness = CreateHost(lab, committed.StoreRoot, out var updater, out var security, out var runtime, new SecondCallFailsAuditSink());
        try
        {
            security.Sessions.Begin(S4Harness.NeutralPrincipal());
            var pluginId = new PluginId(S3Lab.PluginId);
            Assert.True((await runtime.LoadAndStartAsync(pluginId)).Started);
            Assert.True(runtime.TryGetInstanceBinding(pluginId, out var binding));
            var authority = await security.Authority.ReadAsync(pluginId);
            Assert.True(security.Registry.MarkReady(pluginId, binding, authority.State!.Snapshot).Ready);

            var package = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");
            var trialWeak = new TaskCompletionSource<WeakReference>(TaskCreationOptions.RunContinuationsAsynchronously);
            System.Runtime.Loader.AssemblyLoadContext? heldAlc = null;
            harness.UpdateHost.TrialHost.TestTrialContextObserver = weak =>
            {
                heldAlc = (System.Runtime.Loader.AssemblyLoadContext?)weak.Target;
                trialWeak.TrySetResult(weak);
            };
            var outcome = await updater.ApplyAsync(new PluginUpdateRequest
            {
                PluginId = pluginId,
                Version = S3Lab.V2Version,
                LocalPackagePath = package,
                RequiresSession = true,
                TransactionId = "b6-trial-pending-real",
            });
            harness.UpdateHost.TrialHost.TestTrialContextObserver = null;
            Assert.NotNull(heldAlc);

            Assert.False(outcome.Succeeded);
            Assert.Contains("pending", outcome.Detail, StringComparison.OrdinalIgnoreCase);
            var state = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
            Assert.Equal(1, state.Generation);
            Assert.Equal(S3Lab.V1Version, state.CommittedActiveVersion);
            Assert.False(security.Registry.TryGetPublished(pluginId, out _));
            var weak = await trialWeak.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(weak.IsAlive);
            heldAlc = null;
            for (var i = 0; i < 20 && weak.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                await Task.Delay(50);
            }
            Assert.False(weak.IsAlive, "Trial ALC was not collected after dropping the test root");

            await harness.DisposeAsync();
            await using var recoveredHost = CreateHost(lab, committed.StoreRoot, out var recoveredUpdater, out var recoveredSecurity, out _);
            recoveredSecurity.Sessions.Begin(S4Harness.NeutralPrincipal());
            var recovery = new RecoveryRunner(committed.StoreRoot, recoveredUpdater);
            var report = await recovery.RecoverAllAsync();
            Assert.Equal(0, report.Failed);
            var recoveredState = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
            Assert.NotEqual(S3Lab.V2Version, recoveredState.CommittedActiveVersion);
            if (recoveredState.Disabled)
            {
                Assert.Null(recoveredState.CommittedActiveVersion);
                Assert.False(recoveredSecurity.Registry.TryGetPublished(new PluginId(S3Lab.PluginId), out _));
            }
            else
            {
                Assert.Equal(S3Lab.V1Version, recoveredState.CommittedActiveVersion);
                Assert.True(recoveredSecurity.Registry.TryGetPublished(new PluginId(S3Lab.PluginId), out _));
                var recoveredDecision = await recoveredSecurity.Gate.CheckAsync(
                    new RouteGateRequest(PageKey.Create(S3Lab.PluginId, "main", "default")), "b6-trial-recovered-nav");
                Assert.True(recoveredDecision.Allowed, recoveredDecision.ReasonCode + ": " + recoveredDecision.Detail);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_S5_FAULT_HOOK", oldHook);
            await harness.DisposeAsync();
        }
    }

    private sealed class BlockingAuditSink : IAuditSink
    {
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<AuditWriteResult> AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult(true);
            await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return AuditWriteResult.Ok;
        }
    }

    [Fact]
    public async Task S01_read_completed_before_registration_cannot_survive_ownership_release()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-s01-register-race", lab.V1Package);
        await using var harness = CreateHost(lab, committed.StoreRoot, out _, out var security, out _);
        security.Sessions.Begin(S4Harness.NeutralPrincipal());
        var pluginId = new PluginId(S3Lab.PluginId);

        security.Authority.TestAfterReadBeforeRegister = () =>
        {
            var released = security.ReleaseStoreOwnership();
            Assert.True(released.Ok, released.Detail);
        };

        var read = await security.Authority.ReadAsync(pluginId);
        Assert.False(read.Proven);
        Assert.Equal("AUTHORITY_INVALIDATED", read.ReasonCode);
        Assert.False(security.Authority.Proven);
    }

    [Fact]
    public async Task B6_rolled_back_source_with_revoked_old_package_disables_without_publishing()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("b6-rolledback-revoked", lab.V1Package);
        var storeRoot = committed.StoreRoot;
        var oldEnv = Environment.GetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_START_VERSION");
        try
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_START_VERSION", S3Lab.V2Version);
            var oldHost = CreateHost(lab, storeRoot, out var oldUpdater, out var oldSecurity, out var oldRuntime);
            oldSecurity.Sessions.Begin(S4Harness.NeutralPrincipal());
            var pluginId = new PluginId(S3Lab.PluginId);
            Assert.True((await oldRuntime.LoadAndStartAsync(pluginId)).Started);
            Assert.True(oldRuntime.TryGetInstanceBinding(pluginId, out var oldBinding));
            var oldAuthority = await oldSecurity.Authority.ReadAsync(pluginId);
            Assert.True(oldSecurity.Registry.MarkReady(pluginId, oldBinding, oldAuthority.State!.Snapshot).Ready);
            var package = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");
            var outcome = await oldUpdater.ApplyAsync(new PluginUpdateRequest
            {
                PluginId = pluginId,
                Version = S3Lab.V2Version,
                LocalPackagePath = package,
                RequiresSession = true,
                TransactionId = "b6-rolledback-revoked-txn",
            });
            Assert.True(outcome.Succeeded, outcome.ReasonCode + ": " + outcome.Detail);
            await oldHost.DisposeAsync();

            var oldPackage = Path.Combine(storeRoot, "packages", S3Lab.PluginId, S3Lab.V1Version + ".nupkg");
            Assert.True(File.Exists(oldPackage));
            await File.WriteAllBytesAsync(oldPackage, lab.V1RevokedPackage);

            var store = new StateStore(storeRoot);
            var current = S5TestSupport.Read(store, S3Lab.PluginId);
            var marked = S5TestSupport.CommitTrialMarker(
                store, current, S3Lab.V2Version, current.Versions[S3Lab.V2Version].PackageHash,
                runningTrial: true, includeMarker: true, txnId: current.Transaction.Id);
            Assert.Equal(TransactionState.RunningTrial, marked.Transaction.State);

            await using var newHost = CreateHost(lab, storeRoot, out var newUpdater, out var newSecurity, out _);
            newSecurity.Sessions.Begin(S4Harness.NeutralPrincipal());
            var recovery = new RecoveryRunner(storeRoot, newUpdater);
            var report = await recovery.RecoverAllAsync();
            Assert.True(report.Results.Any(r => r.Detail.Contains("RevocationKnown", StringComparison.Ordinal)), string.Join(" | ", report.Results.Select(r => r.ReasonCode + ":" + r.Detail)));
            var after = S5TestSupport.Read(store, S3Lab.PluginId);
            Assert.True(after.Disabled, "tampered old package must fail closed");
            Assert.Null(after.CommittedActiveVersion);
            Assert.False(newSecurity.Registry.TryGetPublished(pluginId, out _));
            Assert.Equal(current.Generation + 1, after.Generation);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_START_VERSION", oldEnv);
        }
    }

    [Fact]
    public async Task B6_fault_env_without_observer_does_not_pin_trial_alc()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("b6-fault-env-isolation", lab.V1Package);
        var oldHook = Environment.GetEnvironmentVariable("HIS_PORTAL_S5_FAULT_HOOK");
        try
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_S5_FAULT_HOOK", "1");
            await using var harness = CreateHost(lab, committed.StoreRoot, out var updater, out var security, out var runtime);
            security.Sessions.Begin(S4Harness.NeutralPrincipal());
            var pluginId = new PluginId(S3Lab.PluginId);
            Assert.True((await runtime.LoadAndStartAsync(pluginId)).Started);
            Assert.True(runtime.TryGetInstanceBinding(pluginId, out var binding));
            var authority = await security.Authority.ReadAsync(pluginId);
            Assert.True(security.Registry.MarkReady(pluginId, binding, authority.State!.Snapshot).Ready);
            var package = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");
            var outcome = await updater.ApplyAsync(new PluginUpdateRequest
            {
                PluginId = pluginId,
                Version = S3Lab.V2Version,
                LocalPackagePath = package,
                RequiresSession = true,
                TransactionId = "b6-fault-env-isolation",
            });
            Assert.True(outcome.Succeeded, outcome.ReasonCode + ": " + outcome.Detail);
            Assert.DoesNotContain("pending", outcome.Detail, StringComparison.OrdinalIgnoreCase);
            var state = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
            Assert.Equal(S3Lab.V2Version, state.CommittedActiveVersion);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_S5_FAULT_HOOK", oldHook);
        }
    }

    [Fact]
    public async Task B6_rolled_back_source_with_tampered_old_package_disables_without_publishing()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("b6-rolledback-tampered", lab.V1Package);
        var storeRoot = committed.StoreRoot;
        var oldEnv = Environment.GetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_START_VERSION");
        try
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_START_VERSION", S3Lab.V2Version);
            var oldHost = CreateHost(lab, storeRoot, out var oldUpdater, out var oldSecurity, out var oldRuntime);
            oldSecurity.Sessions.Begin(S4Harness.NeutralPrincipal());
            var pluginId = new PluginId(S3Lab.PluginId);
            Assert.True((await oldRuntime.LoadAndStartAsync(pluginId)).Started);
            Assert.True(oldRuntime.TryGetInstanceBinding(pluginId, out var oldBinding));
            var oldAuthority = await oldSecurity.Authority.ReadAsync(pluginId);
            Assert.True(oldSecurity.Registry.MarkReady(pluginId, oldBinding, oldAuthority.State!.Snapshot).Ready);
            var package = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");
            var outcome = await oldUpdater.ApplyAsync(new PluginUpdateRequest
            {
                PluginId = pluginId,
                Version = S3Lab.V2Version,
                LocalPackagePath = package,
                RequiresSession = true,
                TransactionId = "b6-rolledback-tampered-txn",
            });
            Assert.True(outcome.Succeeded, outcome.ReasonCode + ": " + outcome.Detail);
            await oldHost.DisposeAsync();

            var oldPackage = Path.Combine(storeRoot, "packages", S3Lab.PluginId, S3Lab.V1Version + ".nupkg");
            Assert.True(File.Exists(oldPackage));
            await File.AppendAllTextAsync(oldPackage, "tampered-after-rollback");

            var store = new StateStore(storeRoot);
            var current = S5TestSupport.Read(store, S3Lab.PluginId);
            var marked = S5TestSupport.CommitTrialMarker(
                store, current, S3Lab.V2Version, current.Versions[S3Lab.V2Version].PackageHash,
                runningTrial: true, includeMarker: true, txnId: current.Transaction.Id);
            Assert.Equal(TransactionState.RunningTrial, marked.Transaction.State);

            await using var newHost = CreateHost(lab, storeRoot, out var newUpdater, out var newSecurity, out _);
            newSecurity.Sessions.Begin(S4Harness.NeutralPrincipal());
            var recovery = new RecoveryRunner(storeRoot, newUpdater);
            _ = await recovery.RecoverAllAsync();
            var after = S5TestSupport.Read(store, S3Lab.PluginId);
            Assert.True(after.Disabled, "tampered old package must fail closed");
            Assert.Null(after.CommittedActiveVersion);
            Assert.False(newSecurity.Registry.TryGetPublished(pluginId, out _));
            Assert.Equal(current.Generation + 1, after.Generation);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_START_VERSION", oldEnv);
        }
    }

    [Fact]
    public async Task B6_rolled_back_source_recovers_from_real_prepared_marker_and_navigates()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("b6-rolledback-source", lab.V1Package);
        var storeRoot = committed.StoreRoot;
        var oldEnv = Environment.GetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_START_VERSION");
        try
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_START_VERSION", S3Lab.V2Version);
            var oldHost = CreateHost(lab, storeRoot, out var oldUpdater, out var oldSecurity, out var oldRuntime);
            oldSecurity.Sessions.Begin(S4Harness.NeutralPrincipal());
            var pluginId = new PluginId(S3Lab.PluginId);
            Assert.True((await oldRuntime.LoadAndStartAsync(pluginId)).Started);
            Assert.True(oldRuntime.TryGetInstanceBinding(pluginId, out var oldBinding));
            var oldAuthority = await oldSecurity.Authority.ReadAsync(pluginId);
            Assert.True(oldSecurity.Registry.MarkReady(pluginId, oldBinding, oldAuthority.State!.Snapshot).Ready);
            var package = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");
            var outcome = await oldUpdater.ApplyAsync(new PluginUpdateRequest
            {
                PluginId = pluginId,
                Version = S3Lab.V2Version,
                LocalPackagePath = package,
                RequiresSession = true,
                TransactionId = "b6-rolledback-source-txn",
            });
            Assert.True(outcome.Succeeded, outcome.ReasonCode + ": " + outcome.Detail);
            var rolledBack = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
            Assert.Equal(TransactionState.RolledBack, rolledBack.Transaction.State);
            Assert.Equal(S3Lab.V1Version, rolledBack.CommittedActiveVersion);
            Assert.Equal(RoutePublication.Published, rolledBack.Transaction.RoutePublication);
            Assert.True(oldSecurity.Registry.TryGetPublished(pluginId, out var oldPublished));
            Assert.NotNull(oldPublished);
            Assert.Equal(S3Lab.V1Version, oldPublished.Instance.Version);
            Assert.Equal(rolledBack.Transaction.Id, oldPublished.Instance.TransactionId);
            Assert.Equal(rolledBack.Generation, oldPublished.Instance.CommitGeneration);
            // AlcId is a per-Runtime sequence and may reset in a new Host; instance/fresh ALC identity, not the number, is asserted below.
            var oldPublishedBinding = oldPublished.Instance.Binding;
            Assert.Equal(S3Lab.V1Version, oldPublishedBinding.Version);
            var oldAlcName = $"plugin:{S3Lab.PluginId}:{S3Lab.V1Version}:{oldPublishedBinding.AlcId}";
            var oldAlc = System.Runtime.Loader.AssemblyLoadContext.All.FirstOrDefault(context => context.Name == oldAlcName);
            Assert.NotNull(oldAlc);
            var oldAlcWeak = new WeakReference(oldAlc);
            Assert.True(oldAlcWeak.IsAlive);
            oldAlc = null;
            await oldHost.DisposeAsync();
            for (var i = 0; i < 20 && oldAlcWeak.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                await Task.Delay(25);
            }
            Assert.False(oldAlcWeak.IsAlive, "the old rollback host ALC survived dispose; cannot claim a fresh ALC");

            var store = new StateStore(storeRoot);
            var current = S5TestSupport.Read(store, S3Lab.PluginId);
            var candidate = current.Versions[S3Lab.V2Version];
            var marked = S5TestSupport.CommitTrialMarker(
                store, current, S3Lab.V2Version, candidate.PackageHash, runningTrial: true, includeMarker: true,
                txnId: current.Transaction.Id);
            Assert.Equal(TransactionState.RunningTrial, marked.Transaction.State);
            Assert.NotNull(marked.PreTrialService);
            Assert.Equal(current.Generation, marked.Generation);

            await using var newHost = CreateHost(lab, storeRoot, out var newUpdater, out var newSecurity, out var newRuntime);
            newSecurity.Sessions.Begin(S4Harness.NeutralPrincipal());
            var recovery = new RecoveryRunner(storeRoot, newUpdater);
            var report = await recovery.RecoverAllAsync();
            Assert.True(report.Failed == 0, string.Join(" | ", report.Results.Select(r => r.Outcome + ":" + r.ReasonCode + ":" + r.Detail + ":" + string.Join(",", r.Steps.Select(s => s.Name + "=" + s.Ok + ":" + s.Detail)))));
            Assert.True(newRuntime.TryGetInstanceBinding(pluginId, out var newBinding));
            Assert.True(newSecurity.Registry.TryGetPublished(pluginId, out var newPublished));
            Assert.NotNull(newPublished);
            Assert.NotSame(oldPublished.Instance, newPublished.Instance);
            Assert.NotSame(oldPublished.Material, newPublished.Material);
            Assert.Equal(S3Lab.V1Version, newPublished.Instance.Version);
            Assert.Equal(newBinding.Version, newPublished.Instance.Version);
            Assert.Equal(current.Generation, newPublished.Instance.CommitGeneration);
            var newAlcName = $"plugin:{S3Lab.PluginId}:{S3Lab.V1Version}:{newBinding.AlcId}";
            var newAlc = System.Runtime.Loader.AssemblyLoadContext.All.Single(context => context.Name == newAlcName);
            Assert.True(newAlc.IsCollectible);
            Assert.Null(oldAlcWeak.Target);
            var recovered = S5TestSupport.Read(store, S3Lab.PluginId);
            Assert.Equal(current.Generation, recovered.Generation);
            Assert.Equal(current.Transaction.Id, recovered.Transaction.Id);
            Assert.Equal(S3Lab.V1Version, recovered.CommittedActiveVersion);
            Assert.Equal(RoutePublication.Published, recovered.Transaction.RoutePublication);
            Assert.True(recovered.Transaction.ServiceReady);
            Assert.True(newSecurity.Registry.TryGetPublished(new PluginId(S3Lab.PluginId), out _));
            var decision = await newSecurity.Gate.CheckAsync(
                new RouteGateRequest(PageKey.Create(S3Lab.PluginId, "main", "default")), "b6-rolledback-nav");
            Assert.True(decision.Allowed, decision.ReasonCode + ": " + decision.Detail);

            var beforeRepeat = S5TestSupport.Read(store, S3Lab.PluginId);
            _ = await recovery.RecoverAllAsync();
            var afterRepeat = S5TestSupport.Read(store, S3Lab.PluginId);
            Assert.Equal(beforeRepeat.Generation, afterRepeat.Generation);
            Assert.Equal(beforeRepeat.Revision, afterRepeat.Revision);
            Assert.Equal(beforeRepeat.Transaction.Id, afterRepeat.Transaction.Id);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_START_VERSION", oldEnv);
        }
    }

    [Fact]
    public async Task B5_login_between_no_session_and_awaiting_cas_is_recovered_by_real_composition()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s8-b5-login-race", lab.V1Package);
        var diagnosticsDirectory = Path.Combine(committed.Root, "diagnostics-b5");
        var policyPath = Path.Combine(committed.Root, "policy-b5.json");
        Directory.CreateDirectory(diagnosticsDirectory);
        await File.WriteAllTextAsync(policyPath, """
            {
              "schemaVersion": 1,
              "sequence": 1,
              "generatedAt": "2026-11-12T00:00:00Z",
              "policyId": "s8-b5-policy",
              "installation": { "allow": [ { "pluginId": "sample.neutral", "versionRange": "[0.0.0,999.0.0)" } ], "allowDowngrade": false },
              "routeRequirements": [ { "pluginId": "sample.neutral", "routeId": "main", "permissions": [ "sample.neutral.open" ], "jobTitles": [ "neutral.tester" ] } ],
              "capabilities": { "sample.neutral": [ "notifications.publish", "events.publish" ] },
              "capabilityPermissions": {}
            }
            """);
        var options = new HostOptions
        {
            NonProductionLab = true,
            EnablePluginUpdates = true,
            StoreRoot = committed.StoreRoot,
            TrustDirectory = lab.Pki.Directory,
            PolicyFile = policyPath,
            DiagnosticsDirectory = diagnosticsDirectory,
        };
        var diagnostics = new HostDiagnostics(options, isPrimaryInstance: true, abandonedMutexRecovered: false, mutexName: "s8-b5");
        await using var composition = HostS5Composition.TryCreate(options, diagnostics, new HostTabManager(), out var error)
            ?? throw new InvalidOperationException(error);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        composition.Updater.TestBeforeAwaitingSessionCas = async () =>
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
        };

        var package = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");
        var apply = composition.Updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V2Version,
            LocalPackagePath = package,
            RequiresSession = true,
            TransactionId = "s8-b5-login-race",
        }).AsTask();

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var during = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
        Assert.NotEqual(StartPhase.AwaitingSession, during.Transaction.StartPhase);

        composition.BeginNeutralSession();
        await composition.WaitForLoginRecoveryForTestAsync().WaitAsync(TimeSpan.FromSeconds(20));
        var stillBeforeCas = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
        Assert.NotEqual(StartPhase.AwaitingSession, stillBeforeCas.Transaction.StartPhase);

        release.TrySetResult();
        var outcome = await apply.WaitAsync(TimeSpan.FromSeconds(90));
        Assert.True(outcome.Succeeded || outcome.AwaitingSession, outcome.ReasonCode + ": " + outcome.Detail);

        PluginStateSnapshot? final = null;
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                final = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
                if (final.Transaction.StartPhase == StartPhase.Started
                    && final.Transaction.RoutePublication == RoutePublication.Published
                    && final.Transaction.ServiceReady)
                    break;
            }
            catch (StateException)
            {
            }
            await Task.Delay(100);
        }

        Assert.NotNull(final);
        Assert.Equal(StartPhase.Started, final!.Transaction.StartPhase);
        Assert.Equal(RoutePublication.Published, final.Transaction.RoutePublication);
        Assert.True(final.Transaction.ServiceReady, $"gen={final.Generation} rev={final.Revision} txn={final.Transaction.Id} state={final.Transaction.State} phase={final.Transaction.StartPhase} pub={final.Transaction.RoutePublication} active={final.CommittedActiveVersion} disabled={final.Disabled}; events={string.Join(" | ", diagnostics.Snapshot().Events.TakeLast(12).Select(e => e.Category + ":" + e.Message))}");
        Assert.True(final.Generation == 2, $"gen={final.Generation} rev={final.Revision} txn={final.Transaction.Id} state={final.Transaction.State} phase={final.Transaction.StartPhase} pub={final.Transaction.RoutePublication} active={final.CommittedActiveVersion}; recovery={string.Join(" | ", composition.LastLoginRecoveryResults.Select(r => r.Outcome + ":" + r.ReasonCode + ":" + r.Detail + ":" + string.Join(",", r.Steps.Select(s => s.Name + "=" + s.Ok + ":" + s.Detail))))}");
        Assert.Equal("s8-b5-login-race", final.Transaction.Id);        Assert.True(composition.Security.Registry.TryGetPublished(new PluginId(S3Lab.PluginId), out var published));
        var decision = await composition.Security.Gate.CheckAsync(
            new RouteGateRequest(PageKey.Create(S3Lab.PluginId, "main", "default")), "s8-b5-final");
        Assert.True(decision.Allowed, decision.ReasonCode + ": " + decision.Detail);

        var generationAfter = final.Generation;
        var txnAfter = final.Transaction.Id;
        composition.BeginNeutralSession();
        await composition.WaitForLoginRecoveryForTestAsync().WaitAsync(TimeSpan.FromSeconds(20));
        var repeated = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
        Assert.Equal(generationAfter, repeated.Generation);
        Assert.Equal(txnAfter, repeated.Transaction.Id);
    }

    private static HostHarness CreateHost(
        S3Lab lab,
        string storeRoot,
        out PluginUpdater updater,
        out HostSecurityComposition security,
        out PluginRuntime runtime,
        IAuditSink? auditOverride = null)
    {
        var diagnosticsDirectory = Path.Combine(Path.GetDirectoryName(storeRoot)!, "diagnostics");
        var options = new HostOptions
        {
            StoreRoot = storeRoot,
            DiagnosticsDirectory = diagnosticsDirectory,
            NonProductionLab = true,
        };
        var diagnostics = new HostDiagnostics(options, true, false, "s5-test");
        var policy = new NeutralSitePolicySource(S4Harness.CreatePolicy());
        var audit = auditOverride ?? new InMemoryAuditSink();
        var occupancy = new HostPluginOccupancyProbe(new HIS.Portal.Host.Navigation.HostTabManager(), _ => false);
        var composition = HostSecurityComposition.TryCreate(storeRoot, policy, audit, occupancy, diagnostics, out var error);
        Assert.NotNull(composition);
        Assert.True(string.IsNullOrEmpty(error), error);
        security = composition!;

        var trust = lab.Pki.LoadTrust(lab.Time);
        var provider = new CommittedPackageMaterialProvider(
            storeRoot,
            trust,
            lab.Time,
            new InMemoryClockHighWater(),
            lab.Policy,
            HostCompatibility.S1TestHost);
        runtime = new PluginRuntime(
            provider,
            new PluginRuntimeDiagnostics(),
            new PluginRuntimeOptions(),
            security.Sessions)
        {
            AutoStopOnLastPageRelease = false,
            RequireP5PublicationToken = true,
        };
        S5FinalAdmissionWiring.Wire(security, runtime);
        runtime.AttachSecurity(security.Security);
        runtime.AttachInstanceRegistry(security.Registry);

        var trials = new PluginTrialHost();
        var updateHost = new HostUpdateHost(security, runtime, provider, trials, policy, diagnostics);
        updater = new PluginUpdater(
            storeRoot,
            updateHost,
            lab.CreateVerifier(),
            lab.Time,
            new DependencyRevalidator(storeRoot),
            new UpdateFileStore(storeRoot, lab.CreateVerifier(), sourcePolicy: UpdateSourcePolicy.NonProductionLocal));

        return new HostHarness(security, runtime, updateHost, diagnostics);
    }

    private sealed class HostHarness(
        HostSecurityComposition security,
        PluginRuntime runtime,
        HostUpdateHost updateHost,
        HostDiagnostics diagnostics) : IAsyncDisposable
    {
        public HostUpdateHost UpdateHost => updateHost;

        public async ValueTask DisposeAsync()
        {
            await updateHost.DisposeAsync();
            await runtime.DisposeAsync();
            await security.DisposeAsync();
        }
    }
}
