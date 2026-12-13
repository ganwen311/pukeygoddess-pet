using FxePet.Geometry;
using FxePet.Native;

namespace FxePet.Platform;

/// <summary>
/// Cross-platform replacement for System.Windows.Forms.Screen.
/// All coordinates are physical pixels in the global virtual desktop space,
/// with the origin at the top-left of the primary monitor (same convention as Win32).
/// </summary>
public interface IMonitor
{
    string DeviceName { get; }
    PixelRect Bounds { get; }
    PixelRect WorkingArea { get; }
    double Scale { get; }
}

/// <summary>
/// Enumerates other applications' visible windows so the pet can crawl their outlines.
/// Windows: EnumWindows + DWM extended frame bounds.
/// macOS: CGWindowListCopyWindowInfo + kCGWindowBounds.
/// </summary>
public interface IDesktopWindowScanner
{
    IMonitor GetPrimaryMonitor();
    IMonitor GetMonitorForPoint(int x, int y);
    IReadOnlyList<IMonitor> AllMonitors { get; }

    List<TrackedWindow> ScanVisibleWindowsOnMonitor(IMonitor monitor, bool foregroundOnly = false);

    bool IsWindowStillOpenAndVisible(IntPtr hwnd);

    bool IsFullscreenAppActiveOnMonitor(IMonitor monitor);
}

/// <summary>Per-process audio session monitor (Windows: WASAPI session manager).</summary>
public interface IAudioSessionFilter : IDisposable
{
    AudioFilterStatus Poll(
        double nowSec,
        bool whitelistEnabled,
        IReadOnlyCollection<string> whitelistNames,
        float peakThreshold);

    List<AudioSessionApp> GetCurrentAudioApps();
}

/// <summary>Loopback capture + BPM/PLL beat tracker.</summary>
public interface IBeatSyncEngine : IDisposable
{
    void SetAnalysisGate(bool open);
    void NotifyTrackChanged();
    BeatSnapshot GetSnapshot();
}

/// <summary>Launch-at-login (Windows: Run key; macOS: LaunchAgent plist).</summary>
public interface IAutostart
{
    bool IsEnabled { get; }
    void SetEnabled(bool enabled);
}

/// <summary>Per-window native capabilities that Avalonia does not expose directly.</summary>
public interface IWindowPlatform
{
    /// <summary>Make the window ignore mouse input entirely (or restore hit-testing).</summary>
    void SetClickThrough(Avalonia.Controls.Window window, bool enabled);

    /// <summary>Topmost + never steal focus + no taskbar/dock entry.</summary>
    void ConfigureOverlayWindow(Avalonia.Controls.Window window);

    /// <summary>Native handle behind an Avalonia window (HWND / NSWindow*).</summary>
    IntPtr GetNativeHandle(Avalonia.Controls.Window window);

    /// <summary>Force a window to a specific client-area size/position in screen pixels.</summary>
    void MoveResize(Avalonia.Controls.Window window, int x, int y, int width, int height);

    /// <summary>Current mouse position in global screen pixels.</summary>
    (int X, int Y) GetCursorPosition();
}

public interface IPlatform
{
    string Name { get; }

    IDesktopWindowScanner CreateScanner();
    IAudioSessionFilter CreateAudioSessionFilter();
    IBeatSyncEngine CreateBeatEngine();
    IAutostart CreateAutostart(string appName);

    IWindowPlatform Window { get; }

    /// <summary>Per-user writable directory for settings.json.</summary>
    string ConfigDirectory { get; }

    /// <summary>Whether BPM beat sync is available on this platform.</summary>
    bool SupportsBeatSync { get; }
}

public static class PlatformFactory
{
    private static IPlatform? _current;

    public static IPlatform Current => _current ??= OperatingSystem.IsMacOS()
        ? new Mac.MacPlatform()
        : new Windows.WindowsPlatform();

    public static bool IsMacOS => OperatingSystem.IsMacOS();
    public static bool IsWindows => OperatingSystem.IsWindows();
}
