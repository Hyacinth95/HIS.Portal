using System.Text.Json;

namespace HIS.Portal.State;

internal static class PluginIndexStore
{
    public static PluginIndex? TryRead(StateStoreLayout layout, out string? errorCode)
    {
        errorCode = null;
        var path = layout.PluginsIndexPath;
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var index = CanonicalJson.ReadIndex(File.ReadAllBytes(path));
            Validate(index);
            return index;
        }
        catch (Exception ex) when (ex is StateValidationException or JsonException or IOException or UnauthorizedAccessException)
        {
            errorCode = StateReasonCodes.IndexCorrupt;
            return null;
        }
    }

    public static PluginIndex ReadRequired(StateStoreLayout layout)
    {
        var index = TryRead(layout, out var error);
        if (index is null)
        {
            throw new StateFailClosedException(
                error ?? StateReasonCodes.IndexMissing,
                $"plugins.index.json is missing or invalid at '{layout.PluginsIndexPath}'.");
        }

        return index;
    }

    public static PluginIndex AddOrUpdate(PluginIndex index, PluginIndexEntry entry)
    {
        var plugins = new Dictionary<string, PluginIndexEntry>(index.Plugins, StringComparer.Ordinal)
        {
            [entry.PluginId] = entry,
        };

        return index with
        {
            Sequence = index.Sequence + 1,
            Plugins = plugins,
            IndexHash = string.Empty,
        };
    }

    public static void Write(StateStoreLayout layout, PluginIndex index)
    {
        var normalized = index with { IndexHash = string.Empty };
        Validate(normalized);
        var withHash = normalized with { IndexHash = CanonicalJson.ComputeIndexHash(normalized) };
        var payload = CanonicalJson.WriteIndex(withHash, includeHash: true);
        DurableFile.WriteNew(layout.PluginsIndexNextPath, payload);
        DurableFile.WriteTemporaryThenReplace(layout.PluginsIndexNextPath, layout.PluginsIndexPath, backupPath: null);
        DurableFile.FlushDirectory(layout.RootPath);
    }

    public static void Validate(PluginIndex index)
    {
        if (index.SchemaVersion != 1)
        {
            throw new StateFormatException($"Unsupported index schemaVersion {index.SchemaVersion}.");
        }

        if (index.Sequence < 0)
        {
            throw new StateFormatException("Index sequence must be >= 0.");
        }

        var seenIgnoreCase = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in index.Plugins)
        {
            StateStoreLayout.ValidatePluginId(pair.Key);
            if (!string.Equals(pair.Key, pair.Value.PluginId, StringComparison.Ordinal))
            {
                throw new StateFormatException($"Index entry key '{pair.Key}' does not match its pluginId.");
            }

            if (!seenIgnoreCase.Add(pair.Key))
            {
                throw new StateFormatException($"Index contains case-conflicting plugin id '{pair.Key}'.");
            }

            if (string.IsNullOrWhiteSpace(pair.Value.InitTxnId))
            {
                throw new StateFormatException($"Index entry '{pair.Key}' has an empty initTxnId.");
            }

            if (pair.Value.State == PluginIndexEntryState.Tombstoned && pair.Value.TombstonedAt is null)
            {
                throw new StateFormatException($"Tombstoned plugin '{pair.Key}' has no tombstonedAt.");
            }

            if (pair.Value.State == PluginIndexEntryState.Initialized && pair.Value.TombstonedAt is not null)
            {
                throw new StateFormatException($"Initialized plugin '{pair.Key}' unexpectedly has tombstonedAt.");
            }
        }

        if (index.IndexHash.Length > 0)
        {
            var computed = CanonicalJson.ComputeIndexHash(index);
            if (!StateHash.FixedEquals(computed, index.IndexHash))
            {
                throw new StateFormatException(
                    $"indexHash mismatch: stored '{index.IndexHash}', computed '{computed}'.");
            }
        }
    }
}

internal static class StoreMetaStore
{
    public static StoreMeta? TryRead(StateStoreLayout layout, out string? errorCode)
    {
        errorCode = null;
        var path = layout.StoreMetaPath;
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var meta = CanonicalJson.ReadMeta(File.ReadAllBytes(path));
            Validate(meta);
            return meta;
        }
        catch (Exception ex) when (ex is StateValidationException or JsonException or IOException or UnauthorizedAccessException)
        {
            errorCode = StateReasonCodes.StoreMetaCorrupt;
            return null;
        }
    }

    public static StoreMeta Create(DateTime now) => new()
    {
        SchemaVersion = 1,
        StoreId = Guid.NewGuid().ToString("N"),
        LastSeenUtc = now,
        LastAcceptedTrustSequence = 0,
        LastAcceptedRevocationSequence = 0,
    };

    public static void Write(StateStoreLayout layout, StoreMeta meta)
    {
        var normalized = meta with { MetaHash = string.Empty };
        Validate(normalized);
        var withHash = normalized with { MetaHash = CanonicalJson.ComputeMetaHash(normalized) };
        var payload = CanonicalJson.WriteMeta(withHash, includeHash: true);
        DurableFile.WriteNew(layout.StoreMetaNextPath, payload);
        DurableFile.WriteTemporaryThenReplace(layout.StoreMetaNextPath, layout.StoreMetaPath, backupPath: null);
        DurableFile.FlushDirectory(layout.RootPath);
    }

    public static void Validate(StoreMeta meta)
    {
        if (meta.SchemaVersion != 1)
        {
            throw new StateFormatException($"Unsupported meta schemaVersion {meta.SchemaVersion}.");
        }

        if (string.IsNullOrWhiteSpace(meta.StoreId))
        {
            throw new StateFormatException("store.meta.json has an empty storeId.");
        }

        if (meta.LastAcceptedTrustSequence < 0 || meta.LastAcceptedRevocationSequence < 0)
        {
            throw new StateFormatException("store.meta.json sequences must be >= 0.");
        }

        if (meta.MetaHash.Length > 0)
        {
            var computed = CanonicalJson.ComputeMetaHash(meta);
            if (!StateHash.FixedEquals(computed, meta.MetaHash))
            {
                throw new StateFormatException(
                    $"metaHash mismatch: stored '{meta.MetaHash}', computed '{computed}'.");
            }
        }
    }
}
