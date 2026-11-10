namespace HIS.Portal.SDK.Plugins;

/// <summary>
/// Page editing state from the implementation design (section 6.6.3). S0 needs the state names
/// for the host page contract; save/discard behaviour is implemented by each page.
/// </summary>
public enum PageEditState
{
    Clean,
    Dirty,
    Saving,
    SaveFailed,
}
