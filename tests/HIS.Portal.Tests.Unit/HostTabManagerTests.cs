using HIS.Portal.Host.Navigation;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Tests.Unit;

public class HostTabManagerTests
{
    [Fact]
    public async Task FirstOpen_AddsPageAndActivatesIt()
    {
        var tabs = new HostTabManager();
        var page = new FakePage("sample.neutral", "main", "One");

        var result = await tabs.OpenAsync(page);

        Assert.Equal(HostPageOpenResult.Opened, result);
        Assert.Single(tabs.Documents);
        Assert.Same(page, tabs.Active);
        Assert.Equal(1, page.ActivatedCount);
    }

    [Fact]
    public async Task SameKey_ActivatesExistingPage_WithoutASecondTab()
    {
        var tabs = new HostTabManager();
        var first = new FakePage("sample.neutral", "main", "First");
        var duplicate = new FakePage("sample.neutral", "main", "Duplicate");

        await tabs.OpenAsync(first);
        var result = await tabs.OpenAsync(duplicate);

        Assert.Equal(HostPageOpenResult.Activated, result);
        Assert.Single(tabs.Documents);
        Assert.Same(first, tabs.Active);
        Assert.Equal(0, duplicate.ActivatedCount);
        Assert.Equal(0, duplicate.ReleaseCount);
    }

    [Fact]
    public async Task Activation_ChangesActivePage_AndPreservesDraftState()
    {
        var tabs = new HostTabManager();
        var first = new FakePage("sample.neutral", "one", "One");
        var second = new FakePage("sample.neutral", "two", "Two");
        await tabs.OpenAsync(first);
        await tabs.OpenAsync(second);
        first.EditState = PageEditState.Dirty;

        var activated = await tabs.ActivateAsync(first);

        Assert.True(activated);
        Assert.Same(first, tabs.Active);
        Assert.Equal(PageEditState.Dirty, first.EditState);
        Assert.Equal(1, second.DeactivatedCount);
        Assert.Equal(2, first.ActivatedCount);
    }

    [Fact]
    public async Task CancelClose_KeepsDirtyPageAndDraft()
    {
        var tabs = new HostTabManager();
        var page = new FakePage("sample.neutral", "draft", "Draft") { EditState = PageEditState.Dirty };
        await tabs.OpenAsync(page);
        tabs.ClosePrompt = _ => Task.FromResult(CloseDecision.Cancel);

        var closed = await tabs.TryCloseAsync(page);

        Assert.False(closed);
        Assert.Single(tabs.Documents);
        Assert.Same(page, tabs.Active);
        Assert.Equal(PageEditState.Dirty, page.EditState);
        Assert.Equal(0, page.SaveCount);
        Assert.Equal(0, page.ReleaseCount);
    }

    [Fact]
    public async Task SaveClose_CallsSaveAndReleasesPage()
    {
        var tabs = new HostTabManager();
        var page = new FakePage("sample.neutral", "save", "Save") { EditState = PageEditState.Dirty };
        await tabs.OpenAsync(page);

        var closed = await tabs.TryCloseAsync(page, CloseDecision.Save);

        Assert.True(closed);
        Assert.Empty(tabs.Documents);
        Assert.Null(tabs.Active);
        Assert.Equal(1, page.SaveCount);
        Assert.Equal(1, page.ReleaseCount);
        Assert.Equal(PageEditState.Clean, page.EditState);
    }

    [Fact]
    public async Task SaveFailure_KeepsPageOpenAndKeepsDraft()
    {
        var tabs = new HostTabManager();
        var page = new FakePage("sample.neutral", "save-fail", "SaveFail")
        {
            EditState = PageEditState.Dirty,
            SaveSucceeds = false,
        };
        await tabs.OpenAsync(page);

        var closed = await tabs.TryCloseAsync(page, CloseDecision.Save);

        Assert.False(closed);
        Assert.Single(tabs.Documents);
        Assert.Equal(PageEditState.SaveFailed, page.EditState);
        Assert.Equal(1, page.SaveCount);
        Assert.Equal(0, page.ReleaseCount);
        Assert.Same(page, tabs.Active);
    }

    [Fact]
    public async Task DiscardClose_DoesNotCallSave_AndReleasesPage()
    {
        var tabs = new HostTabManager();
        var page = new FakePage("sample.neutral", "discard", "Discard") { EditState = PageEditState.Dirty };
        await tabs.OpenAsync(page);

        var closed = await tabs.TryCloseAsync(page, CloseDecision.Discard);

        Assert.True(closed);
        Assert.Equal(0, page.SaveCount);
        Assert.Equal(1, page.DiscardCount);
        Assert.Equal(1, page.ReleaseCount);
        Assert.Empty(tabs.Documents);
    }

    [Fact]
    public async Task NonClosablePage_CannotBeClosed()
    {
        var tabs = new HostTabManager();
        var page = new FakePage("host", "workspace", "Workspace", canClose: false);
        await tabs.OpenAsync(page);

        var closed = await tabs.TryCloseAsync(page, CloseDecision.Discard);

        Assert.False(closed);
        Assert.Single(tabs.Documents);
        Assert.Equal(0, page.ReleaseCount);
    }

    [Fact]
    public async Task ClosingPage_ReturnsBusyForDuplicateOpenUntilDecision()
    {
        var tabs = new HostTabManager();
        var page = new FakePage("sample.neutral", "slow", "Slow") { EditState = PageEditState.Dirty };
        await tabs.OpenAsync(page);

        var prompt = new TaskCompletionSource<CloseDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        tabs.ClosePrompt = _ => prompt.Task;
        var closeTask = tabs.TryCloseAsync(page);
        await Task.Delay(50);

        var duplicate = await tabs.OpenAsync(new FakePage("sample.neutral", "slow", "Duplicate"));

        Assert.Equal(HostPageOpenResult.Busy, duplicate);
        Assert.Single(tabs.Documents);

        prompt.SetResult(CloseDecision.Cancel);
        Assert.False(await closeTask);
        Assert.Single(tabs.Documents);
    }

    [Fact]
    public async Task CloseActivePage_ActivatesNearestRemainingPage()
    {
        var tabs = new HostTabManager();
        var first = new FakePage("sample.neutral", "one", "One");
        var second = new FakePage("sample.neutral", "two", "Two");
        var third = new FakePage("sample.neutral", "three", "Three");
        await tabs.OpenAsync(first);
        await tabs.OpenAsync(second);
        await tabs.OpenAsync(third);

        await tabs.TryCloseAsync(third, CloseDecision.Discard);

        Assert.Same(second, tabs.Active);
        Assert.Equal(2, tabs.Documents.Count);
    }

    [Fact]
    public async Task CloseWhilePromptOpen_UsesCurrentActivePageAtCommit()
    {
        var tabs = new HostTabManager();
        var first = new FakePage("sample.neutral", "first", "First") { EditState = PageEditState.Dirty };
        var second = new FakePage("sample.neutral", "second", "Second");
        await tabs.OpenAsync(first);
        await tabs.OpenAsync(second);
        Assert.True(await tabs.ActivateAsync(first));

        var prompt = new TaskCompletionSource<CloseDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        tabs.ClosePrompt = _ => prompt.Task;
        var closeTask = tabs.TryCloseAsync(first);
        await Task.Delay(50);

        // The user switches tabs while the close prompt is pending.
        Assert.True(await tabs.ActivateAsync(second));
        prompt.SetResult(CloseDecision.Discard);

        Assert.True(await closeTask);
        Assert.Same(second, tabs.Active);
        Assert.Equal(2, first.DeactivatedCount);
        Assert.Equal(1, second.DeactivatedCount);
        Assert.Single(tabs.Documents);
    }

    [Fact]
    public async Task CloseActivePage_SkipsAnotherPageThatIsAlreadyClosing()
    {
        var tabs = new HostTabManager();
        var first = new FakePage("sample.neutral", "first", "First");
        var second = new FakePage("sample.neutral", "second", "Second");
        var third = new FakePage("sample.neutral", "third", "Third");
        await tabs.OpenAsync(first);
        await tabs.OpenAsync(second);
        await tabs.OpenAsync(third);
        second.EditState = PageEditState.Dirty;
        third.EditState = PageEditState.Dirty;

        var secondPrompt = new TaskCompletionSource<CloseDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdPrompt = new TaskCompletionSource<CloseDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        tabs.ClosePrompt = page => ReferenceEquals(page, second) ? secondPrompt.Task : thirdPrompt.Task;

        var closeThird = tabs.TryCloseAsync(third);
        var closeSecond = tabs.TryCloseAsync(second);
        await Task.Delay(50);

        thirdPrompt.SetResult(CloseDecision.Discard);
        Assert.True(await closeThird);
        secondPrompt.SetResult(CloseDecision.Discard);
        Assert.True(await closeSecond);

        Assert.Same(first, tabs.Active);
        Assert.Single(tabs.Documents);
        Assert.Equal(2, first.ActivatedCount);
        Assert.Equal(1, first.DeactivatedCount);
    }

    [Fact]
    public async Task TryBeginExit_IsRejectedWhileSinglePageClosePromptIsPending()
    {
        var tabs = new HostTabManager();
        var page = new FakePage("sample.neutral", "pending-close", "Pending") { EditState = PageEditState.Dirty };
        await tabs.OpenAsync(page);

        var prompt = new TaskCompletionSource<CloseDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        tabs.ClosePrompt = _ => prompt.Task;
        var closeTask = tabs.TryCloseAsync(page);
        await Task.Delay(50);

        Assert.False(tabs.TryBeginExit());

        prompt.SetResult(CloseDecision.Cancel);
        Assert.False(await closeTask);
        Assert.True(tabs.TryBeginExit());
        tabs.EndExit();
    }

    [Fact]
    public void TryBeginExit_IsAtomicForConcurrentCallers()
    {
        var tabs = new HostTabManager();

        Assert.True(tabs.TryBeginExit());
        Assert.False(tabs.TryBeginExit());
        tabs.EndExit();
        Assert.True(tabs.TryBeginExit());
        tabs.EndExit();
    }

    [Fact]
    public async Task ReleaseAll_ReleasesEveryPageIncludingNonClosable()
    {
        var tabs = new HostTabManager();
        var workspace = new FakePage("host", "workspace", "Workspace", canClose: false);
        var diagnostics = new FakePage("host", "diagnostics", "Diagnostics");
        await tabs.OpenAsync(workspace);
        await tabs.OpenAsync(diagnostics);

        var released = await tabs.ReleaseAllAsync();

        Assert.Equal(2, released.Count);
        Assert.Empty(tabs.Documents);
        Assert.Null(tabs.Active);
        Assert.Equal(1, workspace.ReleaseCount);
        Assert.Equal(1, diagnostics.ReleaseCount);
    }

    [Fact]
    public async Task ReleaseAll_IsIdempotentPerPage()
    {
        var tabs = new HostTabManager();
        var page = new FakePage("host", "workspace", "Workspace");
        await tabs.OpenAsync(page);

        await tabs.ReleaseAllAsync();
        await tabs.ReleaseAllAsync();

        Assert.Equal(1, page.ReleaseCount);
        Assert.Empty(tabs.Documents);
    }

    private sealed class FakePage : IHostPage
    {
        public FakePage(string pluginId, string routeId, string title, bool canClose = true)
        {
            Key = PageKey.Create(pluginId, routeId);
            Title = title;
            CanClose = canClose;
        }

        public PageKey Key { get; }

        public string Title { get; }

        public bool CanClose { get; }

        public PageEditState EditState { get; set; } = PageEditState.Clean;

        public bool HasUnsavedChanges =>
            EditState is PageEditState.Dirty or PageEditState.Saving or PageEditState.SaveFailed;

        public bool SaveSucceeds { get; set; } = true;

        public int SaveCount { get; private set; }

        public int DiscardCount { get; private set; }

        public int ActivatedCount { get; private set; }

        public int DeactivatedCount { get; private set; }

        public int ReleaseCount { get; private set; }

        public event EventHandler? StateChanged;

        public ValueTask OnActivatedAsync(CancellationToken ct)
        {
            ActivatedCount++;
            return ValueTask.CompletedTask;
        }

        public ValueTask OnDeactivatedAsync(CancellationToken ct)
        {
            DeactivatedCount++;
            return ValueTask.CompletedTask;
        }

        public ValueTask<bool> SaveAsync(CancellationToken ct)
        {
            SaveCount++;
            if (!SaveSucceeds)
            {
                EditState = PageEditState.SaveFailed;
                StateChanged?.Invoke(this, EventArgs.Empty);
                return ValueTask.FromResult(false);
            }

            EditState = PageEditState.Clean;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return ValueTask.FromResult(true);
        }

        public ValueTask DiscardAsync(CancellationToken ct)
        {
            DiscardCount++;
            EditState = PageEditState.Clean;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return ValueTask.CompletedTask;
        }

        public ValueTask ReleaseAsync(CancellationToken ct)
        {
            ReleaseCount++;
            return ValueTask.CompletedTask;
        }
    }
}
