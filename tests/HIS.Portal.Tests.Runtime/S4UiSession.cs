using Avalonia;
using Avalonia.Headless;
using HIS.Portal.Host;
using HIS.Portal.Host.Bootstrap;
using HIS.Portal.Host.Diagnostics;
using HIS.Portal.Host.Security;
using HIS.Portal.Host.Shell;
using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.Runtime.Security;
using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.Tests.Runtime;

/// <summary>
/// A real Avalonia shell with one S4 composition: the exclusive store authority lease, the neutral
/// test policy, the real session manager, route gate, lease service, instance registry and commit
/// boundary. The plugin instance is loaded by this same runtime and promoted to Ready from the
/// authoritative snapshot.
///
/// Round34 Unit C constraint: no desktop/HWND window may be created, so the shell runs on the
/// supported Avalonia headless windowing platform with headless drawing disabled and the real Skia
/// renderer registered. That is the documented off-screen equivalent of <c>UsePlatformDetect()</c>:
/// real App, real window, real dispatcher and the real Skia text pipeline, without a native window.
/// </summary>
public sealed class S4UiSession : IAsyncDisposable
{
    private readonly Thread _thread;
    private readonly HostBootstrapper _bootstrapper;
    private readonly HostSecurityComposition _composition;
    private readonly PluginRuntime _runtime;
    private bool _disposed;

    private S4UiSession(
        CommittedCase committed,
        HostBootstrapper bootstrapper,
        HostSecurityComposition composition,
        PluginRuntime runtime,
        Thread thread)
    {
        Committed = committed;
        _bootstrapper = bootstrapper;
        _composition = composition;
        _runtime = runtime;
        _thread = thread;
    }

    public CommittedCase Committed { get; }

    public HostBootstrapper Bootstrapper => _bootstrapper;

    public HostSecurityComposition Composition => _composition;

    public PluginRuntime Runtime => _runtime;

    public HostShellWindow Window { get; private set; } = null!;

    public static async Task<S4UiSession> StartAsync(string name)
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync(name, lab.V1Package);

        var root = Path.Combine(committed.Root, "s4-ui-host");
        var options = new HostOptions
        {
            StoreRoot = committed.StoreRoot,
            DiagnosticsDirectory = Path.Combine(root, "diagnostics"),
        };
        Directory.CreateDirectory(options.DiagnosticsDirectory);

        var bootstrapper = new HostBootstrapper(options, isPrimaryInstance: true, abandonedMutexRecovered: false, "s4-ui-" + Guid.NewGuid().ToString("N"));
        var composition = HostSecurityComposition.TryCreate(
            committed.StoreRoot,
            new NeutralSitePolicySource(S4Harness.CreatePolicy()),
            new InMemoryAuditSink(),
            new HIS.Portal.Runtime.Leases.EmptyOccupancyProbe(),
            bootstrapper.Diagnostics,
            out var error);
        if (composition is null)
            throw new InvalidOperationException("S4 composition failed: " + error);

        var runtime = new PluginRuntime(
            committed.CreateProvider(),
            new PluginRuntimeDiagnostics(),
            new PluginRuntimeOptions(),
            composition.Sessions)
        {
            AutoStopOnLastPageRelease = false,
        };

        composition.Sessions.Begin(S4Harness.NeutralPrincipal());
        runtime.AttachSecurity(composition.Security);
        runtime.AttachInstanceRegistry(composition.Registry);
        var started = await runtime.LoadAndStartAsync(S4Harness.Plugin);
        if (!started.Started)
            throw new InvalidOperationException($"neutral plugin did not start: {started.ReasonCode}: {started.Detail}");

        if (!runtime.TryGetInstanceBinding(S4Harness.Plugin, out var binding))
            throw new InvalidOperationException("the started instance has no binding");
        var read = await composition.Authority.ReadAsync(S4Harness.Plugin);
        if (!read.Proven)
            throw new InvalidOperationException("authoritative read failed: " + read.ReasonCode);
        var ready = composition.Registry.MarkReady(S4Harness.Plugin, binding, read.State!.Snapshot);
        if (!ready.Ready)
            throw new InvalidOperationException("registry was not ready: " + ready.ReasonCode + ": " + ready.Detail);

        bootstrapper.AttachPluginRuntime(runtime);
        bootstrapper.AttachSecurity(composition);

        var windowReady = new TaskCompletionSource<HostShellWindow>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                App.Bootstrap = bootstrapper;
                App.InstanceGuard = null;
                AppBuilder.Configure<App>()
                    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                    .UseSkia()
                    .LogToTrace()
                    .StartWithClassicDesktopLifetime([]);
            }
            catch (Exception ex)
            {
                windowReady.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "s4-ui-avalonia",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        var session = new S4UiSession(committed, bootstrapper, composition, runtime, thread);
        session.Window = await WaitForWindowAsync(windowReady).ConfigureAwait(false);
        return session;
    }

    public async Task<T> RunOnUiAsync<T>(Func<Task<T>> body)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                completion.TrySetResult(await body().ConfigureAwait(true));
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        });

        return await completion.Task.WaitAsync(TimeSpan.FromMinutes(3)).ConfigureAwait(false);
    }

    public Task RunOnUiAsync(Func<Task> body) =>
        RunOnUiAsync(async () =>
        {
            await body().ConfigureAwait(true);
            return true;
        });

    /// <summary>Renders the real window to a PNG under the lab evidence directory.</summary>
    public async Task<string?> CaptureAsync(string name)
    {
        var lab = await S3Lab.GetAsync();
        var path = Path.Combine(lab.EvidenceDirectory, name + ".png");
        return await RunOnUiAsync(async () =>
        {
            await Task.Delay(250).ConfigureAwait(true);
            var client = Window.ClientSize;
            if (client.Width < 2 || client.Height < 2)
                return null;

            var pixelSize = new Avalonia.PixelSize((int)Math.Ceiling(client.Width), (int)Math.Ceiling(client.Height));
            using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(pixelSize, new Vector(96, 96));
            bitmap.Render(Window);
            bitmap.Save(path);
            return path;
        }).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            await RunOnUiAsync(() =>
            {
                if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
                    desktop.Shutdown(0);
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }
        catch
        {
            // Shutdown is best effort.
        }

        _thread.Join(TimeSpan.FromSeconds(30));
        await _runtime.DisposeAsync().ConfigureAwait(false);
        await _composition.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task<HostShellWindow> WaitForWindowAsync(TaskCompletionSource<HostShellWindow> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            if (ready.Task.IsFaulted)
                throw new InvalidOperationException("Avalonia failed to start", ready.Task.Exception);

            if (Avalonia.Application.Current is not null)
            {
                try
                {
                    var window = await Task.Run(async () => await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var main = (Avalonia.Application.Current?.ApplicationLifetime
                            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
                        return main is HostShellWindow shell && shell.IsVisible ? shell : null;
                    })).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    if (window is not null)
                        return window;
                }
                catch
                {
                    // keep polling until the deadline
                }
            }

            await Task.Delay(100).ConfigureAwait(false);
        }

        throw new TimeoutException("The real Avalonia window did not become visible.");
    }
}
