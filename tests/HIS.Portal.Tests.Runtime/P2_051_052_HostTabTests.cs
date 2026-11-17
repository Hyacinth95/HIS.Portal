using Avalonia.Controls;
using Avalonia.VisualTree;
using HIS.Portal.Host.Navigation;
using HIS.Portal.Host.Plugins;
using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.SDK.Routing;
using Xunit;

namespace HIS.Portal.Tests.Runtime;

/// <summary>One real UI session shared by the P2-051/052 tests (started once per test run).</summary>
public sealed class S3UiFixture : IAsyncLifetime
{
    public S3Lab Lab { get; private set; } = null!;

    public CommittedCase Committed { get; private set; } = null!;

    public S3UiSession Session { get; private set; } = null!;

    public PluginTabHost TabHost { get; private set; } = null!;

    public static PageKey Key { get; } = PageKey.Create(S3Lab.PluginId, "main", "default");

    public async Task InitializeAsync()
    {
        S3UiSession.Trace("fixture:get-lab");
        Lab = await S3Lab.GetAsync();
        S3UiSession.Trace("fixture:seed");
        Committed = await Lab.SeedAsync("ui-session", Lab.V1Package);
        S3UiSession.Trace("fixture:start-session");
        Session = await S3UiSession.StartAsync(Lab, Committed);
        S3UiSession.Trace("fixture:session-started");
        TabHost = new PluginTabHost(Session.Bootstrapper.Tabs, Session.Window, Session.Runtime);

        var loaded = await Session.RunOnUiAsync(async () => await Session.Runtime.LoadAndStartAsync(new PluginId(S3Lab.PluginId)));
        Assert.True(loaded.Started, $"{loaded.ReasonCode}: {loaded.Detail}");

        var windowFacts = await Session.RunOnUiAsync(() =>
            Task.FromResult((Session.Window.IsVisible, Session.Window.NativeHandle != IntPtr.Zero)));
        Assert.True(windowFacts.IsVisible);
        Assert.True(windowFacts.Item2);
    }

    public Task DisposeAsync() => Session.DisposeAsync().AsTask();

    /// <summary>Ensures the shared UI runtime has a started instance (a test may unload it).</summary>
    public async Task EnsureStartedAsync()
    {
        var loaded = await Session.RunOnUiAsync(async () =>
        {
            if (Session.Runtime.GetState(new PluginId(S3Lab.PluginId)) == PluginInstanceState.Started)
                return PluginLoadResult.Success(S3Lab.V1Version);
            return await Session.Runtime.LoadAndStartAsync(new PluginId(S3Lab.PluginId));
        });
        Assert.True(loaded.Started, $"{loaded.ReasonCode}: {loaded.Detail}");
    }

    public async Task ResetAsync()
    {
        await Session.RunOnUiAsync(async () =>
        {
            foreach (var page in Session.Bootstrapper.Tabs.Documents.ToArray())
                await Session.Bootstrapper.Tabs.TryCloseAsync(page, CloseDecision.Discard);

            if (Session.Bootstrapper.Tabs.IsExitInProgress)
                Session.Bootstrapper.Tabs.EndExit();
        });

        Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_THROW_PAGE", null);
        Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_WINDOW_VIEW", null);
        Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_MOUNTED_VIEW", null);
        Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_START_DIRTY", null);
        Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_SAVE", null);
    }

    public string NewJournal() => Lab.NewCase("journal");
}

[CollectionDefinition("s3-ui")]
public sealed class S3UiCollection : ICollectionFixture<S3UiFixture>;

public sealed record OpenObservation(
    PluginTabOpenResult First,
    PluginTabOpenResult Second,
    PluginTabOpenResult[] Concurrent,
    int TabCount,
    int ViewCount,
    string[] Texts,
    bool EmptyState,
    bool NativeWindow);

/// <summary>
/// P2-051/P2-052: real host tabs, real controls, PageKey de-duplication, failure cleanup and the
/// existing close/exit policy for drafts. The S0 platform pages and empty workspace keep working.
/// </summary>
[Collection("s3-ui")]
public sealed class P2_051_052_HostTabTests(S3UiFixture fixture)
{
    [Fact]
    public async Task P2_051_RealTabDeduplicatesConcurrentOpensAndMountsTheFixtureControl()
    {
        await fixture.ResetAsync();
        var observation = await fixture.Session.RunOnUiAsync(async () =>
        {
            var first = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
            var view = fixture.Session.Window.GetMountedView(S3UiFixture.Key);
            var texts = view is null
                ? Array.Empty<string>()
                : view.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text ?? string.Empty).ToArray();
            var second = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
            var concurrent = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => fixture.TabHost.OpenAsync(S3UiFixture.Key)));
            return new OpenObservation(
                first.Result,
                second.Result,
                concurrent.Select(item => item.Result).ToArray(),
                fixture.Session.Window.TabCount,
                fixture.Session.Window.PageHostViewCount,
                texts,
                fixture.Session.Window.EmptyStateVisible,
                fixture.Session.Window.NativeHandle != IntPtr.Zero);
        });

        Assert.Equal(PluginTabOpenResult.Opened, observation.First);
        Assert.Equal(PluginTabOpenResult.Activated, observation.Second);
        Assert.All(observation.Concurrent, result => Assert.Equal(PluginTabOpenResult.Activated, result));
        Assert.Equal(1, observation.TabCount);
        Assert.Equal(1, observation.ViewCount);
        Assert.False(observation.EmptyState);
        Assert.True(observation.NativeWindow);
        Assert.Contains("中性插件测试", observation.Texts);
        Assert.Contains(observation.Texts, text => text.Contains("private helper v1", StringComparison.Ordinal));

        var screenshot = await fixture.Session.CaptureAsync("p2-051-plugin-tab");
        Assert.True(screenshot is not null && File.Exists(screenshot), screenshot);

        var release = await fixture.Session.RunOnUiAsync(async () =>
        {
            var page = fixture.Session.Bootstrapper.Tabs.Find(S3UiFixture.Key)!;
            var closed = await fixture.TabHost.CloseAsync(page, CloseDecision.Discard);
            return (closed, fixture.Session.Window.TabCount, fixture.Session.Window.PageHostViewCount);
        });
        Assert.True(release.closed);
        Assert.Equal(0, release.TabCount);
        Assert.Equal(0, release.PageHostViewCount);
    }

    [Fact]
    public async Task P2_051_PageCreationFailureLeavesNoTabAndReleasesTheHold()
    {
        await fixture.ResetAsync();
        var journalDirectory = fixture.NewJournal();
        using var journal = fixture.Lab.UseJournal(journalDirectory);

        var failed = await fixture.Session.RunOnUiAsync(async () =>
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_THROW_PAGE", "1");
            var outcome = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
            return (outcome,
                tabs: fixture.Session.Window.TabCount,
                views: fixture.Session.Window.PageHostViewCount,
                empty: fixture.Session.Window.EmptyStateVisible);
        });
        Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_THROW_PAGE", null);

        Assert.Equal(PluginTabOpenResult.Failed, failed.outcome.Result);
        Assert.Equal("PageOpenFailed", failed.outcome.ReasonCode);
        Assert.False(string.IsNullOrWhiteSpace(failed.outcome.Detail));
        Assert.Equal(0, failed.tabs);
        Assert.Equal(0, failed.views);
        var failedStatus = fixture.Session.Window.ShellStatusText;
        Assert.Contains("打开页面失败", failedStatus, StringComparison.Ordinal);
        Assert.True(fixture.Session.Window.PageErrorVisible);
        Assert.Contains(failed.outcome.Detail, fixture.Session.Window.PageErrorTextForSelfTest, StringComparison.Ordinal);
        Assert.Contains("已保留当前页面", fixture.Session.Window.PageErrorTextForSelfTest, StringComparison.Ordinal);
        Assert.True(failed.empty, "the welcome state must stay mounted and visible.");
        var failedScreenshot = await fixture.Session.CaptureAsync("p2-051-page-open-failed");
        Assert.True(failedScreenshot is not null && File.Exists(failedScreenshot), failedScreenshot);

        // An ordinary shell refresh must not silently restore "就绪" while the failure is on screen.
        await fixture.Session.RunOnUiAsync(() =>
        {
            fixture.Session.Window.RefreshShellForSelfTest();
            return Task.CompletedTask;
        });
        Assert.True(fixture.Session.Window.PageErrorVisible);
        Assert.Contains("打开页面失败", fixture.Session.Window.ShellStatusText, StringComparison.Ordinal);

        var events = S3Lab.ReadJournal(journalDirectory);
        Assert.DoesNotContain(events, item => item.Event == "page-created");

        var recovered = await fixture.Session.RunOnUiAsync(async () =>
        {
            var outcome = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
            return (outcome, fixture.Session.Window.TabCount);
        });
        Assert.Equal(PluginTabOpenResult.Opened, recovered.outcome.Result);
        Assert.Equal(1, recovered.TabCount);
        Assert.False(fixture.Session.Window.PageErrorVisible);
        Assert.Equal("就绪", fixture.Session.Window.ShellStatusText);
        var retryScreenshot = await fixture.Session.CaptureAsync("p2-051-page-open-retried");
        Assert.True(retryScreenshot is not null && File.Exists(retryScreenshot), retryScreenshot);
        await fixture.Session.RunOnUiAsync(async () =>
        {
            var page = fixture.Session.Bootstrapper.Tabs.Find(S3UiFixture.Key)!;
            await fixture.TabHost.CloseAsync(page, CloseDecision.Discard);
            return true;
        });
    }

    [Fact]
    public async Task P2_051_BusyCancelledAndRolledBackOpensKeepThePreviousFailure()
    {
        await fixture.ResetAsync();
        await fixture.EnsureStartedAsync();

        // A real failed open creates the visible previous error that must survive non-success
        // outcomes below.
        var failed = await fixture.Session.RunOnUiAsync(async () =>
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_THROW_PAGE", "1");
            var outcome = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
            return (outcome,
                fixture.Session.Window.ShellStatusText,
                fixture.Session.Window.PageErrorTextForSelfTest,
                fixture.Session.Window.PageErrorVisible);
        });
        Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_THROW_PAGE", null);
        Assert.Equal(PluginTabOpenResult.Failed, failed.outcome.Result);
        Assert.Equal("PageOpenFailed", failed.outcome.ReasonCode);
        Assert.True(failed.PageErrorVisible);

        // Busy happens after the view is prepared; it must keep the previous error and publish
        // nothing new.
        var busy = await fixture.Session.RunOnUiAsync(async () =>
        {
            Assert.True(fixture.Session.Bootstrapper.Tabs.TryBeginExit());
            try
            {
                var outcome = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
                return (outcome,
                    fixture.Session.Window.TabCount,
                    fixture.Session.Window.RegisteredViewCount,
                    fixture.Session.Window.ShellStatusText,
                    fixture.Session.Window.PageErrorTextForSelfTest,
                    fixture.Session.Window.PageErrorVisible);
            }
            finally
            {
                fixture.Session.Bootstrapper.Tabs.EndExit();
            }
        });
        Assert.Equal(PluginTabOpenResult.Busy, busy.outcome.Result);
        Assert.Equal("TabBusy", busy.outcome.ReasonCode);
        Assert.Equal(0, busy.TabCount);
        Assert.Equal(0, busy.RegisteredViewCount);
        Assert.True(busy.PageErrorVisible);
        Assert.Equal(failed.ShellStatusText, busy.ShellStatusText);
        Assert.Equal(failed.PageErrorTextForSelfTest, busy.PageErrorTextForSelfTest);

        // Caller cancellation before the open gate keeps the documented PluginTabHost contract
        // (OperationCanceledException reaches the caller) and leaves the error untouched.
        var preGateCancelled = await fixture.Session.RunOnUiAsync(async () =>
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var threw = false;
            try
            {
                await fixture.TabHost.OpenAsync(S3UiFixture.Key, parameters: null, cts.Token);
            }
            catch (OperationCanceledException)
            {
                threw = true;
            }

            return (threw,
                fixture.Session.Window.ShellStatusText,
                fixture.Session.Window.PageErrorTextForSelfTest,
                fixture.Session.Window.PageErrorVisible);
        });
        Assert.True(preGateCancelled.threw);
        Assert.True(preGateCancelled.PageErrorVisible);
        Assert.Equal(failed.ShellStatusText, preGateCancelled.ShellStatusText);
        Assert.Equal(failed.PageErrorTextForSelfTest, preGateCancelled.PageErrorTextForSelfTest);

        // Post-gate cancellation: hold the real plugin lifecycle transition with a delayed stop,
        // then cancel while PluginTabHost waits for the page hold. This exercises the
        // OperationCanceledException branch that used to be published as a visible failure.
        var postGate = await fixture.Session.RunOnUiAsync(async () =>
        {
            var pluginId = new PluginId(S3Lab.PluginId);
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_STOP_HANG_MS", "1500");
            try
            {
                var stopTask = fixture.Session.Runtime.StopAndUnloadAsync(pluginId).AsTask();
                for (var i = 0;
                     i < 100 && fixture.Session.Runtime.GetState(pluginId) != PluginInstanceState.Stopping;
                     i++)
                    await Task.Delay(10);
                Assert.Equal(PluginInstanceState.Stopping, fixture.Session.Runtime.GetState(pluginId));

                using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
                var outcome = await fixture.TabHost.OpenAsync(S3UiFixture.Key, parameters: null, cts.Token);
                var stopped = await stopTask;
                Assert.True(stopped.Unloaded, stopped.Detail);
                return (outcome,
                    fixture.Session.Window.TabCount,
                    fixture.Session.Window.RegisteredViewCount,
                    fixture.Session.Window.ShellStatusText,
                    fixture.Session.Window.PageErrorTextForSelfTest,
                    fixture.Session.Window.PageErrorVisible);
            }
            finally
            {
                Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_STOP_HANG_MS", null);
            }
        });
        Assert.Equal(PluginTabOpenResult.Failed, postGate.outcome.Result);
        Assert.Equal("PageOpenCancelled", postGate.outcome.ReasonCode);
        Assert.Equal(0, postGate.TabCount);
        Assert.Equal(0, postGate.RegisteredViewCount);
        Assert.True(postGate.PageErrorVisible);
        Assert.Equal(failed.ShellStatusText, postGate.ShellStatusText);
        Assert.Equal(failed.PageErrorTextForSelfTest, postGate.PageErrorTextForSelfTest);
        var cancelledScreenshot = await fixture.Session.CaptureAsync("p2-051-cancelled-open-keeps-error");
        Assert.True(cancelledScreenshot is not null && File.Exists(cancelledScreenshot), cancelledScreenshot);

        await fixture.EnsureStartedAsync();

        // Activation failure after the commit/prepare still shows the new genuine failure and
        // leaves no half-open tab or view.
        var rollback = await fixture.Session.RunOnUiAsync(async () =>
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_ACTIVATE", "1");
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_CAN_CLOSE_FALSE", "1");
            try
            {
                var outcome = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
                return (outcome,
                    fixture.Session.Window.TabCount,
                    fixture.Session.Window.RegisteredViewCount,
                    fixture.Session.Window.ShellStatusText,
                    fixture.Session.Window.PageErrorTextForSelfTest,
                    fixture.Session.Window.PageErrorVisible);
            }
            finally
            {
                Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_ACTIVATE", null);
                Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_CAN_CLOSE_FALSE", null);
            }
        });
        Assert.Equal(PluginTabOpenResult.Failed, rollback.outcome.Result);
        Assert.Equal(0, rollback.TabCount);
        Assert.Equal(0, rollback.RegisteredViewCount);
        Assert.True(rollback.PageErrorVisible);
        Assert.Contains("activation failure (v1)", rollback.PageErrorTextForSelfTest, StringComparison.Ordinal);

        // A genuine successful retry clears the previous error at the activation outlet.
        var recovered = await fixture.Session.RunOnUiAsync(async () =>
        {
            var outcome = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
            return (outcome,
                fixture.Session.Window.TabCount,
                fixture.Session.Window.ShellStatusText,
                fixture.Session.Window.PageErrorVisible);
        });
        Assert.Equal(PluginTabOpenResult.Opened, recovered.outcome.Result);
        Assert.Equal(1, recovered.TabCount);
        Assert.False(recovered.PageErrorVisible);
        Assert.Equal("就绪", recovered.ShellStatusText);

        await fixture.Session.RunOnUiAsync(async () =>
        {
            var page = fixture.Session.Bootstrapper.Tabs.Find(S3UiFixture.Key)!;
            await fixture.TabHost.CloseAsync(page, CloseDecision.Discard);
            return true;
        });
    }

    [Fact]
    public async Task P2_051_OpenFailureKeepsTheCurrentPageAndRetryClearsTheError()
    {
        await fixture.ResetAsync();

        var original = await fixture.Session.RunOnUiAsync(async () =>
        {
            var page = await fixture.Session.Window.OpenPlatformPageAsync(HostPageKeys.Workspace);
            return (page, fixture.Session.Window.TabCount, fixture.Session.Window.PageHostViewCount, fixture.Session.Window.ActivePageKey);
        });
        Assert.NotNull(original.page);
        Assert.Equal(1, original.TabCount);
        Assert.Equal(1, original.PageHostViewCount);
        Assert.Equal(HostPageKeys.Workspace, original.ActivePageKey);

        var failed = await fixture.Session.RunOnUiAsync(async () =>
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_THROW_PAGE", "1");
            var outcome = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
            return (outcome,
                fixture.Session.Window.TabCount,
                fixture.Session.Window.PageHostViewCount,
                fixture.Session.Window.ActivePageKey,
                fixture.Session.Window.ShellStatusText,
                fixture.Session.Window.PageErrorVisible,
                fixture.Session.Window.PageErrorTextForSelfTest);
        });
        Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_THROW_PAGE", null);

        Assert.Equal(PluginTabOpenResult.Failed, failed.outcome.Result);
        Assert.Equal("PageOpenFailed", failed.outcome.ReasonCode);
        Assert.Equal(1, failed.TabCount);
        Assert.Equal(1, failed.PageHostViewCount);
        Assert.Equal(HostPageKeys.Workspace, failed.ActivePageKey);
        Assert.True(failed.PageErrorVisible);
        Assert.Contains(failed.outcome.Detail, failed.PageErrorTextForSelfTest, StringComparison.Ordinal);
        Assert.Contains("已保留当前页面", failed.PageErrorTextForSelfTest, StringComparison.Ordinal);
        Assert.Contains("打开页面失败", failed.ShellStatusText, StringComparison.Ordinal);
        var failedScreenshot = await fixture.Session.CaptureAsync("p2-051-open-failure-keeps-page");
        Assert.True(failedScreenshot is not null && File.Exists(failedScreenshot), failedScreenshot);

        await fixture.Session.RunOnUiAsync(() =>
        {
            fixture.Session.Window.RefreshShellForSelfTest();
            return Task.CompletedTask;
        });
        Assert.True(fixture.Session.Window.PageErrorVisible);
        Assert.Contains("打开页面失败", fixture.Session.Window.ShellStatusText, StringComparison.Ordinal);
        Assert.Equal(HostPageKeys.Workspace, fixture.Session.Window.ActivePageKey);

        var recovered = await fixture.Session.RunOnUiAsync(async () =>
        {
            var outcome = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
            return (outcome,
                fixture.Session.Window.TabCount,
                fixture.Session.Window.PageErrorVisible,
                fixture.Session.Window.ShellStatusText);
        });
        Assert.Equal(PluginTabOpenResult.Opened, recovered.outcome.Result);
        Assert.Equal(2, recovered.TabCount);
        Assert.False(recovered.PageErrorVisible);
        Assert.Equal("就绪", recovered.ShellStatusText);
        var retryScreenshot = await fixture.Session.CaptureAsync("p2-051-open-failure-retried");
        Assert.True(retryScreenshot is not null && File.Exists(retryScreenshot), retryScreenshot);

        await fixture.Session.RunOnUiAsync(async () =>
        {
            var pluginPage = fixture.Session.Bootstrapper.Tabs.Find(S3UiFixture.Key)!;
            await fixture.TabHost.CloseAsync(pluginPage, CloseDecision.Discard);
            var workspace = fixture.Session.Bootstrapper.Tabs.Find(HostPageKeys.Workspace)!;
            await fixture.TabHost.CloseAsync(workspace, CloseDecision.Discard);
            return true;
        });
    }

    [Theory]
    [InlineData("HIS_PORTAL_FIXTURE_WINDOW_VIEW", "ViewIsTopLevel")]
    [InlineData("HIS_PORTAL_FIXTURE_MOUNTED_VIEW", "ViewAlreadyMounted")]
    public async Task P2_051_InvalidViewIsRejectedWithoutATab(string variable, string expectedReason)
    {
        await fixture.ResetAsync();

        var rejected = await fixture.Session.RunOnUiAsync(async () =>
        {
            Environment.SetEnvironmentVariable(variable, "1");
            var outcome = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
            return (outcome, fixture.Session.Window.TabCount, fixture.Session.Window.PageHostViewCount);
        });
        Environment.SetEnvironmentVariable(variable, null);

        Assert.Equal(PluginTabOpenResult.Failed, rejected.outcome.Result);
        Assert.Equal(expectedReason, rejected.outcome.ReasonCode);
        Assert.Equal(0, rejected.TabCount);
        Assert.Equal(0, rejected.PageHostViewCount);

        var recovered = await fixture.Session.RunOnUiAsync(() => fixture.TabHost.OpenAsync(S3UiFixture.Key));
        Assert.Equal(PluginTabOpenResult.Opened, recovered.Result);
    }

    [Fact]
    public async Task P2_052_SaveFailureKeepsDraftControlAndTab_ThenRetrySavesTheSameDraft()
    {
        await fixture.ResetAsync();
        var journalDirectory = fixture.NewJournal();
        using var journal = fixture.Lab.UseJournal(journalDirectory);

        var failed = await fixture.Session.RunOnUiAsync(async () =>
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_START_DIRTY", "1");
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_SAVE", "1");
            var opened = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
            var adapter = (PluginHostPageAdapter)opened.Page!;
            var dirty = adapter.EditState;
            var closed = await fixture.TabHost.CloseAsync(adapter, CloseDecision.Save);
            return (opened.Result, dirty, closed, adapter.EditState, fixture.Session.Window.TabCount, fixture.Session.Window.PageHostViewCount, adapter.IsReleased);
        });

        Assert.Equal(PluginTabOpenResult.Opened, failed.Result);
        Assert.Equal(SDK.Plugins.PageEditState.Dirty, failed.dirty);
        Assert.False(failed.closed);
        Assert.Equal(SDK.Plugins.PageEditState.SaveFailed, failed.EditState);
        Assert.Equal(1, failed.TabCount);
        Assert.Equal(1, failed.PageHostViewCount);
        Assert.False(failed.IsReleased);
        Assert.Contains(S3Lab.ReadJournal(journalDirectory), item => item.Event == "page-save-failed" && item.Detail.Contains("中性插件草稿", StringComparison.Ordinal));

        var retried = await fixture.Session.RunOnUiAsync(async () =>
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_SAVE", null);
            var adapter = (PluginHostPageAdapter)fixture.Session.Bootstrapper.Tabs.Find(S3UiFixture.Key)!;
            var closed = await fixture.TabHost.CloseAsync(adapter, CloseDecision.Save);
            return (closed, adapter.IsReleased, fixture.Session.Window.TabCount, fixture.Session.Window.PageHostViewCount);
        });

        Assert.True(retried.closed);
        Assert.True(retried.IsReleased);
        Assert.Equal(0, retried.TabCount);
        Assert.Equal(0, retried.PageHostViewCount);

        var events = S3Lab.ReadJournal(journalDirectory);
        Assert.Contains(events, item => item.Event == "page-saved" && item.Detail.Contains("中性插件草稿", StringComparison.Ordinal));
        Assert.Equal(1, events.Count(item => item.Event == "page-released"));
    }

    [Fact]
    public async Task P2_052_CancelCloseKeepsPageThenExplicitDiscardReleasesOnce()
    {
        await fixture.ResetAsync();
        var journalDirectory = fixture.NewJournal();
        using var journal = fixture.Lab.UseJournal(journalDirectory);

        var cancelled = await fixture.Session.RunOnUiAsync(async () =>
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_START_DIRTY", "1");
            var opened = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
            var adapter = (PluginHostPageAdapter)opened.Page!;
            var closed = await fixture.TabHost.CloseAsync(adapter, CloseDecision.Cancel);
            return (closed, adapter.EditState, fixture.Session.Window.TabCount, fixture.Session.Window.PageHostViewCount, adapter.IsReleased);
        });

        Assert.False(cancelled.closed);
        Assert.Equal(SDK.Plugins.PageEditState.Dirty, cancelled.EditState);
        Assert.Equal(1, cancelled.TabCount);
        Assert.Equal(1, cancelled.PageHostViewCount);
        Assert.False(cancelled.IsReleased);

        var discarded = await fixture.Session.RunOnUiAsync(async () =>
        {
            var adapter = (PluginHostPageAdapter)fixture.Session.Bootstrapper.Tabs.Find(S3UiFixture.Key)!;
            var closed = await fixture.TabHost.CloseAsync(adapter, CloseDecision.Discard);
            return (closed, adapter.IsReleased, fixture.Session.Window.TabCount, fixture.Session.Window.PageHostViewCount);
        });

        Assert.True(discarded.closed);
        Assert.True(discarded.IsReleased);
        Assert.Equal(0, discarded.TabCount);
        Assert.Equal(0, discarded.PageHostViewCount);
        Assert.Single(S3Lab.ReadJournal(journalDirectory), item => item.Event == "page-released");
    }

    [Fact]
    public async Task P2_052_CancelledExitKeepsPageDraftAndView_ThenDiscardExitSucceeds()
    {
        await fixture.ResetAsync();
        var journalDirectory = fixture.NewJournal();
        using var journal = fixture.Lab.UseJournal(journalDirectory);

        var cancelled = await fixture.Session.RunOnUiAsync(async () =>
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_START_DIRTY", "1");
            var opened = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
            var coordinator = fixture.Session.Bootstrapper.ExitCoordinator;
            coordinator.ClosePrompt = (_, _) => Task.FromResult(CloseDecision.Cancel);
            var approved = await coordinator.ConfirmAndReleaseAllPagesAsync();
            return (approved, fixture.Session.Window.TabCount, fixture.Session.Window.PageHostViewCount, fixture.Session.Bootstrapper.Tabs.IsExitInProgress);
        });

        Assert.False(cancelled.approved);
        Assert.Equal(1, cancelled.TabCount);
        Assert.Equal(1, cancelled.PageHostViewCount);
        Assert.False(cancelled.IsExitInProgress);
        Assert.DoesNotContain(S3Lab.ReadJournal(journalDirectory), item => item.Event == "page-released");

        var approved = await fixture.Session.RunOnUiAsync(async () =>
        {
            var coordinator = fixture.Session.Bootstrapper.ExitCoordinator;
            coordinator.ClosePrompt = (_, _) => Task.FromResult(CloseDecision.Discard);
            var ok = await coordinator.ConfirmAndReleaseAllPagesAsync();
            return (ok, fixture.Session.Window.TabCount, fixture.Session.Window.PageHostViewCount);
        });

        Assert.True(approved.ok);
        Assert.Equal(0, approved.TabCount);
        Assert.Equal(0, approved.PageHostViewCount);
        Assert.Single(S3Lab.ReadJournal(journalDirectory), item => item.Event == "page-released");
    }

    [Fact]
    public async Task P2_051_S0PlatformPagesAndEmptyWorkspaceKeepWorking()
    {
        await fixture.ResetAsync();

        var s0 = await fixture.Session.RunOnUiAsync(async () =>
        {
            var workspace = await fixture.Session.Window.OpenWorkspaceAsync();
            var afterOpen = (fixture.Session.Window.TabCount, fixture.Session.Window.PageHostViewCount, fixture.Session.Window.EmptyStateVisible);
            var plugin = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
            var both = (fixture.Session.Window.TabCount, fixture.Session.Window.PageHostViewCount);
            var closed = await fixture.Session.Window.ClosePageAsync(fixture.Session.Bootstrapper.Tabs.Find(S3UiFixture.Key)!);
            var pluginClosed = (fixture.Session.Window.TabCount, fixture.Session.Window.PageHostViewCount);
            var workspacePage = fixture.Session.Bootstrapper.Tabs.Find(workspace!.Key)!;
            var workspaceClosed = await fixture.Session.Window.ClosePageAsync(workspacePage);
            var final = (fixture.Session.Window.TabCount, fixture.Session.Window.PageHostViewCount, fixture.Session.Window.EmptyStateVisible);
            return (workspace, afterOpen, plugin, both, closed, pluginClosed, workspaceClosed, final);
        });

        Assert.NotNull(s0.workspace);
        Assert.Equal((1, 1, false), s0.afterOpen);
        Assert.Equal(PluginTabOpenResult.Opened, s0.plugin.Result);
        Assert.Equal((2, 2), s0.both);
        Assert.True(s0.closed);
        Assert.Equal((1, 1), s0.pluginClosed);
        Assert.True(s0.workspaceClosed);
        Assert.Equal((0, 0, true), s0.final);
    }

    [Fact]
    public async Task S3_R2_FailedActivation_WithCanCloseFalse_RollsBackAndRestoresActivePage()
    {
        await fixture.ResetAsync();
        await fixture.EnsureStartedAsync();
        var journalDirectory = fixture.NewJournal();
        using var journal = fixture.Lab.UseJournal(journalDirectory);

        try
        {
            var result = await fixture.Session.RunOnUiAsync(async () =>
            {
                var workspace = await fixture.Session.Window.OpenWorkspaceAsync();
                Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_ACTIVATE", "1");
                Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_CAN_CLOSE_FALSE", "1");
                var outcome = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
                var instance = fixture.Session.Runtime.Diagnostics.GetInstance(S3Lab.PluginId, S3Lab.V1Version);
                return (Workspace: workspace, Outcome: outcome,
                    TabCount: fixture.Session.Window.TabCount,
                    ViewCount: fixture.Session.Window.PageHostViewCount,
                    RegisteredViews: fixture.Session.Window.RegisteredViewCount,
                    ActiveKey: fixture.Session.Window.ActivePageKey,
                    References: instance?.PageReferences ?? -1,
                    Subscriptions: instance?.EventSubscriptions ?? -1);
            });

            Assert.NotNull(result.Workspace);
            Assert.Equal(PluginTabOpenResult.Failed, result.Outcome.Result);
            Assert.Equal(1, result.TabCount);
            Assert.Equal(1, result.ViewCount);
            Assert.Equal(1, result.RegisteredViews);
            Assert.Equal(HostPageKeys.Workspace, result.ActiveKey);
            Assert.Equal(0, result.References);
            Assert.Equal(0, result.Subscriptions);
            Assert.Equal(1, S3Lab.ReadJournal(journalDirectory).Count(item => item.Event == "page-released"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_ACTIVATE", null);
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_CAN_CLOSE_FALSE", null);
        }
    }

    [Fact]
    public async Task S3_R2_ReleaseException_StillClosesPageAndReturnsTheHold()
    {
        await fixture.ResetAsync();
        await fixture.EnsureStartedAsync();
        var journalDirectory = fixture.NewJournal();
        using var journal = fixture.Lab.UseJournal(journalDirectory);

        try
        {
            var result = await fixture.Session.RunOnUiAsync(async () =>
            {
                Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_RELEASE", "1");
                var opened = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
                var closed = await fixture.TabHost.CloseAsync(opened.Page!, CloseDecision.Discard);
                var instance = fixture.Session.Runtime.Diagnostics.GetInstance(S3Lab.PluginId, S3Lab.V1Version);
                return (Result: opened.Result, closed, TabCount: fixture.Session.Window.TabCount, ViewCount: fixture.Session.Window.PageHostViewCount,
                    RegisteredViews: fixture.Session.Window.RegisteredViewCount, References: instance?.PageReferences ?? -1, Subscriptions: instance?.EventSubscriptions ?? -1);
            });

            Assert.Equal(PluginTabOpenResult.Opened, result.Result);
            Assert.True(result.closed);
            Assert.Equal(0, result.TabCount);
            Assert.Equal(0, result.ViewCount);
            Assert.Equal(0, result.RegisteredViews);
            Assert.Equal(0, result.References);
            Assert.Equal(0, result.Subscriptions);
            Assert.Contains(fixture.Session.Runtime.Diagnostics.Events, item => item.Event == "page-release-failed");
            Assert.Equal(1, S3Lab.ReadJournal(journalDirectory).Count(item => item.Event == "page-released"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_RELEASE", null);
        }
    }

    [Fact]
    public async Task S3_R2_ExitReleaseException_CleansEveryPageAndRecordsTheFailure()
    {
        await fixture.ResetAsync();
        await fixture.EnsureStartedAsync();
        var journalDirectory = fixture.NewJournal();
        using var journal = fixture.Lab.UseJournal(journalDirectory);

        try
        {
            var result = await fixture.Session.RunOnUiAsync(async () =>
            {
                await fixture.Session.Window.OpenWorkspaceAsync();
                var opened = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
                Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_RELEASE", "1");
                var coordinator = fixture.Session.Bootstrapper.ExitCoordinator;
                coordinator.ClosePrompt = (_, _) => Task.FromResult(CloseDecision.Discard);
                var approved = await coordinator.ConfirmAndReleaseAllPagesAsync();
                return (Result: opened.Result, approved, TabCount: fixture.Session.Window.TabCount, ViewCount: fixture.Session.Window.PageHostViewCount,
                    RegisteredViews: fixture.Session.Window.RegisteredViewCount, ActivePageKey: fixture.Session.Window.ActivePageKey);
            });

            Assert.Equal(PluginTabOpenResult.Opened, result.Result);
            Assert.True(result.approved);
            Assert.Equal(0, result.TabCount);
            Assert.Equal(0, result.ViewCount);
            Assert.Equal(0, result.RegisteredViews);
            Assert.Null(result.ActivePageKey);
            Assert.Contains(fixture.Session.Runtime.Diagnostics.Events, item => item.Event == "page-release-failed");
            Assert.Contains(fixture.Session.Window.Diagnostics.Snapshot().Events,
                item => item.Message.Contains("release-exit", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_FAIL_RELEASE", null);
        }
    }
    [Fact]
    public async Task S3_R1_CloseTab_ReturnsTheHoldAndSubscriptions_AndAllowsControlledUnload()
    {
        await fixture.ResetAsync();
        await fixture.EnsureStartedAsync();
        var journalDirectory = fixture.NewJournal();
        using var journal = fixture.Lab.UseJournal(journalDirectory);

        var closed = await fixture.Session.RunOnUiAsync(async () =>
        {
            var opened = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
            var before = fixture.Session.Runtime.Diagnostics.GetInstance(S3Lab.PluginId, S3Lab.V1Version);
            var page = opened.Page!;
            var closedOk = await fixture.TabHost.CloseAsync(page, CloseDecision.Discard);
            var after = fixture.Session.Runtime.Diagnostics.GetInstance(S3Lab.PluginId, S3Lab.V1Version);
            return (Result: opened.Result, closedOk, pageRefsBefore: before!.PageReferences, subscriptionsBefore: before.EventSubscriptions,
                pageRefsAfter: after!.PageReferences, subscriptionsAfter: after.EventSubscriptions,
                TabCount: fixture.Session.Window.TabCount, ViewCount: fixture.Session.Window.PageHostViewCount);
        });

        Assert.Equal(PluginTabOpenResult.Opened, closed.Result);
        Assert.True(closed.closedOk);
        Assert.Equal(1, closed.pageRefsBefore);
        Assert.Equal(2, closed.subscriptionsBefore);
        Assert.Equal(0, closed.pageRefsAfter);
        Assert.Equal(0, closed.subscriptionsAfter);
        Assert.Equal(0, closed.TabCount);
        Assert.Equal(0, closed.ViewCount);
        Assert.Single(S3Lab.ReadJournal(journalDirectory), item => item.Event == "page-released");

        // The runtime diagnostics are append-only and shared by the whole fixture; an earlier test
        // may legitimately have completed another unload. Assert this stop added exactly one.
        var unloadsBefore = fixture.Session.Runtime.Diagnostics.Unloads.Count;
        var unloaded = await fixture.Session.RunOnUiAsync(async () =>
            await fixture.Session.Runtime.StopAndUnloadAsync(new PluginId(S3Lab.PluginId)));
        Assert.True(unloaded.Unloaded, unloaded.Detail);
        Assert.False(unloaded.Pending);
        Assert.Equal(0, fixture.Session.Runtime.Diagnostics.Instances.Count);
        Assert.Equal(unloadsBefore + 1, fixture.Session.Runtime.Diagnostics.Unloads.Count);

        // The shared UI fixture keeps serving later tests: reload the same committed version.
        await fixture.EnsureStartedAsync();
    }

    [Fact]
    public async Task S3_R1_PageKeyMismatch_ReleasesTheRawPageAndLeavesNoResidue()
    {
        await fixture.ResetAsync();
        await fixture.EnsureStartedAsync();
        var journalDirectory = fixture.NewJournal();
        using var journal = fixture.Lab.UseJournal(journalDirectory);

        var failed = await fixture.Session.RunOnUiAsync(async () =>
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_WRONG_PAGE_KEY", "1");
            var outcome = await fixture.TabHost.OpenAsync(S3UiFixture.Key);
            var references = fixture.Session.Runtime.Diagnostics.GetInstance(S3Lab.PluginId, S3Lab.V1Version)!.PageReferences;
            return (outcome, TabCount: fixture.Session.Window.TabCount, ViewCount: fixture.Session.Window.PageHostViewCount, references);
        });
        Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_WRONG_PAGE_KEY", null);

        Assert.Equal(PluginTabOpenResult.Failed, failed.outcome.Result);
        Assert.Equal("PageKeyMismatch", failed.outcome.ReasonCode);
        Assert.Equal(0, failed.TabCount);
        Assert.Equal(0, failed.ViewCount);
        Assert.Equal(0, failed.references);

        var events = S3Lab.ReadJournal(journalDirectory);
        Assert.Single(events, item => item.Event == "page-created");
        Assert.Single(events, item => item.Event == "page-released");

        var recovered = await fixture.Session.RunOnUiAsync(() => fixture.TabHost.OpenAsync(S3UiFixture.Key));
        Assert.Equal(PluginTabOpenResult.Opened, recovered.Result);
    }
}







