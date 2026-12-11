using Avalonia;
using Avalonia.Headless;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using HIS.Portal.Host;
using HIS.Portal.Host.Bootstrap;
using HIS.Portal.Host.Shell;
using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Lifecycle;

namespace HIS.Portal.Tests.Runtime;

/// <summary>
/// A real Avalonia session: the actual <see cref="App"/> and <see cref="HostShellWindow"/> are started
/// on an STA thread, and every test body runs on the real UI dispatcher.
///
/// Round34 Unit C constraint: this unit must not create desktop/HWND windows. The session therefore
/// initialises the supported Avalonia headless windowing platform with headless drawing disabled and
/// the real Skia renderer registered (<c>UseHeadless(...UseHeadlessDrawing = false).UseSkia()</c>),
/// which is the documented equivalent of <c>UsePlatformDetect()</c> for off-screen verification: the
/// same App, the same shell window, the same dispatcher and the same Skia text pipeline, without an
/// operating-system window handle. This is not a skip: every UI assertion still runs against the real
/// control tree.
/// </summary>
public sealed class S3UiSession : IAsyncDisposable
{
    private const int WindowReadyTimeoutSeconds = 90;
    private readonly Thread _thread;
    private readonly HostBootstrapper _bootstrapper;
    private readonly S3Lab _lab;
    private bool _disposed;

    private S3UiSession(S3Lab lab, HostBootstrapper bootstrapper, PluginRuntime runtime, Thread thread)
    {
        _lab = lab;
        _bootstrapper = bootstrapper;
        Runtime = runtime;
        _thread = thread;
    }

    public HostBootstrapper Bootstrapper => _bootstrapper;

    public PluginRuntime Runtime { get; }

    public HostShellWindow Window { get; private set; } = null!;

    public static async Task<S3UiSession> StartAsync(S3Lab lab, CommittedCase committed)
    {
        var root = Path.Combine(committed.Root, "ui-host");
        var options = new HostOptions
        {
            StoreRoot = Path.Combine(root, "store"),
            DiagnosticsDirectory = Path.Combine(root, "diagnostics"),
        };
        Directory.CreateDirectory(options.StoreRoot);
        Directory.CreateDirectory(options.DiagnosticsDirectory);

        var bootstrapper = new HostBootstrapper(options, isPrimaryInstance: true, abandonedMutexRecovered: false, "s3-ui-" + Guid.NewGuid().ToString("N"));
        var runtime = S3Lab.NewRuntime(committed.CreateProvider(), new PluginRuntimeDiagnostics(), autoStopOnLastPageRelease: false);
        bootstrapper.AttachPluginRuntime(runtime);

        var ready = new TaskCompletionSource<HostShellWindow>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Trace("avalonia-thread:begin");
                App.Bootstrap = bootstrapper;
                App.InstanceGuard = null;
                AppBuilder.Configure<App>()
                    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                    .UseSkia()
                    .LogToTrace()
                    .StartWithClassicDesktopLifetime([]);
                Trace("avalonia-thread:lifetime-exited");
            }
            catch (Exception ex)
            {
                Trace("avalonia-thread:exception:" + ex);
                ready.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "s3-ui-avalonia",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        var session = new S3UiSession(lab, bootstrapper, runtime, thread);
        Trace("session:waiting-for-window");
        session.Window = await WaitForWindowAsync(ready).ConfigureAwait(false);
        Trace("session:window-ready");
        return session;
    }

    public async Task<T> RunOnUiAsync<T>(Func<Task<T>> body)
    {
        Trace("run-on-ui:queued");
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                Trace("run-on-ui:begin");
                completion.TrySetResult(await body().ConfigureAwait(true));
                Trace("run-on-ui:done");
            }
            catch (Exception ex)
            {
                Trace("run-on-ui:exception:" + ex.GetType().Name + ":" + ex.Message);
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

    public async Task<string?> CaptureAsync(string name)
    {
        var path = Path.Combine(_lab.EvidenceDirectory, name + ".png");
        return await RunOnUiAsync(async () =>
        {
            await Task.Delay(250).ConfigureAwait(true);
            var client = Window.ClientSize;
            if (client.Width < 2 || client.Height < 2)
                return null;

            var pixelSize = new PixelSize((int)Math.Ceiling(client.Width), (int)Math.Ceiling(client.Height));
            using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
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
                if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                    desktop.Shutdown(0);
                return Task.CompletedTask;
            }).ConfigureAwait(false);
        }
        catch
        {
            // Shutdown is best effort; the tests already collected their evidence.
        }

        _thread.Join(TimeSpan.FromSeconds(30));
        await Runtime.DisposeAsync().ConfigureAwait(false);
    }

    internal static void Trace(string message)
    {
        try
        {
            var lab = Environment.GetEnvironmentVariable("HIS_PORTAL_S3_LAB");
            if (string.IsNullOrWhiteSpace(lab))
                return;
            var directory = Path.Combine(lab, "logs");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "ui-trace.log"), $"{DateTime.Now:O} {message}{Environment.NewLine}");
        }
        catch
        {
            // Tracing must never change test behaviour.
        }
    }

    private static async Task<HostShellWindow> WaitForWindowAsync(TaskCompletionSource<HostShellWindow> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(WindowReadyTimeoutSeconds);
        var iteration = 0;
        while (DateTime.UtcNow < deadline)
        {
            iteration++;
            if (ready.Task.IsFaulted)
            {
                Trace("wait:ready-faulted:" + ready.Task.Exception);
                throw new InvalidOperationException("Avalonia failed to start", ready.Task.Exception);
            }

            if (Application.Current is not null)
            {
                try
                {
                    // Before the dispatcher loop runs, InvokeAsync would wait forever; every poll is
                    // bounded so a failed startup is reported instead of hanging the test host. All
                    // Avalonia property reads stay inside the UI lambda (thread affinity).
                    var window = await Task.Run(async () => await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            var main = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
                            return main is HostShellWindow shell && shell.IsVisible ? shell : null;
                        }))
                        .WaitAsync(TimeSpan.FromSeconds(2))
                        .ConfigureAwait(false);
                    if (iteration % 10 == 0)
                        Trace($"wait:iteration={iteration};window={(window is null ? "null" : "visible")}");
                    if (window is not null)
                        return window;
                }
                catch (Exception ex)
                {
                    if (iteration % 10 == 0)
                        Trace($"wait:iteration={iteration};invoke-error={ex.GetType().Name}:{ex.Message}");
                }
            }
            else if (iteration % 10 == 0)
            {
                Trace($"wait:iteration={iteration};application=null");
            }

            await Task.Delay(100).ConfigureAwait(false);
        }

        Trace("wait:timeout");
        throw new TimeoutException(
            "The real Avalonia window did not become visible in the headless (Skia) UI session. The App, the dispatcher and the shell window are the production ones; only the windowing backend is headless, and this run must not open a desktop window.");
    }
}
