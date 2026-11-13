using HIS.Portal.Packaging;
using HIS.Portal.SDK.Packaging.Updates;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;
using HIS.Portal.Updater.Loading;
using HIS.Portal.Updater.Updates;

namespace HIS.Portal.Tests.Runtime;

internal static class S5TestSupport
{
    public static string WritePackage(byte[] bytes, string directory, string name)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name + ".nupkg");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    public static PluginUpdater CreateUpdater(S3Lab lab, string storeRoot, IPluginUpdateHost host, out UpdateFileStore files, PackageVerifier? verifier = null)
    {
        verifier ??= lab.CreateVerifier();
        files = new UpdateFileStore(storeRoot, verifier, sourcePolicy: UpdateSourcePolicy.NonProductionLocal);
        return new PluginUpdater(
            storeRoot,
            host,
            verifier,
            lab.Time,
            new DependencyRevalidator(storeRoot),
            files);
    }

    public static PluginStateSnapshot Read(StateStore store, string pluginId) =>
        store.ReadAuthoritativeState(new PluginId(pluginId)).Current;

    public static StateCasRequest Cas(
        PluginStateSnapshot current,
        PluginStateSnapshot next,
        string journal = JournalEvents.Committed) =>
        new()
        {
            PluginId = current.PluginId,
            ExpectedGeneration = current.Generation,
            ExpectedRevision = current.Revision,
            ExpectedTxnId = current.Transaction.Id,
            ExpectedCommittedVersion = ExpectedValue<string?>.EqualTo(current.CommittedActiveVersion),
            ExpectedPackageHash = ExpectedValue<string?>.EqualTo(current.CommittedPackageHash),
            ExpectedStartPhase = ExpectedValue<string?>.EqualTo(current.Transaction.StartPhase?.ToString()),
            ExpectedRoutePublication = ExpectedValue<string?>.EqualTo(current.Transaction.RoutePublication?.ToString()),
            Next = next,
            JournalEvent = journal,
        };

    /// <summary>Writes a Prepared/RunningTrial marker exactly like the updater does, for recovery tests.</summary>
    public static PluginStateSnapshot CommitTrialMarker(
        StateStore store,
        PluginStateSnapshot current,
        string candidateVersion,
        string candidateHash,
        bool runningTrial,
        bool includeMarker,
        string? txnId = null)
    {
        txnId ??= "txn-recovery-" + Guid.NewGuid().ToString("N")[..10];
        var marker = includeMarker && current.CommittedActiveVersion is not null
            ? new PreTrialServiceInfo(
                current.Generation,
                current.CommittedActiveVersion,
                current.CommittedPackageHash!,
                current.CommittedManifestHash!,
                current.Transaction.Id,
                current.Transaction.State.ToString(),
                current.Transaction.ServiceReady,
                current.Transaction.RoutePublication?.ToString() ?? "None",
                current.SnapshotHash,
                DateTime.UtcNow)
            : null;
        var next = current with
        {
            Revision = current.Revision + 1,
            CandidateVersion = candidateVersion,
            PreTrialService = marker,
            Transaction = current.Transaction with
            {
                Id = txnId,
                State = runningTrial ? TransactionState.RunningTrial : TransactionState.Prepared,
                Reason = runningTrial ? "RunningTrial" : "Prepared",
            },
            UpdatedAt = DateTime.UtcNow,
        };
        return store.Commit(Cas(current, next, runningTrial ? JournalEvents.TrialStarted : JournalEvents.Intent)).Next;
    }
}
