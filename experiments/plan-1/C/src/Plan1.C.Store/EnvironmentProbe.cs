using System.Runtime.InteropServices;

namespace Plan1.C.Store;

public sealed class EnvironmentReport
{
    public string Os { get; set; } = RuntimeInformation.OSDescription;
    public string OsArchitecture { get; set; } = RuntimeInformation.OSArchitecture.ToString();
    public string Framework { get; set; } = RuntimeInformation.FrameworkDescription;
    public string RuntimeVersion { get; set; } = Environment.Version.ToString();
    public int Pid { get; set; } = Environment.ProcessId;
    public string StoreRoot { get; set; } = "";
    public string EvidenceRoot { get; set; } = "";
    public string LabRoot { get; set; } = "";
    public string StoreVolumeRoot { get; set; } = "";
    public string StoreVolume { get; set; } = "";
    public string StoreFileSystem { get; set; } = "";
    public string StoreVolumeName { get; set; } = "";
    public uint StoreVolumeSerial { get; set; }
    public string EvidenceVolumeRoot { get; set; } = "";
    public string EvidenceFileSystem { get; set; } = "";
    public bool StoreAndStagingSameVolume { get; set; }
    public bool StoreAndEvidenceRootSameVolume { get; set; }
    public bool StoreUnderLabRoot { get; set; }
    public bool LabRootOnD { get; set; }
    public bool AllDataPathsAvoidF { get; set; }
    public string DotnetSdkVersion { get; set; } = "";
    public string Runtimes { get; set; } = "";
    public List<string> Paths { get; set; } = new();
}

public static class EnvironmentProbe
{
    public static EnvironmentReport Capture(string storeRoot, string evidenceRoot, string labRoot)
    {
        var store = Path.GetFullPath(storeRoot);
        var evidence = Path.GetFullPath(evidenceRoot);
        Directory.CreateDirectory(store);
        Directory.CreateDirectory(evidence);
        Directory.CreateDirectory(Path.Combine(store, "probe"));

        var storeVolume = VolumeProbe.Get(store);
        var stagingVolume = VolumeProbe.Get(Path.Combine(store, "probe"));
        var evidenceVolume = VolumeProbe.Get(evidence);

        var report = new EnvironmentReport
        {
            StoreRoot = store,
            EvidenceRoot = evidence,
            LabRoot = Path.GetFullPath(labRoot),
            StoreVolumeRoot = storeVolume.VolumeRoot,
            StoreVolume = storeVolume.DriveLetter,
            StoreFileSystem = storeVolume.FileSystem,
            StoreVolumeName = storeVolume.VolumeName,
            StoreVolumeSerial = storeVolume.SerialNumber,
            EvidenceVolumeRoot = evidenceVolume.VolumeRoot,
            EvidenceFileSystem = evidenceVolume.FileSystem,
            StoreAndStagingSameVolume =
                string.Equals(storeVolume.VolumeRoot, stagingVolume.VolumeRoot, StringComparison.OrdinalIgnoreCase),
            StoreAndEvidenceRootSameVolume =
                string.Equals(storeVolume.VolumeRoot, evidenceVolume.VolumeRoot, StringComparison.OrdinalIgnoreCase),
            StoreUnderLabRoot = store.StartsWith(Path.GetFullPath(labRoot), StringComparison.OrdinalIgnoreCase),
            LabRootOnD = string.Equals(storeVolume.DriveLetter, "D:", StringComparison.OrdinalIgnoreCase),
            AllDataPathsAvoidF =
                !store.StartsWith("F:", StringComparison.OrdinalIgnoreCase) &&
                !evidence.StartsWith("F:", StringComparison.OrdinalIgnoreCase),
        };

        report.Paths.AddRange(new[]
        {
            "store=" + store,
            "evidence=" + evidence,
            "staging=" + Path.Combine(store, "plugins", "<plugin>", "staging"),
            "snapshots=" + Path.Combine(store, "plugins", "<plugin>", "snapshots"),
            "pointer=" + Path.Combine(store, "plugins", "<plugin>", "active.json"),
            "evidenceVolume=" + evidenceVolume.VolumeRoot + " (" + evidenceVolume.FileSystem + ")",
        });

        return report;
    }
}
