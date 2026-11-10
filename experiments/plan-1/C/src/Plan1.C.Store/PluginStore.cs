using System.Text;
using System.Text.Json;

namespace Plan1.C.Store;

public sealed class AuthoritativeState
{
    public required PointerRecord Pointer { get; init; }
    public required SnapshotRecord Snapshot { get; init; }
    public required string PointerFileSha256 { get; init; }
    public required string SnapshotFileSha256 { get; init; }
}

public sealed class PluginStore
{
    public PluginStore(string root) : this(new StoreLayout(root))
    {
    }

    public PluginStore(StoreLayout layout)
    {
        Layout = layout;
        Journal = new Journal(layout);
        Events = new StoreEventLog(layout);
    }

    public StoreLayout Layout { get; }
    public Journal Journal { get; }
    public StoreEventLog Events { get; }

    /// <summary>
    /// Reads and fully verifies the authoritative pointer and its immutable snapshot.
    /// Any mismatch throws StoreCorruptionException; there is no silent fallback.
    /// </summary>
    public AuthoritativeState ReadAuthoritative(string pluginId)
    {
        var pointerPath = Layout.PointerPath(pluginId);
        if (!File.Exists(pointerPath))
        {
            throw new StoreCorruptionException("POINTER_MISSING", $"no authoritative pointer at '{pointerPath}'");
        }

        var pointerBytes = File.ReadAllBytes(pointerPath);
        var pointerFileSha = Hashing.Sha256Hex(pointerBytes);
        PointerRecord pointer;
        try
        {
            pointer = JsonDefaults.Deserialize<PointerRecord>(Encoding.UTF8.GetString(pointerBytes));
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new StoreCorruptionException("POINTER_MALFORMED", $"pointer is not valid JSON: {ex.Message}");
        }

        if (string.IsNullOrEmpty(pointer.PluginId) || string.IsNullOrEmpty(pointer.SnapshotFile))
        {
            throw new StoreCorruptionException("POINTER_INCOMPLETE", "pointer is missing pluginId or snapshotFile");
        }

        if (!string.Equals(pointer.PluginId, pluginId, StringComparison.Ordinal))
        {
            throw new StoreCorruptionException(
                "POINTER_PLUGIN_MISMATCH", $"pointer pluginId '{pointer.PluginId}' does not match '{pluginId}'");
        }

        var expectedPointerHash = Canonical.ComputePointerHash(pointer);
        if (!string.Equals(expectedPointerHash, pointer.PointerHash, StringComparison.Ordinal))
        {
            throw new StoreCorruptionException(
                "POINTER_HASH_MISMATCH",
                $"pointerHash mismatch: stored={pointer.PointerHash} recomputed={expectedPointerHash}");
        }

        var snapshotsRoot = Path.GetFullPath(Layout.SnapshotsDir(pluginId)) + Path.DirectorySeparatorChar;
        var snapshotPath = Path.GetFullPath(Path.Combine(Layout.PluginDir(pluginId), pointer.SnapshotFile));
        if (!snapshotPath.StartsWith(snapshotsRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new StoreCorruptionException(
                "POINTER_PATH_INVALID", $"snapshot path escapes the snapshots directory: '{pointer.SnapshotFile}'");
        }

        if (!File.Exists(snapshotPath))
        {
            throw new StoreCorruptionException("SNAPSHOT_MISSING", $"snapshot file not found: '{pointer.SnapshotFile}'");
        }

        var snapshotFileSha = Hashing.Sha256File(snapshotPath);
        if (!string.Equals(snapshotFileSha, pointer.SnapshotFileSha256, StringComparison.Ordinal))
        {
            throw new StoreCorruptionException(
                "SNAPSHOT_FILE_HASH_MISMATCH",
                $"snapshot file bytes changed: stored={pointer.SnapshotFileSha256} observed={snapshotFileSha}");
        }

        SnapshotRecord snapshot;
        try
        {
            snapshot = JsonDefaults.Deserialize<SnapshotRecord>(File.ReadAllText(snapshotPath));
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new StoreCorruptionException("SNAPSHOT_MALFORMED", $"snapshot is not valid JSON: {ex.Message}");
        }

        var expectedContentHash = Canonical.ComputeSnapshotContentHash(snapshot);
        if (!string.Equals(expectedContentHash, snapshot.ContentHash, StringComparison.Ordinal))
        {
            throw new StoreCorruptionException(
                "SNAPSHOT_CONTENT_HASH_MISMATCH",
                $"snapshot contentHash mismatch: stored={snapshot.ContentHash} recomputed={expectedContentHash}");
        }

        if (!string.Equals(snapshot.ContentHash, pointer.SnapshotContentHash, StringComparison.Ordinal))
        {
            throw new StoreCorruptionException(
                "SNAPSHOT_POINTER_CONTENT_MISMATCH",
                $"pointer content hash {pointer.SnapshotContentHash} != snapshot content hash {snapshot.ContentHash}");
        }

        if (snapshot.Generation != pointer.Generation || !string.Equals(snapshot.Version, pointer.Version, StringComparison.Ordinal))
        {
            throw new StoreCorruptionException(
                "SNAPSHOT_POINTER_MISMATCH",
                $"snapshot ({snapshot.Version} gen {snapshot.Generation}) != pointer ({pointer.Version} gen {pointer.Generation})");
        }

        return new AuthoritativeState
        {
            Pointer = pointer,
            Snapshot = snapshot,
            PointerFileSha256 = pointerFileSha,
            SnapshotFileSha256 = snapshotFileSha,
        };
    }

    public PluginStateRecord? TryReadState(string pluginId)
    {
        var path = Layout.StatePath(pluginId);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonDefaults.Deserialize<PluginStateRecord>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    public void WriteState(PluginStateRecord state)
    {
        state.Schema = 1;
        state.PluginId = StoreLayout.SafePluginId(state.PluginId);
        DurableFile.WriteAllText(Layout.StatePath(state.PluginId), JsonDefaults.Serialize(state));
    }

    /// <summary>
    /// Durable readiness sidecar. It is written through the same-volume File.Replace path and
    /// keeps the previous record as a backup. A torn write becomes an invalid hash and the route
    /// gate denies, rather than exposing routes from a partial readiness record.
    /// </summary>
    public ReadinessRecord WriteReadiness(ReadinessRecord readiness)
    {
        readiness.Schema = 1;
        readiness.PluginId = StoreLayout.SafePluginId(readiness.PluginId);
        readiness.ReadyHash = Canonical.ComputeReadinessHash(readiness);
        var plain = new ReadinessRecord
        {
            Schema = readiness.Schema,
            PluginId = readiness.PluginId,
            Generation = readiness.Generation,
            Version = readiness.Version,
            SnapshotContentHash = readiness.SnapshotContentHash,
            ServiceReady = readiness.ServiceReady,
            TxnId = readiness.TxnId,
            UpdatedAtUtc = readiness.UpdatedAtUtc,
        };
        plain.ReadyHash = Canonical.ComputeReadinessHash(plain);
        var next = Layout.ReadinessNextPath(readiness.PluginId);
        DurableFile.WriteAllText(next, JsonDefaults.Serialize(plain));
        var destination = Layout.ReadinessPath(readiness.PluginId);
        if (File.Exists(destination))
        {
            DurableFile.AtomicReplace(next, destination, Layout.ReadinessBackupPath(readiness.PluginId));
        }
        else
        {
            File.Move(next, destination);
        }

        return plain;
    }

    /// <summary>Reads and hash-verifies the readiness sidecar; null means it was never written.</summary>
    public ReadinessRecord? TryReadReadiness(string pluginId)
    {
        var path = Layout.ReadinessPath(pluginId);
        if (!File.Exists(path))
        {
            return null;
        }

        ReadinessRecord readiness;
        try
        {
            readiness = JsonDefaults.Deserialize<ReadinessRecord>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new StoreCorruptionException("READINESS_MALFORMED", $"readiness is not valid JSON: {ex.Message}");
        }

        if (!string.Equals(readiness.PluginId, pluginId, StringComparison.Ordinal))
        {
            throw new StoreCorruptionException("READINESS_PLUGIN_MISMATCH", "readiness plugin id mismatch");
        }

        var expected = Canonical.ComputeReadinessHash(readiness);
        if (!string.Equals(expected, readiness.ReadyHash, StringComparison.Ordinal))
        {
            throw new StoreCorruptionException(
                "READINESS_HASH_MISMATCH",
                $"readiness hash mismatch: stored={readiness.ReadyHash} recomputed={expected}");
        }

        return readiness;
    }

    public PointerRecord WritePointerAtomic(string pluginId, PointerRecord pointer)
    {
        pointer.PointerHash = Canonical.ComputePointerHash(pointer);
        var json = JsonDefaults.Serialize(pointer);
        var next = Layout.PointerNextPath(pluginId);
        DurableFile.WriteAllText(next, json);
        DurableFile.AtomicReplace(next, Layout.PointerPath(pluginId), Layout.PointerBackupPath(pluginId));
        return pointer;
    }

    /// <summary>Writes an immutable generation snapshot (Create semantics: never overwrite).</summary>
    public SnapshotRecord WriteSnapshot(string pluginId, SnapshotRecord snapshot)
    {
        snapshot.ContentHash = Canonical.ComputeSnapshotContentHash(snapshot);
        var path = Layout.SnapshotPath(pluginId, snapshot.Generation);
        if (File.Exists(path))
        {
            throw new InvalidOperationException($"snapshot already exists and is immutable: '{path}'");
        }

        DurableFile.WriteAllText(path, JsonDefaults.Serialize(snapshot));
        return snapshot;
    }

    /// <summary>Promotes a staged candidate into the immutable snapshot directory by same-volume rename.</summary>
    public string PromoteSnapshot(string pluginId, string stagingPath, int generation)
    {
        var destination = Layout.SnapshotPath(pluginId, generation);
        if (File.Exists(destination))
        {
            throw new InvalidOperationException($"snapshot already exists and is immutable: '{destination}'");
        }

        File.Move(stagingPath, destination);
        return destination;
    }

    public IReadOnlyList<(string Path, SnapshotRecord? Snapshot, string? Error)> ReadSnapshots(string pluginId)
    {
        var directory = Layout.SnapshotsDir(pluginId);
        if (!Directory.Exists(directory))
        {
            return Array.Empty<(string, SnapshotRecord?, string?)>();
        }

        var results = new List<(string, SnapshotRecord?, string?)>();
        foreach (var path in Directory.GetFiles(directory, "gen-*.json").OrderBy(p => p, StringComparer.Ordinal))
        {
            try
            {
                var snapshot = JsonDefaults.Deserialize<SnapshotRecord>(File.ReadAllText(path));
                results.Add((path, snapshot, null));
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                results.Add((path, null, ex.Message));
            }
        }

        return results;
    }

    /// <summary>Deletes every staging artifact. Safe whenever the per-plugin writer lock is held.</summary>
    public List<string> CleanupStaging(string pluginId)
    {
        var removed = new List<string>();
        var stagingDir = Layout.StagingDir(pluginId);
        if (Directory.Exists(stagingDir))
        {
            foreach (var file in Directory.GetFiles(stagingDir, "*", SearchOption.AllDirectories))
            {
                removed.Add(ToRelative(pluginId, file));
                File.Delete(file);
            }

            foreach (var dir in Directory.GetDirectories(stagingDir, "*", SearchOption.AllDirectories)
                         .OrderByDescending(d => d.Length))
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    Directory.Delete(dir);
                }
            }
        }

        var next = Layout.PointerNextPath(pluginId);
        if (File.Exists(next))
        {
            removed.Add(ToRelative(pluginId, next));
            File.Delete(next);
        }

        return removed;
    }

    /// <summary>Removes snapshot generations above the authoritative one; they can only be uncommitted candidates.</summary>
    public List<string> CleanupOrphanSnapshots(string pluginId, int authoritativeGeneration)
    {
        var removed = new List<string>();
        var directory = Layout.SnapshotsDir(pluginId);
        if (!Directory.Exists(directory))
        {
            return removed;
        }

        foreach (var path in Directory.GetFiles(directory, "gen-*.json"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var digits = name.StartsWith("gen-", StringComparison.Ordinal) ? name[4..] : "";
            if (!int.TryParse(digits, out var generation))
            {
                continue;
            }

            if (generation > authoritativeGeneration)
            {
                removed.Add(ToRelative(pluginId, path));
                File.Delete(path);
            }
        }

        return removed;
    }

    private string ToRelative(string pluginId, string path) =>
        Path.GetRelativePath(Layout.PluginDir(pluginId), path).Replace('\\', '/');

    /// <summary>
    /// Seeds generation 1 outside the transactional protocol. This is lab fixture setup, not a
    /// tested commit path; the journal still records intent + completed so analyzers see a normal
    /// terminal transaction.
    /// </summary>
    public AuthoritativeState Seed(
        string pluginId,
        string version,
        string payload,
        IEnumerable<string> routes,
        Dictionary<string, DependencyConstraint>? dependsOn = null)
    {
        Layout.EnsurePluginDirectories(pluginId);
        if (File.Exists(Layout.PointerPath(pluginId)))
        {
            throw new InvalidOperationException($"plugin '{pluginId}' already has an authoritative pointer");
        }

        var snapshot = new SnapshotRecord
        {
            PluginId = pluginId,
            Generation = 1,
            Version = version,
            Payload = payload,
            DependsOn = dependsOn ?? new Dictionary<string, DependencyConstraint>(StringComparer.Ordinal),
            Routes = routes.Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.Ordinal).ToList(),
            CreatedAtUtc = Clock.NowUtc(),
        };
        WriteSnapshot(pluginId, snapshot);

        var snapshotPath = Layout.SnapshotPath(pluginId, 1);
        var pointer = new PointerRecord
        {
            PluginId = pluginId,
            Generation = 1,
            Version = version,
            SnapshotFile = Layout.SnapshotRelativePath(1),
            SnapshotContentHash = snapshot.ContentHash,
            SnapshotFileSha256 = Hashing.Sha256File(snapshotPath),
            TxnId = $"seed-{pluginId}-g1",
            CommittedAtUtc = Clock.NowUtc(),
        };
        WritePointerAtomic(pluginId, pointer);

        Journal.Append(new JournalRecord
        {
            PluginId = pluginId,
            TxnId = pointer.TxnId,
            Event = "intent",
            FromGeneration = 0,
            ToGeneration = 1,
            Version = version,
            Reason = "SEED",
            Detail = "lab fixture seed (outside tested protocol)",
        });
        Journal.Append(new JournalRecord
        {
            PluginId = pluginId,
            TxnId = pointer.TxnId,
            Event = "completed",
            FromGeneration = 0,
            ToGeneration = 1,
            Version = version,
            Reason = "SEED",
            SnapshotFile = pointer.SnapshotFile,
            SnapshotFileSha256 = pointer.SnapshotFileSha256,
            PointerSha256 = pointer.PointerHash,
        });

        WriteState(new PluginStateRecord
        {
            PluginId = pluginId,
            State = "Active",
            Reason = "SEEDED",
            SinceUtc = Clock.NowUtc(),
            AuthoritativeGeneration = 1,
            AuthoritativeVersion = version,
            PointerSha256 = pointer.PointerHash,
            LastTxnId = pointer.TxnId,
            LastOutcome = "seeded",
        });

        return ReadAuthoritative(pluginId);
    }
}
