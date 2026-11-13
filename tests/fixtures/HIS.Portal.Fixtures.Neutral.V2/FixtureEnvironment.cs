namespace HIS.Portal.Fixtures.Neutral.V2;

/// <summary>
/// Test-only switches and a file journal. The fixture never references the host or the test
/// assembly; it records observable facts into a directory chosen by the harness so assertions work
/// across the collectible load context.
/// </summary>
internal static class FixtureEnvironment
{
    public const string FailInitialize = "HIS_PORTAL_FIXTURE_FAIL_INIT";

    public const string FailStart = "HIS_PORTAL_FIXTURE_FAIL_START";

    public const string FailStartVersion = "HIS_PORTAL_FIXTURE_FAIL_START_VERSION";

    public const string ThrowOnCreatePage = "HIS_PORTAL_FIXTURE_THROW_PAGE";

    public const string WindowView = "HIS_PORTAL_FIXTURE_WINDOW_VIEW";

    public const string FailSave = "HIS_PORTAL_FIXTURE_FAIL_SAVE";

    public const string BlockStop = "HIS_PORTAL_FIXTURE_BLOCK_STOP";

    public const string TouchEntryDuringInitialize = "HIS_PORTAL_FIXTURE_TOUCH_ENTRY";

    public const string StartDirty = "HIS_PORTAL_FIXTURE_START_DIRTY";

    public const string MountedView = "HIS_PORTAL_FIXTURE_MOUNTED_VIEW";

    public const string DelayInitializeMs = "HIS_PORTAL_FIXTURE_DELAY_INIT_MS";

    public const string HangStartMs = "HIS_PORTAL_FIXTURE_HANG_START_MS";

    public const string HangPlugin = "HIS_PORTAL_FIXTURE_HANG_PLUGIN";

    public const string WrongPageKey = "HIS_PORTAL_FIXTURE_WRONG_PAGE_KEY";

    public const string StopDelayMs = "HIS_PORTAL_FIXTURE_STOP_DELAY_MS";

    public const string StateDirectory = "HIS_PORTAL_FIXTURE_STATE_DIR";

    public const string CanStopThrow = "HIS_PORTAL_FIXTURE_CAN_STOP_THROW";

    public const string CanStopHangMs = "HIS_PORTAL_FIXTURE_CAN_STOP_HANG_MS";

    public const string StopThrow = "HIS_PORTAL_FIXTURE_STOP_THROW";

    public const string StopHangMs = "HIS_PORTAL_FIXTURE_STOP_HANG_MS";

    public const string StopCancel = "HIS_PORTAL_FIXTURE_STOP_CANCEL";

    public const string FactoryCancel = "HIS_PORTAL_FIXTURE_FACTORY_CANCEL";

    public const string BlockSyncInitializeMs = "HIS_PORTAL_FIXTURE_SYNC_INIT_MS";

    public const string BlockSyncStartMs = "HIS_PORTAL_FIXTURE_SYNC_START_MS";

    public const string BlockSyncStopMs = "HIS_PORTAL_FIXTURE_SYNC_STOP_MS";

    public const string BlockSyncFactoryMs = "HIS_PORTAL_FIXTURE_SYNC_FACTORY_MS";

    public const string CancelCallbackBlockMs = "HIS_PORTAL_FIXTURE_CANCEL_CALLBACK_MS";

    public const string CanCloseFalse = "HIS_PORTAL_FIXTURE_CAN_CLOSE_FALSE";

    public const string FailActivate = "HIS_PORTAL_FIXTURE_FAIL_ACTIVATE";

    public const string FailRelease = "HIS_PORTAL_FIXTURE_FAIL_RELEASE";

    public const string SyncPlugin = "HIS_PORTAL_FIXTURE_SYNC_PLUGIN";

    public const string BlockStopPlugin = "HIS_PORTAL_FIXTURE_BLOCK_STOP_PLUGIN";

    public const string FailTrialInitialize = "HIS_PORTAL_FIXTURE_FAIL_TRIAL_INIT";

    public const string TrialUnhealthy = "HIS_PORTAL_FIXTURE_TRIAL_UNHEALTHY";

    public const string FailTrialRelease = "HIS_PORTAL_FIXTURE_FAIL_TRIAL_RELEASE";

    public static bool Enabled(string name) =>
        string.Equals(Environment.GetEnvironmentVariable(name), "1", StringComparison.Ordinal);

    public static int Milliseconds(string name) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var value) && value > 0 ? value : 0;

    public static void Journal(string pluginId, string @event, string detail = "", string? directoryOverride = null)
    {
        var directory = directoryOverride ?? Environment.GetEnvironmentVariable(StateDirectory);
        if (string.IsNullOrWhiteSpace(directory))
            return;

        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, pluginId + ".log");
            File.AppendAllText(path, $"{DateTimeOffset.UtcNow:O}\t{@event}\t{detail}{Environment.NewLine}");
        }
        catch
        {
            // The journal is diagnostic only; it must never change plugin behaviour.
        }
    }
}










