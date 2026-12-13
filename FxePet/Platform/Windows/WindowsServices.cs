using System.Runtime.InteropServices;
using Avalonia.Controls;
using FxePet.Native;
using Microsoft.Win32;

namespace FxePet.Platform.Windows;

internal sealed class WindowsAudioSessionFilter : IAudioSessionFilter
{
    private readonly AudioSessionFilter _inner = new();

    public AudioFilterStatus Poll(double nowSec, bool whitelistEnabled,
        IReadOnlyCollection<string> whitelistNames, float peakThreshold)
        => _inner.Poll(nowSec, whitelistEnabled, whitelistNames, peakThreshold);

    public List<AudioSessionApp> GetCurrentAudioApps() => _inner.GetCurrentAudioApps();

    public void Dispose() => _inner.Dispose();
}

internal sealed class WindowsBeatEngine : IBeatSyncEngine
{
    private readonly BeatSyncEngine _inner = new();

    public void SetAnalysisGate(bool open) => _inner.SetAnalysisGate(open);
    public void NotifyTrackChanged() => _inner.NotifyTrackChanged();
    public BeatSnapshot GetSnapshot() => _inner.GetSnapshot();
    public void Dispose() => _inner.Dispose();
}

internal sealed class WindowsAutostart : IAutostart
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly string _valueName;

    public WindowsAutostart(string appName) => _valueName = appName;

    public bool IsEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
                return key?.GetValue(_valueName) is string val && !string.IsNullOrWhiteSpace(val);
            }
            catch
            {
                return false;
            }
        }
    }

    public void SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key == null) return;

            if (enabled)
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                    key.SetValue(_valueName, $"\"{exePath}\"");
            }
            else
            {
                key.DeleteValue(_valueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Ignore registry permission errors
        }
    }
}

internal sealed class WindowsWindowPlatform : IWindowPlatform
{
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X, Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    public IntPtr GetNativeHandle(Window window)
        => window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;

    public void ConfigureOverlayWindow(Window window)
    {
        IntPtr hwnd = GetNativeHandle(window);
        if (hwnd == IntPtr.Zero) return;

        long exStyle = Win32Api.GetWindowLongPtr(hwnd, Win32Api.GWL_EXSTYLE).ToInt64();
        exStyle |= Win32Api.WS_EX_TOOLWINDOW | Win32Api.WS_EX_NOACTIVATE;
        Win32Api.SetWindowLongPtr(hwnd, Win32Api.GWL_EXSTYLE, new IntPtr(exStyle));

        Win32Api.SetWindowPos(hwnd, Win32Api.HWND_TOPMOST, 0, 0, 0, 0,
            Win32Api.SWP_NOMOVE | Win32Api.SWP_NOSIZE | Win32Api.SWP_NOACTIVATE | Win32Api.SWP_FRAMECHANGED);
    }

    public void SetClickThrough(Window window, bool enabled)
    {
        IntPtr hwnd = GetNativeHandle(window);
        if (hwnd == IntPtr.Zero) return;

        long exStyle = Win32Api.GetWindowLongPtr(hwnd, Win32Api.GWL_EXSTYLE).ToInt64();
        if (enabled) exStyle |= Win32Api.WS_EX_TRANSPARENT;
        else exStyle &= ~Win32Api.WS_EX_TRANSPARENT;

        Win32Api.SetWindowLongPtr(hwnd, Win32Api.GWL_EXSTYLE, new IntPtr(exStyle));
        Win32Api.SetWindowPos(hwnd, Win32Api.HWND_TOPMOST, 0, 0, 0, 0,
            Win32Api.SWP_NOMOVE | Win32Api.SWP_NOSIZE | Win32Api.SWP_NOACTIVATE | Win32Api.SWP_FRAMECHANGED);
    }

    public void MoveResize(Window window, int x, int y, int width, int height)
    {
        IntPtr hwnd = GetNativeHandle(window);
        if (hwnd == IntPtr.Zero) return;

        Win32Api.SetWindowPos(hwnd, Win32Api.HWND_TOPMOST, x, y, width, height,
            Win32Api.SWP_NOACTIVATE);
    }

    public (int X, int Y) GetCursorPosition()
        => GetCursorPos(out var pt) ? (pt.X, pt.Y) : (0, 0);
}

internal sealed class WindowsPlatform : IPlatform
{
    public string Name => "Windows";

    public IWindowPlatform Window { get; } = new WindowsWindowPlatform();

    public string ConfigDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "pukeygoddess-pet");

    public bool SupportsBeatSync => true;

    public IDesktopWindowScanner CreateScanner() => new WindowsWindowScanner();
    public IAudioSessionFilter CreateAudioSessionFilter() => new WindowsAudioSessionFilter();
    public IBeatSyncEngine CreateBeatEngine() => new WindowsBeatEngine();
    public IAutostart CreateAutostart(string appName) => new WindowsAutostart(appName);
}
