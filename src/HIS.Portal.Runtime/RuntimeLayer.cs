namespace HIS.Portal.Runtime;

/// <summary>
/// S0 layer marker. AssemblyLoadContext loading, lifecycle, trial instances, leases and route
/// gating are S3-S5. S0 loads no plugin assembly and creates no plugin instance.
/// </summary>
internal static class RuntimeLayer
{
    internal const string Stage = "S0";
}
