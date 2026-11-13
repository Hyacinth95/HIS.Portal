using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.Runtime.Routing;
using HIS.Portal.Runtime.Security;
using HIS.Portal.Host.Security;

namespace HIS.Portal.Host.Updates;

/// <summary>
/// One shared S5 final-admission wiring used by the real Host composition and the Host integration
/// harness. The boundary's S4 linearization root is also handed to the runtime so page/capability
/// final transactions use exactly the same short lock as route commit.
/// </summary>
public static class S5FinalAdmissionWiring
{
    public static void Wire(HostSecurityComposition security, PluginRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(security);
        ArgumentNullException.ThrowIfNull(runtime);

        security.AttachRuntime(runtime);
        runtime.AttachInstanceRegistry(security.Registry);
        runtime.AuthorityReader = security.Authority.ReadAsync;
        runtime.AuthorityProvenProbe = () => security.Authority.Proven;
        runtime.CandidateCurrentProbe = security.Authority.IsCandidateCurrent;
        runtime.S5FinalizationRoot = security.Boundary.SyncRoot;
        runtime.RequireP5PublicationToken = true;
        security.Boundary.RequirePublishedToken = true;
        security.Boundary.FinalAdmissionCheck = candidate =>
        {
            if (!security.Authority.Proven)
                return "AUTHORITY_UNPROVEN";
            if (!security.Authority.IsCandidateCurrent(candidate.State))
                return "AUTHORITY_INVALIDATED";
            if (!security.Registry.TryGetPublished(candidate.Key.PluginId, out var published)
                || published is null
                || !ReferenceEquals(published.Instance, candidate.Instance))
                return "PUBLICATION_TOKEN_CHANGED";
            var snapshot = candidate.State.Snapshot;
            var material = published.Material;
            if (published.Instance.State != RegisteredInstanceState.Ready
                || !published.Instance.ServiceReady
                || !published.Instance.RoutesPublished
                || !string.Equals(published.Instance.TransactionId, snapshot.Transaction.Id, StringComparison.Ordinal)
                || published.Instance.CommitGeneration != snapshot.Generation
                || published.Instance.CommitRevision != snapshot.Revision
                || !string.Equals(published.Instance.SnapshotHash, snapshot.SnapshotHash, StringComparison.Ordinal)
                || !string.Equals(published.Instance.ManifestHash, snapshot.CommittedManifestHash, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(published.Instance.PackageHash, snapshot.CommittedPackageHash, StringComparison.OrdinalIgnoreCase)
                || material.Generation != snapshot.Generation
                || material.Revision != snapshot.Revision
                || !string.Equals(material.TransactionId, snapshot.Transaction.Id, StringComparison.Ordinal)
                || !string.Equals(material.SnapshotHash, snapshot.SnapshotHash, StringComparison.Ordinal)
                || !string.Equals(material.ManifestHash, snapshot.CommittedManifestHash, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(material.PackageHash, snapshot.CommittedPackageHash, StringComparison.OrdinalIgnoreCase))
                return "PUBLICATION_IDENTITY_MISMATCH";
            if (!security.Sessions.IsBindingCurrent(candidate.Session))
                return "SESSION_STALE";
            if (security.Leases.IsGateClosed(candidate.Key.PluginId.Value))
                return "GATE_CLOSED";
            return null;
        };
    }
}
