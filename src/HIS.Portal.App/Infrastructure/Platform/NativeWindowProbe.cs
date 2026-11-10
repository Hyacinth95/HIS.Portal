using System.Runtime.InteropServices;
using System.Text;

namespace HIS.Portal.Infrastructure.Platform;

/// <summary>
/// Small Win32 observation helper used to distinguish a real native WebView controller HWND
/// from the Avalonia host HWND that may outlive it. It never creates or destroys windows.
/// </summary>
public sealed record NativeWindowInfo(IntPtr Handle, string ClassName, string Title, bool IsAlive);

public static class NativeWindowProbe
{
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    public static bool IsAlive(IntPtr handle) => handle != IntPtr.Zero && IsWindow(handle);

    public static NativeWindowInfo Describe(IntPtr handle)
    {
        var className = new StringBuilder(256);
        var title = new StringBuilder(256);
        if (handle != IntPtr.Zero)
        {
            GetClassName(handle, className, className.Capacity);
            GetWindowText(handle, title, title.Capacity);
        }

        return new NativeWindowInfo(handle, className.ToString(), title.ToString(), IsAlive(handle));
    }

    public static IReadOnlyList<NativeWindowInfo> EnumerateDescendants(IntPtr parent)
    {
        if (parent == IntPtr.Zero)
            return [];

        var handles = new List<IntPtr>();
        EnumChildWindows(parent, (handle, _) =>
        {
            handles.Add(handle);
            return true;
        }, IntPtr.Zero);

        return handles.Select(Describe).ToArray();
    }

    public static bool IsWebView2ControllerClass(string className) =>
        className.Contains("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase)
        || className.Contains("Chrome_RenderWidgetHostHWND", StringComparison.OrdinalIgnoreCase)
        || className.Contains("WebView2", StringComparison.OrdinalIgnoreCase);
}
