using System.Runtime.InteropServices;
using FxePet.Geometry;

namespace FxePet.Platform.Windows;

/// <summary>
/// Win32 monitor enumeration. Replaces System.Windows.Forms.Screen so that the project
/// can target a cross-platform TFM. All values are physical pixels.
/// </summary>
internal sealed class WindowsMonitor : IMonitor
{
    public string DeviceName { get; }
    public PixelRect Bounds { get; }
    public PixelRect WorkingArea { get; }
    public double Scale { get; }
    public bool IsPrimary { get; }

    public WindowsMonitor(string deviceName, PixelRect bounds, PixelRect workArea, double scale, bool isPrimary)
    {
        DeviceName = deviceName;
        Bounds = bounds;
        WorkingArea = workArea;
        Scale = scale;
        IsPrimary = isPrimary;
    }
}

internal static class WindowsDisplay
{
    private const uint MonitorInfofPrimary = 0x00000001;
    private const int MdtEffectiveDpi = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X, Y;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("user32.dll")]
    private static extern bool MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(IntPtr hMonitor);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    private static readonly object _cacheLock = new();
    private static List<WindowsMonitor>? _cache;
    private static DateTime _cacheStamp = DateTime.MinValue;

    public static IReadOnlyList<IMonitor> All()
    {
        lock (_cacheLock)
        {
            // Monitors change rarely; 1s cache avoids hammering EnumDisplayMonitors on the 18Hz poll loop.
            if (_cache != null && (DateTime.UtcNow - _cacheStamp).TotalSeconds < 1.0)
                return _cache;

            var list = new List<WindowsMonitor>(4);
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref RECT rect, IntPtr data) =>
            {
                var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (!GetMonitorInfo(hMon, ref mi))
                    return true;

                double scale = 1.0;
                if (GetDpiForMonitor(hMon, MdtEffectiveDpi, out uint dpiX, out _) == 0 && dpiX > 0)
                    scale = dpiX / 96.0;

                list.Add(new WindowsMonitor(
                    mi.szDevice ?? string.Empty,
                    new PixelRect(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom),
                    new PixelRect(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom),
                    scale,
                    (mi.dwFlags & MonitorInfofPrimary) != 0));

                return true;
            }, IntPtr.Zero);

            if (list.Count == 0)
            {
                // Extremely defensive fallback: derive a virtual screen from the system metrics.
                int w = GetSystemMetrics(0);
                int h = GetSystemMetrics(1);
                list.Add(new WindowsMonitor("PRIMARY", new PixelRect(0, 0, w, h), new PixelRect(0, 0, w, h), 1.0, true));
            }

            _cache = list;
            _cacheStamp = DateTime.UtcNow;
            return list;
        }
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    public static IMonitor Primary()
    {
        var all = All();
        foreach (var m in all)
            if (m is WindowsMonitor wm && wm.IsPrimary) return m;
        return all[0];
    }

    public static IMonitor ForPoint(int x, int y)
    {
        var all = All();
        foreach (var m in all)
            if (m.Bounds.Contains(x, y)) return m;

        // Nearest monitor by centre distance (handles points in dead gaps of a non-rectangular arrangement).
        IMonitor best = all[0];
        double bestDist = double.MaxValue;
        foreach (var m in all)
        {
            double cx = (m.Bounds.Left + m.Bounds.Right) * 0.5;
            double cy = (m.Bounds.Top + m.Bounds.Bottom) * 0.5;
            double d = (cx - x) * (cx - x) + (cy - y) * (cy - y);
            if (d < bestDist) { bestDist = d; best = m; }
        }
        return best;
    }
}
