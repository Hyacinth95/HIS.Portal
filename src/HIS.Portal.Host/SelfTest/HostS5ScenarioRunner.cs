using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using HIS.Portal.Host.Bootstrap;
using HIS.Portal.Host.Routing;
using HIS.Portal.Host.Shell;
using HIS.Portal.Host.Updates;
using HIS.Portal.Runtime.Routing;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;
using HIS.Portal.Updater.Updates;

namespace HIS.Portal.Host.SelfTest;

public sealed class S5ScenarioConfig
{
    public string Action { get; init; } = "verify";

    public string PluginId { get; init; } = "sample.neutral";

    public string Version { get; init; } = "1.0.0";

    public string? PackagePath { get; init; }

    public string? TransactionId { get; init; }

    public bool Login { get; init; }

    public bool RecoverFirst { get; init; }

    public bool Navigate { get; init; }

    public bool OpenBeforeUpdate { get; init; }

    public bool NavigateAfter { get; init; } = true;

    public bool? ExpectUpdateSuccess { get; init; }

    public string? ExpectedStartPhase { get; init; }

    public string? ExpectedRoutePublication { get; init; }

    public string? ExpectedCommittedVersion { get; init; }

    public bool? ExpectedDisabled { get; init; }

    public bool? ExpectedAwaitingSession { get; init; }

    public string RouteId { get; init; } = "main";

    public string InstanceKey { get; init; } = "default";

    public string? ExpectedNavigation { get; init; }

    public bool? ExpectedServiceReady { get; init; }

    public int? ExpectedGeneration { get; init; }

    public string? Fault { get; init; }

    public bool FailT10b { get; init; }

    public bool FailPrepare { get; init; }

    public string? DurableMarker { get; init; }

    public string? LockReadyMarker { get; init; }

    public bool AllowApplicationError { get; init; }

    public string? MarkerPath { get; init; }

    public required string OutputPath { get; init; }

    public string? ScreenshotPath { get; init; }

    public string Subject { get; init; } = "subject-neutral-s5";
}

/// <summary>
/// Explicit signed-neutral S5 scenario. It runs inside the real Host process with the real Avalonia
/// window, S4 session/lease/route composition, real runtime load contexts and real S1 trust
/// verification. It is only reachable through --nonproduction-lab --s5-scenario.
/// </summary>
public sealed class HostS5ScenarioRunner
{
    private readonly HostShellWindow _window;
    private readonly HostBootstrapper _host;
    private readonly HostS5Composition _s5;
    private readonly string _scenarioPath;

    public HostS5ScenarioRunner(HostShellWindow window, HostBootstrapper host, HostS5Composition s5, string scenarioPath)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _s5 = s5 ?? throw new ArgumentNullException(nameof(s5));
        _scenarioPath = scenarioPath;
    }

    public async Task<bool> RunAsync()
    {
        var config = JsonSerializer.Deserialize<S5ScenarioConfig>(
            await File.ReadAllTextAsync(_scenarioPath).ConfigureAwait(true),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("the S5 scenario JSON is empty");

        _host.Diagnostics.Record("s5", $"scenario '{config.Action}' started");
        if (config.Login)
            _s5.BeginNeutralSession(config.Subject);

        if (config.Fault is not null)
            InstallFault(config);
#if S5_TEST_HOOKS
        if (config.FailT10b)
            _s5.Updater.TestT10bPrecheck = (_, _) => (false, "UP-120 forced T10b CAS failure");
        _s5.UpdateHost.TestFailPrepare = config.FailPrepare;
        if (config.DurableMarker is not null)
        {
            _s5.Updater.TestAfterDurableCommit = async (snapshot, token) =>
            {
                if (!string.Equals(snapshot.CommittedActiveVersion, "2.0.0", StringComparison.Ordinal)
                    || snapshot.Transaction.State != TransactionState.Committed)
                    return;
                Directory.CreateDirectory(Path.GetDirectoryName(config.DurableMarker)!);
                await File.WriteAllTextAsync(config.DurableMarker, "durable", token).ConfigureAwait(false);
                if (config.LockReadyMarker is not null)
                {
                    for (var i = 0; i < 200 && !File.Exists(config.LockReadyMarker); i++)
                        await Task.Delay(50, token).ConfigureAwait(false);
                }
            };
        }
#endif

        PluginUpdateOutcome? update = null;
        var applicationError = (string?)null;
        RecoveryReport? recovery = null;
        HostNavigationOutcome? preUpdateNavigation = null;
        var key = PageKey.Create(config.PluginId, config.RouteId, config.InstanceKey);
        if (config.RecoverFirst)
            recovery = await _s5.RecoverAsync().ConfigureAwait(true);

        if (config.OpenBeforeUpdate && config.Navigate)
        {
            preUpdateNavigation = await _window.NavigateAsync(NavigationEntryKind.Menu, key).ConfigureAwait(true);
            _host.Diagnostics.Record("s5", $"pre-update navigation {preUpdateNavigation.Result} {preUpdateNavigation.ReasonCode}");
            await Task.Delay(150).ConfigureAwait(true);
            Dispatcher.UIThread.RunJobs();
        }

        if (config.Action is "install" or "update")
        {
            if (string.IsNullOrWhiteSpace(config.PackagePath))
                throw new InvalidOperationException("install/update requires packagePath");
            try
            {
                update = await _s5.Updater.ApplyAsync(
                    new PluginUpdateRequest
                    {
                        PluginId = new PluginId(config.PluginId),
                        Version = config.Version,
                        TransactionId = config.TransactionId,
                        LocalPackagePath = config.PackagePath,
                        RequiresSession = config.Login,
                    }).ConfigureAwait(true);
                _host.Diagnostics.Record("s5", $"update outcome: {update.ReasonCode ?? "ok"}; {update.Detail}");
            }
            catch (Exception ex)
            {
                applicationError = ex.GetType().Name + ": " + ex.GetBaseException().Message;
                _host.Diagnostics.Record("s5", "update threw: " + applicationError);
            }
        }
        else if (config.Action == "recover")
        {
            if (recovery is null)
                recovery = await _s5.RecoverAsync().ConfigureAwait(true);
            if (config.Login)
            {
                var resumed = await _s5.ResumeAwaitingAsync().ConfigureAwait(true);
                _host.Diagnostics.Record("s5", $"login resume: {resumed.Count} plugin(s)");
            }
        }

        var snapshot = ReadSnapshot(config.PluginId);
        long? fence = null;
        string? fenceSlot = null;
        try
        {
            var authoritative = new StateStore(_host.Options.StoreRoot).ReadAuthoritativeState(new PluginId(config.PluginId));
            fence = authoritative.HighestFence.Sequence;
            fenceSlot = authoritative.HighestSlot;
        }
        catch (Exception)
        {
        }
        string gateResult = "not-checked";
        string? gateReason = null;
        if (snapshot is not null)
        {
            var decision = await _s5.Security.Gate.CheckAsync(new RouteGateRequest(key), Guid.NewGuid().ToString("N")).ConfigureAwait(true);
            gateResult = decision.Eligibility.ToString();
            gateReason = decision.ReasonCode;
        }

        HostNavigationOutcome? navigation = preUpdateNavigation;
        if (config.Navigate && (!config.OpenBeforeUpdate || config.NavigateAfter))
        {
            navigation = await _window.NavigateAsync(NavigationEntryKind.Menu, key).ConfigureAwait(true);
            _host.Diagnostics.Record("s5", $"real navigation {navigation.Result} {navigation.ReasonCode}");
            await Task.Delay(150).ConfigureAwait(true);
            Dispatcher.UIThread.RunJobs();
        }

        string? screenshot = null;
        if (!string.IsNullOrWhiteSpace(config.ScreenshotPath))
        {
            screenshot = CaptureScreenshot(config.ScreenshotPath!);
            if (screenshot is not null)
                _host.Diagnostics.Record("s5", "screenshot: " + screenshot);
        }

        var expectedNavigation = config.ExpectedNavigation;
        var navigationOk = expectedNavigation is null
                           || (navigation is not null && string.Equals(navigation.Result.ToString(), expectedNavigation, StringComparison.OrdinalIgnoreCase));
        var stateOk = (config.ExpectedServiceReady is null || snapshot?.Transaction.ServiceReady == config.ExpectedServiceReady)
                      && (config.ExpectedGeneration is null || snapshot?.Generation == config.ExpectedGeneration)
                      && (config.ExpectedStartPhase is null || string.Equals(snapshot?.Transaction.StartPhase?.ToString(), config.ExpectedStartPhase, StringComparison.Ordinal))
                      && (config.ExpectedRoutePublication is null || string.Equals(snapshot?.Transaction.RoutePublication?.ToString() ?? "None", config.ExpectedRoutePublication, StringComparison.Ordinal))
                      && (config.ExpectedCommittedVersion is null || string.Equals(snapshot?.CommittedActiveVersion, config.ExpectedCommittedVersion, StringComparison.Ordinal))
                      && (config.ExpectedDisabled is null || snapshot?.Disabled == config.ExpectedDisabled)
                      && (config.ExpectedAwaitingSession is null || (update?.AwaitingSession ?? false) == config.ExpectedAwaitingSession);
        var updateOk = config.AllowApplicationError
            ? update is null && applicationError is not null
            : config.ExpectUpdateSuccess is null || (update is not null && update.Succeeded == config.ExpectUpdateSuccess);
        var result = new
        {
            schemaVersion = 1,
            action = config.Action,
            at = DateTimeOffset.UtcNow,
            ok = navigationOk && stateOk && updateOk,
            navigationOk,
            stateOk,
            updateOk,
            applicationError,
            pluginId = config.PluginId,
            update = update is null ? null : new
            {
                update.Succeeded,
                update.AwaitingSession,
                update.RolledBack,
                update.ReasonCode,
                update.Detail,
                update.TransactionId,
                update.Generation,
                update.ActiveVersion,
                update.RoutePublication,
                update.ServiceReady,
                steps = update.Steps.Select(step => new { step.Name, step.Ok, step.Detail, step.At }),
            },
            recovery = recovery?.Results.Select(entry => new
            {
                entry.PluginId,
                entry.Outcome,
                entry.ReasonCode,
                entry.Detail,
                entry.Generation,
                entry.ActiveVersion,
                entry.AwaitingSession,
            }),
            state = snapshot is null ? null : new
            {
                snapshot.Generation,
                snapshot.Revision,
                snapshot.CommittedActiveVersion,
                snapshot.CommittedPackageHash,
                snapshot.PreviousGoodVersion,
                snapshot.Disabled,
                transactionState = snapshot.Transaction.State.ToString(),
                snapshot.Transaction.ServiceReady,
                startPhase = snapshot.Transaction.StartPhase?.ToString(),
                routePublication = snapshot.Transaction.RoutePublication?.ToString(),
                snapshot.PreTrialService,
                versions = snapshot.Versions.ToDictionary(pair => pair.Key, pair => pair.Value.State.ToString()),
                snapshot.SnapshotHash,
                transactionId = snapshot.Transaction.Id,
                fence,
                fenceSlot,
            },
            gate = new { result = gateResult, reason = gateReason },
            navigation = navigation is null ? null : new
            {
                result = navigation.Result.ToString(),
                navigation.ReasonCode,
                navigation.Detail,
                key = key.ToString(),
            },
            screenshot,
            auditDirectory = _s5.AuditDirectory,
            diagnostics = _host.Diagnostics.Snapshot().Events.Select(@event => new { @event.TimestampUtc, @event.Category, @event.Message }),
        };

        Directory.CreateDirectory(Path.GetDirectoryName(config.OutputPath)!);
        await File.WriteAllTextAsync(
            config.OutputPath,
            JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull })).ConfigureAwait(true);
        _host.Diagnostics.Record("s5", "scenario result written: " + config.OutputPath);
        return navigationOk && stateOk && updateOk;
    }

    private void InstallFault(S5ScenarioConfig config)
    {
        var point = config.Fault!;
        _s5.Updater.FaultHook = async (reached, token) =>
        {
            if (!string.Equals(reached, point, StringComparison.OrdinalIgnoreCase))
                return;

            if (!string.IsNullOrWhiteSpace(config.MarkerPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(config.MarkerPath)!);
                await File.WriteAllTextAsync(config.MarkerPath, reached).ConfigureAwait(false);
            }

            // The PowerShell E2E waits for the marker and kills this real process. The hook never
            // returns on its own; the process termination is the fault.
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
        };
    }

    private PluginStateSnapshot? ReadSnapshot(string pluginId)
    {
        try
        {
            return new StateStore(_host.Options.StoreRoot).ReadActiveSnapshot(new PluginId(pluginId));
        }
        catch (StateException ex)
        {
            _host.Diagnostics.Record("s5", "state read failed: " + ex.Message);
            return null;
        }
    }

    private string? CaptureScreenshot(string path)
    {
        try
        {
            var client = _window.ClientSize;
            if (client.Width < 1 || client.Height < 1)
                return null;

            var pixelSize = new PixelSize((int)Math.Ceiling(client.Width), (int)Math.Ceiling(client.Height));
            using var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
            bitmap.Render(_window);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
#pragma warning disable CS0618
            bitmap.Save(path);
#pragma warning restore CS0618
            return path;
        }
        catch (Exception ex)
        {
            _host.Diagnostics.Record("s5", "screenshot failed: " + ex.GetBaseException().Message);
            return null;
        }
    }
}
