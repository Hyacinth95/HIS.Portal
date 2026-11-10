using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HIS.Portal.Packaging;

/// <summary>
/// Filesystem guard for the import path (S1 R1-05). It never follows a reparse point: every
/// existing component from the volume root to the target is checked, directories are created one
/// segment at a time and re-checked, and deletion never recurses through a link. This narrows the
/// TOCTOU window to an attacker who can write inside the protected store between the check and the
/// open; that parent-directory threat boundary is documented as an RG-4 ACL decision.
/// </summary>
internal static class SecurePath
{
    private const int FileAttributeReparsePoint = 0x400;

    private const uint FileFlagBackupSemantics = 0x02000000;

    public static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static bool IsUnder(string trustedRoot, string candidate)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trustedRoot));
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        if (string.Equals(root, path, PathComparison))
        {
            return true;
        }

        var prefix = root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, PathComparison);
    }

    public static bool IsReparsePoint(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    public static void EnsureRealDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            throw new IOException($"'{path}' is not a directory");
        }

        if (IsReparsePoint(path))
        {
            throw new IOException($"'{path}' is a reparse point");
        }
    }

    /// <summary>
    /// Validates every existing component of <paramref name="path"/> and its ancestors up to the
    /// volume root. A junction/symlink anywhere in the existing chain fails closed before a write.
    /// </summary>
    public static void EnsureExistingAncestorsAreReal(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var volume = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(volume))
        {
            throw new IOException($"'{path}' has no volume root");
        }

        var current = volume;
        foreach (var segment in fullPath[volume.Length..]
                     .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (Directory.Exists(current))
            {
                EnsureRealDirectory(current);
                continue;
            }

            if (File.Exists(current))
            {
                throw new IOException($"'{current}' is a file, not a directory");
            }

            break;
        }
    }

    /// <summary>Creates (or validates) a directory and all its existing ancestors, then re-checks.</summary>
    public static string EnsureDirectory(string path)
    {
        var fullPath = Path.GetFullPath(path);
        EnsureExistingAncestorsAreReal(fullPath);
        Directory.CreateDirectory(fullPath);
        EnsureRealDirectory(fullPath);
        return fullPath;
    }

    /// <summary>
    /// Creates a direct child directory under an already validated root and re-checks that neither
    /// the root nor the new component is a link.
    /// </summary>
    public static string EnsureChildDirectory(string trustedRoot, string childName)
    {
        if (childName.Length == 0
            || childName.IndexOf('/') >= 0
            || childName.IndexOf('\\') >= 0
            || childName is "." or "..")
        {
            throw new IOException($"'{childName}' is not a single safe directory name");
        }

        var root = Path.GetFullPath(trustedRoot);
        EnsureRealDirectory(root);
        var child = Path.Combine(root, childName);
        EnsureExistingAncestorsAreReal(child);
        Directory.CreateDirectory(child);
        EnsureRealDirectory(child);
        if (!IsUnder(root, child))
        {
            throw new IOException($"'{child}' escapes '{root}'");
        }

        return child;
    }

    /// <summary>Validates that <paramref name="path"/> is under the root and every component is real.</summary>
    public static void EnsureChain(string trustedRoot, string path)
    {
        var root = Path.GetFullPath(trustedRoot);
        EnsureRealDirectory(root);
        var target = Path.GetFullPath(path);
        if (!IsUnder(root, target))
        {
            throw new IOException($"'{target}' escapes '{root}'");
        }

        var relative = Path.GetRelativePath(root, target);
        if (relative == ".")
        {
            return;
        }

        var current = root;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            EnsureRealDirectory(current);
        }
    }

    /// <summary>Rejects any reparse point anywhere in an existing tree, without following links.</summary>
    public static void EnsureNoReparsePointInTree(string trustedRoot, string treeRoot)
    {
        var root = Path.GetFullPath(trustedRoot);
        var start = Path.GetFullPath(treeRoot);
        if (!IsUnder(root, start))
        {
            throw new IOException($"'{start}' escapes '{root}'");
        }

        EnsureRealDirectory(start);
        var pending = new Stack<string>();
        pending.Push(start);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException($"'{entry.FullName}' is a reparse point");
                }

                if (entry is DirectoryInfo child)
                {
                    pending.Push(child.FullName);
                }
            }
        }
    }

    /// <summary>
    /// Deletes a staging tree without ever recursing through a link. A reparse point at the target
    /// is removed as a link only; a link encountered inside the tree is deleted, not followed.
    /// </summary>
    public static void DeleteTree(string trustedRoot, string path)
    {
        var root = Path.GetFullPath(trustedRoot);
        var target = Path.GetFullPath(path);
        if (!IsUnder(root, target) || string.Equals(root, target, PathComparison))
        {
            throw new IOException($"refusing to delete '{target}' outside '{root}'");
        }

        if (Directory.Exists(target))
        {
            DeleteDirectory(root, target);
        }
        else if (File.Exists(target))
        {
            File.Delete(target);
        }
    }

    private static void DeleteDirectory(string trustedRoot, string directory)
    {
        if (!IsUnder(trustedRoot, directory) || string.Equals(
                Path.TrimEndingDirectorySeparator(trustedRoot),
                Path.TrimEndingDirectorySeparator(directory),
                PathComparison))
        {
            throw new IOException($"refusing to delete '{directory}' outside '{trustedRoot}'");
        }

        if (IsReparsePoint(directory))
        {
            // Remove the link itself; the junction/symlink target is never touched.
            Directory.Delete(directory, recursive: false);
            return;
        }

        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            if (entry is DirectoryInfo child)
            {
                DeleteDirectory(trustedRoot, child.FullName);
            }
            else
            {
                File.Delete(entry.FullName);
            }
        }

        Directory.Delete(directory, recursive: false);
    }

    /// <summary>
    /// Opens a directory handle that does not share delete/rename access. Holding it for the
    /// duration of a file write prevents an ancestor directory from being replaced by a junction
    /// between the path check and the write (the critical-section handle boundary).
    /// </summary>
    public static SafeFileHandle OpenDirectoryGuard(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }

        var handle = CreateFileW(
            path,
            0,
            FileShare.Read | FileShare.Write,
            IntPtr.Zero,
            FileMode.Open,
            FileFlagBackupSemantics,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw new IOException($"could not guard directory '{path}' (error {Marshal.GetLastWin32Error()})");
        }

        return handle;
    }

    /// <summary>
    /// Resolves the final path of an open handle and compares it with the expected path. This is
    /// the handle-based boundary: a junction swapped in before the check resolves elsewhere and is
    /// rejected, so the critical section is not protected only by a pre-check.
    /// </summary>
    public static void VerifyFinalPath(string expectedPath, string path)
    {
        var expected = Path.GetFullPath(expectedPath);
        var actual = GetFinalPath(path);
        if (!string.Equals(
                Path.TrimEndingDirectorySeparator(expected),
                Path.TrimEndingDirectorySeparator(actual),
                PathComparison))
        {
            throw new IOException($"'{path}' resolves to '{actual}', not the expected '{expected}'");
        }
    }

    private static string GetFinalPath(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Path.GetFullPath(path);
        }

        using var handle = CreateFileW(
            path,
            0,
            FileShare.Read | FileShare.Write | FileShare.Delete,
            IntPtr.Zero,
            FileMode.Open,
            FileFlagBackupSemantics,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw new IOException($"could not open '{path}' for final-path verification (error {Marshal.GetLastWin32Error()})");
        }

        var buffer = new StringBuilder(1024);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity)
        {
            throw new IOException($"GetFinalPathNameByHandle failed for '{path}' (error {Marshal.GetLastWin32Error()})");
        }

        var finalPath = buffer.ToString();
        if (finalPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            finalPath = finalPath[4..];
        }

        return Path.GetFullPath(finalPath);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        FileShare shareMode,
        IntPtr securityAttributes,
        FileMode creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle handle,
        StringBuilder filePath,
        uint filePathLength,
        uint flags);

    /// <summary>Hard-link count of a file; &gt;1 means the staged file is shared outside staging.</summary>
    public static uint GetLinkCount(string filePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return 1;
        }

        using var handle = File.OpenHandle(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            FileOptions.None);
        if (!GetFileInformationByHandle(handle, out var information))
        {
            throw new IOException(
                $"GetFileInformationByHandle failed for '{filePath}' (error {Marshal.GetLastWin32Error()})");
        }

        return information.NumberOfLinks;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle handle,
        out ByHandleFileInformation information);
}
