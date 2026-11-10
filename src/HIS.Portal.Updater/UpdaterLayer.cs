namespace HIS.Portal.Updater;

/// <summary>
/// S0 layer marker. Download/verify/stage/T10/T10a/T10b/T12 orchestration, quarantine and
/// offline policy are S5. S0 does not contact any feed and does not update anything.
/// </summary>
internal static class UpdaterLayer
{
    internal const string Stage = "S0";
}
