using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HIS.Portal.State;

/// <summary>Durable write helpers preserving the design's flush and replace semantics.</summary>
internal static class DurableFile
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;

    public static void WriteNew(string path, ReadOnlySpan<byte> bytes)
    {
        using var stream = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            FileOptions.WriteThrough);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    /// <summary>Template → flush → replace (or move when the target does not exist).</summary>
    public static void WriteTemporaryThenReplace(string temporaryPath, string targetPath, string? backupPath)
    {
        if (File.Exists(targetPath))
        {
            File.Replace(temporaryPath, targetPath, backupPath, ignoreMetadataErrors: false);
        }
        else
        {
            File.Move(temporaryPath, targetPath);
        }
    }

    public static void FlushDirectory(string directory)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(directory))
        {
            return;
        }

        // Best effort only: opening a directory handle can be denied by policy. The file-level
        // Flush(true) calls remain the durability boundary that S2 claims.
        try
        {
            using var handle = CreateFileW(
                directory,
                GenericRead | GenericWrite,
                FileShareRead | FileShareWrite | FileShareDelete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics,
                IntPtr.Zero);
            if (!handle.IsInvalid)
            {
                _ = FlushFileBuffers(handle);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException)
        {
        }
    }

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
    private static extern bool FlushFileBuffers(SafeFileHandle fileHandle);
}
