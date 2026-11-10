using HIS.Portal.SDK.Routing;

namespace HIS.Portal.SDK.Plugins;

/// <summary>
/// Page contract owned by a plugin (implementation design section 4.4 / 6.6.3).
/// The host owns lifecycle and visibility; the plugin owns edit state, save and release.
/// The EditState / HasUnsavedChanges / EditStateChanged triple is the page's only way to tell
/// the host that a close or switch would lose a draft.
/// </summary>
public interface IPluginPage
{
    PageKey Key { get; }

    string Title { get; }

    bool CanClose { get; }

    PageEditState EditState { get; }

    bool HasUnsavedChanges { get; }

    event EventHandler? EditStateChanged;

    event EventHandler<PageCloseRequestedEventArgs>? CloseRequested;

    ValueTask OnActivatedAsync(CancellationToken cancellationToken);

    ValueTask OnDeactivatedAsync(CancellationToken cancellationToken);

    /// <summary>Returns <c>true</c> only when the draft is durably saved; failure keeps the draft.</summary>
    ValueTask<bool> SaveAsync(CancellationToken cancellationToken);

    ValueTask DiscardAsync(CancellationToken cancellationToken);

    ValueTask ReleaseAsync(CancellationToken cancellationToken);
}

/// <summary>A page asking the host to close it (for example after a successful save-and-close).</summary>
public sealed class PageCloseRequestedEventArgs : EventArgs
{
    /// <summary>Set by the host when the close must not happen.</summary>
    public bool Cancel { get; set; }
}
