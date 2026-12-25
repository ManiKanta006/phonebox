#if WINDOWS
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace PhoneBox.Agent;

/// <summary>
/// The window in front and the process that owns it (Windows), for everything that follows the focused app: the
/// "app in front" rule, the App console and Computer time. Only the process is read; the title only by <see cref="Title"/>,
/// for a rule about it.
/// </summary>
internal static class FrontWindow
{
    internal sealed record Owner(nint Window, uint Pid, string Process);

    /// <summary>The process that owns the window in front, or null when there is none or it is already gone.</summary>
    public static Owner? Current()
    {
        var window = GetForegroundWindow();
        return window == 0 || GetWindowThreadProcessId(window, out var pid) == 0 ? null : Named(window, pid);
    }

    /// <summary>
    /// As <see cref="Current"/>, but for a Store app the app itself: its window belongs to ApplicationFrameHost, the same
    /// process for all of them, and the app draws into a child window of it.
    /// </summary>
    public static Owner? CurrentApp()
    {
        var front = Current();
        if (front is null || !front.Process.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase)) return front;
        uint app = 0;
        EnumChildWindows(front.Window, (child, _) =>
        {
            var name = new StringBuilder(64);
            GetClassName(child, name, name.Capacity);
            if (name.ToString() != "Windows.UI.Core.CoreWindow" || GetWindowThreadProcessId(child, out var pid) == 0 || pid == front.Pid) return true;
            app = pid;
            return false;
        }, 0);
        return app == 0 ? front : Named(front.Window, app) ?? front;
    }

    /// <summary>The title of a window ("" when it has none), for the window title and website rules; never logged or sent.</summary>
    public static string Title(nint window)
    {
        var title = new StringBuilder(512);
        GetWindowText(window, title, title.Capacity);
        return title.ToString();
    }

    private static Owner? Named(nint window, uint pid)
    {
        try { using var p = Process.GetProcessById((int)pid); return new Owner(window, pid, p.ProcessName); }
        catch { return null; }
    }

    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, StringBuilder name, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hwnd, StringBuilder text, int max);
    private delegate bool EnumWindowsProc(nint hwnd, nint param);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, EnumWindowsProc callback, nint param);
}
#endif
