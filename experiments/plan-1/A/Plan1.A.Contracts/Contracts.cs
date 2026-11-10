using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;

namespace Plan1.A.Contracts;

// ---------------------------------------------------------------------------
// PLAN-1-A neutral contracts shared between the host and the test plugins.
//
// Scope rules for this file:
//   * No HIS business types, no patient data types, no production references.
//   * No security claims: an AssemblyLoadContext is an isolation boundary for
//     loading/unloading/type identity ONLY. It is not a security sandbox.
// ---------------------------------------------------------------------------

/// <summary>Factual identity of the private dependency a plugin resolved at runtime.</summary>
public sealed record PrivateDependencyInfo(
    string SimpleName,
    string Version,
    string FullName,
    string Location,
    string LoadContextName,
    bool LoadContextIsDefault,
    string Behavior,
    string Tag);

/// <summary>Neutral entry point a plugin bundle exposes to the host.</summary>
public interface IPluginPageFactory
{
    string PluginId { get; }

    string DisplayName { get; }

    /// <summary>Contract ABI label the plugin was compiled against.</summary>
    string ContractAbi { get; }

    /// <summary>Reports which copy of the plugin-private dependency this instance resolved.</summary>
    PrivateDependencyInfo GetPrivateDependency();

    /// <summary>Creates a code-only Avalonia control. No XAML, no resources, no HIS types.</summary>
    Control CreateView();

    /// <summary>Creates the page object that owns the host-visible page state and leases.</summary>
    IPluginPage CreatePage();
}

/// <summary>A single plugin page. All state mutation is driven by the host policy.</summary>
public interface IPluginPage
{
    string PageId { get; }

    PageStateModel State { get; }

    IPageLeaseRegistry Leases { get; }

    /// <summary>Test seam that lets the host simulate persistence outcomes deterministically.</summary>
    PageSaveGate SaveGate { get; }

    Control View { get; }

    string SerializeDraft();

    Task<PageSaveOutcome> SaveAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Plugin-side release: stops plugin-owned background work, releases plugin-owned
    /// leases and detaches plugin event handlers. Must be idempotent.
    /// </summary>
    Task ReleaseAsync(CancellationToken cancellationToken);

    event EventHandler<PageSignalEventArgs>? PageSignal;
}

public sealed class PageSignalEventArgs : EventArgs
{
    public PageSignalEventArgs(string name, string detail)
    {
        Name = name;
        Detail = detail;
    }

    public string Name { get; }

    public string Detail { get; }
}

public sealed record PageSaveOutcome(bool Success, string Code, string Detail, string DraftHash);

/// <summary>Deterministic persistence-outcome simulation used by the host tests only.</summary>
public sealed class PageSaveGate
{
    public int FailuresRemaining { get; set; }

    public bool AlwaysFail { get; set; }

    public string FailureCode { get; set; } = "SAVE_IO_FAILED_SIMULATED";

    public bool AllowNextSave() => !AlwaysFail && FailuresRemaining <= 0;

    public void ConsumeFailure()
    {
        if (FailuresRemaining > 0)
        {
            FailuresRemaining--;
        }
    }
}

// --- separated page state dimensions (lifecycle / visibility / edit state) ---

public enum PageLifecycleState
{
    Created,
    Active,
    Suspended,
    Closing,
    Closed,
}

public enum PageVisibility
{
    Hidden,
    Visible,
    Background,
}

public enum PageEditState
{
    Clean,
    Dirty,
    Saving,
    Saved,
    SaveFailed,
    SaveCancelled,
}

public enum PageCloseReason
{
    UserCancel,
    CloseTab,
    SwitchPage,
    HostShutdown,
    NavigateAway,
}

public enum PageLeaseKind
{
    BackgroundTask,
    CallbackSubscription,
    NativeResource,
}

public enum ActivationSource
{
    MenuCommand,
    ExternalActivation,
    SessionRestore,
}

public sealed record PageTransition(string AtUtc, string Field, string From, string To, string Reason);

public sealed record PageStateSnapshot(
    string PageKey,
    string Lifecycle,
    string Visibility,
    string EditState,
    bool IsDirty,
    int DraftRevision,
    int SaveAttempts,
    string? LastSaveFailure,
    int TransitionCount);

public sealed class PageStateChangedEventArgs : EventArgs
{
    public PageStateChangedEventArgs(string pageKey, string field, string from, string to, string reason)
    {
        PageKey = pageKey;
        Field = field;
        From = from;
        To = to;
        Reason = reason;
    }

    public string PageKey { get; }

    public string Field { get; }

    public string From { get; }

    public string To { get; }

    public string Reason { get; }
}

/// <summary>
/// Host-side (but shared-typed) state model. Lifecycle, visibility and edit state are
/// deliberately separate: a page can be hidden and still dirty, active and clean, etc.
/// Every mutation is recorded as an explicit transition so evidence never relies on
/// inferred behaviour.
/// </summary>
public sealed class PageStateModel
{
    private readonly List<PageTransition> _transitions = new();

    public PageStateModel(string pageKey)
    {
        PageKey = pageKey;
    }

    public string PageKey { get; }

    public PageLifecycleState Lifecycle { get; private set; } = PageLifecycleState.Created;

    public PageVisibility Visibility { get; private set; } = PageVisibility.Hidden;

    public PageEditState EditState { get; private set; } = PageEditState.Clean;

    public bool IsDirty { get; private set; }

    public int DraftRevision { get; private set; }

    public int SaveAttempts { get; private set; }

    public string? LastSaveFailure { get; private set; }

    public IReadOnlyList<PageTransition> Transitions => _transitions;

    public event EventHandler<PageStateChangedEventArgs>? StateChanged;

    public PageStateSnapshot Snapshot() => new(
        PageKey,
        Lifecycle.ToString(),
        Visibility.ToString(),
        EditState.ToString(),
        IsDirty,
        DraftRevision,
        SaveAttempts,
        LastSaveFailure,
        _transitions.Count);

    public void Activate(string reason) => SetLifecycle(PageLifecycleState.Active, reason);

    public void Suspend(string reason) => SetLifecycle(PageLifecycleState.Suspended, reason);

    public void Show(string reason) => SetVisibility(PageVisibility.Visible, reason);

    public void Hide(string reason) => SetVisibility(PageVisibility.Hidden, reason);

    public void SendToBackground(string reason) => SetVisibility(PageVisibility.Background, reason);

    public void MarkDirty(string reason)
    {
        if (!IsDirty)
        {
            IsDirty = true;
        }

        DraftRevision++;
        SetEditState(PageEditState.Dirty, reason);
    }

    public void BeginSave(string reason) => SetEditState(PageEditState.Saving, reason);

    public void MarkSaved(string reason)
    {
        IsDirty = false;
        LastSaveFailure = null;
        SetEditState(PageEditState.Saved, reason);
    }

    public void MarkSaveFailed(string reason, string detail)
    {
        // Dirty is intentionally preserved: a failed save must not discard the draft.
        IsDirty = true;
        SaveAttempts++;
        LastSaveFailure = detail;
        SetEditState(PageEditState.SaveFailed, reason);
    }

    public void MarkSaveCancelled(string reason)
    {
        IsDirty = true;
        SetEditState(PageEditState.SaveCancelled, reason);
    }

    public void Close(string reason)
    {
        SetVisibility(PageVisibility.Hidden, reason);
        SetLifecycle(PageLifecycleState.Closed, reason);
    }

    private void SetLifecycle(PageLifecycleState value, string reason)
    {
        if (Lifecycle == value)
        {
            return;
        }

        var from = Lifecycle.ToString();
        Lifecycle = value;
        Record(nameof(Lifecycle), from, value.ToString(), reason);
    }

    private void SetVisibility(PageVisibility value, string reason)
    {
        if (Visibility == value)
        {
            return;
        }

        var from = Visibility.ToString();
        Visibility = value;
        Record(nameof(Visibility), from, value.ToString(), reason);
    }

    private void SetEditState(PageEditState value, string reason)
    {
        if (EditState == value)
        {
            return;
        }

        var from = EditState.ToString();
        EditState = value;
        Record(nameof(EditState), from, value.ToString(), reason);
    }

    private void Record(string field, string from, string to, string reason)
    {
        _transitions.Add(new PageTransition(DateTimeOffset.UtcNow.ToString("O"), field, from, to, reason));
        StateChanged?.Invoke(this, new PageStateChangedEventArgs(PageKey, field, from, to, reason));
    }
}

// --- leases -----------------------------------------------------------------

public interface IPageLease : IDisposable
{
    string Id { get; }

    PageLeaseKind Kind { get; }

    string Owner { get; }

    string Description { get; }

    bool IsHeld { get; }

    DateTimeOffset AcquiredAt { get; }

    DateTimeOffset? ReleasedAt { get; }

    void Release();
}

public interface IPageLeaseRegistry
{
    /// <param name="onRelease">Optional owner cleanup, invoked exactly once on release.</param>
    IPageLease Acquire(PageLeaseKind kind, string owner, string description, Action? onRelease = null);

    IReadOnlyList<IPageLease> Held { get; }

    bool HasBlockingLeases { get; }

    string DescribeBlockers();

    event EventHandler? Changed;
}

public sealed class PageLease : IPageLease
{
    private readonly Action<PageLease> _onRegistryRelease;
    private Action? _onRelease;

    internal PageLease(
        string id,
        PageLeaseKind kind,
        string owner,
        string description,
        Action<PageLease> onRegistryRelease,
        Action? onRelease)
    {
        Id = id;
        Kind = kind;
        Owner = owner;
        Description = description;
        _onRegistryRelease = onRegistryRelease;
        _onRelease = onRelease;
        AcquiredAt = DateTimeOffset.UtcNow;
    }

    public string Id { get; }

    public PageLeaseKind Kind { get; }

    public string Owner { get; }

    public string Description { get; }

    public bool IsHeld { get; private set; } = true;

    public DateTimeOffset AcquiredAt { get; }

    public DateTimeOffset? ReleasedAt { get; private set; }

    public void Dispose() => Release();

    public void Release()
    {
        if (!IsHeld)
        {
            return;
        }

        IsHeld = false;
        ReleasedAt = DateTimeOffset.UtcNow;
        var callback = _onRelease;
        _onRelease = null;
        try
        {
            callback?.Invoke();
        }
        catch
        {
            // A cleanup callback must never break the release path of the spike host.
        }

        _onRegistryRelease(this);
    }
}

public sealed class PageLeaseRegistry : IPageLeaseRegistry
{
    private readonly object _gate = new();
    private readonly List<PageLease> _held = new();
    private int _sequence;

    public event EventHandler? Changed;

    public IPageLease Acquire(PageLeaseKind kind, string owner, string description, Action? onRelease = null)
    {
        var id = "lease-" + Interlocked.Increment(ref _sequence).ToString("D3");
        var lease = new PageLease(id, kind, owner, description, OnLeaseReleased, onRelease);
        lock (_gate)
        {
            _held.Add(lease);
        }

        RaiseChanged();
        return lease;
    }

    public IReadOnlyList<IPageLease> Held
    {
        get
        {
            lock (_gate)
            {
                return _held.Cast<IPageLease>().ToArray();
            }
        }
    }

    public bool HasBlockingLeases => Held.Count > 0;

    public string DescribeBlockers()
    {
        var held = Held;
        if (held.Count == 0)
        {
            return "none";
        }

        return string.Join(
            " | ",
            held.Select(l => $"{l.Kind}(id={l.Id},owner={l.Owner},desc={l.Description})"));
    }

    private void OnLeaseReleased(PageLease lease)
    {
        lock (_gate)
        {
            _held.Remove(lease);
        }

        RaiseChanged();
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
}

// --- host decisions (neutral shapes only) ------------------------------------

public sealed record PageDecision(
    bool Allowed,
    string Code,
    string Reason,
    string BlockerSummary,
    bool RequiresSave);

public sealed record PageCloseResult(
    bool Closed,
    bool UserCancelled,
    string Code,
    string Note,
    PageDecision Decision,
    string DraftHashBefore,
    string DraftHashAfter);

public sealed record ActivationDecision(
    bool Allowed,
    string PluginId,
    string Source,
    string Code,
    string Reason,
    string PageKey,
    string TabState,
    bool DirtyBlocking,
    string HeldLeases);

public sealed record PageSaveFlowResult(
    PageSaveOutcome Outcome,
    PageStateSnapshot Before,
    PageStateSnapshot After,
    string DraftHashBefore,
    string DraftHashAfter);

/// <summary>Neutral draft payload + stable hash, used to prove "no draft loss" objectively.</summary>
public static class PageDraft
{
    public static string Compose(string pageKey, int revision, string note, int amount) =>
        "{\"page\":\"" + pageKey + "\",\"revision\":" + revision +
        ",\"fields\":{\"note\":\"" + note + "\",\"amount\":" + amount + "},\"synthetic\":true}";

    public static string Hash(string draft)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(draft));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
