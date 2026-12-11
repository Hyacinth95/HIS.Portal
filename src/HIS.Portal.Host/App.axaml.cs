using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using HIS.Portal.Host.Infrastructure;

namespace HIS.Portal.Host;

public sealed class App : Application
{
    /// <summary>Set by Program before Avalonia starts; null means the process is only a secondary instance.</summary>
    public static Bootstrap.HostBootstrapper? Bootstrap { get; set; }

    /// <summary>Primary process's instance guard; used only to receive the activation signal.</summary>
    public static SingleInstanceGuard? InstanceGuard { get; set; }

    public static int ExitCode { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && Bootstrap is not null)
        {
            var window = Bootstrap.CreateShellWindow();
            desktop.MainWindow = window;
            if (string.Equals(Environment.GetEnvironmentVariable("HIS_PORTAL_RASTER_TITLE_CYCLE"), "1", StringComparison.Ordinal)
                || string.Equals(Environment.GetEnvironmentVariable("HIS_PORTAL_RASTER_PROBE"), "1", StringComparison.Ordinal))
            {
                Shell.RasterTitlePreviewRuntime.Attach(window, Bootstrap.Options.DiagnosticsDirectory);
            }
            desktop.ShutdownMode = Bootstrap.Options.IsSelfTest
                ? ShutdownMode.OnExplicitShutdown
                : ShutdownMode.OnMainWindowClose;

            if (InstanceGuard is { IsPrimary: true } guard)
            {
                guard.ActivationRequested += (_, _) =>
                    Dispatcher.UIThread.Post(() => window.ActivateFromSecondInstance());
                try
                {
                    guard.StartActivationListener();
                    Bootstrap.Diagnostics.Record("activation", "Second-instance activation listener started.");
                }
                catch (Exception ex)
                {
                    Bootstrap.Diagnostics.Record(
                        "activation",
                        $"Activation listener failed: {ex.GetBaseException().Message}");
                    ExitCode = 1;
                }
            }

            if (Bootstrap.Options.S5ScenarioPath is not null && Bootstrap.S5 is { } s5)
            {
                var runner = new SelfTest.HostS5ScenarioRunner(window, Bootstrap, s5, Bootstrap.Options.S5ScenarioPath);
                window.Opened += async (_, _) =>
                {
                    try
                    {
                        if (Bootstrap.Options.AutoStartPlugins)
                            await s5.RecoverAsync();

                        var passed = await runner.RunAsync();
                        if (!passed)
                            ExitCode = 3;
                    }
                    catch (Exception ex)
                    {
                        Bootstrap.Diagnostics.Record("s5", $"S5 scenario failed: {ex.GetBaseException().Message}");
                        ExitCode = 3;
                    }
                    finally
                    {
                        window.CloseForSelfTest();
                        desktop.Shutdown(ExitCode);
                    }
                };
            }
            else if (Bootstrap.S5 is { } s5Composition
                     && (Bootstrap.Options.AutoStartPlugins || Bootstrap.Options.NeutralSession))
            {
                window.Opened += async (_, _) =>
                {
                    try
                    {
                        if (Bootstrap.Options.AutoStartPlugins)
                            await s5Composition.RecoverAsync();
                        if (Bootstrap.Options.NeutralSession)
                            s5Composition.BeginNeutralSession();
                    }
                    catch (Exception ex)
                    {
                        Bootstrap.Diagnostics.Record("s5", "startup recovery failed: " + ex.GetBaseException().Message);
                    }
                };
            }

            if (Bootstrap.Options.SelfTestPath is not null)
            {
                var runner = new SelfTest.HostSelfTestRunner(window, Bootstrap, Bootstrap.Options.SelfTestPath);
                window.Opened += async (_, _) =>
                {
                    try
                    {
                        var passed = await runner.RunAsync();
                        if (!passed)
                            ExitCode = 3;
                    }
                    catch (Exception ex)
                    {
                        Bootstrap.Diagnostics.Record("self-test", $"Unhandled failure: {ex}");
                        ExitCode = 3;
                    }
                    finally
                    {
                        window.CloseForSelfTest();
                        desktop.Shutdown(ExitCode);
                    }
                };
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
