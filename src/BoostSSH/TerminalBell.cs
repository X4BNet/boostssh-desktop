using System.Runtime.InteropServices;

namespace BoostSSH;

internal static class TerminalBell
{
    internal static bool TryPlay()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return MessageBeep(uint.MaxValue);
            if (!OperatingSystem.IsLinux()) return false;
            nint display = XOpenDisplay(0);
            if (display == 0) return false;
            try { XBell(display, 0); XFlush(display); return true; }
            finally { XCloseDisplay(display); }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        { return false; }
    }
    [DllImport("user32.dll")] private static extern bool MessageBeep(uint type);
    [DllImport("libX11.so.6")] private static extern nint XOpenDisplay(nint display);
    [DllImport("libX11.so.6")] private static extern int XBell(nint display, int percent);
    [DllImport("libX11.so.6")] private static extern int XFlush(nint display);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(nint display);
}
