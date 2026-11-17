using System.Text.Json;
using System.Text.Json.Serialization;
using HIS.Portal.Host.Bootstrap;
using HIS.Portal.Host.Infrastructure;

namespace HIS.Portal.Host.Diagnostics;

public sealed record HostDiagnosticEvent(DateTimeOffset TimestampUtc, string Category, string Message);

public sealed record HostDiagnosticsSnapshot(
    string InstanceId,
    DateTimeOffset StartedAtUtc,
    int ProcessId,
    bool IsPrimaryInstance,
    bool AbandonedMutexRecovered,
    string MutexName,
    string StoreRoot,
    bool NoPlugins,
    bool SafeMode,
    string? SelfTestPath,
    string DiagnosticsDirectory,
    string RuntimeVersion,
    string OperatingSystem,
    bool PluginLoadingImplemented,
    int ActivationRequestCount,
    int PagesOpened,
    int PagesClosed,
    int PagesReleased,
    int PageOpenFailures,
    IReadOnlyList<HostDiagnosticEvent> Events)
{
    [JsonIgnore]
    public string Summary =>
        $"{(IsPrimaryInstance ? "主实例" : "第二实例")} · 标签 {PagesOpened - PagesClosed} · 激活 {ActivationRequestCount} · 插件未加载";
}

/// <summary>
/// Observable S0 host diagnostics. It records lifecycle facts only; it never contains patient,
/// token, connection-string or business data and it never writes the store.
/// </summary>
public sealed class HostDiagnostics
{
    private readonly object _gate = new();
    private readonly List<HostDiagnosticEvent> _events = [];
    private int _activationRequestCount;
    private int _pagesOpened;
    private int _pagesClosed;
    private int _pagesReleased;
    private int _pageOpenFailures;

    public HostDiagnostics(
        HostOptions options,
        bool isPrimaryInstance,
        bool abandonedMutexRecovered,
        string mutexName,
        bool seedStartupEvents = true)
    {
        Options = options;
        IsPrimaryInstance = isPrimaryInstance;
        AbandonedMutexRecovered = abandonedMutexRecovered;
        MutexName = mutexName;
        InstanceId = $"{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}-{Environment.ProcessId}-{Guid.NewGuid():N}";
        StartedAtUtc = DateTimeOffset.UtcNow;
        if (!seedStartupEvents)
            return;
        Record("host", $"Started; primary={isPrimaryInstance}; abandonedMutexRecovered={abandonedMutexRecovered}");
        Record("host", "Plugin loading is not implemented in S0; zero plugins are loaded.");
        if (options.SafeMode)
            Record("host", "Safe mode requested and recorded; S0 has no plugin loader to suppress.");
        if (options.NoPlugins)
            Record("host", "--no-plugins requested; startup is explicitly empty.");
        Record("store", $"Store root probe: {options.StoreRoot} (S0 does not write it).");
    }

    public HostOptions Options { get; }

    public string InstanceId { get; }

    public DateTimeOffset StartedAtUtc { get; }

    public bool IsPrimaryInstance { get; }

    public bool AbandonedMutexRecovered { get; }

    public string MutexName { get; }

    public event EventHandler? Changed;

    /// <summary>Number of UI/diagnostic subscribers; used by the S0 self-test to prove cleanup.</summary>
    public int ChangedSubscriberCount => Changed?.GetInvocationList().Length ?? 0;

    public int ActivationRequestCount => Volatile.Read(ref _activationRequestCount);

    public int PagesOpened => Volatile.Read(ref _pagesOpened);

    public int PagesClosed => Volatile.Read(ref _pagesClosed);

    public int PagesReleased => Volatile.Read(ref _pagesReleased);

    public int PageOpenFailures => Volatile.Read(ref _pageOpenFailures);

    public void RecordActivationRequest()
    {
        Interlocked.Increment(ref _activationRequestCount);
        Record("activation", "Second-instance activation signal received; raising the existing window.");
    }

    public void RecordPageOpened(string key)
    {
        Interlocked.Increment(ref _pagesOpened);
        Record("page", $"Opened {key}");
    }

    public void RecordPageClosed(string key)
    {
        Interlocked.Increment(ref _pagesClosed);
        Record("page", $"Closed {key}");
    }

    public void RecordPageReleased(string key)
    {
        Interlocked.Increment(ref _pagesReleased);
        Record("page", $"Released {key}");
    }

    public void RecordPageOpenFailure(string key, string reason)
    {
        Interlocked.Increment(ref _pageOpenFailures);
        Record("page", $"Open failed {key}: {reason}");
    }

    public void Record(string category, string message)
    {
        lock (_gate)
        {
            _events.Add(new HostDiagnosticEvent(DateTimeOffset.UtcNow, category, message));
            if (_events.Count > 500)
                _events.RemoveRange(0, _events.Count - 500);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public HostDiagnosticsSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new HostDiagnosticsSnapshot(
                InstanceId,
                StartedAtUtc,
                Environment.ProcessId,
                IsPrimaryInstance,
                AbandonedMutexRecovered,
                MutexName,
                Options.StoreRoot,
                Options.NoPlugins,
                Options.SafeMode,
                Options.SelfTestPath,
                Options.DiagnosticsDirectory,
                Environment.Version.ToString(),
                Environment.OSVersion.VersionString,
                PluginLoadingImplemented: false,
                ActivationRequestCount,
                PagesOpened,
                PagesClosed,
                PagesReleased,
                PageOpenFailures,
                _events.ToArray());
        }
    }

    public string ToDisplayText()
    {
        var snapshot = Snapshot();
        var lines = new List<string>
        {
            "S0 空宿主诊断",
            $"实例：{(snapshot.IsPrimaryInstance ? "主实例" : "第二实例")}",
            $"实例 ID：{snapshot.InstanceId}",
            $"进程：{snapshot.ProcessId}",
            $"启动（UTC）：{snapshot.StartedAtUtc:O}",
            $"互斥体：{snapshot.MutexName}",
            $"单实例恢复：{(snapshot.AbandonedMutexRecovered ? "已接管被遗弃互斥体" : "否")}",
            $"存储根：{snapshot.StoreRoot}",
            "存储写入：未实现（S0 只做只读探测）",
            $"插件：未加载（加载器未实现；--no-plugins={snapshot.NoPlugins}；--safe-mode={snapshot.SafeMode}）",
            $"运行时：{snapshot.RuntimeVersion}",
            $"系统：{snapshot.OperatingSystem}",
            $"标签：打开 {snapshot.PagesOpened} / 关闭 {snapshot.PagesClosed} / 释放 {snapshot.PagesReleased}",
            $"第二实例激活请求：{snapshot.ActivationRequestCount}",
            $"打开失败：{snapshot.PageOpenFailures}",
            string.Empty,
            "最近事件：",
        };

        foreach (var item in snapshot.Events.TakeLast(20))
            lines.Add($"{item.TimestampUtc:HH:mm:ss.fff} [{item.Category}] {item.Message}");

        return string.Join(Environment.NewLine, lines);
    }

    public void WriteJson(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (PathSafety.ContainsReparsePoint(fullPath))
            throw new InvalidOperationException("Diagnostics path must not contain a reparse point.");

        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var json = JsonSerializer.Serialize(
            Snapshot(),
            new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(fullPath, json);
    }
}
