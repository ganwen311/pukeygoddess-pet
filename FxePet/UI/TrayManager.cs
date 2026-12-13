using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using FxePet.Core;

namespace FxePet.UI;

/// <summary>
/// Tray icon + quick menu. Replaces the WinForms NotifyIcon implementation with Avalonia's
/// cross-platform TrayIcon (menu bar extra on macOS, notification area on Windows).
/// </summary>
public sealed class TrayManager : IDisposable
{
    private readonly AppSettings _settings;
    private readonly PetController _controller;
    private readonly Action _onSettingsChanged;
    private readonly Action _onOpenSettings;
    private readonly Action _onExit;

    private readonly TrayIcon _tray;
    private readonly TrayIcons _icons;

    private NativeMenuItem? _pauseItem;
    private NativeMenuItem? _clickThroughItem;

    /// <summary>Window used to anchor the in-window context menu (set by App after creation).</summary>
    public Control? MenuAnchor { get; set; }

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

        var menu = new NativeMenu();
        foreach (var spec in BuildSpecs())
            menu.Items.Add(ToNativeItem(spec));

        _tray = new TrayIcon
        {
            Icon = LoadIcon(),
            ToolTipText = "pukeygoddess-pet",
            Menu = menu,
            IsVisible = true
        };
        _tray.Clicked += (_, _) => ToggleHidden();

        _icons = new TrayIcons { _tray };
        if (Application.Current is { } app)
            TrayIcon.SetIcons(app, _icons);

        SyncMenuStates();
    }

    private static WindowIcon LoadIcon()
    {
        try
        {
            var uri = new Uri(
                $"avares://{typeof(TrayManager).Assembly.GetName().Name}/Assets/app.ico",
                UriKind.Absolute);
            return new WindowIcon(AssetLoader.Open(uri));
        }
        catch
        {
            // Fall back to an empty icon rather than crashing the tray at startup.
            return new WindowIcon(new Avalonia.Media.Imaging.WriteableBitmap(new PixelSize(16, 16), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul));
        }
    }

    private sealed record MenuSpec(string Header, Action Invoke, bool IsCheckable = false, bool IsChecked = false);

    private List<MenuSpec> BuildSpecs() => new()
    {
        new MenuSpec("请她喝一杯", () => _controller.TriggerDrinkTogether()),
        new MenuSpec(_controller.IsManuallyHidden ? "显示她" : "暂时隐藏", () => ToggleHidden()),
        new MenuSpec("调头", () => _controller.ReverseDirection()),
        new MenuSpec("随机换个位置", () => _controller.RespawnRandom()),
        new MenuSpec("完全鼠标穿透", ToggleClickThrough, IsCheckable: true, IsChecked: _settings.ClickThrough),
        new MenuSpec("设置…", _onOpenSettings),
        new MenuSpec("退出", _onExit)
    };

    private NativeMenuItem ToNativeItem(MenuSpec spec)
    {
        var item = new NativeMenuItem(spec.Header);
        if (spec.IsCheckable)
            item.ToggleType = NativeMenuItemToggleType.CheckBox;

        item.Click += (_, _) => spec.Invoke();

        if (spec.Header == "完全鼠标穿透") _clickThroughItem = item;
        if (spec.Header.EndsWith("隐藏") || spec.Header == "显示她") _pauseItem = item;

        return item;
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

    public void SyncMenuStates()
    {
        if (_pauseItem != null)
            _pauseItem.Header = _controller.IsManuallyHidden ? "显示她" : "暂时隐藏";

        if (_clickThroughItem != null)
            _clickThroughItem.IsChecked = _settings.ClickThrough;
    }

    /// <summary>Right-click menu anchored at the cursor (native menus cannot be opened at a point).</summary>
    public void ShowContextMenuAt(int x, int y)
    {
        if (MenuAnchor is not { } anchor) return;

        var menu = new ContextMenu { Placement = PlacementMode.Pointer };

        foreach (var spec in BuildSpecs())
        {
            if (spec.Header == "退出")
                menu.Items.Add(new Separator());

            var item = new MenuItem
            {
                Header = spec.Header,
                ToggleType = spec.IsCheckable ? MenuItemToggleType.CheckBox : MenuItemToggleType.None,
                IsChecked = spec.IsChecked
            };
            var captured = spec;
            item.Click += (_, _) => captured.Invoke();
            menu.Items.Add(item);
        }

        menu.Open(anchor);
    }

    public void Dispose()
    {
        _tray.IsVisible = false;
        _icons.Clear();
        _tray.Dispose();
    }
}
