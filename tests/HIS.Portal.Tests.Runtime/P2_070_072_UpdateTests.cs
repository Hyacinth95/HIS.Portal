using HIS.Portal.Packaging;
using HIS.Portal.Runtime.Loading;
using HIS.Portal.SDK.Packaging;
using HIS.Portal.SDK.Packaging.Updates;
using HIS.Portal.SDK.Plugins;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;
using HIS.Portal.Updater.Updates;
using Xunit;

namespace HIS.Portal.Tests.Runtime;

public sealed class P2_070_StagingAndTrialTests
{
    [Fact]
    public async Task Stage_writes_bounded_partial_then_immutable_verified_package()
    {
        var lab = await S3Lab.GetAsync();
        var root = lab.NewCase("s5-stage");
        var storeRoot = Path.Combine(root, "store");
        Directory.CreateDirectory(storeRoot);
        var host = new S5FakeHost(storeRoot);
        var updater = S5TestSupport.CreateUpdater(lab, storeRoot, host, out var files);
        var path = S5TestSupport.WritePackage(lab.V1Package, root, "v1");

        var staged = await files.StageAsync(
            new PluginId(S3Lab.PluginId),
            S3Lab.V1Version,
            "stage-txn",
            path,
            packageUri: null,
            expectedSha256: null,
            CancellationToken.None);

        Assert.Equal(S3Lab.V1Version, staged.Package.Identity.Version);
        Assert.True(File.Exists(Path.Combine(storeRoot, "packages", S3Lab.PluginId, S3Lab.V1Version + ".nupkg")));
        Assert.False(File.Exists(Path.Combine(storeRoot, "staging", "stage-txn", S3Lab.V1Version + ".partial")));
        Assert.NotEmpty(staged.Material.Files);
        Assert.Equal(staged.PackageHash, staged.Material.PackageHash);
    }

    [Fact]
    public async Task Local_package_requires_an_explicit_nonproduction_source_policy()
    {
        var lab = await S3Lab.GetAsync();
        var root = lab.NewCase("s5-stage-policy");
        var storeRoot = Path.Combine(root, "store");
        Directory.CreateDirectory(storeRoot);
        var files = new UpdateFileStore(storeRoot, lab.CreateVerifier());
        var path = S5TestSupport.WritePackage(lab.V1Package, root, "v1");

        var error = await Assert.ThrowsAsync<UpdateException>(async () =>
            await files.StageAsync(new PluginId(S3Lab.PluginId), S3Lab.V1Version, "policy-txn", path, null, null));

        Assert.Equal(UpdateFailure.CandidateMissing, error.Failure);
        Assert.False(Directory.Exists(Path.Combine(storeRoot, "staging")) &&
                     Directory.EnumerateFileSystemEntries(Path.Combine(storeRoot, "staging")).Any());
    }

    [Theory]
    [InlineData("http://updates.example.test/sample.nupkg")]
    [InlineData("https://not-configured.example.test/sample.nupkg")]
    public async Task Plaintext_and_unconfigured_https_sources_fail_closed(string source)
    {
        var lab = await S3Lab.GetAsync();
        var root = lab.NewCase("s5-stage-uri");
        var storeRoot = Path.Combine(root, "store");
        Directory.CreateDirectory(storeRoot);
        var files = new UpdateFileStore(
            storeRoot,
            lab.CreateVerifier(),
            sourcePolicy: new UpdateSourcePolicy(false, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "https://updates.example.test" }));

        var error = await Assert.ThrowsAsync<UpdateException>(async () =>
            await files.StageAsync(new PluginId(S3Lab.PluginId), S3Lab.V1Version, "uri-txn", null, new Uri(source), null));

        Assert.Equal(UpdateFailure.CandidateMissing, error.Failure);
    }

    [Theory]
    [InlineData("..\\..\\escape")]
    [InlineData("../escape")]
    [InlineData("1.0.0/../../escape")]
    public async Task Noncanonical_or_traversing_versions_are_rejected_before_staging(string version)
    {
        var lab = await S3Lab.GetAsync();
        var root = lab.NewCase("s5-stage-version");
        var storeRoot = Path.Combine(root, "store");
        Directory.CreateDirectory(storeRoot);
        var files = new UpdateFileStore(storeRoot, lab.CreateVerifier(), sourcePolicy: UpdateSourcePolicy.NonProductionLocal);
        var path = S5TestSupport.WritePackage(lab.V1Package, root, "v1");

        var error = await Assert.ThrowsAsync<UpdateException>(async () =>
            await files.StageAsync(new PluginId(S3Lab.PluginId), version, "version-txn", path, null, null));

        Assert.Equal(UpdateFailure.Candidate, error.Failure);
        Assert.False(Directory.Exists(Path.Combine(storeRoot, "staging", "version-txn")));
    }

    [Fact]
    public async Task Trial_A_uses_restricted_context_and_releases_its_own_alc()
    {
        var lab = await S3Lab.GetAsync();
        var root = lab.NewCase("s5-trial");
        var storeRoot = Path.Combine(root, "store");
        Directory.CreateDirectory(storeRoot);
        var host = new S5FakeHost(storeRoot);
        var updater = S5TestSupport.CreateUpdater(lab, storeRoot, host, out var files);
        var path = S5TestSupport.WritePackage(lab.V2Package, root, "v2");
        var staged = await files.StageAsync(new PluginId(S3Lab.PluginId), S3Lab.V2Version, "trial-txn", path, null, null);

        await using var trials = new PluginTrialHost();
        var started = await trials.StartTrialAsync(new TrialStartRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V2Version,
            TransactionId = "trial-txn",
            Material = staged.Material,
        });

        Assert.True(started.Started, started.ReasonCode + ": " + started.Detail);
        Assert.True(started.Healthy);
        Assert.Contains(started.TrialId, trials.ActiveTrialIds);
        Assert.Equal(PluginHealthResult.Ok, await trials.CheckHealthAsync(started.TrialId));

        // The restricted Trial context has no session, navigation, capability or storage surface.
        var properties = typeof(ITrialPluginContext).GetProperties().Select(property => property.Name).OrderBy(name => name).ToArray();
        Assert.Equal(["PluginId", "Version"], properties);

        var released = await trials.ReleaseTrialAsync(started.TrialId);
        Assert.True(released.Released);
        Assert.DoesNotContain(started.TrialId, trials.ActiveTrialIds);
    }
}

public sealed class P2_071_UpdateTransactionTests
{
    [Fact]
    public async Task First_install_commits_T10_then_requires_P1_before_service_ready()
    {
        var lab = await S3Lab.GetAsync();
        var root = lab.NewCase("s5-first-install");
        var storeRoot = Path.Combine(root, "store");
        Directory.CreateDirectory(storeRoot);
        var host = new S5FakeHost(storeRoot);
        var updater = S5TestSupport.CreateUpdater(lab, storeRoot, host, out _);
        var path = S5TestSupport.WritePackage(lab.V1Package, root, "v1");

        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V1Version,
            LocalPackagePath = path,
            RequiresSession = true,
        });

        Assert.True(outcome.Succeeded, outcome.ReasonCode + ": " + outcome.Detail);
        var snapshot = S5TestSupport.Read(new StateStore(storeRoot), S3Lab.PluginId);
        Assert.Equal(1, snapshot.Generation);
        Assert.Equal(S3Lab.V1Version, snapshot.CommittedActiveVersion);
        Assert.Equal(TransactionState.Committed, snapshot.Transaction.State);
        Assert.True(snapshot.Transaction.ServiceReady);
        Assert.Equal(RoutePublication.Published, snapshot.Transaction.RoutePublication);
        Assert.Null(snapshot.PreTrialService);
        Assert.Equal(PluginVersionState.Active, snapshot.Versions[S3Lab.V1Version].State);
        Assert.Single(host.PublishedVersions);

        var t10 = IndexOf(outcome, "t10");
        var p1 = IndexOf(outcome, "p1-publishing");
        var p2 = IndexOf(outcome, "p2-ready");
        Assert.True(t10 >= 0 && p1 > t10 && p2 > p1, "T10 must commit before P1 and P2");
    }

    [Fact]
    public async Task Update_v1_to_v2_keeps_previous_good_and_retains_old_version()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-update", lab.V1Package);
        var host = new S5FakeHost(committed.StoreRoot);
        var updater = S5TestSupport.CreateUpdater(lab, committed.StoreRoot, host, out _);
        var path = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");

        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V2Version,
            LocalPackagePath = path,
            RequiresSession = true,
        });

        Assert.True(outcome.Succeeded, outcome.ReasonCode + ": " + outcome.Detail);
        var snapshot = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
        Assert.Equal(2, snapshot.Generation);
        Assert.Equal(S3Lab.V2Version, snapshot.CommittedActiveVersion);
        Assert.Equal(S3Lab.V1Version, snapshot.PreviousGoodVersion);
        Assert.Equal(PluginVersionState.Retained, snapshot.Versions[S3Lab.V1Version].State);
        Assert.Equal(PluginVersionState.Active, snapshot.Versions[S3Lab.V2Version].State);
        Assert.True(snapshot.Transaction.ServiceReady);
        Assert.Equal(RoutePublication.Published, snapshot.Transaction.RoutePublication);
        Assert.Equal(S3Lab.V2Version, host.PublishedVersions.Last());
        Assert.False(File.Exists(Path.Combine(committed.StoreRoot, "plugins", S3Lab.PluginId, "readiness.json")));
        Assert.False(File.Exists(Path.Combine(committed.StoreRoot, "plugins", S3Lab.PluginId, "active.json.next")));
    }

    [Fact]
    public async Task Busy_stop_gate_restores_the_old_transaction_without_T10()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-busy", lab.V1Package);
        var host = new S5FakeHost(committed.StoreRoot) { StopBehavior = S5StopBehavior.Busy };
        var updater = S5TestSupport.CreateUpdater(lab, committed.StoreRoot, host, out _);
        var path = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");

        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V2Version,
            LocalPackagePath = path,
        });

        Assert.False(outcome.Succeeded);
        Assert.Equal(UpdateReasonCodes.StopGateBusy, outcome.ReasonCode);
        var snapshot = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
        Assert.Equal(1, snapshot.Generation);
        Assert.Equal(S3Lab.V1Version, snapshot.CommittedActiveVersion);
        Assert.Equal(TransactionState.Committed, snapshot.Transaction.State);
        Assert.True(snapshot.Transaction.ServiceReady);
        Assert.Equal(RoutePublication.Published, snapshot.Transaction.RoutePublication);
        Assert.Null(snapshot.PreTrialService);
        Assert.Null(snapshot.CandidateVersion);
        Assert.Empty(host.PublishedVersions);
    }

    [Fact]
    public async Task Unhealthy_trial_aborts_prepared_and_keeps_old_version()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-trial-unhealthy", lab.V1Package);
        var host = new S5FakeHost(committed.StoreRoot) { TrialBehavior = S5TrialBehavior.Unhealthy };
        var updater = S5TestSupport.CreateUpdater(lab, committed.StoreRoot, host, out _);
        var path = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");

        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V2Version,
            LocalPackagePath = path,
        });

        Assert.False(outcome.Succeeded);
        Assert.Equal(UpdateReasonCodes.TrialUnhealthy, outcome.ReasonCode);
        var snapshot = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
        Assert.Equal(1, snapshot.Generation);
        Assert.Equal(S3Lab.V1Version, snapshot.CommittedActiveVersion);
        Assert.Equal(TransactionState.Committed, snapshot.Transaction.State);
        Assert.True(snapshot.Transaction.ServiceReady);
        Assert.Equal(RoutePublication.Published, snapshot.Transaction.RoutePublication);
        Assert.DoesNotContain(S3Lab.V2Version, host.PublishedVersions);
        Assert.Contains(S3Lab.V1Version, host.PublishedVersions);
    }

    [Fact]
    public async Task Pending_trial_release_blocks_formal_start_and_recovers_old_version()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-trial-pending", lab.V1Package);
        var host = new S5FakeHost(committed.StoreRoot) { TrialBehavior = S5TrialBehavior.ReleasePending };
        var updater = S5TestSupport.CreateUpdater(lab, committed.StoreRoot, host, out _);
        var path = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");

        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V2Version,
            LocalPackagePath = path,
        });

        Assert.True(outcome.RolledBack);
        Assert.DoesNotContain(S3Lab.V2Version, host.StartedVersions);
        var snapshot = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
        Assert.Equal(S3Lab.V1Version, snapshot.CommittedActiveVersion);
        Assert.NotEqual(TransactionState.RunningTrial, snapshot.Transaction.State);
    }

    [Fact]
    public async Task Pending_old_unload_is_not_treated_as_restorable_published_state()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-stop-pending", lab.V1Package);
        var host = new S5FakeHost(committed.StoreRoot) { StopBehavior = S5StopBehavior.Pending };
        var updater = S5TestSupport.CreateUpdater(lab, committed.StoreRoot, host, out _);
        var path = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");

        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V2Version,
            LocalPackagePath = path,
        });

        Assert.False(outcome.Succeeded);
        Assert.Equal(UpdateReasonCodes.StopUnloadPending, outcome.ReasonCode);
        Assert.Equal(0, host.TrialStartCalls);
        Assert.Equal(0, host.AbortCalls);
        var snapshot = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
        Assert.Equal(TransactionState.Prepared, snapshot.Transaction.State);
        Assert.NotEqual(TransactionState.RunningTrial, snapshot.Transaction.State);
    }

    [Fact]
    public async Task T12_fallback_awaiting_session_keeps_old_pointer_without_disabling()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-t12-awaiting", lab.V1Package);
        var host = new S5FakeHost(committed.StoreRoot)
        {
            FormalOverride = (_, version) => version == S3Lab.V2Version
                ? FormalStartResult.Reject(UpdateReasonCodes.FormalStartFailed, "v2 start fails")
                : FormalStartResult.AwaitSession("no interactive session"),
        };
        var updater = S5TestSupport.CreateUpdater(lab, committed.StoreRoot, host, out _);
        var path = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");

        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V2Version,
            LocalPackagePath = path,
        });

        Assert.False(outcome.Succeeded);
        Assert.True(outcome.AwaitingSession);
        Assert.Equal(UpdateReasonCodes.AwaitingSession, outcome.ReasonCode);
        var snapshot = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
        Assert.True(snapshot.Generation >= 2);
        Assert.Equal(S3Lab.V1Version, snapshot.CommittedActiveVersion);
        Assert.False(snapshot.Disabled);
        Assert.Equal(StartPhase.AwaitingSession, snapshot.Transaction.StartPhase);
        Assert.Equal(TransactionState.RolledBack, snapshot.Transaction.State);
        Assert.DoesNotContain(S3Lab.V1Version, host.PublishedVersions);
    }

    [Fact]
    public async Task Prepared_abort_awaiting_session_preserves_old_generation_and_pointer()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-abort-awaiting", lab.V1Package);
        var sourceTxn = S5TestSupport.Read(committed.Store!, S3Lab.PluginId).Transaction.Id;
        var host = new S5FakeHost(committed.StoreRoot)
        {
            TrialBehavior = S5TrialBehavior.Unhealthy,
            FormalOverride = (_, version) => version == S3Lab.V1Version
                ? FormalStartResult.AwaitSession("no interactive session")
                : null,
        };
        var updater = S5TestSupport.CreateUpdater(lab, committed.StoreRoot, host, out _);
        var path = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");

        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V2Version,
            LocalPackagePath = path,
        });

        Assert.True(outcome.AwaitingSession, outcome.ReasonCode + ": " + outcome.Detail);
        Assert.Equal(sourceTxn, outcome.TransactionId);
        var snapshot = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
        Assert.Equal(sourceTxn, snapshot.Transaction.Id);
        Assert.Equal(1, snapshot.Generation);
        Assert.Equal(S3Lab.V1Version, snapshot.CommittedActiveVersion);
        Assert.Equal(StartPhase.AwaitingSession, snapshot.Transaction.StartPhase);
        Assert.False(snapshot.Disabled);
    }

    [Fact]
    public async Task Formal_start_failure_rolls_back_to_previous_good()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-rollback", lab.V1Package);
        var host = new S5FakeHost(committed.StoreRoot)
        {
            FormalOverride = (_, version) => version == S3Lab.V2Version
                ? FormalStartResult.Reject(UpdateReasonCodes.FormalStartFailed, "fake formal start failure")
                : null,
        };
        var updater = S5TestSupport.CreateUpdater(lab, committed.StoreRoot, host, out _);
        var path = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");

        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V2Version,
            LocalPackagePath = path,
        });

        Assert.True(outcome.RolledBack, outcome.ReasonCode + ": " + outcome.Detail);
        var snapshot = S5TestSupport.Read(committed.Store!, S3Lab.PluginId);
        Assert.Equal(3, snapshot.Generation);
        Assert.Equal(S3Lab.V1Version, snapshot.CommittedActiveVersion);
        Assert.Equal(TransactionState.RolledBack, snapshot.Transaction.State);
        Assert.True(snapshot.Transaction.ServiceReady);
        Assert.Equal(RoutePublication.Published, snapshot.Transaction.RoutePublication);
        Assert.Equal(PluginVersionState.Quarantined, snapshot.Versions[S3Lab.V2Version].State);
        Assert.Equal(S3Lab.V1Version, host.PublishedVersions.Last());
        Assert.True(Directory.Exists(Path.Combine(committed.StoreRoot, "plugins", S3Lab.PluginId, "quarantine")));
    }

    [Fact]
    public async Task First_install_failure_with_no_previous_good_disables_the_plugin()
    {
        var lab = await S3Lab.GetAsync();
        var root = lab.NewCase("s5-first-fail");
        var storeRoot = Path.Combine(root, "store");
        Directory.CreateDirectory(storeRoot);
        var host = new S5FakeHost(storeRoot)
        {
            FormalOverride = (_, _) => FormalStartResult.Reject(UpdateReasonCodes.FormalStartFailed, "fake formal start failure"),
        };
        var updater = S5TestSupport.CreateUpdater(lab, storeRoot, host, out _);
        var path = S5TestSupport.WritePackage(lab.V1Package, root, "v1");

        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V1Version,
            LocalPackagePath = path,
        });

        Assert.False(outcome.Succeeded);
        Assert.True(outcome.RolledBack);
        Assert.Equal(UpdateReasonCodes.NoPreviousGood, outcome.ReasonCode);
        var snapshot = S5TestSupport.Read(new StateStore(storeRoot), S3Lab.PluginId);
        Assert.True(snapshot.Disabled);
        Assert.Null(snapshot.CommittedActiveVersion);
        Assert.Equal(2, snapshot.Generation);
        Assert.Equal(RoutePublication.Failed, snapshot.Transaction.RoutePublication);
        Assert.False(snapshot.Transaction.ServiceReady);
    }

    [Fact]
    public async Task Concurrent_winner_during_trial_is_never_overwritten()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-concurrent", lab.V1Package);
        var store = committed.Store!;
        var host = new S5FakeHost(committed.StoreRoot);
        string winnerTxn = "winner-" + Guid.NewGuid().ToString("N")[..8];
        host.DuringStop = () =>
        {
            var current = S5TestSupport.Read(store, S3Lab.PluginId);
            var winner = current with
            {
                Revision = current.Revision + 1,
                CandidateVersion = null,
                PreTrialService = null,
                Transaction = current.Transaction with
                {
                    Id = winnerTxn,
                    State = TransactionState.Committed,
                    ServiceReady = true,
                    StartPhase = StartPhase.Started,
                    RoutePublication = RoutePublication.Published,
                    Reason = "concurrent-winner",
                },
                UpdatedAt = DateTime.UtcNow,
            };
            store.Commit(S5TestSupport.Cas(current, winner));
        };
        var updater = S5TestSupport.CreateUpdater(lab, committed.StoreRoot, host, out _);
        var path = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");

        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V2Version,
            LocalPackagePath = path,
        });

        Assert.False(outcome.Succeeded);
        Assert.Equal(UpdateReasonCodes.StateConflict, outcome.ReasonCode);
        var snapshot = S5TestSupport.Read(store, S3Lab.PluginId);
        Assert.Equal(winnerTxn, snapshot.Transaction.Id);
        Assert.Equal(1, snapshot.Generation);
        Assert.Equal(S3Lab.V1Version, snapshot.CommittedActiveVersion);
        Assert.Empty(host.PublishedVersions);
    }

    [Fact]
    public async Task Concurrent_winner_after_T10_is_not_rolled_back_by_T12()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-concurrent-rollback", lab.V1Package);
        var store = committed.Store!;
        var host = new S5FakeHost(committed.StoreRoot);
        var winnerTxn = "winner-after-t10-" + Guid.NewGuid().ToString("N")[..6];
        host.FormalOverride = (_, version) =>
        {
            if (version != S3Lab.V2Version)
                return null;

            var current = S5TestSupport.Read(store, S3Lab.PluginId);
            var winner = current with
            {
                Revision = current.Revision + 1,
                Transaction = current.Transaction with
                {
                    Id = winnerTxn,
                    State = TransactionState.Committed,
                    ServiceReady = true,
                    StartPhase = StartPhase.Started,
                    RoutePublication = RoutePublication.Published,
                    Reason = "concurrent-winner",
                },
                UpdatedAt = DateTime.UtcNow,
            };
            store.Commit(S5TestSupport.Cas(current, winner));
            return FormalStartResult.Reject(UpdateReasonCodes.FormalStartFailed, "fake formal start failure after a concurrent winner");
        };
        var updater = S5TestSupport.CreateUpdater(lab, committed.StoreRoot, host, out _);
        var path = S5TestSupport.WritePackage(lab.V2Package, committed.Root, "v2");

        var outcome = await updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V2Version,
            LocalPackagePath = path,
        });

        Assert.False(outcome.Succeeded);
        Assert.Equal(UpdateReasonCodes.StateConflict, outcome.ReasonCode);
        var snapshot = S5TestSupport.Read(store, S3Lab.PluginId);
        Assert.Equal(winnerTxn, snapshot.Transaction.Id);
        Assert.Equal(2, snapshot.Generation);
        Assert.Equal(S3Lab.V2Version, snapshot.CommittedActiveVersion);
        Assert.True(snapshot.Transaction.ServiceReady);
        Assert.Equal(RoutePublication.Published, snapshot.Transaction.RoutePublication);
        Assert.Equal(PluginVersionState.Retained, snapshot.Versions[S3Lab.V1Version].State);
        Assert.Empty(host.PublishedVersions);
    }

    [Fact]
    public async Task B2_T12_forward_dependency_drift_is_rejected_by_the_real_precheck()
    {
        const string dependencyId = S3Lab.OtherPluginId;
        var lab = await S3Lab.GetAsync();
        var dependencyV1 = await lab.BuildPackageForPluginAsync(dependencyId, "1.0.0");
        var dependencyCase = await lab.SeedAsync("b2-dependency", dependencyV1, pluginId: dependencyId);
        var targetV1 = await lab.BuildPackageForPluginAsync(S3Lab.PluginId, S3Lab.V1Version);
        var targetV2 = await lab.BuildPackageForPluginAsync(
            S3Lab.PluginId, S3Lab.V2Version,
            dependencies: [(dependencyId, "1.0.0", "1.0.0")]);
        var target = await lab.SeedAsync("b2-target", targetV1);

        var store = new StateStore(target.StoreRoot);
        _ = store.BootstrapPlugin(new PluginId(dependencyId));
        var dependencyVerified = await lab.CreateVerifier().VerifyForImportAsync(PackageVerificationRequest.For(dependencyCase.PackagePath));
        Assert.True(dependencyVerified.Result.Accepted, dependencyVerified.Result.ReasonCode + ": " + string.Join("; ", dependencyVerified.Result.Diagnostics));
        var dependencyImport = await new PackageImporter().ImportAsync(dependencyVerified.Package!, target.StoreRoot, "b2dep");
        Assert.True(dependencyImport.Imported, dependencyImport.ReasonCode + ": " + string.Join("; ", dependencyImport.Diagnostics));
        var empty = S5TestSupport.Read(store, dependencyId);
        var dependencySnapshot = S5TestSupport.Read(dependencyCase.Store!, dependencyId);
        var installed = empty with
        {
            Generation = 1,
            Revision = 1,
            CommittedActiveVersion = dependencySnapshot.CommittedActiveVersion,
            CommittedPackageHash = dependencySnapshot.CommittedPackageHash,
            CommittedManifestHash = dependencySnapshot.CommittedManifestHash,
            Versions = dependencySnapshot.Versions,
            Transaction = new PluginTransactionInfo(
                "b2-dep-initial", TransactionState.Committed, true, StartPhase.Started, RoutePublication.Published, 0, 1, "install"),
            Trust = dependencySnapshot.Trust,
            Disabled = false,
            UpdatedAt = DateTime.UtcNow,
        };
        var dependencyCommit = store.Commit(S5TestSupport.Cas(empty, installed));
        Assert.Equal(installed.Generation, dependencyCommit.Next.Generation);

        var host = new S5FakeHost(target.StoreRoot)
        {
            FormalOverride = (_, version) => version == S3Lab.V2Version
                ? FormalStartResult.Reject(UpdateReasonCodes.FormalStartFailed, "B2 forced formal start failure")
                : null,
        };
        var verifier = lab.CreateVerifier(dependencies: new StoreDependencyCatalog(target.StoreRoot));
        var updater = S5TestSupport.CreateUpdater(lab, target.StoreRoot, host, out _, verifier);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        updater.TestAfterT12Evidence = async () =>
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
        };

        var package = S5TestSupport.WritePackage(targetV2, target.Root, "v2-dependency");
        var apply = updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V2Version,
            LocalPackagePath = package,
            TransactionId = "b2-target-txn",
        }).AsTask();

        var first = await Task.WhenAny(entered.Task, apply, Task.Delay(TimeSpan.FromSeconds(30)));
        if (first != entered.Task)
        {
            if (apply.IsCompleted)
            {
                var early = await apply;
                throw new InvalidOperationException("T12 barrier not reached: " + early.ReasonCode + ": " + early.Detail);
            }
            throw new InvalidOperationException("T12 barrier not reached within 30s");
        }
        var dependencyBefore = S5TestSupport.Read(store, dependencyId);
        var dependencyV2Bytes = await lab.BuildPackageForPluginAsync(dependencyId, "2.0.0");
        var dependencyV2Verified = await lab.CreateVerifier(dependencies: new StoreDependencyCatalog(target.StoreRoot))
            .VerifyForImportAsync(PackageVerificationRequest.For(
                S5TestSupport.WritePackage(dependencyV2Bytes, target.Root, "dep-v2")));
        Assert.True(dependencyV2Verified.Result.Accepted, dependencyV2Verified.Result.ReasonCode + ": " + string.Join("; ", dependencyV2Verified.Result.Diagnostics));
        var dependencyV2Import = await new PackageImporter().ImportAsync(dependencyV2Verified.Package!, target.StoreRoot, "b2dep2");
        Assert.True(dependencyV2Import.Imported, dependencyV2Import.ReasonCode + ": " + string.Join("; ", dependencyV2Import.Diagnostics));
        var versions = new Dictionary<string, PluginVersionInfo>(dependencyBefore.Versions, StringComparer.Ordinal)
        {
            ["1.0.0"] = dependencyBefore.Versions["1.0.0"] with { State = PluginVersionState.Retained },
            ["2.0.0"] = new PluginVersionInfo(PluginVersionState.Active, dependencyV2Verified.Package!.Identity.PackageHash,
                dependencyV2Verified.Result.Signer?.KeyId ?? string.Empty),
        };
        var dependencyV2 = dependencyBefore with
        {
            Generation = dependencyBefore.Generation + 1,
            Revision = dependencyBefore.Revision + 1,
            CommittedActiveVersion = "2.0.0",
            CommittedPackageHash = dependencyV2Verified.Package.Identity.PackageHash,
            CommittedManifestHash = dependencyV2Verified.Package.Manifest.Sha256,
            Versions = versions,
            Transaction = new PluginTransactionInfo(
                "b2-dependency-winner", TransactionState.Committed, true, StartPhase.Started, RoutePublication.Published,
                dependencyBefore.Generation, dependencyBefore.Generation + 1, "b2-winner"),
            Trust = dependencyBefore.Trust,
            UpdatedAt = DateTime.UtcNow,
        };
        _ = store.Commit(S5TestSupport.Cas(dependencyBefore, dependencyV2));
        release.TrySetResult();

        var outcome = await apply.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.False(outcome.Succeeded);
        Assert.Contains(outcome.ReasonCode, new[] { UpdateReasonCodes.StateConflict, UpdateReasonCodes.RollbackFailed, UpdateReasonCodes.RevalidationFailed });

        var targetAfter = S5TestSupport.Read(store, S3Lab.PluginId);
        if (targetAfter.Disabled)
            Assert.Null(targetAfter.CommittedActiveVersion);
        else
            Assert.Equal(S3Lab.V2Version, targetAfter.CommittedActiveVersion);
        Assert.NotEqual(S3Lab.V1Version, targetAfter.CommittedActiveVersion);
        if (!targetAfter.Disabled)
            Assert.NotEqual(TransactionState.RolledBack, targetAfter.Transaction.State);
        Assert.Empty(host.PublishedVersions);

        var dependencyAfter = S5TestSupport.Read(store, dependencyId);
        Assert.Equal("2.0.0", dependencyAfter.CommittedActiveVersion);
        Assert.Equal("b2-dependency-winner", dependencyAfter.Transaction.Id);
        Assert.Equal(dependencyV2.Generation, dependencyAfter.Generation);
        Assert.Equal(dependencyV2.CommittedPackageHash, dependencyAfter.CommittedPackageHash);
    }

    [Fact]
    public async Task B2_T12_reverse_new_installed_plugin_appearing_is_rejected()
    {
        const string dependencyId = S3Lab.OtherPluginId;
        var lab = await S3Lab.GetAsync();
        var dependencyCase = await lab.SeedAsync("b2-reverse-dep", await lab.BuildPackageForPluginAsync(dependencyId, "1.0.0"), pluginId: dependencyId);
        var targetV1 = await lab.BuildPackageForPluginAsync(S3Lab.PluginId, S3Lab.V1Version);
        var targetV2 = await lab.BuildPackageForPluginAsync(S3Lab.PluginId, S3Lab.V2Version);
        var target = await lab.SeedAsync("b2-reverse-target", targetV1);
        var host = new S5FakeHost(target.StoreRoot)
        {
            FormalOverride = (_, version) => version == S3Lab.V2Version
                ? FormalStartResult.Reject(UpdateReasonCodes.FormalStartFailed, "B2 reverse forced formal start failure")
                : null,
        };
        var verifier = lab.CreateVerifier(dependencies: new StoreDependencyCatalog(target.StoreRoot));
        var updater = S5TestSupport.CreateUpdater(lab, target.StoreRoot, host, out _, verifier);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        updater.TestAfterT12Evidence = async () =>
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
        };
        var package = S5TestSupport.WritePackage(lab.V2Package, target.Root, "v2-reverse");
        var apply = updater.ApplyAsync(new PluginUpdateRequest
        {
            PluginId = new PluginId(S3Lab.PluginId),
            Version = S3Lab.V2Version,
            LocalPackagePath = package,
            TransactionId = "b2-reverse-txn",
        }).AsTask();

        var first = await Task.WhenAny(entered.Task, apply, Task.Delay(TimeSpan.FromSeconds(30)));
        Assert.True(first == entered.Task, "T12 barrier not reached; outcome=" + (apply.IsCompleted ? (await apply).ReasonCode : "running"));
        try
        {
            var store = new StateStore(target.StoreRoot);
            _ = store.BootstrapPlugin(new PluginId(dependencyId));
            var verified = await lab.CreateVerifier().VerifyForImportAsync(PackageVerificationRequest.For(dependencyCase.PackagePath));
            Assert.True(verified.Result.Accepted, verified.Result.ReasonCode);
            var import = await new PackageImporter().ImportAsync(verified.Package!, target.StoreRoot, "b2-reverse-dep");
            Assert.True(import.Imported, import.ReasonCode);
            var empty = S5TestSupport.Read(store, dependencyId);
            var depSnapshot = S5TestSupport.Read(dependencyCase.Store!, dependencyId);
            var installed = empty with
            {
                Generation = 1,
                Revision = 1,
                CommittedActiveVersion = depSnapshot.CommittedActiveVersion,
                CommittedPackageHash = depSnapshot.CommittedPackageHash,
                CommittedManifestHash = depSnapshot.CommittedManifestHash,
                Versions = depSnapshot.Versions,
                Transaction = new PluginTransactionInfo("b2-reverse-winner", TransactionState.Committed, true, StartPhase.Started, RoutePublication.Published, 0, 1, "install"),
                Trust = depSnapshot.Trust,
                UpdatedAt = DateTime.UtcNow,
            };
            _ = store.Commit(S5TestSupport.Cas(empty, installed));
            release.TrySetResult();

            var outcome = await apply.WaitAsync(TimeSpan.FromSeconds(60));
            Assert.False(outcome.Succeeded);
            var after = S5TestSupport.Read(store, S3Lab.PluginId);
            Assert.True(after.Disabled || after.CommittedActiveVersion == S3Lab.V2Version, $"active={after.CommittedActiveVersion} disabled={after.Disabled}");
            Assert.NotEqual(S3Lab.V1Version, after.CommittedActiveVersion);
            Assert.Empty(host.PublishedVersions);
            Assert.Equal("b2-reverse-winner", S5TestSupport.Read(store, dependencyId).Transaction.Id);
        }
        finally
        {
            release.TrySetResult();
            if (!apply.IsCompleted)
                await apply.WaitAsync(TimeSpan.FromSeconds(60));
        }
    }

    private sealed class StoreDependencyCatalog(string storeRoot) : IDependencyCatalog
    {
        private readonly StateStore _store = new(storeRoot);

        public bool TryGetInstalledVersion(string pluginId, out string version)
        {
            var snapshot = _store.ReadActiveSnapshot(new PluginId(pluginId));
            version = snapshot?.CommittedActiveVersion ?? string.Empty;
            return version.Length > 0;
        }

        public IReadOnlyList<HIS.Portal.SDK.Manifest.PluginDependency> GetDependencies(string pluginId) => [];
    }

    private static int IndexOf(PluginUpdateOutcome outcome, string step) =>
        outcome.Steps.ToList().FindIndex(item => string.Equals(item.Name, step, StringComparison.Ordinal));
}

public sealed class P2_072_RecoveryTests
{
    [Fact]
    public async Task Prepared_with_matching_marker_restores_old_without_generation_change()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-recover-prepared", lab.V1Package);
        var store = committed.Store!;
        var marker = S5TestSupport.CommitTrialMarker(
            store,
            S5TestSupport.Read(store, S3Lab.PluginId),
            S3Lab.V2Version,
            "sha256:" + new string('a', 64),
            runningTrial: false,
            includeMarker: true);
        Assert.Equal(TransactionState.Prepared, marker.Transaction.State);

        var host = new S5FakeHost(committed.StoreRoot);
        var updater = S5TestSupport.CreateUpdater(lab, committed.StoreRoot, host, out _);
        var runner = new RecoveryRunner(committed.StoreRoot, updater);
        var result = await runner.RecoverAsync(new PluginId(S3Lab.PluginId));

        Assert.True(result.Succeeded, result.Outcome + ": " + result.ReasonCode + ": " + result.Detail);
        var snapshot = S5TestSupport.Read(store, S3Lab.PluginId);
        Assert.Equal(1, snapshot.Generation);
        Assert.Equal(S3Lab.V1Version, snapshot.CommittedActiveVersion);
        Assert.Equal(TransactionState.Committed, snapshot.Transaction.State);
        Assert.True(snapshot.Transaction.ServiceReady);
        Assert.Equal(RoutePublication.Published, snapshot.Transaction.RoutePublication);
        Assert.Null(snapshot.PreTrialService);
        Assert.Equal(S3Lab.V1Version, host.PublishedVersions.Last());
    }

    [Fact]
    public async Task Prepared_marker_without_historical_source_identity_fails_closed()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-recover-marker-source", lab.V1Package);
        var store = committed.Store!;
        var current = S5TestSupport.Read(store, S3Lab.PluginId);
        var forged = current with
        {
            Revision = current.Revision + 1,
            CandidateVersion = S3Lab.V2Version,
            PreTrialService = new PreTrialServiceInfo(
                current.Generation,
                "9.9.9",
                current.CommittedPackageHash!,
                current.CommittedManifestHash!,
                current.Transaction.Id,
                current.Transaction.State.ToString(),
                current.Transaction.ServiceReady,
                current.Transaction.RoutePublication?.ToString() ?? "None",
                current.SnapshotHash,
                DateTime.UtcNow),
            Transaction = current.Transaction with
            {
                Id = "forged-" + Guid.NewGuid().ToString("N")[..8],
                State = TransactionState.Prepared,
                Reason = "forged-marker",
            },
            UpdatedAt = DateTime.UtcNow,
        };

        var error = Assert.Throws<StateValidationException>(() =>
            store.Commit(S5TestSupport.Cas(current, forged, JournalEvents.Intent)));
        Assert.Equal(StateReasonCodes.RecoveryConflict, error.Code);
        Assert.Equal(S3Lab.V1Version, S5TestSupport.Read(store, S3Lab.PluginId).CommittedActiveVersion);
    }

    [Fact]
    public async Task Prepared_marker_missing_with_committed_version_fails_closed()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-recover-marker-missing", lab.V1Package);
        var store = committed.Store!;
        _ = S5TestSupport.CommitTrialMarker(
            store,
            S5TestSupport.Read(store, S3Lab.PluginId),
            S3Lab.V2Version,
            "sha256:" + new string('b', 64),
            runningTrial: false,
            includeMarker: false);

        var host = new S5FakeHost(committed.StoreRoot);
        var updater = S5TestSupport.CreateUpdater(lab, committed.StoreRoot, host, out _);
        var runner = new RecoveryRunner(committed.StoreRoot, updater);
        _ = await runner.RecoverAsync(new PluginId(S3Lab.PluginId));

        var snapshot = S5TestSupport.Read(store, S3Lab.PluginId);
        Assert.True(snapshot.Disabled);
        Assert.Equal(RoutePublication.Failed, snapshot.Transaction.RoutePublication);
        Assert.False(snapshot.Transaction.ServiceReady);
        Assert.Empty(host.PublishedVersions);
    }

    [Fact]
    public async Task RollbackPending_continues_T12_and_publishes_previous_good()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-recover-rollback", lab.V1Package);
        var store = committed.Store!;
        var current = S5TestSupport.Read(store, S3Lab.PluginId);
        var v2Hash = "sha256:" + new string('c', 64);
        var t10 = current with
        {
            Generation = current.Generation + 1,
            Revision = current.Revision + 1,
            CommittedActiveVersion = S3Lab.V2Version,
            CommittedPackageHash = v2Hash,
            CommittedManifestHash = new string('d', 64),
            PreviousGoodVersion = S3Lab.V1Version,
            CandidateVersion = null,
            PreTrialService = null,
            Versions = new Dictionary<string, PluginVersionInfo>(StringComparer.Ordinal)
            {
                [S3Lab.V1Version] = current.Versions[S3Lab.V1Version] with { State = PluginVersionState.Retained },
                [S3Lab.V2Version] = new PluginVersionInfo(PluginVersionState.Active, v2Hash, "test"),
            },
            Transaction = new PluginTransactionInfo("txn-t10", TransactionState.Committed, false, StartPhase.Starting, RoutePublication.None, current.Generation, current.Generation + 1, "T10"),
            UpdatedAt = DateTime.UtcNow,
        };
        current = store.Commit(S5TestSupport.Cas(current, t10)).Next;
        var pending = current with
        {
            Revision = current.Revision + 1,
            Transaction = current.Transaction with
            {
                State = TransactionState.RollbackPending,
                RoutePublication = RoutePublication.Failed,
                ServiceReady = false,
                Reason = "T10b",
            },
            UpdatedAt = DateTime.UtcNow,
        };
        _ = store.Commit(S5TestSupport.Cas(current, pending, JournalEvents.RollbackStarted)).Next;

        var host = new S5FakeHost(committed.StoreRoot);
        var updater = S5TestSupport.CreateUpdater(lab, committed.StoreRoot, host, out _);
        var runner = new RecoveryRunner(committed.StoreRoot, updater);
        var result = await runner.RecoverAsync(new PluginId(S3Lab.PluginId));

        Assert.True(result.Succeeded, result.Outcome + ": " + result.ReasonCode + ": " + result.Detail);
        var snapshot = S5TestSupport.Read(store, S3Lab.PluginId);
        Assert.Equal(3, snapshot.Generation);
        Assert.Equal(S3Lab.V1Version, snapshot.CommittedActiveVersion);
        Assert.Equal(TransactionState.RolledBack, snapshot.Transaction.State);
        Assert.True(snapshot.Transaction.ServiceReady);
        Assert.Equal(RoutePublication.Published, snapshot.Transaction.RoutePublication);
        Assert.Equal(PluginVersionState.Quarantined, snapshot.Versions[S3Lab.V2Version].State);
        Assert.Equal(S3Lab.V1Version, host.PublishedVersions.Last());
    }

    [Fact]
    public async Task Publishing_with_service_ready_true_fails_closed()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-recover-publishing", lab.V1Package);
        var store = committed.Store!;
        var current = S5TestSupport.Read(store, S3Lab.PluginId);
        var publishing = current with
        {
            Revision = current.Revision + 1,
            Transaction = current.Transaction with
            {
                ServiceReady = true,
                StartPhase = StartPhase.Started,
                RoutePublication = RoutePublication.Publishing,
                Reason = "stuck-p1",
            },
            UpdatedAt = DateTime.UtcNow,
        };
        _ = store.Commit(S5TestSupport.Cas(current, publishing)).Next;

        var host = new S5FakeHost(committed.StoreRoot);
        var updater = S5TestSupport.CreateUpdater(lab, committed.StoreRoot, host, out _);
        var runner = new RecoveryRunner(committed.StoreRoot, updater);
        _ = await runner.RecoverAsync(new PluginId(S3Lab.PluginId));

        var snapshot = S5TestSupport.Read(store, S3Lab.PluginId);
        Assert.True(snapshot.Disabled);
        Assert.False(snapshot.Transaction.ServiceReady);
        Assert.Equal(RoutePublication.Failed, snapshot.Transaction.RoutePublication);
        Assert.Empty(host.PublishedVersions);
    }

    [Fact]
    public async Task Repeated_recovery_makes_no_new_commits()
    {
        var lab = await S3Lab.GetAsync();
        var committed = await lab.SeedAsync("s5-recover-idempotent", lab.V1Package);
        var store = committed.Store!;
        _ = S5TestSupport.CommitTrialMarker(
            store,
            S5TestSupport.Read(store, S3Lab.PluginId),
            S3Lab.V2Version,
            "sha256:" + new string('e', 64),
            runningTrial: false,
            includeMarker: true);

        var host = new S5FakeHost(committed.StoreRoot);
        var updater = S5TestSupport.CreateUpdater(lab, committed.StoreRoot, host, out _);
        var runner = new RecoveryRunner(committed.StoreRoot, updater);
        _ = await runner.RecoverAsync(new PluginId(S3Lab.PluginId));
        var afterFirst = S5TestSupport.Read(store, S3Lab.PluginId);
        _ = await runner.RecoverAsync(new PluginId(S3Lab.PluginId));
        var afterSecond = S5TestSupport.Read(store, S3Lab.PluginId);

        Assert.Equal(afterFirst.Revision, afterSecond.Revision);
        Assert.Equal(afterFirst.Generation, afterSecond.Generation);
        Assert.Equal(afterFirst.SnapshotHash, afterSecond.SnapshotHash);
    }

    [Fact]
    public async Task First_install_prepared_without_marker_is_cleared_and_disabled()
    {
        var lab = await S3Lab.GetAsync();
        var root = lab.NewCase("s5-recover-first");
        var storeRoot = Path.Combine(root, "store");
        Directory.CreateDirectory(storeRoot);
        var store = new StateStore(storeRoot);
        store.BootstrapPlugin(new PluginId(S3Lab.PluginId));
        var current = S5TestSupport.Read(store, S3Lab.PluginId);
        var prepared = current with
        {
            Revision = current.Revision + 1,
            CandidateVersion = S3Lab.V1Version,
            PreTrialService = null,
            Transaction = current.Transaction with
            {
                Id = "txn-first-prepared",
                State = TransactionState.Prepared,
                Reason = "Prepared",
            },
            UpdatedAt = DateTime.UtcNow,
        };
        _ = store.Commit(S5TestSupport.Cas(current, prepared, JournalEvents.Intent)).Next;

        var host = new S5FakeHost(storeRoot);
        var updater = S5TestSupport.CreateUpdater(lab, storeRoot, host, out _);
        var runner = new RecoveryRunner(storeRoot, updater);
        var result = await runner.RecoverAsync(new PluginId(S3Lab.PluginId));

        Assert.False(result.Succeeded);
        var snapshot = S5TestSupport.Read(store, S3Lab.PluginId);
        Assert.True(snapshot.Disabled);
        Assert.Null(snapshot.CommittedActiveVersion);
        Assert.Equal(RoutePublication.Failed, snapshot.Transaction.RoutePublication);
        Assert.Empty(host.PublishedVersions);
    }
}
