using FxePet.Core;
using FxePet.Native;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace FxePet.UI;

public partial class PetWindow : Window
{
    private readonly PetController _controller;
    private readonly AppSettings _settings;
    private readonly Action<int, int> _showContextMenu;

    /// <summary>Optional mirror sink for LiveCaptureWindow; null in normal mode (zero overhead).</summary>
    public Action<PetRenderSnapshot>? OnSnapshotRendered { get; set; }

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastTickSec;
    private bool _renderingHooked;
    private IntPtr _hwnd;

    // Click vs Drag disambiguation (so tapping in Thirsty state drinks together cleanly)
    private bool _mouseDown;
    private bool _dragStarted;
    private int _mouseDownX;
    private int _mouseDownY;

    private int _lastWinX = int.MinValue;
    private int _lastWinY = int.MinValue;
    private int _lastWinSize = -1;
    private double _lastResizeSec = -10.0;

    public PetWindow(
        PetController controller,
        ClipLibrary clipLibrary,
        AppSettings settings,
        Action<int, int> showContextMenu)
    {
        InitializeComponent();
        _controller = controller;
        _settings = settings;
        _showContextMenu = showContextMenu;

        CanvasHost.SetClipLibrary(clipLibrary);

        SourceInitialized += OnSourceInitialized;
        MouseLeftButtonDown += OnMouseLeftButtonDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseLeftButtonUp;
        LostMouseCapture += OnLostMouseCapture;
        MouseRightButtonUp += OnMouseRightButtonUp;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        ApplyWindowStyles();

        _lastTickSec = _clock.Elapsed.TotalSeconds;
        if (!_renderingHooked)
        {
            // Lock directly to native DWM VSync (60/120/144/240Hz) instead of coarse 15.6ms DispatcherTimer!
            CompositionTarget.Rendering += OnFrameTick;
            _renderingHooked = true;
        }
    }

    public void ApplyWindowStyles()
    {
        if (_hwnd == IntPtr.Zero) return;

        long exStyle = Win32Api.GetWindowLongPtr(_hwnd, Win32Api.GWL_EXSTYLE).ToInt64();
        exStyle |= Win32Api.WS_EX_TOOLWINDOW | Win32Api.WS_EX_NOACTIVATE;

        if (_settings.ClickThrough)
            exStyle |= Win32Api.WS_EX_TRANSPARENT;
        else
            exStyle &= ~Win32Api.WS_EX_TRANSPARENT;

        Win32Api.SetWindowLongPtr(_hwnd, Win32Api.GWL_EXSTYLE, new IntPtr(exStyle));
        Win32Api.SetWindowPos(
            _hwnd,
            Win32Api.HWND_TOPMOST,
            0, 0, 0, 0,
            Win32Api.SWP_NOMOVE | Win32Api.SWP_NOSIZE | Win32Api.SWP_NOACTIVATE | Win32Api.SWP_FRAMECHANGED);
    }

    private void OnFrameTick(object? sender, EventArgs e)
    {
        double now = _clock.Elapsed.TotalSeconds;
        double dt = now - _lastTickSec;
        if (dt < 0.002) return; // Deduplicate rare double-fire on same frame
        _lastTickSec = now;

        var snapshot = _controller.Tick(dt);

        if (!snapshot.Visible)
        {
            if (Visibility == Visibility.Visible)
                Visibility = Visibility.Hidden;
            return;
        }

        if (Visibility != Visibility.Visible)
        {
            Visibility = Visibility.Visible;
            ApplyWindowStyles();
        }

        // Show inviting hand cursor when waiting to drink together!
        var desiredCursor = snapshot.State == PetState.Thirsty ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow;
        if (Cursor != desiredCursor)
            Cursor = desiredCursor;

        // Keep host window size CONSTANT during crawling/wriggling/dizzy (independent of per-frame SquashX/Y)
        // so WPF AllowsTransparency never reallocates its layered surface mid-animation (eliminating flicker!).
        double neededPx = snapshot.ActiveClipId != null
            ? Math.Max(snapshot.RenderWidth * 1.30, snapshot.RenderHeight * 2.55)
            : Math.Max(snapshot.RenderWidth, snapshot.RenderHeight) * 4.10;

        int targetWinSizePx = (int)Math.Ceiling(neededPx);
        if (targetWinSizePx % 2 != 0) targetWinSizePx++;

        // Avoid reallocating the WPF layered surface on every pixel while dragging HeightSlider:
        // grow immediately with headroom; shrink only after 220ms settle!
        int winSizePx = _lastWinSize;
        if (_lastWinSize < 0)
        {
            winSizePx = targetWinSizePx;
            _lastResizeSec = now;
        }
        else if (targetWinSizePx > _lastWinSize)
        {
            // Add +48px headroom so rapid upward height drag rarely reallocates
            winSizePx = targetWinSizePx + 48;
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

        if (_hwnd != IntPtr.Zero &&
            (winX != _lastWinX || winY != _lastWinY || winSizePx != _lastWinSize))
        {
            bool sizeChanged = winSizePx != _lastWinSize;
            _lastWinX = winX;
            _lastWinY = winY;
            _lastWinSize = winSizePx;

            uint flags = Win32Api.SWP_NOACTIVATE;
            if (!sizeChanged)
                flags |= Win32Api.SWP_NOSIZE;

            Win32Api.SetWindowPos(
                _hwnd,
                Win32Api.HWND_TOPMOST,
                winX,
                winY,
                winSizePx,
                winSizePx,
                flags);
        }

        CanvasHost.UpdateSnapshot(snapshot);
        OnSnapshotRendered?.Invoke(snapshot);
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_settings.ClickThrough || _controller.State == PetState.Closing) return;

        if (Win32Api.GetCursorPos(out var pt))
        {
            _mouseDown = true;
            _dragStarted = false;
            _mouseDownX = pt.X;
            _mouseDownY = pt.Y;
            CaptureMouse();
            e.Handled = true;
        }
    }

    private void OnMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_mouseDown) return;

        if (Win32Api.GetCursorPos(out var pt))
        {
            if (!_dragStarted)
            {
                int dx = pt.X - _mouseDownX;
                int dy = pt.Y - _mouseDownY;
                if (dx * dx + dy * dy >= 36) // >= 6px movement begins dragging
                {
                    _dragStarted = true;
                    _controller.BeginDrag(pt.X, pt.Y);
                }
            }

            if (_dragStarted)
            {
                _controller.UpdateDrag(pt.X, pt.Y, 0.016);
            }
        }
    }

    private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        CompleteMouseInteraction(allowClick: true);
        e.Handled = true;
    }

    private void OnLostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        CompleteMouseInteraction(allowClick: false);
    }

    private void CompleteMouseInteraction(bool allowClick)
    {
        if (!_mouseDown) return;
        bool wasDragging = _dragStarted;
        _mouseDown = false;
        _dragStarted = false;

        if (IsMouseCaptured)
            ReleaseMouseCapture();

        if (wasDragging)
        {
            if (Win32Api.GetCursorPos(out var pt))
            {
                _controller.EndDrag(pt.X, pt.Y);
            }
        }
        else if (allowClick)
        {
            _controller.HandleSingleClick();
        }
    }

    private void OnMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_settings.ClickThrough) return;

        if (Win32Api.GetCursorPos(out var pt))
        {
            _showContextMenu(pt.X, pt.Y);
            e.Handled = true;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_renderingHooked)
        {
            CompositionTarget.Rendering -= OnFrameTick;
            _renderingHooked = false;
        }
        base.OnClosed(e);
    }
}
