using FxePet.Core;
using FxePet.Native;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace FxePet.UI;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly Func<BeatSnapshot> _getBeatSnapshot;
    private readonly Func<string?> _getActiveAudioApp;
    private readonly Func<List<AudioSessionApp>> _getAudioApps;
    private readonly Action _onSettingsChanged;
    private readonly Action _onThirstyIntervalChanged;
    private readonly DispatcherTimer _bpmRefreshTimer;
    private readonly DispatcherTimer _debouncedSaveTimer;
    private bool _initializing = true;
    private bool _pendingSave;

    public SettingsWindow(
        AppSettings settings,
        Func<BeatSnapshot> getBeatSnapshot,
        Func<string?> getActiveAudioApp,
        Func<List<AudioSessionApp>> getAudioApps,
        Action onSettingsChanged,
        Action onThirstyIntervalChanged)
    {
        InitializeComponent();
        _settings = settings;
        _getBeatSnapshot = getBeatSnapshot;
        _getActiveAudioApp = getActiveAudioApp;
        _getAudioApps = getAudioApps;
        _onSettingsChanged = onSettingsChanged;
        _onThirstyIntervalChanged = onThirstyIntervalChanged;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Api.EnableDarkTitleBar(hwnd);
        };

        _debouncedSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _debouncedSaveTimer.Tick += (_, _) =>
        {
            _debouncedSaveTimer.Stop();
            FlushPendingSave();
        };

        SyncControlsFromSettings();
        if (_settings.AudioWhitelistEnabled)
        {
            RebuildWhitelistCheckboxes();
        }

        _bpmRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _bpmRefreshTimer.Tick += (_, _) => UpdateLiveBpmText();
        _bpmRefreshTimer.Start();
        Closed += (_, _) =>
        {
            _bpmRefreshTimer.Stop();
            _debouncedSaveTimer.Stop();
            FlushPendingSave();
        };
        UpdateLiveBpmText();
    }

    private void ScheduleDebouncedSave()
    {
        _pendingSave = true;
        _debouncedSaveTimer.Stop();
        _debouncedSaveTimer.Start();
    }

    private void FlushPendingSave()
    {
        if (!_pendingSave) return;
        _pendingSave = false;
        _settings.Save();
    }

    private void UpdateLiveBpmText()
    {
        if (!_settings.MusicDanceEnabled)
        {
            LiveBpmText.Text = "音乐律动已关闭";
            return;
        }

        var snap = _getBeatSnapshot();
        string? src = _getActiveAudioApp();
        string srcSuffix = !string.IsNullOrWhiteSpace(src) ? $" · {src}" : string.Empty;

        if (!snap.IsAudioActive)
        {
            LiveBpmText.Text = _settings.AudioWhitelistEnabled ? "等待白名单程序播放..." : "等待音乐播放...";
        }
        else if (snap.IsBeatLocked)
        {
            string bpmStr = Math.Abs(snap.RawBpm - snap.EffectiveBpm) > 1.0
                ? $"{snap.RawBpm:0}→{snap.EffectiveBpm:0} BPM"
                : $"{snap.RawBpm:0} BPM";
            LiveBpmText.Text = $"{bpmStr}{srcSuffix}";
        }
        else
        {
            LiveBpmText.Text = $"分析节拍中 ({snap.Confidence:P0}){srcSuffix}";
        }
    }

    private static string FormatCropLabel(double pct) => $"{(int)Math.Round(pct)}%";

    public void SyncControlsFromSettings()
    {
        _initializing = true;
        _settings.EnsureDrinkDateCurrent();

        HeightSlider.Value = _settings.PetHeightPx;
        HeightValueText.Text = $"{(int)_settings.PetHeightPx} px";

        CropSlider.Value = _settings.CrawlBottomCropPercent;
        CropValueText.Text = FormatCropLabel(_settings.CrawlBottomCropPercent);

        SpeedSlider.Value = _settings.CrawlSpeedPxPerSec;
        SpeedSlider.IsEnabled = !_settings.RandomCrawlSpeedEnabled;
        SpeedValueText.Text = _settings.RandomCrawlSpeedEnabled ? "随机" : $"{(int)_settings.CrawlSpeedPxPerSec} px/s";
        RandomSpeedCheck.IsChecked = _settings.RandomCrawlSpeedEnabled;

        CrawlNormalRadio.IsChecked = !_settings.WriggleCrawlEnabled;
        CrawlWriggleRadio.IsChecked = _settings.WriggleCrawlEnabled;

        WriggleAmpSlider.Value = _settings.WriggleAmplitudePercent;
        WriggleAmpValueText.Text = $"{(int)Math.Round(_settings.WriggleAmplitudePercent)}%";
        WriggleFreqSlider.Value = _settings.WriggleFrequencyHz;
        WriggleFreqValueText.Text = $"{_settings.WriggleFrequencyHz:0.0} 次/秒";
        WriggleAmpPanel.Visibility = _settings.WriggleCrawlEnabled ? Visibility.Visible : Visibility.Collapsed;

        BoundaryAllRadio.IsChecked = _settings.BoundaryMode == CrawlBoundaryMode.AllWindowsOuterEmpty;
        BoundaryFocusRadio.IsChecked = _settings.BoundaryMode == CrawlBoundaryMode.ForegroundWindowAndScreen;
        CornerTuckCheck.IsChecked = _settings.CornerTuckEnabled;

        double minM = Math.Clamp(Math.Round(_settings.ThirstyMinMinutes), 1, 15);
        ThirstySlider.Value = minM;
        ThirstyIntervalText.Text = $"{_settings.ThirstyMinMinutes:0.#} ~ {_settings.ThirstyMaxMinutes:0.#} 分钟";

        int currentStage = AppSettings.GetDrinkTier(Math.Max(1, _settings.TodayDrinkCount));
        DrinkCountText.Text = $"今日已共饮：{_settings.TodayDrinkCount} 杯（当前 {currentStage} 阶段）";

        MusicDanceCheck.IsChecked = _settings.MusicDanceEnabled;
        BpmSyncCheck.IsChecked = _settings.BpmSyncEnabled;

        AudioAllRadio.IsChecked = !_settings.AudioWhitelistEnabled;
        AudioWhitelistRadio.IsChecked = _settings.AudioWhitelistEnabled;
        AudioWhitelistPanel.Visibility = _settings.AudioWhitelistEnabled ? Visibility.Visible : Visibility.Collapsed;

        ThirstyEventCheck.IsChecked = _settings.ThirstyEventEnabled;
        AlwaysHappyDrinkCheck.IsChecked = _settings.AlwaysHappyDrink;
        ClickThroughCheck.IsChecked = _settings.ClickThrough;
        RandomTurnCheck.IsChecked = _settings.RandomTurnaround;
        ShakeDropCheck.IsChecked = _settings.ShakeDropEnabled;
        HideFullscreenCheck.IsChecked = _settings.HideOnFullscreen;
        LiveCaptureCheck.IsChecked = _settings.LiveCaptureEnabled;
        StartupCheck.IsChecked = _settings.StartWithWindows;
        _initializing = false;
    }

    private void RebuildWhitelistCheckboxes()
    {
        WhitelistItemsHost.Children.Clear();

        var liveApps = _getAudioApps();
        var liveMap = new Dictionary<string, AudioSessionApp>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in liveApps)
        {
            liveMap[AudioSessionFilter.NormalizeProcessName(app.ProcessName)] = app;
        }

        var orderedNames = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Currently outputting audio apps first (easiest to spot & toggle!)
        foreach (var app in liveApps)
        {
            string norm = AudioSessionFilter.NormalizeProcessName(app.ProcessName);
            if (seen.Add(norm)) orderedNames.Add(norm);
        }

        // 2. Saved whitelist entries
        foreach (var saved in _settings.AudioWhitelistApps)
        {
            string norm = AudioSessionFilter.NormalizeProcessName(saved);
            if (!string.IsNullOrWhiteSpace(norm) && seen.Add(norm))
                orderedNames.Add(norm);
        }

        foreach (var procName in orderedNames)
        {
            bool isChecked = AudioSessionFilter.IsWhitelisted(procName, _settings.AudioWhitelistApps);
            bool isAudibleNow = liveMap.TryGetValue(procName, out var live) && live.PeakLevel >= 0.005f;
            string label = isAudibleNow ? $"{procName}  ●" : procName;

            var cb = new System.Windows.Controls.CheckBox
            {
                Content = label,
                IsChecked = isChecked,
                Tag = procName,
                Margin = new Thickness(0, 2, 0, 2),
                FontSize = 12,
                Foreground = isAudibleNow
                    ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(247, 168, 190))
                    : new SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 220, 228))
            };
            cb.Click += OnWhitelistItemToggled;
            WhitelistItemsHost.Children.Add(cb);
        }
    }

    private void OnWhitelistItemToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.CheckBox cb || cb.Tag is not string procName)
            return;

        if (cb.IsChecked == true)
        {
            if (!AudioSessionFilter.IsWhitelisted(procName, _settings.AudioWhitelistApps))
                _settings.AudioWhitelistApps.Add(procName);
        }
        else
        {
            _settings.AudioWhitelistApps.RemoveAll(
                x => string.Equals(AudioSessionFilter.NormalizeProcessName(x), procName, StringComparison.OrdinalIgnoreCase));
        }

        _settings.Save();
        _onSettingsChanged();
    }

    private void OnAddWhitelistProcClick(object sender, RoutedEventArgs e)
    {
        string raw = CustomProcTextBox.Text;
        string norm = AudioSessionFilter.NormalizeProcessName(raw);
        if (string.IsNullOrWhiteSpace(norm)) return;

        if (!AudioSessionFilter.IsWhitelisted(norm, _settings.AudioWhitelistApps))
        {
            _settings.AudioWhitelistApps.Add(norm);
            _settings.Save();
            _onSettingsChanged();
        }

        CustomProcTextBox.Clear();
        RebuildWhitelistCheckboxes();
    }

    private void OnRefreshAudioAppsClick(object sender, RoutedEventArgs e)
    {
        RebuildWhitelistCheckboxes();
    }

    private void OnAudioFilterModeChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _settings.AudioWhitelistEnabled = AudioWhitelistRadio.IsChecked == true;
        AudioWhitelistPanel.Visibility = _settings.AudioWhitelistEnabled ? Visibility.Visible : Visibility.Collapsed;
        if (_settings.AudioWhitelistEnabled)
        {
            RebuildWhitelistCheckboxes();
        }
        _settings.Save();
        _onSettingsChanged();
        UpdateLiveBpmText();
    }

    private void OnHeightChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializing) return;
        _settings.PetHeightPx = Math.Round(HeightSlider.Value);
        HeightValueText.Text = $"{(int)_settings.PetHeightPx} px";
        ScheduleDebouncedSave();
    }

    private void OnCropChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializing) return;
        _settings.CrawlBottomCropPercent = Math.Round(CropSlider.Value);
        CropValueText.Text = FormatCropLabel(_settings.CrawlBottomCropPercent);
        ScheduleDebouncedSave();
    }

    private void OnSpeedChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializing) return;
        _settings.CrawlSpeedPxPerSec = Math.Round(SpeedSlider.Value);
        SpeedValueText.Text = $"{(int)_settings.CrawlSpeedPxPerSec} px/s";
        ScheduleDebouncedSave();
    }

    private void OnThirstyIntervalChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializing) return;
        double minM = Math.Round(ThirstySlider.Value);
        double maxM = Math.Round(minM * 1.8, 1);
        _settings.ThirstyMinMinutes = minM;
        _settings.ThirstyMaxMinutes = maxM;
        ThirstyIntervalText.Text = $"{minM:0.#} ~ {maxM:0.#} 分钟";
        _onThirstyIntervalChanged();
        ScheduleDebouncedSave();
    }

    private void OnResetDrinksClick(object sender, RoutedEventArgs e)
    {
        _settings.ResetDrinkCount();
        SyncControlsFromSettings();
        _onSettingsChanged();
    }

    private void OnWriggleAmpChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializing) return;
        _settings.WriggleAmplitudePercent = Math.Round(WriggleAmpSlider.Value);
        WriggleAmpValueText.Text = $"{(int)_settings.WriggleAmplitudePercent}%";
        ScheduleDebouncedSave();
    }

    private void OnWriggleFreqChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializing) return;
        _settings.WriggleFrequencyHz = Math.Round(WriggleFreqSlider.Value, 1);
        WriggleFreqValueText.Text = $"{_settings.WriggleFrequencyHz:0.0} 次/秒";
        ScheduleDebouncedSave();
    }

    private void OnCrawlModeChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _settings.WriggleCrawlEnabled = CrawlWriggleRadio.IsChecked == true;
        WriggleAmpPanel.Visibility = _settings.WriggleCrawlEnabled ? Visibility.Visible : Visibility.Collapsed;
        _settings.BoundaryMode = BoundaryFocusRadio.IsChecked == true
            ? CrawlBoundaryMode.ForegroundWindowAndScreen
            : CrawlBoundaryMode.AllWindowsOuterEmpty;
        _settings.Save();
        _onSettingsChanged();
    }

    private void OnOptionToggled(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;

        bool prevThirsty = _settings.ThirstyEventEnabled;

        _settings.RandomCrawlSpeedEnabled = RandomSpeedCheck.IsChecked == true;
        SpeedSlider.IsEnabled = !_settings.RandomCrawlSpeedEnabled;
        SpeedValueText.Text = _settings.RandomCrawlSpeedEnabled ? "随机" : $"{(int)_settings.CrawlSpeedPxPerSec} px/s";
        _settings.CornerTuckEnabled = CornerTuckCheck.IsChecked == true;
        _settings.MusicDanceEnabled = MusicDanceCheck.IsChecked == true;
        _settings.BpmSyncEnabled = BpmSyncCheck.IsChecked == true;
        _settings.ThirstyEventEnabled = ThirstyEventCheck.IsChecked == true;
        _settings.AlwaysHappyDrink = AlwaysHappyDrinkCheck.IsChecked == true;
        _settings.ClickThrough = ClickThroughCheck.IsChecked == true;
        _settings.RandomTurnaround = RandomTurnCheck.IsChecked == true;
        _settings.ShakeDropEnabled = ShakeDropCheck.IsChecked == true;
        _settings.HideOnFullscreen = HideFullscreenCheck.IsChecked == true;
        _settings.LiveCaptureEnabled = LiveCaptureCheck.IsChecked == true;

        if (!prevThirsty && _settings.ThirstyEventEnabled)
            _onThirstyIntervalChanged();

        bool wantStartup = StartupCheck.IsChecked == true;
        if (wantStartup != _settings.StartWithWindows)
        {
            _settings.ApplyStartupSetting(wantStartup);
        }

        _settings.Save();
        _onSettingsChanged();
    }

    private void OnResetClick(object sender, RoutedEventArgs e)
    {
        _settings.PetHeightPx = 72.0;
        _settings.CrawlBottomCropPercent = 0.0;
        _settings.CrawlSpeedPxPerSec = 135.0;
        _settings.RandomCrawlSpeedEnabled = false;
        _settings.WriggleCrawlEnabled = false;
        _settings.WriggleAmplitudePercent = 50.0;
        _settings.WriggleFrequencyHz = 2.0;
        _settings.CornerTuckEnabled = true;
        _settings.BoundaryMode = CrawlBoundaryMode.AllWindowsOuterEmpty;
        _settings.ThirstyMinMinutes = 3.0;
        _settings.ThirstyMaxMinutes = 6.0;
        _settings.MusicDanceEnabled = true;
        _settings.BpmSyncEnabled = true;
        _settings.AudioWhitelistEnabled = false;
        _settings.AudioWhitelistApps = AppSettings.CreateDefaultAudioWhitelist();
        _settings.ThirstyEventEnabled = true;
        _settings.AlwaysHappyDrink = false;
        _settings.ClickThrough = false;
        _settings.RandomTurnaround = true;
        _settings.ShakeDropEnabled = true;
        _settings.HideOnFullscreen = true;
        _settings.LiveCaptureEnabled = false;
        _settings.Save();

        SyncControlsFromSettings();
        if (_settings.AudioWhitelistEnabled)
        {
            RebuildWhitelistCheckboxes();
        }
        _onThirstyIntervalChanged();
        _onSettingsChanged();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
