using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Host.Plugins;

/// <summary>
/// Adapts an SDK <see cref="IPluginPage"/> to the existing <see cref="Navigation.IHostPage"/>
/// contract without adding a second save/close policy. Edit-state notifications are forwarded, the
/// plugin subscriptions are removed exactly once, and the page hold is returned in a finally block
/// even when the plugin page release throws.
/// </summary>
public sealed class PluginHostPageAdapter : Navigation.IHostPage, IDisposable
{
    private readonly IPluginPage _page;
    private readonly string _version;
    private readonly PluginRuntimeDiagnostics? _diagnostics;
    private readonly PluginPageHold? _hold;
    private int _released;
    private int _subscribed;
    private Exception? _releaseError;

    public PluginHostPageAdapter(
        IPluginPage page,
        string version,
        PluginRuntimeDiagnostics? diagnostics = null,
        PluginPageHold? hold = null)
    {
        _page = page ?? throw new ArgumentNullException(nameof(page));
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        _version = version;
        _diagnostics = diagnostics;
        _hold = hold;

        _page.EditStateChanged += OnEditStateChanged;
        _page.CloseRequested += OnCloseRequested;
        _subscribed = 1;
        _diagnostics?.AdjustEventSubscriptions(Key.PluginId.Value, _version, hold?.AlcId, +2);
    }

    public PageKey Key => _page.Key;

    public string Title => _page.Title;

    public bool CanClose => _page.CanClose;

    public PageEditState EditState => _page.EditState;

    public bool HasUnsavedChanges => _page.HasUnsavedChanges;

    public bool IsReleased => Volatile.Read(ref _released) != 0;

    internal IPluginPage PageForView => _page;

    internal PluginPageHold? HoldForAdmission => _hold;

    internal string Version => _version;

    internal int AlcId => _hold?.AlcId ?? 0;

    /// <summary>The first page/unsubscribe/hold release error; the host still completes structural cleanup.</summary>
    public Exception? ReleaseError => _releaseError;

    public event EventHandler? StateChanged;

    /// <summary>Raised when the plugin page asks the host to close it; the host owns the decision.</summary>
    public event EventHandler? CloseRequested;

    public ValueTask OnActivatedAsync(CancellationToken ct) => _page.OnActivatedAsync(ct);

    public ValueTask OnDeactivatedAsync(CancellationToken ct) => _page.OnDeactivatedAsync(ct);

    public ValueTask<bool> SaveAsync(CancellationToken ct) => _page.SaveAsync(ct);

    public ValueTask DiscardAsync(CancellationToken ct) => _page.DiscardAsync(ct);

    public async ValueTask ReleaseAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
            return;

        // Each cleanup step is attempted even when an earlier one throws: the host's structural
        // removal already happened, and the hold/subscriptions must still be returned exactly once.
        try
        {
            Unsubscribe();
        }
        catch (Exception ex)
        {
            RecordReleaseError("page-unsubscribe-failed", ex);
        }

        try
        {
            await _page.ReleaseAsync(ct).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            RecordReleaseError("page-release-failed", ex);
        }

        if (_hold is not null)
        {
            try
            {
                await _hold.DisposeAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                RecordReleaseError("page-hold-release-failed", ex);
            }
        }

        // Surface the first cleanup error to the host manager after the structural cleanup and hold
        // release have completed; the manager records it and continues with the remaining pages.
        if (_releaseError is not null)
            throw _releaseError;
    }

    public void Dispose()
    {
        try
        {
            Unsubscribe();
        }
        catch (Exception ex)
        {
            RecordReleaseError("page-unsubscribe-failed", ex);
        }
    }

    private void RecordReleaseError(string @event, Exception exception)
    {
        _releaseError ??= exception.GetBaseException();
        _diagnostics?.Record(Key.PluginId.Value, _version, @event, _releaseError.Message);
    }

    private void OnEditStateChanged(object? sender, EventArgs e) => StateChanged?.Invoke(this, EventArgs.Empty);

    private void OnCloseRequested(object? sender, PageCloseRequestedEventArgs e)
    {
        // The host owns the close path (prompt/save/cancel); the plugin only signals intent.
        e.Cancel = true;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void Unsubscribe()
    {
        if (Interlocked.Exchange(ref _subscribed, 0) == 0)
            return;

        _page.EditStateChanged -= OnEditStateChanged;
        _page.CloseRequested -= OnCloseRequested;
        _diagnostics?.AdjustEventSubscriptions(Key.PluginId.Value, _version, _hold?.AlcId, -2);
        CloseRequested = null;
    }
}



