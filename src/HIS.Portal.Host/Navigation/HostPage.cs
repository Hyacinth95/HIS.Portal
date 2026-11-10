using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Host.Navigation;

/// <summary>
/// Default host page implementation. Built-in platform pages use it directly; tests and future
/// plugin adapters can derive or implement <see cref="IHostPage"/> instead.
/// </summary>
public class HostPage : IHostPage
{
    private PageEditState _editState;
    private int _released;

    public HostPage(PageKey key, string title, bool canClose = true, PageEditState editState = PageEditState.Clean)
    {
        Key = key;
        Title = title;
        CanClose = canClose;
        _editState = editState;
    }

    public PageKey Key { get; }

    public string Title { get; }

    public bool CanClose { get; }

    public PageEditState EditState => _editState;

    public bool HasUnsavedChanges =>
        _editState is PageEditState.Dirty or PageEditState.Saving or PageEditState.SaveFailed;

    public bool IsReleased => Volatile.Read(ref _released) != 0;

    public event EventHandler? StateChanged;

    public virtual ValueTask OnActivatedAsync(CancellationToken ct) => ValueTask.CompletedTask;

    public virtual ValueTask OnDeactivatedAsync(CancellationToken ct) => ValueTask.CompletedTask;

    public virtual ValueTask<bool> SaveAsync(CancellationToken ct)
    {
        SetEditState(PageEditState.Clean);
        return ValueTask.FromResult(true);
    }

    public virtual ValueTask DiscardAsync(CancellationToken ct)
    {
        SetEditState(PageEditState.Clean);
        return ValueTask.CompletedTask;
    }

    public virtual ValueTask ReleaseAsync(CancellationToken ct)
    {
        Interlocked.Exchange(ref _released, 1);
        return ValueTask.CompletedTask;
    }

    protected void SetEditState(PageEditState state)
    {
        if (_editState == state)
            return;

        _editState = state;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }
}
