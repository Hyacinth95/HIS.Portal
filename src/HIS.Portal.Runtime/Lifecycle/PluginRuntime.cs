using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Loading;
using HIS.Portal.Runtime.Routing;
using HIS.Portal.Runtime.Security;
using HIS.Portal.Runtime.Sessions;
using HIS.Portal.State;
using HIS.Portal.SDK.Capabilities;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;
using HIS.Portal.SDK.Sessions;

namespace HIS.Portal.Runtime.Lifecycle;

public sealed record PluginLoadResult(
    bool Started,
    string? ReasonCode,
    string Detail,
    string? Version,
    PluginInstanceState State)
{
    public static PluginLoadResult Success(string version) =>
        new(true, null, string.Empty, version, PluginInstanceState.Started);

    public static PluginLoadResult Reject(string reasonCode, string detail, PluginInstanceState state = PluginInstanceState.Faulted) =>
        new(false, reasonCode, detail, null, state);
}

public sealed record PluginStopResult(bool Stopped, string? ReasonCode, string Detail)
{
    public static PluginStopResult Success { get; } = new(true, null, string.Empty);

    public static PluginStopResult Reject(string reasonCode, string detail) => new(false, reasonCode, detail);
}

public sealed record PluginUnloadResult(bool Unloaded, bool Pending, int GcAttempts, string Detail, string AlcName, int AlcId)
{
    public static PluginUnloadResult PendingResult(string detail, string alcName = "", int alcId = 0) =>
        new(false, true, 0, detail, alcName, alcId);

    public static PluginUnloadResult Refused(string detail, string alcName = "", int alcId = 0) =>
        new(false, false, 0, detail, alcName, alcId);
}

/// <summary>
/// A page-level hold bound to one started instance, its page factory and the exact load material
/// that was admitted. S3 uses it as a local page reference plus admission revalidation; S4 replaces
/// it with the full route/session/operation lease. Releasing it always returns the reference exactly
/// once, even when the plugin page release throws. The hold carries the instance ALC identity so a
/// late release can never be accounted against a newer instance of the same plugin.
/// </summary>
public sealed class PluginPageHold : IAsyncDisposable
{
    private readonly PluginRuntime _runtime;
    private IPluginPageFactory? _factory;
    private VerifiedLoadMaterial? _material;
    private int _disposed;

    internal PluginPageHold(
        PluginRuntime runtime,
        PluginRuntime.Slot slot,
        int alcId,
        long generation,
        SessionBinding sessionBinding,
        string subjectDigest,
        string identityFingerprint)
    {
        _runtime = runtime;
        Slot = slot;
        PluginId = slot.PluginId;
        Version = slot.Material.Version;
        AlcId = alcId;
        Generation = generation;
        SessionBinding = sessionBinding;
        SubjectDigest = subjectDigest;
        OwnerIdentityFingerprint = identityFingerprint;
        InstanceBinding = new PluginInstanceBinding(
            slot.Material.PluginId,
            slot.Material.Version,
            generation,
            alcId,
            slot.Material.PackageHash);
        _factory = slot.PageFactory
                   ?? throw new InvalidOperationException("the admitted instance has no page factory");
        _material = slot.Material;
    }

    public PluginId PluginId { get; }

    public string Version { get; }

    public int AlcId { get; }

    internal long Generation { get; }

    /// <summary>Session binding captured at admission; page operations revalidate it.</summary>
    public SessionBinding SessionBinding { get; }

    /// <summary>Opaque subject digest of the page owner; used for sealing, never a display name.</summary>
    public string SubjectDigest { get; }

    /// <summary>Full stable-identity fingerprint (subject/org/department/job titles).</summary>
    public string OwnerIdentityFingerprint { get; }

    public PluginInstanceBinding InstanceBinding { get; }

    /// <summary>Factory captured atomically with the hold; it belongs to the same instance.</summary>
    public IPluginPageFactory Factory => _factory
        ?? throw new ObjectDisposedException(nameof(PluginPageHold), "the page hold was already released");

    internal VerifiedLoadMaterial Material => _material
        ?? throw new ObjectDisposedException(nameof(PluginPageHold), "the page hold was already released");

    internal PluginRuntime.Slot Slot { get; }

    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;

        // Drop strong references before releasing the slot: the ALC must be able to unload even when
        // the caller still holds the disposed hold object.
        _factory = null;
        _material = null;
        return _runtime.ReleasePageHoldAsync(this);
    }
}

/// <summary>
/// The controlled plugin runtime. Each plugin has exactly one slot and one transition owner; async
/// plugin callbacks run on a worker and are observed without ever blocking the caller's thread, so a
/// synchronous callback segment or a stuck plugin cannot block another plugin or the UI. Callback
/// results are attributed to the exact instance (slot + ALC id + generation): late auto-stop,
/// cleanup or stop work can never act on a newer instance. A start failure, a started instance whose
/// stop was refused/failed/not completed, an actually stopped instance and an unload-pending ALC are
/// distinct states and follow different unload rules. This is the S3 in-process lifecycle, not S4/S5.
/// </summary>
public sealed class PluginRuntime : IAsyncDisposable, IPluginInstanceAuthority
{
    private const int Active = 0;
    private const int Disposing = 1;
    private const int Disposed = 2;
    private const int CancellationPollMs = 25;

    private readonly IVerifiedLoadMaterialProvider _provider;
    private readonly PluginRuntimeDiagnostics _diagnostics;
    private readonly PluginRuntimeOptions _options;
    private readonly RuntimeSessionManager _sessions;
    private readonly object _sync = new();
    private readonly object _disposeSync = new();
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingUnload> _pendingUnloads = new(StringComparer.Ordinal);
    private Task? _disposeTask;
    private int _alcSequence;
    private int _disposeState;
    private PluginSecurityService? _security;
    private IPluginNavigationBroker _navigation = DeniedNavigationBroker.Instance;
    private PluginInstanceRegistry? _registry;

    public PluginRuntime(
        IVerifiedLoadMaterialProvider provider,
        PluginRuntimeDiagnostics? diagnostics = null,
        PluginRuntimeOptions? options = null,
        RuntimeSessionManager? sessions = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _diagnostics = diagnostics ?? new PluginRuntimeDiagnostics();
        _options = options ?? new PluginRuntimeOptions();
        _sessions = sessions ?? RuntimeSessionManager.DisconnectedOnly;
        Session = new RuntimeSessionView(_sessions);
    }

    /// <summary>
    /// When true the last released page asks for a controlled stop and unload. The request carries
    /// the slot/ALC/generation of the instance that owned the page and is rechecked under that slot's
    /// transition; an old request is discarded rather than applied to a newer instance.
    /// </summary>
    public bool AutoStopOnLastPageRelease { get; init; } = true;

    /// <summary>
    /// Shared S4 stop gate used by the automatic stop path. Returning false keeps the instance
    /// running (the caller is busy or a page/resource still blocks the stop); the same lease/gate
    /// service is used by explicit stop, activation, user switch and the updater.
    /// </summary>
    public Func<string, CancellationToken, ValueTask<bool>>? AutoStopGate { get; set; }

    /// <summary>
    /// When true (S4 composition), the automatic stop path must run through the shared coordinator.
    /// No configured gate means fail closed: the instance keeps serving instead of performing an
    /// uncoordinated direct unload. S3-only compositions keep <c>false</c> for accepted auto-stop.
    /// </summary>
    public bool AutoStopRequiresCoordinator { get; set; }

    /// <summary>
    /// S5 composition only: page holds/capability use require the exact P5 publication token. S3/S4
    /// compositions keep the accepted pre-S5 registry behavior.
    /// </summary>
    public bool RequireP5PublicationToken { get; set; }

    /// <summary>Host S5 composition binds the real shared Store authority witness here.</summary>
    public Func<PluginId, CancellationToken, ValueTask<AuthorityReadResult>>? AuthorityReader { get; set; }

    public async ValueTask<PublicationCheckResult> CheckPublicationAsync(
        PluginId pluginId,
        PluginInstanceBinding binding,
        SessionBinding? session,
        bool requireSession,
        CancellationToken cancellationToken)
    {
        if (!RequireP5PublicationToken)
            return PublicationCheckResult.OkResult;

        if (AuthorityReader is null)
            return PublicationCheckResult.Reject("AUTHORITY_WITNESS_MISSING", "S5 composition has no shared authority witness");

        var read = await AuthorityReader(pluginId, cancellationToken).ConfigureAwait(false);
        if (!read.Proven || read.State is null)
            return PublicationCheckResult.Reject(read.ReasonCode, read.Detail);

        if (!_registry.TryGetPublished(pluginId, out var published) || published is null)
            return PublicationCheckResult.Reject("CAPABILITY_NOT_PUBLISHED", "no immutable P5 publication record");

        var token = published.Instance;
        var snapshot = read.State.Snapshot;
        if (token.State != RegisteredInstanceState.Ready
            || !token.ServiceReady
            || !token.RoutesPublished
            || !token.IsCurrentProcess
            || token.AlcId != binding.AlcId
            || token.Binding.Generation != binding.Generation
            || !string.Equals(token.Binding.Version, binding.Version, StringComparison.Ordinal)
            || !string.Equals(token.PackageHash, binding.PackageHash, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(token.TransactionId, snapshot.Transaction.Id, StringComparison.Ordinal)
            || token.CommitGeneration != snapshot.Generation
            || token.CommitRevision != snapshot.Revision
            || !string.Equals(token.SnapshotHash, snapshot.SnapshotHash, StringComparison.Ordinal)
            || !string.Equals(token.Version, snapshot.CommittedActiveVersion, StringComparison.Ordinal)
            || !string.Equals(token.PackageHash, snapshot.CommittedPackageHash, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(token.ManifestHash, snapshot.CommittedManifestHash, StringComparison.OrdinalIgnoreCase)
            || published.Material.Generation != snapshot.Generation
            || published.Material.Revision != snapshot.Revision
            || !string.Equals(published.Material.TransactionId, snapshot.Transaction.Id, StringComparison.Ordinal)
            || !string.Equals(published.Material.SnapshotHash, snapshot.SnapshotHash, StringComparison.Ordinal)
            || !string.Equals(published.Material.ManifestHash, snapshot.CommittedManifestHash, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(published.Material.Version, snapshot.CommittedActiveVersion, StringComparison.Ordinal)
            || !string.Equals(published.Material.PackageHash, snapshot.CommittedPackageHash, StringComparison.OrdinalIgnoreCase)
            || snapshot.Disabled
            || snapshot.Transaction.State is not (TransactionState.Committed or TransactionState.RolledBack)
            || !snapshot.Transaction.ServiceReady
            || snapshot.Transaction.RoutePublication != RoutePublication.Published
            || snapshot.Transaction.StartPhase == StartPhase.AwaitingSession)
        {
            return PublicationCheckResult.Reject("PUBLICATION_IDENTITY_MISMATCH", "the Ready record/material/authority/binding are not one exact P5 chain");
        }

        if (requireSession && (session is null || !_sessions.IsBindingCurrent(session.Value)))
            return PublicationCheckResult.Reject("SESSION_CHANGED", "the original session/authorization binding is no longer current");

        return PublicationCheckResult.OkResultOf(published, read.State);
    }

    /// <summary>Synchronous final-use probes bound by Host S5 composition; no I/O, no awaits.</summary>
    public Func<bool>? AuthorityProvenProbe { get; set; }

    public Func<VerifiedRouteState, bool>? CandidateCurrentProbe { get; set; }

    /// <summary>The S4 RouteCommitBoundary linearization root for synchronous final transactions.</summary>
    public object? S5FinalizationRoot { get; set; }

    /// <summary>Test-only seam, called while the S4 root and slot gate are both held.</summary>
    internal Action? TestInsidePageFinalTransaction { get; set; }

    /// <summary>
    /// Synchronous final admission for an already-authorized request. It never resamples the store:
    /// the original VerifiedRouteState/invalidation stamp and the exact same immutable token must
    /// still be current, the session must still be the original binding, and the gate must be open.
    /// </summary>
    public bool IsFinalPublicationCurrent(PublicationCheckResult check, SessionBinding? session, bool requireSession)
    {
        if (!RequireP5PublicationToken)
            return true;
        return check.Ok
               && check.Verified is not null
               && check.Published is not null
               && AuthorityProvenProbe?.Invoke() == true
               && CandidateCurrentProbe?.Invoke(check.Verified) == true
               && _registry.TryGetPublished(check.Published.Instance.PluginId, out var current)
               && ReferenceEquals(current, check.Published)
               && (!requireSession || (session is not null && _sessions.IsBindingCurrent(session.Value)))
               && !(GateClosedProbe?.Invoke(check.Published.Instance.PluginId.Value) ?? false);
    }

    /// <summary>
    /// Optional probe for the shared stop gate; the capability proxy re-checks it after a mandatory
    /// audit await so a call started before a close cannot complete afterwards.
    /// </summary>
    public Func<string, bool>? GateClosedProbe { get; set; }

    /// <summary>
    /// When true (S4 composition), a public stop/unload must be entered through the shared
    /// <see cref="PluginStopCoordinator"/>; a direct S3-style call is rejected instead of bypassing the
    /// operation lease, page/work/resource checks and close reasons. S3-only compositions leave it
    /// false, preserving their accepted behaviour.
    /// </summary>
    public bool RequireCoordinatedStop { get; set; }

    private static readonly AsyncLocal<string?> CoordinatedStopPlugin = new();

    /// <summary>Marks the current async flow as authorized by the shared stop coordinator.</summary>
    public static IDisposable EnterCoordinatedStop(PluginId pluginId)
    {
        var previous = CoordinatedStopPlugin.Value;
        CoordinatedStopPlugin.Value = pluginId.Value;
        return new CoordinatedStopScope(previous);
    }

    private bool IsCoordinatedStop(PluginId pluginId) =>
        !RequireCoordinatedStop
        || string.Equals(CoordinatedStopPlugin.Value, pluginId.Value, StringComparison.Ordinal);

    private sealed class CoordinatedStopScope(string? previous) : IDisposable
    {
        public void Dispose() => CoordinatedStopPlugin.Value = previous;
    }

    public PluginRuntimeDiagnostics Diagnostics => _diagnostics;

    /// <summary>Read-only SDK view: coarse state and epoch only, never the principal.</summary>
    public ISessionContext Session { get; }

    /// <summary>Host-owned session authority; the runtime never mutates it.</summary>
    public RuntimeSessionManager SessionManager => _sessions;

    /// <summary>
    /// Attaches the S4 security service. Until then every capability/navigation call is denied by
    /// default; the runtime never invents a permissive fallback.
    /// </summary>
    public void AttachSecurity(PluginSecurityService security)
    {
        ArgumentNullException.ThrowIfNull(security);
        _security = security;
    }

    /// <summary>Attaches the host route-gate broker used by plugin-requested navigation.</summary>
    public void AttachNavigation(IPluginNavigationBroker navigation)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        _navigation = navigation;
    }

    /// <summary>
    /// Attaches the S4 instance registry. The runtime only registers Starting/Stopping/removal; an
    /// instance becomes Ready exclusively through <see cref="PluginInstanceRegistry.MarkReady"/> with
    /// a verified authoritative snapshot.
    /// </summary>
    public void AttachInstanceRegistry(PluginInstanceRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
    }

    /// <summary>The binding of the currently started instance, if any.</summary>
    public bool TryGetInstanceBinding(PluginId pluginId, out PluginInstanceBinding binding)
    {
        lock (_sync)
        {
            if (_slots.TryGetValue(pluginId.Value, out var slot) && slot.State == PluginInstanceState.Started)
            {
                lock (slot.Gate)
                {
                    binding = new PluginInstanceBinding(slot.Material.PluginId, slot.Material.Version, slot.Generation, slot.AlcId, slot.Material.PackageHash);
                    return true;
                }
            }
        }

        binding = default;
        return false;
    }

    bool IPluginInstanceAuthority.IsCurrentInstance(PluginInstanceBinding binding)
    {
        if (binding.PluginId.IsEmpty)
            return false;

        lock (_sync)
        {
            if (!_slots.TryGetValue(binding.PluginId.Value, out var slot))
                return false;

            lock (slot.Gate)
            {
                return slot.State == PluginInstanceState.Started
                       && slot.AlcId == binding.AlcId
                       && slot.Generation == binding.Generation
                       && slot.Plugin is not null
                       && string.Equals(slot.Material.Version, binding.Version, StringComparison.Ordinal);
            }
        }
    }

    public ValueTask<PluginLoadResult> LoadAndStartAsync(PluginId pluginId, CancellationToken cancellationToken = default) =>
        LoadAndStartCoreAsync(
            pluginId,
            token => _provider.ResolveAsync(pluginId, token),
            (material, token) => _provider.ValidateStillCurrentAsync(material, token),
            cancellationToken);

    /// <summary>
    /// S5-only formal start from material that the updater resolved through the isolated
    /// <c>FormalStartExpectation</c> path. This is internal to the Host composition; ordinary callers
    /// keep <see cref="LoadAndStartAsync"/> and its published/started/service-ready requirement. The
    /// validator below re-checks the exact binding before any instance becomes visible.
    /// </summary>
    internal ValueTask<PluginLoadResult> LoadAndStartVerifiedAsync(
        PluginId pluginId,
        Func<CancellationToken, ValueTask<LoadMaterialResult>> resolve,
        Func<VerifiedLoadMaterial, CancellationToken, ValueTask<LoadMaterialValidation>> validate,
        CancellationToken cancellationToken = default) =>
        LoadAndStartCoreAsync(pluginId, resolve, validate, cancellationToken);

    private async ValueTask<PluginLoadResult> LoadAndStartCoreAsync(
        PluginId pluginId,
        Func<CancellationToken, ValueTask<LoadMaterialResult>> resolve,
        Func<VerifiedLoadMaterial, CancellationToken, ValueTask<LoadMaterialValidation>> validate,
        CancellationToken cancellationToken)
    {
        EnsureActive();
        var resolved = await resolve(cancellationToken).ConfigureAwait(false);
        if (!resolved.Accepted || resolved.Material is null)
            return PluginLoadResult.Reject(resolved.ReasonCode ?? LoadMaterialReasonCodes.StateInvalid, resolved.Detail);

        var material = resolved.Material;
        if (!CanLoadVersion(material.PluginId.Value, material.Version, out var pendingDetail))
            return PluginLoadResult.Reject(PluginRuntimeReasonCodes.UnloadPending, pendingDetail);

        var current = await validate(material, cancellationToken).ConfigureAwait(false);
        if (!current.Current)
            return PluginLoadResult.Reject(current.ReasonCode ?? LoadMaterialReasonCodes.StaleSnapshot, current.Detail);

        if (!IsAccepting)
            return PluginLoadResult.Reject(PluginRuntimeReasonCodes.Busy, "the runtime is disposing");

        var slot = GetOrCreateSlot(pluginId);
        var wait = await WaitTransitionAsync(slot, cancellationToken).ConfigureAwait(false);
        if (wait == TransitionWait.TimedOut)
        {
            // A waiter never owns this transition and therefore never owns slot removal. The slot
            // may be in the middle of a load (before Plugin is assigned) or an unload (Plugin cleared
            // but the pending weak reference not published yet). Only the transition owner cleans up.
            return PluginLoadResult.Reject(PluginRuntimeReasonCodes.Busy, "another lifecycle transition of this plugin is still running");
        }

        if (wait == TransitionWait.Cancelled)
        {
            return PluginLoadResult.Reject(PluginRuntimeReasonCodes.Cancelled, "the caller cancelled the start");
        }

        var loadedThisCall = false;
        try
        {
            if (!IsAccepting)
                return PluginLoadResult.Reject(PluginRuntimeReasonCodes.Busy, "the runtime is disposing");

            if (!IsCurrentSlot(slot))
                return PluginLoadResult.Reject(PluginRuntimeReasonCodes.Busy, "the plugin slot was replaced");

            if (slot.CleanupPending || slot.StopPending)
                return PluginLoadResult.Reject(PluginRuntimeReasonCodes.Busy, "the previous instance is still cleaning up a callback");

            if (slot.State == PluginInstanceState.Started)
                return PluginLoadResult.Reject(PluginRuntimeReasonCodes.AlreadyRunning, "an instance is already started", slot.State);

            if (slot.State == PluginInstanceState.Stopping)
                return PluginLoadResult.Reject(PluginRuntimeReasonCodes.Busy, "a stop transition is still running");

            if (slot.PageReferences != 0)
                return PluginLoadResult.Reject(PluginRuntimeReasonCodes.PagesHeld, $"pageReferences={slot.PageReferences}");

            if (slot.Plugin is not null)
            {
                // A retry never bypasses the previous instance's stop contract. A started instance is
                // only replaceable after a confirmed stop; a start failure is directly reclaimable.
                if (slot.EverStarted && !slot.StopCompleted)
                {
                    var stop = await StopStartedSlotAsync(slot, cancellationToken, unloadAfterAbandonedCallback: false).ConfigureAwait(false);
                    if (!stop.Stopped)
                        return PluginLoadResult.Reject(stop.ReasonCode ?? PluginRuntimeReasonCodes.StopFailed, stop.Detail);
                }

                var unload = await UnloadSlotAsync(slot, removeFromMap: false, cancellationToken).ConfigureAwait(false);
                if (unload.Pending && IsUnloadPending(pluginId, material.Version))
                    return PluginLoadResult.Reject(PluginRuntimeReasonCodes.UnloadPending, unload.Detail);
            }

            if (!CanLoadVersion(material.PluginId.Value, material.Version, out pendingDetail))
                return PluginLoadResult.Reject(PluginRuntimeReasonCodes.UnloadPending, pendingDetail);

            if (!IsAccepting)
                return PluginLoadResult.Reject(PluginRuntimeReasonCodes.Busy, "the runtime is disposing");

            var alcId = Interlocked.Increment(ref _alcSequence);
            var alcName = $"plugin:{material.PluginId.Value}:{material.Version}:{alcId}";
            var attempt = await PluginLoader.LoadAsync(material, alcName, cancellationToken).ConfigureAwait(false);
            if (!attempt.Loaded || attempt.Plugin is null)
                return PluginLoadResult.Reject(attempt.ReasonCode ?? PluginRuntimeReasonCodes.LoadFailed, attempt.Detail);

            slot.Plugin = attempt.Plugin;
            attempt = null!;
            slot.Material = material;
            slot.AlcId = alcId;
            slot.AlcName = alcName;
            long generation;
            lock (slot.Gate)
            {
                generation = ++slot.Generation;
                slot.State = PluginInstanceState.Loaded;
                slot.EverStarted = false;
                slot.StopCompleted = false;
                slot.StopPending = false;
                slot.CleanupPending = false;
                slot.AutoStopPending = false;
            }

            loadedThisCall = true;
            _diagnostics.AddInstance(material.PluginId.Value, material.Version, alcName, alcId);
            _diagnostics.Record(material.PluginId.Value, material.Version, "loaded", $"alc={alcName}; entry={material.Entry.RelativePath}");

            var boundary = await validate(material, cancellationToken).ConfigureAwait(false);
            if (!boundary.Current)
                return await FailNotStartedSlotAsync(slot, LoadMaterialReasonCodes.StaleSnapshot, boundary.Detail).ConfigureAwait(false);

            var instanceBinding = new PluginInstanceBinding(
                material.PluginId,
                material.Version,
                generation,
                alcId,
                material.PackageHash);
            var sessionNow = _sessions.Current;
            SessionBinding? witnessSession = sessionNow is null
                ? null
                : new SessionBinding(sessionNow.SessionId, sessionNow.Epoch, sessionNow.AuthorizationVersion, sessionNow.State);
            var capabilityPort = _security is null
                ? (ICapabilityPort)DeniedCapabilityPort.Instance
                : new RuntimeCapabilityPort(
                    _security,
                    this,
                    instanceBinding,
                    material,
                    gateClosed: GateClosedProbe,
                    registry: _registry,
                    requirePublishedToken: RequireP5PublicationToken,
                    publicationWitness: (session, ct) => CheckPublicationAsync(instanceBinding.PluginId, instanceBinding, session, requireSession: RequireP5PublicationToken, ct),
                    sessionBinding: witnessSession,
                    finalAdmission: check => IsFinalPublicationCurrent(check, witnessSession, requireSession: RequireP5PublicationToken),
                    finalizationRoot: S5FinalizationRoot);
            var navigationPort = new RuntimeNavigationPort(_navigation, this, instanceBinding);
            lock (slot.Gate)
            {
                slot.CapabilityPort = capabilityPort;
                slot.NavigationPort = navigationPort;
            }

            var context = new PluginContext(material.PluginId, material.Version, Session, capabilityPort, navigationPort);
            var initialize = await RunBoundedCallAsync(
                token => slot.Plugin!.Instance.InitializeAsync(context, token).AsTask(),
                _options.InitializeTimeout,
                cancellationToken,
                "InitializeAsync").ConfigureAwait(false);

            if (initialize.Abandoned)
            {
                MarkAbandoned(slot, Identity(slot, generation), "InitializeAsync", initialize.Call, unloadAfterCallback: true, startedPhase: false);
                return PluginLoadResult.Reject(
                    cancellationToken.IsCancellationRequested ? PluginRuntimeReasonCodes.Cancelled : PluginRuntimeReasonCodes.StartTimeout,
                    $"InitializeAsync did not complete ({initialize.Detail}); the callback keeps lifecycle ownership until it returns");
            }

            if (initialize.Error is not null)
            {
                var error = initialize.Error.GetBaseException();
                var reason = error is OperationCanceledException && !cancellationToken.IsCancellationRequested
                    ? PluginRuntimeReasonCodes.InitializeFailed
                    : PluginRuntimeReasonCodes.InitializeFailed;
                return await FailNotStartedSlotAsync(slot, reason, error.Message).ConfigureAwait(false);
            }

            if (!IsAccepting)
                return await FailNotStartedSlotAsync(slot, PluginRuntimeReasonCodes.Cancelled, "the runtime began disposing during InitializeAsync").ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
                return await FailNotStartedSlotAsync(slot, PluginRuntimeReasonCodes.Cancelled, "the caller cancelled after InitializeAsync").ConfigureAwait(false);

            SetState(slot, PluginInstanceState.Initialized);

            var start = await RunBoundedCallAsync(
                token => slot.Plugin!.Instance.StartAsync(token).AsTask(),
                _options.StartTimeout,
                cancellationToken,
                "StartAsync").ConfigureAwait(false);

            if (start.Abandoned)
            {
                MarkAbandoned(slot, Identity(slot, generation), "StartAsync", start.Call, unloadAfterCallback: true, startedPhase: true);
                return PluginLoadResult.Reject(
                    cancellationToken.IsCancellationRequested ? PluginRuntimeReasonCodes.Cancelled : PluginRuntimeReasonCodes.StartTimeout,
                    $"StartAsync did not complete ({start.Detail}); the callback keeps lifecycle ownership until it returns");
            }

            if (start.Error is not null)
                return await FailNotStartedSlotAsync(slot, PluginRuntimeReasonCodes.StartFailed, start.Error.GetBaseException().Message).ConfigureAwait(false);

            // StartAsync returned successfully. From this point a failure requires a controlled stop
            // before the ALC may be unloaded.
            lock (slot.Gate)
                slot.EverStarted = true;

            if (cancellationToken.IsCancellationRequested)
                return await FailStartedSlotAsync(slot, PluginRuntimeReasonCodes.Cancelled, "the caller cancelled after StartAsync").ConfigureAwait(false);

            if (!IsAccepting)
                return await FailStartedSlotAsync(slot, PluginRuntimeReasonCodes.Cancelled, "the runtime began disposing during StartAsync").ConfigureAwait(false);

            var factory = await RunBoundedValueAsync(
                _ => Task.FromResult(slot.Plugin!.CreatePageFactory()),
                _options.FactoryTimeout,
                cancellationToken,
                "CreatePageFactory").ConfigureAwait(false);

            if (factory.Abandoned)
            {
                MarkAbandoned(slot, Identity(slot, generation), "CreatePageFactory", factory.Call, unloadAfterCallback: true, startedPhase: true);
                return PluginLoadResult.Reject(PluginRuntimeReasonCodes.StartTimeout, $"CreatePageFactory did not complete ({factory.Detail})");
            }

            if (factory.Error is not null)
            {
                var error = factory.Error.GetBaseException();
                var detail = error is OperationCanceledException && !cancellationToken.IsCancellationRequested
                    ? $"the plugin cancelled CreatePageFactory: {error.Message}"
                    : error.Message;
                factory = default!;
                error = null!;
                return await FailStartedSlotAsync(slot, PluginRuntimeReasonCodes.PageFactoryMissing, detail).ConfigureAwait(false);
            }

            if (factory.Value is null)
                return await FailStartedSlotAsync(slot, PluginRuntimeReasonCodes.PageFactoryMissing, "CreatePageFactory returned null").ConfigureAwait(false);

            if (!IsAccepting || cancellationToken.IsCancellationRequested)
            {
                slot.PageFactory = factory.Value;
                factory = default!;
                return await FailStartedSlotAsync(
                    slot,
                    PluginRuntimeReasonCodes.Cancelled,
                    "the caller or runtime cancelled before the instance was published").ConfigureAwait(false);
            }

            lock (slot.Gate)
            {
                slot.PageFactory = factory.Value;
                slot.State = PluginInstanceState.Started;
                slot.StopCompleted = false;
            }

            SetState(slot, PluginInstanceState.Started);

            if (_registry is not null)
            {
                var startedBinding = new PluginInstanceBinding(material.PluginId, material.Version, generation, alcId, material.PackageHash);
                _registry.AttachMaterial(material.PluginId, material);
                _registry.RegisterStarting(startedBinding, material.Generation, material.Revision, Environment.ProcessId, DateTimeOffset.UtcNow,
                    material.TransactionId, material.SnapshotHash, material.ManifestHash, material);
            }

            return PluginLoadResult.Success(material.Version);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (loadedThisCall)
            {
                return slot.EverStarted
                    ? await FailStartedSlotAsync(slot, PluginRuntimeReasonCodes.Cancelled, "the caller cancelled the start").ConfigureAwait(false)
                    : await FailNotStartedSlotAsync(slot, PluginRuntimeReasonCodes.Cancelled, "the caller cancelled the start").ConfigureAwait(false);
            }

            RemoveEmptySlot(slot);
            return PluginLoadResult.Reject(PluginRuntimeReasonCodes.Cancelled, "the caller cancelled the start");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (loadedThisCall)
            {
                return slot.EverStarted
                    ? await FailStartedSlotAsync(slot, PluginRuntimeReasonCodes.StartFailed, ex.GetBaseException().Message).ConfigureAwait(false)
                    : await FailNotStartedSlotAsync(slot, PluginRuntimeReasonCodes.StartFailed, ex.GetBaseException().Message).ConfigureAwait(false);
            }

            RemoveEmptySlot(slot);
            return PluginLoadResult.Reject(PluginRuntimeReasonCodes.StartFailed, ex.GetBaseException().Message);
        }
        finally
        {
            if (!loadedThisCall && slot.Plugin is null && !slot.CleanupPending && slot.PageReferences == 0)
                RemoveSlot(slot);
            slot.Transition.Release();
        }
    }

    internal VerifiedLoadMaterial? TryGetSlotMaterial(PluginId pluginId)
    {
        lock (_sync)
        {
            if (!_slots.TryGetValue(pluginId.Value, out var slot))
                return null;
            lock (slot.Gate)
                return slot.Material;
        }
    }

    /// <summary>
    /// Replaces the material of the already-started formal instance after P4 published the route.
    /// Only the exact same version/package/generation/ALC may be refreshed; the snapshot-bound
    /// material then carries <c>Published</c> so page admission is allowed again. This performs no
    /// I/O and no state write.
    /// </summary>
    internal bool UpdatePublishedMaterial(PluginId pluginId, VerifiedLoadMaterial material)
    {
        ArgumentNullException.ThrowIfNull(material);
        lock (_sync)
        {
            if (!_slots.TryGetValue(pluginId.Value, out var slot)
                || slot.State != PluginInstanceState.Started
                || slot.Plugin is null)
            {
                return false;
            }

            lock (slot.Gate)
            {
                if (!string.Equals(slot.Material.Version, material.Version, StringComparison.Ordinal)
                    || !string.Equals(slot.Material.PackageHash, material.PackageHash, StringComparison.OrdinalIgnoreCase)
                    || slot.Material.Generation != material.Generation)
                {
                    return false;
                }

                slot.Material = material;
            }
        }

        _registry?.AttachMaterial(pluginId, material);
        _diagnostics.Record(pluginId.Value, material.Version, "material-published", $"generation={material.Generation}; revision={material.Revision}");
        return true;
    }

    public bool TryGetPageFactory(PluginId pluginId, out IPluginPageFactory? factory, out string? version)
    {
        lock (_sync)
        {
            if (_slots.TryGetValue(pluginId.Value, out var slot)
                && slot.State == PluginInstanceState.Started
                && slot.PageFactory is not null)
            {
                factory = slot.PageFactory;
                version = slot.Material.Version;
                return true;
            }
        }

        factory = null;
        version = null;
        return false;
    }

    public bool TryGetPageFactory(PluginId pluginId, out IPluginPageFactory? factory) =>
        TryGetPageFactory(pluginId, out factory, out _);

    public PluginInstanceState? GetState(PluginId pluginId)
    {
        lock (_sync)
        {
            if (!_slots.TryGetValue(pluginId.Value, out var slot))
                return null;
            lock (slot.Gate)
                return slot.State;
        }
    }

    public bool TryGetLoadedPlugin(PluginId pluginId, out LoadedPlugin? plugin)
    {
        lock (_sync)
        {
            if (_slots.TryGetValue(pluginId.Value, out var slot) && slot.Plugin is not null)
            {
                plugin = slot.Plugin;
                return true;
            }
        }

        plugin = null;
        return false;
    }

    public string? GetVersion(PluginId pluginId)
    {
        lock (_sync)
            return _slots.TryGetValue(pluginId.Value, out var slot) && slot.Material is not null
                ? slot.Material.Version
                : null;
    }

    /// <summary>
    /// True when an unload of this exact plugin/version has been requested but the old ALC is still
    /// alive. Same-version loads are suppressed until the weak reference dies (or the process exits).
    /// The check also drops a stale pending record whose ALC has finally been collected.
    /// </summary>
    public bool IsUnloadPending(PluginId pluginId, string version)
    {
        var key = PendingKey(pluginId.Value, version);
        lock (_sync)
        {
            if (!_pendingUnloads.TryGetValue(key, out var pending))
                return false;
            if (pending.AlcReference.IsAlive)
                return true;
            _pendingUnloads.Remove(key);
        }

        _diagnostics.Record(pluginId.Value, version, "unload-reclaimed", "the retained ALC was collected; same-version loads are allowed again");
        return false;
    }

    /// <summary>
    /// Admits one page: the returned hold carries the factory of the same instance and revalidates the
    /// complete authoritative fingerprint/generation/revision before it is granted. A stale state
    /// denies the hold instead of admitting a page for an instance that should no longer serve.
    /// </summary>
    public HIS.Portal.SDK.Capabilities.ICapabilityPort? TryGetCapabilityPort(PluginId pluginId)
    {
        var slot = FindSlot(pluginId);
        if (slot is null)
            return null;
        lock (slot.Gate)
            return slot.CapabilityPort;
    }

    public async ValueTask<PluginPageHold> AcquirePageHoldAsync(PluginId pluginId, CancellationToken cancellationToken = default)    {
        EnsureActive();
        Slot slot;
        lock (_sync)
        {
            if (!_slots.TryGetValue(pluginId.Value, out slot!))
                throw new InvalidOperationException($"Plugin '{pluginId}' is not running.");
        }

        var wait = await WaitTransitionAsync(slot, cancellationToken).ConfigureAwait(false);
        if (wait == TransitionWait.TimedOut)
            throw new InvalidOperationException($"Plugin '{pluginId}' is busy in another lifecycle transition.");
        if (wait == TransitionWait.Cancelled)
            throw new OperationCanceledException(cancellationToken);

        try
        {
            if (!IsCurrentSlot(slot) || slot.State != PluginInstanceState.Started || slot.PageFactory is null)
                throw new InvalidOperationException($"Plugin '{pluginId}' is not started.");

            if (!string.Equals(slot.Material.RoutePublication, "Published", StringComparison.Ordinal))
                throw new InvalidOperationException($"Plugin '{pluginId}' has no published route (routePublication={slot.Material.RoutePublication}).");

            var tokenReady = _registry is not null
                && _registry.TryGetPublished(pluginId, out var published)
                && published is not null
                && published.Instance.State == RegisteredInstanceState.Ready
                && published.Instance.ServiceReady
                && published.Instance.RoutesPublished
                && published.Instance.AlcId == slot.AlcId
                && published.Instance.Binding.Generation == slot.Generation
                && string.Equals(published.Instance.Version, slot.Material.Version, StringComparison.Ordinal)
                && string.Equals(published.Instance.PackageHash, slot.Material.PackageHash, StringComparison.OrdinalIgnoreCase);
            if (!tokenReady
                && !RequireP5PublicationToken
                && _registry is not null
                && _registry.TryGet(pluginId, out var readyRecord)
                && readyRecord is not null
                && readyRecord.State == RegisteredInstanceState.Ready
                && readyRecord.ServiceReady
                && readyRecord.RoutesPublished
                && readyRecord.AlcId == slot.AlcId
                && readyRecord.Binding.Generation == slot.Generation
                && string.Equals(readyRecord.Version, slot.Material.Version, StringComparison.Ordinal)
                && string.Equals(readyRecord.PackageHash, slot.Material.PackageHash, StringComparison.OrdinalIgnoreCase))
            {
                // S4-only compositions created before the S5 token existed still use the same registry
                // record; S5 always publishes a token and a Starting record is never admitted here.
                tokenReady = true;
            }

            if (RequireP5PublicationToken && !tokenReady)
                throw new InvalidOperationException($"Plugin '{pluginId}' has no exact P5 published token for this instance.");

            SessionBinding sessionBinding;
            string subjectDigest;
            string identityFingerprint;
            if (_options.RequireInteractiveSessionForPages)
            {
                var session = _sessions.Evaluate();
                if (session.State != RuntimeSessionState.Authenticated || session.Principal is null)
                {
                    var reason = session.State switch
                    {
                        RuntimeSessionState.Locked => SessionReasonCodes.Locked,
                        RuntimeSessionState.Expired => SessionReasonCodes.Expired,
                        RuntimeSessionState.Frozen => SessionReasonCodes.Frozen,
                        _ => SessionReasonCodes.NotConnected,
                    };
                    throw new PluginSessionRequiredException($"Plugin '{pluginId}' cannot open a page: {reason}", reason);
                }

                sessionBinding = new SessionBinding(session.SessionId, session.Epoch, session.AuthorizationVersion, session.State);
                subjectDigest = session.Principal.SubjectDigest;
                identityFingerprint = session.Principal.IdentityFingerprint;
            }
            else
            {
                var session = _sessions.Current;
                sessionBinding = new SessionBinding(session.SessionId, session.Epoch, session.AuthorizationVersion, session.State);
                subjectDigest = session.Principal?.SubjectDigest ?? string.Empty;
                identityFingerprint = session.Principal?.IdentityFingerprint ?? string.Empty;
            }

            var current = await _provider.ValidateStillCurrentAsync(slot.Material, cancellationToken).ConfigureAwait(false);
            if (!current.Current)
                throw new InvalidOperationException($"Plugin '{pluginId}' is no longer authoritative: {current.ReasonCode}: {current.Detail}");

            var p5 = await CheckPublicationAsync(
                pluginId,
                new PluginInstanceBinding(slot.Material.PluginId, slot.Material.Version, slot.Generation, slot.AlcId, slot.Material.PackageHash),
                sessionBinding,
                requireSession: true,
                cancellationToken).ConfigureAwait(false);
            if (!p5.Ok)
                throw new InvalidOperationException($"Plugin '{pluginId}' has no exact P5 publication/authority witness: {p5.ReasonCode}: {p5.Detail}");

            int alcId;
            long generation;
            if (RequireP5PublicationToken)
            {
                var root = S5FinalizationRoot
                           ?? throw new InvalidOperationException($"Plugin '{pluginId}' has no S4 finalization root.");
                // Lock order is S4 linearization root -> slot gate. No I/O, await or plugin callback
                // is allowed inside; the page reference increment is the final transaction's action.
                lock (root)
                {
                    lock (slot.Gate)
                    {
                        if (slot.State != PluginInstanceState.Started || slot.PageFactory is null)
                            throw new InvalidOperationException($"Plugin '{pluginId}' changed while the page admission was verified.");
                        if (!IsFinalPublicationCurrent(p5, sessionBinding, requireSession: true))
                            throw new InvalidOperationException($"Plugin '{pluginId}' failed final P5 publication/authority admission.");
                        slot.PageReferences++;
                        TestInsidePageFinalTransaction?.Invoke();
                        alcId = slot.AlcId;
                        generation = slot.Generation;
                    }
                }
            }
            else
            {
                lock (slot.Gate)
                {
                    if (slot.State != PluginInstanceState.Started || slot.PageFactory is null)
                        throw new InvalidOperationException($"Plugin '{pluginId}' changed while the page admission was verified.");
                    slot.PageReferences++;
                    alcId = slot.AlcId;
                    generation = slot.Generation;
                }
            }

            _diagnostics.AdjustPageReferences(slot.Material.PluginId.Value, slot.Material.Version, alcId, +1);
            _diagnostics.Record(slot.Material.PluginId.Value, slot.Material.Version, "page-hold", $"alc={alcId}; pageReferences={slot.PageReferences}");
            return new PluginPageHold(this, slot, alcId, generation, sessionBinding, subjectDigest, identityFingerprint);
        }
        finally
        {
            slot.Transition.Release();
        }
    }

    private bool IsPublishedTokenCurrent(Slot slot)
    {
        if (!RequireP5PublicationToken)
            return true;
        if (_registry is null)
            return false;
        if (_registry.TryGetPublished(slot.PluginId, out var published)
            && published is not null
            && published.Instance.State == RegisteredInstanceState.Ready
            && published.Instance.ServiceReady
            && published.Instance.RoutesPublished
            && published.Instance.AlcId == slot.AlcId
            && published.Instance.Binding.Generation == slot.Generation
            && string.Equals(published.Instance.Version, slot.Material.Version, StringComparison.Ordinal)
            && string.Equals(published.Instance.PackageHash, slot.Material.PackageHash, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // S4-only compatibility: the registry record is the same admission source and must be Ready;
        // a Starting record can never be admitted by this fallback. S5 never uses this fallback.
        return !RequireP5PublicationToken
               && _registry.TryGet(slot.PluginId, out var ready)
               && ready is not null
               && ready.State == RegisteredInstanceState.Ready
               && ready.ServiceReady
               && ready.RoutesPublished
               && ready.AlcId == slot.AlcId
               && ready.Binding.Generation == slot.Generation
               && string.Equals(ready.Version, slot.Material.Version, StringComparison.Ordinal)
               && string.Equals(ready.PackageHash, slot.Material.PackageHash, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Final admission check immediately before mounting a newly created page. False means the
    /// instance/state/fingerprint changed while the page/view was being created (S3-local check).
    /// </summary>
    public async ValueTask<bool> RevalidatePageHoldAsync(PluginPageHold hold, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hold);
        if (hold.IsDisposed)
            return false;

        var slot = hold.Slot;
        if (!IsCurrentIdentity(slot, hold.AlcId, hold.Generation) || !IsPublishedTokenCurrent(slot))
            return false;

        var p5 = await CheckPublicationAsync(
            slot.PluginId,
            new PluginInstanceBinding(slot.Material.PluginId, slot.Material.Version, slot.Generation, slot.AlcId, slot.Material.PackageHash),
            hold.SessionBinding,
            requireSession: true,
            cancellationToken).ConfigureAwait(false);
        if (!p5.Ok)
            return false;

        lock (slot.Gate)
        {
            if (slot.State != PluginInstanceState.Started || slot.PageReferences <= 0)
                return false;
        }

        try
        {
            var current = await _provider.ValidateStillCurrentAsync(hold.Material, cancellationToken).ConfigureAwait(false);
            if (!current.Current || !IsCurrentIdentity(slot, hold.AlcId, hold.Generation) || !IsPublishedTokenCurrent(slot))
                return false;
            var finalP5 = await CheckPublicationAsync(
                slot.PluginId,
                new PluginInstanceBinding(slot.Material.PluginId, slot.Material.Version, slot.Generation, slot.AlcId, slot.Material.PackageHash),
                hold.SessionBinding,
                requireSession: true,
                cancellationToken).ConfigureAwait(false);
            if (!finalP5.Ok)
                return false;

            if (RequireP5PublicationToken)
            {
                var root = S5FinalizationRoot;
                if (root is null)
                    return false;
                lock (root)
                {
                    lock (slot.Gate)
                    {
                        return slot.State == PluginInstanceState.Started
                               && slot.PageReferences > 0
                               && IsFinalPublicationCurrent(finalP5, hold.SessionBinding, requireSession: true)
                               && ReferenceEquals(hold.Factory, slot.PageFactory);
                    }
                }
            }

            lock (slot.Gate)
            {
                return slot.State == PluginInstanceState.Started
                       && slot.PageReferences > 0
                       && ReferenceEquals(hold.Factory, slot.PageFactory);
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    internal async ValueTask ReleasePageHoldAsync(PluginPageHold hold)
    {
        var slot = hold.Slot;
        var autoStop = false;
        var pendingAfterStop = false;
        lock (slot.Gate)
        {
            if (slot.PageReferences > 0)
                slot.PageReferences--;

            if (slot.PageReferences == 0)
            {
                if (slot.State == PluginInstanceState.Started && AutoStopOnLastPageRelease)
                    autoStop = true;
                else if (slot.State == PluginInstanceState.Stopping)
                    pendingAfterStop = slot.AutoStopPending = true;
            }
        }

        _diagnostics.AdjustPageReferences(slot.Material.PluginId.Value, slot.Material.Version, hold.AlcId, -1);
        _diagnostics.Record(slot.Material.PluginId.Value, slot.Material.Version, "page-release", $"alc={hold.AlcId}; pageReferences={slot.PageReferences}");

        if (autoStop)
            ScheduleAutoStop(slot, hold.AlcId, hold.Generation, pendingAfterStop);
    }

    /// <summary>Controlled stop. A page held on the instance refuses the stop.</summary>
    public async ValueTask<PluginStopResult> StopAsync(PluginId pluginId, CancellationToken cancellationToken = default)
    {
        EnsureActive();
        if (!IsCoordinatedStop(pluginId))
            return PluginStopResult.Reject("STOP_GATE_REQUIRED", "the S4 composition requires the shared stop coordinator");

        var slot = FindSlot(pluginId);
        if (slot is null)
            return PluginStopResult.Reject(PluginRuntimeReasonCodes.NotRunning, "no instance");

        var wait = await WaitTransitionAsync(slot, cancellationToken).ConfigureAwait(false);
        if (wait == TransitionWait.TimedOut)
            return PluginStopResult.Reject(PluginRuntimeReasonCodes.Busy, "another lifecycle transition of this plugin is still running");
        if (wait == TransitionWait.Cancelled)
            return PluginStopResult.Reject(PluginRuntimeReasonCodes.Cancelled, "the caller cancelled the stop");

        try
        {
            if (slot.CleanupPending || slot.StopPending)
                return PluginStopResult.Reject(PluginRuntimeReasonCodes.Busy, "the previous callback is still cleaning up");

            var canRetryStarted = slot.EverStarted && !slot.StopCompleted;
            if (slot.State == PluginInstanceState.Started || (slot.State == PluginInstanceState.Faulted && canRetryStarted))
            {
                int references;
                lock (slot.Gate)
                    references = slot.PageReferences;
                if (references > 0)
                    return PluginStopResult.Reject(PluginRuntimeReasonCodes.PagesHeld, $"pageReferences={references}");

                return await StopStartedSlotAsync(slot, cancellationToken, unloadAfterAbandonedCallback: false).ConfigureAwait(false);
            }

            if (slot.State is PluginInstanceState.Stopped or PluginInstanceState.Unloaded)
                return PluginStopResult.Reject(PluginRuntimeReasonCodes.NotRunning, "no running instance");

            return PluginStopResult.Reject(PluginRuntimeReasonCodes.Busy, $"the instance is {slot.State}");
        }
        finally
        {
            slot.Transition.Release();
        }
    }

    /// <summary>
    /// Stops (through the single stop owner, including <c>CanStopAsync</c>) and only then unloads. A
    /// refused/cancelled/failed/unconfirmed stop never unloads the instance, including a Faulted
    /// instance that had started successfully.
    /// </summary>
    public async ValueTask<PluginUnloadResult> StopAndUnloadAsync(PluginId pluginId, CancellationToken cancellationToken = default)
    {
        EnsureActive();
        if (!IsCoordinatedStop(pluginId))
            return PluginUnloadResult.Refused("the S4 composition requires the shared stop coordinator");

        var slot = FindSlot(pluginId);
        if (slot is null)
            return ResolveKnownPending(pluginId.Value, version: null);

        var wait = await WaitTransitionAsync(slot, cancellationToken).ConfigureAwait(false);
        if (wait == TransitionWait.TimedOut)
            return PluginUnloadResult.PendingResult("another lifecycle transition of this plugin is still running");
        if (wait == TransitionWait.Cancelled)
            return PluginUnloadResult.Refused("the caller cancelled the stop/unload", slot.AlcName, slot.AlcId);

        try
        {
            return await StopAndUnloadSlotAsync(slot, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            slot.Transition.Release();
        }
    }

    /// <summary>
    /// Coordinated stop for the auto-stop worker, which already owns <c>slot.Transition</c>. It never
    /// waits for the transition again (that would deadlock) and still requires the coordinator's
    /// authorization scope.
    /// </summary>
    internal async ValueTask<PluginUnloadResult> StopAndUnloadHeldAsync(
        PluginId pluginId,
        CancellationToken cancellationToken = default)
    {
        EnsureActive();
        if (!IsCoordinatedStop(pluginId))
            return PluginUnloadResult.Refused("the S4 composition requires the shared stop coordinator");

        var slot = FindSlot(pluginId);
        if (slot is null)
            return ResolveKnownPending(pluginId.Value, version: null);

        return await StopAndUnloadSlotAsync(slot, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// S5 exact-instance stop. The caller must already own the shared operation lease and enter the
    /// coordinated-stop scope. The slot is verified against the complete binding under its transition;
    /// a stale/winner instance is refused and never stopped or unloaded.
    /// </summary>
    internal async ValueTask<PluginUnloadResult> StopAndUnloadExactAsync(
        PluginInstanceBinding expected,
        CancellationToken cancellationToken = default)
    {
        EnsureActive();
        if (!IsCoordinatedStop(expected.PluginId))
            return PluginUnloadResult.Refused("the S4 composition requires the shared stop coordinator");

        var slot = FindSlot(expected.PluginId);
        if (slot is null)
            return PluginUnloadResult.Refused("STALE_INSTANCE: no slot for the expected instance");

        var wait = await WaitTransitionAsync(slot, cancellationToken).ConfigureAwait(false);
        if (wait == TransitionWait.TimedOut)
            return PluginUnloadResult.PendingResult("another lifecycle transition of this plugin is still running");
        if (wait == TransitionWait.Cancelled)
            return PluginUnloadResult.Refused("the caller cancelled the exact stop");

        try
        {
            lock (slot.Gate)
            {
                if (slot.AlcId != expected.AlcId
                    || slot.Generation != expected.Generation
                    || slot.Material is null
                    || !string.Equals(slot.Material.Version, expected.Version, StringComparison.Ordinal)
                    || !string.Equals(slot.Material.PackageHash, expected.PackageHash, StringComparison.OrdinalIgnoreCase))
                {
                    return PluginUnloadResult.Refused("STALE_INSTANCE: the bound instance was replaced", slot.AlcName, slot.AlcId);
                }
            }

            return await StopAndUnloadSlotAsync(slot, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            slot.Transition.Release();
        }
    }

    /// <summary>Unload only. A started-but-not-confirmed-stopped instance is refused.</summary>
    public async ValueTask<PluginUnloadResult> UnloadAsync(PluginId pluginId, CancellationToken cancellationToken = default)
    {
        EnsureActive();
        var slot = FindSlot(pluginId);
        if (slot is null)
            return ResolveKnownPending(pluginId.Value, version: null);

        var wait = await WaitTransitionAsync(slot, cancellationToken).ConfigureAwait(false);
        if (wait == TransitionWait.TimedOut)
            return PluginUnloadResult.PendingResult("another lifecycle transition of this plugin is still running");
        if (wait == TransitionWait.Cancelled)
            return PluginUnloadResult.Refused("the caller cancelled the unload", slot.AlcName, slot.AlcId);

        try
        {
            if (slot.CleanupPending || slot.StopPending)
                return PluginUnloadResult.PendingResult("a callback is still running", slot.AlcName, slot.AlcId);

            if (slot.State is PluginInstanceState.Started or PluginInstanceState.Stopping or PluginInstanceState.Initialized or PluginInstanceState.Loaded)
                return PluginUnloadResult.Refused("the instance is still running; stop it first", slot.AlcName, slot.AlcId);

            if (slot.State == PluginInstanceState.Faulted && slot.EverStarted && !slot.StopCompleted)
                return PluginUnloadResult.Refused(
                    $"{PluginRuntimeReasonCodes.StopRequired}: the started instance has no confirmed stop; retry Stop/StopAndUnload",
                    slot.AlcName,
                    slot.AlcId);

            if (slot.Plugin is null)
            {
                var known = ResolveKnownPending(pluginId.Value, slot.Material?.Version);
                RemoveSlot(slot);
                return known;
            }

            return await UnloadSlotAsync(slot, removeFromMap: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            slot.Transition.Release();
        }
    }

    public async ValueTask StopAllAsync(CancellationToken cancellationToken = default)
    {
        EnsureActive();
        await DrainAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        Task task;
        lock (_disposeSync)
        {
            if (_disposeTask is not null)
            {
                task = _disposeTask;
            }
            else
            {
                if (Interlocked.CompareExchange(ref _disposeState, Disposing, Active) != Active)
                    return;

                _disposeTask = FinishDisposeAsync();
                task = _disposeTask;
            }
        }

        await task.ConfigureAwait(false);
    }

    private async Task FinishDisposeAsync()
    {
        try
        {
            await DrainAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _diagnostics.Record("runtime", null, "dispose-error", ex.GetBaseException().Message);
        }
        finally
        {
            Volatile.Write(ref _disposeState, Disposed);
        }
    }

    private async ValueTask DrainAsync(CancellationToken cancellationToken)
    {
        Slot[] slots;
        lock (_sync)
            slots = _slots.Values.ToArray();

        foreach (var slot in slots)
        {
            var wait = await WaitTransitionAsync(slot, cancellationToken).ConfigureAwait(false);
            if (wait != TransitionWait.Acquired)
            {
                _diagnostics.Record(slot.PluginId.Value, slot.Material?.Version, "drain-blocked", $"{wait}; the instance keeps its owner");
                continue;
            }

            try
            {
                if (!IsCurrentSlot(slot))
                    continue;

                var result = await StopAndUnloadSlotAsync(slot, cancellationToken).ConfigureAwait(false);
                _diagnostics.Record(
                    slot.PluginId.Value,
                    slot.Material?.Version,
                    "drain-result",
                    $"unloaded={result.Unloaded}; pending={result.Pending}; detail={result.Detail}");
            }
            catch (Exception ex)
            {
                _diagnostics.Record(slot.PluginId.Value, slot.Material?.Version, "drain-error", ex.GetBaseException().Message);
            }
            finally
            {
                slot.Transition.Release();
            }
        }
    }

    private async ValueTask<PluginUnloadResult> StopAndUnloadSlotAsync(Slot slot, CancellationToken cancellationToken)
    {
        if (slot.CleanupPending || slot.StopPending)
            return PluginUnloadResult.PendingResult("the previous callback is still cleaning up", slot.AlcName, slot.AlcId);

        if (slot.State == PluginInstanceState.Started)
        {
            int references;
            lock (slot.Gate)
                references = slot.PageReferences;
            if (references > 0)
                return PluginUnloadResult.Refused($"pageReferences={references}", slot.AlcName, slot.AlcId);

            var stop = await StopStartedSlotAsync(slot, cancellationToken, unloadAfterAbandonedCallback: true).ConfigureAwait(false);
            if (!stop.Stopped)
            {
                return stop.ReasonCode is PluginRuntimeReasonCodes.StopTimeout or PluginRuntimeReasonCodes.Cancelled
                    ? PluginUnloadResult.PendingResult($"{stop.ReasonCode}: {stop.Detail}", slot.AlcName, slot.AlcId)
                    : PluginUnloadResult.Refused($"{stop.ReasonCode}: {stop.Detail}", slot.AlcName, slot.AlcId);
            }
        }
        else if (slot.State == PluginInstanceState.Faulted)
        {
            if (slot.CleanupPending || slot.StopPending)
                return PluginUnloadResult.PendingResult("a callback is still running; the instance keeps ownership", slot.AlcName, slot.AlcId);

            if (slot.EverStarted && !slot.StopCompleted)
            {
                int references;
                lock (slot.Gate)
                    references = slot.PageReferences;
                if (references > 0)
                    return PluginUnloadResult.Refused($"pageReferences={references}", slot.AlcName, slot.AlcId);

                // Faulted after a started instance does not mean "safe to unload": retry the stop
                // contract and only unload after the plugin confirms it stopped.
                var retry = await StopStartedSlotAsync(slot, cancellationToken, unloadAfterAbandonedCallback: true).ConfigureAwait(false);
                if (!retry.Stopped)
                {
                    return retry.ReasonCode is PluginRuntimeReasonCodes.StopTimeout or PluginRuntimeReasonCodes.Cancelled
                        ? PluginUnloadResult.PendingResult($"{retry.ReasonCode}: {retry.Detail}", slot.AlcName, slot.AlcId)
                        : PluginUnloadResult.Refused($"{retry.ReasonCode}: {retry.Detail}", slot.AlcName, slot.AlcId);
                }
            }
        }
        else if (slot.State == PluginInstanceState.Stopping)
        {
            return PluginUnloadResult.PendingResult("a stop transition is still running", slot.AlcName, slot.AlcId);
        }

        if (slot.State is not (PluginInstanceState.Stopped or PluginInstanceState.Faulted or PluginInstanceState.Unloaded))
            return PluginUnloadResult.Refused($"the instance is {slot.State}", slot.AlcName, slot.AlcId);

        if (slot.CleanupPending || slot.StopPending)
            return PluginUnloadResult.PendingResult("a callback is still running; the instance keeps ownership", slot.AlcName, slot.AlcId);

        if (slot.Plugin is null)
        {
            var known = ResolveKnownPending(slot.PluginId.Value, slot.Material?.Version);
            RemoveSlot(slot);
            return known;
        }

        return await UnloadSlotAsync(slot, removeFromMap: true, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<PluginStopResult> StopStartedSlotAsync(
        Slot slot,
        CancellationToken cancellationToken,
        bool unloadAfterAbandonedCallback)
    {
        if (slot.Plugin is null)
            return PluginStopResult.Reject(PluginRuntimeReasonCodes.NotRunning, "no instance");

        lock (slot.Gate)
        {
            if (slot.PageReferences > 0)
                return PluginStopResult.Reject(PluginRuntimeReasonCodes.PagesHeld, $"pageReferences={slot.PageReferences}");
            slot.State = PluginInstanceState.Stopping;
        }

        SetState(slot, PluginInstanceState.Stopping);

        if (cancellationToken.IsCancellationRequested)
        {
            lock (slot.Gate)
                slot.State = slot.EverStarted ? PluginInstanceState.Started : PluginInstanceState.Faulted;
            SetState(slot, slot.EverStarted ? PluginInstanceState.Started : PluginInstanceState.Faulted, "stop cancelled before CanStopAsync");
            return PluginStopResult.Reject(PluginRuntimeReasonCodes.Cancelled, "the caller cancelled the stop");
        }

        var canStop = await RunBoundedValueAsync(
            token => slot.Plugin.Instance.CanStopAsync(token).AsTask(),
            _options.CanStopTimeout,
            cancellationToken,
            "CanStopAsync").ConfigureAwait(false);

        if (canStop.Abandoned)
        {
            lock (slot.Gate)
            {
                slot.State = PluginInstanceState.Faulted;
                slot.StopCompleted = false;
                slot.CleanupPending = true;
            }

            MarkAbandoned(slot, Identity(slot, slot.Generation), "CanStopAsync", canStop.Call, unloadAfterCallback: false, startedPhase: true);
            SetState(slot, PluginInstanceState.Faulted, $"CanStopAsync did not complete: {canStop.Detail}");
            return PluginStopResult.Reject(
                cancellationToken.IsCancellationRequested ? PluginRuntimeReasonCodes.Cancelled : PluginRuntimeReasonCodes.StopTimeout,
                $"CanStopAsync did not complete ({canStop.Detail})");
        }

        if (canStop.Error is not null)
        {
            lock (slot.Gate)
            {
                slot.State = PluginInstanceState.Faulted;
                slot.StopCompleted = false;
            }

            SetState(slot, PluginInstanceState.Faulted, canStop.Error.GetBaseException().Message);
            return PluginStopResult.Reject(PluginRuntimeReasonCodes.StopFailed, canStop.Error.GetBaseException().Message);
        }

        var readiness = canStop.Value;
        if (readiness is null || !readiness.CanStop)
        {
            var pending = false;
            lock (slot.Gate)
            {
                slot.State = slot.EverStarted ? PluginInstanceState.Started : PluginInstanceState.Faulted;
                slot.StopCompleted = false;
                pending = slot.AutoStopPending;
                slot.AutoStopPending = false;
            }

            SetState(slot, slot.EverStarted ? PluginInstanceState.Started : PluginInstanceState.Faulted);
            var reason = readiness?.ReasonCode ?? "CanStopRefused";
            var detail = readiness?.Reason ?? "CanStopAsync refused the stop";
            _diagnostics.Record(slot.Material.PluginId.Value, slot.Material.Version, "stop-refused", $"{reason}: {detail}");
            if (pending)
                ScheduleAutoStop(slot, slot.AlcId, slot.Generation, false);
            return PluginStopResult.Reject(PluginRuntimeReasonCodes.StopRefused, $"{reason}: {detail}");
        }

        var stop = await RunBoundedCallAsync(
            token => slot.Plugin.Instance.StopAsync(token).AsTask(),
            _options.StopTimeout,
            cancellationToken,
            "StopAsync").ConfigureAwait(false);

        if (stop.Abandoned)
        {
            lock (slot.Gate)
            {
                slot.State = PluginInstanceState.Faulted;
                slot.StopPending = true;
                slot.StopCompleted = false;
                slot.CleanupPending = true;
            }

            MarkAbandoned(slot, Identity(slot, slot.Generation), "StopAsync", stop.Call, unloadAfterAbandonedCallback, startedPhase: true);
            SetState(slot, PluginInstanceState.Faulted, $"StopAsync did not complete: {stop.Detail}");
            return PluginStopResult.Reject(
                cancellationToken.IsCancellationRequested ? PluginRuntimeReasonCodes.Cancelled : PluginRuntimeReasonCodes.StopTimeout,
                $"StopAsync did not complete ({stop.Detail})");
        }

        if (stop.Error is not null)
        {
            lock (slot.Gate)
            {
                slot.State = PluginInstanceState.Faulted;
                slot.StopCompleted = false;
                slot.StopPending = false;
            }

            SetState(slot, PluginInstanceState.Faulted, stop.Error.GetBaseException().Message);
            return PluginStopResult.Reject(PluginRuntimeReasonCodes.StopFailed, stop.Error.GetBaseException().Message);
        }

        lock (slot.Gate)
        {
            slot.State = PluginInstanceState.Stopped;
            slot.StopCompleted = true;
            slot.StopPending = false;
            slot.CleanupPending = false;
            slot.AutoStopPending = false;
        }

        SetState(slot, PluginInstanceState.Stopped);
        return PluginStopResult.Success;
    }

    private async ValueTask<PluginLoadResult> FailNotStartedSlotAsync(Slot slot, string reasonCode, string detail)
    {
        _diagnostics.Record(slot.Material.PluginId.Value, slot.Material.Version, "fault", $"{reasonCode}: {detail}");
        await UnloadSlotAsync(slot, removeFromMap: true, CancellationToken.None).ConfigureAwait(false);
        return PluginLoadResult.Reject(reasonCode, detail, PluginInstanceState.Faulted);
    }

    private async ValueTask<PluginLoadResult> FailStartedSlotAsync(Slot slot, string reasonCode, string detail)
    {
        _diagnostics.Record(slot.Material.PluginId.Value, slot.Material.Version, "fault", $"{reasonCode}: {detail}");
        var stop = await StopStartedSlotAsync(slot, CancellationToken.None, unloadAfterAbandonedCallback: false).ConfigureAwait(false);
        if (stop.Stopped)
        {
            await UnloadSlotAsync(slot, removeFromMap: true, CancellationToken.None).ConfigureAwait(false);
            return PluginLoadResult.Reject(reasonCode, detail, PluginInstanceState.Faulted);
        }

        // The started instance keeps its ownership and diagnostics; a later explicit StopAndUnload
        // may finish it. Never report it as unloaded here.
        SetState(slot, PluginInstanceState.Faulted, $"{reasonCode}: {detail}; cleanup stop not confirmed: {stop.ReasonCode}: {stop.Detail}");
        return PluginLoadResult.Reject(
            reasonCode,
            $"{detail}; cleanup stop not confirmed: {stop.ReasonCode}: {stop.Detail}",
            PluginInstanceState.Faulted);
    }

    private async ValueTask<PluginUnloadResult> UnloadSlotAsync(Slot slot, bool removeFromMap, CancellationToken cancellationToken)
    {
        var plugin = slot.Plugin;
        if (plugin is null)
        {
            // Do not report the absent slot as a completed unload while a live pending ALC for this
            // version is still known. The pending record is read before the empty slot is removed.
            var known = ResolveKnownPending(slot.PluginId.Value, slot.Material?.Version);
            if (removeFromMap)
                RemoveSlot(slot);
            return known;
        }

        var material = slot.Material;
        var alcId = slot.AlcId;
        var alcName = slot.AlcName;
        var version = material.Version;
        HIS.Portal.SDK.Capabilities.ICapabilityPort? capabilityPort;
        lock (slot.Gate)
        {
            capabilityPort = slot.CapabilityPort;
            slot.CapabilityPort = null;
            slot.NavigationPort = null;
            slot.Plugin = null;
            slot.PageFactory = null;
            slot.State = PluginInstanceState.Unloaded;
        }

        // Drop the capability material reference outside the slot gate so the ALC can unload.
        (capabilityPort as IDisposable)?.Dispose();

        var observationTask = UnloadAndObserveAsync(plugin, alcName, alcId);
        plugin = null!;
        var (observation, alcReference, instanceReference) = await observationTask.ConfigureAwait(false);

        _diagnostics.RemoveInstance(material.PluginId.Value, version, alcId);
        _registry?.Remove(material.PluginId, alcId);
        _diagnostics.RecordUnload(new PluginUnloadObservation(
            DateTimeOffset.UtcNow,
            material.PluginId.Value,
            version,
            alcName,
            alcId,
            observation.Unloaded,
            observation.Pending,
            observation.Attempts,
            observation.AlcAlive,
            observation.InstanceAlive,
            observation.Detail));

        if (observation.Pending)
        {
            lock (_sync)
            {
                _pendingUnloads[PendingKey(material.PluginId.Value, version)] = new PendingUnload(
                    material.PluginId.Value,
                    alcReference,
                    instanceReference,
                    alcName,
                    alcId,
                    version,
                    observation.Detail,
                    DateTimeOffset.UtcNow);
            }

            _diagnostics.Record(material.PluginId.Value, version, "unload-pending-retained", $"{matchText(alcName, alcId)}; same-version loads are suppressed");
        }
        else
        {
            lock (_sync)
                _pendingUnloads.Remove(PendingKey(material.PluginId.Value, version));
        }

        if (removeFromMap)
            RemoveSlot(slot);

        return new PluginUnloadResult(
            observation.Unloaded,
            observation.Pending,
            observation.Attempts,
            observation.Pending ? $"{observation.Detail}; version={version}" : observation.Detail,
            alcName,
            alcId);

        static string matchText(string name, int id) => $"alc={name}; alcId={id}";
    }

    private async ValueTask<(GcObservation Observation, WeakReference Alc, WeakReference Instance)> UnloadAndObserveAsync(
        LoadedPlugin plugin,
        string alcName,
        int alcId)
    {
        var alcReference = plugin.ContextReference;
        var instanceReference = plugin.InstanceReference;
        await plugin.DisposeAsync().ConfigureAwait(false);
        plugin = null!;

        var attempts = Math.Max(1, _options.UnloadGcAttempts);
        var observation = await Task.Run(async () =>
        {
            const int delayMs = 25;
            for (var attempt = 1; attempt <= attempts; attempt++)
            {
                if (!alcReference.IsAlive)
                    return new GcObservation(true, false, attempt, false, false, $"ALC '{alcName}' collected after {attempt} attempt(s)");

                await Task.Delay(delayMs, CancellationToken.None).ConfigureAwait(false);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            var alcAlive = alcReference.IsAlive;
            var instanceAlive = instanceReference.IsAlive;
            return new GcObservation(
                Unloaded: !alcAlive,
                Pending: alcAlive,
                Attempts: attempts,
                AlcAlive: alcAlive,
                InstanceAlive: instanceAlive,
                Detail: alcAlive
                    ? $"ALC '{alcName}' is still alive after {attempts} bounded collections; UnloadPending"
                    : $"ALC '{alcName}' collected after {attempts} attempt(s)");
        }, CancellationToken.None).ConfigureAwait(false);

        return (observation, alcReference, instanceReference);
    }

    private void MarkAbandoned(
        Slot slot,
        InstanceIdentity identity,
        string phase,
        Task? call,
        bool unloadAfterCallback,
        bool startedPhase)
    {
        lock (slot.Gate)
        {
            slot.CleanupPending = true;
            if (phase != "StopAsync")
                slot.State = PluginInstanceState.Faulted;
        }

        _diagnostics.SetState(slot.PluginId.Value, slot.Material.Version, slot.AlcId, PluginInstanceState.Faulted, $"{phase} did not complete; ownership retained");
        _diagnostics.Record(slot.PluginId.Value, slot.Material.Version, "callback-abandoned", $"{phase}; alc={identity.AlcId}; ownership retained until it returns");
        _ = CleanupWhenCallbackCompletesAsync(slot, identity, call, phase, unloadAfterCallback, startedPhase);
    }

    private async Task CleanupWhenCallbackCompletesAsync(
        Slot slot,
        InstanceIdentity identity,
        Task? call,
        string phase,
        bool unloadAfterCallback,
        bool startedPhase)
    {
        var success = false;
        try
        {
            if (call is not null)
            {
                await call.ConfigureAwait(false);
                success = true;
            }
        }
        catch
        {
            success = false;
        }

        var acquired = false;
        for (var attempt = 0; attempt < 4 && !acquired; attempt++)
        {
            try
            {
                acquired = await slot.Transition.WaitAsync(_options.TransitionTimeout).ConfigureAwait(false);
            }
            catch
            {
                acquired = false;
            }

            if (!acquired)
                await Task.Delay(50).ConfigureAwait(false);
        }

        if (!acquired)
        {
            _diagnostics.Record(slot.PluginId.Value, slot.Material.Version, "cleanup-blocked", $"{phase} returned but another lifecycle transition still owns the slot; retry on the next lifecycle operation");
            return;
        }

        try
        {
            _diagnostics.Record(slot.PluginId.Value, slot.Material.Version, "callback-returned", $"{phase}; started={success}");
            if (!IsCurrentIdentity(slot, identity.AlcId, identity.Generation))
            {
                _diagnostics.Record(slot.PluginId.Value, slot.Material.Version, "cleanup-stale", $"{phase}; the slot/ALC was replaced; late work is dropped");
                return;
            }

            lock (slot.Gate)
                slot.CleanupPending = false;

            switch (phase)
            {
                case "StartAsync":
                    if (success)
                    {
                        lock (slot.Gate)
                        {
                            slot.EverStarted = true;
                            slot.StopCompleted = false;
                            slot.State = PluginInstanceState.Faulted;
                        }

                        await CleanupLateStartedAsync(slot, unloadAfterCallback).ConfigureAwait(false);
                    }
                    else if (unloadAfterCallback)
                    {
                        lock (slot.Gate)
                            slot.State = PluginInstanceState.Faulted;
                        await UnloadSlotAsync(slot, removeFromMap: true, CancellationToken.None).ConfigureAwait(false);
                    }
                    else
                    {
                        lock (slot.Gate)
                            slot.State = PluginInstanceState.Faulted;
                    }

                    break;

                case "InitializeAsync":
                    lock (slot.Gate)
                        slot.State = PluginInstanceState.Faulted;
                    if (unloadAfterCallback)
                        await UnloadSlotAsync(slot, removeFromMap: true, CancellationToken.None).ConfigureAwait(false);
                    break;

                case "CreatePageFactory":
                    lock (slot.Gate)
                        slot.State = PluginInstanceState.Faulted;
                    if (slot.EverStarted)
                        await CleanupLateStartedAsync(slot, unloadAfterCallback).ConfigureAwait(false);
                    else if (unloadAfterCallback)
                        await UnloadSlotAsync(slot, removeFromMap: true, CancellationToken.None).ConfigureAwait(false);
                    break;

                case "StopAsync":
                    if (success)
                    {
                        lock (slot.Gate)
                        {
                            slot.State = PluginInstanceState.Stopped;
                            slot.StopCompleted = true;
                            slot.StopPending = false;
                        }

                        SetState(slot, PluginInstanceState.Stopped);
                        if (unloadAfterCallback)
                            await UnloadSlotAsync(slot, removeFromMap: true, CancellationToken.None).ConfigureAwait(false);
                    }
                    else
                    {
                        lock (slot.Gate)
                        {
                            slot.State = PluginInstanceState.Faulted;
                            slot.StopCompleted = false;
                            slot.StopPending = false;
                        }

                        SetState(slot, PluginInstanceState.Faulted, "late StopAsync failed; the instance is not unloaded");
                    }

                    break;

                default:
                    // CanStopAsync was not authorized: keep the instance faulted/owned, never unload.
                    lock (slot.Gate)
                    {
                        slot.State = PluginInstanceState.Faulted;
                        slot.StopCompleted = false;
                    }

                    SetState(slot, PluginInstanceState.Faulted, "late CanStopAsync returned; a new explicit stop decision is required");
                    break;
            }
        }
        catch (Exception ex)
        {
            _diagnostics.Record(slot.PluginId.Value, slot.Material.Version, "cleanup-error", ex.GetBaseException().Message);
        }
        finally
        {
            slot.Transition.Release();
        }
    }

    private async ValueTask CleanupLateStartedAsync(Slot slot, bool unloadAfterCallback)
    {
        var stop = await StopStartedSlotAsync(slot, CancellationToken.None, unloadAfterCallback).ConfigureAwait(false);
        if (stop.Stopped && unloadAfterCallback)
            await UnloadSlotAsync(slot, removeFromMap: true, CancellationToken.None).ConfigureAwait(false);
    }

    private void ScheduleAutoStop(Slot slot, int alcId, long generation, bool alreadyPending)
    {
        if (alreadyPending)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (_options.AutoStopStartDelay > TimeSpan.Zero)
                    await Task.Delay(_options.AutoStopStartDelay, CancellationToken.None).ConfigureAwait(false);

                var wait = await WaitTransitionAsync(slot, CancellationToken.None).ConfigureAwait(false);
                if (wait != TransitionWait.Acquired)
                {
                    _diagnostics.Record(slot.PluginId.Value, slot.Material.Version, "auto-stop-stale", "the slot transition was not available; the old request is dropped");
                    return;
                }

                try
                {
                    if (!IsCurrentIdentity(slot, alcId, generation))
                    {
                        _diagnostics.Record(slot.PluginId.Value, slot.Material.Version, "auto-stop-stale", $"alc={alcId}; generation={generation}; the instance was replaced");
                        return;
                    }

                    lock (slot.Gate)
                    {
                        if (slot.PageReferences != 0 || slot.State != PluginInstanceState.Started)
                        {
                            _diagnostics.Record(slot.PluginId.Value, slot.Material.Version, "auto-stop-skipped", $"pageReferences={slot.PageReferences}; state={slot.State}");
                            return;
                        }
                    }

                    if (AutoStopRequiresCoordinator)
                    {
                        if (AutoStopGate is null)
                        {
                            _diagnostics.Record(slot.PluginId.Value, slot.Material.Version, "auto-stop-uncoordinated",
                                "the S4 composition requires the shared stop coordinator; the instance keeps serving");
                            return;
                        }

                        if (!await AutoStopGate(slot.PluginId.Value, CancellationToken.None).ConfigureAwait(false))
                        {
                            _diagnostics.Record(slot.PluginId.Value, slot.Material.Version, "auto-stop-gated",
                                "the shared S4 stop gate refused the automatic stop; the instance keeps serving");
                            return;
                        }

                        // The gate delegate performs the complete coordinated stop/unload while this
                        // worker still owns slot.Transition; calling StopAndUnloadSlotAsync here would
                        // re-enter the transition wait and deadlock.
                        _diagnostics.Record(slot.PluginId.Value, slot.Material.Version, "auto-stop-coordinated",
                            "the shared S4 stop coordinator completed the automatic stop");
                        return;
                    }

                    if (AutoStopGate is not null
                        && !await AutoStopGate(slot.PluginId.Value, CancellationToken.None).ConfigureAwait(false))
                    {
                        _diagnostics.Record(slot.PluginId.Value, slot.Material.Version, "auto-stop-gated",
                            "the shared S4 stop gate refused the automatic stop; the instance keeps serving");
                        return;
                    }

                    var result = await StopAndUnloadSlotAsync(slot, CancellationToken.None).ConfigureAwait(false);
                    _diagnostics.Record(slot.PluginId.Value, slot.Material.Version, "auto-stop-result", $"unloaded={result.Unloaded}; pending={result.Pending}; {result.Detail}");
                }
                finally
                {
                    slot.Transition.Release();
                }
            }
            catch (Exception ex)
            {
                _diagnostics.Record(slot.PluginId.Value, slot.Material.Version, "auto-stop-error", ex.GetBaseException().Message);
            }
        });
    }

    private bool CanLoadVersion(string pluginId, string version, out string detail)
    {
        var key = PendingKey(pluginId, version);
        PendingUnload? pending = null;
        var reclaimed = false;
        lock (_sync)
        {
            if (_pendingUnloads.TryGetValue(key, out var existing))
            {
                if (existing.AlcReference.IsAlive)
                {
                    pending = existing;
                }
                else
                {
                    _pendingUnloads.Remove(key);
                    reclaimed = true;
                }
            }
        }

        if (pending is not null)
        {
            detail = $"{PluginRuntimeReasonCodes.UnloadPending}: alc={pending.AlcName}; version={version}; old ALC is still alive";
            _diagnostics.Record(pluginId, version, "unload-suppressed", detail);
            return false;
        }

        if (reclaimed)
            _diagnostics.Record(pluginId, version, "unload-reclaimed", "the retained ALC was collected; same-version loads are allowed again");
        detail = string.Empty;
        return true;
    }

    private async ValueTask<CallOutcome<T>> RunBoundedValueAsync<T>(
        Func<CancellationToken, Task<T>> action,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string phase)
    {
        var cts = new CancellationTokenSource();
        using var registration = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(static state => BeginCancel((CancellationTokenSource)state!), cts)
            : default;

        Task<T> call;
        try
        {
            call = Task.Run(() => action(cts.Token), CancellationToken.None);
        }
        catch (Exception ex)
        {
            SafeDispose(cts);
            return CallOutcome<T>.Faulted(ex);
        }

        return await ObserveAsync(call, cts, timeout, cancellationToken, phase).ConfigureAwait(false);
    }

    private async ValueTask<CallOutcome> RunBoundedCallAsync(
        Func<CancellationToken, Task> action,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string phase)
    {
        var cts = new CancellationTokenSource();
        using var registration = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(static state => BeginCancel((CancellationTokenSource)state!), cts)
            : default;

        Task call;
        try
        {
            call = Task.Run(() => action(cts.Token), CancellationToken.None);
        }
        catch (Exception ex)
        {
            SafeDispose(cts);
            return CallOutcome.Faulted(ex);
        }

        return await ObserveCallAsync(call, cts, timeout, cancellationToken, phase).ConfigureAwait(false);
    }

    private static async ValueTask<CallOutcome> ObserveCallAsync(
        Task call,
        CancellationTokenSource cts,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string phase)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                BeginCancel(cts);
                return CallOutcome.AbandonedCall(call, $"{phase} cancelled by the caller");
            }

            if (call.IsCompleted)
            {
                SafeDispose(cts);
                try
                {
                    await call.ConfigureAwait(false);
                    return new CallOutcome(false, null, null, "completed");
                }
                catch (Exception ex)
                {
                    return CallOutcome.Faulted(ex);
                }
            }

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                BeginCancel(cts);
                return CallOutcome.AbandonedCall(call, $"{phase} exceeded {timeout}");
            }

            var slice = remaining < TimeSpan.FromMilliseconds(CancellationPollMs)
                ? remaining
                : TimeSpan.FromMilliseconds(CancellationPollMs);
            await Task.WhenAny(call, Task.Delay(slice, CancellationToken.None)).ConfigureAwait(false);
        }
    }

    private static async ValueTask<CallOutcome<T>> ObserveAsync<T>(
        Task<T> call,
        CancellationTokenSource cts,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string phase)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                BeginCancel(cts);
                return CallOutcome<T>.AbandonedCall(call, $"{phase} cancelled by the caller");
            }

            if (call.IsCompleted)
            {
                SafeDispose(cts);
                try
                {
                    return CallOutcome<T>.Completed(await call.ConfigureAwait(false));
                }
                catch (Exception ex)
                {
                    return CallOutcome<T>.Faulted(ex);
                }
            }

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                BeginCancel(cts);
                return CallOutcome<T>.AbandonedCall(call, $"{phase} exceeded {timeout}");
            }

            var slice = remaining < TimeSpan.FromMilliseconds(CancellationPollMs)
                ? remaining
                : TimeSpan.FromMilliseconds(CancellationPollMs);
            await Task.WhenAny(call, Task.Delay(slice, CancellationToken.None)).ConfigureAwait(false);
        }
    }

    private static void BeginCancel(CancellationTokenSource cts) =>
        _ = Task.Run(() =>
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // A plugin cancellation callback may fail; it must not escape the background cancel.
            }
            finally
            {
                cts.Dispose();
            }
        });

    private static void SafeDispose(CancellationTokenSource cts)
    {
        try
        {
            cts.Dispose();
        }
        catch
        {
            // Best effort.
        }
    }

    private InstanceIdentity Identity(Slot slot, long generation) => new(slot, slot.AlcId, generation, slot.Material.Version);

    private bool IsCurrentIdentity(Slot slot, int alcId, long generation)
    {
        lock (_sync)
        {
            if (!_slots.TryGetValue(slot.PluginId.Value, out var current) || !ReferenceEquals(current, slot))
                return false;
            lock (slot.Gate)
                return slot.AlcId == alcId && slot.Generation == generation;
        }
    }

    private void SetState(Slot slot, PluginInstanceState state, string? detail = null) =>
        _diagnostics.SetState(slot.PluginId.Value, slot.Material.Version, slot.AlcId, state, detail);

    private Slot GetOrCreateSlot(PluginId pluginId)
    {
        lock (_sync)
        {
            if (_slots.TryGetValue(pluginId.Value, out var existing))
                return existing;

            var slot = new Slot(pluginId);
            _slots[pluginId.Value] = slot;
            return slot;
        }
    }

    private Slot? FindSlot(PluginId pluginId)
    {
        lock (_sync)
            return _slots.TryGetValue(pluginId.Value, out var slot) ? slot : null;
    }

    private bool IsCurrentSlot(Slot slot)
    {
        lock (_sync)
            return _slots.TryGetValue(slot.PluginId.Value, out var current) && ReferenceEquals(current, slot);
    }

    private void RemoveSlot(Slot slot)
    {
        lock (_sync)
        {
            if (_slots.TryGetValue(slot.PluginId.Value, out var current) && ReferenceEquals(current, slot))
                _slots.Remove(slot.PluginId.Value);
        }
    }

    private void RemoveEmptySlot(Slot slot)
    {
        // Only the transition owner calls this. The whole identity check plus the empty condition plus
        // removal stays in one short _sync -> slot.Gate critical section. Never call RemoveSlot from
        // inside slot.Gate: GetState/IsCurrentIdentity take _sync before slot.Gate, so the reverse
        // order would deadlock. The removal is still conditional on the exact current slot identity.
        lock (_sync)
        {
            if (!_slots.TryGetValue(slot.PluginId.Value, out var current) || !ReferenceEquals(current, slot))
                return;

            lock (slot.Gate)
            {
                if (slot.Plugin is null && !slot.CleanupPending && !slot.StopPending && slot.PageReferences == 0)
                    _slots.Remove(slot.PluginId.Value);
            }
        }
    }

    private async ValueTask<TransitionWait> WaitTransitionAsync(Slot slot, CancellationToken cancellationToken)
    {
        try
        {
            return await slot.Transition.WaitAsync(_options.TransitionTimeout, cancellationToken).ConfigureAwait(false)
                ? TransitionWait.Acquired
                : TransitionWait.TimedOut;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return TransitionWait.Cancelled;
        }
    }

    private bool IsAccepting => Volatile.Read(ref _disposeState) == Active;

    private void EnsureActive()
    {
        if (!IsAccepting)
            throw new ObjectDisposedException(nameof(PluginRuntime));
    }

    /// <summary>
    /// Resolves a repeated unload request when no live slot remains. A live weak reference is still a
    /// pending unload (never "completed"); dead references are reclaimed and only then may the caller
    /// see Unloaded=true. Records for other versions of the same plugin are left untouched.
    /// </summary>
    private PluginUnloadResult ResolveKnownPending(string pluginId, string? version)
    {
        var reclaimed = new List<PendingUnload>();
        PendingUnload? alive = null;
        lock (_sync)
        {
            foreach (var pair in _pendingUnloads.ToArray())
            {
                var pending = pair.Value;
                if (!string.Equals(pending.PluginId, pluginId, StringComparison.Ordinal))
                    continue;
                if (version is not null && !string.Equals(pending.Version, version, StringComparison.Ordinal))
                    continue;

                if (!pending.AlcReference.IsAlive)
                {
                    _pendingUnloads.Remove(pair.Key);
                    reclaimed.Add(pending);
                }
                else if (alive is null || pending.AtUtc > alive.AtUtc)
                {
                    alive = pending;
                }
            }
        }

        foreach (var pending in reclaimed)
        {
            _diagnostics.Record(
                pluginId,
                pending.Version,
                "unload-reclaimed",
                $"alc={pending.AlcName}; alcId={pending.AlcId}; the retained ALC was collected");
        }

        if (alive is not null)
        {
            var detail = $"{PluginRuntimeReasonCodes.UnloadPending}: alc={alive.AlcName}; alcId={alive.AlcId}; version={alive.Version}; old ALC is still alive";
            _diagnostics.Record(pluginId, alive.Version, "unload-pending-reported", detail);
            return PluginUnloadResult.PendingResult(detail, alive.AlcName, alive.AlcId);
        }

        if (reclaimed.Count > 0)
        {
            var last = reclaimed[^1];
            return new PluginUnloadResult(
                true,
                false,
                0,
                $"previous ALC collected; version={last.Version}; alc={last.AlcName}; alcId={last.AlcId}",
                last.AlcName,
                last.AlcId);
        }

        return new PluginUnloadResult(true, false, 0, "no instance", string.Empty, 0);
    }
    private static string PendingKey(string pluginId, string version) => pluginId + "\u001f" + version;

    internal sealed class Slot
    {
        public Slot(PluginId pluginId)
        {
            PluginId = pluginId;
            Material = null!;
        }

        public object Gate { get; } = new();

        public PluginId PluginId { get; }

        public VerifiedLoadMaterial Material { get; set; }

        public LoadedPlugin? Plugin { get; set; }

        public IPluginPageFactory? PageFactory { get; set; }

        /// <summary>Capability proxy of the current instance; disposed when the instance is unloaded.</summary>
        public HIS.Portal.SDK.Capabilities.ICapabilityPort? CapabilityPort { get; set; }

        /// <summary>Navigation proxy of the current instance.</summary>
        public HIS.Portal.SDK.Routing.INavigationPort? NavigationPort { get; set; }

        public PluginInstanceState State { get; set; } = PluginInstanceState.Discovered;

        public bool EverStarted { get; set; }

        public bool StopCompleted { get; set; }

        public bool StopPending { get; set; }

        public bool CleanupPending { get; set; }

        public bool AutoStopPending { get; set; }

        public int PageReferences { get; set; }

        public int AlcId { get; set; }

        public string AlcName { get; set; } = string.Empty;

        public long Generation { get; set; }

        public SemaphoreSlim Transition { get; } = new(1, 1);
    }

    private sealed class PendingUnload(
        string pluginId,
        WeakReference alcReference,
        WeakReference instanceReference,
        string alcName,
        int alcId,
        string version,
        string detail,
        DateTimeOffset atUtc)
    {
        public string PluginId { get; } = pluginId;

        public WeakReference AlcReference { get; } = alcReference;

        public WeakReference InstanceReference { get; } = instanceReference;

        public string AlcName { get; } = alcName;

        public int AlcId { get; } = alcId;

        public string Version { get; } = version;

        public string Detail { get; } = detail;

        public DateTimeOffset AtUtc { get; } = atUtc;
    }

    private readonly record struct InstanceIdentity(Slot Slot, int AlcId, long Generation, string Version);

    private sealed record GcObservation(bool Unloaded, bool Pending, int Attempts, bool AlcAlive, bool InstanceAlive, string Detail);

    private sealed record CallOutcome(bool Abandoned, Exception? Error, Task? Call, string Detail)
    {
        public static CallOutcome Faulted(Exception error) => new(false, error, null, error.GetBaseException().Message);

        public static CallOutcome AbandonedCall(Task call, string detail) => new(true, null, call, detail);
    }

    private sealed record CallOutcome<T>(bool Abandoned, Exception? Error, Task? Call, string Detail, T? Value)
    {
        public static CallOutcome<T> Completed(T value) => new(false, null, null, "completed", value);

        public static CallOutcome<T> Faulted(Exception error) => new(false, error, null, error.GetBaseException().Message, default);

        public static CallOutcome<T> AbandonedCall(Task call, string detail) => new(true, null, call, detail, default);
    }

    private enum TransitionWait
    {
        Acquired,
        TimedOut,
        Cancelled,
    }

    private sealed class PluginContext(
        PluginId pluginId,
        string version,
        ISessionContext session,
        HIS.Portal.SDK.Capabilities.ICapabilityPort capabilities,
        HIS.Portal.SDK.Routing.INavigationPort navigation) : IPluginContext
    {
        public PluginId PluginId { get; } = pluginId;

        public string Version { get; } = version;

        public ISessionContext Session { get; } = session;

        public HIS.Portal.SDK.Capabilities.ICapabilityPort Capabilities { get; } = capabilities;

        public HIS.Portal.SDK.Routing.INavigationPort Navigation { get; } = navigation;
    }
}

/// <summary>
/// Thrown when a page is requested while no authenticated, unlocked session exists. It derives from
/// <see cref="InvalidOperationException"/> so existing host code treats it as an admission failure and
/// callers can read the stable <see cref="ReasonCode"/>.
/// </summary>
public sealed class PluginSessionRequiredException(string message, string reasonCode) : InvalidOperationException(message)
{
    public string ReasonCode { get; } = reasonCode;
}











