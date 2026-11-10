using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace HIS.Portal.Host.Infrastructure;

/// <summary>
/// Minimal Win32 window activation helper. It never creates or destroys a window; it only asks
/// Windows to restore/foreground the existing host HWND. Foreground permission can still be
/// denied by the OS, so callers must record what was actually observed.
/// </summary>
public static class NativeWindow
{
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    private const int SwRestore = 9;

    public static IntPtr TryGetHandle(Window window) =>
        window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;

    public static bool TryActivate(Window window)
    {
        var handle = TryGetHandle(window);
        if (handle == IntPtr.Zero)
            return false;

        if (IsIconic(handle))
            ShowWindow(handle, SwRestore);

        return SetForegroundWindow(handle);
    }

    public static bool IsForegroundProcess(int processId)
    {
        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero)
            return false;

        GetWindowThreadProcessId(foreground, out var foregroundProcessId);
        return foregroundProcessId == (uint)processId;
    }

    public static IntPtr ForegroundWindow() => GetForegroundWindow();
}
