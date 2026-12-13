using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using FxePet.Core;
using FxePet.Native;
using FxePet.Platform;
using FxePet.UI;

namespace FxePet;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private IClassicDesktopStyleApplicationLifetime? _desktop;

    private IAudioSessionFilter? _audioSessionFilter;
    private IBeatSyncEngine? _beatEngine;
    private PetController? _controller;
    private PetWindow? _petWindow;
    private TrayManager? _trayManager;
    private SettingsWindow? _settingsWindow;

    public AppSettings Settings { get; private set; } = new();
    public ClipLibrary ClipLibrary { get; private set; } = new();
    public IPlatform Platform => PlatformFactory.Current;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // The pet lives in the tray; quitting is explicit (graceful farewell animation).
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _desktop = desktop;
            Boot();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void Boot()
    {
        // "Local\" is Windows-only; a plain name works on both Win32 and POSIX named mutexes.
        _singleInstanceMutex = new Mutex(true, "pukeygoddess_pet_SingleInstance_Mutex", out bool createdNew);
        if (!createdNew)
        {
            ShowAlreadyRunningDialog();
            _desktop?.Shutdown();
            return;
        }

        Settings = AppSettings.Load();
        ClipLibrary = new ClipLibrary();

        var platform = PlatformFactory.Current;
        _audioSessionFilter = platform.CreateAudioSessionFilter();
        _beatEngine = platform.CreateBeatEngine();

        _controller = new PetController(
            platform.CreateScanner(),
            _audioSessionFilter,
            _beatEngine,
            ClipLibrary,
            Settings);

        _controller.StateChanged += () => Dispatcher.UIThread.Post(ApplyLiveSettings);

        _trayManager = new TrayManager(
            Settings,
            _controller,
            onSettingsChanged: ApplyLiveSettings,
            onOpenSettings: OpenSettingsWindow,
            onExit: RequestGracefulExit);

        _petWindow = new PetWindow(
            _controller,
            ClipLibrary,
            Settings,
            showContextMenu: (x, y) => _trayManager.ShowContextMenuAt(x, y));

        _trayManager.MenuAnchor = _petWindow;
        _petWindow.Show();
    }

    private void ApplyLiveSettings()
    {
        _controller?.RefreshWhitelistSnapshot();
        _petWindow?.ApplyWindowStyles();
        _trayManager?.SyncMenuStates();
        _settingsWindow?.SyncControlsFromSettings();
    }

    private void OpenSettingsWindow()
    {
        if (_controller == null) return;

        if (_settingsWindow is { IsVisible: true })
        {
            _settingsWindow.SyncControlsFromSettings();
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(
            Settings,
            beatSnapshotProvider: () => _controller.LatestBeatSnapshot,
            audioSourceProvider: () => _controller.ActiveAudioSourceName,
            onSettingsChanged: ApplyLiveSettings,
            onScheduleThirsty: () => _controller.ScheduleNextThirsty());

        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private void RequestGracefulExit()
    {
        _settingsWindow?.Close();

        if (_controller != null)
        {
            _controller.RequestShutdown(() => Dispatcher.UIThread.Post(() => _desktop?.Shutdown()));
        }
        else
        {
            _desktop?.Shutdown();
        }
    }

    private void ShowAlreadyRunningDialog()
    {
        var dialog = new Window
        {
            Title = "pukeygoddess-pet",
            Width = 380,
            Height = 150,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = new SolidColorBrush(Color.FromRgb(22, 18, 22)),
            CanResize = false
        };

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 14,
            Children =
            {
                new TextBlock
                {
                    Text = "pukeygoddess-pet 已经在运行了，可以在系统托盘图标里找到她哦~",
                    Foreground = new SolidColorBrush(Color.FromRgb(247, 168, 190)),
                    TextWrapping = TextWrapping.Wrap
                },
                new Button
                {
                    Content = "好的",
                    HorizontalAlignment = HorizontalAlignment.Right,
                    HorizontalContentAlignment = HorizontalAlignment.Center
                }
            }
        };

        if (dialog.Content is StackPanel sp && sp.Children[1] is Button ok)
            ok.Click += (_, _) => dialog.Close();

        dialog.Show();
    }

    public void ShutdownCleanly()
    {
        _settingsWindow?.Close();
        _petWindow?.Close();
        _trayManager?.Dispose();
        _controller?.Dispose();
        _beatEngine?.Dispose();
        _audioSessionFilter?.Dispose();

        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        _singleInstanceMutex?.Dispose();
        _singleInstanceMutex = null;
    }
}
