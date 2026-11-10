using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HIS.Portal.State;

/// <summary>
/// Windows path/volume guard for the authoritative store. It rejects every reparse point on the
/// root, its ancestors and the authoritative subtree before any create/read/lock/commit/recovery
/// access, and compares real volume serial numbers instead of lexical drive prefixes.
/// </summary>
internal static class StatePathSecurity
{
    private const uint InvalidFileAttributes = 0xFFFFFFFF;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorDirectoryNotFound = 267;

    public static void ValidateNoReparsePoints(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var volumeRoot = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(volumeRoot))
        {
            throw new StateFailClosedException(
                StateReasonCodes.StorePathInvalid,
                $"Cannot determine the volume root for '{path}'.");
        }

        var current = volumeRoot;
        var relative = fullPath[volumeRoot.Length..];
        foreach (var segment in relative.Split(
                     new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            var attributes = GetFileAttributesW(current);
            if (attributes == InvalidFileAttributes)
            {
                var error = Marshal.GetLastWin32Error();
                if (error is ErrorFileNotFound or ErrorPathNotFound or ErrorDirectoryNotFound)
                {
                    // Remaining components do not exist yet. Ancestors up to here were checked.
                    return;
                }

                throw new StateFailClosedException(
                    StateReasonCodes.StorePathInvalid,
                    $"Cannot inspect '{current}' (Win32 error {error}).");
            }

            if ((attributes & FileAttributeReparsePoint) != 0)
            {
                throw new StateFailClosedException(
                    StateReasonCodes.StoreReparsePoint,
                    $"Path '{current}' is a reparse point/junction; the state store rejects it.");
            }
        }
    }

    public static uint GetVolumeSerial(string path)
    {
        var probe = Path.GetFullPath(path);
        while (!File.Exists(probe) && !Directory.Exists(probe))
        {
            var parent = Path.GetDirectoryName(probe);
            if (string.IsNullOrEmpty(parent))
            {
                throw new StateFailClosedException(
                    StateReasonCodes.StorePathInvalid,
                    $"No existing ancestor for '{path}'.");
            }

            probe = parent;
        }

        using var handle = CreateFileW(
            probe,
            FileReadAttributes,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            throw new StateFailClosedException(
                StateReasonCodes.StorePathInvalid,
                $"Cannot open '{probe}' to determine its volume (Win32 error {error}).");
        }

        if (!GetFileInformationByHandle(handle, out var information))
        {
            var error = Marshal.GetLastWin32Error();
            throw new StateFailClosedException(
                StateReasonCodes.StorePathInvalid,
                $"Cannot read volume information for '{probe}' (Win32 error {error}).");
        }

        return information.VolumeSerialNumber;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string fileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle fileHandle,
        out ByHandleFileInformation information);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint Low;
        public uint High;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public FileTime CreationTime;
        public FileTime LastAccessTime;
        public FileTime LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
}
