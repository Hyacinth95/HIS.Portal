using System.Reflection;
using System.Runtime.Loader;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Plan1.A.Contracts;

namespace Plan1.Plugin.Beta;

/// <summary>
/// PLAN-1-A Beta plugin factory. Same contract, same simple private-dependency name, but
/// this bundle carries the 2.0.0.0 build with different behaviour.
/// </summary>
public sealed class BetaPluginPageFactory : IPluginPageFactory
{
    public const string Id = "beta";

    public string PluginId => Id;

    public string DisplayName => "Beta (private dependency 2.0.0.0)";

    public string ContractAbi => "plan1-ui-contract/1";

    public PrivateDependencyInfo GetPrivateDependency()
    {
        var assembly = typeof(Plan1.PrivateDep.DependencyInfo).Assembly;
        var name = assembly.GetName();
        var context = AssemblyLoadContext.GetLoadContext(assembly);
        return new PrivateDependencyInfo(
            name.Name ?? "<null>",
            name.Version?.ToString() ?? "<null>",
            assembly.FullName ?? "<null>",
            SafeLocation(assembly),
            context?.Name ?? "<null>",
            ReferenceEquals(context, AssemblyLoadContext.Default),
            Plan1.PrivateDep.DependencyInfo.Behavior,
            Plan1.PrivateDep.DependencyInfo.Tag);
    }

    public Control CreateView()
    {
        var dependency = GetPrivateDependency();
        var plugin = typeof(BetaPluginPageFactory).Assembly;

        var panel = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        panel.Children.Add(new TextBlock { Text = "PLAN-1 / Beta plugin view (code-only Avalonia control)" });
        panel.Children.Add(new TextBlock { Text = "pluginId = " + PluginId });
        panel.Children.Add(new TextBlock { Text = "privateDependency = " + dependency.FullName });
        panel.Children.Add(new TextBlock { Text = "privateDependencyBehavior = " + dependency.Behavior });
        panel.Children.Add(new TextBlock { Text = "privateDependencyAlc = " + dependency.LoadContextName });
        panel.Children.Add(new TextBlock { Text = "pluginAssembly = " + plugin.GetName().Name + " " + plugin.GetName().Version });
        panel.Children.Add(new TextBlock { Text = "pluginLocation = " + SafeLocation(plugin) });

        return new Border
        {
            BorderThickness = new Thickness(3),
            Padding = new Thickness(2),
            Child = panel,
        };
    }

    public IPluginPage CreatePage() => new BetaPluginPage();

    private static string SafeLocation(Assembly assembly)
    {
        try
        {
            return assembly.Location;
        }
        catch (Exception ex)
        {
            return "<unavailable:" + ex.GetType().Name + ">";
        }
    }
}

/// <summary>Beta page. Mirrors Alpha behaviour but reports the 2.0.0.0 private dependency.</summary>
public sealed class BetaPluginPage : IPluginPage
{
    public const string PageIdentifier = "beta:page-1";

    private readonly PageStateModel _state = new(PageIdentifier);
    private readonly PageLeaseRegistry _leases = new();
    private CancellationTokenSource? _backgroundCts;
    private Task? _backgroundTask;
    private IPageLease? _backgroundLease;
    private IPageLease? _nativeLease;
    private Control? _view;

    public BetaPluginPage() => StartBackgroundWork();

    public string PageId => PageIdentifier;

    public PageStateModel State => _state;

    public IPageLeaseRegistry Leases => _leases;

    public PageSaveGate SaveGate { get; } = new();

    public Control View => _view ??= BuildView();

    public event EventHandler<PageSignalEventArgs>? PageSignal;

    public string SerializeDraft() =>
        PageDraft.Compose(PageId, State.DraftRevision, "synthetic-beta-note", 4200);

    public void NotifyHost(string name, string detail) =>
        PageSignal?.Invoke(this, new PageSignalEventArgs(name, detail));

    public async Task<PageSaveOutcome> SaveAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();

        var draft = SerializeDraft();
        var hash = PageDraft.Hash(draft);

        if (!SaveGate.AllowNextSave())
        {
            SaveGate.ConsumeFailure();
            NotifyHost("save-failed", SaveGate.FailureCode);
            return new PageSaveOutcome(
                false,
                SaveGate.FailureCode,
                "simulated persistence failure; the in-memory draft is retained",
                hash);
        }

        NotifyHost("save-succeeded", "SAVED");
        return new PageSaveOutcome(true, "SAVED", "synthetic save committed", hash);
    }

    public async Task ReleaseAsync(CancellationToken cancellationToken)
    {
        PageSignal = null;

        try
        {
            _backgroundCts?.Cancel();
        }
        catch
        {
            // ignore
        }

        var task = _backgroundTask;
        if (task is not null)
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // expected cancellation path
            }
        }

        _backgroundLease?.Release();
        _backgroundLease = null;
        _nativeLease?.Release();
        _nativeLease = null;
        _backgroundTask = null;
        _backgroundCts?.Dispose();
        _backgroundCts = null;
    }

    private void StartBackgroundWork()
    {
        _backgroundCts = new CancellationTokenSource();
        var token = _backgroundCts.Token;
        _backgroundLease = _leases.Acquire(
            PageLeaseKind.BackgroundTask,
            "plugin:beta",
            "synthetic 40ms background refresh loop",
            () =>
            {
                try
                {
                    _backgroundCts?.Cancel();
                }
                catch
                {
                    // ignore
                }
            });

        _backgroundTask = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(40, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // expected on release
            }
            catch
            {
                // ignore
            }
        });

        _nativeLease = _leases.Acquire(
            PageLeaseKind.NativeResource,
            "plugin:beta",
            "synthetic native buffer slot (no real OS handle is allocated in this spike)");
    }

    private Control BuildView()
    {
        var dependency = new BetaPluginPageFactory().GetPrivateDependency();
        var panel = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        panel.Children.Add(new TextBlock { Text = "PLAN-1 / Beta page view (owned by BetaPluginPage)" });
        panel.Children.Add(new TextBlock { Text = "pageId = " + PageId });
        panel.Children.Add(new TextBlock { Text = "privateDependency = " + dependency.FullName });
        panel.Children.Add(new TextBlock { Text = "privateDependencyBehavior = " + dependency.Behavior });
        return new Border
        {
            BorderThickness = new Thickness(3),
            Padding = new Thickness(2),
            Child = panel,
        };
    }
}
