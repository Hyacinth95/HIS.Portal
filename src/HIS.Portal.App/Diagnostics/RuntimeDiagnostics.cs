namespace HIS.Portal.Diagnostics;

public sealed class RuntimeDiagnostics
{
    private readonly object _gate = new();
    private readonly List<string> _events = [];
    private int _pageCreated;
    private int _pageReleased;
    private int _webAdapterCreated;
    private int _webAdapterDestroyed;
    private int _webAdapterDisposeRequested;
    private int _webAdapterDisposeSucceeded;

    public event EventHandler? Changed;

    public int PageCreated => Volatile.Read(ref _pageCreated);

    public int PageReleased => Volatile.Read(ref _pageReleased);

    public int WebAdapterCreated => Volatile.Read(ref _webAdapterCreated);

    /// <summary>Count of real AdapterDestroyed events, not explicit Dispose requests.</summary>
    public int WebAdapterDestroyed => Volatile.Read(ref _webAdapterDestroyed);

    public int WebAdapterDisposeRequested => Volatile.Read(ref _webAdapterDisposeRequested);

    public int WebAdapterDisposeSucceeded => Volatile.Read(ref _webAdapterDisposeSucceeded);

    public IReadOnlyList<string> Events
    {
        get
        {
            lock (_gate)
                return _events.ToArray();
        }
    }

    public string Summary =>
        $"页面创建 {PageCreated} / 释放 {PageReleased} · WebView 创建 {WebAdapterCreated} / 销毁事件 {WebAdapterDestroyed} / Dispose {WebAdapterDisposeSucceeded}/{WebAdapterDisposeRequested}";

    public void RecordPageCreated(string key) => Record(
        $"PageCreated {key}",
        () => Interlocked.Increment(ref _pageCreated));

    public void RecordPageReleased(string key) => Record(
        $"PageReleased {key}",
        () => Interlocked.Increment(ref _pageReleased));

    public void RecordWebAdapterCreated(string adapter) => Record(
        $"WebAdapterCreated {adapter}",
        () => Interlocked.Increment(ref _webAdapterCreated));

    public void RecordWebAdapterDestroyed(string adapter) => Record(
        $"WebAdapterDestroyed {adapter}",
        () => Interlocked.Increment(ref _webAdapterDestroyed));

    public void RecordWebAdapterDisposeRequested(string adapter) => Record(
        $"WebAdapterDisposeRequested {adapter}",
        () => Interlocked.Increment(ref _webAdapterDisposeRequested));

    public void RecordWebAdapterDisposeSucceeded(string adapter) => Record(
        $"WebAdapterDisposeSucceeded {adapter}",
        () => Interlocked.Increment(ref _webAdapterDisposeSucceeded));

    public void RecordNote(string note) => Record(note, null);

    private void Record(string message, Action? counter)
    {
        counter?.Invoke();
        lock (_gate)
        {
            _events.Add($"{DateTime.Now:HH:mm:ss.fff} {message}");
            if (_events.Count > 500)
                _events.RemoveRange(0, _events.Count - 500);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
