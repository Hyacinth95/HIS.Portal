using System.Text.Json;
using System.Text.Json.Serialization;

namespace HIS.Portal.Runtime.Diagnostics;

/// <summary>Stable runtime failure reasons (diagnostics only, not a plugin-visible contract).</summary>
public static class PluginRuntimeReasonCodes
{
    public const string AlreadyRunning = "AlreadyRunning";

    public const string Busy = "Busy";

    public const string Cancelled = "Cancelled";

    public const string StartTimeout = "StartTimeout";

    public const string StopTimeout = "StopTimeout";

    public const string LoadFailed = "LoadFailed";

    public const string InitializeFailed = "InitializeFailed";

    public const string StartFailed = "StartFailed";

    public const string PageFactoryMissing = "PageFactoryMissing";

    public const string NotRunning = "NotRunning";

    public const string PagesHeld = "PagesHeld";

    public const string StopRefused = "StopRefused";

    public const string StopFailed = "StopFailed";

    public const string StopRequired = "StopRequired";

    public const string UnloadPending = "UnloadPending";

    public const string Unloaded = "Unloaded";

    public const string StaleMaterial = "StaleMaterial";

    public const string RouteNotPublished = "RouteNotPublished";
}

/// <summary>Lifecycle of one in-process plugin instance (implementation design 6.5.2).</summary>
public enum PluginInstanceState
{
    Discovered,
    Loaded,
    Initialized,
    Started,
    Stopping,
    Stopped,
    Faulted,
    Unloaded,
}

public sealed record PluginRuntimeEvent(
    DateTimeOffset AtUtc,
    string PluginId,
    string? Version,
    string Event,
    string Detail);

public sealed record PluginRuntimeInstanceDiagnostic(
    string PluginId,
    string Version,
    string AlcName,
    int AlcId,
    string State,
    int PageReferences,
    int EventSubscriptions,
    DateTimeOffset LoadedAtUtc,
    DateTimeOffset? StartedAtUtc,
    string? FaultReason);

public sealed record PluginUnloadObservation(
    DateTimeOffset AtUtc,
    string PluginId,
    string Version,
    string AlcName,
    int AlcId,
    bool Unloaded,
    bool Pending,
    int GcAttempts,
    bool AlcAlive,
    bool InstanceAlive,
    string Detail);

/// <summary>
/// Observable runtime state: lifecycle events, per-instance counters and unload observations. It is
/// deliberately append-only and never clears evidence; a pending unload stays diagnosable.
/// </summary>
public sealed class PluginRuntimeDiagnostics
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly object _sync = new();
    private readonly List<PluginRuntimeEvent> _events = [];
    private readonly List<PluginUnloadObservation> _unloads = [];
    private readonly Dictionary<string, MutableInstance> _instances = new(StringComparer.Ordinal);
    private DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;

    public void Record(string pluginId, string? version, string @event, string detail)
    {
        lock (_sync)
        {
            _events.Add(new PluginRuntimeEvent(DateTimeOffset.UtcNow, pluginId, version, @event, detail));
        }
    }

    public void AddInstance(string pluginId, string version, string alcName, int alcId)
    {
        lock (_sync)
        {
            var key = Key(pluginId, version);
            _instances[key] = new MutableInstance(pluginId, version, alcName, alcId, DateTimeOffset.UtcNow);
        }
    }

    public void SetState(string pluginId, string version, PluginInstanceState state, string? detail = null) =>
        SetState(pluginId, version, alcId: null, state, detail);

    /// <summary>
    /// Updates state only when the diagnostic entry still belongs to the exact ALC. A late callback of
    /// an old instance can therefore never overwrite the state of a newer instance.
    /// </summary>
    public void SetState(string pluginId, string version, int? alcId, PluginInstanceState state, string? detail = null)
    {
        lock (_sync)
        {
            if (!_instances.TryGetValue(Key(pluginId, version), out var instance))
                return;

            if (alcId is not null && instance.AlcId != alcId.Value)
            {
                _events.Add(new PluginRuntimeEvent(
                    DateTimeOffset.UtcNow,
                    pluginId,
                    version,
                    "state-ignored-stale",
                    $"alcId={alcId.Value}; current={instance.AlcId}; state={state}"));
                return;
            }

            instance.State = state.ToString();
            if (state == PluginInstanceState.Started)
                instance.StartedAtUtc = DateTimeOffset.UtcNow;
            if (state == PluginInstanceState.Faulted)
                instance.FaultReason = detail;
            _events.Add(new PluginRuntimeEvent(DateTimeOffset.UtcNow, pluginId, version, $"state:{state}", detail ?? string.Empty));
        }
    }

    public void AdjustPageReferences(string pluginId, string version, int delta) =>
        AdjustPageReferences(pluginId, version, alcId: null, delta);

    public void AdjustPageReferences(string pluginId, string version, int? alcId, int delta)
    {
        lock (_sync)
        {
            if (!_instances.TryGetValue(Key(pluginId, version), out var instance))
                return;
            if (alcId is not null && instance.AlcId != alcId.Value)
            {
                _events.Add(new PluginRuntimeEvent(
                    DateTimeOffset.UtcNow,
                    pluginId,
                    version,
                    "page-reference-ignored-stale",
                    $"alcId={alcId.Value}; current={instance.AlcId}; delta={delta}"));
                return;
            }

            instance.PageReferences = Math.Max(0, instance.PageReferences + delta);
        }
    }

    public void AdjustEventSubscriptions(string pluginId, string version, int delta) =>
        AdjustEventSubscriptions(pluginId, version, alcId: null, delta);

    public void AdjustEventSubscriptions(string pluginId, string version, int? alcId, int delta)
    {
        lock (_sync)
        {
            if (!_instances.TryGetValue(Key(pluginId, version), out var instance))
                return;
            if (alcId is not null && instance.AlcId != alcId.Value)
            {
                _events.Add(new PluginRuntimeEvent(
                    DateTimeOffset.UtcNow,
                    pluginId,
                    version,
                    "subscription-ignored-stale",
                    $"alcId={alcId.Value}; current={instance.AlcId}; delta={delta}"));
                return;
            }

            instance.EventSubscriptions = Math.Max(0, instance.EventSubscriptions + delta);
        }
    }

    public void RemoveInstance(string pluginId, string version)
    {
        lock (_sync)
        {
            _instances.Remove(Key(pluginId, version));
        }
    }

    public void RemoveInstance(string pluginId, string version, int alcId)
    {
        lock (_sync)
        {
            var key = Key(pluginId, version);
            if (_instances.TryGetValue(key, out var instance) && instance.AlcId != alcId)
            {
                _events.Add(new PluginRuntimeEvent(
                    DateTimeOffset.UtcNow,
                    pluginId,
                    version,
                    "remove-instance-ignored-stale",
                    $"alcId={alcId}; current={instance.AlcId}"));
                return;
            }

            _instances.Remove(key);
        }
    }

    public bool HasInstance(string pluginId, string version)
    {
        lock (_sync)
            return _instances.ContainsKey(Key(pluginId, version));
    }

    public void RecordUnload(PluginUnloadObservation observation)
    {
        lock (_sync)
        {
            _unloads.Add(observation);
            _events.Add(new PluginRuntimeEvent(
                observation.AtUtc,
                observation.PluginId,
                observation.Version,
                observation.Pending ? "unload-pending" : "unloaded",
                observation.Detail));
        }
    }

    public IReadOnlyList<PluginRuntimeEvent> Events
    {
        get
        {
            lock (_sync)
                return _events.ToArray();
        }
    }

    public IReadOnlyList<PluginUnloadObservation> Unloads
    {
        get
        {
            lock (_sync)
                return _unloads.ToArray();
        }
    }

    public IReadOnlyList<PluginRuntimeInstanceDiagnostic> Instances
    {
        get
        {
            lock (_sync)
                return _instances.Values.Select(instance => instance.Snapshot()).ToArray();
        }
    }

    public PluginRuntimeInstanceDiagnostic? GetInstance(string pluginId, string version)
    {
        lock (_sync)
            return _instances.TryGetValue(Key(pluginId, version), out var instance) ? instance.Snapshot() : null;
    }

    public string ToJson() => JsonSerializer.Serialize(
        new
        {
            schemaVersion = 1,
            startedAtUtc = _startedAtUtc,
            generatedAtUtc = DateTimeOffset.UtcNow,
            events = Events,
            instances = Instances,
            unloads = Unloads,
        },
        JsonOptions);

    public void WriteJson(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        File.WriteAllText(path, ToJson());
    }

    private static string Key(string pluginId, string version) => pluginId + "\u001f" + version;

    private sealed class MutableInstance(
        string pluginId,
        string version,
        string alcName,
        int alcId,
        DateTimeOffset loadedAtUtc)
    {
        public string PluginId { get; } = pluginId;

        public string Version { get; } = version;

        public string AlcName { get; } = alcName;

        public int AlcId { get; } = alcId;

        public string State { get; set; } = PluginInstanceState.Loaded.ToString();

        public int PageReferences { get; set; }

        public int EventSubscriptions { get; set; }

        public DateTimeOffset LoadedAtUtc { get; } = loadedAtUtc;

        public DateTimeOffset? StartedAtUtc { get; set; }

        public string? FaultReason { get; set; }

        public PluginRuntimeInstanceDiagnostic Snapshot() => new(
            PluginId,
            Version,
            AlcName,
            AlcId,
            State,
            PageReferences,
            EventSubscriptions,
            LoadedAtUtc,
            StartedAtUtc,
            FaultReason);
    }
}




