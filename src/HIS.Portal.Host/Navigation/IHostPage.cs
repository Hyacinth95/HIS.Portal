using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Host.Navigation;

public enum CloseDecision
{
    Save,
    Discard,
    Cancel,
}

public enum HostPageOpenResult
{
    Opened,
    Activated,
    Busy,
}

/// <summary>
/// Host-side page contract. It is deliberately UI-agnostic: a page owns its edit state and
/// lifecycle, while <see cref="HostPageHost"/> owns the mounted Avalonia view. This keeps the
/// open/dedupe/activate/close/exit policy testable with plain objects.
/// </summary>
public interface IHostPage
{
    PageKey Key { get; }

    string Title { get; }

    bool CanClose { get; }

    PageEditState EditState { get; }

    bool HasUnsavedChanges =>
        EditState is PageEditState.Dirty or PageEditState.Saving or PageEditState.SaveFailed;

    event EventHandler? StateChanged;

    ValueTask OnActivatedAsync(CancellationToken ct);

    ValueTask OnDeactivatedAsync(CancellationToken ct);

    ValueTask<bool> SaveAsync(CancellationToken ct);

    ValueTask DiscardAsync(CancellationToken ct);

    ValueTask ReleaseAsync(CancellationToken ct);
}

public sealed class HostPageEventArgs(IHostPage page) : EventArgs
{
    public IHostPage Page { get; } = page;
}
