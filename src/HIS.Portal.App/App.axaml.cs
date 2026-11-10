using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using HIS.Portal.Shell;

namespace HIS.Portal;

public sealed class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var args = desktop.Args ?? [];
            var selfTestPath = ReadOption(args, "--self-test");
            var selfTestRunId = selfTestPath is null ? null : SelfTestRunId.Create();
            var webViewProfile = ReadOption(args, "--webview-profile");
            var mainWindow = new MainWindow(selfTestPath, webViewProfile, selfTestRunId);
            desktop.MainWindow = mainWindow;

            if (selfTestPath is not null)
            {
                // The self-test closes the real main window as part of the P0-01 regression and
                // still has to write its evidence afterwards. Do not let the last-window policy
                // terminate the process before the result and exit code are finalized.
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static string? ReadOption(IReadOnlyList<string> args, string name)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (!string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                continue;

            if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                return args[i + 1];

            return name == "--self-test"
                ? Path.Combine(AppContext.BaseDirectory, "self-test-result.json")
                : null;
        }

        return null;
    }
}

internal static class SelfTestRunId
{
    public static string Create() =>
        $"{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}-{Environment.ProcessId}-{Guid.NewGuid():N}";
}
