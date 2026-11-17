using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using HIS.Portal.Host.Navigation;
using HIS.Portal.Host.Routing;
using HIS.Portal.SDK.Routing;
using Xunit;

namespace HIS.Portal.Tests.Runtime;

/// <summary>
/// Avalonia allows one application lifetime per process, so the S4 UI evidence shares one real
/// window across its cases. The full non-UI regression runs in a separate invocation; this class is
/// executed with an explicit filter.
/// </summary>
public sealed class S4UiFixture : IAsyncLifetime
{
    public S4UiSession Session { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Session = await S4UiSession.StartAsync("s4-ui-shared");
    }

    public async Task DisposeAsync()
    {
        if (Session is not null)
            await Session.DisposeAsync();
    }

    /// <summary>Returns the shared window to a clean, authenticated, mask-free state.</summary>
    public async Task ResetAsync()
    {
        await Session.RunOnUiAsync(async () =>
        {
            await Session.Bootstrapper.Tabs.ReleaseAllAsync();
            foreach (var page in Session.Bootstrapper.Tabs.SealedPages())
                await Session.Bootstrapper.Tabs.ReleaseForAbandonAsync(page);
            foreach (var pluginId in new[] { S3Lab.PluginId, S3Lab.OtherPluginId })
            {
                Session.Composition.Leases.OpenGate(pluginId, "fixture-reset");
                Session.Composition.Leases.OpenGate(pluginId, "r3-ui-permission");
            }

            if (!Session.Composition.Sessions.IsInteractive)
            {
                Session.Composition.Sessions.SignOut("fixture-reset");
                Session.Composition.Sessions.Begin(S4Harness.NeutralPrincipal());
            }
        });
        await Task.Delay(150);
    }
}

/// <summary>
/// P2-060/P2-063 real Windows/Avalonia evidence: the route gate is the only open path, the session
/// mask really covers protected content (Avalonia hit-testing), blocks shell keyboard shortcuts and
/// tab activation, and sealing hides another identity's tabs while retaining the mounted view.
/// </summary>
public sealed class P2_060_063_UiTests : IClassFixture<S4UiFixture>
{
    private static readonly PageKey Main = PageKey.Create(S3Lab.PluginId, "main");
    private readonly S4UiFixture _fixture;

    public P2_060_063_UiTests(S4UiFixture fixture)
    {
        _fixture = fixture;
    }

    private S4UiSession Ui => _fixture.Session;

    [Fact]
    public async Task S4_UI_OpenThroughGate_DuplicateActivates_RejectedNavigationMountsNothing()
    {
        await _fixture.ResetAsync();

        var opened = await Ui.RunOnUiAsync(() => Ui.Window.NavigateAsync(NavigationEntryKind.Menu, Main));
        Assert.True(opened.Succeeded, opened.ReasonCode + ": " + opened.Detail);
        Assert.Equal(1, Ui.Window.TabCount);
        Assert.Equal(1, Ui.Window.PageHostViewCount);

        var duplicate = await Ui.RunOnUiAsync(() => Ui.Window.NavigateAsync(NavigationEntryKind.Search, Main));
        Assert.Equal(NavigationResult.Activated, duplicate.Result);
        Assert.Equal(1, Ui.Window.TabCount);
        Assert.Equal(1, Ui.Window.PageHostViewCount);

        await Ui.RunOnUiAsync(() =>
        {
            Ui.Composition.Sessions.Expire();
            return Task.CompletedTask;
        });
        await Task.Delay(300);

        var tabs = Ui.Window.TabCount;
        var views = Ui.Window.PageHostViewCount;
        var rejected = await Ui.RunOnUiAsync(() => Ui.Window.NavigateAsync(
            NavigationEntryKind.DeepLink,
            PageKey.Create(S3Lab.PluginId, "main", "other")));
        Assert.False(rejected.Succeeded);
        Assert.Equal(tabs, Ui.Window.TabCount);
        Assert.Equal(views, Ui.Window.PageHostViewCount);
        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SessionMaskVisible)));
    }

    [Fact]
    public async Task S1_UI_ShellNavigationFailureIsVisibleAndRetryClearsIt()
    {
        await _fixture.ResetAsync();

        var workspace = await Ui.RunOnUiAsync(() => Ui.Window.NavigateAsync(
            NavigationEntryKind.Menu, HostPageKeys.Workspace));
        Assert.True(workspace.Succeeded, workspace.ReasonCode + ": " + workspace.Detail);
        Assert.Equal(1, Ui.Window.TabCount);

        var failed = await Ui.RunOnUiAsync(async () =>
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_THROW_PAGE", "1");
            try
            {
                var outcome = await Ui.Window.NavigateAsync(NavigationEntryKind.Menu, Main);
                return (outcome,
                    tabs: Ui.Window.TabCount,
                    views: Ui.Window.PageHostViewCount,
                    active: Ui.Window.ActivePageKey,
                    status: Ui.Window.ShellStatusText,
                    banner: Ui.Window.PageErrorVisible,
                    text: Ui.Window.PageErrorTextForSelfTest);
            }
            finally
            {
                Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_THROW_PAGE", null);
            }
        });

        Assert.Equal(NavigationResult.Failed, failed.outcome.Result);
        Assert.Equal("NAVIGATION_FAILED", failed.outcome.ReasonCode);
        Assert.False(string.IsNullOrWhiteSpace(failed.outcome.Detail));
        Assert.Equal(1, failed.tabs);
        Assert.Equal(1, failed.views);
        Assert.Equal(HostPageKeys.Workspace, failed.active);
        Assert.True(failed.banner, "a failed shell navigation must show the real error banner.");
        Assert.Contains(failed.outcome.Detail, failed.text, StringComparison.Ordinal);
        Assert.Contains("已保留当前页面", failed.text, StringComparison.Ordinal);
        Assert.Contains("打开页面失败", failed.status, StringComparison.Ordinal);
        Assert.NotNull(await Ui.CaptureAsync("s1-ui-shell-open-failure"));

        // The ordinary shell refresh must keep the failure visible instead of restoring "就绪".
        await Ui.RunOnUiAsync(() =>
        {
            Ui.Window.RefreshShellForSelfTest();
            return Task.CompletedTask;
        });
        Assert.True(Ui.Window.PageErrorVisible);
        Assert.Contains("打开页面失败", Ui.Window.ShellStatusText, StringComparison.Ordinal);
        Assert.Equal(HostPageKeys.Workspace, Ui.Window.ActivePageKey);

        // Busy arrives after PreparePluginView (the commit returns Busy while an exit is in
        // progress). It must not swallow the previous failure and must publish nothing new.
        var busy = await Ui.RunOnUiAsync(async () =>
        {
            Assert.True(Ui.Bootstrapper.Tabs.TryBeginExit());
            try
            {
                var outcome = await Ui.Window.NavigateAsync(NavigationEntryKind.Menu, Main);
                return (outcome,
                    tabs: Ui.Window.TabCount,
                    banner: Ui.Window.PageErrorVisible,
                    text: Ui.Window.PageErrorTextForSelfTest,
                    status: Ui.Window.ShellStatusText);
            }
            finally
            {
                Ui.Bootstrapper.Tabs.EndExit();
            }
        });
        Assert.Equal(NavigationResult.Busy, busy.outcome.Result);
        Assert.False(busy.outcome.Succeeded);
        Assert.Equal(1, busy.tabs);
        Assert.True(busy.banner);
        Assert.Equal(failed.text, busy.text);
        Assert.Equal(failed.status, busy.status);
        Assert.Equal(HostPageKeys.Workspace, Ui.Window.ActivePageKey);

        // A request cancelled while HostNavigationService waits for its open gate (outside its own
        // OperationCanceledException mapping) is mapped to Busy/CANCELLED at the Shell boundary:
        // no failure banner, no exception, and the old error stays.
        var cancelled = await Ui.RunOnUiAsync(async () =>
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var outcome = await Ui.Window.NavigateAsync(
                NavigationEntryKind.Menu, Main, cancellationToken: cts.Token);
            return (outcome,
                tabs: Ui.Window.TabCount,
                banner: Ui.Window.PageErrorVisible,
                text: Ui.Window.PageErrorTextForSelfTest,
                status: Ui.Window.ShellStatusText);
        });
        Assert.Equal(NavigationResult.Busy, cancelled.outcome.Result);
        Assert.Equal("CANCELLED", cancelled.outcome.ReasonCode);
        Assert.Equal(1, cancelled.tabs);
        Assert.True(cancelled.banner);
        Assert.Equal(failed.text, cancelled.text);
        Assert.Equal(failed.status, cancelled.status);

        // The successful retry of the same entry clears the banner and the failure status.
        var retry = await Ui.RunOnUiAsync(() => Ui.Window.NavigateAsync(NavigationEntryKind.Menu, Main));
        Assert.True(retry.Succeeded, retry.ReasonCode + ": " + retry.Detail);
        Assert.Equal(2, Ui.Window.TabCount);
        Assert.False(Ui.Window.PageErrorVisible);
        Assert.Equal("就绪", Ui.Window.ShellStatusText);
        Assert.NotNull(await Ui.CaptureAsync("s1-ui-shell-open-retried"));

        // Reopen the failure once, then freeze the real session: the error must not override the
        // true session-safety status, and the mask must own the screen.
        await Ui.RunOnUiAsync(async () =>
        {
            var mainPage = Ui.Bootstrapper.Tabs.Find(Main)!;
            await Ui.Window.ClosePageAsync(mainPage);
            return true;
        });
        Assert.Equal(1, Ui.Window.TabCount);

        var failedAgain = await Ui.RunOnUiAsync(async () =>
        {
            Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_THROW_PAGE", "1");
            try
            {
                var outcome = await Ui.Window.NavigateAsync(NavigationEntryKind.Menu, Main);
                return (outcome, banner: Ui.Window.PageErrorVisible);
            }
            finally
            {
                Environment.SetEnvironmentVariable("HIS_PORTAL_FIXTURE_THROW_PAGE", null);
            }
        });
        Assert.Equal(NavigationResult.Failed, failedAgain.outcome.Result);
        Assert.True(failedAgain.banner);

        var principal = await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Composition.Sessions.Current.Principal!));
        await Ui.RunOnUiAsync(() =>
        {
            Ui.Composition.Sessions.Expire();
            return Task.CompletedTask;
        });
        await Task.Delay(300);
        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SessionMaskVisible)));
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.PageErrorVisible)),
            "the page-error banner must not compete with the session-safety mask.");
        Assert.Contains(
            "会话已冻结",
            await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.ShellStatusText)),
            StringComparison.Ordinal);
        Assert.NotNull(await Ui.CaptureAsync("s1-ui-shell-failure-frozen"));

        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Composition.Sessions.BeginReauthentication())));
        var restored = await Ui.RunOnUiAsync(() =>
            Task.FromResult(Ui.Composition.Sessions.CompleteReauthentication(principal)));
        Assert.Equal(HIS.Portal.Runtime.Sessions.ReauthenticationStatus.Completed, restored.Status);
        await Task.Delay(350);
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SessionMaskVisible)));
        Assert.Equal("就绪", await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.ShellStatusText)));
    }

    [Fact]
    public async Task S4_UI_SessionMask_CoversContentAndBlocksKeyboardAndTabActivation()
    {
        await _fixture.ResetAsync();
        var opened = await Ui.RunOnUiAsync(() => Ui.Window.NavigateAsync(NavigationEntryKind.Menu, Main));
        Assert.True(opened.Succeeded, opened.ReasonCode);
        await Ui.RunOnUiAsync(() =>
        {
            Ui.Window.SetNavigationCollapsedForSelfTest(false);
            return Task.CompletedTask;
        });
        await Task.Delay(250);
        Assert.NotNull(await Ui.CaptureAsync("p2-060-session-before-freeze"));

        await Ui.RunOnUiAsync(() =>
        {
            var args = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.K,
                KeyModifiers = KeyModifiers.Control,
            };
            Ui.Window.RaiseEvent(args);
            return Task.CompletedTask;
        });
        await Task.Delay(200);
        Assert.True(
            await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SearchPopupVisible)),
            "the A6 search popup should open above the title bar before the session freeze");
        var principal = Ui.Composition.Sessions.Current.Principal!;

        await Ui.RunOnUiAsync(() =>
        {
            Ui.Composition.Sessions.Expire();
            return Task.CompletedTask;
        });
        await Task.Delay(300);

        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SessionMaskVisible)));
        Assert.False(
            await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SearchPopupVisible)),
            "freezing the session must dismiss the title-bar search popup before the mask takes over");
        Assert.Equal(1, Ui.Window.TabCount);
        Assert.Equal(1, Ui.Window.PageHostViewCount);
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.IsShellInteractionEnabled)));
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.PageHostVisible)),
            "the mounted protected page host must not render while the session mask is shown");
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.PageSurfaceVisible)),
            "the protected page surface must not render while the session mask is shown");
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.EmptyStateVisible)),
            "the welcome/empty content must not render while the session mask is shown");

        var hit = await Ui.RunOnUiAsync(() =>
        {
            var view = Ui.Window.GetMountedView(Main);
            Assert.NotNull(view);
            var center = view!.TranslatePoint(new Point(view.Bounds.Width / 2, view.Bounds.Height / 2), Ui.Window);
            Assert.NotNull(center);
            var target = Ui.Window.InputHitTest(center!.Value) as Visual;
            Assert.NotNull(target);
            var covered = target!.GetSelfAndVisualAncestors().Any(visual =>
                string.Equals(visual.Name, "SessionMask", StringComparison.Ordinal));
            return Task.FromResult(covered);
        });
        Assert.True(hit, "the protected page content was reachable through hit-testing");
        Assert.NotNull(await Ui.CaptureAsync("p2-060-session-mask"));

        var tabCountBefore = Ui.Window.TabCount;
        var handled = await Ui.RunOnUiAsync(() =>
        {
            var args = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.W,
                KeyModifiers = KeyModifiers.Control,
            };
            Ui.Window.RaiseEvent(args);
            return Task.FromResult(args.Handled);
        });
        Assert.True(handled);
        Assert.Equal(tabCountBefore, Ui.Window.TabCount);

        var activation = await Ui.RunOnUiAsync(() => Ui.Window.NavigateAsync(NavigationEntryKind.TabSelection, Main));
        Assert.False(activation.Succeeded);
        Assert.Equal(tabCountBefore, Ui.Window.TabCount);

        var reauthStarted = await Ui.RunOnUiAsync(() =>
            Task.FromResult(Ui.Composition.Sessions.BeginReauthentication()));
        Assert.True(reauthStarted);
        var wrong = principal with { SubjectId = "subject-neutral-wrong" };
        var rejected = await Ui.RunOnUiAsync(() =>
            Task.FromResult(Ui.Composition.Sessions.CompleteReauthentication(wrong)));
        Assert.NotEqual(HIS.Portal.Runtime.Sessions.ReauthenticationStatus.Completed, rejected.Status);
        await Task.Delay(250);
        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SessionMaskVisible)));
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.PageHostVisible)));

        var reauth = await Ui.RunOnUiAsync(() =>
            Task.FromResult(Ui.Composition.Sessions.CompleteReauthentication(principal)));
        Assert.Equal(HIS.Portal.Runtime.Sessions.ReauthenticationStatus.Completed, reauth.Status);
        await Task.Delay(350);
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SessionMaskVisible)));
        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.PageHostVisible)),
            "successful re-authentication must restore the mounted page host");
        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.PageSurfaceVisible)),
            "successful re-authentication must restore the page surface");
        Assert.NotNull(await Ui.CaptureAsync("p2-060-session-restored"));
    }



    [Fact]
    public async Task S4_UI_HostExitPromptIsCancelOnlyAndKeepsDraftTab()
    {
        await _fixture.ResetAsync();
        var opened = await Ui.RunOnUiAsync(() => Ui.Window.NavigateAsync(NavigationEntryKind.Menu, Main));
        Assert.True(opened.Succeeded, opened.ReasonCode);
        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(
            Ui.Window.OpenExitPromptForSelfTest())));
        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.CloseDialogVisible)));
        Assert.NotNull(await Ui.CaptureAsync("p2-060-host-exit-prompt"));
        Assert.Equal(1, Ui.Window.TabCount);

        await Ui.RunOnUiAsync(() =>
        {
            Ui.Window.CancelClosePromptForSelfTest();
            return Task.CompletedTask;
        });
        await Task.Delay(200);
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.CloseDialogVisible)));
        Assert.Equal(1, Ui.Window.TabCount);
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SessionMaskVisible)));
    }

    [Fact]
    public async Task S4_UI_FreezeClosesPreviewAndRestoresLegalFocus()
    {
        await _fixture.ResetAsync();
        var opened = await Ui.RunOnUiAsync(() => Ui.Window.NavigateAsync(NavigationEntryKind.Menu, Main));
        Assert.True(opened.Succeeded, opened.ReasonCode);
        await Ui.RunOnUiAsync(() =>
        {
            Ui.Window.SetNavigationCollapsedForSelfTest(false);
            return Task.CompletedTask;
        });
        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(
            Ui.Window.OpenDemoPreviewForSelfTest("notifications"))));
        Assert.NotNull(await Ui.CaptureAsync("p2-060-preview-before-freeze"));
        var principal = Ui.Composition.Sessions.Current.Principal!;

        await Ui.RunOnUiAsync(() =>
        {
            Ui.Composition.Sessions.Expire();
            return Task.CompletedTask;
        });
        await Task.Delay(300);

        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SessionMaskVisible)));
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.DemoPreviewVisible)));
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.PageHostVisible)));
        Assert.NotNull(await Ui.CaptureAsync("p2-060-preview-freeze-mask"));

        Assert.True(await Ui.RunOnUiAsync(() =>
            Task.FromResult(Ui.Composition.Sessions.BeginReauthentication())));
        var reauth = await Ui.RunOnUiAsync(() =>
            Task.FromResult(Ui.Composition.Sessions.CompleteReauthentication(principal)));
        Assert.Equal(HIS.Portal.Runtime.Sessions.ReauthenticationStatus.Completed, reauth.Status);
        await Task.Delay(300);

        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SessionMaskVisible)));
        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SessionFocusRestored)));
        Assert.NotEqual("DemoCloseButton", await Ui.RunOnUiAsync(
            () => Task.FromResult(Ui.Window.FocusedElementNameForSelfTest)));
    }

    [Fact]
    public async Task S4_UI_FreezeCancelsDirtyClosePromptWithoutSavingOrExiting()
    {
        await _fixture.ResetAsync();
        var opened = await Ui.RunOnUiAsync(() => Ui.Window.NavigateAsync(NavigationEntryKind.Menu, Main));
        Assert.True(opened.Succeeded, opened.ReasonCode);
        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(
            Ui.Window.OpenClosePromptForSelfTest())));
        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.CloseDialogVisible)));
        Assert.NotNull(await Ui.CaptureAsync("p2-060-dirty-close-before-freeze"));
        var principal = Ui.Composition.Sessions.Current.Principal!;

        await Ui.RunOnUiAsync(() =>
        {
            Ui.Composition.Sessions.Expire();
            return Task.CompletedTask;
        });
        await Task.Delay(300);

        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SessionMaskVisible)));
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.CloseDialogVisible)));
        Assert.Equal(1, Ui.Window.TabCount);
        Assert.NotNull(await Ui.CaptureAsync("p2-060-dirty-close-freeze-mask"));

        Assert.True(await Ui.RunOnUiAsync(() =>
            Task.FromResult(Ui.Composition.Sessions.BeginReauthentication())));
        var reauth = await Ui.RunOnUiAsync(() =>
            Task.FromResult(Ui.Composition.Sessions.CompleteReauthentication(principal)));
        Assert.Equal(HIS.Portal.Runtime.Sessions.ReauthenticationStatus.Completed, reauth.Status);
        await Task.Delay(300);
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SessionMaskVisible)));
        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.PageHostVisible)));
    }

    [Fact]
    public async Task S4_UI_UpdateShellDoesNotRevealEmptyStateUnderMask()
    {
        await _fixture.ResetAsync();
        var principal = Ui.Composition.Sessions.Current.Principal!;
        await Ui.RunOnUiAsync(() =>
        {
            Ui.Composition.Sessions.Expire();
            return Task.CompletedTask;
        });
        await Task.Delay(300);

        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SessionMaskVisible)));
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.EmptyStateVisible)));
        Assert.NotNull(await Ui.CaptureAsync("p2-060-empty-state-freeze-mask"));

        // Any shell refresh while frozen must preserve all three hidden content layers.
        await Ui.RunOnUiAsync(() =>
        {
            Ui.Window.SetNavigationCollapsedForSelfTest(true);
            return Task.CompletedTask;
        });
        await Task.Delay(200);
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.EmptyStateVisible)));
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.PageHostVisible)));

        Assert.True(await Ui.RunOnUiAsync(() =>
            Task.FromResult(Ui.Composition.Sessions.BeginReauthentication())));
        var reauth = await Ui.RunOnUiAsync(() =>
            Task.FromResult(Ui.Composition.Sessions.CompleteReauthentication(principal)));
        Assert.Equal(HIS.Portal.Runtime.Sessions.ReauthenticationStatus.Completed, reauth.Status);
        await Task.Delay(300);
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SessionMaskVisible)));
        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.EmptyStateVisible)));
        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SessionFocusRestored)));
    }

    [Fact]
    public async Task S4_UI_SealingForAnotherIdentity_HidesTabsAndRetainsTheMountedView_ThenRestores()
    {
        await _fixture.ResetAsync();
        var opened = await Ui.RunOnUiAsync(() => Ui.Window.NavigateAsync(NavigationEntryKind.Menu, Main));
        Assert.True(opened.Succeeded, opened.ReasonCode);
        Assert.Equal(1, Ui.Window.TabCount);

        var original = Ui.Composition.Sessions.Current.Principal!;
        var other = S4Harness.NeutralPrincipal() with
        {
            SubjectId = "subject-neutral-002",
            DisplayName = "另一个身份",
        };

        await Ui.RunOnUiAsync(() =>
        {
            Ui.Composition.Sessions.Expire();
            return Task.CompletedTask;
        });
        await Task.Delay(250);

        await Ui.RunOnUiAsync(() =>
        {
            Assert.True(Ui.Composition.Sessions.Seal());
            Ui.Composition.Sessions.Begin(other);
            return Task.CompletedTask;
        });
        await Task.Delay(400);

        Assert.Equal(0, Ui.Window.TabCount);
        Assert.Equal(1, Ui.Window.PageHostViewCount);
        Assert.Equal(0, await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.VisiblePageHostViewCount)));
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SessionMaskVisible)));
        Assert.NotNull(await Ui.CaptureAsync("p2-060-sealed-other-identity"));

        await Ui.RunOnUiAsync(() =>
        {
            Ui.Composition.Sessions.SignOut("switch-back");
            Ui.Composition.Sessions.Begin(original);
            return Task.CompletedTask;
        });
        await Task.Delay(400);

        Assert.Equal(1, Ui.Window.TabCount);
        Assert.Equal(1, Ui.Window.PageHostViewCount);
        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.VisiblePageHostViewCount)) >= 1);
        Assert.False(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SessionMaskVisible)));
    }

    /// <summary>
    /// R3-02: API, mouse selection, keyboard cycle and close-fallback all take the same activation
    /// entry. After a permission revocation each one is denied and leaves no active protected view;
    /// reopening the gate restores legal activation.
    /// </summary>
    [Fact]
    public async Task S4_R3_UI_AllActivationEntries_ReauthorizeAndLeaveNoProtectedView()
    {
        await _fixture.ResetAsync();
        var opened = await Ui.RunOnUiAsync(() => Ui.Window.NavigateAsync(NavigationEntryKind.Menu, Main));
        Assert.Equal(NavigationResult.Opened, opened.Result);
        var platform = await Ui.RunOnUiAsync(() => Ui.Window.OpenWorkspaceAsync());
        Assert.NotNull(platform);

        await Ui.RunOnUiAsync(() =>
        {
            Ui.Composition.Leases.CloseGate(S3Lab.PluginId, "r3-ui-permission", "permission-revoked");
            return Task.CompletedTask;
        });

        // API entry.
        Assert.False(await Ui.RunOnUiAsync(() => Ui.Window.ActivatePageAsync(Main)));
        Assert.NotEqual(Main, await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.ActivePageKey)));

        // Mouse/tab-selection entry (same SelectionChanged handler).
        Assert.True(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.SelectTab(Main))));
        await Task.Delay(200);
        Assert.NotEqual(Main, await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.ActivePageKey)));

        // Keyboard entry: make the platform page active, then cycle to the denied plugin page.
        Assert.True(await Ui.RunOnUiAsync(() => Ui.Window.ActivatePageAsync(platform.Key)));
        await Ui.RunOnUiAsync(() => { Ui.Window.CycleTabsForTest(); return Task.CompletedTask; });
        await Task.Delay(250);
        Assert.NotEqual(Main, await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.ActivePageKey)));

        // Close-fallback entry: closing the active platform page falls back to the denied plugin page.
        Assert.True(await Ui.RunOnUiAsync(() => Ui.Window.ActivatePageAsync(platform.Key)));
        Assert.True(await Ui.RunOnUiAsync(() => Ui.Window.ClosePageAsync(platform)));
        await Task.Delay(200);
        Assert.Null(await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.ActivePageKey)));

        // Legal activation still works after the gate is reopened.
        await Ui.RunOnUiAsync(() =>
        {
            Ui.Composition.Leases.OpenGate(S3Lab.PluginId, "r3-ui-permission");
            return Task.CompletedTask;
        });
        Assert.True(await Ui.RunOnUiAsync(() => Ui.Window.ActivatePageAsync(Main)));
        Assert.Equal(Main, await Ui.RunOnUiAsync(() => Task.FromResult(Ui.Window.ActivePageKey)));
    }
}
