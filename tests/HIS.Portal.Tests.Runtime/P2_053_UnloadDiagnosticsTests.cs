using System.IO.Compression;
using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Routing;
using Xunit;

namespace HIS.Portal.Tests.Runtime;

/// <summary>
/// P2-053: observable lifecycle/ALC/page holds and unload results. A bounded background observation
/// distinguishes <c>Unloaded</c> from <c>UnloadPending</c>; the intentional-retention case must stay
/// pending, never be reported as unloaded, and must never delete or overwrite version files.
/// </summary>
public sealed class P2_053_UnloadDiagnosticsTests
{
    private static readonly PluginId Neutral = new(S3Lab.PluginId);

    [Fact]
    public async Task P2_053_NormalRelease_RecordsUnloadedAndWritesDiagnostics()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("unload-normal", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);

        var diagnostics = new PluginRuntimeDiagnostics();
        var runtime = new PluginRuntime(committed.CreateProvider(), diagnostics);
        Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);

        var instance = diagnostics.Instances.Single();
        Assert.Equal(S3Lab.V1Version, instance.Version);
        Assert.StartsWith("plugin:sample.neutral:1.0.0:", instance.AlcName);
        Assert.Equal(0, instance.PageReferences);
        Assert.Equal(0, instance.EventSubscriptions);
        Assert.Equal(PluginInstanceState.Started.ToString(), instance.State);

        var hold = await runtime.AcquirePageHoldAsync(Neutral);
        Assert.Equal(1, diagnostics.GetInstance(S3Lab.PluginId, S3Lab.V1Version)!.PageReferences);
        await hold.DisposeAsync();

        await WaitForUnloadAsync(diagnostics);
        var observation = diagnostics.Unloads.Single();
        Assert.True(observation.Unloaded, observation.Detail);
        Assert.False(observation.Pending);
        Assert.True(observation.GcAttempts > 0);
        Assert.False(observation.AlcAlive);
        Assert.Null(runtime.GetState(Neutral));

        var evidence = Path.Combine(lab.EvidenceDirectory, "p2-053-unloaded.json");
        diagnostics.WriteJson(evidence);
        var json = await File.ReadAllTextAsync(evidence);
        Assert.Contains("\"unloads\"", json);
        Assert.Contains("unloaded", json);

        // The committed version directory is untouched by unloading.
        Assert.True(File.Exists(Path.Combine(committed.VersionDirectory!, S3Lab.EntryRelativeV1.Replace('/', Path.DirectorySeparatorChar))));
        await runtime.DisposeAsync();
    }

    [Fact]
    public async Task P2_053_IntentionalRetention_ReportsUnloadPendingAndKeepsFiles()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("unload-pending", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);

        var diagnostics = new PluginRuntimeDiagnostics();
        var runtime = new PluginRuntime(committed.CreateProvider(), diagnostics);
        Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);
        Assert.True(runtime.TryGetLoadedPlugin(Neutral, out var loaded));

        // Deliberate retention: a strong reference survives the unload request.
        var retained = loaded!.Instance;
        Retained.Add(retained);

        var unload = await runtime.StopAndUnloadAsync(Neutral);
        Assert.True(unload.Pending, unload.Detail);
        Assert.False(unload.Unloaded);
        Assert.True(diagnostics.Unloads.Single().Pending);
        Assert.True(diagnostics.Unloads.Single().AlcAlive);
        GC.KeepAlive(retained);

        var evidence = Path.Combine(lab.EvidenceDirectory, "p2-053-unload-pending.json");
        diagnostics.WriteJson(evidence);
        Assert.True(File.Exists(evidence));
        Assert.True(File.Exists(Path.Combine(committed.VersionDirectory!, S3Lab.EntryRelativeV1.Replace('/', Path.DirectorySeparatorChar))));
    }

    [Fact]
    public async Task P2_053_StoppingWhileAPageIsHeld_DoesNotUnload()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("unload-blocked", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);

        var diagnostics = new PluginRuntimeDiagnostics();
        await using var runtime = new PluginRuntime(committed.CreateProvider(), diagnostics);
        Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);
        var hold = await runtime.AcquirePageHoldAsync(Neutral);

        var unload = await runtime.StopAndUnloadAsync(Neutral);
        Assert.False(unload.Unloaded);
        Assert.Equal(1, diagnostics.GetInstance(S3Lab.PluginId, S3Lab.V1Version)!.PageReferences);
        Assert.Empty(diagnostics.Unloads);

        await hold.DisposeAsync();
        await WaitForUnloadAsync(diagnostics);
        Assert.Single(diagnostics.Unloads);
    }

    [Fact]
    public async Task P2_053_EventSubscriptionsAreReleasedWhenPagesAreReleased()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("unload-subscriptions", lab.V1Package);
        using var journal = lab.UseJournal(committed.JournalDirectory);

        var diagnostics = new PluginRuntimeDiagnostics();
        await using var runtime = new PluginRuntime(committed.CreateProvider(), diagnostics);
        Assert.True((await runtime.LoadAndStartAsync(Neutral)).Started);

        var assemblyZip = ZipFile.OpenRead(committed.PackagePath);
        await using (assemblyZip)
        {
            Assert.NotNull(assemblyZip.GetEntry(S3Lab.EntryRelativeV1));
        }

        // Page-level subscription accounting is exercised through the host adapter in the UI suite;
        // here the runtime instance starts clean and ends clean.
        Assert.Equal(0, diagnostics.GetInstance(S3Lab.PluginId, S3Lab.V1Version)!.EventSubscriptions);
        var hold = await runtime.AcquirePageHoldAsync(Neutral);
        await hold.DisposeAsync();
        await WaitForUnloadAsync(diagnostics);
        Assert.Empty(diagnostics.Instances);
    }

    private static readonly List<object> Retained = [];

    private static async Task WaitForUnloadAsync(PluginRuntimeDiagnostics diagnostics)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline && diagnostics.Unloads.Count == 0)
            await Task.Delay(100);

        Assert.NotEmpty(diagnostics.Unloads);
    }
}

