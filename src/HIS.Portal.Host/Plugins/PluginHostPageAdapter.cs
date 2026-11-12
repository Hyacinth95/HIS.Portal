using HIS.Portal.Host.Navigation;
using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Host.Plugins;

/// <summary>
/// Adapts an SDK <see cref="IPluginPage"/> to the existing <see cref="Navigation.IHostPage"/>
/// contract without adding a second save/close policy, and adds the S4 session binding:
/// <list type="bullet">
/// <item>activation/save/close are blocked while the captured session binding is not current;</item>
/// <item>save results are attributed to the page, epoch and a monotonically increasing operation
/// number, so a late result can never clear a newer draft or leak into another identity;</item>
/// <item>an interrupted <c>Saving</c> becomes <c>SaveFailed</c> and requires an explicit retry;</item>
/// <item>sealing keeps the page, draft and mounted view alive but invisible to another identity.</item>
/// </list>
/// </summary>
public sealed class PluginHostPageAdapter : IHostPage, ISealableHostPage, IDisposable
{
    private readonly IPluginPage _page;
    private readonly string _version;
    private readonly PluginRuntimeDiagnostics? _diagnostics;
    private readonly PluginPageHold? _hold;
    private readonly RuntimeSessionManager? _sessions;
    private SessionBinding _binding;
    private readonly string? _subjectDigest;
    private readonly string? _identityFingerprint;
    private int _released;
    private int _subscribed;
    private int _sealed;
    private long _saveSequence;
    private int _saveInFlight;
    private PageEditState? _hostEditState;
    private Exception? _releaseError;

    public PluginHostPageAdapter(
        IPluginPage page,
        string version,
        PluginRuntimeDiagnostics? diagnostics = null,
        PluginPageHold? hold = null,
        RuntimeSessionManager? sessions = null)
    {
        _page = page ?? throw new ArgumentNullException(nameof(page));
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        _version = version;
        _diagnostics = diagnostics;
        _hold = hold;
        _sessions = sessions;
        _binding = hold?.SessionBinding ?? default;
        _subjectDigest = hold?.SubjectDigest;
        _identityFingerprint = hold?.OwnerIdentityFingerprint;

        _page.EditStateChanged += OnEditStateChanged;
        _page.CloseRequested += OnCloseRequested;
        _subscribed = 1;
        _diagnostics?.AdjustEventSubscriptions(Key.PluginId.Value, _version, hold?.AlcId, +2);
    }

    /// <summary>Explicit-binding constructor used by host tests and non-runtime compositions.</summary>
    public PluginHostPageAdapter(
        IPluginPage page,
        string version,
        SessionBinding binding,
        string subjectDigest,
        RuntimeSessionManager sessions,
        PluginRuntimeDiagnostics? diagnostics = null,
        string? identityFingerprint = null)
    {
        _page = page ?? throw new ArgumentNullException(nameof(page));
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentNullException.ThrowIfNull(sessions);
        _version = version;
        _diagnostics = diagnostics;
        _sessions = sessions;
        _binding = binding;
        _subjectDigest = subjectDigest;
        _identityFingerprint = identityFingerprint;

        _page.EditStateChanged += OnEditStateChanged;
        _page.CloseRequested += OnCloseRequested;
        _subscribed = 1;
        _diagnostics?.AdjustEventSubscriptions(Key.PluginId.Value, _version, 0, +2);
    }

    public PageKey Key => _page.Key;

    public string Title => _page.Title;

    public bool CanClose => _sessions is null || IsInteractionAllowed;

    /// <summary>Host-owned overlay: an interrupted save is SaveFailed until an explicit retry succeeds.</summary>
    public PageEditState EditState => _hostEditState ?? _page.EditState;

    public bool HasUnsavedChanges =>
        _hostEditState is PageEditState.Dirty or PageEditState.Saving or PageEditState.SaveFailed
        || _page.HasUnsavedChanges;

    public string? OwnerSubjectDigest => _subjectDigest ?? _hold?.SubjectDigest;

    public string? OwnerIdentityFingerprint => _identityFingerprint ?? _hold?.OwnerIdentityFingerprint;

    /// <summary>True only for the exact stable identity (subject/org/department/job titles).</summary>
    public bool MatchesIdentity(SessionPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var expected = OwnerIdentityFingerprint;
        return !string.IsNullOrEmpty(expected)
               && string.Equals(expected, principal.IdentityFingerprint, StringComparison.Ordinal);
    }

    public long SessionEpoch => _binding.Epoch;

    public bool IsSealed => Volatile.Read(ref _sealed) != 0;

    /// <summary>The authorization binding currently used for save/discard.</summary>
    public SessionBinding CurrentBinding => _binding;

    /// <summary>True only while the captured session binding is current and the page is not sealed.</summary>
    public bool IsInteractionAllowed =>
        !IsSealed && (_sessions is null || _sessions.IsBindingSessionCurrent(_binding));

    public bool IsInteractionBlocked => !IsInteractionAllowed;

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

    public ValueTask OnActivatedAsync(CancellationToken ct)
    {
        if (!IsInteractionAllowed)
            return ValueTask.CompletedTask;
        return _page.OnActivatedAsync(ct);
    }

    public ValueTask OnDeactivatedAsync(CancellationToken ct) => _page.OnDeactivatedAsync(ct);

    public async ValueTask<bool> SaveAsync(CancellationToken ct)
    {
        if (!IsInteractionAllowed)
            return false;

        var operation = Interlocked.Increment(ref _saveSequence);
        var startBinding = _binding;
        Interlocked.Exchange(ref _saveInFlight, 1);
        try
        {
            var saved = await _page.SaveAsync(ct).ConfigureAwait(true);

            // A late result is useful only for the newest operation of the same session binding. The
            // binding is captured at save start: a re-authentication that rebinds the page must not
            // let the old in-flight result complete.
            if (operation != Volatile.Read(ref _saveSequence))
                return false;

            if (_sessions is not null && !_sessions.IsBindingCurrent(startBinding))
            {
                SetHostEditState(PageEditState.SaveFailed);
                return false;
            }

            if (!saved)
            {
                SetHostEditState(PageEditState.SaveFailed);
                return false;
            }

            SetHostEditState(null);
            return true;
        }
        catch (OperationCanceledException)
        {
            // Cancellation/timeout is not completion: the draft must not be cleared.
            if (operation == Volatile.Read(ref _saveSequence))
                SetHostEditState(PageEditState.SaveFailed);
            return false;
        }
        catch (Exception ex)
        {
            _diagnostics?.Record(Key.PluginId.Value, _version, "page-save-failed", ex.GetBaseException().Message);
            if (operation == Volatile.Read(ref _saveSequence))
                SetHostEditState(PageEditState.SaveFailed);
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _saveInFlight, 0);
        }
    }

    public ValueTask DiscardAsync(CancellationToken ct)
    {
        if (!IsInteractionAllowed)
            return ValueTask.CompletedTask;

        SetHostEditState(null);
        return _page.DiscardAsync(ct);
    }

    /// <summary>
    /// Host-side reaction to an expired/locked session. An in-flight save is interrupted and becomes
    /// SaveFailed; the page, view and draft stay exactly where they are.
    /// </summary>
    public void OnSessionInvalidated()
    {
        if (Volatile.Read(ref _saveInFlight) != 0 || _hostEditState == PageEditState.Saving)
            SetHostEditState(PageEditState.SaveFailed);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Called after a same-identity re-authentication; a retry is now allowed.</summary>
    public void OnSessionReauthenticated()
    {
        if (Volatile.Read(ref _saveInFlight) != 0)
            SetHostEditState(PageEditState.SaveFailed);

        // Same-identity re-authentication produces a new session id/epoch. Verify the full stable
        // identity before rebinding; a different identity must never inherit or unseal this page.
        var currentPrincipal = _sessions?.Current.Principal;
        if (_sessions is not null
            && _sessions.IsInteractive
            && currentPrincipal is not null
            && MatchesIdentity(currentPrincipal))
        {
            _binding = _sessions.CaptureBinding();
            Unseal();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Seal()
    {
        Interlocked.Exchange(ref _sealed, 1);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Unseal()
    {
        Interlocked.Exchange(ref _sealed, 0);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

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

    private void SetHostEditState(PageEditState? state)
    {
        if (_hostEditState == state)
            return;

        _hostEditState = state;
        StateChanged?.Invoke(this, EventArgs.Empty);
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
        if (IsInteractionAllowed)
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
