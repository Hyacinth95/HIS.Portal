using HIS.Portal.Runtime.Diagnostics;
using HIS.Portal.Runtime.Lifecycle;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Routing;
using Xunit;

namespace HIS.Portal.Tests.Runtime;

/// <summary>
/// S3 R4 lock-order regression. The failing load path creates a slot and then fails before assigning
/// Plugin, which is the only path that runs RemoveEmptySlot without a loaded instance. Concurrent
/// GetState/IsUnloadPending readers exercise the public _sync -> slot.Gate order. The whole scenario
/// is bounded; no thread is left waiting for an unbounded lock in the normal test host.
/// </summary>
public sealed class S3R4RegressionTests
{
    private static readonly PluginId Neutral = new(S3Lab.PluginId);

    [Fact]
    public async Task S3_R4_EmptySlotCleanupAndStateReads_CompleteWithoutLockInversion()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("r4-lock-order", lab.V1Package);
        var real = (await committed.CreateProvider().ResolveAsync(Neutral)).Material!;

        // A material that passes the provider seam but fails inside PluginLoader after the runtime
        // has registered its slot. Entry points at a path that is not in the verified file set.
        var missingEntry = new VerifiedLoadFile(
            "lib/net10.0/__r4_missing__.dll",
            "sha256:not-present",
            [0x4d, 0x5a, 0x00]);
        var forged = new VerifiedLoadMaterial(
            real.PluginId,
            real.Version,
            real.PackageHash,
            real.ManifestHash,
            real.ManifestJson,
            real.PackagePath,
            real.VersionDirectory,
            real.Generation,
            real.Revision,
            real.SnapshotHash,
            real.TransactionId,
            real.ServiceReady,
            real.RoutePublication,
            real.VerifiedAt,
            real.TrustSequence,
            real.RevocationSequence,
            real.DirectoryFingerprint,
            missingEntry,
            real.Files);

        var provider = new ForgedProvider(forged);
        var runtime = new PluginRuntime(provider);
        var stopReaders = 0;
        try
        {
            var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                while (Volatile.Read(ref stopReaders) == 0)
                {
                    runtime.GetState(Neutral);
                    runtime.IsUnloadPending(Neutral, S3Lab.V1Version);
                    _ = runtime.Diagnostics.Instances.Count;
                    await Task.Yield();
                }
            })).ToArray();

            for (var attempt = 0; attempt < 200; attempt++)
            {
                var result = await runtime.LoadAndStartAsync(Neutral);
                Assert.False(result.Started);
            }

            Volatile.Write(ref stopReaders, 1);
            await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            Volatile.Write(ref stopReaders, 1);
            await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        }
    }

    private sealed class ForgedProvider(VerifiedLoadMaterial material) : IVerifiedLoadMaterialProvider
    {
        public ValueTask<LoadMaterialResult> ResolveAsync(PluginId pluginId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(LoadMaterialResult.Accept(material));

        public ValueTask<LoadMaterialValidation> ValidateStillCurrentAsync(
            VerifiedLoadMaterial candidate,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(LoadMaterialValidation.CurrentState);
    }
}

