using HIS.Portal.Host.Infrastructure;

namespace HIS.Portal.Tests.Unit;

public class SingleInstanceGuardTests
{
    [Fact]
    public void FirstAcquire_IsPrimary_SecondAcquire_IsSecondary()
    {
        var name = NewName();

        using var primary = SingleInstanceGuard.Acquire(name);
        using var secondary = SingleInstanceGuard.Acquire(name);

        Assert.True(primary.IsPrimary);
        Assert.False(secondary.IsPrimary);
        Assert.Equal("Local\\" + name, primary.Name);
    }

    [Fact]
    public async Task SecondarySignal_RaisesActivationOnPrimary()
    {
        var name = NewName();
        using var primary = SingleInstanceGuard.Acquire(name);
        using var secondary = SingleInstanceGuard.Acquire(name);
        var received = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        primary.ActivationRequested += (_, _) => received.TrySetResult(true);
        primary.StartActivationListener();

        var signaled = secondary.SignalPrimary(TimeSpan.FromSeconds(2));

        Assert.True(signaled);
        Assert.True(await received.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, primary.ActivationRequestCount);
    }

    [Fact]
    public async Task SignalBeforeListener_IsRememberedByAutoResetEvent()
    {
        var name = NewName();
        using var primary = SingleInstanceGuard.Acquire(name);
        using var secondary = SingleInstanceGuard.Acquire(name);
        Assert.True(secondary.SignalPrimary(TimeSpan.FromSeconds(2)));

        var received = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        primary.ActivationRequested += (_, _) => received.TrySetResult(true);
        primary.StartActivationListener();

        Assert.True(await received.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void DisposePrimary_AllowsANewPrimary_AfterHostExit()
    {
        var name = NewName();
        var first = SingleInstanceGuard.Acquire(name);
        Assert.True(first.IsPrimary);
        first.Dispose();

        using var restarted = SingleInstanceGuard.Acquire(name);

        Assert.True(restarted.IsPrimary);
    }

    [Fact]
    public void AbandonedMutex_IsRecoveredByTheNextHost()
    {
        var name = NewName();
        using var raw = new Mutex(initiallyOwned: false, "Local\\" + name, out _);
        var thread = new Thread(() => raw.WaitOne());
        thread.Start();
        thread.Join();

        using var recovered = SingleInstanceGuard.Acquire(name);

        Assert.True(recovered.IsPrimary);
        Assert.True(recovered.IsAbandonedMutexRecovered);
    }

    [Fact]
    public void GlobalNamespace_IsRejected()
    {
        Assert.Throws<ArgumentException>(() => SingleInstanceGuard.Acquire("Global\\HIS.Portal.S0.Tests"));
    }

    [Fact]
    public void CreateName_IsStablePerStoreRoot_AndIsolatedAcrossRoots()
    {
        var rootA = Path.Combine(Path.GetTempPath(), "his-portal-s0-tests", "store-a");
        var rootB = Path.Combine(Path.GetTempPath(), "his-portal-s0-tests", "store-b");

        var nameA1 = SingleInstanceGuard.CreateName(rootA);
        var nameA2 = SingleInstanceGuard.CreateName(rootA);
        var nameB = SingleInstanceGuard.CreateName(rootB);

        Assert.Equal(nameA1, nameA2);
        Assert.NotEqual(nameA1, nameB);
        Assert.StartsWith("HIS.Portal.S0.Host.", nameA1, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateName_CaseVariantsOfSameDirectory_AreEqual()
    {
        var root = Path.Combine(Path.GetTempPath(), "his-portal-s0-tests", "CaseMixed", "Store");
        var variant = root.ToLowerInvariant();

        Assert.Equal(SingleInstanceGuard.CreateName(root), SingleInstanceGuard.CreateName(variant));
    }

    [Fact]
    public void InvalidWaitHandleName_DoesNotLeakLivePlaceholder()
    {
        var before = SingleInstanceGuard.LiveNameCount;

        Assert.ThrowsAny<Exception>(() =>
            SingleInstanceGuard.Acquire("HIS.Portal.S0.Tests.Invalid\0Name"));

        Assert.Equal(before, SingleInstanceGuard.LiveNameCount);
    }

    private static string NewName() => "HIS.Portal.S0.Tests." + Guid.NewGuid().ToString("N");
}
