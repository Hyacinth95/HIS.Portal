using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.Runtime.Routing;
using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Capabilities;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Runtime.Security;

/// <summary>
/// Identity of one started plugin instance. A capability/navigation handle captures it and is
/// rejected as soon as the runtime slot moves to another ALC/generation or the handle is disposed.
/// </summary>
public readonly record struct PluginInstanceBinding(
    PluginId PluginId,
    string Version,
    long Generation,
    int AlcId,
    string PackageHash)
{
    public bool IsComplete =>
        !PluginId.IsEmpty
        && !string.IsNullOrWhiteSpace(Version)
        && Generation > 0
        && AlcId > 0;
}

/// <summary>The runtime's authoritative "is this exact instance still the current one" test.</summary>
public interface IPluginInstanceAuthority
{
    bool IsCurrentInstance(PluginInstanceBinding binding);
}

/// <summary>
/// Capability proxy handed to one plugin instance. It never exposes the security service or the
/// session principal: every call re-checks the captured instance binding and the security service
/// re-evaluates the current session epoch, policy and permissions.
/// </summary>
public sealed class RuntimeCapabilityPort : ICapabilityPort, IDisposable
{
    private readonly PluginSecurityService _security;
    private readonly IPluginInstanceAuthority _authority;
    private readonly PluginInstanceBinding _binding;
    private readonly VerifiedLoadMaterial? _material;
    private readonly PluginInstanceRegistry? _registry;
    private readonly bool _requirePublishedToken;
    private readonly Func<SessionBinding?, CancellationToken, ValueTask<PublicationCheckResult>>? _publicationWitness;
    private readonly SessionBinding? _sessionBinding;
    private readonly Func<PublicationCheckResult, bool>? _finalAdmission;
    private readonly object? _finalizationRoot;
    private readonly string _correlationId;
    private readonly Func<string, bool>? _gateClosed;
    private int _disposed;

    public RuntimeCapabilityPort(
        PluginSecurityService security,
        IPluginInstanceAuthority authority,
        PluginInstanceBinding binding,
        VerifiedLoadMaterial? material,
        string? correlationId = null,
        Func<string, bool>? gateClosed = null,
        PluginInstanceRegistry? registry = null,
        bool requirePublishedToken = false,
        Func<SessionBinding?, CancellationToken, ValueTask<PublicationCheckResult>>? publicationWitness = null,
        SessionBinding? sessionBinding = null,
        Func<PublicationCheckResult, bool>? finalAdmission = null,
        object? finalizationRoot = null)
    {
        _security = security ?? throw new ArgumentNullException(nameof(security));
        _authority = authority ?? throw new ArgumentNullException(nameof(authority));
        _binding = binding;
        _material = material;
        _registry = registry;
        _requirePublishedToken = requirePublishedToken;
        _publicationWitness = publicationWitness;
        _sessionBinding = sessionBinding;
        _finalAdmission = finalAdmission;
        _finalizationRoot = finalizationRoot;
        _correlationId = string.IsNullOrWhiteSpace(correlationId) ? Guid.NewGuid().ToString("N") : correlationId;
        _gateClosed = gateClosed;
    }

    public PluginInstanceBinding Binding => _binding;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public async ValueTask<AuthorizationDecision> InvokeAsync(
        AuthorizationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (IsDisposed)
            return AuthorizationDecision.Deny(S4ReasonCodes.CapabilityHandleDisposed);

        if (!_binding.IsComplete || !_authority.IsCurrentInstance(_binding))
            return AuthorizationDecision.Deny(S4ReasonCodes.StaleCapabilityHandle);

        if (!IsPublishedTokenCurrent())
            return AuthorizationDecision.Deny("CAPABILITY_NOT_PUBLISHED");

        var before = await CheckPublicationWitnessAsync(cancellationToken).ConfigureAwait(false);
        if (!before.Ok)
            return AuthorizationDecision.Deny(before.ReasonCode);

        var auditMaterial = before.Published?.Material ?? _material;
        var decision = await _security.CheckCapabilityAsync(
            new CapabilitySecurityRequest(
                _binding.PluginId,
                _binding.Version,
                auditMaterial,
                request.Capability,
                request.Resource,
                request.AdditionalPermission),
            _correlationId,
            cancellationToken).ConfigureAwait(false);

        // Final-use revalidation after the mandatory audit await: an unload, instance replacement or
        // gate close that happened while the audit was written must not let the old handle proceed.
        if (_finalizationRoot is { } root)
        {
            lock (root)
            {
                if (IsDisposed || !_authority.IsCurrentInstance(_binding))
                    return AuthorizationDecision.Deny(S4ReasonCodes.StaleCapabilityHandle);
                if (!IsPublishedTokenCurrent())
                    return AuthorizationDecision.Deny("CAPABILITY_NOT_PUBLISHED");
                if (_finalAdmission is null || !_finalAdmission(before))
                    return AuthorizationDecision.Deny("AUTHORITY_INVALIDATED_AFTER_AUDIT");
                if (_gateClosed is not null && _gateClosed(_binding.PluginId.Value))
                    return AuthorizationDecision.Deny(S4ReasonCodes.GateClosed);
                return decision.Allowed
                    ? AuthorizationDecision.Allow(decision.AuditId ?? string.Empty)
                    : AuthorizationDecision.Deny(decision.ReasonCode, decision.AuditId);
            }
        }

        if (IsDisposed || !_authority.IsCurrentInstance(_binding))
            return AuthorizationDecision.Deny(S4ReasonCodes.StaleCapabilityHandle);

        if (!IsPublishedTokenCurrent())
            return AuthorizationDecision.Deny("CAPABILITY_NOT_PUBLISHED");

        if (_finalAdmission is not null)
        {
            // Same request, same immutable token, same VerifiedRouteState/invalidation stamp and same
            // original session. Never resample and let a newer read launder the old request.
            if (!_finalAdmission(before))
                return AuthorizationDecision.Deny("AUTHORITY_INVALIDATED_AFTER_AUDIT");
        }
        else
        {
            var after = await CheckPublicationWitnessAsync(cancellationToken).ConfigureAwait(false);
            if (!after.Ok)
                return AuthorizationDecision.Deny(after.ReasonCode);
        }

        if (_gateClosed is not null && _gateClosed(_binding.PluginId.Value))
            return AuthorizationDecision.Deny(S4ReasonCodes.GateClosed);

        // The proxy is intentionally conservative: the package material is captured from the exact
        // verified instance when the runtime builds the proxy, never read again by the plugin.
        return decision.Allowed
            ? AuthorizationDecision.Allow(decision.AuditId ?? string.Empty)
            : AuthorizationDecision.Deny(decision.ReasonCode, decision.AuditId);
    }

    public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

    private ValueTask<PublicationCheckResult> CheckPublicationWitnessAsync(CancellationToken cancellationToken)
        => _publicationWitness is null
            ? ValueTask.FromResult(PublicationCheckResult.OkResult)
            : _publicationWitness(_sessionBinding, cancellationToken);

    private bool IsPublishedTokenCurrent()
    {
        if (!_requirePublishedToken)
            return true;
        if (_registry is not null
            && _registry.TryGetPublished(_binding.PluginId, out var published)
            && published is not null
            && published.Instance.State == RegisteredInstanceState.Ready
            && published.Instance.ServiceReady
            && published.Instance.RoutesPublished
            && published.Instance.AlcId == _binding.AlcId
            && published.Instance.Binding.Generation == _binding.Generation
            && string.Equals(published.Instance.Version, _binding.Version, StringComparison.Ordinal)
            && string.Equals(published.Instance.PackageHash, _binding.PackageHash, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // S4-only fallback: the exact live registry record must already be Ready. A Starting record is
        // never admitted, so S5 P3/P5 pre-publication remains closed. S5 never uses this fallback.
        return !_requirePublishedToken
               && _registry is not null
               && _registry.TryGet(_binding.PluginId, out var ready)
               && ready is not null
               && ready.State == RegisteredInstanceState.Ready
               && ready.ServiceReady
               && ready.RoutesPublished
               && ready.AlcId == _binding.AlcId
               && ready.Binding.Generation == _binding.Generation
               && string.Equals(ready.Version, _binding.Version, StringComparison.Ordinal)
               && string.Equals(ready.PackageHash, _binding.PackageHash, StringComparison.OrdinalIgnoreCase);
    }
}
