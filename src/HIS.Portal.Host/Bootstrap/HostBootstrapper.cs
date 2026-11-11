using HIS.Portal.Host.Diagnostics;
using HIS.Portal.Host.Navigation;
using HIS.Portal.Host.Shell;
using HIS.Portal.Runtime.Lifecycle;

namespace HIS.Portal.Host.Bootstrap;

/// <summary>
/// The only S0 composition root. It composes the shell, tab manager, platform pages and
/// diagnostics. It deliberately does not start Runtime, Updater, Packaging or State: those
/// layers are compile-time skeletons until their slices. No store read/write and no plugin load
/// happens here.
/// </summary>
public sealed class HostBootstrapper
{
    public HostBootstrapper(
        HostOptions options,
        bool isPrimaryInstance,
        bool abandonedMutexRecovered,
        string mutexName)
    {
        Options = options;
        Diagnostics = new HostDiagnostics(options, isPrimaryInstance, abandonedMutexRecovered, mutexName);
        Tabs = new HostTabManager();
        ExitCoordinator = new HostExitCoordinator(Tabs);
        Pages = new PlatformPageFactory(Diagnostics);
        ViewModel = new HostShellViewModel();
        Diagnostics.Record("bootstrap", "HostBootstrapper composed shell/navigation/diagnostics only.");
    }

    public HostOptions Options { get; }

    public HostDiagnostics Diagnostics { get; }

    public HostTabManager Tabs { get; }

    public HostExitCoordinator ExitCoordinator { get; }

    public PlatformPageFactory Pages { get; }

    public HostShellViewModel ViewModel { get; }

    /// <summary>
    /// The plugin runtime is injected by the composition root only. The S3 slice wires it from the
    /// host verification adapter; the shipped Host still starts without any plugin load unless a
    /// runtime is attached explicitly. It is never created by the shell itself.
    /// </summary>
    public PluginRuntime? PluginRuntime { get; private set; }

    public void AttachPluginRuntime(PluginRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (PluginRuntime is not null)
            throw new InvalidOperationException("A plugin runtime is already attached to this host.");

        PluginRuntime = runtime;
        Diagnostics.Record("plugins", "Plugin runtime attached to the composition root (S3 non-production slice).");
    }

    public HostShellWindow CreateShellWindow() => new(this);

    public void Shutdown()
    {
        Diagnostics.Record("host", "Host shutdown requested.");
    }
}
