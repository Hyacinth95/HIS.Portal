using HIS.Portal.Host.Navigation;
using HIS.Portal.Host.Plugins;
using HIS.Portal.Runtime.Leases;
using HIS.Portal.Runtime.Routing;
using HIS.Portal.Runtime.Security;
using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;
using HostSessions = HIS.Portal.Host.Sessions;
using Xunit;

namespace HIS.Portal.Tests.Runtime;

/// <summary>
/// S4 R2 closure tests: State-layer coordination blocks real writers, final commit revalidates the
/// cross-plugin source/policy, audit is opaque and uses the decision snapshot, and the stop lease
/// returns ownership and requires confirmed resource release.
/// </summary>
public class S4_R2_ClosureTests
{
    private static readonly PluginId Neutral = new(S3Lab.PluginId);
    private static readonly PageKey Main = PageKey.Create(S3Lab.PluginId, "main", "default");

    [Fact]
    public async Task R2_StateLayer_SharedHostOwnership_BlocksARealWriterTransaction()
    {
        await using var harness = await S4Harness.StartAsync("s4-r2-state-block");
        Assert.True(harness.Authority.Proven);

        var writer = new StateStore(harness.Committed.StoreRoot, new StateStoreOptions());
        var busy = Assert.Throws<StateBusyException>(() => writer.BootstrapPlugin(Neutral));
        Assert.Contains("store", busy.Message, StringComparison.OrdinalIgnoreCase);

        // Only after the host gives up ownership may the writer transaction proceed.
        harness.AuthorityLease.Dispose();
        var bootstrapped = writer.BootstrapPlugin(Neutral);
        Assert.NotNull(bootstrapped);
    }

    [Fact]
    public async Task R2_CommitBoundary_RejectsAStaleCrossPluginSource_AndStillCommitsNormalRoutes()
    {
        await using var harness = await S4Harness.StartAsync("s4-r2-cross-source");
        await harness.MarkReadyAsync();
        var decision = await harness.Gate.CheckAsync(new RouteGateRequest(Main), "corr-cross-source");
        Assert.True(decision.Allowed, decision.ReasonCode);

        var mounted = 0;
        var staleSource = new PluginInstanceBinding(new PluginId("sample.not-running"), "1.0.0", 1, 99, "sha256:x");
        var cross = decision.Candidate! with { IsCrossPlugin = true, SourceInstance = staleSource };
        var rejected = harness.Boundary.TryCommit(cross, () => { mounted++; return RouteRegistrationResult.Registered; });
        Assert.False(rejected.Committed);
        Assert.Equal(RouteCommitStatus.AbortedInstance, rejected.Status);
        Assert.Equal("SOURCE_INSTANCE_STALE", rejected.ReasonCode);
        Assert.Equal(0, mounted);

        var normal = harness.Boundary.TryCommit(decision.Candidate!, () => { mounted++; return RouteRegistrationResult.Registered; });
        Assert.True(normal.Committed);
        Assert.Equal(1, mounted);
    }

    [Fact]
    public async Task R2_CommitBoundary_RejectsAPolicyReloadThatHappenedAfterTheDecision()
    {
        await using var harness = await S4Harness.StartAsync("s4-r2-policy-race");
        await harness.MarkReadyAsync();
        var decision = await harness.Gate.CheckAsync(new RouteGateRequest(Main), "corr-policy-race");
        Assert.True(decision.Allowed, decision.ReasonCode);

        harness.Security.InvalidatePolicyForTest();
        var mounted = 0;
        var result = harness.Boundary.TryCommit(decision.Candidate!, () => { mounted++; return RouteRegistrationResult.Registered; });
        Assert.False(result.Committed);
        Assert.Equal(RouteCommitStatus.AbortedAuthority, result.Status);
        Assert.Equal("POLICY_CHANGED", result.ReasonCode);
        Assert.Equal(0, mounted);
    }

    [Fact]
    public async Task R2_Audit_CorrelationAndResourceAreAlwaysOpaque_AndSubjectIsTheDecisionSnapshot()
    {
        await using var harness = await S4Harness.StartAsync("s4-r2-audit-opaque");
        var material = harness.Registry.TryGetMaterial(Neutral);
        Assert.NotNull(material);

        var sessions = harness.Sessions;
        var originalSession = sessions.Current.SessionId;
        var sink = new HookAuditSink(async _ =>
        {
            sessions.SignOut("test-switch");
            sessions.Begin(S4Harness.NeutralPrincipal("另一个身份"));
        });
        var security = new PluginSecurityService(new NeutralSitePolicySource(S4Harness.CreatePolicy()), sink, sessions);

        var rawCorrelation = "corr-" + Main;
        var decision = await security.CheckRouteAsync(
            new RouteSecurityRequest(Neutral, "main", S3Lab.V1Version, material, S3Lab.V1Version, false, null, null),
            rawCorrelation);

        Assert.False(decision.Allowed);
        Assert.Equal(SessionReasonCodes.StaleBinding, decision.ReasonCode);
        var record = Assert.Single(sink.Records);
        Assert.DoesNotContain("main", record.CorrelationId, StringComparison.Ordinal);
        Assert.DoesNotContain(S3Lab.PluginId, record.CorrelationId, StringComparison.Ordinal);
        Assert.Matches("^[0-9a-f]{64}$", record.CorrelationId);
        Assert.StartsWith("resource:sha256:", record.Resource, StringComparison.Ordinal);
        Assert.DoesNotContain("main", record.Resource, StringComparison.Ordinal);
        Assert.Equal(SessionDigest.Of(originalSession), record.SessionIdHash);
    }

    [Fact]
    public async Task R2_Audit_PolicyChangeDuringTheMandatoryWrite_DeniesTheAllow()
    {
        await using var harness = await S4Harness.StartAsync("s4-r2-audit-policy");
        var material = harness.Registry.TryGetMaterial(Neutral);
        Assert.NotNull(material);
        PluginSecurityService? security = null;
        var sink = new HookAuditSink(async _ => security!.InvalidatePolicyForTest());
        security = new PluginSecurityService(new NeutralSitePolicySource(S4Harness.CreatePolicy()), sink, harness.Sessions);

        var decision = await security.CheckRouteAsync(
            new RouteSecurityRequest(Neutral, "main", S3Lab.V1Version, material, S3Lab.V1Version, false, null, null),
            "corr-audit-policy");
        Assert.False(decision.Allowed);
        Assert.Equal(S4ReasonCodes.PolicyChanged, decision.ReasonCode);
        Assert.Single(sink.Records);
    }

    [Fact]
    public void R2_Lease_DuplicateWorkIsRejected_AndResourceReleaseNeedsConfirmation()
    {
        var leases = new PluginLeaseService();
        var work = leases.RegisterWork("sample.neutral", "work-1");
        Assert.Throws<LeaseConflictException>(() => leases.RegisterWork("sample.neutral", "work-1"));

        var resource = leases.RegisterResource("sample.neutral", 1, 1, 1);
        Assert.False(resource.TryRelease(null));
        Assert.Equal("resource release requires an explicit confirmation", resource.LastFailure);
        Assert.False(resource.TryRelease(() => throw new InvalidOperationException("boom")));
        Assert.Equal(1, leases.ResourceCount("sample.neutral"));
        Assert.True(resource.TryRelease(() => true));
        Assert.Equal(0, leases.ResourceCount("sample.neutral"));
    }

    [Fact]
    public async Task R2_Lease_CancelledStopReturnsOwnershipAndOnlyItsOwnCloseReason()
    {
        var leases = new PluginLeaseService();
        leases.CloseGate("sample.neutral", "session", "session-expired");
        var work = leases.RegisterWork("sample.neutral", "slow");

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var result = await leases.TryBeginStopAsync("sample.neutral", "stop-cancel", cts.Token);
        Assert.Equal(StopGateStatus.Cancelled, result.Status);
        Assert.Null(result.Lease);
        Assert.Equal(["session"], leases.CloseReasons("sample.neutral"));

        // The operation lease and the stop close reason were returned; a later stop can acquire.
        await work.DisposeAsync();
        var retry = await leases.TryBeginStopAsync("sample.neutral", "stop-retry", CancellationToken.None);
        Assert.True(retry.Acquired);
        await retry.Lease!.DisposeAsync();
    }

    [Fact]
    public async Task R2_Session_JobTitleChange_DoesNotUnsealOrRebindThePage()
    {
        var sessions = new RuntimeSessionManager();
        var owner = S4Harness.NeutralPrincipal();
        sessions.Begin(owner);
        var binding = sessions.CaptureBinding();
        var page = new FakePluginPage(Main, editState: PageEditState.Dirty);
        var adapter = new PluginHostPageAdapter(
            page,
            "1.0.0",
            binding,
            owner.SubjectDigest,
            sessions,
            identityFingerprint: owner.IdentityFingerprint);
        adapter.Seal();

        // Same subject, different approved job titles: not the same stable identity.
        sessions.SignOut("switch");
        var changed = new SessionPrincipal
        {
            SubjectId = owner.SubjectId,
            OrganizationId = owner.OrganizationId,
            DepartmentId = owner.DepartmentId,
            DisplayName = owner.DisplayName,
            JobTitles = ["another.role"],
            ApprovedScopes = new HashSet<string>(owner.ApprovedScopes, StringComparer.Ordinal),
        };
        sessions.Begin(changed);
        adapter.OnSessionReauthenticated();

        Assert.True(adapter.IsSealed);
        Assert.Equal(binding, adapter.CurrentBinding);
    }

    [Fact]
    public void R2_Session_IdleExpiry_IsProactiveWithTheInjectedClock()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var sessions = new RuntimeSessionManager(time, TimeSpan.FromMinutes(30));
        sessions.Begin(S4Harness.NeutralPrincipal());

        time.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal(RuntimeSessionState.Expired, sessions.Evaluate().State);
        Assert.False(sessions.IsInteractive);
    }

    [Fact]
    public async Task R2_Exit_SealedDraftRequiresMandatoryAudit_AndKeepsTheDraftWhenItFails()
    {
        var sessions = new RuntimeSessionManager();
        var owner = S4Harness.NeutralPrincipal();
        sessions.Begin(owner);
        var page = new FakePluginPage(Main, editState: PageEditState.Dirty);
        var adapter = new PluginHostPageAdapter(
            page,
            "1.0.0",
            sessions.CaptureBinding(),
            owner.SubjectDigest,
            sessions,
            identityFingerprint: owner.IdentityFingerprint);
        var tabs = new HostTabManager();
        Assert.Equal(HostPageOpenResult.Opened, tabs.RegisterOpen(adapter));
        await tabs.SealPagesAsync(owner.SubjectDigest);
        adapter.Seal();

        var audits = 0;
        var exit = new HostExitCoordinator(tabs)
        {
            ClosePrompt = (_, _) => Task.FromResult(CloseDecision.Discard),
            MandatoryAudit = (_, _) =>
            {
                audits++;
                return ValueTask.FromResult(false);
            },
        };

        Assert.False(await exit.ConfirmAndReleaseAllPagesAsync());
        Assert.Single(tabs.SealedPages(owner.SubjectDigest));
        Assert.Equal(0, page.ReleaseCalls);

        exit.MandatoryAudit = (_, _) =>
        {
            audits++;
            return ValueTask.FromResult(true);
        };
        Assert.True(await exit.ConfirmAndReleaseAllPagesAsync(), $"inProgress={tabs.IsExitInProgress}; sealed={tabs.SealedPages().Count}; audits={audits}");
        Assert.Empty(tabs.SealedPages(owner.SubjectDigest));
        Assert.Equal(2, audits);
    }

    [Fact]
    public async Task R2_ActiveIdentitySwitch_HandlesSaveDiscardCancelBeforeSealing()
    {
        var sessions = new RuntimeSessionManager();
        sessions.Begin(S4Harness.NeutralPrincipal());
        var page = new FakePluginPage(Main, editState: PageEditState.Dirty);
        var adapter = new PluginHostPageAdapter(
            page,
            "1.0.0",
            sessions.CaptureBinding(),
            S4Harness.NeutralPrincipal().SubjectDigest,
            sessions,
            identityFingerprint: S4Harness.NeutralPrincipal().IdentityFingerprint);
        var tabs = new HostTabManager();
        Assert.Equal(HostPageOpenResult.Opened, tabs.RegisterOpen(adapter));

        var next = new SessionPrincipal
        {
            SubjectId = "subject-next-002",
            OrganizationId = "org-neutral",
            DepartmentId = "dept-neutral",
            DisplayName = "下一个身份",
            JobTitles = ["neutral.tester"],
            ApprovedScopes = new HashSet<string>(S4Harness.NeutralPrincipal().ApprovedScopes, StringComparer.Ordinal),
        };

        var service = new HostSessions.HostSessionSwitchService(tabs, sessions)
        {
            ClosePrompt = (_, _) => Task.FromResult(CloseDecision.Cancel),
        };
        var cancelled = await service.SwitchAsync(next);
        Assert.Equal(HostSessions.SessionSwitchStatus.Cancelled, cancelled.Status);
        Assert.Equal("subject-neutral-001", sessions.Current.Principal!.SubjectId);
        Assert.True(page.HasUnsavedChanges);

        page.SaveHandler = _ => ValueTask.FromResult(false);
        service.ClosePrompt = (_, _) => Task.FromResult(CloseDecision.Save);
        var failed = await service.SwitchAsync(next);
        Assert.Equal(HostSessions.SessionSwitchStatus.SaveFailed, failed.Status);
        Assert.Equal("subject-neutral-001", sessions.Current.Principal!.SubjectId);
        Assert.True(page.HasUnsavedChanges);

        page.SaveHandler = _ => { page.SetEditState(PageEditState.Clean); return ValueTask.FromResult(true); };
        var switched = await service.SwitchAsync(next);
        Assert.Equal(HostSessions.SessionSwitchStatus.Switched, switched.Status);
        Assert.Equal("subject-next-002", sessions.Current.Principal!.SubjectId);
        Assert.False(page.HasUnsavedChanges);
    }

    [Fact]
    public async Task R2_RegisterOpen_DoesNotBlockWhileAClosePromptHoldsTheAsyncFlow()
    {
        var sessions = new RuntimeSessionManager();
        var principal = S4Harness.NeutralPrincipal();
        sessions.Begin(principal);
        var tabs = new HostTabManager();
        var firstPage = new FakePluginPage(Main, editState: PageEditState.Dirty);
        var first = new PluginHostPageAdapter(firstPage, "1.0.0", sessions.CaptureBinding(), principal.SubjectDigest, sessions, identityFingerprint: principal.IdentityFingerprint);
        Assert.Equal(HostPageOpenResult.Opened, tabs.RegisterOpen(first));

        var prompt = new TaskCompletionSource<CloseDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        tabs.ClosePrompt = _ => prompt.Task;
        var closeTask = tabs.TryCloseAsync(first);
        await Task.Delay(50);
        Assert.False(closeTask.IsCompleted, "the close must still be waiting for the prompt");

        var secondPage = new FakePluginPage(PageKey.Create(S3Lab.PluginId, "other"), editState: PageEditState.Clean);
        var second = new PluginHostPageAdapter(secondPage, "1.0.0", sessions.CaptureBinding(), principal.SubjectDigest, sessions, identityFingerprint: principal.IdentityFingerprint);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var registered = tabs.RegisterOpen(second);
        stopwatch.Stop();

        Assert.Equal(HostPageOpenResult.Opened, registered);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"RegisterOpen blocked for {stopwatch.Elapsed}");

        prompt.SetResult(CloseDecision.Cancel);
        Assert.False(await closeTask);
        Assert.Equal(2, tabs.Documents.Count);
    }

    [Fact]
    public async Task R2_RollbackOpen_WithdrawsTheProvisionalPageAndReleasesItOnce()
    {
        var sessions = new RuntimeSessionManager();
        var principal = S4Harness.NeutralPrincipal();
        sessions.Begin(principal);
        var tabs = new HostTabManager();
        var page = new FakePluginPage(Main);
        var adapter = new PluginHostPageAdapter(page, "1.0.0", sessions.CaptureBinding(), principal.SubjectDigest, sessions, identityFingerprint: principal.IdentityFingerprint);
        Assert.Equal(HostPageOpenResult.Opened, tabs.RegisterOpen(adapter));
        Assert.True(await tabs.RollbackOpenAsync(adapter));
        Assert.Empty(tabs.Documents);
        Assert.Equal(1, page.ReleaseCalls);
        Assert.False(await tabs.RollbackOpenAsync(adapter));
    }

    private sealed class HookAuditSink(Func<AuditRecord, ValueTask>? hook) : IAuditSink
    {
        public List<AuditRecord> Records { get; } = [];

        public async ValueTask<AuditWriteResult> AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            if (hook is not null)
                await hook(record);
            Records.Add(record.WithChain(Records.Count == 0 ? string.Empty : Records[^1].RecordHash));
            return AuditWriteResult.Ok;
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
