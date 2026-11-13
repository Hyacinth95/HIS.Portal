using HIS.Portal.Host.Bootstrap;
using HIS.Portal.Host.Diagnostics;
using HIS.Portal.Host.Navigation;
using HIS.Portal.Host.Security;
using HIS.Portal.Packaging;
using HIS.Portal.Packaging.Trust;
using HIS.Portal.Runtime.Leases;
using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.Runtime.Loading;
using HIS.Portal.Runtime.Routing;
using HIS.Portal.Runtime.Security;
using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Manifest;
using HIS.Portal.SDK.Routing;
using HIS.Portal.SDK.Sessions;
using HIS.Portal.State;
using HIS.Portal.Updater.Loading;
using HIS.Portal.Updater.Updates;

namespace HIS.Portal.Host.Updates;

/// <summary>
/// Explicit non-production S5 composition root. It is created only when the command line names a
/// local store, a test trust directory and a site-policy file under <c>--nonproduction-lab</c>.
/// Production has no such switch and never gets a permissive policy verifier.
/// </summary>
public sealed class HostS5Composition : IAsyncDisposable
{
    private readonly JsonlAuditSink _audit;
    private readonly object _loginSync = new();
    private Task _loginRecovery = Task.CompletedTask;
    private bool _awaitingRecoveryPending;
    private bool _loginRecoveryRunning;
    private bool _loginRecoveryRequested;

    /// <summary>Last background login-recovery results (diagnostic/test visibility).</summary>
    public IReadOnlyList<PluginRecoveryResult> LastLoginRecoveryResults { get; private set; } = [];
    private (string Package, string Version)? _queuedUpdate;
    private int _disposed;

    private HostS5Composition(
        HostOptions options,
        HostDiagnostics diagnostics,
        HostSecurityComposition security,
        PluginRuntime runtime,
        HostUpdateHost updateHost,
        PluginUpdater updater,
        RecoveryRunner recovery,
        JsonlAuditSink audit,
        string policyPath,
        string trustDirectory)
    {
        Options = options;
        Diagnostics = diagnostics;
        Security = security;
        Runtime = runtime;
        UpdateHost = updateHost;
        Updater = updater;
        Recovery = recovery;
        _audit = audit;
        PolicyPath = policyPath;
        TrustDirectory = trustDirectory;
        Security.Sessions.Changed += OnSessionChanged;
    }

    public HostOptions Options { get; }

    public HostDiagnostics Diagnostics { get; }

    public HostSecurityComposition Security { get; }

    public PluginRuntime Runtime { get; }

    public HostUpdateHost UpdateHost { get; }
    public PluginUpdater Updater { get; }

    public RecoveryRunner Recovery { get; }

    public string PolicyPath { get; }

    public string TrustDirectory { get; }

    public string AuditDirectory => _audit.DirectoryPath;

    public static bool IsRequested(HostOptions options) => options.EnablePluginUpdates;

    public static HostS5Composition? TryCreate(
        HostOptions options,
        HostDiagnostics diagnostics,
        HostTabManager tabs,
        out string error)
    {
        error = string.Empty;
        if (!options.NonProductionLab)
        {
            error = "S5 composition requires --nonproduction-lab";
            return null;
        }

        if (string.IsNullOrWhiteSpace(options.StoreRoot)
            || string.IsNullOrWhiteSpace(options.TrustDirectory)
            || string.IsNullOrWhiteSpace(options.PolicyFile))
        {
            error = "S5 composition requires --store-root, --trust-dir and --policy-file";
            return null;
        }

        if (!Directory.Exists(options.TrustDirectory))
        {
            error = "trust directory does not exist: " + options.TrustDirectory;
            return null;
        }

        if (!File.Exists(options.PolicyFile))
        {
            error = "site policy file does not exist: " + options.PolicyFile;
            return null;
        }

        try
        {
            Directory.CreateDirectory(options.StoreRoot);
            var time = new SystemTimeProvider();
            var files = new TrustMaterialFiles(
                Path.Combine(options.TrustDirectory, "trust-anchors.json"),
                Path.Combine(options.TrustDirectory, "trust.json"),
                Path.Combine(options.TrustDirectory, "trust.cms"),
                Path.Combine(options.TrustDirectory, "revocation.json"),
                Path.Combine(options.TrustDirectory, "revocation.cms"));
            var trust = TrustMaterialLoader.Load(files, time);
            var policy = new FileSitePolicySource(
                options.PolicyFile,
                // This verifier exists only under the explicit non-production lab switch and only for
                // the operator-supplied policy file. It is not a production trust path and is logged.
                bytes => options.NonProductionLab && bytes.Length > 0);
            var policyEvaluation = policy.LoadAsync().AsTask().GetAwaiter().GetResult();
            if (!policyEvaluation.Valid || policyEvaluation.Policy is null)
            {
                error = "the non-production site policy is not valid: " + (policyEvaluation.ReasonCode ?? "unknown");
                return null;
            }

            var installPolicy = new PolicyBackedInstallPolicy(policyEvaluation.Policy);
            var audit = new JsonlAuditSink(Path.Combine(options.DiagnosticsDirectory, "audit-s5"));
            var occupancy = new HostPluginOccupancyProbe(tabs, pluginId => false);

            var security = HostSecurityComposition.TryCreate(
                options.StoreRoot,
                policy,
                audit,
                occupancy,
                diagnostics,
                out var securityError);
            if (security is null)
            {
                audit.Dispose();
                error = "S4 composition failed: " + securityError;
                return null;
            }

            var provider = new CommittedPackageMaterialProvider(
                options.StoreRoot,
                trust,
                time,
                new InMemoryClockHighWater(),
                installPolicy,
                HostCompatibility.S1TestHost);
            var runtime = new PluginRuntime(
                provider,
                new PluginRuntimeDiagnostics(),
                new PluginRuntimeOptions(),
                security.Sessions)
            {
                AutoStopOnLastPageRelease = false,
                RequireP5PublicationToken = true,
            };
            S5FinalAdmissionWiring.Wire(security, runtime);
            var trialHost = new PluginTrialHost();
            var updateHost = new HostUpdateHost(security, runtime, provider, trialHost, policy, diagnostics);
            var updater = new PluginUpdater(
                options.StoreRoot,
                updateHost,
                new PackageVerifier(trust, time, new InMemoryClockHighWater(), installPolicy, host: HostCompatibility.S1TestHost),
                time,
                new DependencyRevalidator(options.StoreRoot),
                new UpdateFileStore(options.StoreRoot, new PackageVerifier(trust, time, new InMemoryClockHighWater(), installPolicy, host: HostCompatibility.S1TestHost), sourcePolicy: UpdateSourcePolicy.NonProductionLocal),
                log: (category, message) => diagnostics.Record(category, message));
            var recovery = new RecoveryRunner(options.StoreRoot, updater, (category, message) => diagnostics.Record(category, message));

            var composition = new HostS5Composition(
                options,
                diagnostics,
                security,
                runtime,
                updateHost,
                updater,
                recovery,
                audit,
                options.PolicyFile,
                options.TrustDirectory);
            diagnostics.Record("s5", "S5 non-production composition created (explicit signed-neutral lab).");
            diagnostics.Record("s5", "policy verifier is the explicit non-production lab verifier");
            updateHost.AwaitingSessionPersisted += composition.OnAwaitingSessionPersisted;
            updater.OperationCompleted += composition.OnUpdateCompleted;
            return composition;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            diagnostics.Record("s5", "S5 composition failed: " + error);
            return null;
        }
    }

    /// <summary>Runs the startup R1/R2/R3 recovery for every initialized plugin; failures are isolated.</summary>
    public async ValueTask<RecoveryReport> RecoverAsync(CancellationToken cancellationToken = default)
    {
        await WaitForLoginRecoveryAsync().ConfigureAwait(false);
        var report = await Recovery.RecoverAllAsync(cancellationToken).ConfigureAwait(false);
        Diagnostics.Record("s5", $"startup recovery: {report.Results.Count} plugin(s), {report.Failed} failure(s)");
        return report;
    }

    /// <summary>Deterministically resumes every plugin waiting for the current session.</summary>
    public async ValueTask<IReadOnlyList<PluginRecoveryResult>> ResumeAwaitingAsync(CancellationToken cancellationToken = default)
    {
        await WaitForLoginRecoveryAsync().ConfigureAwait(false);
        return await Recovery.ResumeAllAwaitingAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Ordinary non-production entry: queue a signed local package and let the normal authenticated
    /// session event run the real composition. It is independent of scenario/fault hooks.
    /// </summary>
    public void QueueUpdate(string package, string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(package);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        lock (_loginSync)
            _queuedUpdate = (package, version);
    }

    private async ValueTask ApplyQueuedUpdateAsync()
    {
        (string Package, string Version)? queued;
        lock (_loginSync)
        {
            queued = _queuedUpdate;
            _queuedUpdate = null;
        }

        if (queued is not { } request)
            return;

        try
        {
            var outcome = await Updater.ApplyAsync(new PluginUpdateRequest
            {
                PluginId = new PluginId("sample.neutral"),
                Version = request.Version,
                LocalPackagePath = request.Package,
                RequiresSession = true,
            }).ConfigureAwait(false);
            Diagnostics.Record("s5", $"ordinary update outcome: {(outcome.Succeeded ? "ok" : outcome.ReasonCode)}; {outcome.Detail}");
        }
        catch (Exception ex)
        {
            Diagnostics.Record("s5", "ordinary update failed: " + ex.GetBaseException().Message);
        }
    }

    private async ValueTask WaitForLoginRecoveryAsync()
    {
        Task pending;
        lock (_loginSync)
            pending = _loginRecovery;
        if (!pending.IsCompleted)
            await pending.ConfigureAwait(false);
    }

    /// <summary>Test-only: wait for the current login-recovery scan, never triggers a resume itself.</summary>
    public Task WaitForLoginRecoveryForTestAsync() => WaitForLoginRecoveryAsync().AsTask();

    /// <summary>Explicit non-production login event used by the neutral E2E scenario.</summary>
    public SessionOpenResult BeginNeutralSession(string subject = "subject-neutral-s5")    {
        var result = Security.Sessions.Begin(new SessionPrincipal
        {
            SubjectId = subject,
            OrganizationId = "org-neutral",
            DepartmentId = "dept-neutral",
            DisplayName = "中性测试用户",
            JobTitles = ["neutral.tester"],
            ApprovedScopes = new HashSet<string>(StringComparer.Ordinal)
            {
                "sample.neutral.open",
                "notifications.publish",
                "events.publish",
            },
            PolicyVersion = "neutral-policy-v1",
        });
        Diagnostics.Record("s5", "neutral session event: " + result.Status);
        return result;
    }

    private void OnAwaitingSessionPersisted(PluginId pluginId, string transactionId)
    {
        Diagnostics.Record("s5", $"AwaitingSession persisted for '{pluginId}' txn '{transactionId}'");
        // The Apply that persisted AwaitingSession still owns the operation lease and may itself
        // continue to formal start if the session became interactive. Do not race it with a recovery
        // scan; defer the reliable re-arm to OperationCompleted after the lease is released.
        lock (_loginSync)
            _awaitingRecoveryPending = true;
    }

    private void OnSessionChanged(object? sender, SessionChangedEventArgs e)
    {
        if (e.CurrentState != SDK.Sessions.SessionState.Authenticated)
            return;

        ScheduleLoginRecovery();
    }

    private void OnUpdateCompleted(PluginId pluginId)
    {
        // AwaitingSessionPersisted may have been observed while Apply still held the operation lease.
        // Re-arm the same login-recovery scheduling after the operation finally released it.
        bool pending;
        lock (_loginSync)
        {
            pending = _awaitingRecoveryPending;
            _awaitingRecoveryPending = false;
        }

        if (pending && Security.Sessions.Current.IsInteractive)
            ScheduleLoginRecovery();
    }

    private void ScheduleLoginRecovery()
    {
        lock (_loginSync)
        {
            if (_loginRecoveryRunning)
            {
                _loginRecoveryRequested = true;
                return;
            }

            _loginRecoveryRunning = true;
            _loginRecovery = Task.Run(RunLoginRecoveryAsync);
        }
    }

    private async Task RunLoginRecoveryAsync()
    {
        while (true)
        {
            try
            {
                var results = await Recovery.ResumeAllAwaitingAsync().ConfigureAwait(false);
                LastLoginRecoveryResults = results;
                foreach (var result in results)
                    Diagnostics.Record("s5", $"login recovery for '{result.PluginId}': {result.Outcome} {result.Detail}");
                await ApplyQueuedUpdateAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Diagnostics.Record("s5", "login recovery failed: " + ex.GetBaseException().Message);
            }

            lock (_loginSync)
            {
                if (_loginRecoveryRequested)
                {
                    _loginRecoveryRequested = false;
                    continue;
                }

                _loginRecoveryRunning = false;
                return;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Security.Sessions.Changed -= OnSessionChanged;
        await UpdateHost.DisposeAsync().ConfigureAwait(false);
        await Runtime.DisposeAsync().ConfigureAwait(false);
        await Security.DisposeAsync().ConfigureAwait(false);
        _audit.Dispose();
    }
}

/// <summary>
/// S1 verifier install policy backed by the explicit non-production site policy document. It grants
/// nothing on its own: a plugin is allowed only when the operator policy has an installation rule.
/// </summary>
internal sealed class PolicyBackedInstallPolicy : HIS.Portal.Packaging.IInstallPolicy
{
    private readonly SitePolicy _policy;

    public PolicyBackedInstallPolicy(SitePolicy policy)
    {
        _policy = policy;
    }

    public string PolicyId => _policy.PolicyId;

    public bool IsPluginAllowed(string pluginId) => _policy.FindInstallationRule(pluginId) is not null;

    public bool AllowsDowngrade(string pluginId) => _policy.AllowDowngrade;
}
