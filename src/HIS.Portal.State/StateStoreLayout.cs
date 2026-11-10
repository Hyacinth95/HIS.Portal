using System.Text.RegularExpressions;

namespace HIS.Portal.State;

/// <summary>
/// On-volume NTFS layout (design §6.4.1). All authoritative files for one plugin live under one
/// directory; the store root is also the volume identity used by the commit gate and the lock.
/// </summary>
public sealed class StateStoreLayout
{
    private static readonly Regex SafePluginIdPattern = new(
        "^[a-z][a-z0-9]*([.-][a-z0-9]+)+$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public StateStoreLayout(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            throw new StateValidationException(StateReasonCodes.PluginIdInvalid, "Store root path is empty.");
        }

        RootPath = NormalizeRoot(rootPath);
        if (File.Exists(RootPath))
        {
            throw new StateValidationException(
                StateReasonCodes.StoreRootNotDirectory,
                $"Store root '{RootPath}' is a file, not a directory.");
        }
    }

    public string RootPath { get; }

    public string PluginsIndexPath => Path.Combine(RootPath, "plugins.index.json");

    public string PluginsIndexNextPath => Path.Combine(RootPath, "plugins.index.json.next");

    public string StoreMetaPath => Path.Combine(RootPath, "store.meta.json");

    public string StoreMetaNextPath => Path.Combine(RootPath, "store.meta.json.next");

    public string StoreLockPath => Path.Combine(RootPath, "store.lock");

    public string PluginsRoot => Path.Combine(RootPath, "plugins");

    public string AuditRoot => Path.Combine(RootPath, "audit");

    public string DownloadsRoot => Path.Combine(RootPath, "downloads");

    public string PackagesRoot => Path.Combine(RootPath, "packages");

    public string StagingRoot => Path.Combine(RootPath, "staging");

    public static string NormalizeRoot(string rootPath)
    {
        var full = Path.GetFullPath(rootPath);
        var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.IsNullOrEmpty(trimmed) ? full : trimmed;
    }

    public void ValidateVolume()
    {
        StatePathSecurity.ValidateNoReparsePoints(RootPath);
        var pathRoot = Path.GetPathRoot(RootPath);
        if (string.IsNullOrEmpty(pathRoot))
        {
            throw new StateValidationException(
                StateReasonCodes.StoreNotNtfs,
                $"Cannot determine the volume for store root '{RootPath}'.");
        }

        DriveInfo drive;
        try
        {
            drive = new DriveInfo(pathRoot);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            throw new StateValidationException(
                StateReasonCodes.StoreNotNtfs,
                $"Cannot inspect volume '{pathRoot}' for store root '{RootPath}': {ex.Message}");
        }

        if (!string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
        {
            throw new StateValidationException(
                StateReasonCodes.StoreNotNtfs,
                $"Store root '{RootPath}' is on '{drive.DriveFormat}', not NTFS.");
        }

        if (drive.DriveType is DriveType.Network or DriveType.NoRootDirectory)
        {
            throw new StateValidationException(
                StateReasonCodes.StoreNotNtfs,
                $"Store root '{RootPath}' is on drive type '{drive.DriveType}', which is not a local NTFS store.");
        }
    }

    /// <summary>
    /// Rejects reparse points on the root, ancestors, global authoritative paths and (optionally)
    /// the plugin's authoritative subtree. Called before any create/read/lock/commit/recovery.
    /// </summary>
    public void ValidatePathSecurity(string? pluginId = null)
    {
        StatePathSecurity.ValidateNoReparsePoints(RootPath);
        StatePathSecurity.ValidateNoReparsePoints(PluginsIndexPath);
        StatePathSecurity.ValidateNoReparsePoints(PluginsIndexNextPath);
        StatePathSecurity.ValidateNoReparsePoints(StoreMetaPath);
        StatePathSecurity.ValidateNoReparsePoints(StoreMetaNextPath);
        StatePathSecurity.ValidateNoReparsePoints(StoreLockPath);
        StatePathSecurity.ValidateNoReparsePoints(PluginsRoot);
        StatePathSecurity.ValidateNoReparsePoints(DownloadsRoot);
        StatePathSecurity.ValidateNoReparsePoints(PackagesRoot);
        StatePathSecurity.ValidateNoReparsePoints(StagingRoot);
        StatePathSecurity.ValidateNoReparsePoints(AuditRoot);

        if (pluginId is null)
        {
            return;
        }

        foreach (var path in GetAuthoritativePluginPaths(pluginId))
        {
            StatePathSecurity.ValidateNoReparsePoints(path);
        }
    }

    public void ValidateSameVolume(string pluginId)
    {
        StatePathSecurity.ValidateNoReparsePoints(RootPath);
        var rootSerial = StatePathSecurity.GetVolumeSerial(RootPath);
        var pluginDirectory = GetPluginDirectory(pluginId);
        var paths = new[]
        {
            RootPath,
            PluginsRoot,
            DownloadsRoot,
            PackagesRoot,
            StagingRoot,
            AuditRoot,
            pluginDirectory,
            GetSnapshotsDirectory(pluginId),
            GetVersionsDirectory(pluginId),
            GetQuarantineDirectory(pluginId),
            GetDataDirectory(pluginId),
        };
        foreach (var path in paths)
        {
            StatePathSecurity.ValidateNoReparsePoints(path);
            var serial = StatePathSecurity.GetVolumeSerial(path);
            if (serial != rootSerial)
            {
                throw new StateValidationException(
                    StateReasonCodes.StoreNotSameVolume,
                    $"Path '{path}' is on volume serial {serial:X8}, not the store volume serial {rootSerial:X8}.");
            }
        }
    }

    private IEnumerable<string> GetAuthoritativePluginPaths(string pluginId)
    {
        var pluginDirectory = GetPluginDirectory(pluginId);
        yield return pluginDirectory;
        yield return GetActivePath(pluginId);
        yield return GetActiveNextPath(pluginId);
        yield return GetActiveBackupPath(pluginId);
        yield return GetFencePath(pluginId, "A");
        yield return GetFencePath(pluginId, "B");
        yield return GetJournalPath(pluginId);
        yield return GetRecoveryClaimPath(pluginId);
        yield return GetSnapshotsDirectory(pluginId);
        yield return GetVersionsDirectory(pluginId);
        yield return GetQuarantineDirectory(pluginId);
        yield return GetDataDirectory(pluginId);
    }

    public string GetVolumeFormat()
    {
        var pathRoot = Path.GetPathRoot(RootPath);
        if (string.IsNullOrEmpty(pathRoot))
        {
            return string.Empty;
        }

        try
        {
            return new DriveInfo(pathRoot).DriveFormat;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            return string.Empty;
        }
    }

    public void EnsureRoot()
    {
        if (File.Exists(RootPath))
        {
            throw new StateValidationException(
                StateReasonCodes.StoreRootNotDirectory,
                $"Store root '{RootPath}' is a file, not a directory.");
        }

        Directory.CreateDirectory(RootPath);
    }

    public void EnsureGlobalDirectories()
    {
        Directory.CreateDirectory(PluginsRoot);
        Directory.CreateDirectory(DownloadsRoot);
        Directory.CreateDirectory(PackagesRoot);
        Directory.CreateDirectory(StagingRoot);
        Directory.CreateDirectory(AuditRoot);
    }

    public string GetPluginDirectory(string pluginId)
    {
        var safe = ValidatePluginId(pluginId);
        var path = Path.GetFullPath(Path.Combine(PluginsRoot, safe));
        var prefix = Path.TrimEndingDirectorySeparator(PluginsRoot) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new StateValidationException(
                StateReasonCodes.PluginIdInvalid,
                $"Plugin id '{pluginId}' escapes the plugin namespace.");
        }

        return path;
    }

    public string GetActivePath(string pluginId) => Path.Combine(GetPluginDirectory(pluginId), "active.json");

    public string GetActiveNextPath(string pluginId) => Path.Combine(GetPluginDirectory(pluginId), "active.json.next");

    public string GetActiveBackupPath(string pluginId) => Path.Combine(GetPluginDirectory(pluginId), "active.json.bak");

    public string GetFencePath(string pluginId, string slot) =>
        Path.Combine(GetPluginDirectory(pluginId), slot == "A" ? "commit-fence-A.json" : "commit-fence-B.json");

    public string GetJournalPath(string pluginId) => Path.Combine(GetPluginDirectory(pluginId), "journal.jsonl");

    public string GetRecoveryClaimPath(string pluginId) =>
        Path.Combine(GetPluginDirectory(pluginId), "recovery.claim.json");

    public string GetSnapshotsDirectory(string pluginId) =>
        Path.Combine(GetPluginDirectory(pluginId), "snapshots");

    public string GetVersionsDirectory(string pluginId) =>
        Path.Combine(GetPluginDirectory(pluginId), "versions");

    public string GetQuarantineDirectory(string pluginId) =>
        Path.Combine(GetPluginDirectory(pluginId), "quarantine");

    public string GetDataDirectory(string pluginId) =>
        Path.Combine(GetPluginDirectory(pluginId), "data");

    public string EnsurePluginDirectory(string pluginId)
    {
        var path = GetPluginDirectory(pluginId);
        Directory.CreateDirectory(path);
        Directory.CreateDirectory(Path.Combine(path, "snapshots"));
        Directory.CreateDirectory(Path.Combine(path, "versions"));
        Directory.CreateDirectory(Path.Combine(path, "quarantine"));
        Directory.CreateDirectory(Path.Combine(path, "data"));
        return path;
    }

    public bool PluginDirectoryExists(string pluginId)
    {
        var path = GetPluginDirectory(pluginId);
        return Directory.Exists(path) || File.Exists(path);
    }

    /// <summary>Any file or child directory under a plugin namespace counts as initialization evidence.</summary>
    public bool HasPluginNamespaceEvidence(string pluginId)
    {
        var path = GetPluginDirectory(pluginId);
        if (File.Exists(path))
        {
            return true;
        }

        if (!Directory.Exists(path))
        {
            return false;
        }

        return Directory.EnumerateFileSystemEntries(path).Any();
    }

    public bool HasAnyPluginNamespaceEvidence()
    {
        if (File.Exists(PluginsRoot))
        {
            return true;
        }

        if (!Directory.Exists(PluginsRoot))
        {
            return false;
        }

        foreach (var directory in Directory.EnumerateDirectories(PluginsRoot))
        {
            if (Directory.EnumerateFileSystemEntries(directory).Any())
            {
                return true;
            }
        }

        return Directory.EnumerateFiles(PluginsRoot).Any();
    }

    public bool HasAnyStoreEvidence()
    {
        return File.Exists(StoreMetaPath)
            || File.Exists(PluginsIndexPath)
            || HasAnyPluginNamespaceEvidence();
    }

    /// <summary>
    /// Canonical Manifest plugin id: lowercase, 3-128 chars, at least one dot/dash segment.
    /// No path separators, no Unicode normalization, no case folding.
    /// </summary>
    public static string ValidatePluginId(string pluginId)
    {
        if (string.IsNullOrEmpty(pluginId)
            || pluginId.Length is < 3 or > 128
            || !SafePluginIdPattern.IsMatch(pluginId))
        {
            throw new StateValidationException(
                StateReasonCodes.PluginIdInvalid,
                $"Plugin id '{pluginId}' is not a canonical Manifest id.");
        }

        if (pluginId.Contains("..", StringComparison.Ordinal)
            || pluginId.Contains("//", StringComparison.Ordinal)
            || pluginId.Contains('\\')
            || pluginId.Contains('/')
            || pluginId.Contains(':'))
        {
            throw new StateValidationException(
                StateReasonCodes.PluginIdInvalid,
                $"Plugin id '{pluginId}' contains a path-like fragment.");
        }

        return pluginId;
    }

    /// <summary>Fails closed when a case-variant directory already exists on this case-insensitive volume.</summary>
    public void EnsureNoCaseConflict(string pluginId)
    {
        if (!Directory.Exists(PluginsRoot))
        {
            return;
        }

        foreach (var directory in Directory.EnumerateDirectories(PluginsRoot))
        {
            var name = Path.GetFileName(directory);
            if (!string.Equals(name, pluginId, StringComparison.Ordinal)
                && string.Equals(name, pluginId, StringComparison.OrdinalIgnoreCase))
            {
                throw new StateFailClosedException(
                    StateReasonCodes.PluginIdCaseConflict,
                    $"Plugin namespace '{pluginId}' conflicts by case with existing '{name}'.");
            }
        }
    }
}
