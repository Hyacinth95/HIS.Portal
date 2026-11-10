using System.Reflection;
using System.Runtime.Loader;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Plan1.A.Contracts;

namespace Plan1.Plugin.Alpha;

/// <summary>
/// PLAN-1-A Alpha plugin factory. Everything here is code-only (no XAML, no resources)
/// and completely neutral: synthetic identifiers, no HIS business types.
/// </summary>
public sealed class AlphaPluginPageFactory : IPluginPageFactory
{
    public const string Id = "alpha";

    public string PluginId => Id;

    public string DisplayName => "Alpha (private dependency 1.0.0.0)";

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
        var plugin = typeof(AlphaPluginPageFactory).Assembly;

        var panel = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        panel.Children.Add(new TextBlock { Text = "PLAN-1 / Alpha plugin view (code-only Avalonia control)" });
        panel.Children.Add(new TextBlock { Text = "pluginId = " + PluginId });
        panel.Children.Add(new TextBlock { Text = "privateDependency = " + dependency.FullName });
        panel.Children.Add(new TextBlock { Text = "privateDependencyBehavior = " + dependency.Behavior });
        panel.Children.Add(new TextBlock { Text = "privateDependencyAlc = " + dependency.LoadContextName });
        panel.Children.Add(new TextBlock { Text = "pluginAssembly = " + plugin.GetName().Name + " " + plugin.GetName().Version });
        panel.Children.Add(new TextBlock { Text = "pluginLocation = " + SafeLocation(plugin) });

        return new Border
        {
            BorderThickness = new Thickness(1),
            Padding = new Thickness(2),
            Child = panel,
        };
    }

    public IPluginPage CreatePage() => new AlphaPluginPage();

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

/// <summary>
/// Alpha page. The state model, lease registry and save gate are shared contract types; the
/// page itself, its background task closure and its view factory live in this plugin assembly.
/// The host drives every state transition; the plugin only reports I/O outcomes.
/// </summary>
public sealed class AlphaPluginPage : IPluginPage
{
    public const string PageIdentifier = "alpha:page-1";

    private readonly PageStateModel _state = new(PageIdentifier);
    private readonly PageLeaseRegistry _leases = new();
    private CancellationTokenSource? _backgroundCts;
    private Task? _backgroundTask;
    private IPageLease? _backgroundLease;
    private IPageLease? _nativeLease;
    private Control? _view;

    public AlphaPluginPage() => StartBackgroundWork();

    public string PageId => PageIdentifier;

    public PageStateModel State => _state;

    public IPageLeaseRegistry Leases => _leases;

    public PageSaveGate SaveGate { get; } = new();

    public Control View => _view ??= BuildView();

    public event EventHandler<PageSignalEventArgs>? PageSignal;

    public string SerializeDraft() =>
        PageDraft.Compose(PageId, State.DraftRevision, "synthetic-alpha-note", 42);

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
            // cancellation of already-disposed sources is not interesting for this spike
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
                // the synthetic loop is expected to end in cancellation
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
            "plugin:alpha",
            "synthetic 25ms background refresh loop",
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
                    await Task.Delay(25, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // expected on release
            }
            catch
            {
                // a synthetic worker never takes the host down
            }
        });

        _nativeLease = _leases.Acquire(
            PageLeaseKind.NativeResource,
            "plugin:alpha",
            "synthetic native buffer slot (no real OS handle is allocated in this spike)");
    }

    private Control BuildView()
    {
        var dependency = new AlphaPluginPageFactory().GetPrivateDependency();
        var panel = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        panel.Children.Add(new TextBlock { Text = "PLAN-1 / Alpha page view (owned by AlphaPluginPage)" });
        panel.Children.Add(new TextBlock { Text = "pageId = " + PageId });
        panel.Children.Add(new TextBlock { Text = "privateDependency = " + dependency.FullName });
        panel.Children.Add(new TextBlock { Text = "privateDependencyBehavior = " + dependency.Behavior });
        return new Border
        {
            BorderThickness = new Thickness(1),
            Padding = new Thickness(2),
            Child = panel,
        };
    }
}
