using Avalonia.Controls;
using FxePet.Native;

namespace FxePet.Platform.Mac;

/// <summary>
/// macOS platform. Window scanning / click-through / audio capture are implemented with
/// CoreGraphics + CoreAudio P/Invoke (see partial files in this folder).
/// </summary>
internal sealed class MacPlatform : IPlatform
{
    public string Name => "macOS";

    public IWindowPlatform Window { get; } = new MacWindowPlatform();

    public string ConfigDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "pukeygoddess-pet");

    public bool SupportsBeatSync => true; // true once the output device is a loopback driver

    public IDesktopWindowScanner CreateScanner() => new MacWindowScanner();
    public IAudioSessionFilter CreateAudioSessionFilter() => new MacAudioSessionFilter();
    public IBeatSyncEngine CreateBeatEngine() => new MacBeatEngine();
    public IAutostart CreateAutostart(string appName) => new MacAutostart(appName);
}

