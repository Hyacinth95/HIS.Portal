using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace Plan1.A.Host;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args) =>
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<Plan1HostApp>()
            .UsePlatformDetect()
            .LogToTrace();
}

internal sealed class Plan1HostApp : Application
{
    public override void Initialize()
    {
        // Avalonia controls (including TabControl) have no built-in template: without a control
        // theme the selected TabItem content is never realized into the visual tree. This is a
        // desktop-only spike host, so the Fluent theme is used.
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var options = HostOptions.Parse(Environment.GetCommandLineArgs());

            var tabs = new TabControl { Name = "Plan1Tabs" };
            var header = new TextBlock
            {
                Text = "PLAN-1-A isolation spike — real Avalonia desktop window (Win32 HWND). Technical spike, not production code.",
                Margin = new Thickness(8),
            };

            var panel = new DockPanel();
            DockPanel.SetDock(header, Dock.Top);
            panel.Children.Add(header);
            panel.Children.Add(tabs);

            var window = new Window
            {
                Title = "PLAN-1-A UI / ALC / lifecycle spike",
                Width = 1000,
                Height = 660,
                Content = panel,
            };

            desktop.MainWindow = window;
            window.Show();

            // Run the scripted scenario on the real UI thread after the window is shown.
            Dispatcher.UIThread.Post(
                async () => await RunHostAsync(desktop, window, tabs, options),
                DispatcherPriority.Background);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static async Task RunHostAsync(
        IClassicDesktopStyleApplicationLifetime desktop,
        Window window,
        TabControl tabs,
        HostOptions options)
    {
        var exitCode = 1;
        try
        {
            var context = new RunContext(window, tabs, options);
            exitCode = await context.ExecuteAsync();
        }
        catch (Exception exception)
        {
            Console.WriteLine("[A] FATAL " + exception);
            try
            {
                EvidenceWriter.WriteFatal(options, "fatal-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), exception);
            }
            catch
            {
                // nothing else we can do in the spike host
            }

            exitCode = 3;
        }

        Console.WriteLine("[A] host exiting with code " + exitCode);
        Console.Out.Flush();
        desktop.Shutdown(exitCode);
    }
}

internal sealed class HostOptions
{
    public string AlphaBundle { get; init; } = @"D:\HIS.Portal-Plan1-Lab\A\plugins\alpha";

    public string BetaBundle { get; init; } = @"D:\HIS.Portal-Plan1-Lab\A\plugins\beta";

    public string EvidencePath { get; init; } =
        @"D:\HIS.Portal-Plan1-Lab\A\artifacts\A-host-evidence.json";

    public string AlphaAssemblyFile => Path.Combine(AlphaBundle, "Plan1.Plugin.Alpha.dll");

    public string BetaAssemblyFile => Path.Combine(BetaBundle, "Plan1.Plugin.Beta.dll");

    public string DepV1File => Path.Combine(AlphaBundle, "Plan1.PrivateDep.dll");

    public string DepV2File => Path.Combine(BetaBundle, "Plan1.PrivateDep.dll");

    public static HostOptions Parse(string[] rawArguments)
    {
        var defaults = new HostOptions();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < rawArguments.Length - 1; i++)
        {
            if (rawArguments[i].StartsWith("--", StringComparison.Ordinal))
            {
                map[rawArguments[i][2..]] = rawArguments[i + 1];
            }
        }

        return new HostOptions
        {
            AlphaBundle = map.TryGetValue("alpha-bundle", out var alpha) ? alpha : defaults.AlphaBundle,
            BetaBundle = map.TryGetValue("beta-bundle", out var beta) ? beta : defaults.BetaBundle,
            EvidencePath = map.TryGetValue("out", out var output) ? output : defaults.EvidencePath,
        };
    }
}
