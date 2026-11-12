using System.Collections.ObjectModel;
using HIS.Portal.Host.Plugins;
using HIS.Portal.Runtime.Leases;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Host.Navigation;

public sealed class HostPageFailureEventArgs(IHostPage page, string phase, Exception exception) : EventArgs
{
    public IHostPage Page { get; } = page;

    public string Phase { get; } = phase;

    public Exception Exception { get; } = exception.GetBaseException();
}

/// <summary>
/// Owns the open-page list. Behaviour mirrors the accepted M1 manager but is generalized to
/// <see cref="IHostPage"/>: same-key open activates the existing page, closing is guarded by
/// CanClose and unsaved-change decisions, and release is idempotent.
///
/// Opening is a small transaction: the page is published and mounted, then activated. If mount or
/// first activation fails, <see cref="OpenAsync"/> atomically withdraws the page without asking the
/// user's normal close permission, restores the previous active page, removes the view and releases
/// the page exactly once. Cleanup errors are reported through <see cref="PageFailure"/> but never
/// leave the document list/view registry inconsistent.
/// </summary>
public sealed class HostTabManager
{
    private readonly ObservableCollection<IHostPage> _documents = [];
    private readonly ReadOnlyObservableCollection<IHostPage> _readOnlyDocuments;
    private readonly HashSet<PageKey> _closing = [];
    private readonly Dictionary<string, List<IHostPage>> _sealed = new(StringComparer.Ordinal);

    /// <summary>Structural state lock. The S4 commit boundary only ever takes this short lock.</summary>
    private readonly object _sync = new();

    /// <summary>Serializes multi-step async flows (open/close/exit/seal) across awaits.</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IHostPage? _active;

    /// <summary>
    /// Immutable occupancy snapshot, recomputed on the UI thread after every structural/edit-state
    /// change. Background stop-gate code reads this snapshot and never enumerates the host
    /// collections from a non-UI thread.
    /// </summary>
    private volatile Dictionary<string, PluginOccupancy> _occupancy = new(StringComparer.Ordinal);

    public PluginOccupancy GetOccupancy(string pluginId) =>
        _occupancy.TryGetValue(pluginId, out var occupancy) ? occupancy : PluginOccupancy.Empty;

    private void RecomputeOccupancyLocked()
    {
        var map = new Dictionary<string, PluginOccupancy>(StringComparer.Ordinal);
        var all = _documents.Concat(_sealed.Values.SelectMany(pages => pages)).ToArray();
        foreach (var group in all.GroupBy(page => page.Key.PluginId.Value, StringComparer.Ordinal))
        {
            var pages = group.ToArray();
            var saving = pages.Count(page => page.EditState == PageEditState.Saving);
            var dirty = pages.Count(page => page.HasUnsavedChanges && page.EditState != PageEditState.Saving);
            map[group.Key] = new PluginOccupancy(
                pages.Length,
                dirty,
                saving,
                SubscriptionsActive: pages.Length > 0,
                UnloadPending: false);
        }

        _occupancy = map;
    }

    private void AttachPageState(IHostPage page) => page.StateChanged += OnPageStateChanged;

    private void DetachPageState(IHostPage page) => page.StateChanged -= OnPageStateChanged;

    private void OnPageStateChanged(object? sender, EventArgs e)
    {
        lock (_sync)
            RecomputeOccupancyLocked();
    }

    public HostTabManager()
    {
        _readOnlyDocuments = new ReadOnlyObservableCollection<IHostPage>(_documents);
    }

    public ReadOnlyObservableCollection<IHostPage> Documents => _readOnlyDocuments;

    public IHostPage? Active
    {
        get
        {
            lock (_sync)
                return _active;
        }
    }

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
        lock (_sync)
        {
            if (IsExitInProgress || _closing.Count > 0)
                return false;

            IsExitInProgress = true;
            return true;
        }
    }

    public void EndExit()
    {
        lock (_sync)
            IsExitInProgress = false;
    }

    public Func<IHostPage, Task<CloseDecision>>? ClosePrompt { get; set; }

    public event EventHandler? ActiveChanged;

    public event EventHandler<HostPageEventArgs>? PageOpened;

    public event EventHandler<HostPageEventArgs>? PageReleasing;

    public event EventHandler<HostPageEventArgs>? PageClosed;

    /// <summary>Cleanup/view/release failures; the host structure is already made consistent.</summary>
    public event EventHandler<HostPageFailureEventArgs>? PageFailure;

    /// <summary>
    /// Synchronous registration used by the S4 route commit boundary. It only takes the short
    /// structural lock and raises <see cref="PageOpened"/>; it never waits on the async flow
    /// semaphore, so a close awaiting a plugin save can never block the UI commit boundary.
    /// </summary>
    public HostPageOpenResult RegisterOpen(IHostPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        lock (_sync)
        {
            if (IsExitInProgress || page.IsInteractionBlocked)
                return HostPageOpenResult.Busy;

            if (_documents.Any(existing => existing.Key == page.Key))
                return HostPageOpenResult.Activated;

            if (_closing.Contains(page.Key))
                return HostPageOpenResult.Busy;

            _documents.Add(page);
            AttachPageState(page);
            RecomputeOccupancyLocked();
            PageOpened?.Invoke(this, new HostPageEventArgs(page));
            return HostPageOpenResult.Opened;
        }
    }

    /// <summary>
    /// Optional host-composed activation path for auto-selected fallback pages (after close/rollback).
    /// S4 sets this to <c>HostNavigationService.ActivateAsync</c> so a fallback plugin page is
    /// re-authorized exactly like a user selection; S3-only managers leave it null and keep the
    /// accepted direct activation.
    /// </summary>
    public Func<IHostPage, Task<bool>>? FallbackActivator { get; set; }

    /// <summary>
    /// Activates a fallback page outside the tab gate. When the host has composed an S4 activator the
    /// plugin page goes through the route gate; platform pages are handled by the same delegate
    /// (which keeps the S0 direct path).
    /// </summary>
    private async ValueTask ActivateFallbackOutsideGateAsync(IHostPage page)
    {
        if (FallbackActivator is not null)
        {
            try
            {
                await FallbackActivator(page).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                RaiseFailure(page, "activate-fallback", ex);
            }

            return;
        }

        await ActivateAfterRemovalAsync(page).ConfigureAwait(true);
    }

    /// <summary>Hides the active page (denial path) without releasing it; drafts and tabs stay.</summary>
    public async Task DeactivateAsync(IHostPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(true);
        try
        {
            if (!ReferenceEquals(_active, page))
                return;

            try
            {
                await page.OnDeactivatedAsync(CancellationToken.None).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                RaiseFailure(page, "deactivate-denied", ex);
            }

            _active = null;
            RaiseActiveChanged();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Activates a page registered by the commit boundary (outside the boundary).</summary>
    public async Task<bool> ActivateAfterOpenAsync(IHostPage page, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(page);
        lock (_sync)
        {
            if (IsExitInProgress || !_documents.Contains(page) || _closing.Contains(page.Key) || page.IsInteractionBlocked)
                return false;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            lock (_sync)
            {
                if (IsExitInProgress || !_documents.Contains(page) || _closing.Contains(page.Key) || page.IsInteractionBlocked)
                    return false;
            }

            await SetActiveCoreAsync(page, ct).ConfigureAwait(true);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public IHostPage? Find(PageKey key)
    {
        lock (_sync)
            return _documents.FirstOrDefault(page => page.Key == key);
    }

    /// <summary>Pages retained but invisible to the current identity (sealed drafts).</summary>
    public IReadOnlyList<IHostPage> SealedPages(string? ownerDigest = null)
    {
        lock (_sync)
        {
            if (ownerDigest is not null)
                return _sealed.TryGetValue(ownerDigest, out var pages) ? pages.ToArray() : Array.Empty<IHostPage>();
            return _sealed.Values.SelectMany(pages => pages).ToArray();
        }
    }

    /// <summary>
    /// Moves every page owned by <paramref name="ownerDigest"/> out of the visible tab set while
    /// keeping the page object, draft and mounted view alive. The new identity's menu/tab queries
    /// cannot see them; the same identity can restore them after re-authorization.
    /// </summary>
    public async Task<IReadOnlyList<IHostPage>> SealPagesAsync(string ownerDigest, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerDigest);
        await _gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            var sealedNow = new List<IHostPage>();
            var pages = _documents.Where(page =>
                string.Equals(page.OwnerSubjectDigest, ownerDigest, StringComparison.Ordinal)).ToArray();
            foreach (var page in pages)
            {
                var wasActive = ReferenceEquals(page, _active);
                if (wasActive)
                {
                    try
                    {
                        await page.OnDeactivatedAsync(ct).ConfigureAwait(true);
                    }
                    catch (Exception ex)
                    {
                        RaiseFailure(page, "seal-deactivate", ex);
                    }
                }

                _documents.Remove(page);
                if (!_sealed.TryGetValue(ownerDigest, out var list))
                {
                    list = [];
                    _sealed[ownerDigest] = list;
                }

                list.Add(page);
                RecomputeOccupancyLocked();
                sealedNow.Add(page);
            }

            if (sealedNow.Count > 0)
            {
                _active = null;
                await ActivateAfterRemovalAsync(FindNextForActivation(0)).ConfigureAwait(true);
                RaiseActiveChanged();
            }

            return sealedNow;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Restores the sealed pages of the identity that just re-authenticated.</summary>
    public async Task<IReadOnlyList<IHostPage>> RestoreSealedPagesAsync(
        string ownerDigest,
        Func<IHostPage, bool>? predicate = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerDigest);
        await _gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            if (!_sealed.TryGetValue(ownerDigest, out var pages))
                return Array.Empty<IHostPage>();

            var restored = new List<IHostPage>();
            foreach (var page in pages.ToArray())
            {
                if (predicate is not null && !predicate(page))
                    continue;

                if (page is PluginHostPageAdapter adapter)
                    adapter.Unseal();
                else if (page is ISealableHostPage sealable)
                    sealable.Unseal();

                pages.Remove(page);
                if (!_documents.Contains(page))
                    _documents.Add(page);
                restored.Add(page);
            }

            RecomputeOccupancyLocked();

            if (pages.Count == 0)
                _sealed.Remove(ownerDigest);

            if (_active is null && _documents.Count > 0)
                await ActivateAfterRemovalAsync(FindNextForActivation(0)).ConfigureAwait(true);

            RaiseActiveChanged();
            return restored;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Releases sealed drafts for an explicit abandon/sign-out and returns them.</summary>
    public async Task<IReadOnlyList<IHostPage>> ReleaseSealedAsync(string ownerDigest, CancellationToken ct = default)
    {
        List<IHostPage> pages;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(true);
        try
        {
            pages = _sealed.Remove(ownerDigest, out var list) ? list : [];
            foreach (var page in pages)
                DetachPageState(page);
            RecomputeOccupancyLocked();
        }
        finally
        {
            _gate.Release();
        }

        foreach (var page in pages)
        {
            RaiseReleasing(page);
            try
            {
                await page.ReleaseAsync(ct).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                RaiseFailure(page, "release-sealed", ex);
            }

            RaiseClosed(page);
        }

        return pages;
    }

    public async Task<HostPageOpenResult> OpenAsync(IHostPage page, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(page);

        await _gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            if (IsExitInProgress)
                return HostPageOpenResult.Busy;

            if (page.IsInteractionBlocked)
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

            var previousActive = _active;
            _documents.Add(page);
            AttachPageState(page);
            RecomputeOccupancyLocked();
            try
            {
                PageOpened?.Invoke(this, new HostPageEventArgs(page));
                await SetActiveCoreAsync(page, ct).ConfigureAwait(true);
                return HostPageOpenResult.Opened;
            }
            catch (Exception ex)
            {
                RaiseFailure(page, "open", ex);
                await RollbackOpenCoreAsync(page, previousActive).ConfigureAwait(true);
                throw;
            }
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
            if (IsExitInProgress || !_documents.Contains(page) || _closing.Contains(page.Key) || page.IsInteractionBlocked)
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
    /// Explicit abandon path: releases a page (or a sealed draft) without asking CanClose, without a
    /// save prompt and even while interaction is blocked. The caller must already have recorded the
    /// user's explicit abandon decision and written the mandatory audit record.
    /// </summary>
    public async Task<bool> ReleaseForAbandonAsync(IHostPage page, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(page);
        var removedVisible = false;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(true);
        try
        {
            if (_documents.Remove(page))
            {
                removedVisible = true;
                if (ReferenceEquals(page, _active))
                {
                    try
                    {
                        await page.OnDeactivatedAsync(ct).ConfigureAwait(true);
                    }
                    catch (Exception ex)
                    {
                        RaiseFailure(page, "deactivate-abandon", ex);
                    }

                    _active = null;
                }
            }
            else
            {
                foreach (var list in _sealed.Values)
                {
                    if (list.Remove(page))
                    {
                        removedVisible = true;
                        break;
                    }
                }
            }

            if (removedVisible)
            {
                DetachPageState(page);
                RecomputeOccupancyLocked();
            }
        }
        finally
        {
            _gate.Release();
        }

        if (!removedVisible)
            return false;

        RaiseReleasing(page);
        try
        {
            await page.ReleaseAsync(ct).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            RaiseFailure(page, "release-abandon", ex);
        }

        RaiseClosed(page);
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(true);
        try
        {
            if (_active is null && _documents.Count > 0)
                await ActivateAfterRemovalAsync(FindNextForActivation(0)).ConfigureAwait(true);
        }
        finally
        {
            _gate.Release();
        }

        RaiseActiveChanged();
        return true;
    }

    /// <summary>
    /// Explicitly withdraws a page that failed during open, without consulting CanClose or the user's
    /// normal close prompt. Used by the open transaction and by callers that need to retry cleanup.
    /// </summary>
    public async Task<bool> RollbackOpenAsync(IHostPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(true);
        try
        {
            if (!_documents.Contains(page))
                return false;

            var index = _documents.IndexOf(page);
            var fallback = _active is not null && !ReferenceEquals(_active, page) && _documents.Contains(_active)
                ? _active
                : FindNextForActivationExcluding(page, index);
            await RollbackOpenCoreAsync(page, fallback).ConfigureAwait(true);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Closes a page. A page with unsaved changes asks <see cref="ClosePrompt"/> unless a
    /// deterministic decision is supplied. Cancellation and save failure leave the page open
    /// and keep its state. A page release failure is recorded but the host still removes the page.
    /// </summary>
    public async Task<bool> TryCloseAsync(
        IHostPage page,
        CloseDecision? decision = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(page);

        IHostPage? fallback = null;
        var closed = false;
        await _gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            if (IsExitInProgress || !page.CanClose || page.IsInteractionBlocked || !_documents.Contains(page) || !_closing.Add(page.Key))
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
                {
                    try
                    {
                        await page.OnDeactivatedAsync(ct).ConfigureAwait(true);
                    }
                    catch (Exception ex)
                    {
                        RaiseFailure(page, "deactivate", ex);
                    }
                }

                RaiseReleasing(page);
                _documents.Remove(page);
                DetachPageState(page);
                RecomputeOccupancyLocked();
                try
                {
                    await page.ReleaseAsync(ct).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    RaiseFailure(page, "release", ex);
                }

                RaiseClosed(page);

                if (wasActive)
                {
                    fallback = FindNextForActivation(originalIndex);
                    _active = null;
                    RaiseActiveChanged();
                }
                else if (_active is null && _documents.Count > 0)
                {
                    fallback = FindNextForActivation(0);
                }

                closed = true;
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
            if (closed && fallback is not null)
                await ActivateFallbackOutsideGateAsync(fallback).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Releases every remaining document for a confirmed exit. The caller must already have
    /// collected and applied all dirty-page decisions. Non-closable shell pages are released too.
    /// A single release/event failure is recorded and does not stop the remaining pages.
    /// </summary>
    public async Task<IReadOnlyList<IHostPage>> ReleaseAllAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            var pages = _documents.ToArray();
            if (_active is not null)
            {
                try
                {
                    await _active.OnDeactivatedAsync(ct).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    RaiseFailure(_active, "deactivate-exit", ex);
                }
            }

            foreach (var page in pages)
            {
                RaiseReleasing(page);
                _documents.Remove(page);
                DetachPageState(page);
                lock (_sync)
                    RecomputeOccupancyLocked();
                try
                {
                    await page.ReleaseAsync(ct).ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    RaiseFailure(page, "release-exit", ex);
                }

                RaiseClosed(page);
            }

            _active = null;
            RaiseActiveChanged();
            return pages;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask RollbackOpenCoreAsync(IHostPage page, IHostPage? fallbackActive)
    {
        var wasActive = ReferenceEquals(_active, page);
        var index = _documents.IndexOf(page);
        RaiseReleasing(page);
        _documents.Remove(page);
        DetachPageState(page);
        lock (_sync)
            RecomputeOccupancyLocked();
        try
        {
            await page.ReleaseAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            RaiseFailure(page, "release-rollback", ex);
        }

        RaiseClosed(page);

        if (wasActive)
        {
            var fallback = fallbackActive is not null && _documents.Contains(fallbackActive)
                ? fallbackActive
                : FindNextForActivation(Math.Min(index, Math.Max(0, _documents.Count - 1)));
            _active = null;
            await ActivateAfterRemovalAsync(fallback).ConfigureAwait(true);
        }
        else if (_active is null && _documents.Count > 0)
        {
            await ActivateAfterRemovalAsync(FindNextForActivation(0)).ConfigureAwait(true);
        }
    }

    private async ValueTask ActivateAfterRemovalAsync(IHostPage? page)
    {
        if (page is null || !_documents.Contains(page))
        {
            _active = null;
            RaiseActiveChanged();
            return;
        }

        try
        {
            await SetActiveCoreAsync(page, CancellationToken.None, deactivatePrevious: false).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            RaiseFailure(page, "activate-rollback", ex);
            _active = page;
            RaiseActiveChanged();
        }
    }

    private IHostPage? FindNextForActivationExcluding(IHostPage page, int index)
    {
        for (var candidateIndex = index; candidateIndex < _documents.Count; candidateIndex++)
        {
            var candidate = _documents[candidateIndex];
            if (!ReferenceEquals(candidate, page) && !_closing.Contains(candidate.Key))
                return candidate;
        }

        for (var candidateIndex = index - 1; candidateIndex >= 0; candidateIndex--)
        {
            var candidate = _documents[candidateIndex];
            if (!ReferenceEquals(candidate, page) && !_closing.Contains(candidate.Key))
                return candidate;
        }

        return null;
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

        RaiseActiveChanged();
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

    private void RaiseReleasing(IHostPage page)
    {
        try
        {
            PageReleasing?.Invoke(this, new HostPageEventArgs(page));
        }
        catch (Exception ex)
        {
            RaiseFailure(page, "page-releasing-event", ex);
        }
    }

    private void RaiseClosed(IHostPage page)
    {
        try
        {
            PageClosed?.Invoke(this, new HostPageEventArgs(page));
        }
        catch (Exception ex)
        {
            RaiseFailure(page, "page-closed-event", ex);
        }
    }

    private void RaiseActiveChanged()
    {
        try
        {
            ActiveChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            if (_active is not null)
                RaiseFailure(_active, "active-changed-event", ex);
        }
    }

    private void RaiseFailure(IHostPage page, string phase, Exception exception) =>
        PageFailure?.Invoke(this, new HostPageFailureEventArgs(page, phase, exception));
}
