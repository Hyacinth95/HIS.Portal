using System.Globalization;
using System.Text.Json;
using HIS.Portal.SDK.Routing;
using HIS.Portal.State;

namespace HIS.Portal.TestDriver;

/// <summary>
/// CLI used by tests/HIS.Portal.Tests.State only. Exit codes: 0 ok, 2 StateConflict,
/// 3 StateBusy, 4 StateFailClosed, 5 usage/validation, 6 unexpected.
/// </summary>
internal static class Program
{
    private const int ExitOk = 0;
    private const int ExitConflict = 2;
    private const int ExitBusy = 3;
    private const int ExitFailClosed = 4;
    private const int ExitUsage = 5;
    private const int ExitUnexpected = 6;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
    };

    public static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0)
            {
                return Usage("Missing command.");
            }

            var command = args[0];
            var map = ParseOptions(args.Skip(1).ToArray());
            return command switch
            {
                "bootstrap" => RunBootstrap(map),
                "commit" => RunCommit(map),
                "recover" => RunRecover(map),
                "inspect" => RunInspect(map),
                _ => Usage($"Unknown command '{command}'."),
            };
        }
        catch (StateConflictException ex)
        {
            WriteError(ex.Code, ex.Message);
            return ExitConflict;
        }
        catch (StateBusyException ex)
        {
            WriteError(ex.Code, ex.Message);
            return ExitBusy;
        }
        catch (StateFailClosedException ex)
        {
            WriteError(ex.Code, ex.Message);
            return ExitFailClosed;
        }
        catch (StateValidationException ex)
        {
            WriteError(ex.Code, ex.Message);
            return ExitUsage;
        }
        catch (Exception ex)
        {
            WriteError("UNEXPECTED", ex.ToString());
            return ExitUnexpected;
        }
    }

    private static int RunBootstrap(Dictionary<string, string?> map)
    {
        var store = CreateStore(map);
        var plugin = Required(map, "plugin");
        var result = store.BootstrapPlugin(new PluginId(plugin));
        WriteJson(new
        {
            ok = true,
            command = "bootstrap",
            pluginId = result.PluginId,
            status = result.Status.ToString(),
            indexSequence = result.IndexSequence,
            initTxnId = result.InitTxnId,
        });
        return ExitOk;
    }

    private static int RunCommit(Dictionary<string, string?> map)
    {
        var store = CreateStore(map);
        var pluginId = Required(map, "plugin");
        var plugin = new PluginId(pluginId);
        var read = store.ReadAuthoritativeState(plugin);
        var next = BuildNext(map, read);

        if (Has(map, "ready"))
        {
            var readyPath = Required(map, "ready");
            File.WriteAllText(readyPath, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        }

        if (Has(map, "barrier"))
        {
            var barrierPath = Required(map, "barrier");
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (!File.Exists(barrierPath))
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new StateValidationException("STATE_USAGE", "--barrier timed out.");
                }

                Thread.Sleep(20);
            }
        }

        var request = new StateCasRequest
        {
            PluginId = pluginId,
            ExpectedGeneration = GetInt(map, "expect-gen", read.Current.Generation),
            ExpectedRevision = GetLong(map, "expect-rev", read.Current.Revision),
            ExpectedTxnId = GetString(map, "expect-txn", read.Current.Transaction.Id),
            ExpectedCommittedVersion = Expected(map, "expect-version", read.Current.CommittedActiveVersion),
            ExpectedPackageHash = Expected(map, "expect-hash", read.Current.CommittedPackageHash),
            ExpectedStartPhase = Expected(
                map,
                "expect-start",
                read.Current.Transaction.StartPhase?.ToString()),
            ExpectedRoutePublication = Expected(
                map,
                "expect-route",
                read.Current.Transaction.RoutePublication?.ToString()),
            Next = next,
            JournalEvent = GetString(map, "journal-event", JournalEvents.Committed),
        };

        var result = store.Commit(request);
        WriteJson(new
        {
            ok = true,
            command = "commit",
            pluginId,
            previousGeneration = result.Previous.Generation,
            generation = result.Next.Generation,
            revision = result.Next.Revision,
            txnId = result.Next.Transaction.Id,
            version = result.Next.CommittedActiveVersion,
            packageHash = result.Next.CommittedPackageHash,
            serviceReady = result.Next.Transaction.ServiceReady,
            routePublication = result.Next.Transaction.RoutePublication?.ToString(),
            snapshotHash = result.Next.SnapshotHash,
            journalSequence = result.JournalSequence,
            fenceSlot = result.FenceSlot,
            fenceSequence = result.FenceSequence,
        });
        return ExitOk;
    }

    private static int RunRecover(Dictionary<string, string?> map)
    {
        var store = CreateStore(map);
        var plugin = Required(map, "plugin");
        var result = store.Recover(new PluginId(plugin));
        WriteJson(new
        {
            ok = !result.IsFailClosed,
            command = "recover",
            pluginId = result.PluginId,
            outcome = result.Outcome.ToString(),
            reasonCode = result.ReasonCode,
            message = result.Message,
            generation = result.Snapshot?.Generation,
            revision = result.Snapshot?.Revision,
            txnId = result.Snapshot?.Transaction.Id,
            version = result.Snapshot?.CommittedActiveVersion,
            packageHash = result.Snapshot?.CommittedPackageHash,
            serviceReady = result.Snapshot?.Transaction.ServiceReady,
            routePublication = result.Snapshot?.Transaction.RoutePublication?.ToString(),
            startPhase = result.Snapshot?.Transaction.StartPhase?.ToString(),
            fenceASequence = result.FenceASequence,
            fenceBSequence = result.FenceBSequence,
            highestFenceSlot = result.HighestFenceSlot,
            plannedAction = result.PlannedAction,
            storeMutated = result.StoreMutated,
        });
        return result.IsFailClosed ? ExitFailClosed : ExitOk;
    }

    private static int RunInspect(Dictionary<string, string?> map)
    {
        var store = CreateStore(map);
        var plugin = Required(map, "plugin");
        var read = store.ReadAuthoritativeState(new PluginId(plugin));
        WriteJson(new
        {
            ok = true,
            command = "inspect",
            pluginId = read.PluginId,
            initializedEmpty = read.IsInitializedEmpty,
            generation = read.Current.Generation,
            revision = read.Current.Revision,
            txnId = read.Current.Transaction.Id,
            version = read.Current.CommittedActiveVersion,
            packageHash = read.Current.CommittedPackageHash,
            serviceReady = read.Current.Transaction.ServiceReady,
            routePublication = read.Current.Transaction.RoutePublication?.ToString(),
            snapshotHash = read.Current.SnapshotHash,
            fenceASequence = read.FenceA.Sequence,
            fenceBSequence = read.FenceB.Sequence,
            highestFenceSlot = read.HighestSlot,
        });
        return ExitOk;
    }

    private static PluginStateSnapshot BuildNext(Dictionary<string, string?> map, AuthoritativeRead read)
    {
        var current = read.Current;
        var versions = new Dictionary<string, PluginVersionInfo>(current.Versions, StringComparer.Ordinal);

        var newVersion = Has(map, "version")
            ? NullableString(map["version"])
            : current.CommittedActiveVersion;
        var newPackageHash = Has(map, "pkg-hash")
            ? NullableString(map["pkg-hash"])
            : current.CommittedPackageHash;
        var newManifestHash = Has(map, "manifest-hash")
            ? NullableString(map["manifest-hash"])
            : current.CommittedManifestHash;

        if (newVersion is null)
        {
            newPackageHash = null;
            newManifestHash = null;
        }
        else if (newPackageHash is null)
        {
            throw new StateValidationException("STATE_USAGE", "--pkg-hash is required with --version.");
        }

        var pointerChanged = !string.Equals(
            current.CommittedActiveVersion,
            newVersion,
            StringComparison.Ordinal);

        if (pointerChanged)
        {
            if (current.CommittedActiveVersion is not null
                && versions.TryGetValue(current.CommittedActiveVersion, out var previous))
            {
                versions[current.CommittedActiveVersion] = previous with { State = PluginVersionState.Retained };
            }

            if (newVersion is not null)
            {
                var keyId = Has(map, "key-id")
                    ? NullableString(map["key-id"])
                    : versions.TryGetValue(newVersion, out var existingVersion)
                        ? existingVersion.VerifiedKeyId
                        : null;
                versions[newVersion] = new PluginVersionInfo(
                    PluginVersionState.Active,
                    newPackageHash!,
                    keyId);
            }
        }
        else if (newVersion is not null)
        {
            var keyId = Has(map, "key-id")
                ? NullableString(map["key-id"])
                : versions.TryGetValue(newVersion, out var existingVersion)
                    ? existingVersion.VerifiedKeyId
                    : null;
            versions[newVersion] = new PluginVersionInfo(PluginVersionState.Active, newPackageHash!, keyId);
        }

        var generation = current.Generation + (pointerChanged ? 1 : 0);
        var revision = current.Revision + 1;

        var previousGood = Has(map, "prev-good")
            ? (map["prev-good"] == "auto"
                ? (pointerChanged ? current.CommittedActiveVersion : current.PreviousGoodVersion)
                : NullableString(map["prev-good"]))
            : current.PreviousGoodVersion;
        if (string.Equals(previousGood, newVersion, StringComparison.Ordinal))
        {
            previousGood = null;
        }

        var state = Has(map, "state")
            ? ParseEnum<TransactionState>(map["state"]!, "state")
            : current.Transaction.State;
        var serviceReady = GetBool(map, "service-ready", current.Transaction.ServiceReady);
        var startPhase = Has(map, "start-phase")
            ? NullableEnum<StartPhase>(map["start-phase"], "start-phase")
            : current.Transaction.StartPhase;
        var route = Has(map, "route")
            ? NullableEnum<RoutePublication>(map["route"], "route")
            : current.Transaction.RoutePublication;
        var txnId = GetString(map, "txn", current.Transaction.Id);
        var reason = Has(map, "reason") ? map["reason"] : current.Transaction.Reason;
        var disabled = GetBool(map, "disabled", current.Disabled);

        return new PluginStateSnapshot
        {
            SchemaVersion = 1,
            PluginId = current.PluginId,
            Generation = generation,
            Revision = revision,
            CommittedActiveVersion = newVersion,
            CommittedPackageHash = newPackageHash,
            CommittedManifestHash = newManifestHash,
            PreviousGoodVersion = previousGood,
            CandidateVersion = Has(map, "candidate") ? NullableString(map["candidate"]) : current.CandidateVersion,
            PreTrialService = current.PreTrialService,
            Disabled = disabled,
            Versions = versions,
            Transaction = new PluginTransactionInfo(
                txnId,
                state,
                serviceReady,
                startPhase,
                route,
                pointerChanged ? current.Generation : current.Transaction.FromGeneration,
                pointerChanged ? generation : current.Transaction.ToGeneration,
                reason),
            Trust = current.Trust,
            UpdatedAt = DateTime.UtcNow,
            SnapshotHash = string.Empty,
        };
    }

    private static StateStore CreateStore(Dictionary<string, string?> map)
    {
        var root = Required(map, "root");
        var lockTimeoutMs = GetInt(map, "lock-timeout-ms", 0);
        var options = new StateStoreOptions
        {
            LockTimeout = TimeSpan.FromMilliseconds(lockTimeoutMs),
            GateTimeout = TimeSpan.FromSeconds(10),
#if STATE_TEST_HOOKS
            Observer = CreateObserver(map),
#endif
        };
        return new StateStore(root, options);
    }

#if STATE_TEST_HOOKS
    private static ICommitStepObserver? CreateObserver(Dictionary<string, string?> map)
    {
        if (!Has(map, "crash-at"))
        {
            return null;
        }

        var point = map["crash-at"]!;
        var handshake = Required(map, "handshake");
        return new CrashObserver(point, handshake);
    }

    private sealed class CrashObserver : ICommitStepObserver
    {
        private readonly string _point;
        private readonly string _handshakePath;

        public CrashObserver(string point, string handshakePath)
        {
            _point = point;
            _handshakePath = handshakePath;
        }

        public void OnStep(string step, CommitStepContext context)
        {
            if (!string.Equals(step, _point, StringComparison.Ordinal))
            {
                return;
            }

            var payload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                point = step,
                pid = Environment.ProcessId,
                generation = context.Generation,
                revision = context.Revision,
                txnId = context.TransactionId,
                fenceSlot = context.FenceSlot,
                fenceSequence = context.FenceSequence,
                snapshotHash = context.SnapshotHash,
            });

            var temporary = _handshakePath + ".tmp";
            using (var stream = new FileStream(
                       temporary,
                       FileMode.Create,
                       FileAccess.Write,
                       FileShare.Read,
                       bufferSize: 4096,
                       FileOptions.WriteThrough))
            {
                stream.Write(payload);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, _handshakePath, overwrite: true);

            // Hold the exact step (including store.lock) until the parent kills this process.
            while (true)
            {
                Thread.Sleep(50);
            }
        }
    }
#endif

    private static Dictionary<string, string?> ParseOptions(string[] args)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (var index = 0; index < args.Length; index++)
        {
            var argument = args[index];
            if (!argument.StartsWith("--", StringComparison.Ordinal))
            {
                throw new StateValidationException("STATE_USAGE", $"Unexpected argument '{argument}'.");
            }

            var key = argument[2..];
            string? value = null;
            if (index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = args[++index];
            }

            result[key] = value;
        }

        return result;
    }

    private static string Required(Dictionary<string, string?> map, string key)
    {
        if (!map.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
        {
            throw new StateValidationException("STATE_USAGE", $"Missing --{key}.");
        }

        return value;
    }

    private static bool Has(Dictionary<string, string?> map, string key) => map.ContainsKey(key);

    private static string GetString(Dictionary<string, string?> map, string key, string fallback) =>
        map.TryGetValue(key, out var value) && value is not null ? value : fallback;

    private static int GetInt(Dictionary<string, string?> map, string key, int fallback)
    {
        if (!map.TryGetValue(key, out var value) || value is null)
        {
            return fallback;
        }

        return int.Parse(value, CultureInfo.InvariantCulture);
    }

    private static long GetLong(Dictionary<string, string?> map, string key, long fallback)
    {
        if (!map.TryGetValue(key, out var value) || value is null)
        {
            return fallback;
        }

        return long.Parse(value, CultureInfo.InvariantCulture);
    }

    private static bool GetBool(Dictionary<string, string?> map, string key, bool fallback)
    {
        if (!map.TryGetValue(key, out var value) || value is null)
        {
            return fallback;
        }

        return value switch
        {
            "true" => true,
            "false" => false,
            _ => throw new StateValidationException("STATE_USAGE", $"--{key} must be true or false."),
        };
    }

    private static ExpectedValue<string?> Expected(
        Dictionary<string, string?> map,
        string key,
        string? current)
    {
        if (!map.TryGetValue(key, out var value))
        {
            return ExpectedValue<string?>.EqualTo(current);
        }

        return value == "null"
            ? ExpectedValue<string?>.MustBeNull
            : ExpectedValue<string?>.EqualTo(value);
    }

    private static string? NullableString(string? value) =>
        value is null || string.Equals(value, "null", StringComparison.Ordinal) ? null : value;

    private static TEnum ParseEnum<TEnum>(string value, string name)
        where TEnum : struct, Enum
    {
        if (!Enum.TryParse<TEnum>(value, ignoreCase: false, out var parsed) || !Enum.IsDefined(parsed))
        {
            throw new StateValidationException("STATE_USAGE", $"--{name} has unknown value '{value}'.");
        }

        return parsed;
    }

    private static TEnum? NullableEnum<TEnum>(string? value, string name)
        where TEnum : struct, Enum
    {
        if (value is null || string.Equals(value, "null", StringComparison.Ordinal))
        {
            return null;
        }

        return ParseEnum<TEnum>(value, name);
    }

    private static void WriteJson(object value) =>
        Console.WriteLine(JsonSerializer.Serialize(value, JsonOptions));

    private static void WriteError(string code, string message)
    {
        Console.Error.WriteLine(JsonSerializer.Serialize(new { ok = false, code, message }, JsonOptions));
    }

    private static int Usage(string message)
    {
        WriteError("STATE_USAGE", message);
        return ExitUsage;
    }
}
