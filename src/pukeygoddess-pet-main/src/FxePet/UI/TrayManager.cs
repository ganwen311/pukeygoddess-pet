using FxePet.Core;
using FxePet.Native;
using System.Drawing;
using System.Windows.Forms;

namespace FxePet.UI;

public sealed class TrayManager : IDisposable
{
    private readonly AppSettings _settings;
    private readonly PetController _controller;
    private readonly Action _onSettingsChanged;
    private readonly Action _onOpenSettings;
    private readonly Action _onExit;

    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;

    private readonly ToolStripMenuItem _drinkItem;
    private readonly ToolStripMenuItem _pauseItem;
    private readonly ToolStripMenuItem _hideItem;
    private readonly ToolStripMenuItem _clickThroughItem;

    public TrayManager(
        AppSettings settings,
        PetController controller,
        Action onSettingsChanged,
        Action onOpenSettings,
        Action onExit)
    {
        _settings = settings;
        _controller = controller;
        _onSettingsChanged = onSettingsChanged;
        _onOpenSettings = onOpenSettings;
        _onExit = onExit;

        _menu = new ContextMenuStrip
        {
            Renderer = new DarkPinkMenuRenderer(),
            Font = new Font("Microsoft YaHei UI", 9.5f, System.Drawing.FontStyle.Regular),
            ShowImageMargin = true,
            Padding = new Padding(2, 5, 2, 5),
            BackColor = Color.FromArgb(29, 29, 37),
            ForeColor = Color.FromArgb(236, 236, 242)
        };

        // Keep right-click / tray menu focused on frequent daily actions;
        // less frequent preferences live cleanly inside the Settings window.
        _drinkItem = new ToolStripMenuItem("请她喝一杯", null, (_, _) => _controller.TriggerDrinkTogether());
        var thirstyNowItem = new ToolStripMenuItem("让她现在想喝酒", null, (_, _) => _controller.TriggerThirstyNow());

        _pauseItem = new ToolStripMenuItem("暂停爬行", null, (_, _) => TogglePause());
        _hideItem = new ToolStripMenuItem("隐藏桌宠", null, (_, _) => ToggleHidden());
        var reverseItem = new ToolStripMenuItem("手动调头", null, (_, _) => _controller.ReverseDirection());
        var respawnItem = new ToolStripMenuItem("随机换个位置", null, (_, _) => _controller.RespawnRandom());
        _clickThroughItem = new ToolStripMenuItem("完全鼠标穿透（防误触）", null, (_, _) => ToggleClickThrough());

        var settingsItem = new ToolStripMenuItem("设置...", null, (_, _) => _onOpenSettings());
        var exitItem = new ToolStripMenuItem("退出", null, (_, _) => _onExit());

        _menu.Items.Add(_drinkItem);
        _menu.Items.Add(thirstyNowItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_pauseItem);
        _menu.Items.Add(_hideItem);
        _menu.Items.Add(reverseItem);
        _menu.Items.Add(respawnItem);
        _menu.Items.Add(_clickThroughItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(settingsItem);
        _menu.Items.Add(exitItem);

        foreach (ToolStripItem item in _menu.Items)
        {
            if (item is ToolStripMenuItem mi)
            {
                mi.Padding = new Padding(4, 4, 10, 4);
            }
        }

        _menu.Opening += (_, _) => SyncMenuStates();
        _menu.Opened += (_, _) =>
        {
            if (_menu.IsHandleCreated)
            {
                Win32Api.EnableRoundedCorners(_menu.Handle);
                Win32Api.SetForegroundWindow(_menu.Handle);
            }
        };

        _notifyIcon = new NotifyIcon
        {
            Text = "pukeygoddess-pet",
            Icon = LoadTrayIcon(),
            ContextMenuStrip = _menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => ToggleHidden();

        SyncMenuStates();
    }

    public void ShowContextMenuAt(int screenX, int screenY)
    {
        SyncMenuStates();
        // Activate the popup menu handle so clicking anywhere outside (or pressing Esc) dismisses it cleanly
        if (_menu.IsHandleCreated)
        {
            Win32Api.SetForegroundWindow(_menu.Handle);
        }
        _menu.Show(new System.Drawing.Point(screenX, screenY));
        if (_menu.IsHandleCreated)
        {
            Win32Api.SetForegroundWindow(_menu.Handle);
        }
    }

    public void SyncMenuStates()
    {
        _settings.EnsureDrinkDateCurrent();
        int currentStage = AppSettings.GetDrinkTier(Math.Max(1, _settings.TodayDrinkCount));
        _drinkItem.Text = $"请她喝一杯（今日已饮 {_settings.TodayDrinkCount} 杯 · 当前 {currentStage} 阶段）";

        _pauseItem.Text = _settings.Paused ? "继续爬行" : "暂停爬行";
        _hideItem.Text = _controller.IsManuallyHidden ? "显示桌宠" : "隐藏桌宠";
        _clickThroughItem.Checked = _settings.ClickThrough;
    }

    private void TogglePause()
    {
        _settings.Paused = !_settings.Paused;
        _settings.Save();
        SyncMenuStates();
        _onSettingsChanged();
    }

    private void ToggleHidden()
    {
        _controller.SetManualHidden(!_controller.IsManuallyHidden);
        SyncMenuStates();
    }

    private void ToggleClickThrough()
    {
        _settings.ClickThrough = !_settings.ClickThrough;
        _settings.Save();
        SyncMenuStates();
        _onSettingsChanged();
    }

    private static Icon LoadTrayIcon()
    {
        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute));
            if (streamInfo != null)
            {
                return new Icon(streamInfo.Stream);
            }
        }
        catch
        {
            // Fall back to system icon
        }
        return SystemIcons.Application;
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
    }
}
