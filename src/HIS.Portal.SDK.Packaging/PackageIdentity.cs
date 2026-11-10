using HIS.Portal.SDK.Routing;

namespace HIS.Portal.SDK.Packaging;

/// <summary>
/// Identity shared by package verification (S1) and the authoritative state snapshot (S2).
/// The shape mirrors the design's package identity fields; trust/signature semantics are not
/// defined in S0 and this type is not a frozen ABI.
/// </summary>
public sealed record PackageIdentity(
    PluginId PluginId,
    string Version,
    string PackageHash)
{
    public bool IsComplete =>
        !PluginId.IsEmpty
        && !string.IsNullOrWhiteSpace(Version)
        && !string.IsNullOrWhiteSpace(PackageHash);
}
