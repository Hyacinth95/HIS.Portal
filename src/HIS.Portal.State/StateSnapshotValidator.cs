namespace HIS.Portal.State;

/// <summary>
/// Snapshot invariants that must hold before a snapshot becomes authoritative. Structural errors
/// are caller/format failures; a stale CAS is a conflict handled separately.
/// </summary>
internal static class StateSnapshotValidator
{
    public static void Validate(PluginStateSnapshot snapshot, string expectedPluginId, bool verifyHash)
    {
        if (snapshot.SchemaVersion != 1)
        {
            throw Invalid($"Unsupported snapshot schemaVersion {snapshot.SchemaVersion}.");
        }

        StateStoreLayout.ValidatePluginId(snapshot.PluginId);
        if (!string.Equals(snapshot.PluginId, expectedPluginId, StringComparison.Ordinal))
        {
            throw Invalid($"Snapshot pluginId '{snapshot.PluginId}' does not match '{expectedPluginId}'.");
        }

        if (snapshot.Generation < 0)
        {
            throw Invalid("generation must be >= 0.");
        }

        if (snapshot.Revision < 0)
        {
            throw Invalid("revision must be >= 0.");
        }

        if (string.IsNullOrWhiteSpace(snapshot.Transaction.Id))
        {
            throw Invalid("transaction.id must not be empty.");
        }

        if (snapshot.Transaction.FromGeneration < 0 || snapshot.Transaction.ToGeneration < 0)
        {
            throw Invalid("transaction generation bounds must be >= 0.");
        }

        if (snapshot.Trust.TrustSequence < 0 || snapshot.Trust.RevocationSequence < 0)
        {
            throw Invalid("trust sequences must be >= 0.");
        }

        if (snapshot.UpdatedAt == default)
        {
            throw Invalid("updatedAt must be a real timestamp.");
        }

        var activeCount = 0;
        foreach (var pair in snapshot.Versions)
        {
            if (string.IsNullOrWhiteSpace(pair.Key))
            {
                throw Invalid("version keys must not be empty.");
            }

            if (string.IsNullOrWhiteSpace(pair.Value.PackageHash))
            {
                throw Invalid($"version '{pair.Key}' must carry a package hash.");
            }

            if (pair.Value.State == PluginVersionState.Active)
            {
                activeCount++;
                if (!string.Equals(pair.Key, snapshot.CommittedActiveVersion, StringComparison.Ordinal))
                {
                    throw Invalid($"version '{pair.Key}' is Active but is not the committed pointer.");
                }
            }
        }

        if (snapshot.CommittedActiveVersion is null)
        {
            if (snapshot.CommittedPackageHash is not null)
            {
                throw Invalid("committedPackageHash must be null when there is no committed version.");
            }

            if (snapshot.CommittedManifestHash is not null)
            {
                throw Invalid("committedManifestHash must be null when there is no committed version.");
            }

            if (activeCount != 0)
            {
                throw Invalid("no version may be Active when there is no committed version.");
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(snapshot.CommittedActiveVersion))
            {
                throw Invalid("committedActiveVersion must not be empty.");
            }

            if (snapshot.CommittedPackageHash is null)
            {
                throw Invalid("committedPackageHash is required with a committed version.");
            }

            if (!snapshot.Versions.TryGetValue(snapshot.CommittedActiveVersion, out var active))
            {
                throw Invalid($"committedActiveVersion '{snapshot.CommittedActiveVersion}' is absent from versions.");
            }

            if (active.State != PluginVersionState.Active)
            {
                throw Invalid($"committedActiveVersion '{snapshot.CommittedActiveVersion}' is not Active.");
            }

            if (!string.Equals(active.PackageHash, snapshot.CommittedPackageHash, StringComparison.Ordinal))
            {
                throw Invalid("committedPackageHash does not match the Active version entry.");
            }

            if (activeCount != 1)
            {
                throw Invalid("exactly one version must be Active.");
            }
        }

        if (snapshot.PreviousGoodVersion is not null)
        {
            if (string.Equals(snapshot.PreviousGoodVersion, snapshot.CommittedActiveVersion, StringComparison.Ordinal))
            {
                throw Invalid("previousGoodVersion must differ from the committed version.");
            }

            if (!snapshot.Versions.TryGetValue(snapshot.PreviousGoodVersion, out var previous))
            {
                throw Invalid($"previousGoodVersion '{snapshot.PreviousGoodVersion}' is absent from versions.");
            }

            if (previous.State is PluginVersionState.Failed or PluginVersionState.Quarantined or PluginVersionState.Active)
            {
                throw Invalid($"previousGoodVersion '{snapshot.PreviousGoodVersion}' is not a valid fallback.");
            }
        }

        if (snapshot.CandidateVersion is not null
            && snapshot.Versions.TryGetValue(snapshot.CandidateVersion, out var candidate)
            && candidate.State == PluginVersionState.Active)
        {
            throw Invalid("candidateVersion must not be the Active version.");
        }

        if (snapshot.PreTrialService is not null)
        {
            ValidatePreTrial(snapshot.PreTrialService);
        }

        if (verifyHash)
        {
            var computed = CanonicalJson.ComputeSnapshotHash(snapshot);
            if (!StateHash.FixedEquals(computed, snapshot.SnapshotHash))
            {
                throw new StateFormatException(
                    $"snapshotHash mismatch: stored '{snapshot.SnapshotHash}', computed '{computed}'.");
            }
        }
    }

    private static void ValidatePreTrial(PreTrialServiceInfo info)
    {
        if (info.SourceGeneration < 0
            || string.IsNullOrWhiteSpace(info.SourceVersion)
            || string.IsNullOrWhiteSpace(info.SourcePackageHash)
            || string.IsNullOrWhiteSpace(info.SourceManifestHash)
            || string.IsNullOrWhiteSpace(info.SourceTransactionId)
            || string.IsNullOrWhiteSpace(info.SourceSnapshotHash))
        {
            throw Invalid("preTrialService is incomplete.");
        }

        if (info.SourceTransactionState is not ("Committed" or "RolledBack"))
        {
            throw Invalid("preTrialService.sourceTransactionState must be Committed or RolledBack.");
        }

        if (info.SourceRoutePublication is not ("None" or "Publishing" or "Prepared" or "Published" or "Failed"))
        {
            throw Invalid("preTrialService.sourceRoutePublication is not a known phase.");
        }

        if (info.CapturedAt == default)
        {
            throw Invalid("preTrialService.capturedAt must be a real timestamp.");
        }
    }

    private static StateValidationException Invalid(string message) =>
        new(StateReasonCodes.SnapshotInvalid, message);
}
