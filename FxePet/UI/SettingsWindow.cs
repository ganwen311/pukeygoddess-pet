using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FxePet.Core;
using FxePet.Native;

namespace FxePet.UI;

/// <summary>
/// Black + sakura-pink settings panel. The original was a 461-line WPF XAML page with a bespoke
/// Win11 dark title bar; this port builds the same control set in code so it renders identically
/// on Windows and macOS without maintaining two XAML dialects.
/// </summary>
public sealed class SettingsWindow : Window
{
    private static readonly IBrush Pink = new SolidColorBrush(Color.FromRgb(247, 168, 190));
    private static readonly IBrush Muted = new SolidColorBrush(Color.FromRgb(196, 190, 198));
    private static readonly IBrush Bg = new SolidColorBrush(Color.FromRgb(22, 18, 22));
    private static readonly IBrush Card = new SolidColorBrush(Color.FromRgb(34, 28, 34));

    private readonly AppSettings _settings;
    private readonly Func<BeatSnapshot> _beatSnapshotProvider;
    private readonly Func<string?> _audioSourceProvider;
    private readonly Action _onSettingsChanged;
    private readonly Action _onScheduleThirsty;

    private readonly List<Action> _refreshActions = new();
    private readonly DispatcherTimer _statusTimer;
    private TextBlock? _statusText;
    private bool _loading;

    public SettingsWindow(
        AppSettings settings,
        Func<BeatSnapshot> beatSnapshotProvider,
        Func<string?> audioSourceProvider,
        Action onSettingsChanged,
        Action onScheduleThirsty)
    {
        _settings = settings;
        _beatSnapshotProvider = beatSnapshotProvider;
        _audioSourceProvider = audioSourceProvider;
        _onSettingsChanged = onSettingsChanged;
        _onScheduleThirsty = onScheduleThirsty;

        Title = "pukeygoddess-pet 设置";
        Width = 460;
        Height = 720;
        Background = Bg;
        CanResize = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        BuildUi();

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _statusTimer.Tick += (_, _) => UpdateStatus();
        _statusTimer.Start();
        Closed += (_, _) => _statusTimer.Stop();
    }

    private void BuildUi()
    {
        var panel = new StackPanel { Spacing = 14, Margin = new Thickness(18) };

        panel.Children.Add(Section("外观与爬行"));
        panel.Children.Add(SliderCard("角色高度", 28, 260, () => _settings.PetHeightPx,
            v => _settings.PetHeightPx = v, "px"));
        panel.Children.Add(SliderCard("底部裁切（露头程度）", 0, 60, () => _settings.CrawlBottomCropPercent,
            v => _settings.CrawlBottomCropPercent = v, "%"));
        panel.Children.Add(SliderCard("爬行速度", 20, 600, () => _settings.CrawlSpeedPxPerSec,
            v => _settings.CrawlSpeedPxPerSec = v, "px/s"));
        panel.Children.Add(CheckCard("随机爬行速度", () => _settings.RandomCrawlSpeedEnabled,
            v => _settings.RandomCrawlSpeedEnabled = v));
        panel.Children.Add(CheckCard("「！？区区？！」蠕动模式", () => _settings.WriggleCrawlEnabled,
            v => _settings.WriggleCrawlEnabled = v));
        panel.Children.Add(SliderCard("蠕动幅度", 10, 100, () => _settings.WriggleAmplitudePercent,
            v => _settings.WriggleAmplitudePercent = v, "%"));
        panel.Children.Add(SliderCard("蠕动频率", 0.5, 5.0, () => _settings.WriggleFrequencyHz,
            v => _settings.WriggleFrequencyHz = v, "次/秒", decimals: 1));
        panel.Children.Add(CheckCard("转角优化（贴合窗口圆角）", () => _settings.CornerTuckEnabled,
            v => _settings.CornerTuckEnabled = v));
        panel.Children.Add(ComboCard("爬行范围", new[] { "多窗口最外圈", "焦点窗口与屏幕边" },
            () => (int)_settings.BoundaryMode,
            i => _settings.BoundaryMode = (CrawlBoundaryMode)i));

        panel.Children.Add(Section("互动与音乐事件"));
        panel.Children.Add(CheckCard("音乐律动", () => _settings.MusicDanceEnabled,
            v => _settings.MusicDanceEnabled = v));
        panel.Children.Add(CheckCard("BPM 踩点（实验性）", () => _settings.BpmSyncEnabled,
            v => _settings.BpmSyncEnabled = v));
        panel.Children.Add(CheckCard("只响应白名单音乐程序", () => _settings.AudioWhitelistEnabled,
            v => _settings.AudioWhitelistEnabled = v));
        panel.Children.Add(CheckCard("定时想喝酒", () => _settings.ThirstyEventEnabled,
            v => _settings.ThirstyEventEnabled = v));
        panel.Children.Add(CheckCard("喝酒时总是开心", () => _settings.AlwaysHappyDrink,
            v => _settings.AlwaysHappyDrink = v));
        panel.Children.Add(SliderCard("想喝酒最短间隔", 1, 60, () => _settings.ThirstyMinMinutes,
            v => _settings.ThirstyMinMinutes = v, "分钟"));
        panel.Children.Add(SliderCard("想喝酒最长间隔", 1, 120, () => _settings.ThirstyMaxMinutes,
            v => _settings.ThirstyMaxMinutes = v, "分钟"));

        panel.Children.Add(Section("系统与防打扰"));
        panel.Children.Add(CheckCard("完全鼠标穿透", () => _settings.ClickThrough,
            v => _settings.ClickThrough = v));
        panel.Children.Add(CheckCard("全屏游戏/视频时自动隐藏", () => _settings.HideOnFullscreen,
            v => _settings.HideOnFullscreen = v));
        panel.Children.Add(CheckCard("随机调头", () => _settings.RandomTurnaround,
            v => _settings.RandomTurnaround = v));
        panel.Children.Add(CheckCard("猛晃窗口把她晃下来", () => _settings.ShakeDropEnabled,
            v => _settings.ShakeDropEnabled = v));
        panel.Children.Add(CheckCard("开机自启", () => _settings.StartWithWindows,
            v => _settings.ApplyStartupSetting(v)));

        _statusText = new TextBlock
        {
            Foreground = Muted,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(4, 6, 4, 0)
        };
        panel.Children.Add(_statusText);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0)
        };

        var drink = new Button { Content = "请她喝一杯" };
        drink.Click += (_, _) => _onScheduleThirsty();

        var close = new Button { Content = "关闭" };
        close.Click += (_, _) => Close();

        buttons.Children.Add(drink);
        buttons.Children.Add(close);
        panel.Children.Add(buttons);

        Content = new ScrollViewer
        {
            Content = panel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Bg
        };
    }

    private static TextBlock Section(string text) => new()
    {
        Text = text,
        Foreground = Pink,
        FontSize = 15,
        FontWeight = FontWeight.SemiBold,
        Margin = new Thickness(2, 10, 0, 0)
    };

    private Border Wrap(Control child) => new()
    {
        Background = Card,
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(14, 10),
        Child = child
    };

    private Control CheckCard(string label, Func<bool> get, Action<bool> set)
    {
        var cb = new CheckBox { Content = label, IsChecked = get(), Foreground = Brushes.White };
        cb.IsCheckedChanged += (_, _) =>
        {
            if (_loading) return;
            set(cb.IsChecked == true);
            Persist();
        };
        _refreshActions.Add(() => cb.IsChecked = get());
        return Wrap(cb);
    }

    private Control SliderCard(string label, double min, double max, Func<double> get, Action<double> set,
        string unit, int decimals = 0)
    {
        var header = new TextBlock { Foreground = Brushes.White, Text = label };
        var value = new TextBlock { Foreground = Pink, Text = Format(get(), decimals) + " " + unit };
        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            Value = get(),
            SmallChange = (max - min) / 100.0,
            LargeChange = (max - min) / 10.0
        };

        slider.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty || _loading) return;
            set(slider.Value);
            value.Text = Format(slider.Value, decimals) + " " + unit;
            Persist();
        };

        _refreshActions.Add(() =>
        {
            slider.Value = get();
            value.Text = Format(get(), decimals) + " " + unit;
        });

        var headerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(header, 0);
        Grid.SetColumn(value, 1);
        headerRow.Children.Add(header);
        headerRow.Children.Add(value);

        return Wrap(new StackPanel { Spacing = 6, Children = { headerRow, slider } });
    }

    private Control ComboCard(string label, IReadOnlyList<string> options, Func<int> get, Action<int> set)
    {
        var combo = new ComboBox { ItemsSource = options, SelectedIndex = Math.Clamp(get(), 0, options.Count - 1) };
        combo.SelectionChanged += (_, _) =>
        {
            if (_loading || combo.SelectedIndex < 0) return;
            set(combo.SelectedIndex);
            Persist();
        };
        _refreshActions.Add(() => combo.SelectedIndex = Math.Clamp(get(), 0, options.Count - 1));

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,220") };
        var text = new TextBlock { Text = label, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 0);
        Grid.SetColumn(combo, 1);
        row.Children.Add(text);
        row.Children.Add(combo);
        return Wrap(row);
    }

    private static string Format(double v, int decimals) => decimals > 0
        ? v.ToString("F" + decimals)
        : Math.Round(v).ToString("F0");

    private void Persist()
    {
        if (_loading) return;
        _settings.Save();
        _onSettingsChanged();
    }

    public void SyncControlsFromSettings()
    {
        _loading = true;
        try
        {
            foreach (var refresh in _refreshActions)
                refresh();
        }
        finally
        {
            _loading = false;
        }
    }

    private void UpdateStatus()
    {
        if (_statusText == null) return;

        var beat = _beatSnapshotProvider();
        string audio = _audioSourceProvider() ?? "无";
        string bpm = beat.IsBeatLocked
            ? $"{beat.EffectiveBpm:F1} BPM（置信度 {beat.Confidence:P0}）"
            : "未锁定";

        _statusText.Text =
            $"今日已喝 {_settings.TodayDrinkCount} 杯   ·   音频来源：{audio}\nBPM：{bpm}";
    }
}
