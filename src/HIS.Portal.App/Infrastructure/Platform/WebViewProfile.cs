namespace HIS.Portal.Infrastructure.Platform;

/// <summary>
/// Chooses the WebView2 user-data folder without writing browser state next to the EXE.
/// Normal startup uses the per-user application data folder. Self-test and explicit verification
/// runs can redirect the profile into the formal project verification tree.
/// </summary>
public static class WebViewProfile
{
    public static string DefaultUserDataFolder =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HIS.Portal",
            "WebView2");

    public static string ForSelfTest(string outputPath, string runId) =>
        Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(outputPath)) ?? AppContext.BaseDirectory,
            "webview2-profile",
            runId);

    public static string Resolve(string? explicitPath, string? selfTestOutput, string? runId)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return Path.GetFullPath(explicitPath);

        if (!string.IsNullOrWhiteSpace(selfTestOutput))
            return ForSelfTest(selfTestOutput, runId ?? $"run-{Guid.NewGuid():N}");

        return DefaultUserDataFolder;
    }
}
