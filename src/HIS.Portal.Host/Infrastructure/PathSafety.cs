namespace HIS.Portal.Host.Infrastructure;

/// <summary>
/// Small, explicit path policy for the S0 host:
/// - paths are made absolute and compared case-insensitively on Windows;
/// - device paths are rejected;
/// - existing reparse points (junctions/symlinks) are rejected rather than followed, so a
///   lexical "inside the store" check cannot be bypassed by a directory alias.
///
/// Rejecting aliases is deliberately simpler than resolving them. S0 does not write the store;
/// diagnostics are only written to a validated, non-reparse directory.
/// </summary>
public static class PathSafety
{
    public static bool TryGetFullPath(string? path, out string fullPath, out string? error)
    {
        fullPath = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(path))
        {
            error = "Path must not be empty.";
            return false;
        }

        try
        {
            if (path.IndexOf('\0') >= 0
                || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                error = "Path contains invalid characters.";
                return false;
            }

            var resolved = Path.GetFullPath(path);
            if (IsDevicePath(resolved))
            {
                error = "Device path prefixes (\\\\?\\ and \\\\.\\) are not allowed.";
                return false;
            }

            fullPath = TrimTrailingSeparators(resolved);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = ex.GetBaseException().Message;
            return false;
        }
    }

    public static bool IsDevicePath(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal)
        || path.StartsWith(@"\\.\", StringComparison.Ordinal);

    public static bool IsUnderRoot(string candidate, string root)
    {
        var fullCandidate = TrimTrailingSeparators(Path.GetFullPath(candidate));
        var fullRoot = TrimTrailingSeparators(Path.GetFullPath(root));
        return fullCandidate.Equals(fullRoot, StringComparison.OrdinalIgnoreCase)
               || fullCandidate.StartsWith(
                   fullRoot + Path.DirectorySeparatorChar,
                   StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when any existing component of the path is a reparse point. Missing trailing
    /// components are allowed; callers still do not write to them before validation.
    /// </summary>
    public static bool ContainsReparsePoint(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
            return false;

        var current = root;
        var remainder = fullPath[root.Length..];
        foreach (var segment in remainder.Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!File.Exists(current) && !Directory.Exists(current))
                break;

            try
            {
                var attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // If identity cannot be read safely, reject rather than guess.
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Stable single-instance identity: case-insensitive absolute path. Reparse points are
    /// rejected by HostOptions before this is used for a process boundary.
    /// </summary>
    public static string NormalizeForIdentity(string fullPath) =>
        TrimTrailingSeparators(Path.GetFullPath(fullPath)).ToUpperInvariant();

    private static string TrimTrailingSeparators(string path) =>
        path.Length <= 1
            ? path
            : path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
