namespace HIS.Portal.SDK.Errors;

/// <summary>
/// Stable plugin-facing error codes. They are deliberately few: packaging/trust codes live with
/// the packaging contracts, and route/session codes are added by their own slices.
/// </summary>
public static class PluginErrorCodes
{
    public const string TrialContractMissing = "TrialContractMissing";

    public const string EntryTypeMissing = "EntryTypeMissing";

    public const string EntryTypeInvalid = "EntryTypeInvalid";

    public const string ManifestInvalid = "ManifestInvalid";

    public const string HostIncompatible = "HostIncompatible";

    public const string CapabilityDenied = "CapabilityDenied";

    public const string RouteNotAvailable = "RouteNotAvailable";

    public const string SaveFailed = "SaveFailed";

    public const string StopBlocked = "StopBlocked";
}

/// <summary>A plugin-visible error: stable code, human message and optional non-sensitive detail.</summary>
public sealed record PluginError(string Code, string Message, string? Detail = null)
{
    public override string ToString() =>
        Detail is null ? $"{Code}: {Message}" : $"{Code}: {Message} ({Detail})";
}
