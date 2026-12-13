using FxePet.Core;
using FxePet.Native;
using FxePet.UI;
using System.Windows;

namespace FxePet;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private AppSettings? _settings;
    private AudioSessionFilter? _audioSessionFilter;
    private BeatSyncEngine? _beatSyncEngine;
    private ClipLibrary? _clipLibrary;
    private PetController? _controller;
    private PetWindow? _petWindow;
    private LiveCaptureWindow? _liveCaptureWindow;
    private TrayManager? _trayManager;
    private SettingsWindow? _settingsWindow;
    private bool _closingLiveProgrammatically;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(true, "Local\\pukeygoddess_pet_SingleInstance_Mutex", out bool createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show(
                "pukeygoddess-pet 已经在运行了，可以在右下角系统托盘图标里找到她哦~",
                "pukeygoddess-pet",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _settings = AppSettings.Load();
        var scanner = new DesktopWindowScanner();
        _audioSessionFilter = new AudioSessionFilter();
        _beatSyncEngine = new BeatSyncEngine();
        _clipLibrary = new ClipLibrary();
        _controller = new PetController(
            scanner,
            _audioSessionFilter,
            _beatSyncEngine,
            _clipLibrary,
            _settings);
        _controller.StateChanged += () => Dispatcher.BeginInvoke(ApplyLiveSettings);

        _trayManager = new TrayManager(
            _settings,
            _controller,
            onSettingsChanged: ApplyLiveSettings,
            onOpenSettings: OpenSettingsWindow,
            onExit: RequestGracefulExit);

        _petWindow = new PetWindow(
            _controller,
            _clipLibrary,
            _settings,
            showContextMenu: (x, y) => _trayManager.ShowContextMenuAt(x, y));

        _petWindow.Show();
        SyncLiveCaptureWindow();
    }

    private void SyncLiveCaptureWindow()
    {
        if (_settings == null || _clipLibrary == null || _petWindow == null) return;

        if (!_settings.LiveCaptureEnabled)
        {
            CloseLiveCaptureWindow();
            return;
        }

        if (_liveCaptureWindow != null && _liveCaptureWindow.IsLoaded)
            return;

        var win = new LiveCaptureWindow(_clipLibrary);
        win.Closed += (_, _) =>
        {
            if (_liveCaptureWindow == win)
            {
                _liveCaptureWindow = null;
                if (_petWindow != null) _petWindow.OnSnapshotRendered = null;
            }
            if (!_closingLiveProgrammatically && _settings != null && _settings.LiveCaptureEnabled)
            {
                _settings.LiveCaptureEnabled = false;
                _settings.Save();
                _settingsWindow?.SyncControlsFromSettings();
            }
        };

        _liveCaptureWindow = win;
        _petWindow.OnSnapshotRendered = win.PushSnapshot;
        win.Show();
    }

    private void CloseLiveCaptureWindow()
    {
        if (_petWindow != null)
            _petWindow.OnSnapshotRendered = null;

        if (_liveCaptureWindow != null)
        {
            var win = _liveCaptureWindow;
            _liveCaptureWindow = null;
            _closingLiveProgrammatically = true;
            try { win.Close(); } catch { }
            finally { _closingLiveProgrammatically = false; }
        }
    }

    private void RequestGracefulExit()
    {
        _settingsWindow?.Close();
        CloseLiveCaptureWindow();

        if (_controller != null)
        {
            _controller.RequestShutdown(() => Dispatcher.BeginInvoke(() => Shutdown()));
        }
        else
        {
            Shutdown();
        }
    }

    private void ApplyLiveSettings()
    {
        _controller?.RefreshWhitelistSnapshot();
        _petWindow?.ApplyWindowStyles();
        SyncLiveCaptureWindow();
        _trayManager?.SyncMenuStates();
        _settingsWindow?.SyncControlsFromSettings();
    }

    private void OpenSettingsWindow()
    {
        if (_settings == null || _controller == null || _audioSessionFilter == null) return;

        if (_settingsWindow != null && _settingsWindow.IsLoaded)
        {
            _settingsWindow.SyncControlsFromSettings();
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(
            _settings,
            () => _controller.LatestBeatSnapshot,
            () => _controller.ActiveAudioSourceName,
            () => _audioSessionFilter.GetCurrentAudioApps(),
            ApplyLiveSettings,
            () => _controller.ScheduleNextThirsty());
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _settingsWindow?.Close();
        CloseLiveCaptureWindow();
        _petWindow?.Close();
        _trayManager?.Dispose();
        _controller?.Dispose();
        _beatSyncEngine?.Dispose();
        _audioSessionFilter?.Dispose();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
