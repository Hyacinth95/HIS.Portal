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

    /// <summary>
    /// Opaque owner digest of an identity-bound page. Host/platform pages return null and are not
    /// sealed when another identity signs in.
    /// </summary>
    string? OwnerSubjectDigest => null;

    /// <summary>Full stable identity fingerprint of the owner (subject/org/department/job titles).</summary>
    string? OwnerIdentityFingerprint => null;

    /// <summary>True while session freeze/lock/sealing forbids activation, save and close.</summary>
    bool IsInteractionBlocked => false;

    /// <summary>Session epoch the page was created under (0 for platform pages).</summary>
    long SessionEpoch => 0;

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

/// <summary>A page that can be sealed/unsealed when the session identity changes.</summary>
public interface ISealableHostPage
{
    void Seal();

    void Unseal();
}
