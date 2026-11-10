namespace Plan1.PrivateDep;

/// <summary>
/// Synthetic dependency marker. Same simple name / namespace / type name as V1, but this
/// build is AssemblyVersion 2.0.0.0 and reports different behaviour. The two builds must
/// never be unified into one load context.
/// </summary>
public static class DependencyInfo
{
    public const string Version = "2.0.0.0";

    public const string Tag = "PRIVATE_DEP_V2";

    public const string Behavior = "v2-experimental: new rounding, 4 decimal places, in-memory cache";

    public static string Describe() => Tag + " | " + Behavior;
}
