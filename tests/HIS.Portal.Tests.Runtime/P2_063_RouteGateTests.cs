using Xunit;
using Avalonia.Controls;
using HIS.Portal.Host.Navigation;
using HIS.Portal.Host.Plugins;
using HIS.Portal.Host.Routing;
using HIS.Portal.Runtime.Leases;
using HIS.Portal.Runtime.Routing;
using HIS.Portal.Runtime.Security;
using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Tests.Runtime;

/// <summary>P2-063: instance registration, the single route gate and the synchronous commit boundary.</summary>
public sealed class P2_063_RouteGateTests
{
    private static readonly PluginId Neutral = new(S3Lab.PluginId);
    private static readonly PageKey Main = PageKey.Create(S3Lab.PluginId, "main");

    private sealed class FakeViewHost : IPluginViewHost
    {
        public int Prepared { get; private set; }

        public int Abandoned { get; private set; }

        public void PreparePluginView(IHostPage page, Control view) => Prepared++;

        public void AbandonPluginView(IHostPage page) => Abandoned++;
    }

    private static RouteGateRequest Request() => new(Main);

    [Fact]
    public async Task P2_063_StoreAuthority_ExcludesWritersRejectsOtherRootsAndUnprovenStores()
    {
        await using var harness = await S4Harness.StartAsync("s4-063-authority");
        Assert.True(harness.Authority.Proven);

        // Another read-only owner may coexist (shared mode), but no writer transaction can start while
        // the host holds read ownership: this is the State-layer coordination contract.
        Assert.True(StoreCoordinationLease.TryAcquire(
            harness.Committed.StoreRoot,
            StoreCoordinationMode.SharedReader,
            TimeSpan.Zero,
            out var secondReader,
            out var sharedReason), sharedReason);
        secondReader!.Dispose();

        var writerBlocked = StoreCoordinationLease.TryAcquire(
            harness.Committed.StoreRoot,
            StoreCoordinationMode.ExclusiveWriter,
            TimeSpan.Zero,
            out var writer,
            out var writerReason);
        Assert.False(writerBlocked);
        Assert.Null(writer);
        Assert.False(string.IsNullOrEmpty(writerReason));

        // A lease for a different root must never prove this reader's snapshot.
        var otherRoot = Path.Combine(harness.Committed.Root, "other-store");
        Directory.CreateDirectory(otherRoot);
        harness.AuthorityLease.Dispose();
        using var mismatchLease = StoreCoordinationLease.Acquire(otherRoot, StoreCoordinationMode.SharedReader, TimeSpan.FromSeconds(1));
        var mismatchReader = new AuthorityStateReader(harness.Committed.StoreRoot, StoreAuthorityLease.ForOwnershipTest(mismatchLease));
        Assert.False(mismatchReader.Proven);
        Assert.Contains("AUTHORITY_ROOT_MISMATCH", mismatchReader.OwnershipError, StringComparison.Ordinal);

        // Disposing the ownership token makes every subsequent decision fail closed.
        var read = await harness.Authority.ReadAsync(Neutral);
        Assert.False(read.Proven);
        Assert.Equal("AUTHORITY_UNPROVEN", read.ReasonCode);
    }

    [Fact]
    public async Task P2_063_Gate_DeniesNotInstalledDisabledNotReadyRecoveryPendingAndUnpublished()
    {
        await using (var missing = await S4Harness.StartAsync("s4-063-missing", startPlugin: false))
        {
            var decision = await missing.Gate.CheckAsync(Request(), "corr-missing");
            Assert.Equal(RouteEligibility.InstanceNotRunning, decision.Eligibility);
            Assert.Equal("INSTANCE_NOT_RUNNING", decision.ReasonCode);
        }

        await using (var disabled = await S4Harness.StartAsync("s4-063-disabled", startPlugin: false, mutateSnapshot: snapshot => snapshot with { Disabled = true }))
        {
            var decision = await disabled.Gate.CheckAsync(Request(), "corr-disabled");
            Assert.Equal(RouteEligibility.PluginDisabled, decision.Eligibility);
        }

        await using (var notReady = await S4Harness.StartAsync("s4-063-notready", startPlugin: false, mutateSnapshot: snapshot => snapshot with
                     {
                         Transaction = snapshot.Transaction with { ServiceReady = false },
                     }))
        {
            var decision = await notReady.Gate.CheckAsync(Request(), "corr-notready");
            Assert.Equal(RouteEligibility.ServiceNotReady, decision.Eligibility);
            Assert.Equal("SERVICE_NOT_READY", decision.ReasonCode);
        }

        await using (var recovery = await S4Harness.StartAsync("s4-063-recovery", startPlugin: false, mutateSnapshot: snapshot => snapshot with
                     {
                         Transaction = snapshot.Transaction with { State = TransactionState.RollbackPending },
                     }))
        {
            var decision = await recovery.Gate.CheckAsync(Request(), "corr-recovery");
            Assert.Equal(RouteEligibility.RecoveryPending, decision.Eligibility);
        }

        await using (var unpublished = await S4Harness.StartAsync("s4-063-unpublished", startPlugin: false, mutateSnapshot: snapshot => snapshot with
                     {
                         Transaction = snapshot.Transaction with { RoutePublication = RoutePublication.None },
                     }))
        {
            var decision = await unpublished.Gate.CheckAsync(Request(), "corr-unpublished");
            Assert.Equal(RouteEligibility.RouteNotPublished, decision.Eligibility);
            Assert.Equal("ROUTE_NOT_PUBLISHED", decision.ReasonCode);
        }
    }

    [Fact]
    public async Task P2_063_StartedButNotReady_IsInstanceStarting_AndReadyOnlyComesFromAuthoritativeSnapshot()
    {
        await using var harness = await S4Harness.StartAsync("s4-063-ready");
        var before = await harness.Gate.CheckAsync(Request(), "corr-not-ready");
        Assert.Equal(RouteEligibility.InstanceStarting, before.Eligibility);
        Assert.Equal("INSTANCE_STARTING", before.ReasonCode);

        Assert.True(harness.Runtime.TryGetInstanceBinding(Neutral, out var binding));
        var read = await harness.Authority.ReadAsync(Neutral);
        var tampered = read.State!.Snapshot with
        {
            Transaction = read.State.Snapshot.Transaction with { ServiceReady = false },
        };
        var rejected = harness.Registry.MarkReady(Neutral, binding, tampered);
        Assert.False(rejected.Ready);
        Assert.Equal("SERVICE_NOT_READY", rejected.ReasonCode);

        Assert.True(harness.Registry.TryGet(Neutral, out var record));
        Assert.Equal(RegisteredInstanceState.Starting, record!.State);
        Assert.False(record.ServiceReady);
        Assert.False(record.RoutesPublished);

        await harness.MarkReadyAsync();
        Assert.True(harness.Registry.TryGet(Neutral, out var ready));
        Assert.Equal(RegisteredInstanceState.Ready, ready!.State);
        Assert.True(ready.ServiceReady);
        Assert.True(ready.RoutesPublished);

        var allowed = await harness.Gate.CheckAsync(Request(), "corr-ready");
        Assert.True(allowed.Allowed, allowed.ReasonCode);
        Assert.NotNull(allowed.Candidate);
    }

    [Fact]
    public async Task P2_063_GenerationMismatch_AfterANewCommittedVersion_IsDenied()
    {
        await using var harness = await S4Harness.StartAsync("s4-063-generation");
        await harness.MarkReadyAsync();
        Assert.True((await harness.Gate.CheckAsync(Request(), "corr-gen-before")).Allowed);

        var lab = await S3Lab.GetAsync();
        // A writer cannot run while the host owns read-only coordination: suspend, write, reacquire.
        harness.AuthorityLease.Dispose();
        await lab.CommitSecondVersionAsync(harness.Committed, lab.V2Package);
        await harness.ReacquireAuthorityAsync();

        var decision = await harness.Gate.CheckAsync(Request(), "corr-gen-after");
        Assert.False(decision.Allowed);
        Assert.Equal(RouteEligibility.GenerationMismatch, decision.Eligibility);
        Assert.Equal("GENERATION_MISMATCH", decision.ReasonCode);
    }

    [Fact]
    public async Task P2_063_UnknownRoute_IsDenied()
    {
        await using var harness = await S4Harness.StartAsync("s4-063-unknown-route");
        await harness.MarkReadyAsync();
        var decision = await harness.Gate.CheckAsync(
            new RouteGateRequest(PageKey.Create(S3Lab.PluginId, "not-declared")),
            "corr-unknown");
        Assert.Equal(RouteEligibility.RouteUnknown, decision.Eligibility);
        Assert.Equal("ROUTE_UNKNOWN", decision.ReasonCode);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("locked")]
    [InlineData("frozen")]
    public async Task P2_063_SessionInvalid_DeniesEveryRoute(string mode)
    {
        await using var harness = await S4Harness.StartAsync("s4-063-session-" + mode);
        await harness.MarkReadyAsync();

        switch (mode)
        {
            case "expired":
                harness.Sessions.Expire();
                break;
            case "locked":
                harness.Sessions.Lock();
                break;
            default:
                harness.Sessions.Expire();
                harness.Sessions.BeginReauthentication();
                break;
        }

        var decision = await harness.Gate.CheckAsync(Request(), "corr-session");
        Assert.False(decision.Allowed);
        Assert.Equal(RouteEligibility.AwaitingSession, decision.Eligibility);
        Assert.Contains(decision.ReasonCode!, new[]
        {
            S4ReasonCodes.SessionExpired,
            S4ReasonCodes.SessionLocked,
            S4ReasonCodes.SessionFrozen,
        });
    }

    [Fact]
    public async Task P2_063_ClosedGate_And_SecurityDenial_AreReported()
    {
        await using var harness = await S4Harness.StartAsync("s4-063-gate");
        await harness.MarkReadyAsync();
        harness.Leases.CloseGate(Neutral.Value, "session", "session-expired");
        var closed = await harness.Gate.CheckAsync(Request(), "corr-closed");
        Assert.Equal(RouteEligibility.GateClosed, closed.Eligibility);
        Assert.Equal("GATE_CLOSED", closed.ReasonCode);

        await using var noPolicy = await S4Harness.StartAsync("s4-063-denied", S4Harness.CreatePolicy(routes: []));
        await noPolicy.MarkReadyAsync();
        var denied = await noPolicy.Gate.CheckAsync(Request(), "corr-denied");
        Assert.Equal(RouteEligibility.DeniedByPermission, denied.Eligibility);
        Assert.Equal(S4ReasonCodes.RouteRequirementMissing, denied.ReasonCode);
    }

    [Fact]
    public async Task P2_063_CommitBoundary_GateCloseFirst_AbortsWithoutMounting()
    {
        await using var harness = await S4Harness.StartAsync("s4-063-commit-abort");
        await harness.MarkReadyAsync();
        var decision = await harness.Gate.CheckAsync(Request(), "corr-commit-abort");
        Assert.True(decision.Allowed, decision.ReasonCode);

        harness.Leases.CloseGate(Neutral.Value, "session", "session-expired");
        var mounted = 0;
        var result = harness.Boundary.TryCommit(decision.Candidate!, () => { mounted++; return RouteRegistrationResult.Registered; });

        Assert.False(result.Committed);
        Assert.Equal(RouteCommitStatus.AbortedGateClosed, result.Status);
        Assert.Equal(0, mounted);
    }

    [Fact]
    public async Task P2_063_CommitBoundary_CommitFirst_ThenCloseRetainsThePageAndAbortsLaterCommits()
    {
        await using var harness = await S4Harness.StartAsync("s4-063-commit-first");
        await harness.MarkReadyAsync();
        var decision = await harness.Gate.CheckAsync(Request(), "corr-commit-first");
        Assert.True(decision.Allowed, decision.ReasonCode);

        var mounted = 0;
        Assert.True(harness.Boundary.TryCommit(decision.Candidate!, () => { mounted++; return RouteRegistrationResult.Registered; }).Committed);
        Assert.Equal(1, mounted);

        var closed = await harness.Boundary.CloseAndDrainAsync(
            Neutral.Value,
            "updater-stop",
            () => true,
            independentInvalidation: false);
        Assert.Equal(GateCloseStatus.Drained, closed.Status);

        var later = await harness.Gate.CheckAsync(Request(), "corr-after-close");
        Assert.Equal(RouteEligibility.GateClosed, later.Eligibility);
        Assert.False(harness.Boundary.TryCommit(decision.Candidate!, () => { mounted++; return RouteRegistrationResult.Registered; }).Committed);
        Assert.Equal(1, mounted);
    }

    [Fact]
    public async Task P2_063_CloseAndDrain_WaitsForAdmission_CleanupReleasesIt()
    {
        await using var harness = await S4Harness.StartAsync("s4-063-drain");
        await harness.MarkReadyAsync();
        var admission = harness.Leases.BeginNavigation(Neutral.Value);

        var close = harness.Boundary.CloseAndDrainAsync(
            Neutral.Value,
            "updater-stop",
            () => true,
            independentInvalidation: false).AsTask();

        await Task.Delay(150);
        Assert.False(close.IsCompleted);

        // A navigation that has not committed must see the closed gate and abort; the caller then
        // cleans the page/view and releases the admission in its finally block.
        Assert.True(harness.Leases.IsGateClosed(Neutral.Value));
        await admission.DisposeAsync();
        var result = await close.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(GateCloseStatus.Drained, result.Status);
    }

    [Fact]
    public async Task P2_063_DrainTimeout_ReopensOnlyForTheSoleOwner_AndKeepsInvalidationClosed()
    {
        await using var harness = await S4Harness.StartAsync(
            "s4-063-drain-timeout",
            occupancy: new EmptyOccupancyProbe());
        await harness.MarkReadyAsync();
        var leases = new PluginLeaseService(drainTimeout: TimeSpan.FromMilliseconds(120));
        var authority = harness.Authority;
        var registry = harness.Registry;
        var boundary = new RouteCommitBoundary(authority, registry, harness.Sessions, leases);
        var admission = leases.BeginNavigation(Neutral.Value);

        var timedOut = await boundary.CloseAndDrainAsync(
            Neutral.Value,
            "updater-stop",
            () => true,
            independentInvalidation: false);
        Assert.Equal(GateCloseStatus.ReopenedForOldVersion, timedOut.Status);
        Assert.False(leases.IsGateClosed(Neutral.Value));

        leases.CloseGate(Neutral.Value, "updater-stop-2", "stop");
        var kept = await boundary.CloseAndDrainAsync(
            Neutral.Value,
            "updater-stop-2",
            () => true,
            independentInvalidation: true);
        Assert.Equal(GateCloseStatus.KeptClosedByInvalidation, kept.Status);
        Assert.True(leases.IsGateClosed(Neutral.Value));
        await admission.DisposeAsync();
    }

    [Fact]
    public async Task P2_063_AllEntryKinds_UseTheSameGate_AndDenialMountsNothing()
    {
        await using var harness = await S4Harness.StartAsync("s4-063-entries");
        var viewHost = new FakeViewHost();
        await using var navigation = new HostNavigationService(
            harness.Tabs,
            viewHost,
            harness.Runtime,
            harness.Sessions,
            harness.Gate,
            harness.Leases,
            harness.Boundary,
            harness.Registry,
            harness.Runtime.Diagnostics);

        foreach (var entry in Enum.GetValues<NavigationEntryKind>())
        {
            var outcome = await navigation.OpenAsync(entry, Main);
            Assert.False(outcome.Succeeded, entry.ToString());
            Assert.Contains("INSTANCE_STARTING", outcome.ReasonCode, StringComparison.Ordinal);
        }

        Assert.Equal(0, viewHost.Prepared);
        Assert.Empty(harness.Tabs.Documents);
        Assert.Equal(0, harness.Tabs.SealedPages().Count);
    }
}
