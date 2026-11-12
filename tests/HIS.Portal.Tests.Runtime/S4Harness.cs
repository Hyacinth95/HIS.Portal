using HIS.Portal.Host.Navigation;
using Xunit;
using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Leases;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.Runtime.Routing;
using HIS.Portal.Runtime.Security;
using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Tests.Runtime;

/// <summary>
/// Deterministic S4 harness: a real signed/committed/started neutral plugin, a proven store
/// authority lease, a neutral (test-only) site policy, an in-memory audit sink and the real
/// gate/lease/commit-boundary components. No production trust or permissive fallback is involved.
/// </summary>
public sealed class S4Harness : IAsyncDisposable
{
    public static readonly PluginId Plugin = new(S3Lab.PluginId);

    private S4Harness(
        CommittedCase committed,
        StoreAuthorityLease authorityLease,
        AuthorityStateReader authority,
        RuntimeSessionManager sessions,
        PluginLeaseService leases,
        PluginInstanceRegistry registry,
        PluginSecurityService security,
        RouteGate gate,
        RouteCommitBoundary boundary,
        InMemoryAuditSink audit,
        PluginRuntime runtime,
        PluginStopCoordinator coordinator)
    {
        Committed = committed;
        AuthorityLease = authorityLease;
        Authority = authority;
        Sessions = sessions;
        Leases = leases;
        Registry = registry;
        Security = security;
        Gate = gate;
        Boundary = boundary;
        Audit = audit;
        Runtime = runtime;
        Coordinator = coordinator;
    }

    public CommittedCase Committed { get; }

    public StoreAuthorityLease AuthorityLease { get; private set; }

    public AuthorityStateReader Authority { get; private set; }

    public RuntimeSessionManager Sessions { get; }

    public PluginLeaseService Leases { get; }

    public PluginInstanceRegistry Registry { get; }

    public PluginSecurityService Security { get; }

    public RouteGate Gate { get; private set; }

    public RouteCommitBoundary Boundary { get; private set; }

    public InMemoryAuditSink Audit { get; }

    public PluginRuntime Runtime { get; }

    public PluginStopCoordinator Coordinator { get; }

    /// <summary>A tab manager bound to this harness (tests that need real tab policy use it).</summary>
    public HostTabManager Tabs { get; } = new();

    public PluginInstanceBinding Binding { get; private set; }

    public static SessionPrincipal NeutralPrincipal(string? displayName = null, params string[] extraScopes) =>
        new()
        {
            SubjectId = "subject-neutral-001",
            OrganizationId = "org-neutral",
            DepartmentId = "dept-neutral",
            DisplayName = displayName ?? "中性测试用户",
            JobTitles = ["neutral.tester"],
            ApprovedScopes = new HashSet<string>(
                new[] { "sample.neutral.open", "sample.neutral.manage" }.Concat(extraScopes),
                StringComparer.Ordinal),
            PolicyVersion = "policy-v1",
        };

    public static SitePolicy CreatePolicy(
        IReadOnlyList<SiteRouteRequirement>? routes = null,
        IReadOnlyList<SiteInstallationRule>? installation = null,
        IReadOnlyDictionary<string, IReadOnlySet<string>>? grants = null,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>>? permissionRequirements = null,
        long sequence = 1,
        DateTimeOffset? nextUpdate = null,
        bool allowDowngrade = false)
        => new()
        {
            SchemaVersion = 1,
            Sequence = sequence,
            GeneratedAt = DateTimeOffset.UnixEpoch,
            NextUpdate = nextUpdate,
            PolicyId = "s4-neutral-policy",
            Installation = installation ?? [new SiteInstallationRule(S3Lab.PluginId, "[0.0.0,999.0.0)")],
            AllowDowngrade = allowDowngrade,
            RouteRequirements = routes ?? [new SiteRouteRequirement(S3Lab.PluginId, "main", ["sample.neutral.open"])],
            CapabilityGrants = grants ?? new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
            {
                [S3Lab.PluginId] = new HashSet<string>(StringComparer.Ordinal) { "notifications.publish", "events.publish" },
            },
            CapabilityPermissions = permissionRequirements
                ?? new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>>(StringComparer.Ordinal),
        };

    public static async Task<S4Harness> StartAsync(
        string name,
        SitePolicy? policy = null,
        bool beginSession = true,
        IPluginOccupancyProbe? occupancy = null,
        bool startPlugin = true,
        byte[]? packageBytes = null,
        Func<PluginStateSnapshot, PluginStateSnapshot>? mutateSnapshot = null,
        IReadOnlyList<string>? capabilities = null,
        bool autoStopOnLastPageRelease = false)
    {
        var lab = await S3Lab.GetAsync();
        packageBytes ??= capabilities is null
            ? lab.V1Package
            : await lab.BuildPackageForPluginAsync(S3Lab.PluginId, S3Lab.V1Version, capabilities);
        var committed = await lab.SeedAsync(name, packageBytes, mutateSnapshot: mutateSnapshot);
        if (!StoreAuthorityLease.TryAcquire(committed.StoreRoot, out var lease, out var reason) || lease is null)
            throw new InvalidOperationException("could not acquire the test store authority lease: " + reason);

        var sessions = new RuntimeSessionManager();
        if (beginSession)
            sessions.Begin(NeutralPrincipal());

        var audit = new InMemoryAuditSink();
        var security = new PluginSecurityService(new NeutralSitePolicySource(policy ?? CreatePolicy()), audit, sessions);
        var leases = new PluginLeaseService(occupancy, gateLock: sessions.LinearizationRoot);
        var registry = new PluginInstanceRegistry();
        var authority = new AuthorityStateReader(committed.StoreRoot, lease);
        var gate = new RouteGate(authority, registry, sessions, security, leases);
        var boundary = new RouteCommitBoundary(authority, registry, sessions, leases, security, sessions.LinearizationRoot);
        var runtime = new PluginRuntime(
            committed.CreateProvider(),
            new PluginRuntimeDiagnostics(),
            new PluginRuntimeOptions(),
            sessions)
        {
            AutoStopOnLastPageRelease = autoStopOnLastPageRelease,
        };
        runtime.AttachSecurity(security);
        runtime.AttachInstanceRegistry(registry);
        var coordinator = new PluginStopCoordinator(runtime, leases, registry);

        var harness = new S4Harness(
            committed,
            lease,
            authority,
            sessions,
            leases,
            registry,
            security,
            gate,
            boundary,
            audit,
            runtime,
            coordinator);

        if (startPlugin)
        {
            var started = await runtime.LoadAndStartAsync(Plugin);
            if (!started.Started)
                throw new InvalidOperationException($"neutral plugin did not start: {started.ReasonCode}: {started.Detail}");
        }

        return harness;
    }

    /// <summary>Reads the authoritative snapshot and promotes the started instance to Ready.</summary>
    public async Task<VerifiedRouteState> MarkReadyAsync()
    {
        Assert.True(Runtime.TryGetInstanceBinding(Plugin, out var binding));
        Binding = binding;
        var read = await Authority.ReadAsync(Plugin);
        Assert.True(read.Proven, read.ReasonCode);
        var result = Registry.MarkReady(Plugin, binding, read.State!.Snapshot);
        Assert.True(result.Ready, result.ReasonCode + ": " + result.Detail);
        return read.State!;
    }

    /// <summary>
    /// Releases the shared read ownership so a real writer transaction (e.g. an S5 commit) can run,
    /// then reacquires it and rebuilds the reader/gate/boundary against the new authoritative state.
    /// In production a write while the host owns the store is refused Busy; only the owning host may
    /// deliberately suspend.
    /// </summary>
    public async Task ReacquireAuthorityAsync()
    {
        AuthorityLease.Dispose();
        if (!StoreAuthorityLease.TryAcquire(Committed.StoreRoot, out var lease, out var reason) || lease is null)
            throw new InvalidOperationException("could not reacquire the test store authority lease: " + reason);

        AuthorityLease = lease;
        Authority = new AuthorityStateReader(Committed.StoreRoot, lease);
        Gate = new RouteGate(Authority, Registry, Sessions, Security, Leases);
        Boundary = new RouteCommitBoundary(Authority, Registry, Sessions, Leases, Security);
        await Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await Runtime.DisposeAsync();
        AuthorityLease.Dispose();
    }
}
