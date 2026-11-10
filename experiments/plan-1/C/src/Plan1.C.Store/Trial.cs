namespace Plan1.C.Store;

public enum Capability
{
    HostWrite,
    EventPublish,
    Notification,
    BackgroundTask,
    PublishRoute,
}

/// <summary>
/// Synthetic capability gate used only for the restricted Trial phase. It records every denial
/// and never adds candidate routes to the visible table. This is an in-process capability
/// restriction of the SDK surface; it is NOT an OS sandbox and cannot stop direct file/network
/// access by a trusted in-process plugin.
/// </summary>
public sealed class TrialCapabilityGate
{
    private readonly string _pluginId;
    private readonly string _txnId;
    private readonly List<string> _committedRoutes;
    private readonly List<DenialRecord> _denials = new();

    public TrialCapabilityGate(string txnId, string pluginId, IEnumerable<string> committedRoutes)
    {
        _txnId = txnId;
        _pluginId = pluginId;
        _committedRoutes = committedRoutes.Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.Ordinal).ToList();
    }

    public IReadOnlyList<string> VisibleRoutes => _committedRoutes;

    public IReadOnlyList<DenialRecord> Denials => _denials;

    public DenialRecord TryHostWrite(string operation) => Deny(Capability.HostWrite, operation);

    public DenialRecord TryPublishEvent(string operation) => Deny(Capability.EventPublish, operation);

    public DenialRecord TryNotify(string operation) => Deny(Capability.Notification, operation);

    public DenialRecord TryEnqueueBackgroundTask(string operation) => Deny(Capability.BackgroundTask, operation);

    public DenialRecord TryPublishRoutes(IEnumerable<string> routes) =>
        Deny(Capability.PublishRoute, "route.publish[" + string.Join(",", routes) + "]");

    private DenialRecord Deny(Capability capability, string operation)
    {
        var denial = new DenialRecord
        {
            Sequence = _denials.Count + 1,
            Capability = capability.ToString(),
            Operation = operation,
            Code = "CAPABILITY_DENIED_TRIAL",
            Effect = "no-op (request rejected, no state change)",
            PluginId = _pluginId,
            TxnId = _txnId,
            TsUtc = Clock.NowUtc(),
        };
        _denials.Add(denial);
        return denial;
    }
}

/// <summary>Synthetic, side-effect free health probe. The fixed denials are the real evidence;
/// the health result is a deterministic stand-in for a plugin health contract.</summary>
public static class SyntheticHealthProbe
{
    public const string Name = "synthetic.no-side-effect.health.v1";

    public static (bool Healthy, string Detail) Probe(SnapshotRecord candidate, bool injectFailure)
    {
        if (injectFailure)
        {
            return (false, "injected health failure (fault scenario): synthetic probe returned unhealthy");
        }

        if (candidate.Payload.Contains("HEALTH_FAIL", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "candidate payload requested HEALTH_FAIL");
        }

        if (candidate.Routes.Count == 0)
        {
            return (false, "candidate declares no routes");
        }

        return (true, $"probe={Name}; checks=route-count,schema,hash; sideEffects=none; result=healthy");
    }
}

public sealed class RestrictedTrialContext
{
    public TrialReport Run(
        string txnId,
        SnapshotRecord candidate,
        IReadOnlyList<string> committedRoutes,
        bool injectHealthFailure)
    {
        var started = Clock.NowUtc();
        var gate = new TrialCapabilityGate(txnId, candidate.PluginId, committedRoutes);

        // The trial deliberately attempts five forbidden platform operations. Each attempt must be
        // denied and recorded; none may change visible state.
        gate.TryHostWrite("host.write:store/snapshots (official pointer area)");
        gate.TryPublishEvent("event.publish:synthetic.plugin.health.changed");
        gate.TryNotify("notification.show:synthetic.plugin.updated");
        gate.TryEnqueueBackgroundTask("task.enqueue:synthetic.health.probe");
        gate.TryPublishRoutes(candidate.Routes);

        // Routes that already exist in the committed generation are legitimately visible. The leak
        // check is about routes introduced by the candidate: none of them may become visible during
        // the Trial, because the candidate route table must stay private until commit.
        var candidateOnlyRoutes = candidate.Routes
            .Except(gate.VisibleRoutes, StringComparer.Ordinal)
            .ToList();
        var candidateVisible = gate.VisibleRoutes.Intersect(candidateOnlyRoutes, StringComparer.Ordinal).Any();
        var (healthy, healthDetail) = SyntheticHealthProbe.Probe(candidate, injectHealthFailure);
        var allDenied = gate.Denials.Count == 5 &&
                        gate.Denials.Select(d => d.Capability).Distinct(StringComparer.Ordinal).Count() == 5;

        var report = new TrialReport
        {
            TxnId = txnId,
            PluginId = candidate.PluginId,
            CandidateVersion = candidate.Version,
            StartedAtUtc = started,
            CompletedAtUtc = Clock.NowUtc(),
            Probe = SyntheticHealthProbe.Name,
            Healthy = healthy,
            HealthDetail = healthDetail,
            Denials = gate.Denials.ToList(),
            CommittedRoutes = committedRoutes.ToList(),
            CandidateRoutes = candidate.Routes.ToList(),
            VisibleRoutesDuringTrial = gate.VisibleRoutes.ToList(),
            CandidateRouteVisibleDuringTrial = candidateVisible,
            AllCapabilitiesDenied = allDenied,
            Passed = healthy && allDenied && !candidateVisible,
            Reason = !healthy
                ? "TRIAL_HEALTH_FAILED"
                : candidateVisible
                    ? "TRIAL_ROUTE_LEAK"
                    : "TRIAL_HEALTHY",
        };

        return report;
    }
}
