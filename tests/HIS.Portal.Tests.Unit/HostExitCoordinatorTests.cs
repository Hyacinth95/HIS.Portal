using HIS.Portal.Host.Navigation;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Tests.Unit;

public class HostExitCoordinatorTests
{
    [Fact]
    public async Task CancelOnLaterPage_KeepsEarlierDraftUntouched()
    {
        var tabs = new HostTabManager();
        var first = new ExitFakePage("one") { EditState = PageEditState.Dirty };
        var second = new ExitFakePage("two") { EditState = PageEditState.Dirty };
        await tabs.OpenAsync(first);
        await tabs.OpenAsync(second);
        var coordinator = new HostExitCoordinator(tabs)
        {
            ClosePrompt = (page, forExit) => Task.FromResult(
                ReferenceEquals(page, first) ? CloseDecision.Discard : CloseDecision.Cancel),
        };

        var approved = await coordinator.ConfirmAndReleaseAllPagesAsync();

        Assert.False(approved);
        Assert.Equal(0, first.DiscardCount);
        Assert.Equal(0, second.DiscardCount);
        Assert.Equal(0, first.ReleaseCount);
        Assert.Equal(0, second.ReleaseCount);
        Assert.Equal(2, tabs.Documents.Count);
        Assert.True(first.HasUnsavedChanges);
        Assert.True(second.HasUnsavedChanges);
    }

    [Fact]
    public async Task SaveFailureOnLaterPage_DoesNotReleaseAnyPage()
    {
        var tabs = new HostTabManager();
        var first = new ExitFakePage("one") { EditState = PageEditState.Dirty };
        var second = new ExitFakePage("two")
        {
            EditState = PageEditState.Dirty,
            SaveSucceeds = false,
        };
        await tabs.OpenAsync(first);
        await tabs.OpenAsync(second);
        var coordinator = new HostExitCoordinator(tabs)
        {
            ClosePrompt = (_, _) => Task.FromResult(CloseDecision.Save),
        };

        var approved = await coordinator.ConfirmAndReleaseAllPagesAsync();

        Assert.False(approved);
        Assert.Equal(1, first.SaveCount);
        Assert.Equal(1, second.SaveCount);
        Assert.Equal(0, first.ReleaseCount);
        Assert.Equal(0, second.ReleaseCount);
        Assert.Equal(2, tabs.Documents.Count);
        Assert.Equal(PageEditState.SaveFailed, second.EditState);
    }

    [Fact]
    public async Task AllCleanPages_AreReleasedWithoutPrompt()
    {
        var tabs = new HostTabManager();
        var first = new ExitFakePage("one");
        var second = new ExitFakePage("two");
        await tabs.OpenAsync(first);
        await tabs.OpenAsync(second);
        var prompted = false;
        var coordinator = new HostExitCoordinator(tabs)
        {
            ClosePrompt = (_, _) =>
            {
                prompted = true;
                return Task.FromResult(CloseDecision.Cancel);
            },
        };

        var approved = await coordinator.ConfirmAndReleaseAllPagesAsync();

        Assert.True(approved);
        Assert.False(prompted);
        Assert.Empty(tabs.Documents);
        Assert.Equal(1, first.ReleaseCount);
        Assert.Equal(1, second.ReleaseCount);
    }

    [Fact]
    public async Task DiscardDecision_ReleasesAllPages()
    {
        var tabs = new HostTabManager();
        var page = new ExitFakePage("one") { EditState = PageEditState.Dirty };
        await tabs.OpenAsync(page);
        var exitFlag = false;
        var coordinator = new HostExitCoordinator(tabs)
        {
            ClosePrompt = (_, forExit) =>
            {
                exitFlag = forExit;
                return Task.FromResult(CloseDecision.Discard);
            },
        };

        var approved = await coordinator.ConfirmAndReleaseAllPagesAsync();

        Assert.True(approved);
        Assert.True(exitFlag);
        Assert.Equal(1, page.DiscardCount);
        Assert.Equal(1, page.ReleaseCount);
        Assert.Empty(tabs.Documents);
    }

    [Fact]
    public async Task NonClosableDirtyShellPage_IsPromptedAndReleasedOnExit()
    {
        var tabs = new HostTabManager();
        var page = new ExitFakePage("workspace", canClose: false) { EditState = PageEditState.Dirty };
        await tabs.OpenAsync(page);
        var prompted = false;
        var coordinator = new HostExitCoordinator(tabs)
        {
            ClosePrompt = (_, _) =>
            {
                prompted = true;
                return Task.FromResult(CloseDecision.Discard);
            },
        };

        var approved = await coordinator.ConfirmAndReleaseAllPagesAsync();

        Assert.True(approved);
        Assert.True(prompted);
        Assert.Equal(1, page.ReleaseCount);
        Assert.Empty(tabs.Documents);
    }

    [Fact]
    public async Task NonClosableDirtyPage_CancelLeavesEverythingOpen()
    {
        var tabs = new HostTabManager();
        var page = new ExitFakePage("workspace", canClose: false) { EditState = PageEditState.Dirty };
        await tabs.OpenAsync(page);
        var coordinator = new HostExitCoordinator(tabs)
        {
            ClosePrompt = (_, _) => Task.FromResult(CloseDecision.Cancel),
        };

        var approved = await coordinator.ConfirmAndReleaseAllPagesAsync();

        Assert.False(approved);
        Assert.Single(tabs.Documents);
        Assert.Equal(0, page.ReleaseCount);
        Assert.True(page.HasUnsavedChanges);
        Assert.False(tabs.IsExitInProgress);
    }

    [Fact]
    public async Task SaveClaimsSuccessButStaysDirty_AbortsWithoutRelease()
    {
        var tabs = new HostTabManager();
        var page = new ExitFakePage("dirty-save") { EditState = PageEditState.Dirty };
        await tabs.OpenAsync(page);
        page.LeaveDirtyAfterSave = true;
        var coordinator = new HostExitCoordinator(tabs)
        {
            ClosePrompt = (_, _) => Task.FromResult(CloseDecision.Save),
        };

        var approved = await coordinator.ConfirmAndReleaseAllPagesAsync();

        Assert.False(approved);
        Assert.Equal(1, page.SaveCount);
        Assert.Equal(0, page.ReleaseCount);
        Assert.Single(tabs.Documents);
        Assert.True(page.HasUnsavedChanges);
    }

    [Fact]
    public async Task EditAfterDiscardDecision_AbortsWithoutDiscardOrRelease()
    {
        var tabs = new HostTabManager();
        var page = new ExitFakePage("edited") { EditState = PageEditState.Dirty };
        await tabs.OpenAsync(page);
        var coordinator = new HostExitCoordinator(tabs)
        {
            ClosePrompt = (_, _) =>
            {
                page.MarkEdited();
                return Task.FromResult(CloseDecision.Discard);
            },
        };

        var approved = await coordinator.ConfirmAndReleaseAllPagesAsync();

        Assert.False(approved);
        Assert.Equal(0, page.DiscardCount);
        Assert.Equal(0, page.ReleaseCount);
        Assert.Single(tabs.Documents);
    }

    [Fact]
    public async Task EditDuringAnotherPagesDiscard_AbortsBeforeDiscardingEditedPage()
    {
        var tabs = new HostTabManager();
        var first = new ExitFakePage("first") { EditState = PageEditState.Dirty };
        var second = new ExitFakePage("second") { EditState = PageEditState.Dirty };
        await tabs.OpenAsync(first);
        await tabs.OpenAsync(second);

        first.DiscardGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.DiscardEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new HostExitCoordinator(tabs)
        {
            ClosePrompt = (_, _) => Task.FromResult(CloseDecision.Discard),
        };

        var exitTask = coordinator.ConfirmAndReleaseAllPagesAsync();
        await first.DiscardEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // A's DiscardAsync is suspended here. B is edited after both decisions were collected.
        second.MarkEdited();
        first.DiscardGate.SetResult();
        var approved = await exitTask;

        Assert.False(approved);
        Assert.Equal(1, first.DiscardCount);
        Assert.Equal(0, second.DiscardCount);
        Assert.Equal(0, first.ReleaseCount);
        Assert.Equal(0, second.ReleaseCount);
        Assert.Equal(2, tabs.Documents.Count);
        Assert.True(second.HasUnsavedChanges);
        Assert.False(tabs.IsExitInProgress);
    }

    [Fact]
    public async Task BeginExit_DuringPendingSingleClose_IsRejected()
    {
        var tabs = new HostTabManager();
        var page = new ExitFakePage("pending") { EditState = PageEditState.Dirty };
        await tabs.OpenAsync(page);
        var prompt = new TaskCompletionSource<CloseDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        tabs.ClosePrompt = _ => prompt.Task;
        var closeTask = tabs.TryCloseAsync(page);
        await Task.Delay(50);

        var coordinator = new HostExitCoordinator(tabs);
        Assert.False(await coordinator.ConfirmAndReleaseAllPagesAsync());
        Assert.Equal(0, page.ReleaseCount);

        prompt.SetResult(CloseDecision.Cancel);
        Assert.False(await closeTask);
        Assert.False(tabs.IsExitInProgress);
    }

    [Fact]
    public async Task OpeningPageDuringExitPrompt_IsBlockedByExitGate()
    {
        var tabs = new HostTabManager();
        var page = new ExitFakePage("original") { EditState = PageEditState.Dirty };
        var newcomer = new ExitFakePage("newcomer");
        await tabs.OpenAsync(page);
        HostPageOpenResult openResult = HostPageOpenResult.Activated;
        var coordinator = new HostExitCoordinator(tabs)
        {
            ClosePrompt = async (_, _) =>
            {
                openResult = await tabs.OpenAsync(newcomer);
                return CloseDecision.Discard;
            },
        };

        var approved = await coordinator.ConfirmAndReleaseAllPagesAsync();

        Assert.True(approved);
        Assert.Equal(HostPageOpenResult.Busy, openResult);
        Assert.Equal(0, newcomer.ReleaseCount);
        Assert.Empty(tabs.Documents);
    }

    [Fact]
    public async Task CancelExit_RestoresEntryPoint()
    {
        var tabs = new HostTabManager();
        var page = new ExitFakePage("cancel") { EditState = PageEditState.Dirty };
        var afterCancel = new ExitFakePage("after-cancel");
        await tabs.OpenAsync(page);
        var coordinator = new HostExitCoordinator(tabs)
        {
            ClosePrompt = (_, _) => Task.FromResult(CloseDecision.Cancel),
        };

        Assert.False(await coordinator.ConfirmAndReleaseAllPagesAsync());
        Assert.False(tabs.IsExitInProgress);
        Assert.Equal(HostPageOpenResult.Opened, await tabs.OpenAsync(afterCancel));
        Assert.Equal(2, tabs.Documents.Count);
    }

    private sealed class ExitFakePage : IHostPage
    {
        public ExitFakePage(string routeId, bool canClose = true)
        {
            Key = PageKey.Create("host", routeId);
            CanClose = canClose;
        }

        public PageKey Key { get; }

        public string Title => Key.ToString();

        public bool CanClose { get; }

        public PageEditState EditState { get; set; } = PageEditState.Clean;

        public bool HasUnsavedChanges =>
            EditState is PageEditState.Dirty or PageEditState.Saving or PageEditState.SaveFailed;

        public bool SaveSucceeds { get; set; } = true;

        public bool LeaveDirtyAfterSave { get; set; }

        public TaskCompletionSource? DiscardGate { get; set; }

        public TaskCompletionSource? DiscardEntered { get; set; }

        public int SaveCount { get; private set; }

        public int DiscardCount { get; private set; }

        public int ReleaseCount { get; private set; }

        public event EventHandler? StateChanged;

        public void MarkEdited()
        {
            EditState = PageEditState.Dirty;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public ValueTask OnActivatedAsync(CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask OnDeactivatedAsync(CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask<bool> SaveAsync(CancellationToken ct)
        {
            SaveCount++;
            if (!SaveSucceeds)
            {
                EditState = PageEditState.SaveFailed;
                StateChanged?.Invoke(this, EventArgs.Empty);
                return ValueTask.FromResult(false);
            }

            if (!LeaveDirtyAfterSave)
                EditState = PageEditState.Clean;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return ValueTask.FromResult(true);
        }

        public async ValueTask DiscardAsync(CancellationToken ct)
        {
            DiscardCount++;
            DiscardEntered?.TrySetResult();
            if (DiscardGate is not null)
                await DiscardGate.Task.ConfigureAwait(true);

            EditState = PageEditState.Clean;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public ValueTask ReleaseAsync(CancellationToken ct)
        {
            ReleaseCount++;
            return ValueTask.CompletedTask;
        }
    }
}
