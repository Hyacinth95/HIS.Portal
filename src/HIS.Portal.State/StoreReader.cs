using System.Text.Json;

namespace HIS.Portal.State;

internal static class StoreReader
{
    public static PluginStateSnapshot? TryReadActive(StateStoreLayout layout, string pluginId, out string? errorCode)
    {
        errorCode = null;
        var path = layout.GetActivePath(pluginId);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var snapshot = CanonicalJson.ReadSnapshot(File.ReadAllBytes(path));
            StateSnapshotValidator.Validate(snapshot, pluginId, verifyHash: true);
            return snapshot;
        }
        catch (Exception ex) when (ex is StateValidationException or JsonException or IOException or UnauthorizedAccessException)
        {
            errorCode = StateReasonCodes.ActiveInvalid;
            return null;
        }
    }

    public static CommitFenceRecord? TryReadFence(
        StateStoreLayout layout,
        string pluginId,
        string slot,
        out string? errorCode)
    {
        errorCode = null;
        var path = layout.GetFencePath(pluginId, slot);
        if (!File.Exists(path))
        {
            errorCode = StateReasonCodes.FenceSlotMissing + ":" + slot;
            return null;
        }

        try
        {
            var record = CanonicalJson.ReadFence(File.ReadAllBytes(path));
            ValidateFence(record, pluginId, slot);
            return record;
        }
        catch (Exception ex) when (ex is StateValidationException or JsonException or IOException or UnauthorizedAccessException)
        {
            errorCode = StateReasonCodes.FenceSlotInvalid + ":" + slot;
            return null;
        }
    }

    private static void ValidateFence(CommitFenceRecord record, string pluginId, string slot)
    {
        if (record.SchemaVersion != 1)
        {
            throw new StateFormatException($"Fence {slot} has unsupported schemaVersion {record.SchemaVersion}.");
        }

        if (!string.Equals(record.PluginId, pluginId, StringComparison.Ordinal))
        {
            throw new StateFormatException($"Fence {slot} belongs to '{record.PluginId}', expected '{pluginId}'.");
        }

        if (record.Sequence < 0 || record.Generation < 0 || record.Revision < 0)
        {
            throw new StateFormatException($"Fence {slot} has negative counters.");
        }

        if (string.IsNullOrWhiteSpace(record.TxnId))
        {
            throw new StateFormatException($"Fence {slot} has an empty txnId.");
        }

        var computed = CanonicalJson.ComputeFenceHash(record);
        if (!StateHash.FixedEquals(computed, record.RecordHash))
        {
            throw new StateFormatException($"Fence {slot} has a recordHash mismatch.");
        }
    }

    public static bool IsBootstrapPair(CommitFenceRecord first, CommitFenceRecord second)
    {
        var sequences = new[] { first.Sequence, second.Sequence };
        if (!((sequences[0] == 0 && sequences[1] == 1) || (sequences[0] == 1 && sequences[1] == 0)))
        {
            return false;
        }

        return IsBootstrapRecord(first) && IsBootstrapRecord(second);
    }

    private static bool IsBootstrapRecord(CommitFenceRecord record) =>
        record.Generation == 0
        && record.Revision == 0
        && string.Equals(record.TxnId, "bootstrap", StringComparison.Ordinal)
        && record.PackageHash is null
        && record.SnapshotHash is null;

    public static bool Matches(PluginStateSnapshot snapshot, CommitFenceRecord fence) =>
        snapshot.Generation == fence.Generation
        && snapshot.Revision == fence.Revision
        && string.Equals(snapshot.Transaction.Id, fence.TxnId, StringComparison.Ordinal)
        && string.Equals(snapshot.CommittedPackageHash, fence.PackageHash, StringComparison.Ordinal)
        && string.Equals(snapshot.SnapshotHash, fence.SnapshotHash, StringComparison.Ordinal);

    public static PluginStateSnapshot CreateBootstrapCurrent(StateStoreLayout layout, string pluginId)
    {
        var fence = TryReadFence(layout, pluginId, "B", out _) ?? TryReadFence(layout, pluginId, "A", out _);
        return new PluginStateSnapshot
        {
            SchemaVersion = 1,
            PluginId = pluginId,
            Generation = 0,
            Revision = 0,
            CommittedActiveVersion = null,
            CommittedPackageHash = null,
            CommittedManifestHash = null,
            PreviousGoodVersion = null,
            CandidateVersion = null,
            PreTrialService = null,
            Disabled = false,
            Versions = new Dictionary<string, PluginVersionInfo>(StringComparer.Ordinal),
            Transaction = new PluginTransactionInfo(
                "bootstrap",
                TransactionState.Committed,
                false,
                null,
                null,
                0,
                0,
                "bootstrap"),
            Trust = new PluginTrustInfo(0, 0, null),
            UpdatedAt = fence?.CreatedAt ?? DateTime.UnixEpoch,
            SnapshotHash = string.Empty,
        };
    }
}
