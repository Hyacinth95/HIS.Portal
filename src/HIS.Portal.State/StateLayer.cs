namespace HIS.Portal.State;

/// <summary>
/// S0 layer marker. Authoritative snapshot/journal/lock/recovery types and behaviour are S2
/// (P2-040..P2-044). No store write is implemented or implied by S0.
/// </summary>
internal static class StateLayer
{
    internal const string Stage = "S0";
}
