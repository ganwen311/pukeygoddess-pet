using FxePet.Geometry;

namespace FxePet.Platform.Mac;

internal sealed class MacMonitor : IMonitor
{
    public string DeviceName { get; init; } = string.Empty;
    public PixelRect Bounds { get; init; }
    public PixelRect WorkingArea { get; init; }
    public double Scale { get; init; } = 1.0;
    public uint DisplayId { get; init; }
    public bool IsMain { get; init; }
}

/// <summary>
/// macOS window scanner built on CGWindowListCopyWindowInfo.
///
/// Coordinates note: Quartz global display space is measured in POINTS with the origin at the
/// top-left of the primary display 閳?identical to Win32's convention, so all of the original
/// crawling/contour math carries over unchanged. On Retina displays 1 point = 2 pixels; the pet
/// therefore sizes itself in points on macOS (visually identical, just a different unit).
/// </summary>
internal sealed class MacWindowScanner : IDesktopWindowScanner
{
    private const int MenuBarInsetPoints = 25;

    private readonly int _ownPid = Environment.ProcessId;
    private readonly IntPtr _kBounds = MacInterop.Symbol("kCGWindowBounds");
    private readonly IntPtr _kLayer = MacInterop.Symbol("kCGWindowLayer");
    private readonly IntPtr _kAlpha = MacInterop.Symbol("kCGWindowAlpha");
    private readonly IntPtr _kOwnerPid = MacInterop.Symbol("kCGWindowOwnerPID");
    private readonly IntPtr _kOwnerName = MacInterop.Symbol("kCGWindowOwnerName");
    private readonly IntPtr _kNumber = MacInterop.Symbol("kCGWindowNumber");
    private readonly IntPtr _kOnScreen = MacInterop.Symbol("kCGWindowIsOnscreen");

    private static readonly Dictionary<string, IntPtr> _cfKeys = new();

    public IMonitor GetPrimaryMonitor()
    {
        var all = AllMonitors;
        foreach (var m in all)
            if (m is MacMonitor mm && mm.IsMain) return m;
        return all[0];
    }

    public IMonitor GetMonitorForPoint(int x, int y)
    {
        var all = AllMonitors;
        foreach (var m in all)
            if (m.Bounds.Contains(x, y)) return m;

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

    public IReadOnlyList<IMonitor> AllMonitors
    {
        get
        {
            var displays = new uint[16];
            var list = new List<IMonitor>(4);
            if (MacInterop.CGGetActiveDisplayList((uint)displays.Length, displays, out uint count) != 0)
                return FallbackMonitor();

            uint mainId = MacInterop.CGMainDisplayID();

            for (int i = 0; i < count; i++)
            {
                uint id = displays[i];
                var r = MacInterop.CGDisplayBounds(id);
                var bounds = new PixelRect(
                    (int)Math.Round(r.Origin.X),
                    (int)Math.Round(r.Origin.Y),
                    (int)Math.Round(r.Origin.X + r.Size.Width),
                    (int)Math.Round(r.Origin.Y + r.Size.Height));

                bool isMain = id == mainId || MacInterop.CGDisplayIsMain(id);

                // Menu bar lives on the primary display; other displays get the full frame.
                int topInset = isMain && bounds.Height > 3 * MenuBarInsetPoints ? MenuBarInsetPoints : 0;
                var work = new PixelRect(bounds.Left, bounds.Top + topInset, bounds.Right, bounds.Bottom);

                nuint pxWide = MacInterop.CGDisplayPixelsWide(id);
                double scale = r.Size.Width > 0 ? Math.Max(1.0, pxWide / r.Size.Width) : 1.0;

                list.Add(new MacMonitor
                {
                    DeviceName = $"Display{id}",
                    Bounds = bounds,
                    WorkingArea = work,
                    Scale = scale,
                    DisplayId = id,
                    IsMain = isMain
                });
            }

            return list.Count > 0 ? list : FallbackMonitor();
        }
    }

    private static List<IMonitor> FallbackMonitor()
    {
        var r = MacInterop.CGDisplayBounds(MacInterop.CGMainDisplayID());
        var bounds = new PixelRect(0, 0,
            Math.Max(1, (int)Math.Round(r.Size.Width)),
            Math.Max(1, (int)Math.Round(r.Size.Height)));
        return new List<IMonitor>
        {
            new MacMonitor
            {
                DeviceName = "Main",
                Bounds = bounds,
                WorkingArea = new PixelRect(bounds.Left, bounds.Top + MenuBarInsetPoints, bounds.Right, bounds.Bottom),
                Scale = 1.0,
                IsMain = true
            }
        };
    }

    private static bool _diagDone;

    private static void Diag(string msg)
    {
        if (Environment.GetEnvironmentVariable("FXEPET_DEBUG") != "1") return;
        try
        {
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "fxepet_debug.log"),
                $"[mac] {msg}{Environment.NewLine}");
        }
        catch { }
    }

    public List<TrackedWindow> ScanVisibleWindowsOnMonitor(IMonitor monitor, bool foregroundOnly = false)
    {
        var result = new List<TrackedWindow>();

        if (!_diagDone)
        {
            _diagDone = true;
            Diag($"symbols bounds={(long)_kBounds:X} layer={(long)_kLayer:X} alpha={(long)_kAlpha:X} " +
                 $"pid={(long)_kOwnerPid:X} num={(long)_kNumber:X} onscreen={(long)_kOnScreen:X}");
        }
        var workArea = monitor.WorkingArea;
        int zOrder = 0;

        IntPtr array = MacInterop.CGWindowListCopyWindowInfo(
            MacInterop.WindowListOnScreenOnly | MacInterop.WindowListExcludeDesktopElements, 0);
        if (array == IntPtr.Zero)
            return result;

        try
        {
            int count = MacInterop.CFArrayGetCount(array);
            for (int i = 0; i < count; i++)
            {
                IntPtr dict = MacInterop.CFArrayGetValueAtIndex(array, i);
                if (dict == IntPtr.Zero) continue;

                if (!TryGetInt(dict, _kLayer, out int layer) || layer != 0) continue;      // only normal app windows
                if (!TryGetDouble(dict, _kAlpha, out double alpha) || alpha <= 0.01) continue;
                if (!TryGetInt(dict, _kOwnerPid, out int pid) || pid == _ownPid) continue; // never crawl ourselves
                if (!TryGetInt(dict, _kNumber, out int windowNumber) || windowNumber <= 0) continue;

                if (!TryGetRect(dict, _kBounds, out var rect)) continue;
                if (rect.Width < 80 || rect.Height < 50) continue;

                var inter = rect.Intersect(workArea);
                if (inter.IsEmpty || inter.Width < 30 || inter.Height < 30) continue;

                result.Add(new TrackedWindow(new IntPtr(windowNumber), rect, IsMaximizedLike(rect, monitor), zOrder++));

                if (foregroundOnly) break; // CGWindowList is ordered front-to-back
            }
        }
        finally
        {
            MacInterop.CFRelease(array);
        }

        if (!_scanLogged)
        {
            _scanLogged = true;
            Diag($"scan work={workArea} -> {result.Count} windows");
            foreach (var w in result) Diag($"  win {w.Rect} max={w.IsMaximized}");
        }

        return result;
    }

    private static bool _scanLogged;

    /// <summary>macOS has no IsZoomed; a window filling the work area is treated as maximized.</summary>
    private static bool IsMaximizedLike(PixelRect rect, IMonitor monitor)
    {
        var b = monitor.Bounds;
        return rect.Left <= b.Left + 2 && rect.Top <= b.Top + 2 &&
               rect.Right >= b.Right - 2 && rect.Bottom >= b.Bottom - 2;
    }

    public bool IsWindowStillOpenAndVisible(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        int target = (int)hwnd;

        IntPtr array = MacInterop.CGWindowListCopyWindowInfo(
            MacInterop.WindowListOnScreenOnly | MacInterop.WindowListExcludeDesktopElements, 0);
        if (array == IntPtr.Zero) return false;

        try
        {
            int count = MacInterop.CFArrayGetCount(array);
            for (int i = 0; i < count; i++)
            {
                IntPtr dict = MacInterop.CFArrayGetValueAtIndex(array, i);
                if (dict == IntPtr.Zero) continue;
                if (TryGetInt(dict, _kNumber, out int number) && number == target)
                    return true;
            }
            return false;
        }
        finally
        {
            MacInterop.CFRelease(array);
        }
    }

    public bool IsFullscreenAppActiveOnMonitor(IMonitor monitor)
    {
        var b = monitor.Bounds;
        IntPtr array = MacInterop.CGWindowListCopyWindowInfo(
            MacInterop.WindowListOnScreenOnly | MacInterop.WindowListExcludeDesktopElements, 0);
        if (array == IntPtr.Zero) return false;

        try
        {
            int count = MacInterop.CFArrayGetCount(array);
            for (int i = 0; i < count; i++)
            {
                IntPtr dict = MacInterop.CFArrayGetValueAtIndex(array, i);
                if (dict == IntPtr.Zero) continue;

                if (!TryGetInt(dict, _kLayer, out int layer) || layer != 0) continue;
                if (!TryGetInt(dict, _kOwnerPid, out int pid) || pid == _ownPid) continue;
                if (!TryGetRect(dict, _kBounds, out var rect)) continue;

                if (rect.Left <= b.Left + 2 && rect.Top <= b.Top + 2 &&
                    rect.Right >= b.Right - 2 && rect.Bottom >= b.Bottom - 2)
                {
                    return true;
                }
            }
            return false;
        }
        finally
        {
            MacInterop.CFRelease(array);
        }
    }

    // 閳光偓閳光偓 CFDictionary helpers 閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓閳光偓

    private static IntPtr Key(string name)
    {
        if (_cfKeys.TryGetValue(name, out var cached)) return cached;
        IntPtr cf = MacInterop.CFStringCreateWithCString(IntPtr.Zero, name, MacInterop.Utf8);
        _cfKeys[name] = cf;
        return cf;
    }

    private static bool TryGetInt(IntPtr dict, IntPtr key, out int value)
    {
        value = 0;
        if (key == IntPtr.Zero) return false;
        IntPtr num = MacInterop.CFDictionaryGetValue(dict, key);
        if (num == IntPtr.Zero) return false;
        return MacInterop.CFNumberGetValue(num, MacInterop.NumberIntType, out value);
    }

    private static bool TryGetDouble(IntPtr dict, IntPtr key, out double value)
    {
        value = 0;
        if (key == IntPtr.Zero) return false;
        IntPtr num = MacInterop.CFDictionaryGetValue(dict, key);
        if (num == IntPtr.Zero) return false;
        return MacInterop.CFNumberGetValue(num, MacInterop.NumberDoubleType, out value);
    }

    private static bool TryGetRect(IntPtr dict, IntPtr key, out PixelRect rect)
    {
        rect = default;
        if (key == IntPtr.Zero) return false;

        IntPtr boundsDict = MacInterop.CFDictionaryGetValue(dict, key);
        if (boundsDict == IntPtr.Zero) return false;

        if (!TryGetDouble(boundsDict, Key("X"), out double x) ||
            !TryGetDouble(boundsDict, Key("Y"), out double y) ||
            !TryGetDouble(boundsDict, Key("Width"), out double w) ||
            !TryGetDouble(boundsDict, Key("Height"), out double h))
        {
            return false;
        }

        rect = new PixelRect(
            (int)Math.Round(x),
            (int)Math.Round(y),
            (int)Math.Round(x + w),
            (int)Math.Round(y + h));
        return true;
    }

    /// <summary>Owner process display name 閳?handy for debug logging / tracing.</summary>
    public static string GetOwnerName(IntPtr dict, IntPtr key)
    {
        IntPtr cf = MacInterop.CFDictionaryGetValue(dict, key);
        if (cf == IntPtr.Zero) return string.Empty;
        var buf = new byte[512];
        return MacInterop.CFStringGetCString(cf, buf, buf.Length, MacInterop.Utf8)
            ? System.Text.Encoding.UTF8.GetString(buf).TrimEnd('\0')
            : string.Empty;
    }
}
