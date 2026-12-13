using Microsoft.Win32;
using System.IO;
using System.Text.Json;

namespace FxePet.Core;

public enum CrawlBoundaryMode
{
    AllWindowsOuterEmpty = 0,
    ForegroundWindowAndScreen = 1
}

public sealed class AppSettings
{
    public double PetHeightPx { get; set; } = 72.0;
    public double CrawlBottomCropPercent { get; set; } = 0.0;
    public double CrawlSpeedPxPerSec { get; set; } = 135.0;
    public bool RandomCrawlSpeedEnabled { get; set; } = false;
    public bool WriggleCrawlEnabled { get; set; } = false;
    public double WriggleAmplitudePercent { get; set; } = 50.0;
    public double WriggleFrequencyHz { get; set; } = 2.0;
    public bool CornerTuckEnabled { get; set; } = true;
    public CrawlBoundaryMode BoundaryMode { get; set; } = CrawlBoundaryMode.AllWindowsOuterEmpty;
    public bool ClickThrough { get; set; } = false;
    public bool HideOnFullscreen { get; set; } = true;
    public bool LiveCaptureEnabled { get; set; } = false;
    public bool RandomTurnaround { get; set; } = true;
    public bool ShakeDropEnabled { get; set; } = true;
    public bool Paused { get; set; } = false;
    public bool StartWithWindows { get; set; } = false;

    // New event settings
    public bool MusicDanceEnabled { get; set; } = true;
    public bool BpmSyncEnabled { get; set; } = true;
    public bool AudioWhitelistEnabled { get; set; } = false;
    public List<string> AudioWhitelistApps { get; set; } = CreateDefaultAudioWhitelist();
    public bool ThirstyEventEnabled { get; set; } = true;
    public bool AlwaysHappyDrink { get; set; } = false;
    public double ThirstyMinMinutes { get; set; } = 3.0;
    public double ThirstyMaxMinutes { get; set; } = 6.0;

    // Daily drink counter for 1/2/3 tier selection
    public int TodayDrinkCount { get; set; } = 0;
    public string LastDrinkDate { get; set; } = string.Empty;

    private static readonly string SettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "pukeygoddess-pet");

    private static readonly string SettingsPath = Path.Combine(SettingsDir, "settings.json");

    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "pukeygoddess-pet";

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded != null)
                {
                    loaded.ClampValues();
                    loaded.EnsureDrinkDateCurrent();
                    loaded.StartWithWindows = IsStartupEnabledInRegistry();
                    return loaded;
                }
            }
        }
        catch
        {
            // Ignore corrupted config and fall back to defaults
        }

        var def = new AppSettings();
        def.EnsureDrinkDateCurrent();
        def.StartWithWindows = IsStartupEnabledInRegistry();
        return def;
    }

    public void EnsureDrinkDateCurrent()
    {
        string today = DateTime.Now.ToString("yyyy-MM-dd");
        if (!string.Equals(LastDrinkDate, today, StringComparison.Ordinal))
        {
            LastDrinkDate = today;
            TodayDrinkCount = 0;
        }
    }

    public int IncrementDrinkCount()
    {
        EnsureDrinkDateCurrent();
        TodayDrinkCount++;
        Save();
        return TodayDrinkCount;
    }

    public void ResetDrinkCount()
    {
        LastDrinkDate = DateTime.Now.ToString("yyyy-MM-dd");
        TodayDrinkCount = 0;
        Save();
    }

    /// <summary>
    /// 1~3 cups -> tier 1; 4~6 cups -> tier 2; 7+ cups -> tier 3.
    /// </summary>
    public static int GetDrinkTier(int cupNumber)
    {
        if (cupNumber <= 3) return 1;
        if (cupNumber <= 6) return 2;
        return 3;
    }

    public void ClampValues()
    {
        PetHeightPx = Math.Clamp(PetHeightPx, 28.0, 260.0);
        CrawlBottomCropPercent = Math.Clamp(CrawlBottomCropPercent, 0.0, 60.0);
        CrawlSpeedPxPerSec = Math.Clamp(CrawlSpeedPxPerSec, 20.0, 600.0);
        WriggleAmplitudePercent = Math.Clamp(WriggleAmplitudePercent, 10.0, 100.0);
        WriggleFrequencyHz = Math.Clamp(WriggleFrequencyHz, 0.5, 5.0);
        ThirstyMinMinutes = Math.Clamp(ThirstyMinMinutes, 0.5, 30.0);
        ThirstyMaxMinutes = Math.Clamp(ThirstyMaxMinutes, ThirstyMinMinutes, 60.0);
        if (TodayDrinkCount < 0) TodayDrinkCount = 0;
        AudioWhitelistApps ??= CreateDefaultAudioWhitelist();
    }

    public static List<string> CreateDefaultAudioWhitelist() => new()
    {
        "cloudmusic",
        "QQMusic",
        "Spotify",
        "KuGou",
        "KWMusic",
        "AppleMusic",
        "foobar2000",
        "MusicBee"
    };

    public void Save()
    {
        try
        {
            ClampValues();
            Directory.CreateDirectory(SettingsDir);
            var options = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, options));
        }
        catch
        {
            // Best-effort persistence
        }
    }

    public static bool IsStartupEnabledInRegistry()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(RunValueName) is string val && !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public void ApplyStartupSetting(bool enable)
    {
        StartWithWindows = enable;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key == null) return;

            if (enable)
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(RunValueName, $"\"{exePath}\"");
                }
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Ignore registry permission errors
        }
    }
}
