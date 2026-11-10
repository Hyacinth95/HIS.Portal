using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HIS.Portal.State;

public static class StateHash
{
    public static string Sha256Hex(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return "sha256:" + Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool FixedEquals(string? left, string? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length
            && CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }
}

/// <summary>
/// Canonical JSON codec (design §6.4.2): UTF-8, fixed schema key order, no indentation or
/// insignificant whitespace, invariant numbers, UTC round-trip timestamps, and a SHA-256 field
/// that covers every other property. Unknown or duplicate properties fail closed.
/// </summary>
internal static class CanonicalJson
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = false,
        SkipValidation = false,
    };

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 32,
    };

    public static string FormatTime(DateTime value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public static DateTime ParseTime(string value)
    {
        if (!DateTime.TryParse(
                value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed))
        {
            throw new StateFormatException($"Invalid round-trip timestamp '{value}'.");
        }

        return parsed.ToUniversalTime();
    }

    public static byte[] WriteSnapshot(PluginStateSnapshot snapshot, bool includeHash)
    {
        return Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", snapshot.SchemaVersion);
            writer.WriteString("pluginId", snapshot.PluginId);
            writer.WriteNumber("generation", snapshot.Generation);
            writer.WriteNumber("revision", snapshot.Revision);
            WriteStringOrNull(writer, "committedActiveVersion", snapshot.CommittedActiveVersion);
            WriteStringOrNull(writer, "committedPackageHash", snapshot.CommittedPackageHash);
            WriteStringOrNull(writer, "committedManifestHash", snapshot.CommittedManifestHash);
            WriteStringOrNull(writer, "previousGoodVersion", snapshot.PreviousGoodVersion);
            WriteStringOrNull(writer, "candidateVersion", snapshot.CandidateVersion);

            writer.WritePropertyName("preTrialService");
            if (snapshot.PreTrialService is null)
            {
                writer.WriteNullValue();
            }
            else
            {
                WritePreTrialService(writer, snapshot.PreTrialService);
            }

            writer.WriteBoolean("disabled", snapshot.Disabled);

            writer.WritePropertyName("versions");
            writer.WriteStartObject();
            foreach (var pair in snapshot.Versions.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                writer.WritePropertyName(pair.Key);
                writer.WriteStartObject();
                writer.WriteString("state", pair.Value.State.ToString());
                writer.WriteString("packageHash", pair.Value.PackageHash);
                WriteStringOrNull(writer, "verifiedKeyId", pair.Value.VerifiedKeyId);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();

            writer.WritePropertyName("transaction");
            writer.WriteStartObject();
            writer.WriteString("id", snapshot.Transaction.Id);
            writer.WriteString("state", snapshot.Transaction.State.ToString());
            writer.WriteBoolean("serviceReady", snapshot.Transaction.ServiceReady);
            WriteStringOrNull(writer, "startPhase", snapshot.Transaction.StartPhase?.ToString());
            WriteStringOrNull(writer, "routePublication", snapshot.Transaction.RoutePublication?.ToString());
            writer.WriteNumber("fromGeneration", snapshot.Transaction.FromGeneration);
            writer.WriteNumber("toGeneration", snapshot.Transaction.ToGeneration);
            WriteStringOrNull(writer, "reason", snapshot.Transaction.Reason);
            writer.WriteEndObject();

            writer.WritePropertyName("trust");
            writer.WriteStartObject();
            writer.WriteNumber("trustSequence", snapshot.Trust.TrustSequence);
            writer.WriteNumber("revocationSequence", snapshot.Trust.RevocationSequence);
            WriteStringOrNull(writer, "verifiedAt", snapshot.Trust.VerifiedAt is null
                ? null
                : FormatTime(snapshot.Trust.VerifiedAt.Value));
            writer.WriteEndObject();

            writer.WriteString("updatedAt", FormatTime(snapshot.UpdatedAt));

            if (includeHash)
            {
                writer.WriteString("snapshotHash", snapshot.SnapshotHash);
            }

            writer.WriteEndObject();
        });
    }

    private static void WritePreTrialService(Utf8JsonWriter writer, PreTrialServiceInfo info)
    {
        writer.WriteStartObject();
        writer.WriteNumber("sourceGeneration", info.SourceGeneration);
        writer.WriteString("sourceVersion", info.SourceVersion);
        writer.WriteString("sourcePackageHash", info.SourcePackageHash);
        writer.WriteString("sourceManifestHash", info.SourceManifestHash);
        writer.WriteString("sourceTransactionId", info.SourceTransactionId);
        writer.WriteString("sourceTransactionState", info.SourceTransactionState);
        writer.WriteBoolean("sourceServiceReady", info.SourceServiceReady);
        writer.WriteString("sourceRoutePublication", info.SourceRoutePublication);
        writer.WriteString("sourceSnapshotHash", info.SourceSnapshotHash);
        writer.WriteString("capturedAt", FormatTime(info.CapturedAt));
        writer.WriteEndObject();
    }

    public static string ComputeSnapshotHash(PluginStateSnapshot snapshot) =>
        StateHash.Sha256Hex(WriteSnapshot(snapshot, includeHash: false));

    public static byte[] WriteFence(CommitFenceRecord fence, bool includeHash)
    {
        return Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", fence.SchemaVersion);
            writer.WriteString("pluginId", fence.PluginId);
            writer.WriteNumber("sequence", fence.Sequence);
            writer.WriteNumber("generation", fence.Generation);
            writer.WriteNumber("revision", fence.Revision);
            writer.WriteString("txnId", fence.TxnId);
            WriteStringOrNull(writer, "packageHash", fence.PackageHash);
            WriteStringOrNull(writer, "snapshotHash", fence.SnapshotHash);
            writer.WriteString("createdAt", FormatTime(fence.CreatedAt));
            if (includeHash)
            {
                writer.WriteString("recordHash", fence.RecordHash);
            }

            writer.WriteEndObject();
        });
    }

    public static string ComputeFenceHash(CommitFenceRecord fence) =>
        StateHash.Sha256Hex(WriteFence(fence, includeHash: false));

    public static byte[] WriteIndex(PluginIndex index, bool includeHash)
    {
        return Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", index.SchemaVersion);
            writer.WriteNumber("sequence", index.Sequence);

            writer.WritePropertyName("plugins");
            writer.WriteStartObject();
            foreach (var pair in index.Plugins.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                writer.WritePropertyName(pair.Key);
                writer.WriteStartObject();
                writer.WriteString("state", pair.Value.State.ToString());
                writer.WriteString("createdAt", FormatTime(pair.Value.CreatedAt));
                writer.WriteString("initTxnId", pair.Value.InitTxnId);
                WriteStringOrNull(writer, "tombstonedAt", pair.Value.TombstonedAt is null
                    ? null
                    : FormatTime(pair.Value.TombstonedAt.Value));
                writer.WriteEndObject();
            }

            writer.WriteEndObject();

            if (includeHash)
            {
                writer.WriteString("indexHash", index.IndexHash);
            }

            writer.WriteEndObject();
        });
    }

    public static string ComputeIndexHash(PluginIndex index) =>
        StateHash.Sha256Hex(WriteIndex(index, includeHash: false));

    public static byte[] WriteMeta(StoreMeta meta, bool includeHash)
    {
        return Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", meta.SchemaVersion);
            writer.WriteString("storeId", meta.StoreId);
            writer.WriteString("lastSeenUtc", FormatTime(meta.LastSeenUtc));
            writer.WriteNumber("lastAcceptedTrustSequence", meta.LastAcceptedTrustSequence);
            writer.WriteNumber("lastAcceptedRevocationSequence", meta.LastAcceptedRevocationSequence);
            if (includeHash)
            {
                writer.WriteString("metaHash", meta.MetaHash);
            }

            writer.WriteEndObject();
        });
    }

    public static string ComputeMetaHash(StoreMeta meta) =>
        StateHash.Sha256Hex(WriteMeta(meta, includeHash: false));

    public static byte[] WriteJournal(JournalRecord record, bool includeHash)
    {
        return Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("seq", record.Seq);
            writer.WriteString("txnId", record.TxnId);
            writer.WriteString("event", record.Event);
            writer.WriteNumber("fromGeneration", record.FromGeneration);
            writer.WriteNumber("toGeneration", record.ToGeneration);
            WriteStringOrNull(writer, "candidateVersion", record.CandidateVersion);
            WriteStringOrNull(writer, "candidateHash", record.CandidateHash);
            writer.WriteString("at", FormatTime(record.At));
            WriteStringOrNull(writer, "prevHash", record.PrevHash);
            if (includeHash)
            {
                writer.WriteString("recordHash", record.RecordHash);
            }

            writer.WriteEndObject();
        });
    }

    public static string ComputeJournalHash(JournalRecord record) =>
        StateHash.Sha256Hex(WriteJournal(record, includeHash: false));

    private static byte[] Write(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            write(writer);
        }

        return stream.ToArray();
    }

    private static void WriteStringOrNull(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value);
        }
    }

    public static PluginStateSnapshot ReadSnapshot(ReadOnlySpan<byte> utf8)
    {
        using var document = JsonDocument.Parse(utf8.ToArray(), DocumentOptions);
        var root = document.RootElement;
        var props = ReadProperties(
            root,
            "schemaVersion",
            "pluginId",
            "generation",
            "revision",
            "committedActiveVersion",
            "committedPackageHash",
            "committedManifestHash",
            "previousGoodVersion",
            "candidateVersion",
            "preTrialService",
            "disabled",
            "versions",
            "transaction",
            "trust",
            "updatedAt",
            "snapshotHash");

        var versions = new Dictionary<string, PluginVersionInfo>(StringComparer.Ordinal);
        foreach (var pair in ReadObject(props["versions"], "versions"))
        {
            var entryProps = ReadProperties(pair.Value, "state", "packageHash", "verifiedKeyId");
            versions.Add(
                pair.Name,
                new PluginVersionInfo(
                    ReadEnum<PluginVersionState>(entryProps["state"], $"versions.{pair.Name}.state"),
                    ReadString(entryProps["packageHash"], $"versions.{pair.Name}.packageHash"),
                    ReadNullableString(entryProps["verifiedKeyId"], $"versions.{pair.Name}.verifiedKeyId")));
        }

        var transactionProps = ReadProperties(
            props["transaction"],
            "id",
            "state",
            "serviceReady",
            "startPhase",
            "routePublication",
            "fromGeneration",
            "toGeneration",
            "reason");

        var trustProps = ReadProperties(
            props["trust"],
            "trustSequence",
            "revocationSequence",
            "verifiedAt");

        return new PluginStateSnapshot
        {
            SchemaVersion = ReadInt32(props["schemaVersion"], "schemaVersion"),
            PluginId = ReadString(props["pluginId"], "pluginId"),
            Generation = ReadInt32(props["generation"], "generation"),
            Revision = ReadInt64(props["revision"], "revision"),
            CommittedActiveVersion = ReadNullableString(props["committedActiveVersion"], "committedActiveVersion"),
            CommittedPackageHash = ReadNullableString(props["committedPackageHash"], "committedPackageHash"),
            CommittedManifestHash = ReadNullableString(props["committedManifestHash"], "committedManifestHash"),
            PreviousGoodVersion = ReadNullableString(props["previousGoodVersion"], "previousGoodVersion"),
            CandidateVersion = ReadNullableString(props["candidateVersion"], "candidateVersion"),
            PreTrialService = ReadPreTrialService(props["preTrialService"]),
            Disabled = ReadBoolean(props["disabled"], "disabled"),
            Versions = versions,
            Transaction = new PluginTransactionInfo(
                ReadString(transactionProps["id"], "transaction.id"),
                ReadEnum<TransactionState>(transactionProps["state"], "transaction.state"),
                ReadBoolean(transactionProps["serviceReady"], "transaction.serviceReady"),
                ReadNullableEnum<StartPhase>(transactionProps["startPhase"], "transaction.startPhase"),
                ReadNullableEnum<RoutePublication>(transactionProps["routePublication"], "transaction.routePublication"),
                ReadInt32(transactionProps["fromGeneration"], "transaction.fromGeneration"),
                ReadInt32(transactionProps["toGeneration"], "transaction.toGeneration"),
                ReadNullableString(transactionProps["reason"], "transaction.reason")),
            Trust = new PluginTrustInfo(
                ReadInt64(trustProps["trustSequence"], "trust.trustSequence"),
                ReadInt64(trustProps["revocationSequence"], "trust.revocationSequence"),
                ReadNullableTime(trustProps["verifiedAt"], "trust.verifiedAt")),
            UpdatedAt = ReadTime(props["updatedAt"], "updatedAt"),
            SnapshotHash = ReadString(props["snapshotHash"], "snapshotHash"),
        };
    }

    private static PreTrialServiceInfo? ReadPreTrialService(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var props = ReadProperties(
            element,
            "sourceGeneration",
            "sourceVersion",
            "sourcePackageHash",
            "sourceManifestHash",
            "sourceTransactionId",
            "sourceTransactionState",
            "sourceServiceReady",
            "sourceRoutePublication",
            "sourceSnapshotHash",
            "capturedAt");

        return new PreTrialServiceInfo(
            ReadInt32(props["sourceGeneration"], "preTrialService.sourceGeneration"),
            ReadString(props["sourceVersion"], "preTrialService.sourceVersion"),
            ReadString(props["sourcePackageHash"], "preTrialService.sourcePackageHash"),
            ReadString(props["sourceManifestHash"], "preTrialService.sourceManifestHash"),
            ReadString(props["sourceTransactionId"], "preTrialService.sourceTransactionId"),
            ReadString(props["sourceTransactionState"], "preTrialService.sourceTransactionState"),
            ReadBoolean(props["sourceServiceReady"], "preTrialService.sourceServiceReady"),
            ReadString(props["sourceRoutePublication"], "preTrialService.sourceRoutePublication"),
            ReadString(props["sourceSnapshotHash"], "preTrialService.sourceSnapshotHash"),
            ReadTime(props["capturedAt"], "preTrialService.capturedAt"));
    }

    public static CommitFenceRecord ReadFence(ReadOnlySpan<byte> utf8)
    {
        using var document = JsonDocument.Parse(utf8.ToArray(), DocumentOptions);
        var props = ReadProperties(
            document.RootElement,
            "schemaVersion",
            "pluginId",
            "sequence",
            "generation",
            "revision",
            "txnId",
            "packageHash",
            "snapshotHash",
            "createdAt",
            "recordHash");

        return new CommitFenceRecord
        {
            SchemaVersion = ReadInt32(props["schemaVersion"], "schemaVersion"),
            PluginId = ReadString(props["pluginId"], "pluginId"),
            Sequence = ReadInt64(props["sequence"], "sequence"),
            Generation = ReadInt32(props["generation"], "generation"),
            Revision = ReadInt64(props["revision"], "revision"),
            TxnId = ReadString(props["txnId"], "txnId"),
            PackageHash = ReadNullableString(props["packageHash"], "packageHash"),
            SnapshotHash = ReadNullableString(props["snapshotHash"], "snapshotHash"),
            CreatedAt = ReadTime(props["createdAt"], "createdAt"),
            RecordHash = ReadString(props["recordHash"], "recordHash"),
        };
    }

    public static PluginIndex ReadIndex(ReadOnlySpan<byte> utf8)
    {
        using var document = JsonDocument.Parse(utf8.ToArray(), DocumentOptions);
        var props = ReadProperties(document.RootElement, "schemaVersion", "sequence", "plugins", "indexHash");

        var plugins = new Dictionary<string, PluginIndexEntry>(StringComparer.Ordinal);
        foreach (var pair in ReadObject(props["plugins"], "plugins"))
        {
            var entryProps = ReadProperties(pair.Value, "state", "createdAt", "initTxnId", "tombstonedAt");
            plugins.Add(
                pair.Name,
                new PluginIndexEntry(
                    pair.Name,
                    ReadEnum<PluginIndexEntryState>(entryProps["state"], $"plugins.{pair.Name}.state"),
                    ReadTime(entryProps["createdAt"], $"plugins.{pair.Name}.createdAt"),
                    ReadString(entryProps["initTxnId"], $"plugins.{pair.Name}.initTxnId"),
                    ReadNullableTime(entryProps["tombstonedAt"], $"plugins.{pair.Name}.tombstonedAt")));
        }

        return new PluginIndex
        {
            SchemaVersion = ReadInt32(props["schemaVersion"], "schemaVersion"),
            Sequence = ReadInt64(props["sequence"], "sequence"),
            Plugins = plugins,
            IndexHash = ReadString(props["indexHash"], "indexHash"),
        };
    }

    public static StoreMeta ReadMeta(ReadOnlySpan<byte> utf8)
    {
        using var document = JsonDocument.Parse(utf8.ToArray(), DocumentOptions);
        var props = ReadProperties(
            document.RootElement,
            "schemaVersion",
            "storeId",
            "lastSeenUtc",
            "lastAcceptedTrustSequence",
            "lastAcceptedRevocationSequence",
            "metaHash");

        return new StoreMeta
        {
            SchemaVersion = ReadInt32(props["schemaVersion"], "schemaVersion"),
            StoreId = ReadString(props["storeId"], "storeId"),
            LastSeenUtc = ReadTime(props["lastSeenUtc"], "lastSeenUtc"),
            LastAcceptedTrustSequence = ReadInt64(props["lastAcceptedTrustSequence"], "lastAcceptedTrustSequence"),
            LastAcceptedRevocationSequence = ReadInt64(
                props["lastAcceptedRevocationSequence"],
                "lastAcceptedRevocationSequence"),
            MetaHash = ReadString(props["metaHash"], "metaHash"),
        };
    }

    public static JournalRecord ReadJournal(ReadOnlySpan<byte> utf8)
    {
        using var document = JsonDocument.Parse(utf8.ToArray(), DocumentOptions);
        var props = ReadProperties(
            document.RootElement,
            "seq",
            "txnId",
            "event",
            "fromGeneration",
            "toGeneration",
            "candidateVersion",
            "candidateHash",
            "at",
            "prevHash",
            "recordHash");

        return new JournalRecord
        {
            Seq = ReadInt64(props["seq"], "seq"),
            TxnId = ReadString(props["txnId"], "txnId"),
            Event = ReadString(props["event"], "event"),
            FromGeneration = ReadInt32(props["fromGeneration"], "fromGeneration"),
            ToGeneration = ReadInt32(props["toGeneration"], "toGeneration"),
            CandidateVersion = ReadNullableString(props["candidateVersion"], "candidateVersion"),
            CandidateHash = ReadNullableString(props["candidateHash"], "candidateHash"),
            At = ReadTime(props["at"], "at"),
            PrevHash = ReadNullableString(props["prevHash"], "prevHash"),
            RecordHash = ReadString(props["recordHash"], "recordHash"),
        };
    }

    private static Dictionary<string, JsonElement> ReadProperties(JsonElement element, params string[] expected)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new StateFormatException($"Expected a JSON object, found {element.ValueKind}.");
        }

        var allowed = new HashSet<string>(expected, StringComparer.Ordinal);
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
            {
                throw new StateFormatException($"Unknown JSON property '{property.Name}'.");
            }

            if (!result.TryAdd(property.Name, property.Value))
            {
                throw new StateFormatException($"Duplicate JSON property '{property.Name}'.");
            }
        }

        foreach (var name in expected)
        {
            if (!result.ContainsKey(name))
            {
                throw new StateFormatException($"Missing JSON property '{name}'.");
            }
        }

        return result;
    }

    private static IEnumerable<JsonProperty> ReadObject(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new StateFormatException($"'{name}' must be a JSON object.");
        }

        return element.EnumerateObject();
    }

    private static string ReadString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            throw new StateFormatException($"'{name}' must be a JSON string.");
        }

        return element.GetString() ?? string.Empty;
    }

    private static string? ReadNullableString(JsonElement element, string name)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => element.GetString(),
            _ => throw new StateFormatException($"'{name}' must be a string or null."),
        };
    }

    private static int ReadInt32(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var value))
        {
            throw new StateFormatException($"'{name}' must be a 32-bit integer.");
        }

        return value;
    }

    private static long ReadInt64(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out var value))
        {
            throw new StateFormatException($"'{name}' must be a 64-bit integer.");
        }

        return value;
    }

    private static bool ReadBoolean(JsonElement element, string name)
    {
        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new StateFormatException($"'{name}' must be a boolean."),
        };
    }

    private static DateTime ReadTime(JsonElement element, string name) =>
        ParseTime(ReadString(element, name));

    private static DateTime? ReadNullableTime(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return ReadTime(element, name);
    }

    private static TEnum ReadEnum<TEnum>(JsonElement element, string name)
        where TEnum : struct, Enum
    {
        var value = ReadString(element, name);
        if (!Enum.TryParse<TEnum>(value, ignoreCase: false, out var parsed)
            || !Enum.IsDefined(parsed)
            || !string.Equals(parsed.ToString(), value, StringComparison.Ordinal))
        {
            throw new StateFormatException($"'{name}' has unknown value '{value}'.");
        }

        return parsed;
    }

    private static TEnum? ReadNullableEnum<TEnum>(JsonElement element, string name)
        where TEnum : struct, Enum
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return ReadEnum<TEnum>(element, name);
    }
}
