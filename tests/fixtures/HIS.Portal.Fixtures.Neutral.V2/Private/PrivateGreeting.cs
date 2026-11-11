namespace Neutral.Private.Helper;

/// <summary>Identity marker of this private dependency copy; v1 must resolve to "v1".</summary>
public static class PrivateGreeting
{
    public const string VersionMarker = "v2";

    public static string Describe() => "Neutral fixture private helper " + VersionMarker;
}


/// <summary>Base type marker: the fixture plugin cannot load without this private assembly.</summary>
public abstract class NeutralPluginBase
{
    protected NeutralPluginBase()
    {
        PrivateGreeting.Describe();
    }
}

