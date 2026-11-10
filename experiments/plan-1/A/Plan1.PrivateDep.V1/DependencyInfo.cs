namespace Plan1.PrivateDep;

/// <summary>
/// Synthetic dependency marker. Both the V1 and V2 builds of this file define exactly
/// this type in exactly this namespace: same simple assembly name, different version and
/// different behaviour. Nothing in the host references either build.
/// </summary>
public static class DependencyInfo
{
    public const string Version = "1.0.0.0";

    public const string Tag = "PRIVATE_DEP_V1";

    public const string Behavior = "v1-stable: legacy formatting, 2 decimal places, no cache";

    public static string Describe() => Tag + " | " + Behavior;
}
