using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FxePet.Core;
using FxePet.Platform;

namespace FxePet.UI;

/// <summary>
/// Transparent, always-on-top, focus-less overlay window that hosts the pet.
/// Ported from the WPF implementation: WPF's CompositionTarget.Rendering was replaced by
/// Avalonia's per-frame animation callbacks, and SetWindowPos by <see cref="IWindowPlatform"/>.
/// </summary>
public sealed class PetWindow : Window
{
    private readonly PetController _controller;
    private readonly AppSettings _settings;
    private readonly Action<int, int> _showContextMenu;
    private readonly IWindowPlatform _platform = PlatformFactory.Current.Window;

    private readonly PetCanvas _canvas;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastTickSec;
    private bool _ticking;

    // Click vs Drag disambiguation (so tapping in Thirsty state drinks together cleanly)
    private bool _mouseDown;
    private bool _dragStarted;
    private int _mouseDownX;
    private int _mouseDownY;

    private int _lastWinX = int.MinValue;
    private int _lastWinY = int.MinValue;
    private int _lastWinSize = -1;
    private double _lastResizeSec = -10.0;

    private bool _appliedClickThrough;

    /// <summary>Optional mirror sink for LiveCaptureWindow; null in normal mode (zero overhead).</summary>
    public Action<PetRenderSnapshot>? OnSnapshotRendered { get; set; }

    public PetWindow(
        PetController controller,
        ClipLibrary clipLibrary,
        AppSettings settings,
        Action<int, int> showContextMenu)
    {
        _controller = controller;
        _settings = settings;
        _showContextMenu = showContextMenu;

        SystemDecorations = SystemDecorations.None;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        CanResize = false;
        ShowActivated = false;
        Width = 220;
        Height = 220;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Title = "pukeygoddess-pet";

        _canvas = new PetCanvas { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
        _canvas.SetClipLibrary(clipLibrary);
        Content = _canvas;

        // Debug aid: forces an opaque full-window fill so window placement/visibility can be
        // verified independently from sprite rendering.
        if (Environment.GetEnvironmentVariable("FXEPET_DEBUG_BG") == "1")
            Background = Brushes.Magenta;

        Opened += OnOpened;
        Closed += OnClosed;
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        DebugLog("opened: enter");
        try
        {
            _platform.ConfigureOverlayWindow(this);
            DebugLog("opened: overlay configured");
            ApplyWindowStyles();
            DebugLog("opened: styles applied");
        }
        catch (Exception ex)
        {
            DebugLog("opened: FAILED " + ex);
        }

        _lastTickSec = _clock.Elapsed.TotalSeconds;
        StartTicking();
        DebugLog($"opened: ticking started, hwnd=0x{_platform.GetNativeHandle(this):X} size={Width}x{Height}");

        // One-shot environment dump so a single macOS run produces everything needed for calibration.
        try
        {
            var plat = PlatformFactory.Current;
            DebugLog($"[env] platform={plat.Name} beatSync={plat.SupportsBeatSync} scaling={RenderScaling:F2} pos={Position}");
            var scanner = plat.CreateScanner();
            foreach (var m in scanner.AllMonitors)
                DebugLog($"[env] monitor {m.DeviceName} bounds={m.Bounds} work={m.WorkingArea} scale={m.Scale:F2}");
            var primary = scanner.GetPrimaryMonitor();
            DebugLog($"[env] primary={primary.DeviceName} work={primary.WorkingArea}");
        }
        catch (Exception ex)
        {
            DebugLog("[env] dump failed: " + ex.Message);
        }
    }

    private void StartTicking()
    {
        if (_ticking) return;
        _ticking = true;
        // Avalonia drives RequestAnimationFrame from the compositor, i.e. once per vsync.
        RequestAnimationFrame(OnAnimationFrame);
    }

    private void OnAnimationFrame(TimeSpan _)
    {
        if (!_ticking) return;
        try
        {
            OnFrameTick();
        }
        catch (Exception ex)
        {
            DebugLog("OnFrameTick failed: " + ex);
        }
        finally
        {
            if (_ticking) RequestAnimationFrame(OnAnimationFrame);
        }
    }

    private static int _debugTicks;

    private static void DebugLog(string message)
    {
        if (Environment.GetEnvironmentVariable("FXEPET_DEBUG") != "1") return;
        try
        {
            File.AppendAllText(
                Path.Combine(AppContext.BaseDirectory, "fxepet_debug.log"),
                $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch { }
    }

    public void ApplyWindowStyles()
    {
        _platform.ConfigureOverlayWindow(this);
        bool clickThrough = _settings.ClickThrough;
        _canvas.ForceClickThrough = clickThrough;
        if (_appliedClickThrough != clickThrough)
        {
            _platform.SetClickThrough(this, clickThrough);
            _appliedClickThrough = clickThrough;
            _cursorOpaque = !clickThrough;
            UpdatePointerTransparency();
        }
    }

    private void OnFrameTick()
    {
        double now = _clock.Elapsed.TotalSeconds;
        double dt = now - _lastTickSec;
        if (dt < 0.002) return; // Deduplicate rare double-fire on same frame
        _lastTickSec = now;

        var snapshot = _controller.Tick(dt);

        if (Environment.GetEnvironmentVariable("FXEPET_DEBUG") == "1" && (_debugTicks++ % 60) == 0)
        {
            DebugLog($"tick#{_debugTicks} visible={snapshot.Visible} state={snapshot.State} " +
                     $"anchor=({snapshot.AnchorX:F0},{snapshot.AnchorY:F0}) rw={snapshot.RenderWidth:F0} rh={snapshot.RenderHeight:F0} " +
                     $"winSize={_lastWinSize} clip={snapshot.ActiveClipId} frame={snapshot.FrameIndex} " +
                     $"work={snapshot.ActiveWorkArea} pos={Position} scaling={RenderScaling:F2} " +
                     $"canvas={_canvas.Bounds.Width:F0}x{_canvas.Bounds.Height:F0}");
        }

        if (!snapshot.Visible)
        {
            if (IsVisible) Hide();
            return;
        }

        if (!IsVisible)
        {
            Show();
            ApplyWindowStyles();
        }

        // Inviting hand cursor while she waits to drink together
        var desired = snapshot.State == PetState.Thirsty ? StandardCursorType.Hand : StandardCursorType.Arrow;
        Cursor = new Cursor(desired);

        // Keep the host window size CONSTANT during crawling/wriggling/dizzy so the compositor
        // never reallocates its transparent surface mid-animation (this is what removes flicker).
        double neededPx = snapshot.ActiveClipId != null
            ? Math.Max(snapshot.RenderWidth * 1.30, snapshot.RenderHeight * 2.55)
            : Math.Max(snapshot.RenderWidth, snapshot.RenderHeight) * 4.10;

        int targetWinSizePx = (int)Math.Ceiling(neededPx);
        if (targetWinSizePx % 2 != 0) targetWinSizePx++;

        int winSizePx = _lastWinSize;
        if (_lastWinSize < 0)
        {
            winSizePx = targetWinSizePx;
            _lastResizeSec = now;
        }
        else if (targetWinSizePx > _lastWinSize)
        {
            winSizePx = targetWinSizePx + 48; // headroom so dragging the height slider rarely reallocates
            if (winSizePx % 2 != 0) winSizePx++;
            _lastResizeSec = now;
        }
        else if (_lastWinSize - targetWinSizePx > 64 && (now - _lastResizeSec) > 0.22)
        {
            winSizePx = targetWinSizePx;
            _lastResizeSec = now;
        }

        int winX = (int)Math.Round(snapshot.AnchorX - winSizePx * 0.5);
        int winY = (int)Math.Round(snapshot.AnchorY - winSizePx * 0.5);

        if (winX != _lastWinX || winY != _lastWinY || winSizePx != _lastWinSize)
        {
            _lastWinX = winX;
            _lastWinY = winY;
            _lastWinSize = winSizePx;
            _platform.MoveResize(this, winX, winY, winSizePx, winSizePx);
        }

        _canvas.UpdateSnapshot(snapshot);
        UpdatePointerTransparency();
        OnSnapshotRendered?.Invoke(snapshot);
    }

    private bool _cursorOpaque = true;

    /// <summary>
    /// Avalonia cannot do per-pixel layered-window passthrough (WPF gets it for free from
    /// UpdateLayeredWindow), so we sample the alpha under the cursor every frame and toggle
    /// WS_EX_TRANSPARENT / NSWindow.setIgnoresMouseEvents: accordingly.
    /// </summary>
    private void UpdatePointerTransparency()
    {
        if (_settings.ClickThrough) return;      // user forced full passthrough
        if (_lastWinSize <= 0) return;

        var (mx, my) = _platform.GetCursorPosition();
        int lx = mx - _lastWinX;
        int ly = my - _lastWinY;

        bool inside = lx >= 0 && ly >= 0 && lx < _lastWinSize && ly < _lastWinSize;
        double scaling = RenderScaling > 0 ? RenderScaling : 1.0;

        bool opaque;
        if (_mouseDown)
        {
            opaque = true;                        // never drop the capture mid-drag
        }
        else
        {
            opaque = inside && _canvas.IsOpaqueAt(new Point(lx / scaling, ly / scaling));
        }

        if (opaque == _cursorOpaque) return;

        _cursorOpaque = opaque;
        _appliedClickThrough = !opaque;
        _platform.SetClickThrough(this, !opaque);
        DebugLog($"[through] opaque={opaque} cursor=({mx},{my}) local=({lx},{ly})");
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_settings.ClickThrough || _controller.State == PetState.Closing) return;

        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsRightButtonPressed)
        {
            var (rx, ry) = _platform.GetCursorPosition();
            _showContextMenu(rx, ry);
            e.Handled = true;
            return;
        }

        if (!props.IsLeftButtonPressed) return;

        var (x, y) = _platform.GetCursorPosition();
        DebugLog($"[input] left pressed at ({x},{y})");
        _mouseDown = true;
        _dragStarted = false;
        _mouseDownX = x;
        _mouseDownY = y;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_mouseDown) return;

        var (x, y) = _platform.GetCursorPosition();

        if (!_dragStarted)
        {
            int dx = x - _mouseDownX;
            int dy = y - _mouseDownY;
            if (dx * dx + dy * dy >= 36) // >= 6px movement begins dragging
            {
                _dragStarted = true;
                _controller.BeginDrag(x, y);
            }
        }

        if (_dragStarted)
            _controller.UpdateDrag(x, y, 0.016);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        CompleteMouseInteraction(allowClick: true);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        CompleteMouseInteraction(allowClick: false);
    }

    private void CompleteMouseInteraction(bool allowClick)
    {
        if (!_mouseDown) return;
        bool wasDragging = _dragStarted;
        _mouseDown = false;
        _dragStarted = false;

        if (wasDragging)
        {
            var (x, y) = _platform.GetCursorPosition();
            _controller.EndDrag(x, y);
        }
        else if (allowClick)
        {
            _controller.HandleSingleClick();
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _ticking = false;
        OnSnapshotRendered = null;
    }
}




