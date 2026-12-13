using FxePet.Core;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;

namespace FxePet.UI;

/// <summary>
/// Transparent mirror canvas mapping the active monitor's WorkArea 1:1 (aspect-preserving)
/// into the standalone capture window for crisp alpha-channel WGC capture.
/// </summary>
internal sealed class LiveCaptureCanvas : FrameworkElement
{
    private static readonly Pen HoverBorderPen = CreateFrozenPen(Color.FromArgb(145, 247, 168, 190), 2.0);

    private readonly ClipLibrary _clipLibrary;
    private PetRenderSnapshot? _snapshot;
    private bool _showHoverFrame;

    public LiveCaptureCanvas(ClipLibrary clipLibrary)
    {
        _clipLibrary = clipLibrary;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
    }

    public void SetHoverFrame(bool show)
    {
        if (_showHoverFrame == show) return;
        _showHoverFrame = show;
        InvalidateVisual();
    }

    public void UpdateSnapshot(PetRenderSnapshot snapshot)
    {
        _snapshot = snapshot;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        double cw = ActualWidth;
        double ch = ActualHeight;
        if (cw <= 1 || ch <= 1) return;

        if (_showHoverFrame)
        {
            dc.DrawRectangle(null, HoverBorderPen, new Rect(1, 1, cw - 2, ch - 2));
        }

        if (_snapshot == null || !_snapshot.Visible)
            return;

        var wa = _snapshot.ActiveWorkArea;
        if (wa.Width <= 0 || wa.Height <= 0)
            return;

        double scale = Math.Min(cw / wa.Width, ch / wa.Height);
        double offsetX = (cw - wa.Width * scale) * 0.5;
        double offsetY = (ch - wa.Height * scale) * 0.5;

        double anchorLocalX = offsetX + (_snapshot.AnchorX - wa.Left) * scale;
        double anchorLocalY = offsetY + (_snapshot.AnchorY - wa.Top) * scale;

        dc.PushClip(new RectangleGeometry(new Rect(offsetX, offsetY, wa.Width * scale, wa.Height * scale)));
        PetSpriteRenderer.DrawPet(
            dc,
            _snapshot,
            _clipLibrary,
            anchorLocalX,
            anchorLocalY,
            scaleX: scale,
            scaleY: scale,
            canvasWidth: cw,
            canvasHeight: ch);
        dc.Pop();
    }

    private static Pen CreateFrozenPen(Color c, double thickness)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        var p = new Pen(b, thickness);
        p.Freeze();
        return p;
    }
}

/// <summary>
/// Standalone transparent mirror window ("pukeygoddess-pet Live") compatible with OBS / streaming WGC Window Capture.
/// Only instantiated when LiveCaptureEnabled is true (zero overhead in normal desktop mode).
/// </summary>
public sealed class LiveCaptureWindow : Window
{
    private readonly LiveCaptureCanvas _canvas;
    private readonly Stopwatch _throttleClock = Stopwatch.StartNew();
    private double _lastRenderSec = -1.0;

    public LiveCaptureWindow(ClipLibrary clipLibrary)
    {
        Title = "pukeygoddess-pet Live";
        Width = 960;
        Height = 540;
        MinWidth = 320;
        MinHeight = 180;
        ShowInTaskbar = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        ResizeMode = ResizeMode.CanResizeWithGrip;

        _canvas = new LiveCaptureCanvas(clipLibrary);
        Content = _canvas;

        MouseEnter += (_, _) => _canvas.SetHoverFrame(true);
        MouseLeave += (_, _) => _canvas.SetHoverFrame(false);
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { }
            }
        };
    }

    public void PushSnapshot(PetRenderSnapshot snapshot)
    {
        // Cap mirror redraws to ~60 FPS
        double now = _throttleClock.Elapsed.TotalSeconds;
        if (now - _lastRenderSec < 0.0155)
            return;
        _lastRenderSec = now;

        _canvas.UpdateSnapshot(snapshot);
    }
}
