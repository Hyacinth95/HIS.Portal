using System.Text.Json;
using Plan1.C.Store;

namespace Plan1.C.Harness;

public static class ResultWriter
{
    public static readonly string[] Limitations =
    {
        "Real child-process termination (Process.Kill -> TerminateProcess) was tested; sudden power loss / disk-cache loss was NOT tested.",
        "Every journal, snapshot and pointer write calls FileStream.Flush(true) (FlushFileBuffers), but process termination preserves the OS page cache, so these results do not prove power-loss durability. No directory fsync is available through .NET.",
        "Results are specific to Windows + same-volume NTFS and to the JSON/append-only-journal design; no other filesystem, network share or database was tested.",
        "The restricted Trial is an in-process capability gate over the synthetic SDK surface. It is NOT a security sandbox and cannot stop a plugin from direct filesystem/network access. No OS ACL isolation or separate process/AppContainer was used.",
        "The named Mutex is session-local (no Global\\ prefix); the cross-process/cross-session guarantee is the lock file held with FileShare.None. Network paths and multiple Windows sessions were not tested.",
        "Synthetic plugins (synthetic.alpha, synthetic.beta) and synthetic payloads/routes only; no production plugins, certificates, services, configs, logs or patient data were read or written.",
        "File.Replace (Win32 ReplaceFile) is documented as an atomic same-volume replace; crash consistency here was exercised only by external process termination, never by yanking power or the volume.",
    };

    public static void Write(
        HarnessContext context,
        EnvironmentReport environment,
        IReadOnlyList<CheckResult> checks,
        DateTime startedUtc,
        DateTime completedUtc)
    {
        var pass = checks.Count(c => c.Status == "PASS");
        var fail = checks.Count(c => c.Status == "FAIL");
        var blocked = checks.Count(c => c.Status == "BLOCKED");

        var document = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["workstream"] = "C",
            ["generatedAt"] = completedUtc.ToString("o"),
            ["runId"] = context.RunId,
            ["environment"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["os"] = environment.Os,
                ["osArchitecture"] = environment.OsArchitecture,
                ["dotnet"] = context.DotnetSdk,
                ["runtime"] = environment.Framework,
                ["runtimeVersion"] = environment.RuntimeVersion,
                ["volume"] = environment.StoreVolume,
                ["filesystem"] = environment.StoreFileSystem,
                ["volumeRoot"] = environment.StoreVolumeRoot,
                ["volumeName"] = environment.StoreVolumeName,
                ["volumeSerialNumber"] = environment.StoreVolumeSerial,
                ["storeRoot"] = environment.StoreRoot,
                ["evidenceRoot"] = environment.EvidenceRoot,
                ["labRoot"] = environment.LabRoot,
                ["storeAndStagingSameVolume"] = environment.StoreAndStagingSameVolume,
                ["storeAndEvidenceSameVolume"] = environment.StoreAndEvidenceRootSameVolume,
                ["dataPathsAvoidF"] = environment.AllDataPathsAvoidF,
                ["dotnetExecutable"] = context.DotnetExe,
                ["hostPid"] = Environment.ProcessId,
            },
            ["summary"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["pass"] = pass,
                ["fail"] = fail,
                ["blocked"] = blocked,
                ["total"] = checks.Count,
            },
            ["checks"] = checks.Select(check => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = check.Id,
                ["title"] = check.Title,
                ["status"] = check.Status,
                ["detail"] = check.Detail,
                ["evidence"] = check.Evidence,
            }).ToList(),
            ["limitations"] = Limitations,
            ["durationSeconds"] = Math.Round((completedUtc - startedUtc).TotalSeconds, 1),
            ["evidenceRoot"] = context.EvidenceRoot,
            ["transcriptHint"] = "run.ps1 tees the full console transcript to D:\\HIS.Portal-Plan1-Lab\\logs\\C-<timestamp>.log",
        };

        WriteJson(context.ResultsPath, document);
        WriteJson(Path.Combine(context.EvidenceRoot, "run-summary.json"), document);
    }

    public static void WriteJson(string path, object document)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        DurableFile.WriteAllText(path, JsonSerializer.Serialize(document, JsonDefaults.Indented));
    }

    public static void WriteManifest(string manifestPath, IEnumerable<string> roots)
    {
        var files = new List<Dictionary<string, object?>>();
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            var parent = Path.GetDirectoryName(root) ?? root;
            foreach (var path in Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.Ordinal))
            {
                if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(manifestPath), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    var info = new FileInfo(path);
                    files.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["path"] = Path.GetRelativePath(parent, path).Replace('\\', '/'),
                        ["size"] = info.Length,
                        ["lastWriteUtc"] = info.LastWriteTimeUtc.ToString("o"),
                        ["sha256"] = Hashing.Sha256File(path),
                    });
                }
                catch (IOException)
                {
                }
            }
        }

        var document = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["generatedAt"] = Clock.NowUtc(),
            ["roots"] = roots.ToList(),
            ["fileCount"] = files.Count,
            ["files"] = files,
        };

        DurableFile.WriteAllText(manifestPath, JsonDefaults.Serialize(document));
    }
}
