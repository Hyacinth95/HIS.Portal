using HIS.Portal.State;

namespace HIS.Portal.Runtime.Routing;

/// <summary>
/// One reusable S5 publication/authority decision. The token is the immutable P5 Ready record plus
/// its authoritative material; the verified state is the exact shared-authority read (including its
/// invalidation stamp) that the decision was based on.
/// </summary>
public sealed record PublicationCheckResult(
    bool Ok,
    string ReasonCode,
    string Detail,
    PublishedRouteRecord? Published = null,
    PluginStateSnapshot? Snapshot = null,
    VerifiedRouteState? Verified = null)
{
    public static PublicationCheckResult OkResult { get; } = new(true, string.Empty, string.Empty);

    public static PublicationCheckResult OkResultOf(PublishedRouteRecord published, VerifiedRouteState verified) =>
        new(true, string.Empty, string.Empty, published, verified.Snapshot, verified);

    public static PublicationCheckResult Reject(string reasonCode, string detail) =>
        new(false, reasonCode, detail);
}
