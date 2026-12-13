using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using FxePet.Native;

namespace FxePet.Platform.Mac;

internal sealed class MacWindowPlatform : IWindowPlatform
{
    // NSWindowCollectionBehavior: CanJoinAllSpaces | Stationary | IgnoresCycle | FullScreenAuxiliary
    private const ulong CollectionBehavior = (1UL << 0) | (1UL << 4) | (1UL << 6) | (1UL << 8);
    private const long NsFloatingWindowLevel = 3;

    public IntPtr GetNativeHandle(Window window)
        => window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;

    public void ConfigureOverlayWindow(Window window)
    {
        IntPtr nsWindow = GetNativeHandle(window);
        if (nsWindow == IntPtr.Zero) return;

        // Float above normal apps on every Space, keep it out of Mission Control cycling,
        // and stay visible when another app is focused.
        MacInterop.SetULong(nsWindow, "setCollectionBehavior:", CollectionBehavior);
        MacInterop.SetLong(nsWindow, "setLevel:", NsFloatingWindowLevel);
        MacInterop.SetBool(nsWindow, "setHidesOnDeactivate:", false);
        MacInterop.SetBool(nsWindow, "setHasShadow:", false);
        MacInterop.SetBool(nsWindow, "setOpaque:", false);
        MacInterop.SetBool(nsWindow, "setMovableByWindowBackground:", false);
    }

    public void SetClickThrough(Window window, bool enabled)
    {
        IntPtr nsWindow = GetNativeHandle(window);
        if (nsWindow == IntPtr.Zero) return;

        // NOTE: this is all-or-nothing per window on macOS. Per-pixel hit testing is implemented
        // in PetWindow by toggling this flag based on the alpha under the cursor.
        MacInterop.SetBool(nsWindow, "setIgnoresMouseEvents:", enabled);
    }

    public void MoveResize(Window window, int x, int y, int width, int height)
    {
        // Quartz global space and Avalonia's macOS window coordinates are both in POINTS with a
        // top-left origin, so no DPI conversion is required here (unlike Windows).
        // Defensive: never hand NaN/huge values to AppKit (a bad monitor rect could otherwise
        // park the window off every screen or wedge the compositor).
        if (double.IsNaN(width) || double.IsNaN(height)) return;

        const int Limit = 100_000;
        x = Math.Clamp(x, -Limit, Limit);
        y = Math.Clamp(y, -Limit, Limit);
        int w = Math.Clamp(width, 1, 4096);
        int h = Math.Clamp(height, 1, 4096);

        window.Position = new PixelPoint(x, y);
        window.Width = w;
        window.Height = h;
    }

    public (int X, int Y) GetCursorPosition()
    {
        IntPtr ev = MacInterop.CGEventCreate(IntPtr.Zero);
        if (ev == IntPtr.Zero) return (0, 0);
        try
        {
            var p = MacInterop.CGEventGetLocation(ev);
            return ((int)Math.Round(p.X), (int)Math.Round(p.Y));
        }
        finally
        {
            MacInterop.CFRelease(ev);
        }
    }
}

internal sealed class MacAutostart : IAutostart
{
    private readonly string _label;
    private readonly string _plistPath;

    public MacAutostart(string appName)
    {
        _label = appName;
        _plistPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "LaunchAgents", $"{appName}.plist");
    }

    public bool IsEnabled => File.Exists(_plistPath);

    public void SetEnabled(bool enabled)
    {
        try
        {
            if (!enabled)
            {
                if (File.Exists(_plistPath)) File.Delete(_plistPath);
                return;
            }

            // Inside a .app bundle Environment.ProcessPath points at Foo.app/Contents/MacOS/Foo,
            // which is exactly what launchd wants; for `dotnet run` it points at the dotnet host.
            string exe = Environment.ProcessPath ?? string.Empty;
            if (string.IsNullOrWhiteSpace(exe)) return;

            Directory.CreateDirectory(Path.GetDirectoryName(_plistPath)!);

            string plist = $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0">
                <dict>
                    <key>Label</key>
                    <string>{_label}</string>
                    <key>ProgramArguments</key>
                    <array>
                        <string>{System.Security.SecurityElement.Escape(exe)}</string>
                    </array>
                    <key>RunAtLoad</key>
                    <true/>
                    <key>LimitLoadToSessionType</key>
                    <string>Aqua</string>
                </dict>
                </plist>
                """;

            File.WriteAllText(_plistPath, plist);
        }
        catch
        {
            // Sandboxed / non-writable LaunchAgents folder 鈥?silently ignore, same as the Windows build.
        }
    }
}

/// <summary>
/// macOS audio activity probe.
///
/// macOS gives no WASAPI-equivalent loopback without either an audio tap (macOS 14.2+, ObjC-only
/// API) or a virtual device such as BlackHole, so this implementation only reports whether the
/// default output device is actively streaming. Music-dance reactions work; BPM beat-locking does
/// not (see MacBeatEngine).
/// </summary>
internal sealed class MacAudioSessionFilter : IAudioSessionFilter
{
    public AudioFilterStatus Poll(double nowSec, bool whitelistEnabled,
        IReadOnlyCollection<string> whitelistNames, float peakThreshold)
    {
        bool running;
        try { running = MacAudio.IsDefaultOutputRunning(); }
        catch { running = false; }

        // macOS offers no cheap per-process peak level here, so approximate with the running flag.
        return running
            ? new AudioFilterStatus(true, "绯荤粺闊抽杈撳嚭", 0.05f)
            : default;
    }

    public List<AudioSessionApp> GetCurrentAudioApps() => new();

    public void Dispose() { }
}

/// <summary>
/// macOS BPM engine.
///
/// The DSP (FFT + spectral flux + long-window BPM histogram + PLL) is the *same* code as Windows 鈥?/// <see cref="BeatSyncEngine"/> is constructed with <c>startCapture: false</c> and fed float32 PCM
/// by <see cref="MacLoopbackCapture"/>. The only platform dependency is the audio source:
/// it loopbacks the default output device through its input scope, which requires that output
/// device to be a loopback driver (BlackHole / Loopback / Soundflower / an Aggregate Device).
///
/// With ordinary speakers there are no input streams: capture does not start and the pet keeps
/// its audio-activity dancing without beat locking (the settings panel shows "鏈攣瀹?).
/// </summary>
internal sealed class MacBeatEngine : IBeatSyncEngine
{
    private readonly BeatSyncEngine _dsp = new(startCapture: false);
    private readonly MacLoopbackCapture _capture = new();

    public MacBeatEngine()
    {
        bool ok = _capture.Start((buffer, count) => _dsp.FeedExternalSamples(buffer, count));
        if (ok)
            _dsp.SetExternalSampleRate(_capture.SampleRate);
    }

    public bool LoopbackAvailable => _capture.IsRunning;

    public void SetAnalysisGate(bool open) => _dsp.SetAnalysisGate(open);
    public void NotifyTrackChanged() => _dsp.NotifyTrackChanged();
    public BeatSnapshot GetSnapshot() => _dsp.GetSnapshot();

    public void Dispose()
    {
        _capture.Dispose();
        _dsp.Dispose();
    }
}

internal static class MacAudio
{
    private const uint SystemObject = 1; // kAudioObjectSystemObject

    public static bool IsDefaultOutputRunning()
    {
        uint device = GetDefaultOutputDevice();
        if (device == 0) return false;

        var addr = new MacInterop.AudioObjectPropertyAddress
        {
            Selector = MacInterop.FourCC("gone"), // kAudioDevicePropertyDeviceIsRunningSomewhere
            Scope = MacInterop.AudioObjectPropertyScopeGlobal,
            Element = 0
        };

        uint size = sizeof(uint);
        IntPtr buf = Marshal.AllocHGlobal(sizeof(uint));
        try
        {
            if (MacInterop.AudioObjectGetPropertyData(device, ref addr, 0, IntPtr.Zero, ref size, buf) != 0)
                return false;
            return Marshal.ReadInt32(buf) != 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static uint GetDefaultOutputDevice()
    {
        var addr = new MacInterop.AudioObjectPropertyAddress
        {
            Selector = MacInterop.FourCC("dOut"), // kAudioHardwarePropertyDefaultOutputDevice
            Scope = MacInterop.AudioObjectPropertyScopeGlobal,
            Element = 0
        };

        uint size = sizeof(uint);
        IntPtr buf = Marshal.AllocHGlobal(sizeof(uint));
        try
        {
            if (MacInterop.AudioObjectGetPropertyData(SystemObject, ref addr, 0, IntPtr.Zero, ref size, buf) != 0)
                return 0;
            return (uint)Marshal.ReadInt32(buf);
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }
}
