using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Tests.Runtime;

/// <summary>A controllable neutral plugin page; no business data, no UI.</summary>
public sealed class FakePluginPage : IPluginPage
{
    private PageEditState _editState;
    private int _saveCalls;
    private int _releaseCalls;

    public FakePluginPage(PageKey key, string title = "中性页面", PageEditState editState = PageEditState.Clean)
    {
        Key = key;
        Title = title;
        _editState = editState;
    }

    public PageKey Key { get; }

    public string Title { get; set; }

    public bool CanClose { get; set; } = true;

    public PageEditState EditState => _editState;

    public bool HasUnsavedChanges =>
        _editState is PageEditState.Dirty or PageEditState.Saving or PageEditState.SaveFailed;

    public int SaveCalls => Volatile.Read(ref _saveCalls);

    public int ReleaseCalls => Volatile.Read(ref _releaseCalls);

    public Func<CancellationToken, ValueTask<bool>>? SaveHandler { get; set; }

    public Func<CancellationToken, ValueTask>? ReleaseHandler { get; set; }

    public event EventHandler? EditStateChanged;

    public event EventHandler<PageCloseRequestedEventArgs>? CloseRequested;

    public void SetEditState(PageEditState state)
    {
        if (_editState == state)
            return;
        _editState = state;
        EditStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RequestClose()
    {
        var args = new PageCloseRequestedEventArgs();
        CloseRequested?.Invoke(this, args);
    }

    public ValueTask OnActivatedAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public ValueTask OnDeactivatedAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public async ValueTask<bool> SaveAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _saveCalls);
        if (SaveHandler is not null)
            return await SaveHandler(cancellationToken);

        SetEditState(PageEditState.Clean);
        return true;
    }

    public ValueTask DiscardAsync(CancellationToken cancellationToken)
    {
        SetEditState(PageEditState.Clean);
        return ValueTask.CompletedTask;
    }

    public async ValueTask ReleaseAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _releaseCalls);
        if (ReleaseHandler is not null)
            await ReleaseHandler(cancellationToken);
    }
}
