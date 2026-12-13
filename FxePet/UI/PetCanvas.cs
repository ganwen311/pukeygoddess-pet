using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Rendering;
using FxePet.Core;

namespace FxePet.UI;

/// <summary>
/// Shared sprite loader and renderer used by both the desktop overlay PetCanvas
/// and the optional LiveCaptureWindow so textures are never duplicated in memory.
/// Ported from WPF DrawingContext to Avalonia DrawingContext.
/// </summary>
public static class PetSpriteRenderer
{
    private static readonly Bitmap[] CrawlFrames = LoadCrawlFrames();
    private static readonly IBrush StarFillBrush = new SolidColorBrush(Color.FromRgb(255, 224, 92));
    private static readonly IBrush StarAltBrush = new SolidColorBrush(Color.FromRgb(255, 168, 196));
    private static readonly IPen InkOutlinePen = CreatePen(Color.FromRgb(26, 18, 22), 1.6);
    private static readonly IPen OrbitPen = CreatePen(Color.FromArgb(150, 255, 232, 130), 1.4, dashed: true);

    private static Uri AssetUri(string relative) =>
        new($"avares://{typeof(PetSpriteRenderer).Assembly.GetName().Name}/{relative}", UriKind.Absolute);

    private static Bitmap[] LoadCrawlFrames()
    {
        var frames = new Bitmap[3];
        for (int i = 0; i < 3; i++)
        {
            using var stream = AssetLoader.Open(AssetUri($"Assets/frame_{i}.png"));
            frames[i] = new Bitmap(stream);
        }
        return frames;
    }

    public static IImage? ResolveFrame(PetRenderSnapshot snap, ClipLibrary? clipLibrary)
    {
        if (snap.ActiveClipId != null && clipLibrary != null)
        {
            var clip = clipLibrary.GetClip(snap.ActiveClipId);
            if (clip != null && clip.Frames.Length > 0)
                return clip.Frames[Math.Clamp(snap.FrameIndex, 0, clip.Frames.Length - 1)];
        }

        return CrawlFrames[Math.Clamp(snap.FrameIndex, 0, CrawlFrames.Length - 1)];
    }

    /// <summary>
    /// Renders Fan Xun'er at the target local position using the given scale (DIPs per physical px).
    /// </summary>
    public static void DrawPet(
        DrawingContext dc,
        PetRenderSnapshot snapshot,
        ClipLibrary? clipLibrary,
        double anchorLocalX,
        double anchorLocalY,
        double scaleX,
        double scaleY,
        double canvasWidth,
        double canvasHeight)
    {
        if (!snapshot.Visible)
            return;

        IImage? frame = ResolveFrame(snapshot, clipLibrary);
        if (frame == null)
            return;

        double w = snapshot.RenderWidth * scaleX;
        double h = snapshot.RenderHeight * scaleY;

        // Exclude solid window corner quadrant when rounding a protruding convex corner
        DrawingContext.PushedState? cornerClipState = null;
        if (snapshot.CornerMask is ConvexCornerMask cm && snapshot.ActiveClipId == null)
        {
            double vx = anchorLocalX + (cm.VertexX - snapshot.AnchorX) * scaleX;
            double vy = anchorLocalY + (cm.VertexY - snapshot.AnchorY) * scaleY;

            double rx0 = cm.SolidDirX < 0 ? 0.0 : vx;
            double rx1 = cm.SolidDirX < 0 ? vx : canvasWidth;
            double ry0 = cm.SolidDirY < 0 ? 0.0 : vy;
            double ry1 = cm.SolidDirY < 0 ? vy : canvasHeight;

            if (rx1 > rx0 + 0.5 && ry1 > ry0 + 0.5)
            {
                double cornerRad = Math.Max(2.0, 6.0 * Math.Min(scaleX, scaleY));
                var fullGeo = new RectangleGeometry(new Rect(0, 0, canvasWidth, canvasHeight));
                var solidGeo = new RectangleGeometry(new Rect(rx0, ry0, rx1 - rx0, ry1 - ry0))
                {
                    RadiusX = cornerRad,
                    RadiusY = cornerRad
                };
                var excludeClip = new CombinedGeometry(GeometryCombineMode.Exclude, fullGeo, solidGeo);
                cornerClipState = dc.PushGeometryClip(excludeClip);
            }
        }

        try
        {
            using (dc.PushTransform(Matrix.CreateTranslation(anchorLocalX, anchorLocalY)))
            using (dc.PushTransform(Matrix.CreateRotation(
                       snapshot.RotationDeg * Math.PI / 180.0,
                       snapshot.State == PetState.Falling ? new Point(0, -h * 0.5) : new Point(0, 0))))
            using (dc.PushTransform(Matrix.CreateScale(
                       (snapshot.FlipHorizontal ? -1.0 : 1.0) * snapshot.SquashX, snapshot.SquashY)))
            {
                double cropRatio = Math.Clamp(snapshot.BottomCropRatio, 0.0, 0.60);
                if (cropRatio > 0.001 && snapshot.ActiveClipId == null)
                {
                    double visH = h * (1.0 - cropRatio);
                    using (dc.PushGeometryClip(new RectangleGeometry(new Rect(-w * 0.5, -visH, w, visH))))
                    {
                        dc.DrawImage(frame, new Rect(-w * 0.5, -visH, w, h));
                    }
                }
                else
                {
                    dc.DrawImage(frame, new Rect(-w * 0.5, -h, w, h));
                }
            }
        }
        finally
        {
            cornerClipState?.Dispose();
        }

        if (snapshot.DizzyIntensity > 0.01)
            DrawDizzyStars(dc, anchorLocalX, anchorLocalY - h * 1.12, w, h, snapshot.DizzyPhaseRad, snapshot.DizzyIntensity);
    }

    private static void DrawDizzyStars(
        DrawingContext dc,
        double centerX,
        double centerY,
        double petW,
        double petH,
        double phaseRad,
        double opacity)
    {
        using (dc.PushOpacity(opacity))
        {
            double rx = petW * 0.38;
            double ry = petH * 0.13;

            dc.DrawEllipse(null, OrbitPen, new Point(centerX, centerY), rx, ry);

            const int starCount = 3;
            for (int i = 0; i < starCount; i++)
            {
                double angle = phaseRad + i * (Math.PI * 2.0 / starCount);
                double sx = centerX + Math.Cos(angle) * rx;
                double sy = centerY + Math.Sin(angle) * ry;

                double depthScale = 0.80 + 0.30 * ((Math.Sin(angle) + 1.0) * 0.5);
                double outerR = Math.Max(3.0, petH * 0.11) * depthScale;
                double innerR = outerR * 0.42;

                var geo = CreateStarGeometry(sx, sy, outerR, innerR, points: 4, spinRad: angle * 0.7);
                var fill = (i % 2 == 0) ? StarFillBrush : StarAltBrush;
                dc.DrawGeometry(fill, InkOutlinePen, geo);
            }
        }
    }

    private static StreamGeometry CreateStarGeometry(
        double cx, double cy, double outerR, double innerR, int points, double spinRad)
    {
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            int total = points * 2;
            for (int i = 0; i < total; i++)
            {
                double r = (i % 2 == 0) ? outerR : innerR;
                double a = spinRad + i * Math.PI / points;
                var pt = new Point(cx + Math.Cos(a) * r, cy + Math.Sin(a) * r);
                if (i == 0)
                    ctx.BeginFigure(pt, isFilled: true);
                else
                    ctx.LineTo(pt);
            }
            ctx.EndFigure(true);
        }
        return geo;
    }

    private static IPen CreatePen(Color c, double thickness, bool dashed = false)
        => new Pen(new SolidColorBrush(c), thickness,
            dashed ? new DashStyle(new double[] { 3, 3 }, 0) : null,
            PenLineCap.Round, PenLineJoin.Round);
}

/// <summary>
/// Hardware accelerated Avalonia control that paints the pet.
///
/// Hit testing: implements ICustomHitTest so that only the sprite quad (and not the whole
/// square window) swallows mouse input. This replaces WPF's layered-window alpha hit testing.
/// </summary>
public sealed class PetCanvas : Control
{
    private ClipLibrary? _clipLibrary;
    private PetRenderSnapshot? _snapshot;
    private PetRenderSnapshot? _lastRendered;

    /// <summary>When true the whole surface is click-through (user enabled "瀹屽叏榧犳爣绌块€?).</summary>
    public bool ForceClickThrough { get; set; }

    public void SetClipLibrary(ClipLibrary clipLibrary) => _clipLibrary = clipLibrary;

    public PetRenderSnapshot? Snapshot => _snapshot;

    public void UpdateSnapshot(PetRenderSnapshot snapshot)
    {
        _snapshot = snapshot;
        if (NeedsVisualRedraw(snapshot, _lastRendered))
        {
            _lastRendered = snapshot;
            InvalidateVisual();
        }
    }

    private static bool NeedsVisualRedraw(PetRenderSnapshot a, PetRenderSnapshot? b)
    {
        if (b == null) return true;
        if (a.Visible != b.Visible ||
            a.FrameIndex != b.FrameIndex ||
            a.ActiveClipId != b.ActiveClipId ||
            a.FlipHorizontal != b.FlipHorizontal ||
            a.State != b.State)
            return true;

        if (Math.Abs(a.RenderWidth - b.RenderWidth) > 0.05 ||
            Math.Abs(a.RenderHeight - b.RenderHeight) > 0.05 ||
            Math.Abs(a.BottomCropRatio - b.BottomCropRatio) > 0.001 ||
            Math.Abs(a.RotationDeg - b.RotationDeg) > 0.05 ||
            Math.Abs(a.SquashX - b.SquashX) > 0.002 ||
            Math.Abs(a.SquashY - b.SquashY) > 0.002 ||
            Math.Abs(a.DizzyIntensity - b.DizzyIntensity) > 0.005 ||
            (a.DizzyIntensity > 0.01 && Math.Abs(a.DizzyPhaseRad - b.DizzyPhaseRad) > 0.02))
            return true;

        if (a.CornerMask.HasValue != b.CornerMask.HasValue)
            return true;
        if (a.CornerMask.HasValue && b.CornerMask.HasValue)
        {
            var ca = a.CornerMask.Value;
            var cb = b.CornerMask.Value;
            if (Math.Abs((ca.VertexX - a.AnchorX) - (cb.VertexX - b.AnchorX)) > 0.25 ||
                Math.Abs((ca.VertexY - a.AnchorY) - (cb.VertexY - b.AnchorY)) > 0.25 ||
                ca.SolidDirX != cb.SolidDirX ||
                ca.SolidDirY != cb.SolidDirY)
                return true;
        }

        return false;
    }

    private static int _renderCount;

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_snapshot == null || !_snapshot.Visible)
            return;

        if (Environment.GetEnvironmentVariable("FXEPET_DEBUG") == "1" && _renderCount++ < 8)
        {
            try
            {
                File.AppendAllText(
                    Path.Combine(AppContext.BaseDirectory, "fxepet_debug.log"),
                    $"[render] bounds={Bounds.Width:F0}x{Bounds.Height:F0} clip={_snapshot.ActiveClipId} " +
                    $"frame={_snapshot.FrameIndex} rw={_snapshot.RenderWidth:F0} rh={_snapshot.RenderHeight:F0}{Environment.NewLine}");
            }
            catch { }
        }

        double scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        double invScale = scaling > 0 ? 1.0 / scaling : 1.0;

        PetSpriteRenderer.DrawPet(
            context,
            _snapshot,
            _clipLibrary,
            anchorLocalX: Bounds.Width * 0.5,
            anchorLocalY: Bounds.Height * 0.5,
            scaleX: invScale,
            scaleY: invScale,
            canvasWidth: Bounds.Width,
            canvasHeight: Bounds.Height);
    }

    /// <summary>
    /// Only the rotated/scaled sprite quad is interactive. Full per-pixel alpha hit testing can be
    /// layered on top later by sampling the decoded frame (see PORTING.md "known gaps").
    /// </summary>
    private static int _hitLogCount;

    /// <summary>
    /// True when the pixel under <paramref name="point"/> (canvas-local DIPs) is opaque, i.e. the
    /// character is actually there. Avalonia has no per-pixel layered-window passthrough, so
    /// PetWindow drives WS_EX_TRANSPARENT from this result instead.
    /// </summary>
    public bool IsOpaqueAt(Point point)
    {
        bool hit = HitTestCore(point);
        if (Environment.GetEnvironmentVariable("FXEPET_DEBUG") == "1" && _hitLogCount++ < 60)
        {
            try
            {
                File.AppendAllText(
                    Path.Combine(AppContext.BaseDirectory, "fxepet_debug.log"),
                    $"[hit] ({point.X:F0},{point.Y:F0}) -> {hit}{Environment.NewLine}");
            }
            catch { }
        }
        return hit;
    }

    private bool HitTestCore(Point point)
    {
        if (ForceClickThrough) return false;
        if (_snapshot is not { Visible: true } snap) return false;

        double scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        double invScale = scaling > 0 ? 1.0 / scaling : 1.0;

        double w = snap.RenderWidth * invScale;
        double h = snap.RenderHeight * invScale;
        if (w <= 0 || h <= 0) return false;

        // Build the same transform chain used while painting, then test the point in sprite space.
        double ax = Bounds.Width * 0.5;
        double ay = Bounds.Height * 0.5;

        var m = Matrix.CreateTranslation(ax, ay);
        if (snap.State == PetState.Falling)
            m *= Matrix.CreateRotation(snap.RotationDeg * Math.PI / 180.0, new Point(0, -h * 0.5));
        else
            m *= Matrix.CreateRotation(snap.RotationDeg * Math.PI / 180.0, new Point(0, 0));

        double sx = (snap.FlipHorizontal ? -1.0 : 1.0) * snap.SquashX;
        m *= Matrix.CreateScale(sx, snap.SquashY);

        if (!m.TryInvert(out var inv))
            return false;

        var local = inv.Transform(point);

        // Quad test first (cheap reject for points outside the sprite).
        double crop = Math.Clamp(snap.BottomCropRatio, 0.0, 0.60);
        double topLimit = (snap.ActiveClipId == null && crop > 0.001) ? -h * (1.0 - crop) : -h;
        if (local.X < -w * 0.5 || local.X > w * 0.5 || local.Y < topLimit || local.Y > 0)
            return false;

        // Per-pixel alpha test: fully transparent pixels inside the sprite stay click-through,
        // matching the original WPF layered-window behaviour.
        var frame = PetSpriteRenderer.ResolveFrame(snap, _clipLibrary);
        byte[]? alpha = frame == null ? null : GetAlphaMask(frame);
        if (alpha == null || _maskW <= 0 || _maskH <= 0)
            return true; // conservative fallback when the frame cannot be decoded

        double u = (local.X + w * 0.5) / w;
        double v = (local.Y + h) / h;

        int px = (int)(u * _maskW);
        int py = (int)(v * _maskH);
        if (px < 0) px = 0; else if (px >= _maskW) px = _maskW - 1;
        if (py < 0) py = 0; else if (py >= _maskH) py = _maskH - 1;

        return alpha[py * _maskW + px] > 16;
    }

    // 鈹€鈹€ Alpha mask (per-pixel hit testing) 鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€
    private IImage? _maskImage;
    private byte[]? _maskAlpha;
    private int _maskW;
    private int _maskH;

    /// <summary>
    /// Decodes the current frame's alpha channel once per frame reference. Rendered through
    /// RenderTargetBitmap so it works uniformly for Bitmap and CroppedBitmap sources.
    /// </summary>
    private byte[]? GetAlphaMask(IImage image)
    {
        if (ReferenceEquals(image, _maskImage))
            return _maskAlpha;

        _maskImage = image;
        _maskAlpha = null;
        _maskW = 0;
        _maskH = 0;

        try
        {
            int w = Math.Max(1, (int)Math.Round(image.Size.Width));
            int h = Math.Max(1, (int)Math.Round(image.Size.Height));
            if ((long)w * h > 4_000_000) return null; // sanity guard

            var rtb = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96, 96));
            using (var ctx = rtb.CreateDrawingContext())
                ctx.DrawImage(image, new Rect(0, 0, w, h));

            var buf = new byte[w * h * 4];
            var handle = GCHandle.Alloc(buf, GCHandleType.Pinned);
            try
            {
                rtb.CopyPixels(new PixelRect(0, 0, w, h), handle.AddrOfPinnedObject(), buf.Length, w * 4);
            }
            finally
            {
                handle.Free();
            }

            var alpha = new byte[w * h];
            for (int i = 0; i < w * h; i++)
                alpha[i] = buf[i * 4 + 3]; // BGRA / RGBA: alpha is the 4th byte

            _maskW = w;
            _maskH = h;
            _maskAlpha = alpha;
            return alpha;
        }
        catch
        {
            return null;
        }
    }
}



