using FxePet.Geometry;
using FxePet.Native;

namespace FxePet.Platform.Windows;

/// <summary>
/// Win32/DWM implementation of <see cref="IDesktopWindowScanner"/>.
/// Ported from the original DesktopWindowScanner but stripped of System.Windows.Forms.Screen.
/// </summary>
internal sealed class WindowsWindowScanner : IDesktopWindowScanner
{
    private static readonly HashSet<string> ExcludedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "ForegroundStaging",
        "MultitaskingViewFrame",
        "TaskListThumbnailWnd",
        "DummyDWMListenerWindow",
        "EdgeUiInputTopWndClass",
        "Xaml_WindowedPopupClass",
        "PopupHost",
        "Windows.UI.Core.CoreWindow",
        "TopLevelWindowForOverflowXamlIsland",
        "Shell_InputSwitchTopLevelWindow",
        "LivePreview",
        "CEF-OSC-WIDGET"
    };

    private readonly uint _currentPid = (uint)Environment.ProcessId;
    private IntPtr _lastExternalForegroundHwnd = IntPtr.Zero;

    public IMonitor GetPrimaryMonitor() => WindowsDisplay.Primary();

    public IMonitor GetMonitorForPoint(int x, int y) => WindowsDisplay.ForPoint(x, y);

    public IReadOnlyList<IMonitor> AllMonitors => WindowsDisplay.All();

    public List<TrackedWindow> ScanVisibleWindowsOnMonitor(IMonitor monitor, bool foregroundOnly = false)
    {
        var workArea = monitor.WorkingArea;

        if (foregroundOnly)
            return ScanForegroundWindowOnMonitor(workArea);

        var result = new List<TrackedWindow>();
        int zOrder = 0;

        Win32Api.EnumWindows((hWnd, _) =>
        {
            if (ShouldIncludeWindow(hWnd, workArea, out var rect, out bool isMaximized))
                result.Add(new TrackedWindow(hWnd, rect, isMaximized, zOrder++));
            return true;
        }, IntPtr.Zero);

        return result;
    }

    public bool IsWindowStillOpenAndVisible(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return false;
        return Win32Api.IsWindowVisible(hWnd) &&
               !Win32Api.IsIconic(hWnd) &&
               !Win32Api.IsWindowCloaked(hWnd);
    }

    private List<TrackedWindow> ScanForegroundWindowOnMonitor(PixelRect workArea)
    {
        var result = new List<TrackedWindow>(1);
        IntPtr fg = Win32Api.GetForegroundWindow();

        if (fg != IntPtr.Zero)
        {
            Win32Api.GetWindowThreadProcessId(fg, out uint pid);
            if (pid != _currentPid)
            {
                string cls = Win32Api.GetClassNameString(fg);
                // Clicked desktop / taskbar -> no active app window, crawl screen edges
                _lastExternalForegroundHwnd = ExcludedClasses.Contains(cls) ? IntPtr.Zero : fg;
            }
            // If pid == _currentPid (e.g., user opened our SettingsWindow), keep _lastExternalForegroundHwnd!
        }

        if (_lastExternalForegroundHwnd != IntPtr.Zero &&
            ShouldIncludeWindow(_lastExternalForegroundHwnd, workArea, out var rect, out bool isMaximized))
        {
            result.Add(new TrackedWindow(_lastExternalForegroundHwnd, rect, isMaximized, 0));
        }

        return result;
    }

    private bool ShouldIncludeWindow(IntPtr hWnd, PixelRect workArea, out PixelRect rect, out bool isMaximized)
    {
        rect = default;
        isMaximized = false;

        Win32Api.GetWindowThreadProcessId(hWnd, out uint pid);
        if (pid == _currentPid)
            return false;

        if (!Win32Api.IsWindowVisible(hWnd) || Win32Api.IsIconic(hWnd))
            return false;

        if (Win32Api.IsWindowCloaked(hWnd))
            return false;

        long style = Win32Api.GetWindowLongPtr(hWnd, Win32Api.GWL_STYLE).ToInt64();
        if ((style & Win32Api.WS_CHILD) != 0)
            return false;

        long exStyle = Win32Api.GetWindowLongPtr(hWnd, Win32Api.GWL_EXSTYLE).ToInt64();

        // Ignore click-through transparent overlays (HUDs, other widgets, wallpapers)
        if ((exStyle & Win32Api.WS_EX_LAYERED) != 0 && (exStyle & Win32Api.WS_EX_TRANSPARENT) != 0)
            return false;

        // Ignore tool windows unless explicitly marked as an app window
        if ((exStyle & Win32Api.WS_EX_TOOLWINDOW) != 0 && (exStyle & Win32Api.WS_EX_APPWINDOW) == 0)
            return false;

        // Ignore non-activating helper popups without title
        if ((exStyle & Win32Api.WS_EX_NOACTIVATE) != 0 && Win32Api.GetWindowTextLength(hWnd) == 0)
            return false;

        string cls = Win32Api.GetClassNameString(hWnd);
        if (ExcludedClasses.Contains(cls))
            return false;

        if (!Win32Api.TryGetWindowBounds(hWnd, out var raw))
            return false;

        rect = new PixelRect(raw.Left, raw.Top, raw.Right, raw.Bottom);
        if (rect.Width < 80 || rect.Height < 50)
            return false;

        var inter = rect.Intersect(workArea);
        if (inter.IsEmpty || inter.Width < 30 || inter.Height < 30)
            return false;

        isMaximized = Win32Api.IsZoomed(hWnd);
        return true;
    }

    /// <summary>
    /// Detects exclusive fullscreen games or borderless fullscreen video playback,
    /// while deliberately NOT triggering on ordinary maximized desktop windows.
    /// </summary>
    public bool IsFullscreenAppActiveOnMonitor(IMonitor monitor)
    {
        if (Win32Api.SHQueryUserNotificationState(out var state) == 0)
        {
            if (state == Win32Api.QUERY_USER_NOTIFICATION_STATE.QUNS_RUNNING_D3D_FULL_SCREEN ||
                state == Win32Api.QUERY_USER_NOTIFICATION_STATE.QUNS_PRESENTATION_MODE)
            {
                return true;
            }
        }

        IntPtr fg = Win32Api.GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;

        Win32Api.GetWindowThreadProcessId(fg, out uint pid);
        if (pid == _currentPid) return false;

        string cls = Win32Api.GetClassNameString(fg);
        if (ExcludedClasses.Contains(cls)) return false;

        if (Win32Api.IsZoomed(fg))
        {
            long style = Win32Api.GetWindowLongPtr(fg, Win32Api.GWL_STYLE).ToInt64();
            if ((style & Win32Api.WS_THICKFRAME) != 0)
                return false;
        }

        if (!Win32Api.TryGetWindowBounds(fg, out var fgRect))
            return false;

        var bounds = monitor.Bounds;
        bool coversFullMonitor =
            fgRect.Left <= bounds.Left + 2 &&
            fgRect.Top <= bounds.Top + 2 &&
            fgRect.Right >= bounds.Right - 2 &&
            fgRect.Bottom >= bounds.Bottom - 2;

        if (!coversFullMonitor) return false;

        long fgStyle = Win32Api.GetWindowLongPtr(fg, Win32Api.GWL_STYLE).ToInt64();
        bool hasStandardFrame = (fgStyle & Win32Api.WS_CAPTION) == Win32Api.WS_CAPTION &&
                                (fgStyle & Win32Api.WS_THICKFRAME) != 0;
        return !hasStandardFrame;
    }
}
