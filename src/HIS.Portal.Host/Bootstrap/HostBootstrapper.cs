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

    /// <summary>The S4 session/security/lease/route composition; null keeps every plugin route denied.</summary>
    public HIS.Portal.Host.Security.HostSecurityComposition? Security { get; private set; }

    /// <summary>The explicit S5 non-production update/recovery composition; null keeps updates disabled.</summary>
    public HIS.Portal.Host.Updates.HostS5Composition? S5 { get; private set; }

    public void AttachPluginRuntime(PluginRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (PluginRuntime is not null)
            throw new InvalidOperationException("A plugin runtime is already attached to this host.");

        PluginRuntime = runtime;
        WireSecurity();
        Diagnostics.Record("plugins", "Plugin runtime attached to the composition root (S3 non-production slice).");
    }

    /// <summary>
    /// Attaches the S4 composition. Without it the runtime denies capability/navigation calls and
    /// page admission; attaching it requires the explicit site policy/audit/ownership composition.
    /// </summary>
    public void AttachSecurity(HIS.Portal.Host.Security.HostSecurityComposition security)
    {
        ArgumentNullException.ThrowIfNull(security);
        if (Security is not null)
            throw new InvalidOperationException("An S4 security composition is already attached.");

        Security = security;
        WireSecurity();
        Diagnostics.Record("s4", "Session/security/lease/route composition attached (non-production).");
    }

    public void AttachS5(HIS.Portal.Host.Updates.HostS5Composition composition)
    {
        ArgumentNullException.ThrowIfNull(composition);
        if (S5 is not null)
            throw new InvalidOperationException("An S5 composition is already attached.");

        S5 = composition;
        AttachSecurity(composition.Security);
        AttachPluginRuntime(composition.Runtime);
        Diagnostics.Record("s5", "S5 update/recovery composition attached to the real host.");
    }

    private void WireSecurity()
    {
        if (Security is null || PluginRuntime is null)
            return;

        if (!ReferenceEquals(PluginRuntime.SessionManager, Security.Sessions))
        {
            throw new InvalidOperationException(
                "The plugin runtime must be constructed with the S4 composition's session manager; create the security composition before the runtime.");
        }

        PluginRuntime.AttachSecurity(Security.Security);
        PluginRuntime.AttachInstanceRegistry(Security.Registry);
        Security.AttachRuntime(PluginRuntime);
    }

    public HostShellWindow CreateShellWindow() => new(this);

    public void Shutdown()
    {
        Diagnostics.Record("host", "Host shutdown requested.");
    }
}
