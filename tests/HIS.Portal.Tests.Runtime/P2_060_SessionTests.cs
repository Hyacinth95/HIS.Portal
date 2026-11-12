using Xunit;
using HIS.Portal.Host.Navigation;
using HIS.Portal.Host.Plugins;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.Runtime.Sessions;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Sessions;
using HIS.Portal.SDK.Routing;

namespace HIS.Portal.Tests.Runtime;

/// <summary>
/// P2-060: runtime sessions, host session composition and tab integration. Every case uses the real
/// session manager, real tab manager and the real page adapter; the page itself is a neutral fake.
/// </summary>
public sealed class P2_060_SessionTests
{
    private static readonly PluginId Neutral = new(S3Lab.PluginId);

    [Fact]
    public async Task P2_060_NoSession_DeniesPageAdmissionByDefault()
    {
        await using var harness = await S4Harness.StartAsync("s4-060-nosession", beginSession: false);

        var error = await Assert.ThrowsAsync<PluginSessionRequiredException>(
            async () => await harness.Runtime.AcquirePageHoldAsync(Neutral));

        Assert.Equal("SESSION_NOT_CONNECTED", error.ReasonCode);
        Assert.Equal(SessionState.None, harness.Runtime.Session.State);
        Assert.Equal(0, harness.Runtime.Session.Epoch);
    }

    [Fact]
    public void P2_060_NewSession_GetsNewIdAndIncrementingEpoch()
    {
        var sessions = new RuntimeSessionManager();
        var first = sessions.Begin(S4Harness.NeutralPrincipal());
        Assert.True(first.Opened);

        var firstId = first.Session.SessionId;
        var firstEpoch = first.Session.Epoch;

        Assert.True(sessions.Expire());
        var reauth = sessions.CompleteReauthentication(S4Harness.NeutralPrincipal("改名后的显示名"));

        Assert.Equal(ReauthenticationStatus.Completed, reauth.Status);
        Assert.NotEqual(firstId, reauth.Session.SessionId);
        Assert.True(reauth.Session.Epoch > firstEpoch);
    }

    [Fact]
    public void P2_060_SameIdentity_UsesStableSubject_NotDisplayName()
    {
        var a = S4Harness.NeutralPrincipal("显示名 A");
        var b = S4Harness.NeutralPrincipal("完全不同的显示名 B");
        var differentSubject = b with { SubjectId = "subject-neutral-002" };

        Assert.True(a.IsSameIdentity(b));
        Assert.False(a.IsSameIdentity(differentSubject));
        Assert.NotEqual(a.SubjectDigest, differentSubject.SubjectDigest);
    }

    [Fact]
    public async Task P2_060_Expiry_ClosesGatesFirst_PublishesMaskLast_AndKeepsPageDraft()
    {
        var sessions = new RuntimeSessionManager();
        sessions.Begin(S4Harness.NeutralPrincipal());
        var order = new List<string>();
        sessions.GatesClosing += (_, _) => order.Add("gates");
        sessions.Changed += (_, _) => order.Add("changed");
        sessions.FreezeRequested += (_, _) => order.Add("mask");

        Assert.True(sessions.Expire());

        Assert.Equal(["gates", "changed", "mask"], order);
        Assert.Equal(SessionState.Expired, sessions.Current.SdkState);

        await using var harness = await S4Harness.StartAsync("s4-060-expiry-page");
        // The expired session is replaced by the harness's seeded one; issuing a new expiry keeps the
        // page admission check on the real runtime.
        var hold = await harness.Runtime.AcquirePageHoldAsync(Neutral);
        var page = new FakePluginPage(PageKey.Create(Neutral.Value, "main"), editState: PageEditState.Dirty);
        var adapter = new PluginHostPageAdapter(page, "1.0.0", hold.SessionBinding, hold.SubjectDigest, harness.Sessions);

        harness.Sessions.Expire();
        adapter.OnSessionInvalidated();

        Assert.True(adapter.HasUnsavedChanges);
        Assert.Equal(PageEditState.Dirty, adapter.EditState);
        Assert.False(adapter.IsReleased);
        Assert.Equal(0, page.ReleaseCalls);
        Assert.False(adapter.IsInteractionAllowed);
        Assert.False(await adapter.SaveAsync(CancellationToken.None));
        Assert.Equal(0, page.SaveCalls);
        await hold.DisposeAsync();
    }

    [Fact]
    public async Task P2_060_LockedSession_BlocksSaveAndActivation_ButKeepsDraft()
    {
        await using var harness = await S4Harness.StartAsync("s4-060-locked");
        var hold = await harness.Runtime.AcquirePageHoldAsync(Neutral);
        var page = new FakePluginPage(PageKey.Create(Neutral.Value, "main"), editState: PageEditState.Dirty);
        var adapter = new PluginHostPageAdapter(page, "1.0.0", hold.SessionBinding, hold.SubjectDigest, harness.Sessions);

        Assert.True(harness.Sessions.Lock());
        Assert.True(adapter.IsInteractionBlocked);
        Assert.False(await adapter.SaveAsync(CancellationToken.None));
        Assert.Equal(PageEditState.Dirty, adapter.EditState);
        Assert.True(adapter.HasUnsavedChanges);

        Assert.True(harness.Sessions.Unlock());
        Assert.False(adapter.IsInteractionBlocked);
        Assert.Equal(PageEditState.Dirty, adapter.EditState);
        await hold.DisposeAsync();
    }

    [Fact]
    public async Task P2_060_InterruptedSaving_BecomesSaveFailed_AndLateSuccessCannotClearDraft()
    {
        await using var harness = await S4Harness.StartAsync("s4-060-late-save");
        var hold = await harness.Runtime.AcquirePageHoldAsync(Neutral);
        var page = new FakePluginPage(PageKey.Create(Neutral.Value, "main"), editState: PageEditState.Dirty);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        page.SaveHandler = _ => new ValueTask<bool>(gate.Task);
        var adapter = new PluginHostPageAdapter(page, "1.0.0", hold.SessionBinding, hold.SubjectDigest, harness.Sessions);

        var save = adapter.SaveAsync(CancellationToken.None).AsTask();
        Assert.False(save.IsCompleted);

        harness.Sessions.Expire();
        adapter.OnSessionInvalidated();
        harness.Sessions.CompleteReauthentication(S4Harness.NeutralPrincipal());
        adapter.OnSessionReauthenticated();

        gate.SetResult(true);
        Assert.False(await save);

        Assert.Equal(PageEditState.SaveFailed, adapter.EditState);
        Assert.True(adapter.HasUnsavedChanges);
        Assert.Equal(PageEditState.Dirty, page.EditState);
        await hold.DisposeAsync();
    }

    [Fact]
    public async Task P2_060_CancelledOrTimedOutSave_IsNotCompletion()
    {
        await using var harness = await S4Harness.StartAsync("s4-060-cancelled-save");
        var hold = await harness.Runtime.AcquirePageHoldAsync(Neutral);
        var page = new FakePluginPage(PageKey.Create(Neutral.Value, "main"), editState: PageEditState.Dirty)
        {
            SaveHandler = _ => throw new OperationCanceledException("save timed out"),
        };
        var adapter = new PluginHostPageAdapter(page, "1.0.0", hold.SessionBinding, hold.SubjectDigest, harness.Sessions);

        Assert.False(await adapter.SaveAsync(CancellationToken.None));
        Assert.Equal(PageEditState.SaveFailed, adapter.EditState);
        Assert.True(adapter.HasUnsavedChanges);
        Assert.Equal(PageEditState.Dirty, page.EditState);
        await hold.DisposeAsync();
    }

    [Fact]
    public async Task P2_060_LateSaveResultFromOldOperation_DoesNotClearNewerDraft()
    {
        await using var harness = await S4Harness.StartAsync("s4-060-save-order");
        var hold = await harness.Runtime.AcquirePageHoldAsync(Neutral);
        var page = new FakePluginPage(PageKey.Create(Neutral.Value, "main"), editState: PageEditState.Dirty);
        var firstGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        page.SaveHandler = _ =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1)
                return new ValueTask<bool>(firstGate.Task);

            page.SetEditState(PageEditState.Clean);
            return ValueTask.FromResult(true);
        };
        var adapter = new PluginHostPageAdapter(page, "1.0.0", hold.SessionBinding, hold.SubjectDigest, harness.Sessions);

        var first = adapter.SaveAsync(CancellationToken.None).AsTask();
        // The user edits again while the first save is in flight, then saves again.
        page.SetEditState(PageEditState.Dirty);
        Assert.True(await adapter.SaveAsync(CancellationToken.None));
        Assert.False(adapter.HasUnsavedChanges);

        // The late first result must not resurrect or clear the newer state.
        firstGate.SetResult(true);
        await Task.Yield();
        Assert.False(adapter.HasUnsavedChanges);
        await hold.DisposeAsync();
    }

    [Fact]
    public async Task P2_060_DifferentIdentity_SealsTabsAndDraft_ThenSameIdentityRestores()
    {
        var tabs = new HostTabManager();
        var sessions = new RuntimeSessionManager();
        var identityA = S4Harness.NeutralPrincipal();
        var identityB = S4Harness.NeutralPrincipal() with { SubjectId = "subject-neutral-002", DisplayName = "另一个身份" };
        sessions.Begin(identityA);

        var page = new FakePluginPage(PageKey.Create(S3Lab.PluginId, "main"), editState: PageEditState.Dirty);
        var binding = sessions.CaptureBinding();
        var adapter = new PluginHostPageAdapter(page, "1.0.0", binding, identityA.SubjectDigest, sessions);
        Assert.Equal(HostPageOpenResult.Opened, await tabs.OpenAsync(adapter));
        Assert.Single(tabs.Documents);

        // Expire then seal for another identity; the page must become invisible and non-interactive.
        Assert.True(sessions.Expire());
        adapter.OnSessionInvalidated();
        Assert.True(sessions.Seal());
        adapter.Seal();
        var sealedPages = await tabs.SealPagesAsync(identityA.SubjectDigest);
        Assert.Single(sealedPages);
        Assert.Empty(tabs.Documents);
        Assert.True(adapter.IsSealed);
        Assert.True(adapter.HasUnsavedChanges);
        Assert.Equal(PageEditState.Dirty, adapter.EditState);
        Assert.Equal(0, page.ReleaseCalls);

        // A different identity sees no tab and cannot restore A's drafts.
        sessions.Begin(identityB);
        Assert.Empty(await tabs.RestoreSealedPagesAsync(identityB.SubjectDigest));
        Assert.Empty(tabs.Documents);
        Assert.True(adapter.IsInteractionBlocked);

        // A signs in again and gets the same in-memory page/draft back; no duplicate tab is created.
        sessions.SignOut("switch");
        sessions.Begin(identityA);
        var restored = await tabs.RestoreSealedPagesAsync(identityA.SubjectDigest);
        Assert.Single(restored);
        Assert.Single(tabs.Documents);
        Assert.False(adapter.IsSealed);
        Assert.Equal(PageEditState.Dirty, adapter.EditState);
        Assert.Equal(0, page.ReleaseCalls);
    }

    [Fact]
    public async Task P2_060_SamePageKey_DoesNotLeakDraftsAcrossIdentities()
    {
        var sessions = new RuntimeSessionManager();
        var identityA = S4Harness.NeutralPrincipal();
        var identityB = S4Harness.NeutralPrincipal() with { SubjectId = "subject-neutral-002" };
        sessions.Begin(identityA);
        var bindingA = sessions.CaptureBinding();
        var pageA = new FakePluginPage(PageKey.Create(S3Lab.PluginId, "main"), editState: PageEditState.Dirty);

        sessions.SignOut("switch");
        sessions.Begin(identityB);
        var bindingB = sessions.CaptureBinding();
        var pageB = new FakePluginPage(PageKey.Create(S3Lab.PluginId, "main"));

        Assert.NotEqual(bindingA.Epoch, bindingB.Epoch);
        Assert.NotEqual(identityA.SubjectDigest, identityB.SubjectDigest);
        Assert.True(pageB.HasUnsavedChanges == false);
        Assert.True(pageA.HasUnsavedChanges);

        var adapterA = new PluginHostPageAdapter(pageA, "1.0.0", bindingA, identityA.SubjectDigest, sessions);
        Assert.True(adapterA.IsInteractionBlocked);
        Assert.False(await adapterA.SaveAsync(CancellationToken.None));
        Assert.True(pageA.HasUnsavedChanges);
    }

    [Fact]
    public async Task P2_060_FailedReauthentication_KeepsFrozenSessionAndDraft()
    {
        var sessions = new RuntimeSessionManager();
        var identity = S4Harness.NeutralPrincipal();
        sessions.Begin(identity);
        var binding = sessions.CaptureBinding();
        var page = new FakePluginPage(PageKey.Create(S3Lab.PluginId, "main"), editState: PageEditState.Dirty);
        var adapter = new PluginHostPageAdapter(page, "1.0.0", binding, identity.SubjectDigest, sessions);

        Assert.True(sessions.Expire());
        Assert.True(sessions.BeginReauthentication());
        var result = sessions.CompleteReauthentication(identity with { SubjectId = "subject-neutral-999" });

        Assert.Equal(ReauthenticationStatus.IdentityMismatch, result.Status);
        Assert.Equal(SessionState.Frozen, sessions.Current.SdkState);
        Assert.True(adapter.IsInteractionBlocked);
        Assert.Equal(PageEditState.Dirty, adapter.EditState);
        Assert.True(adapter.HasUnsavedChanges);
        Assert.Equal(0, page.ReleaseCalls);
    }

    [Fact]
    public async Task P2_060_ActiveSwitch_DirtyPageCancelOrSaveFailureDoesNotSwitchSession()
    {
        var sessions = new RuntimeSessionManager();
        var identity = S4Harness.NeutralPrincipal();
        sessions.Begin(identity);
        var binding = sessions.CaptureBinding();
        var page = new FakePluginPage(PageKey.Create(S3Lab.PluginId, "main"), editState: PageEditState.Dirty)
        {
            SaveHandler = _ => ValueTask.FromResult(false),
        };
        var adapter = new PluginHostPageAdapter(page, "1.0.0", binding, identity.SubjectDigest, sessions);
        var tabs = new HostTabManager();
        Assert.Equal(HostPageOpenResult.Opened, await tabs.OpenAsync(adapter));

        Assert.False(await tabs.TryCloseAsync(adapter, CloseDecision.Cancel));
        Assert.Single(tabs.Documents);
        Assert.True(sessions.IsBindingCurrent(binding));
        Assert.Equal(PageEditState.Dirty, page.EditState);

        Assert.False(await tabs.TryCloseAsync(adapter, CloseDecision.Save));
        Assert.Single(tabs.Documents);
        Assert.Equal(PageEditState.SaveFailed, adapter.EditState);
        Assert.True(adapter.HasUnsavedChanges);

        Assert.True(await tabs.TryCloseAsync(adapter, CloseDecision.Discard));
        Assert.Empty(tabs.Documents);
        Assert.Equal(1, page.ReleaseCalls);
    }

    [Fact]
    public async Task P2_060_SignOut_RequiresExplicitAbandonAndAuditedRelease()
    {
        await using var harness = await S4Harness.StartAsync("s4-060-signout");
        var hold = await harness.Runtime.AcquirePageHoldAsync(Neutral);
        var page = new FakePluginPage(PageKey.Create(Neutral.Value, "main"), editState: PageEditState.Dirty);
        var adapter = new PluginHostPageAdapter(page, "1.0.0", hold.SessionBinding, hold.SubjectDigest, harness.Sessions);
        Assert.Equal(HostPageOpenResult.Opened, await harness.Tabs.OpenAsync(adapter));

        Assert.True(harness.Sessions.SignOut("explicit-abandon"));
        Assert.False(await harness.Tabs.TryCloseAsync(adapter, CloseDecision.Discard));

        var released = await harness.Tabs.ReleaseForAbandonAsync(adapter);
        Assert.True(released);
        Assert.Equal(1, page.ReleaseCalls);
        Assert.True(adapter.IsReleased);
        Assert.Empty(harness.Tabs.Documents);
        await hold.DisposeAsync();
    }
}
