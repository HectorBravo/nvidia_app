using System;
using System.Runtime.InteropServices;

namespace HectorBravo.Nvidia.Monitor;

/// <summary>
/// Minimal Win32 helpers for multi-monitor placement, so the dashboard can restore its
/// window on the monitor the user left it on (not always the primary) and centre a first
/// run on the monitor under the cursor. All calls are best-effort.
///
/// NOTE: assumes a System-DPI-aware process (the WPF default here), so one uniform scale
/// factor (GetDpiForSystem / 96) maps WPF device-independent units ↔ physical pixels for
/// every monitor. On mixed-DPI setups a restored window can be a few pixels off, but it
/// still lands on the correct monitor.
/// </summary>
internal static class MonitorInfo
{
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002; // used with MonitorFromPoint

    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref RECT lprc, uint dwFlags); // 0 = TONULL

    /// <summary>Uniform DIP→pixel scale for the whole desktop (1.0 at 100%, 1.5 at 150%, …).</summary>
    public static double Scale()
    {
        try
        {
            uint dpi = GetDpiForSystem();
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }
        catch { return 1.0; }
    }

    /// <summary>True when a window at (left,top,w,h) in WPF DIPs overlaps a connected monitor.</summary>
    public static bool RectOnSomeMonitor(double left, double top, double w, double h)
    {
        try
        {
            double s = Scale();
            var r = new RECT
            {
                Left = (int)Math.Round(left * s),
                Top = (int)Math.Round(top * s),
                Right = (int)Math.Round((left + w) * s),
                Bottom = (int)Math.Round((top + h) * s),
            };
            // MONITOR_DEFAULTTONULL (0) returns NULL when the rect intersects no display.
            return MonitorFromRect(ref r, 0) != IntPtr.Zero;
        }
        catch
        {
            return true; // if we can't check, trust the saved placement rather than move it
        }
    }

    /// <summary>Working area (in WPF DIPs) of the monitor currently under the mouse cursor.</summary>
    public static bool TryGetCursorWorkAreaDips(out double left, out double top, out double width, out double height)
    {
        left = top = width = height = 0;
        try
        {
            if (!GetCursorPos(out var p)) return false;
            var h = MonitorFromPoint(p, MONITOR_DEFAULTTONEAREST);
            if (h == IntPtr.Zero) return false;
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(h, ref mi)) return false;
            double s = Scale();
            left = mi.rcWork.Left / s;
            top = mi.rcWork.Top / s;
            width = (mi.rcWork.Right - mi.rcWork.Left) / s;
            height = (mi.rcWork.Bottom - mi.rcWork.Top) / s;
            return width > 0 && height > 0;
        }
        catch { return false; }
    }
}
