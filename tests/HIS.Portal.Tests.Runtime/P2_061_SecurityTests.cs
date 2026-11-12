using Xunit;
using HIS.Portal.Runtime.Security;
using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Capabilities;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Tests.Runtime;

/// <summary>Deterministic clock for TTL tests.</summary>
public sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan delta) => _now += delta;
}

public sealed class StubPolicySource(SitePolicyEvaluation evaluation) : ISitePolicySource
{
    public ValueTask<SitePolicyEvaluation> LoadAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(evaluation);
}

public sealed class StubAuditSink(AuditWriteResult result) : IAuditSink
{
    public int Calls { get; private set; }

    public List<AuditRecord> Records { get; } = [];

    public ValueTask<AuditWriteResult> AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
    {
        Calls++;
        Records.Add(record);
        return ValueTask.FromResult(result);
    }
}

/// <summary>
/// P2-061: four independent permission layers, mandatory audit, approvals and the bound capability
/// proxy. All data is neutral; no production policy or trust is involved.
/// </summary>
public sealed class P2_061_SecurityTests
{
    private static readonly PluginId Neutral = new(S3Lab.PluginId);
    private static readonly PluginId Other = new(S3Lab.OtherPluginId);

    private static RouteSecurityRequest Request(VerifiedLoadMaterial? material, string? currentCommitted = S3Lab.V1Version) =>
        new(Neutral, "main", S3Lab.V1Version, material, currentCommitted, false, null, null);

    private static async Task<(S4Harness Harness, VerifiedLoadMaterial Material, PluginSecurityService Security, InMemoryAuditSink Audit)> CreateAsync(
        string name,
        SitePolicy? policy = null,
        RuntimeSessionManager? sessions = null,
        IReadOnlyList<string>? capabilities = null)
    {
        var harness = await S4Harness.StartAsync(name, policy, capabilities: capabilities);
        var material = harness.Registry.TryGetMaterial(Neutral);
        Assert.NotNull(material);
        var audit = new InMemoryAuditSink();
        var security = new PluginSecurityService(
            new NeutralSitePolicySource(policy ?? S4Harness.CreatePolicy()),
            audit,
            sessions ?? harness.Sessions);
        return (harness, material!, security, audit);
    }

    [Fact]
    public async Task P2_061_Layer1_PublisherTrustMissing_DeniedAndAudited()
    {
        var (harness, _, security, audit) = await CreateAsync("s4-061-layer1");
        await using var _ = harness;

        var missing = await security.CheckRouteAsync(Request(null), "corr-layer1-missing");
        Assert.False(missing.Allowed);
        Assert.Equal(SecurityLayer.PublisherTrust, missing.Layer);
        Assert.Equal(S4ReasonCodes.TrustEvidenceMissing, missing.ReasonCode);

        Assert.Single(audit.Records);
        Assert.Equal(S4AuditDecisions.Deny, audit.Records[0].Decision);
        Assert.Equal(S4ReasonCodes.TrustEvidenceMissing, audit.Records[0].ReasonCode);
        Assert.NotNull(missing.AuditId);
    }

    [Fact]
    public async Task P2_061_Layer2_InstallationMissingRuleVersionOrDowngrade_Denied()
    {
        var (harness, material, _, _) = await CreateAsync(
            "s4-061-layer2",
            S4Harness.CreatePolicy(installation: [new SiteInstallationRule("sample.absent", "*")]));
        await using var __ = harness;
        var security = new PluginSecurityService(
            new NeutralSitePolicySource(S4Harness.CreatePolicy(installation: [new SiteInstallationRule("sample.absent", "*")])),
            new InMemoryAuditSink(),
            harness.Sessions);

        var notApproved = await security.CheckRouteAsync(Request(material), "corr-layer2");
        Assert.Equal(S4ReasonCodes.InstallationNotApproved, notApproved.ReasonCode);
        Assert.Equal(SecurityLayer.InstallationApproval, notApproved.Layer);

        var wrongVersion = new PluginSecurityService(
            new NeutralSitePolicySource(S4Harness.CreatePolicy(installation: [new SiteInstallationRule(S3Lab.PluginId, "[9.0.0,10.0.0)")])),
            new InMemoryAuditSink(),
            harness.Sessions);
        Assert.Equal(
            S4ReasonCodes.VersionNotApproved,
            (await wrongVersion.CheckRouteAsync(Request(material), "corr-layer2b")).ReasonCode);

        var downgrade = await security.CheckRouteAsync(Request(material, currentCommitted: "2.0.0"), "corr-layer2c");
        // The absent installation rule wins before the downgrade rule, so evaluate the downgrade with
        // the default (approving) installation policy and an already committed 2.0.0.
        var downgradeSecurity = new PluginSecurityService(
            new NeutralSitePolicySource(S4Harness.CreatePolicy()),
            new InMemoryAuditSink(),
            harness.Sessions);
        var downgradeDecision = await downgradeSecurity.CheckRouteAsync(
            Request(material, currentCommitted: "2.0.0"),
            "corr-layer2d");
        Assert.Equal(S4ReasonCodes.DowngradeNotApproved, downgradeDecision.ReasonCode);
        Assert.False(downgrade.Allowed);
    }

    [Fact]
    public async Task P2_061_Layer4_RouteRequirementMissingAndPermissionDenied_Denied()
    {
        var (harness, material, security, _) = await CreateAsync(
            "s4-061-layer4",
            S4Harness.CreatePolicy(routes: []));
        await using var __ = harness;

        var missing = await security.CheckRouteAsync(Request(material), "corr-layer4-missing");
        Assert.Equal(S4ReasonCodes.RouteRequirementMissing, missing.ReasonCode);
        Assert.Equal(SecurityLayer.UserPermission, missing.Layer);

        var restrictedSessions = new RuntimeSessionManager();
        restrictedSessions.Begin(S4Harness.NeutralPrincipal() with
        {
            ApprovedScopes = new HashSet<string>(StringComparer.Ordinal),
        });
        var restrictedSecurity = new PluginSecurityService(
            new NeutralSitePolicySource(S4Harness.CreatePolicy()),
            new InMemoryAuditSink(),
            restrictedSessions);
        var denied = await restrictedSecurity.CheckRouteAsync(
            new RouteSecurityRequest(Neutral, "main", S3Lab.V1Version, material, S3Lab.V1Version, false, null, null),
            "corr-layer4-perm");
        Assert.Equal(S4ReasonCodes.PermissionDenied, denied.ReasonCode);
        Assert.Equal(SecurityLayer.UserPermission, denied.Layer);
    }

    [Fact]
    public async Task P2_061_JobTitleAndResourceScope_AreIndependentUserConstraints()
    {
        var (harness, material, _, _) = await CreateAsync("s4-061-job");
        await using var __ = harness;

        var sessions = new RuntimeSessionManager();
        sessions.Begin(S4Harness.NeutralPrincipal() with { JobTitles = ["neutral.tester"] });
        var policy = S4Harness.CreatePolicy(routes:
        [
            new SiteRouteRequirement(S3Lab.PluginId, "main", ["sample.neutral.open"], ["senior.doctor"], "scope.ward"),
        ]);
        var security = new PluginSecurityService(new NeutralSitePolicySource(policy), new InMemoryAuditSink(), sessions);

        var jobDenied = await security.CheckRouteAsync(Request(material), "corr-job");
        Assert.Equal(S4ReasonCodes.JobTitleDenied, jobDenied.ReasonCode);
        Assert.Equal(SecurityLayer.UserPermission, jobDenied.Layer);

        var scopePolicy = S4Harness.CreatePolicy(routes:
        [
            new SiteRouteRequirement(S3Lab.PluginId, "main", ["sample.neutral.open"], ["neutral.tester"], "scope.ward"),
        ]);
        var scopeSecurity = new PluginSecurityService(new NeutralSitePolicySource(scopePolicy), new InMemoryAuditSink(), sessions);
        var scopeDenied = await scopeSecurity.CheckRouteAsync(Request(material), "corr-scope");
        Assert.Equal(S4ReasonCodes.ResourceScopeDenied, scopeDenied.ReasonCode);
        Assert.Equal(SecurityLayer.UserPermission, scopeDenied.Layer);
    }

    [Theory]
    [InlineData(SitePolicyStatus.Missing, S4ReasonCodes.PolicyMissing)]
    [InlineData(SitePolicyStatus.Expired, S4ReasonCodes.PolicyExpired)]
    [InlineData(SitePolicyStatus.SequenceRegression, S4ReasonCodes.PolicySequenceRegression)]
    [InlineData(SitePolicyStatus.Unverified, S4ReasonCodes.PolicyInvalid)]
    public async Task P2_061_PolicyMissingExpiredRollbackOrUnverified_Denied(
        SitePolicyStatus status,
        string expectedReason)
    {
        var (harness, material, _, _) = await CreateAsync("s4-061-policy-" + status);
        await using var __ = harness;
        var security = new PluginSecurityService(
            new StubPolicySource(SitePolicyEvaluation.Reject(status, expectedReason)),
            new InMemoryAuditSink(),
            harness.Sessions);

        var decision = await security.CheckRouteAsync(Request(material), "corr-policy");
        Assert.False(decision.Allowed);
        Assert.Equal(expectedReason, decision.ReasonCode);
        Assert.Equal(SecurityLayer.InstallationApproval, decision.Layer);
    }

    [Fact]
    public async Task P2_061_AuditFailureOrTimeout_NeverAllows_AndCreatesNoApproval()
    {
        var (harness, material, _, _) = await CreateAsync("s4-061-audit");
        await using var __ = harness;

        foreach (var failure in new[]
                 {
                     AuditWriteResult.Failed("disk full"),
                     AuditWriteResult.Timeout("unknown"),
                     AuditWriteResult.Unavailable("denied"),
                 })
        {
            var audit = new StubAuditSink(failure);
            var security = new PluginSecurityService(
                new NeutralSitePolicySource(S4Harness.CreatePolicy()),
                audit,
                harness.Sessions);

            var decision = await security.CheckRouteAsync(Request(material), "corr-audit");
            Assert.False(decision.Allowed);
            Assert.Equal(SecurityLayer.Audit, decision.Layer);
            Assert.Null(decision.AuditId);
            Assert.Equal(1, audit.Calls);

            var approvals = new ApprovalService(audit, harness.Sessions, auditTimeout: TimeSpan.FromMilliseconds(50));
            var result = await approvals.RequestAsync(
                new ApprovalRequest("中性审批", ["neutral.tester"], "neutral.operation", TimeSpan.FromMinutes(1)));
            Assert.Equal(ApprovalState.Denied, result.State);
            Assert.Null(result.AuditId);
            Assert.Empty(approvals.Records);
        }
    }

    [Fact]
    public async Task P2_061_Capability_UnrequestedDenied_RequestedAndGrantedAllowed_UserConstraintTightens()
    {
        var (harness, unrequestedMaterial, security, _) = await CreateAsync("s4-061-capability");
        await using var __ = harness;

        var unrequested = await security.CheckCapabilityAsync(
            new CapabilitySecurityRequest(Neutral, S3Lab.V1Version, unrequestedMaterial, "notifications.publish", "resource:neutral"),
            "corr-cap-1");
        Assert.Equal(S4ReasonCodes.CapabilityNotRequested, unrequested.ReasonCode);
        Assert.Equal(SecurityLayer.PlatformCapability, unrequested.Layer);

        var (grantedHarness, grantedMaterial, _, _) = await CreateAsync(
            "s4-061-capability-granted",
            capabilities: ["notifications.publish"],
            policy: S4Harness.CreatePolicy());
        await using var ___ = grantedHarness;

        var grantedSecurity = new PluginSecurityService(
            new NeutralSitePolicySource(S4Harness.CreatePolicy()),
            new InMemoryAuditSink(),
            grantedHarness.Sessions);
        var allowed = await grantedSecurity.CheckCapabilityAsync(
            new CapabilitySecurityRequest(Neutral, S3Lab.V1Version, grantedMaterial, "notifications.publish", "resource:neutral"),
            "corr-cap-2");
        Assert.True(allowed.Allowed, allowed.ReasonCode);

        // An extra permission can only tighten; it is checked against the same approved scopes.
        var tightened = await grantedSecurity.CheckCapabilityAsync(
            new CapabilitySecurityRequest(Neutral, S3Lab.V1Version, grantedMaterial, "notifications.publish", "resource:neutral", "sample.neutral.manage.missing"),
            "corr-cap-3");
        Assert.False(tightened.Allowed);
        Assert.Equal(S4ReasonCodes.PermissionDenied, tightened.ReasonCode);
        Assert.Equal(SecurityLayer.UserPermission, tightened.Layer);
    }

    [Fact]
    public async Task P2_061_CrossPlugin_RequiresDeclarationAndExplicitGrant()
    {
        var lab = await S3Lab.GetAsync();
        var targetPackage = await lab.BuildPackageForPluginAsync(S3Lab.OtherPluginId, "1.0.0", acceptsExternalOpen: true);
        var target = await lab.SeedAsync("s4-061-cross-target", targetPackage, pluginId: S3Lab.OtherPluginId);
        var targetMaterial = (await target.CreateProvider().ResolveAsync(Other)).Material;
        Assert.NotNull(targetMaterial);
        Assert.Contains("acceptsExternalOpen", targetMaterial!.ManifestJson, StringComparison.Ordinal);

        var sourceId = new PluginId(S3Lab.PluginId);
        var sourcePackage = await lab.BuildPackageForPluginAsync(
            sourceId.Value,
            "1.0.0",
            capabilities: [$"navigation.openExternal:{S3Lab.OtherPluginId}"]);
        var source = await lab.SeedAsync("s4-061-cross-source", sourcePackage, pluginId: sourceId.Value);
        var sourceMaterial = (await source.CreateProvider().ResolveAsync(sourceId)).Material;
        Assert.NotNull(sourceMaterial);

        var sessions = new RuntimeSessionManager();
        sessions.Begin(S4Harness.NeutralPrincipal(null, "sample.other.open", "sample.neutral.open"));
        var policy = S4Harness.CreatePolicy(
            installation:
            [
                new SiteInstallationRule(S3Lab.OtherPluginId, "[0.0.0,999.0.0)"),
                new SiteInstallationRule(sourceId.Value, "[0.0.0,999.0.0)"),
            ],
            routes: [new SiteRouteRequirement(S3Lab.OtherPluginId, "main", ["sample.other.open"])],
            grants: new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
            {
                [sourceId.Value] = new HashSet<string>(StringComparer.Ordinal)
                {
                    $"navigation.openExternal:{S3Lab.OtherPluginId}",
                },
            });

        var crossRequest = new RouteSecurityRequest(
            Other,
            "main",
            "1.0.0",
            targetMaterial,
            "1.0.0",
            IsCrossPlugin: true,
            SourcePluginId: sourceId,
            SourceMaterial: sourceMaterial);

        var security = new PluginSecurityService(new NeutralSitePolicySource(policy), new InMemoryAuditSink(), sessions);
        var allowed = await security.CheckRouteAsync(crossRequest, "corr-cross-ok");
        Assert.True(allowed.Allowed, allowed.ReasonCode);

        var noGrantPolicy = S4Harness.CreatePolicy(
            installation:
            [
                new SiteInstallationRule(S3Lab.OtherPluginId, "[0.0.0,999.0.0)"),
                new SiteInstallationRule(sourceId.Value, "[0.0.0,999.0.0)"),
            ],
            routes: [new SiteRouteRequirement(S3Lab.OtherPluginId, "main", ["sample.other.open"])],
            grants: new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal));
        var noGrant = new PluginSecurityService(new NeutralSitePolicySource(noGrantPolicy), new InMemoryAuditSink(), sessions);
        Assert.Equal(
            S4ReasonCodes.ExternalOpenNotGranted,
            (await noGrant.CheckRouteAsync(crossRequest, "corr-cross-nogrant")).ReasonCode);

        var noSource = await security.CheckRouteAsync(crossRequest with { SourcePluginId = null }, "corr-cross-nosource");
        Assert.Equal(S4ReasonCodes.ExternalSourceMissing, noSource.ReasonCode);

        // A target whose manifest does not declare acceptsExternalOpen can never be opened externally.
        var closedTargetPackage = await lab.BuildPackageForPluginAsync(S3Lab.PluginId, "1.0.0", acceptsExternalOpen: false);
        var closedTarget = await lab.SeedAsync("s4-061-cross-closed", closedTargetPackage, pluginId: S3Lab.PluginId);
        var closedMaterial = (await closedTarget.CreateProvider().ResolveAsync(Neutral)).Material;
        var closed = await security.CheckRouteAsync(
            crossRequest with { PluginId = Neutral, Material = closedMaterial },
            "corr-cross-closed");
        Assert.Equal(S4ReasonCodes.ExternalOpenNotDeclared, closed.ReasonCode);
        Assert.Equal(SecurityLayer.PlatformCapability, closed.Layer);
    }

    [Fact]
    public async Task P2_061_PermissionRevokedAfterReauthentication_IsDeniedOnTheNextCall()
    {
        var policy = S4Harness.CreatePolicy(
            grants: new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
            {
                [S3Lab.PluginId] = new HashSet<string>(StringComparer.Ordinal) { "notifications.publish" },
            },
            permissionRequirements: new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>>(StringComparer.Ordinal)
            {
                [S3Lab.PluginId] = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                {
                    ["notifications.publish"] = ["sample.neutral.manage"],
                },
            });
        await using var harness = await S4Harness.StartAsync(
            "s4-061-revocation",
            policy,
            capabilities: ["notifications.publish"]);
        Assert.True(harness.Runtime.TryGetInstanceBinding(Neutral, out var binding));
        var proxy = new RuntimeCapabilityPort(harness.Security, harness.Runtime, binding, harness.Registry.TryGetMaterial(Neutral));

        var before = await proxy.InvokeAsync(new AuthorizationRequest("notifications.publish", "resource:neutral"));
        Assert.True(before.Allowed, before.ReasonCode);

        // Re-authenticate the same identity with the management scope withdrawn.
        Assert.True(harness.Sessions.Expire());
        Assert.True(harness.Sessions.BeginReauthentication());
        var reduced = S4Harness.NeutralPrincipal() with
        {
            ApprovedScopes = new HashSet<string>(StringComparer.Ordinal) { "sample.neutral.open" },
        };
        var reauth = harness.Sessions.CompleteReauthentication(reduced);
        Assert.Equal(ReauthenticationStatus.Completed, reauth.Status);

        var after = await proxy.InvokeAsync(new AuthorizationRequest("notifications.publish", "resource:neutral"));
        Assert.False(after.Allowed);
        Assert.Equal(S4ReasonCodes.PermissionDenied, after.ReasonCode);
    }

    [Fact]
    public async Task P2_061_CapabilityProxy_RejectsStaleAndDisposedHandles()
    {
        await using var harness = await S4Harness.StartAsync("s4-061-proxy");
        Assert.True(harness.Runtime.TryGetInstanceBinding(Neutral, out var binding));
        var proxy = new RuntimeCapabilityPort(harness.Security, harness.Runtime, binding, harness.Registry.TryGetMaterial(Neutral));

        proxy.Dispose();
        var disposed = await proxy.InvokeAsync(new AuthorizationRequest("notifications.publish", "resource:neutral"));
        Assert.False(disposed.Allowed);
        Assert.Equal(S4ReasonCodes.CapabilityHandleDisposed, disposed.ReasonCode);

        var staleBinding = binding with { Generation = binding.Generation + 7 };
        var stale = new RuntimeCapabilityPort(harness.Security, harness.Runtime, staleBinding, harness.Registry.TryGetMaterial(Neutral));
        var staleResult = await stale.InvokeAsync(new AuthorizationRequest("notifications.publish", "resource:neutral"));
        Assert.False(staleResult.Allowed);
        Assert.Equal(S4ReasonCodes.StaleCapabilityHandle, staleResult.ReasonCode);
    }

    [Fact]
    public async Task P2_061_Approval_ExpiryTamperReplayAndWithdraw_AreEnforced()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var sessions = new RuntimeSessionManager(time);
        var principal = S4Harness.NeutralPrincipal();
        sessions.Begin(principal);
        var audit = new InMemoryAuditSink();
        var approvals = new ApprovalService(audit, sessions, time, maxTtl: TimeSpan.FromMinutes(5));

        var requested = await approvals.RequestAsync(
            new ApprovalRequest("中性审批", ["neutral.tester"], "neutral.operation", TimeSpan.FromMinutes(1)));
        Assert.Equal(ApprovalState.Approved, requested.State);
        var id = Assert.Single(approvals.Records).ApprovalId;
        Assert.True(await approvals.ResolveAsync(id, approved: true, "approver-neutral-1"));

        var tampered = await approvals.ConsumeAsync(id, principal, "neutral.operation", "different-resource");
        Assert.False(tampered.Allowed);
        Assert.Equal(S4ReasonCodes.ApprovalBindingMismatch, tampered.ReasonCode);

        var consumed = await approvals.ConsumeAsync(id, principal, "neutral.operation", "中性审批");
        Assert.True(consumed.Allowed, consumed.ReasonCode);

        var replay = await approvals.ConsumeAsync(id, principal, "neutral.operation", "中性审批");
        Assert.False(replay.Allowed);
        Assert.Equal(S4ReasonCodes.ApprovalAlreadyConsumed, replay.ReasonCode);

        var expiring = await approvals.RequestAsync(
            new ApprovalRequest("中性审批2", ["neutral.tester"], "neutral.operation2", TimeSpan.FromMinutes(1)));
        Assert.Equal(ApprovalState.Approved, expiring.State);
        var expiringId = approvals.Records.Single(record => record.Reason == "中性审批2").ApprovalId;
        Assert.True(await approvals.ResolveAsync(expiringId, approved: true, "approver-neutral-1"));
        time.Advance(TimeSpan.FromMinutes(2));
        var expired = await approvals.ConsumeAsync(expiringId, principal, "neutral.operation2", "中性审批2");
        Assert.False(expired.Allowed);
        Assert.Equal(S4ReasonCodes.ApprovalExpired, expired.ReasonCode);

        var withdrawn = await approvals.RequestAsync(
            new ApprovalRequest("中性审批3", ["neutral.tester"], "neutral.operation3", TimeSpan.FromMinutes(1)));
        Assert.Equal(ApprovalState.Approved, withdrawn.State);
        var withdrawnId = approvals.Records.Single(record => record.Reason == "中性审批3").ApprovalId;
        Assert.True(approvals.Withdraw(withdrawnId));
        var cancelled = await approvals.ConsumeAsync(withdrawnId, principal, "neutral.operation3", "中性审批3");
        Assert.False(cancelled.Allowed);
        Assert.Equal(S4ReasonCodes.ApprovalNotApproved, cancelled.ReasonCode);
    }

    [Fact]
    public async Task P2_061_JsonlAudit_UsesOpaqueResourceAndHashChain_WithoutSensitiveData()
    {
        var lab = await S3Lab.GetAsync();
        var directory = Path.Combine(lab.NewCase("s4-061-audit-jsonl"), "audit");
        using var sink = new JsonlAuditSink(directory);
        var sensitive = "patient=TEST-123&token=SHOULD-NOT-LEAK&routeParam=secret";

        var result = await sink.AppendAsync(new AuditRecord
        {
            AuditId = "audit-1",
            TimestampUtc = DateTimeOffset.UtcNow,
            CorrelationId = "corr-1",
            SessionIdHash = "session-hash",
            UserIdHash = "user-hash",
            PluginId = S3Lab.PluginId,
            PluginVersion = S3Lab.V1Version,
            Capability = "notifications.publish",
            Resource = AuditHash.OpaqueResource(sensitive),
            Decision = S4AuditDecisions.Allow,
            ReasonCode = string.Empty,
            ActorType = S4AuditActorTypes.User,
        });

        Assert.True(result.Written);
        var text = File.ReadAllText(sink.CurrentPath);
        Assert.DoesNotContain("TEST-123", text, StringComparison.Ordinal);
        Assert.DoesNotContain("SHOULD-NOT-LEAK", text, StringComparison.Ordinal);
        Assert.DoesNotContain("routeParam", text, StringComparison.Ordinal);
        Assert.Contains("resource:sha256:", text, StringComparison.Ordinal);

        var records = sink.ReadAll();
        Assert.Single(records);
        Assert.Equal(-1, JsonlAuditSink.VerifyChain(records));
        await Task.CompletedTask;
    }
}
