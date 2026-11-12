using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Capabilities;
using HIS.Portal.SDK.Manifest;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Runtime.Security;

public sealed record PluginSecurityOptions
{
    /// <summary>How old the S1 verification evidence may be before it must be refreshed.</summary>
    public TimeSpan TrustEvidenceMaxAge { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Mandatory audit writes are bounded; a timeout is "unknown" and never allows.</summary>
    public TimeSpan AuditTimeout { get; init; } = TimeSpan.FromSeconds(2);

    public bool RequirePublisherTrustEvidence { get; init; } = true;
}

public sealed record RouteSecurityRequest(
    PluginId PluginId,
    string RouteId,
    string Version,
    VerifiedLoadMaterial? Material,
    string? CurrentCommittedVersion = null,
    bool IsCrossPlugin = false,
    PluginId? SourcePluginId = null,
    VerifiedLoadMaterial? SourceMaterial = null);

public sealed record CapabilitySecurityRequest(
    PluginId PluginId,
    string Version,
    VerifiedLoadMaterial? Material,
    string Capability,
    string Resource,
    string? AdditionalPermission = null,
    string? CurrentCommittedVersion = null);

/// <summary>One security decision. The audit id is present only when the mandatory record was written.</summary>
public sealed record SecurityDecision(
    bool Allowed,
    string ReasonCode,
    string? AuditId,
    SecurityLayer Layer,
    string? PolicyId,
    SessionBinding Binding,
    long PolicyRevision = 0)
{
    public static SecurityDecision Deny(string reasonCode, SecurityLayer layer, SessionBinding binding, string? auditId = null) =>
        new(false, reasonCode, auditId, layer, null, binding);
}

/// <summary>
/// The S4 four-layer security service. Every route/capability decision independently re-evaluates:
/// publisher trust, installation approval, the platform capability actually granted by site policy,
/// and the current user's job-title/permission/resource scope. Route requirements are mandatory: a
/// route with no site requirement is denied rather than inheriting a capability grant.
///
/// Mandatory decisions are audited before they are returned. An allow is returned only after the
/// audit sink confirmed the write; a failed, timed-out or unknown audit is a denial with no side
/// effect.
/// </summary>
public sealed class PluginSecurityService
{
    private readonly ISitePolicySource _policySource;
    private readonly IAuditSink _audit;
    private readonly RuntimeSessionManager _sessions;
    private readonly TimeProvider _time;
    private readonly PluginSecurityOptions _options;
    private long _policyRevision;
    private string? _lastPolicyId;
    private long _lastPolicySequence = long.MinValue;

    /// <summary>
    /// Content revision of the loaded site policy. It only changes when the policy identity/sequence
    /// changes (or the policy becomes unavailable), so a route candidate can prove at the commit
    /// boundary that the policy it was authorized under is still the policy in force.
    /// </summary>
    public long PolicyRevision => Volatile.Read(ref _policyRevision);

    /// <summary>Test hook: simulates a concurrent policy reload invalidating an in-flight allow.</summary>
    internal void InvalidatePolicyForTest() => Interlocked.Increment(ref _policyRevision);

    public PluginSecurityService(
        ISitePolicySource policySource,
        IAuditSink audit,
        RuntimeSessionManager sessions,
        TimeProvider? time = null,
        PluginSecurityOptions? options = null)
    {
        _policySource = policySource ?? throw new ArgumentNullException(nameof(policySource));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
        _time = time ?? TimeProvider.System;
        _options = options ?? new PluginSecurityOptions();
    }

    public PluginSecurityOptions Options => _options;

    public async ValueTask<SecurityDecision> CheckRouteAsync(
        RouteSecurityRequest request,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var decisionSession = _sessions.Evaluate();
        var evaluation = await EvaluateRouteCoreAsync(request, decisionSession, cancellationToken).ConfigureAwait(false);
        var policyRevision = evaluation.PolicyRevision;
        return await AuditAsync(
            request.PluginId,
            request.Version,
            capability: null,
            resource: $"{request.PluginId.Value}/{request.RouteId}",
            evaluation,
            decisionSession,
            policyRevision,
            correlationId,
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<SecurityDecision> CheckCapabilityAsync(
        CapabilitySecurityRequest request,
        string correlationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var decisionSession = _sessions.Evaluate();
        var evaluation = await EvaluateCapabilityCoreAsync(request, decisionSession, cancellationToken).ConfigureAwait(false);
        var policyRevision = evaluation.PolicyRevision;
        return await AuditAsync(
            request.PluginId,
            request.Version,
            request.Capability,
            request.Resource,
            evaluation,
            decisionSession,
            policyRevision,
            correlationId,
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<Evaluation> EvaluateRouteCoreAsync(
        RouteSecurityRequest request,
        RuntimeSessionSnapshot session,
        CancellationToken cancellationToken)
    {
        var binding = new SessionBinding(session.SessionId, session.Epoch, session.AuthorizationVersion, session.State);
        var sessionFailure = CheckSession(session, binding);
        if (sessionFailure is not null)
            return sessionFailure.Value;

        var trust = CheckPublisher(request.Material, request.PluginId, request.Version, binding);
        if (!trust.Allowed)
            return trust;

        var policy = await LoadPolicyAsync(binding, cancellationToken).ConfigureAwait(false);
        if (!policy.Allowed)
            return policy;
        var decisionRevision = policy.PolicyRevision;

        var installation = CheckInstallation(
            policy.SitePolicy!,
            request.PluginId,
            request.Version,
            request.CurrentCommittedVersion,
            binding);
        if (!installation.Allowed)
            return installation with { PolicyRevision = decisionRevision };

        var platform = CheckRoutePlatform(policy.SitePolicy!, request, binding);
        if (!platform.Allowed)
            return platform with { PolicyRevision = decisionRevision };

        return CheckRouteUser(policy.SitePolicy!, request, session, binding) with { PolicyRevision = decisionRevision };
    }

    private async ValueTask<Evaluation> EvaluateCapabilityCoreAsync(
        CapabilitySecurityRequest request,
        RuntimeSessionSnapshot session,
        CancellationToken cancellationToken)
    {
        var binding = new SessionBinding(session.SessionId, session.Epoch, session.AuthorizationVersion, session.State);
        var sessionFailure = CheckSession(session, binding);
        if (sessionFailure is not null)
            return sessionFailure.Value;

        var trust = CheckPublisher(request.Material, request.PluginId, request.Version, binding);
        if (!trust.Allowed)
            return trust;

        var policy = await LoadPolicyAsync(binding, cancellationToken).ConfigureAwait(false);
        if (!policy.Allowed)
            return policy;
        var decisionRevision = policy.PolicyRevision;

        var installation = CheckInstallation(
            policy.SitePolicy!,
            request.PluginId,
            request.Version,
            request.CurrentCommittedVersion,
            binding);
        if (!installation.Allowed)
            return installation with { PolicyRevision = decisionRevision };

        var platform = CheckCapabilityPlatform(policy.SitePolicy!, request, binding);
        if (!platform.Allowed)
            return platform with { PolicyRevision = decisionRevision };

        return CheckCapabilityUser(policy.SitePolicy!, request, session, binding) with { PolicyRevision = decisionRevision };
    }

    private Evaluation? CheckSession(RuntimeSessionSnapshot session, SessionBinding binding)
    {
        if (session.State == RuntimeSessionState.Authenticated && session.Principal is not null)
            return null;

        var reason = session.State switch
        {
            RuntimeSessionState.Locked => S4ReasonCodes.SessionLocked,
            RuntimeSessionState.Expired => S4ReasonCodes.SessionExpired,
            RuntimeSessionState.Frozen => S4ReasonCodes.SessionFrozen,
            _ => S4ReasonCodes.SessionUnavailable,
        };
        return Evaluation.Deny(reason, SecurityLayer.Session, binding);
    }

    private Evaluation CheckPublisher(
        VerifiedLoadMaterial? material,
        PluginId pluginId,
        string version,
        SessionBinding binding)
    {
        if (!_options.RequirePublisherTrustEvidence)
            return Evaluation.Allow(binding);

        if (material is null)
            return Evaluation.Deny(S4ReasonCodes.TrustEvidenceMissing, SecurityLayer.PublisherTrust, binding);

        if (!string.Equals(material.PluginId.Value, pluginId.Value, StringComparison.Ordinal)
            || !string.Equals(material.Version, version, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(material.PackageHash))
        {
            return Evaluation.Deny(S4ReasonCodes.PublisherUntrusted, SecurityLayer.PublisherTrust, binding);
        }

        if (string.IsNullOrWhiteSpace(material.TrustSequence))
            return Evaluation.Deny(S4ReasonCodes.TrustEvidenceMissing, SecurityLayer.PublisherTrust, binding);

        if (string.IsNullOrWhiteSpace(material.RevocationSequence))
            return Evaluation.Deny(S4ReasonCodes.RevocationEvidenceMissing, SecurityLayer.PublisherTrust, binding);

        if (material.VerifiedAt == default
            || _time.GetUtcNow() - material.VerifiedAt > _options.TrustEvidenceMaxAge)
        {
            return Evaluation.Deny(S4ReasonCodes.TrustEvidenceStale, SecurityLayer.PublisherTrust, binding);
        }

        return Evaluation.Allow(binding);
    }

    private async ValueTask<Evaluation> LoadPolicyAsync(SessionBinding binding, CancellationToken cancellationToken)
    {
        SitePolicyEvaluation policy;
        try
        {
            policy = await _policySource.LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _policyRevision);
            return Evaluation.Deny(S4ReasonCodes.PolicyInvalid, SecurityLayer.InstallationApproval, binding);
        }

        if (policy.Valid)
        {
            TrackPolicy(policy.Policy!);
            return Evaluation.Allow(binding, policy.Policy!.PolicyId, policy.Policy, PolicyRevision);
        }

        // A policy that is missing/expired/rolled back is a different authorization basis; bump the
        // revision so any in-flight candidate cannot commit under the old one.
        Interlocked.Increment(ref _policyRevision);
        var reason = policy.Status switch
        {
            SitePolicyStatus.Missing => S4ReasonCodes.PolicyMissing,
            SitePolicyStatus.Expired => S4ReasonCodes.PolicyExpired,
            SitePolicyStatus.SequenceRegression => S4ReasonCodes.PolicySequenceRegression,
            _ => S4ReasonCodes.PolicyInvalid,
        };
        return Evaluation.Deny(reason, SecurityLayer.InstallationApproval, binding);
    }

    private void TrackPolicy(SitePolicy policy)
    {
        var changed = !string.Equals(_lastPolicyId, policy.PolicyId, StringComparison.Ordinal)
                      || _lastPolicySequence != policy.Sequence;
        if (!changed)
            return;

        _lastPolicyId = policy.PolicyId;
        _lastPolicySequence = policy.Sequence;
        Interlocked.Increment(ref _policyRevision);
    }

    private Evaluation CheckInstallation(
        SitePolicy policy,
        PluginId pluginId,
        string version,
        string? currentCommittedVersion,
        SessionBinding binding)
    {
        var rule = policy.FindInstallationRule(pluginId.Value);
        if (rule is null)
            return Evaluation.Deny(S4ReasonCodes.InstallationNotApproved, SecurityLayer.InstallationApproval, binding);

        if (!VersionRange.TrySatisfies(rule.VersionRange, version, out var satisfies) || !satisfies)
            return Evaluation.Deny(S4ReasonCodes.VersionNotApproved, SecurityLayer.InstallationApproval, binding);

        if (!policy.AllowDowngrade
            && !string.IsNullOrWhiteSpace(currentCommittedVersion)
            && Version.TryParse(currentCommittedVersion, out var current)
            && Version.TryParse(version, out var candidate)
            && candidate < current)
        {
            return Evaluation.Deny(S4ReasonCodes.DowngradeNotApproved, SecurityLayer.InstallationApproval, binding);
        }

        return Evaluation.Allow(binding, policy.PolicyId);
    }

    private Evaluation CheckRoutePlatform(SitePolicy policy, RouteSecurityRequest request, SessionBinding binding)
    {
        // Opening one's own route is the platform default; it still needs the installation + user
        // layers. A cross-plugin open needs BOTH the target manifest declaration AND an explicit
        // navigation.openExternal:<target> grant on the source plugin.
        if (!request.IsCrossPlugin)
            return Evaluation.Allow(binding, policy.PolicyId);

        var targetManifest = ParseManifest(request.Material);
        if (targetManifest is null)
            return Evaluation.Deny(S4ReasonCodes.ExternalOpenNotDeclared, SecurityLayer.PlatformCapability, binding);

        var route = targetManifest.Routes.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, request.RouteId, StringComparison.Ordinal));
        if (route is null || !route.AcceptsExternalOpen)
            return Evaluation.Deny(S4ReasonCodes.ExternalOpenNotDeclared, SecurityLayer.PlatformCapability, binding);

        if (request.SourcePluginId is null || request.SourcePluginId.Value.IsEmpty)
            return Evaluation.Deny(S4ReasonCodes.ExternalSourceMissing, SecurityLayer.PlatformCapability, binding);

        var capability = $"navigation.openExternal:{request.PluginId.Value}";
        var grants = policy.GrantsFor(request.SourcePluginId.Value.Value);
        if (!grants.Contains(capability))
            return Evaluation.Deny(S4ReasonCodes.ExternalOpenNotGranted, SecurityLayer.PlatformCapability, binding);

        var sourceManifest = ParseManifest(request.SourceMaterial);
        if (sourceManifest is null
            || !sourceManifest.Capabilities.Contains(capability, StringComparer.Ordinal))
        {
            return Evaluation.Deny(S4ReasonCodes.CapabilityNotRequested, SecurityLayer.PlatformCapability, binding);
        }

        return Evaluation.Allow(binding, policy.PolicyId);
    }

    private Evaluation CheckCapabilityPlatform(SitePolicy policy, CapabilitySecurityRequest request, SessionBinding binding)
    {
        if (!ManifestSyntax.TryValidatePermission(request.Capability, out _))
            return Evaluation.Deny(S4ReasonCodes.CapabilityRequestInvalid, SecurityLayer.PlatformCapability, binding);

        if (!string.IsNullOrWhiteSpace(request.AdditionalPermission)
            && !ManifestSyntax.TryValidatePermission(request.AdditionalPermission, out _))
        {
            return Evaluation.Deny(S4ReasonCodes.CapabilityRequestInvalid, SecurityLayer.PlatformCapability, binding);
        }

        var manifest = ParseManifest(request.Material);
        if (manifest is null || !manifest.Capabilities.Contains(request.Capability, StringComparer.Ordinal))
            return Evaluation.Deny(S4ReasonCodes.CapabilityNotRequested, SecurityLayer.PlatformCapability, binding);

        if (!policy.GrantsFor(request.PluginId.Value).Contains(request.Capability))
            return Evaluation.Deny(S4ReasonCodes.CapabilityNotGranted, SecurityLayer.PlatformCapability, binding);

        return Evaluation.Allow(binding, policy.PolicyId);
    }

    private Evaluation CheckRouteUser(
        SitePolicy policy,
        RouteSecurityRequest request,
        RuntimeSessionSnapshot session,
        SessionBinding binding)
    {
        var requirement = policy.FindRouteRequirement(request.PluginId.Value, request.RouteId);
        if (requirement is null)
            return Evaluation.Deny(S4ReasonCodes.RouteRequirementMissing, SecurityLayer.UserPermission, binding);

        var principal = session.Principal!;
        if (requirement.Permissions.Any(permission => !principal.ApprovedScopes.Contains(permission)))
            return Evaluation.Deny(S4ReasonCodes.PermissionDenied, SecurityLayer.UserPermission, binding);

        if (requirement.JobTitles is { Count: > 0 }
            && !requirement.JobTitles.Any(title => principal.JobTitles.Contains(title, StringComparer.Ordinal)))
        {
            return Evaluation.Deny(S4ReasonCodes.JobTitleDenied, SecurityLayer.UserPermission, binding);
        }

        if (!string.IsNullOrWhiteSpace(requirement.ResourceScope)
            && !principal.ApprovedScopes.Contains(requirement.ResourceScope))
        {
            return Evaluation.Deny(S4ReasonCodes.ResourceScopeDenied, SecurityLayer.UserPermission, binding);
        }

        return Evaluation.Allow(binding, policy.PolicyId);
    }

    private Evaluation CheckCapabilityUser(
        SitePolicy policy,
        CapabilitySecurityRequest request,
        RuntimeSessionSnapshot session,
        SessionBinding binding)
    {
        var principal = session.Principal!;
        var required = policy.PermissionRequirementsFor(request.PluginId.Value, request.Capability).ToList();
        if (!string.IsNullOrWhiteSpace(request.AdditionalPermission))
            required.Add(request.AdditionalPermission);

        if (required.Any(permission => !principal.ApprovedScopes.Contains(permission)))
            return Evaluation.Deny(S4ReasonCodes.PermissionDenied, SecurityLayer.UserPermission, binding);

        return Evaluation.Allow(binding, policy.PolicyId);
    }

    private async ValueTask<SecurityDecision> AuditAsync(
        PluginId pluginId,
        string? version,
        string? capability,
        string resource,
        Evaluation evaluation,
        RuntimeSessionSnapshot decisionSession,
        long decisionPolicyRevision,
        string correlationId,
        CancellationToken cancellationToken)
    {
        // The audit subject is the snapshot the decision was actually made against, never a later
        // Current lookup: a session switch during the mandatory write must not be mis-attributed.
        var record = new AuditRecord
        {
            AuditId = "audit-" + Guid.NewGuid().ToString("N"),
            TimestampUtc = _time.GetUtcNow(),
            CorrelationId = AuditHash.SafeCorrelation(correlationId),
            SessionIdHash = SessionDigest.Of(decisionSession.SessionId),
            UserIdHash = decisionSession.Principal?.SubjectDigest ?? "anonymous",
            PluginId = pluginId.Value,
            PluginVersion = version,
            Capability = capability,
            Resource = AuditHash.OpaqueResource(resource),
            Decision = evaluation.Allowed ? S4AuditDecisions.Allow : S4AuditDecisions.Deny,
            ReasonCode = evaluation.ReasonCode,
            ActorType = S4AuditActorTypes.User,
            PolicyId = evaluation.PolicyId,
        };

        var write = await WriteMandatoryAsync(record, cancellationToken).ConfigureAwait(false);
        var auditId = write.Written ? record.AuditId : null;
        if (!evaluation.Allowed)
            return new SecurityDecision(false, evaluation.ReasonCode, auditId, evaluation.Layer, evaluation.PolicyId, evaluation.Binding, decisionPolicyRevision);

        if (!write.Written)
        {
            var reason = write.Status switch
            {
                AuditWriteStatus.Timeout => S4ReasonCodes.AuditTimeout,
                AuditWriteStatus.Unavailable => S4ReasonCodes.AuditUnavailable,
                _ => S4ReasonCodes.AuditWriteFailed,
            };
            return new SecurityDecision(false, reason, null, SecurityLayer.Audit, evaluation.PolicyId, evaluation.Binding, decisionPolicyRevision);
        }

        // Final-use revalidation after the mandatory wait: the allow only stands if the session that
        // was authorized is still current and the policy has not changed while the audit was written.
        if (!_sessions.IsBindingCurrent(evaluation.Binding))
            return new SecurityDecision(false, S4ReasonCodes.AuthorizationStale, auditId, SecurityLayer.Session, evaluation.PolicyId, evaluation.Binding, decisionPolicyRevision);

        if (PolicyRevision != decisionPolicyRevision)
            return new SecurityDecision(false, S4ReasonCodes.PolicyChanged, auditId, SecurityLayer.InstallationApproval, evaluation.PolicyId, evaluation.Binding, decisionPolicyRevision);

        return new SecurityDecision(true, string.Empty, auditId, evaluation.Layer, evaluation.PolicyId, evaluation.Binding, decisionPolicyRevision);
    }

    private async ValueTask<AuditWriteResult> WriteMandatoryAsync(AuditRecord record, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(_options.AuditTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            var write = await _audit.AppendAsync(record, linked.Token).ConfigureAwait(false);
            return write;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return AuditWriteResult.Timeout("the mandatory audit write did not complete before the timeout");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return AuditWriteResult.Failed(ex.GetBaseException().Message);
        }
    }

    private static PluginManifest? ParseManifest(VerifiedLoadMaterial? material)
    {
        if (material is null || string.IsNullOrWhiteSpace(material.ManifestJson))
            return null;

        var parsed = ManifestJson.Parse(material.ManifestJson);
        return parsed.Manifest;
    }

    private readonly record struct Evaluation(
        bool Allowed,
        string ReasonCode,
        SecurityLayer Layer,
        string? PolicyId,
        SessionBinding Binding,
        SitePolicy? SitePolicy = null,
        long PolicyRevision = 0)
    {
        public static Evaluation Allow(SessionBinding binding, string? policyId = null, SitePolicy? policy = null, long policyRevision = 0) =>
            new(true, string.Empty, SecurityLayer.UserPermission, policyId, binding, policy, policyRevision);

        public static Evaluation Deny(string reasonCode, SecurityLayer layer, SessionBinding binding) =>
            new(false, reasonCode, layer, null, binding);
    }
}
