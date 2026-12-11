using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using HIS.Portal.Host.Navigation;
using HIS.Portal.Host.Routing;
using HIS.Portal.SDK.Routing;
using HIS.Portal.Shared;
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
    public async Task S1_UI_FontWiringUsesPortalFamiliesForPlainTextAndKeepsDisplayMonoIcon()
    {
        await _fixture.ResetAsync();
        await Task.Delay(300);

        var abMode = Environment.GetEnvironmentVariable("HIS_PORTAL_FONT_AB")?.Trim().ToLowerInvariant() ?? "default";
        var report = await Ui.RunOnUiAsync(async () =>
        {
            var window = Ui.Window;
            ApplyTextAb(window, abMode);
            var titleBar = window.FindControl<Control>("TitleBarRoot");
            var navHost = window.FindControl<Control>("NavHost");
            var emptyState = window.FindControl<Control>("EmptyState");
            var quickEntry = window.FindControl<Control>("QuickEntryButton");
            static TextBlock? FirstText(IEnumerable<TextBlock>? blocks, string text) =>
                blocks?.FirstOrDefault(block => block.Text == text);
            var titleBlocks = titleBar?.GetVisualDescendants().OfType<TextBlock>().ToArray();
            var navBlocks = navHost?.GetVisualDescendants().OfType<TextBlock>().ToArray();
            var welcomeBlocks = emptyState?.GetVisualDescendants().OfType<TextBlock>().ToArray();
            var keycap = titleBlocks?.FirstOrDefault(block => block.Text == "Ctrl"
                && block.GetVisualAncestors().OfType<Border>().Any(border => border.Classes.Contains("Keycap")));
            var icon = titleBlocks?.FirstOrDefault(block => block.Classes.Contains("Icon12"));

            var controls = new List<(string Name, Control Control)>();
            void Add(string name, Control? control)
            {
                if (control is not null)
                    controls.Add((name, control));
            }

            Add("title-product", FirstText(titleBlocks, "AvaClient 门户"));
            Add("nav-group", FirstText(navBlocks, "页面导航"));
            Add("nav-item", FirstText(navBlocks, "平台工作区"));
            Add("welcome-h1", welcomeBlocks?.FirstOrDefault(block => block.Classes.Contains("H1Large")));
            Add("welcome-body", welcomeBlocks?.FirstOrDefault(block => (block.Text ?? string.Empty).StartsWith("平台工作区、页面标签", StringComparison.Ordinal)));
            Add("readiness-title", FirstText(welcomeBlocks, "平台就绪度"));
            Add("real-card-title", welcomeBlocks?.FirstOrDefault(block => block.Classes.Contains("CardTitle")));
            Add("synthetic-card-title", welcomeBlocks?.FirstOrDefault(block => block.Classes.Contains("CardTitleSmall")));
            Add("section-title", FirstText(welcomeBlocks, "开始使用"));
            Add("card-body", welcomeBlocks?.FirstOrDefault(block => (block.Text ?? string.Empty).StartsWith("了解导航", StringComparison.Ordinal)));
            Add("small-caption", FirstText(welcomeBlocks, "重复打开将激活已有标签"));
            var primaryButton = window.FindControl<Button>("WelcomeWorkspaceButton")
                ?? window.GetVisualDescendants().OfType<Button>()
                    .FirstOrDefault(button => button.Classes.Contains("PrimaryButton")
                                              && button.IsEffectivelyVisible);
            Add("clock-mono", window.FindControl<TextBlock>("HeaderClockText"));
            Add("date-caption", window.FindControl<TextBlock>("HeaderDateText"));
            Add("keycap-ctrl", keycap);
            Add("icon-search", icon);
            Add("button-text", FirstText(quickEntry?.GetVisualDescendants().OfType<TextBlock>(), "快捷入口"));
            Add("quick-entry-text", FirstText(titleBlocks, "快捷入口"));
            Add("notification-text", FirstText(titleBlocks, "通知"));
            Add("identity-button-text", FirstText(titleBlocks, "示例用户"));

            // The search TextBox lives in the real flyout: open it, type mixed text, let the
            // inner TextPresenter lay out, then probe its actual GlyphRuns before closing it.
            Ui.Window.OpenSearchForSelfTest();
            await Task.Delay(300);
            var searchBox = window.FindControl<TextBox>("GlobalSearchBox")
                ?? window.GetVisualDescendants().OfType<TextBox>()
                    .FirstOrDefault(box => box.Name == "GlobalSearchBox");
            if (searchBox is not null)
            {
                searchBox.Text = "门户 页面 Ava 0123";
                searchBox.CaretIndex = searchBox.Text.Length;
                searchBox.Focus();
                await Task.Delay(250);
                Add("textbox-search", searchBox);
            }
            else
            {
                throw new InvalidOperationException("GlobalSearchBox was not found after opening the real search flyout.");
            }

            var probe = PortalFontProbe.Inspect(window, controls.ToArray());
            if (primaryButton is not null)
            {
                probe = probe with
                {
                    Controls = probe.Controls
                        .Append(PortalFontProbe.InspectButton(primaryButton, "primary-button-text"))
                        .ToList()
                };
            }
            if (searchBox is not null)
                searchBox.Text = string.Empty;
            Ui.Window.CloseSearchForSelfTest();
            return probe;
        });

        var lab = await S3Lab.GetAsync();
        await File.WriteAllTextAsync(
            Path.Combine(lab.EvidenceDirectory, "font-host.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        var screenshot = await Ui.CaptureAsync("font-host-after");
        Assert.NotNull(screenshot);
        await WriteFontProcessEvidence(lab.EvidenceDirectory, Ui.Window, abMode, screenshot);
        if (int.TryParse(Environment.GetEnvironmentVariable("HIS_PORTAL_FONT_HOLD_MS"), out var holdMs) && holdMs > 0)
            await Task.Delay(holdMs);

        var plain = report.Controls.Single(control => control.Name == "title-product");
        Assert.Contains("Segoe UI Variable Text", plain.FontFamily, StringComparison.Ordinal);
        Assert.Equal("Segoe UI Variable Text", plain.FontFamily);
        var yaHeiAvailability = report.FamilyAvailability.Single(entry => entry.Family == "Microsoft YaHei UI");
        Assert.True(yaHeiAvailability.Available, "Microsoft YaHei UI must be available for CJK fallback.");
        var visibleChineseRuns = plain.VisibleRuns
            .Where(run => run.Text.Any(character => character is >= '\u4E00' and <= '\u9FFF'))
            .ToArray();
        Assert.NotEmpty(visibleChineseRuns);
        Assert.All(
            visibleChineseRuns,
            run => Assert.True(
                run.FamilyName.Contains("YaHei", StringComparison.Ordinal)
                || (run.TypographicFamilyName?.Contains("YaHei", StringComparison.Ordinal) ?? false),
                $"title-product visible Chinese run '{run.Text}' resolved to '{run.FamilyName}' ({run.TypographicFamilyName}), expected Microsoft YaHei UI."));
        Assert.DoesNotContain("Inter", plain.FontFamily, StringComparison.Ordinal);
        Assert.Equal(13, plain.FontSize);
        Assert.Equal("DemiBold", plain.FontWeight);
        Assert.Equal("wght=600", plain.FontVariations);
        Assert.Contains(
            plain.StandardRuns,
            run => run.Text.Contains('A', StringComparison.Ordinal)
                   && run.FamilyName.Contains("Segoe UI Variable", StringComparison.Ordinal)
                   && run.Simulations == "None");
        AssertChineseUsesYaHei(plain, "title-product");

        var navGroup = report.Controls.Single(control => control.Name == "nav-group");
        Assert.Equal("Segoe UI Variable Text", navGroup.FontFamily);
        Assert.Equal(12, navGroup.FontSize);
        Assert.Equal("DemiBold", navGroup.FontWeight);
        Assert.Equal("wght=600", navGroup.FontVariations);
        Assert.Contains(
            navGroup.StandardRuns,
            run => run.Text.Contains('A', StringComparison.Ordinal)
                   && (run.FamilyName.Contains("Segoe UI Variable", StringComparison.Ordinal)
                       || run.FamilyName.Contains("Segoe UI Semibold", StringComparison.Ordinal))
                   && run.Simulations == "None");
        AssertChineseUsesYaHei(navGroup, "nav-group");
        var navItem = report.Controls.Single(control => control.Name == "nav-item");
        Assert.Equal("Segoe UI Variable Text", navItem.FontFamily);
        Assert.Equal(13, navItem.FontSize);
        Assert.Equal("Normal", navItem.FontWeight);
        Assert.Equal("wght=400", navItem.FontVariations);
        Assert.Contains(
            navItem.StandardRuns,
            run => run.Text.Contains('A', StringComparison.Ordinal)
                   && run.FamilyName.Contains("Segoe UI Variable", StringComparison.Ordinal));
        AssertChineseUsesYaHei(navItem, "nav-item");

        var h1 = report.Controls.Single(control => control.Name == "welcome-h1");
        Assert.Contains("Segoe UI Variable Display", h1.FontFamily, StringComparison.Ordinal);
        Assert.Equal(20, h1.FontSize);
        Assert.Equal("DemiBold", h1.FontWeight);
        Assert.Equal(28, h1.LineHeight);
        Assert.Equal(0.2, h1.LetterSpacing);
        Assert.Equal("opsz=36,wght=600", h1.FontVariations);
        Assert.Equal("Unspecified", h1.TextRenderingMode);
        Assert.True(h1.LayoutWidth > 0);
        Assert.True(h1.LayoutHeight > 0);
        Assert.Contains(
            h1.StandardRuns,
            run => run.Text.Contains('A', StringComparison.Ordinal)
                   && run.FamilyName.Contains("Segoe UI Variable", StringComparison.Ordinal)
                   && run.Simulations == "None");
        AssertChineseUsesYaHei(h1, "welcome-h1");

        var primary = report.Controls.Single(control => control.Name == "primary-button-text");
        Assert.Equal(13, primary.FontSize);
        Assert.Equal("Normal", primary.FontWeight);
        Assert.Equal(18.85, primary.LineHeight);
        Assert.True(primary.LayoutHeight > 0);
        Assert.Contains(
            primary.VisibleRuns,
            run => run.Text.Any(character => character is >= '\u4E00' and <= '\u9FFF')
                   && run.Weight == "Normal");

        var cardTitle = report.Controls.Single(control => control.Name == "real-card-title");
        Assert.Equal(14, cardTitle.FontSize);
        Assert.Equal("Bold", cardTitle.FontWeight);
        Assert.Equal(20.3, cardTitle.LineHeight);
        Assert.Contains(
            cardTitle.VisibleRuns,
            run => run.Text.Any(character => character is >= '\u4E00' and <= '\u9FFF')
                   && run.Weight == "Bold");

        var syntheticTitle = report.Controls.Single(control => control.Name == "synthetic-card-title");
        Assert.Equal(13, syntheticTitle.FontSize);
        Assert.Equal("Bold", syntheticTitle.FontWeight);
        Assert.Equal(18.85, syntheticTitle.LineHeight);

        var readiness = report.Controls.Single(control => control.Name == "readiness-title");
        Assert.Equal(12, readiness.FontSize);
        Assert.Equal("Bold", readiness.FontWeight);
        Assert.Equal(17.4, readiness.LineHeight);

        var sectionTitle = report.Controls.Single(control => control.Name == "section-title");
        Assert.Equal(13, sectionTitle.FontSize);
        Assert.Equal("DemiBold", sectionTitle.FontWeight);
        Assert.Equal(18.85, sectionTitle.LineHeight);

        var welcomeBody = report.Controls.Single(control => control.Name == "welcome-body");
        Assert.Equal(13, welcomeBody.FontSize);
        Assert.Equal(18.85, welcomeBody.LineHeight);
        Assert.NotNull(h1.Left);
        Assert.NotNull(welcomeBody.Left);
        Assert.InRange(Math.Abs(h1.Left.Value - welcomeBody.Left.Value), 0, 1.0);

        var cardBody = report.Controls.Single(control => control.Name == "card-body");
        Assert.Equal(12, cardBody.FontSize);
        Assert.Equal(17.4, cardBody.LineHeight);
        Assert.True(cardBody.LayoutHeight > 0);

        var smallCaption = report.Controls.Single(control => control.Name == "small-caption");
        Assert.Equal(11, smallCaption.FontSize);
        Assert.Equal(15.95, smallCaption.LineHeight);

        Assert.Equal(17.4, report.Controls.Single(control => control.Name == "nav-group").LineHeight);

        var clock = report.Controls.Single(control => control.Name == "clock-mono");
        Assert.Contains("Cascadia Mono SemiBold", clock.FontFamily, StringComparison.Ordinal);
        Assert.DoesNotContain("Fira", clock.FontFamily, StringComparison.Ordinal);
        var clockRun = clock.VisibleRuns.FirstOrDefault(run => run.Text.Any(char.IsDigit));
        Assert.NotNull(clockRun);
        Assert.Equal("DemiBold", clockRun.Weight);
        Assert.False(clockRun.SimulatedBold);
        Assert.Equal("Cascadia Mono SemiBold", clockRun.FamilyName);
        Assert.Equal("Cascadia Mono", clockRun.TypographicFamilyName);
        Assert.Equal("DemiBold", clock.StandardRuns.First(run => run.Text.Contains('0')).Weight);

        var keycap = report.Controls.Single(control => control.Name == "keycap-ctrl");
        Assert.Contains("Cascadia Mono", keycap.FontFamily, StringComparison.Ordinal);
        Assert.Equal(11, keycap.FontSize);
        Assert.Equal(16, keycap.LineHeight);
        var keycapRun = keycap.VisibleRuns.First(run => run.Text.Contains("Ctrl", StringComparison.Ordinal));
        Assert.Equal("Normal", keycapRun.Weight);
        Assert.False(keycapRun.SimulatedBold);
        Assert.Equal("Cascadia Mono", keycapRun.FamilyName);

        var icon = report.Controls.Single(control => control.Name == "icon-search");
        Assert.Contains("Segoe Fluent Icons", icon.FontFamily, StringComparison.Ordinal);
        Assert.Equal("Unspecified", icon.TextRenderingMode);
        Assert.Contains(
            icon.VisibleRuns,
            run => run.FamilyName.Contains("Segoe Fluent Icons", StringComparison.Ordinal));

        Assert.Equal(18.85, plain.LineHeight);

        foreach (var (name, expectedSize, expectedLineHeight, expectedWeight) in new[]
                 {
                     ("quick-entry-text", 12d, 17.4d, "Normal"),
                     ("notification-text", 12d, 17.4d, "Normal"),
                     ("identity-button-text", 12d, 17.4d, "Normal")
                 })
        {
            var item = report.Controls.Single(control => control.Name == name);
            Assert.Equal(expectedSize, item.FontSize);
            Assert.Equal(expectedLineHeight, item.LineHeight);
            Assert.Equal(expectedWeight, item.FontWeight);
            AssertChineseUsesYaHei(item, name);
            Assert.Contains(
                item.VisibleRuns,
                run => run.Text.Any(character => character is >= '\u4E00' and <= '\u9FFF')
                       && run.Weight == "Normal"
                       && run.FamilyName.Contains("YaHei", StringComparison.Ordinal));
        }

        Assert.NotNull(report.Controls.Single(control => control.Name == "identity-button-text").ButtonAncestor);

        var textBox = report.Controls.Single(control => control.Name == "textbox-search");
        Assert.Equal(12, textBox.FontSize);
        Assert.Equal(17.4, textBox.LineHeight);
        Assert.NotEmpty(textBox.VisibleRuns);
        Assert.Contains(
            textBox.VisibleRuns,
            run => run.Text.Any(character => character is >= '\u4E00' and <= '\u9FFF')
                   && run.FamilyName.Contains("YaHei", StringComparison.Ordinal));
        Assert.Contains(
            textBox.VisibleRuns,
            run => run.Text.Any(char.IsAsciiLetter)
                   && run.FamilyName.Contains("Segoe UI Variable", StringComparison.Ordinal)
                   && run.Weight == "Normal");
        Assert.Contains(
            textBox.VisibleRuns,
            run => run.Text.Any(char.IsDigit)
                   && run.FamilyName.Contains("Segoe UI Variable", StringComparison.Ordinal)
                   && run.Weight == "Normal");

        // The original design stack still resolves Cascadia Mono at 400/600/700 to its Regular
        // face with no simulation; this is the defect the embedded static SemiBold replaces.
        var mono400 = report.MonoStackProbes.Single(probe => probe.RequestedWeight == "Normal");
        var mono600 = report.MonoStackProbes.Single(probe => probe.RequestedWeight == "DemiBold");
        var mono700 = report.MonoStackProbes.Single(probe => probe.RequestedWeight == "Bold");
        foreach (var probe in new[] { mono400, mono600, mono700 })
        {
            Assert.Equal("Cascadia Mono", probe.GlyphFamily);
            Assert.Equal("Normal", probe.GlyphWeight);
            Assert.Equal("None", probe.Simulations);
            Assert.Equal("Cascadia Mono", probe.DigitFamily);
            Assert.Equal("Normal", probe.DigitWeight);
            Assert.Equal("None", probe.DigitSimulations);
            Assert.True(probe.Width > 0);
        }

        Assert.Equal(
            "8e04c1b811913a20773a3761d8994f15efe3029509c8d0556d74ae989558146d",
            PortalFontProbe.HashAsset(new Uri("avares://HIS.Portal.Host/Assets/Fonts/CascadiaMono-SemiBold.ttf")));

        // Variable Text/Display themselves cannot provide a real or simulated 600 face here; the
        // complete Portal stack therefore resolves to the Segoe UI family's real DemiBold face.
        var variableText600 = report.FaceProbes.Single(
            face => face.RequestedFamily == "Segoe UI Variable Text" && face.RequestedWeight == "DemiBold");
        Assert.Equal("Normal", variableText600.ActualWeight);
        Assert.Equal("None", variableText600.Simulations);
        var variableDisplay600 = report.FaceProbes.Single(
            face => face.RequestedFamily == "Segoe UI Variable Display" && face.RequestedWeight == "DemiBold");
        Assert.Equal("Normal", variableDisplay600.ActualWeight);
        Assert.Equal("None", variableDisplay600.Simulations);
        var cascadia600 = report.FaceProbes.Single(
            face => face.RequestedFamily == "Cascadia Mono" && face.RequestedWeight == "DemiBold");
        Assert.Equal("Normal", cascadia600.ActualWeight);
        Assert.Equal("None", cascadia600.Simulations);
        var fullStack600 = report.CompositeProbes.Single(
            probe => probe.FamilyList.StartsWith("Segoe UI Variable Text, Segoe UI Variable", StringComparison.Ordinal)
                     && probe.RequestedWeight == "DemiBold");
        Assert.Equal("DemiBold", fullStack600.LatinLayoutWeight);
        Assert.Equal("Segoe UI", fullStack600.GlyphTypographicFamily);
        Assert.Equal("None", fullStack600.LatinLayoutSimulations);

        foreach (var family in new[]
                 {
                     "Segoe UI Variable Text", "Segoe UI Variable Text Regular",
                     "Segoe UI Variable Text Semibold", "Segoe UI Variable Display",
                     "Segoe UI Variable Display Regular", "Segoe UI Variable Display Semibold"
                 })
        {
            var face = report.FaceProbes.Single(
                item => item.RequestedFamily == family && item.RequestedWeight == "DemiBold");
            Assert.Equal("Normal", face.ActualWeight);
            Assert.Equal("None", face.Simulations);
            Assert.Equal("Normal", face.LayoutWeight);
        }
        Assert.Equal("DemiBold", report.FaceProbes.Single(
            item => item.RequestedFamily == "Segoe UI Semibold" && item.RequestedWeight == "DemiBold").ActualWeight);
    }

    private static void ApplyTextAb(Window window, string mode)
    {
        if (mode == "default")
            return;

        foreach (var control in window.GetVisualDescendants().OfType<Control>())
        {
            switch (mode)
            {
                case "antialias":
                    TextOptions.SetTextRenderingMode(control, TextRenderingMode.Antialias);
                    break;
                case "antialias-none":
                    TextOptions.SetTextRenderingMode(control, TextRenderingMode.Antialias);
                    TextOptions.SetTextHintingMode(control, TextHintingMode.None);
                    break;
                case "antialias-light":
                    TextOptions.SetTextRenderingMode(control, TextRenderingMode.Antialias);
                    TextOptions.SetTextHintingMode(control, TextHintingMode.Light);
                    break;
                case "subpixel-aligned":
                    TextOptions.SetTextRenderingMode(control, TextRenderingMode.SubpixelAntialias);
                    TextOptions.SetBaselinePixelAlignment(control, BaselinePixelAlignment.Aligned);
                    break;
            }
        }
    }

    private static async Task WriteFontProcessEvidence(
        string directory,
        Window window,
        string abMode,
        string screenshotPath)
    {
        var process = Process.GetCurrentProcess();
        var hostAssembly = typeof(HIS.Portal.Host.Shell.HostShellWindow).Assembly;
        var handle = window.TryGetPlatformHandle()?.Handle.ToInt64() ?? 0;
        var screen = window.Screens.ScreenFromWindow(window);
        static string Hash(string path)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        var evidence = new
        {
            commit = Environment.GetEnvironmentVariable("HIS_PORTAL_GIT_COMMIT") ?? "unknown",
            pid = process.Id,
            processPath = Environment.ProcessPath,
            hostAssemblyPath = hostAssembly.Location,
            hostAssemblySha256 = Hash(hostAssembly.Location),
            windowHandle = handle,
            clientWidth = window.ClientSize.Width,
            clientHeight = window.ClientSize.Height,
            renderScaling = window.RenderScaling,
            screenScaling = screen?.Scaling,
            abMode,
            textRenderingMode = TextOptions.GetTextRenderingMode(window).ToString(),
            textHintingMode = TextOptions.GetTextHintingMode(window).ToString(),
            baselinePixelAlignment = TextOptions.GetBaselinePixelAlignment(window).ToString(),
            screenshotPath,
            screenshotSha256 = Hash(screenshotPath),
            os = Environment.OSVersion.VersionString,
            capturedAtUtc = DateTimeOffset.UtcNow
        };
        await File.WriteAllTextAsync(
            Path.Combine(directory, "font-host-process.json"),
            JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void AssertChineseUsesYaHei(PortalFontControlInfo control, string label)
    {
        var chineseRuns = control.VisibleRuns
            .Concat(control.StandardRuns)
            .Where(run => run.Text.Any(character => character is >= '\u4E00' and <= '\u9FFF'))
            .ToArray();
        Assert.True(chineseRuns.Length > 0, $"{label}: no shaped Chinese run was produced.");
        Assert.All(
            chineseRuns,
            run => Assert.True(
                run.FamilyName.Contains("YaHei", StringComparison.Ordinal)
                || (run.TypographicFamilyName?.Contains("YaHei", StringComparison.Ordinal) ?? false),
                $"{label}: Chinese run '{run.Text}' resolved to '{run.FamilyName}' ({run.TypographicFamilyName}), expected Microsoft YaHei UI."));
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
