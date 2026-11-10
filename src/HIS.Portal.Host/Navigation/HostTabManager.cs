using System.Collections.ObjectModel;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Host.Navigation;

/// <summary>
/// Owns the open-page list. Behaviour mirrors the accepted M1 manager but is generalized to
/// <see cref="IHostPage"/>: same-key open activates the existing page, closing is guarded by
/// CanClose and unsaved-change decisions, and release is idempotent.
/// </summary>
public sealed class HostTabManager
{
    private readonly ObservableCollection<IHostPage> _documents = [];
    private readonly ReadOnlyObservableCollection<IHostPage> _readOnlyDocuments;
    private readonly HashSet<PageKey> _closing = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IHostPage? _active;

    public HostTabManager()
    {
        _readOnlyDocuments = new ReadOnlyObservableCollection<IHostPage>(_documents);
    }

    public ReadOnlyObservableCollection<IHostPage> Documents => _readOnlyDocuments;

    public IHostPage? Active => _active;

    /// <summary>
    /// Set by the exit coordinator before collecting dirty-page decisions. New opens,
    /// activations and individual closes are rejected until exit is cancelled or the host exits.
    /// </summary>
    public bool IsExitInProgress { get; private set; }

    /// <summary>
    /// Atomically enters the exit gate. It fails when a single-page close is already waiting
    /// (those close operations have already reserved their PageKey in the same table), so exit
    /// and an in-flight close cannot prompt/save/release the same page concurrently.
    /// </summary>
    public bool TryBeginExit(CancellationToken ct = default)
    {
        _gate.Wait(ct);
        try
        {
            if (IsExitInProgress || _closing.Count > 0)
                return false;

            IsExitInProgress = true;
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void EndExit() => IsExitInProgress = false;

    public Func<IHostPage, Task<CloseDecision>>? ClosePrompt { get; set; }

    public event EventHandler? ActiveChanged;

    public event EventHandler<HostPageEventArgs>? PageOpened;

    public event EventHandler<HostPageEventArgs>? PageReleasing;

    public event EventHandler<HostPageEventArgs>? PageClosed;

    public IHostPage? Find(PageKey key) =>
        _documents.FirstOrDefault(page => page.Key == key);

    public async Task<HostPageOpenResult> OpenAsync(IHostPage page, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(page);

        await _gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            if (IsExitInProgress)
                return HostPageOpenResult.Busy;

            var existing = Find(page.Key);
            if (existing is not null)
            {
                if (_closing.Contains(page.Key))
                    return HostPageOpenResult.Busy;

                await SetActiveCoreAsync(existing, ct).ConfigureAwait(true);
                return HostPageOpenResult.Activated;
            }

            if (_closing.Contains(page.Key))
                return HostPageOpenResult.Busy;

            _documents.Add(page);
            PageOpened?.Invoke(this, new HostPageEventArgs(page));
            await SetActiveCoreAsync(page, ct).ConfigureAwait(true);
            return HostPageOpenResult.Opened;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> ActivateAsync(IHostPage page, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(page);

        await _gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            if (IsExitInProgress || !_documents.Contains(page) || _closing.Contains(page.Key))
                return false;

            await SetActiveCoreAsync(page, ct).ConfigureAwait(true);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> ActivateAsync(PageKey key, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(true);
        IHostPage? page;
        try
        {
            page = Find(key);
        }
        finally
        {
            _gate.Release();
        }

        return page is not null && await ActivateAsync(page, ct).ConfigureAwait(true);
    }

    /// <summary>
    /// Closes a page. A page with unsaved changes asks <see cref="ClosePrompt"/> unless a
    /// deterministic decision is supplied. Cancellation and save failure leave the page open
    /// and keep its state.
    /// </summary>
    public async Task<bool> TryCloseAsync(
        IHostPage page,
        CloseDecision? decision = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(page);

        await _gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            if (IsExitInProgress || !page.CanClose || !_documents.Contains(page) || !_closing.Add(page.Key))
                return false;
        }
        finally
        {
            _gate.Release();
        }

        try
        {
            if (page.HasUnsavedChanges)
            {
                var actualDecision = decision
                    ?? (ClosePrompt is null
                        ? CloseDecision.Cancel
                        : await ClosePrompt(page).ConfigureAwait(true));

                switch (actualDecision)
                {
                    case CloseDecision.Cancel:
                        return false;
                    case CloseDecision.Discard:
                        await page.DiscardAsync(ct).ConfigureAwait(true);
                        break;
                    case CloseDecision.Save:
                        if (!await page.SaveAsync(ct).ConfigureAwait(true))
                            return false;
                        break;
                    default:
                        return false;
                }
            }

            if (page.HasUnsavedChanges)
                return false;

            // Re-evaluate at the commit boundary. The user may have switched tabs, closed
            // another page, or started another close while the prompt/save was awaited.
            await _gate.WaitAsync(ct).ConfigureAwait(true);
            try
            {
                if (!_documents.Contains(page))
                    return false;

                var wasActive = ReferenceEquals(page, _active);
                var originalIndex = _documents.IndexOf(page);

                if (wasActive)
                    await page.OnDeactivatedAsync(ct).ConfigureAwait(true);

                PageReleasing?.Invoke(this, new HostPageEventArgs(page));
                _documents.Remove(page);
                await page.ReleaseAsync(ct).ConfigureAwait(true);
                PageClosed?.Invoke(this, new HostPageEventArgs(page));

                if (wasActive)
                {
                    var next = FindNextForActivation(originalIndex);
                    await SetActiveCoreAsync(next, ct, deactivatePrevious: false).ConfigureAwait(true);
                }
                else if (_active is null && _documents.Count > 0)
                {
                    var next = FindNextForActivation(0);
                    await SetActiveCoreAsync(next, ct, deactivatePrevious: false).ConfigureAwait(true);
                }

                return true;
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            await RemoveClosingAsync(page.Key).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Releases every remaining document for a confirmed exit. The caller must already have
    /// collected and applied all dirty-page decisions. Non-closable shell pages are released too.
    /// </summary>
    public async Task<IReadOnlyList<IHostPage>> ReleaseAllAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            var pages = _documents.ToArray();
            if (_active is not null)
                await _active.OnDeactivatedAsync(ct).ConfigureAwait(true);

            foreach (var page in pages)
            {
                PageReleasing?.Invoke(this, new HostPageEventArgs(page));
                _documents.Remove(page);
                await page.ReleaseAsync(ct).ConfigureAwait(true);
                PageClosed?.Invoke(this, new HostPageEventArgs(page));
            }

            _active = null;
            ActiveChanged?.Invoke(this, EventArgs.Empty);
            return pages;
        }
        finally
        {
            _gate.Release();
        }
    }

    private IHostPage? FindNextForActivation(int removedIndex)
    {
        for (var index = removedIndex; index < _documents.Count; index++)
        {
            var candidate = _documents[index];
            if (!_closing.Contains(candidate.Key))
                return candidate;
        }

        for (var index = removedIndex - 1; index >= 0; index--)
        {
            var candidate = _documents[index];
            if (!_closing.Contains(candidate.Key))
                return candidate;
        }

        return null;
    }

    private async Task SetActiveCoreAsync(
        IHostPage? page,
        CancellationToken ct,
        bool deactivatePrevious = true)
    {
        if (ReferenceEquals(_active, page))
            return;

        if (page is not null && !_documents.Contains(page))
            throw new InvalidOperationException($"Page '{page.Key}' is not open.");

        var previous = _active;
        if (deactivatePrevious && previous is not null)
            await previous.OnDeactivatedAsync(ct).ConfigureAwait(true);

        _active = page;
        if (page is not null)
            await page.OnActivatedAsync(ct).ConfigureAwait(true);

        ActiveChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task RemoveClosingAsync(PageKey key)
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(true);
        try
        {
            _closing.Remove(key);
        }
        finally
        {
            _gate.Release();
        }
    }
}
