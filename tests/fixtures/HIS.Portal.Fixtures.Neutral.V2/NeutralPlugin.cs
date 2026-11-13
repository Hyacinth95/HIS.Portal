using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;
using HIS.Portal.UI.Avalonia;
using Neutral.Private.Helper;

namespace HIS.Portal.Fixtures.Neutral.V2;

/// <summary>
/// A deliberately neutral plugin: no business type, no patient data, no database, no network. It
/// proves the S3 chain end to end - signed package, committed state, collectible load, lifecycle and
/// a real Avalonia control in a host tab. The display string says "中性插件测试" on purpose.
/// </summary>
public sealed class NeutralPlugin : NeutralPluginBase, IPlugin, IPluginTrial
{
    public const string PackageId = "sample.neutral";

    public const string DisplayLabel = "中性插件测试";

    private IPluginPageFactory? _pageFactory;
    private string? _journalDirectory;
    private string? _initializedPluginId;
    private int _stopCalls;
    private void Journal(string @event, string detail = "") => FixtureEnvironment.Journal(PackageId, @event, detail, _journalDirectory);

    public string? InitializedPluginId { get; private set; }

    public string? InitializedVersion { get; private set; }

    public int StopCalls => _stopCalls;

    public async ValueTask InitializeTrialAsync(ITrialPluginContext context, CancellationToken cancellationToken)
    {
        if (FixtureEnvironment.Enabled(FixtureEnvironment.FailTrialInitialize))
            throw new InvalidOperationException("fixture trial initialize failure (v2)");

        _initializedPluginId = context.PluginId.Value;
        Journal("trial-initialized", $"{context.PluginId.Value}/{context.Version}");
        await ValueTask.CompletedTask;
    }

    public ValueTask<PluginHealthResult> CheckHealthAsync(IPluginHealthContext context, CancellationToken cancellationToken)
    {
        Journal("trial-health", context.UtcNow.ToString("O"));
        return ValueTask.FromResult(
            FixtureEnvironment.Enabled(FixtureEnvironment.TrialUnhealthy)
                ? PluginHealthResult.Unhealthy("FIXTURE_TRIAL_UNHEALTHY", "fixture trial health failure (v2)")
                : PluginHealthResult.Ok);
    }

    public ValueTask ReleaseTrialAsync(CancellationToken cancellationToken)
    {
        Journal("trial-released");
        if (FixtureEnvironment.Enabled(FixtureEnvironment.FailTrialRelease))
            throw new InvalidOperationException("fixture trial release failure (v2)");
        return ValueTask.CompletedTask;
    }

    public async ValueTask InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        var syncInit = FixtureEnvironment.Milliseconds(FixtureEnvironment.BlockSyncInitializeMs);
        if (syncInit > 0 && Targets(context.PluginId.Value))
            Thread.Sleep(syncInit);

        if (FixtureEnvironment.Enabled(FixtureEnvironment.FailInitialize))
            throw new InvalidOperationException("fixture initialize failure (v2)");

        RegisterBlockingCancellation(cancellationToken);

        var touchEntry = Environment.GetEnvironmentVariable(FixtureEnvironment.TouchEntryDuringInitialize);
        if (!string.IsNullOrWhiteSpace(touchEntry) && File.Exists(touchEntry))
        {
            // Deterministic window: the on-disk file changes after the host verified the bytes.
            using var stream = new FileStream(touchEntry, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            stream.WriteByte(0x00);
            Journal("entry-touched-during-initialize", touchEntry);
        }

        _journalDirectory = Environment.GetEnvironmentVariable(FixtureEnvironment.StateDirectory);
        var delayInitialize = FixtureEnvironment.Milliseconds(FixtureEnvironment.DelayInitializeMs);
        if (delayInitialize > 0)
        {
            Journal("initialize-delayed", delayInitialize.ToString());
            await Task.Delay(delayInitialize, cancellationToken).ConfigureAwait(false);
        }

        InitializedPluginId = context.PluginId.Value;
        _initializedPluginId = context.PluginId.Value;
        InitializedVersion = context.Version;
        Journal("initialized", $"{context.PluginId.Value}/{context.Version}");
    }

    public async ValueTask StartAsync(CancellationToken cancellationToken)
    {
        var syncStart = FixtureEnvironment.Milliseconds(FixtureEnvironment.BlockSyncStartMs);
        if (syncStart > 0 && Targets(InitializedPluginId))
            Thread.Sleep(syncStart);

        var failVersion = Environment.GetEnvironmentVariable(FixtureEnvironment.FailStartVersion);
        if (FixtureEnvironment.Enabled(FixtureEnvironment.FailStart)
            || (!string.IsNullOrWhiteSpace(failVersion) && string.Equals(failVersion, InitializedVersion, StringComparison.Ordinal)))
            throw new InvalidOperationException("fixture start failure (v2)");

        RegisterBlockingCancellation(cancellationToken);

        var hangStart = FixtureEnvironment.Milliseconds(FixtureEnvironment.HangStartMs);
        var hangPlugin = Environment.GetEnvironmentVariable(FixtureEnvironment.HangPlugin);
        var shouldHang = hangStart > 0
                         && (string.IsNullOrWhiteSpace(hangPlugin)
                             || string.Equals(hangPlugin, InitializedPluginId, StringComparison.OrdinalIgnoreCase));
        if (shouldHang)
        {
            Journal("start-hanging", hangStart.ToString());
            await Task.Delay(hangStart, CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            Journal("started-after-hang", hangStart.ToString());
        }

        _pageFactory = new NeutralPageFactory();
        Journal("started", PrivateGreeting.Describe());
    }

    public IPluginPageFactory CreatePageFactory()
    {
        var syncFactory = FixtureEnvironment.Milliseconds(FixtureEnvironment.BlockSyncFactoryMs);
        if (syncFactory > 0 && Targets(_initializedPluginId))
            Thread.Sleep(syncFactory);

        if (FixtureEnvironment.Enabled(FixtureEnvironment.FactoryCancel))
            throw new OperationCanceledException("fixture factory cancelled (v1)");

        return _pageFactory ?? throw new InvalidOperationException("CreatePageFactory is only valid after StartAsync");
    }

    private static bool Targets(string? pluginId)
    {
        var target = Environment.GetEnvironmentVariable(FixtureEnvironment.SyncPlugin);
        return string.IsNullOrWhiteSpace(target)
               || string.Equals(target, pluginId, StringComparison.OrdinalIgnoreCase);
    }

    private void RegisterBlockingCancellation(CancellationToken cancellationToken)
    {
        var block = FixtureEnvironment.Milliseconds(FixtureEnvironment.CancelCallbackBlockMs);
        if (block <= 0)
            return;

        cancellationToken.Register(() =>
        {
            Journal("cancel-callback-hanging", block.ToString());
            Thread.Sleep(block);
        });
    }

    public async ValueTask<StopReadiness> CanStopAsync(CancellationToken cancellationToken)
    {
        if (FixtureEnvironment.Enabled(FixtureEnvironment.CanStopThrow))
            throw new InvalidOperationException("fixture CanStop failure (v1)");

        var hangCanStop = FixtureEnvironment.Milliseconds(FixtureEnvironment.CanStopHangMs);
        if (hangCanStop > 0)
        {
            Journal("can-stop-hanging", hangCanStop.ToString());
            await Task.Delay(hangCanStop, CancellationToken.None).ConfigureAwait(false);
        }

        var blockTarget = Environment.GetEnvironmentVariable(FixtureEnvironment.BlockStopPlugin);
        var shouldBlock = FixtureEnvironment.Enabled(FixtureEnvironment.BlockStop)
                          && (string.IsNullOrWhiteSpace(blockTarget)
                              || string.Equals(blockTarget, InitializedPluginId, StringComparison.OrdinalIgnoreCase));
        if (shouldBlock)
        {
            Journal("can-stop-blocked");
            return StopReadiness.Blocked("S3_FIXTURE_BUSY", "fixture refuses to stop");
        }

        return StopReadiness.Ready;
    }

    public async ValueTask StopAsync(CancellationToken cancellationToken)
    {
        var syncStop = FixtureEnvironment.Milliseconds(FixtureEnvironment.BlockSyncStopMs);
        if (syncStop > 0)
            Thread.Sleep(syncStop);

        if (FixtureEnvironment.Enabled(FixtureEnvironment.StopThrow))
            throw new InvalidOperationException("fixture stop failure (v1)");

        if (FixtureEnvironment.Enabled(FixtureEnvironment.StopCancel))
            throw new OperationCanceledException("fixture stop cancelled (v1)");

        RegisterBlockingCancellation(cancellationToken);

        var stopHang = FixtureEnvironment.Milliseconds(FixtureEnvironment.StopHangMs);
        if (stopHang > 0)
        {
            Journal("stop-hanging", stopHang.ToString());
            await Task.Delay(stopHang, CancellationToken.None).ConfigureAwait(false);
        }

        var stopDelay = FixtureEnvironment.Milliseconds(FixtureEnvironment.StopDelayMs);
        if (stopDelay > 0)
            await Task.Delay(stopDelay, CancellationToken.None).ConfigureAwait(false);

        _stopCalls++;
        Journal("stopped", PrivateGreeting.VersionMarker);
    }
}

/// <summary>Creates real, unmounted Avalonia content for the host tab.</summary>
public sealed class NeutralPageFactory : IAvaloniaPluginPageFactory
{
    public const string RouteId = "main";

    public const string InstanceKey = "default";

    public IPluginPage CreatePage(PluginPageRequest request)
    {
        if (FixtureEnvironment.Enabled(FixtureEnvironment.ThrowOnCreatePage))
            throw new InvalidOperationException("fixture page creation failure (v2)");

        var key = FixtureEnvironment.Enabled(FixtureEnvironment.WrongPageKey)
            ? PageKey.Create("sample.wrong", "main", "default")
            : request.Key;
        var page = new NeutralPage(key);
        FixtureEnvironment.Journal(NeutralPlugin.PackageId, "page-created", key.ToString());
        return page;
    }

    public Control CreateView(IPluginPage page)
    {
        if (FixtureEnvironment.Enabled(FixtureEnvironment.WindowView))
            return new Window { Title = "neutral fixture window (must be rejected)" };

        if (FixtureEnvironment.Enabled(FixtureEnvironment.MountedView))
        {
            var host = new Window { Title = "neutral fixture mounted-parent (must be rejected)" };
            var attached = new Border { Child = new TextBlock { Text = NeutralPlugin.DisplayLabel } };
            host.Content = attached;
            return attached;
        }

        var panel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Avalonia.Thickness(24),
        };
        panel.Children.Add(new TextBlock
        {
            Text = NeutralPlugin.DisplayLabel,
            FontSize = 22,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.Black,
        });
        panel.Children.Add(new TextBlock
        {
            Text = PrivateGreeting.Describe(),
            Margin = new Avalonia.Thickness(0, 8, 0, 0),
        });
        panel.Children.Add(new TextBox
        {
            Name = "NeutralDraftBox",
            Text = "中性插件草稿",
            Margin = new Avalonia.Thickness(0, 16, 0, 0),
        });
        FixtureEnvironment.Journal(NeutralPlugin.PackageId, "view-created", PrivateGreeting.VersionMarker);
        return panel;
    }
}

/// <summary>Host-visible page state: dirty/saving/save-failed/discard and an idempotent release.</summary>
public sealed class NeutralPage : IPluginPage
{
    private PageEditState _editState = PageEditState.Clean;
    private int _released;

    public NeutralPage(PageKey key)
    {
        Key = key;
        Title = NeutralPlugin.DisplayLabel;
        if (FixtureEnvironment.Enabled(FixtureEnvironment.StartDirty))
            _editState = PageEditState.Dirty;
    }

    public PageKey Key { get; }

    public string Title { get; }

    public bool CanClose => !FixtureEnvironment.Enabled(FixtureEnvironment.CanCloseFalse);

    public PageEditState EditState => _editState;

    public bool HasUnsavedChanges => _editState is PageEditState.Dirty or PageEditState.Saving or PageEditState.SaveFailed;

    public string Draft { get; private set; } = "中性插件草稿";

    public int SaveAttempts { get; private set; }

    public int ReleaseCalls => Volatile.Read(ref _released);

    public event EventHandler? EditStateChanged;

    public event EventHandler<PageCloseRequestedEventArgs>? CloseRequested;

    public void MarkDirty(string draft)
    {
        Draft = draft;
        SetEditState(PageEditState.Dirty);
        FixtureEnvironment.Journal(NeutralPlugin.PackageId, "page-dirty", draft);
    }

    public void RequestClose() => CloseRequested?.Invoke(this, new PageCloseRequestedEventArgs());

    public ValueTask OnActivatedAsync(CancellationToken cancellationToken)
    {
        FixtureEnvironment.Journal(NeutralPlugin.PackageId, "page-activated");
        if (FixtureEnvironment.Enabled(FixtureEnvironment.FailActivate))
            throw new InvalidOperationException("fixture activation failure (v1)");

        return ValueTask.CompletedTask;
    }

    public ValueTask OnDeactivatedAsync(CancellationToken cancellationToken)
    {
        FixtureEnvironment.Journal(NeutralPlugin.PackageId, "page-deactivated");
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> SaveAsync(CancellationToken cancellationToken)
    {
        SaveAttempts++;
        FixtureEnvironment.Journal(NeutralPlugin.PackageId, "page-save-attempt", $"attempt={SaveAttempts};draft={Draft}");
        if (FixtureEnvironment.Enabled(FixtureEnvironment.FailSave))
        {
            SetEditState(PageEditState.SaveFailed);
            FixtureEnvironment.Journal(NeutralPlugin.PackageId, "page-save-failed", Draft);
            return ValueTask.FromResult(false);
        }

        SetEditState(PageEditState.Clean);
        FixtureEnvironment.Journal(NeutralPlugin.PackageId, "page-saved", Draft);
        return ValueTask.FromResult(true);
    }

    public ValueTask DiscardAsync(CancellationToken cancellationToken)
    {
        Draft = string.Empty;
        SetEditState(PageEditState.Clean);
        FixtureEnvironment.Journal(NeutralPlugin.PackageId, "page-discarded");
        return ValueTask.CompletedTask;
    }

    public ValueTask ReleaseAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref _released) > 1)
        {
            FixtureEnvironment.Journal(NeutralPlugin.PackageId, "page-release-again");
            return ValueTask.CompletedTask;
        }

        FixtureEnvironment.Journal(NeutralPlugin.PackageId, "page-released", Draft);
        if (FixtureEnvironment.Enabled(FixtureEnvironment.FailRelease))
            throw new InvalidOperationException("fixture release failure (v1)");

        return ValueTask.CompletedTask;
    }

    private void SetEditState(PageEditState state)
    {
        if (_editState == state)
        {
            EditStateChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        _editState = state;
        EditStateChanged?.Invoke(this, EventArgs.Empty);
    }
}













