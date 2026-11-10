namespace HIS.Portal.State;

/// <summary>
/// S2 layer marker. The authoritative snapshot/journal/fence/lock/recovery primitives are
/// implemented in this assembly (P2-040..P2-044). The storage format is not frozen while
/// D-CONF-01 is unconfirmed and production approval remains RG-4.
/// </summary>
internal static class StateLayer
{
    internal const string Stage = "S2";
}
