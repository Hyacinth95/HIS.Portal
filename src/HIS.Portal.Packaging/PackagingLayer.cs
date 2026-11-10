namespace HIS.Portal.Packaging;

/// <summary>
/// S0 layer marker. NuGet author-signature verification, chain/pin policy, revocation, time
/// evidence and safe extraction are S1 (P2-030..P2-033); no verification is implemented here.
/// </summary>
internal static class PackagingLayer
{
    internal const string Stage = "S0";
}
