using Avalonia;
using HIS.Portal.Host.Bootstrap;
using HIS.Portal.Host.Diagnostics;
using HIS.Portal.Host.Infrastructure;

namespace HIS.Portal.Host;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var defaultStoreRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HIS.Portal",
            "store");
        var defaultDiagnosticsDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HIS.Portal",
            "logs");

        if (!HostOptions.TryParse(
                args,
                defaultStoreRoot,
                defaultDiagnosticsDirectory,
                out var options,
                out var errors,
                out var showHelp))
        {
            foreach (var error in errors)
                Console.Error.WriteLine(error);
            Console.Error.WriteLine(HostOptions.HelpText);
            TryWriteEarlyFailure(options, errors);
            return 2;
        }

        if (showHelp)
        {
            Console.WriteLine(HostOptions.HelpText);
            return 0;
        }

        var mutexName = SingleInstanceGuard.CreateName(options.StoreRoot);
        SingleInstanceGuard instanceGuard;
        try
        {
            instanceGuard = SingleInstanceGuard.Acquire(mutexName);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Single-instance acquisition failed: {ex.GetBaseException().Message}");
            TryWriteEarlyFailure(options, [ex.GetBaseException().Message]);
            return 1;
        }

        using (instanceGuard)
        {
            if (!instanceGuard.IsPrimary)
                return RunSecondaryInstance(instanceGuard);

            return RunPrimaryInstance(args, options, instanceGuard);
        }
    }

    private static int RunSecondaryInstance(SingleInstanceGuard guard)
    {
        // The secondary instance deliberately writes no file at all: not the store, not
        // diagnostics, not a pid/endpoint file. Evidence is its exit code plus the primary
        // instance's activation counter.
        var signaled = guard.SignalPrimary(TimeSpan.FromSeconds(3));
        return signaled ? 0 : 4;
    }

    private static int RunPrimaryInstance(string[] args, HostOptions options, SingleInstanceGuard guard)
    {
        var bootstrapper = new HostBootstrapper(
            options,
            isPrimaryInstance: true,
            guard.IsAbandonedMutexRecovered,
            guard.Name);

        if (options.EnablePluginUpdates || options.IsS5Scenario)
        {
            var composition = Host.Updates.HostS5Composition.TryCreate(
                options,
                bootstrapper.Diagnostics,
                bootstrapper.Tabs,
                out var s5Error);
            if (composition is null)
            {
                bootstrapper.Diagnostics.Record("s5", $"S5 composition not created: {s5Error}. Plugin routes stay denied.");
                Console.Error.WriteLine("S5 composition failed: " + s5Error);
                if (options.IsS5Scenario)
                {
                    TryWriteEarlyFailure(options, [s5Error]);
                    return 3;
                }
            }
            else
            {
                bootstrapper.AttachS5(composition);
                if (options.ApplyPackagePath is not null && options.ApplyVersion is not null)
                    composition.QueueUpdate(options.ApplyPackagePath, options.ApplyVersion);
            }
        }

        App.Bootstrap = bootstrapper;
        App.InstanceGuard = guard;

        var lifetimeExitCode = 0;
        try
        {
            lifetimeExitCode = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            bootstrapper.Diagnostics.Record("host", $"Unhandled host failure: {ex}");
            Console.Error.WriteLine(ex);
            lifetimeExitCode = 1;
        }
        finally
        {
            bootstrapper.Shutdown();
            TryWriteJson(bootstrapper.Diagnostics, Path.Combine(options.DiagnosticsDirectory, "host.json"));
        }

        return App.ExitCode != 0 ? App.ExitCode : lifetimeExitCode;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetectCompat()
            .LogToTrace();

    private static void TryWriteJson(HostDiagnostics diagnostics, string path)
    {
        try
        {
            diagnostics.WriteJson(path);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Could not write diagnostics '{path}': {ex.GetBaseException().Message}");
        }
    }

    private static void TryWriteEarlyFailure(HostOptions options, IReadOnlyList<string> errors)
    {
        try
        {
            var directory = options.DiagnosticsDirectory;
            if (string.IsNullOrWhiteSpace(directory)
                || PathSafety.ContainsReparsePoint(directory)
                || IsInsideStore(directory, options.StoreRoot))
                return;

            Directory.CreateDirectory(directory);
            File.WriteAllLines(
                Path.Combine(directory, "startup-error.txt"),
                errors.Count == 0 ? ["Unknown command-line error."] : errors);
        }
        catch
        {
            // Startup diagnostics must never hide the command-line exit code.
        }
    }

    private static bool IsInsideStore(string candidate, string storeRoot)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(storeRoot)
                   && PathSafety.IsUnderRoot(candidate, storeRoot);
        }
        catch
        {
            return true;
        }
    }
}
