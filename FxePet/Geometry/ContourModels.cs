namespace FxePet.Geometry;

public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public PixelRect Intersect(PixelRect other)
    {
        int l = Math.Max(Left, other.Left);
        int t = Math.Max(Top, other.Top);
        int r = Math.Min(Right, other.Right);
        int b = Math.Min(Bottom, other.Bottom);
        return new PixelRect(l, t, r, b);
    }

    public bool Contains(double x, double y) => x >= Left && x <= Right && y >= Top && y <= Bottom;
}

public readonly record struct TrackedWindow(
    IntPtr Hwnd,
    PixelRect Rect,
    bool IsMaximized,
    int ZOrder);

public enum EdgeKind
{
    /// <summary>Solid below, Empty above (normal upright floor, rotation = 0°). Forward (+1) = Left (-1, 0).</summary>
    Floor,
    /// <summary>Solid left, Empty right (rotation = 90° CW). Forward (+1) = Up (0, -1).</summary>
    RightWall,
    /// <summary>Solid above, Empty below (rotation = 180°). Forward (+1) = Right (+1, 0).</summary>
    Ceiling,
    /// <summary>Solid right, Empty left (rotation = 270° CW). Forward (+1) = Down (0, +1).</summary>
    LeftWall
}

public sealed class BoundarySegment
{
    public double X1 { get; }
    public double Y1 { get; }
    public double X2 { get; }
    public double Y2 { get; }
    public EdgeKind Kind { get; }
    public IntPtr OwnerHwnd { get; }
    public bool IsScreenEdge => OwnerHwnd == IntPtr.Zero;
    public double Length { get; }

    /// <summary>Start cumulative arc length along its parent loop.</summary>
    public double LoopStartDist { get; internal set; }

    public BoundarySegment(double x1, double y1, double x2, double y2, EdgeKind kind, IntPtr ownerHwnd)
    {
        X1 = x1;
        Y1 = y1;
        X2 = x2;
        Y2 = y2;
        Kind = kind;
        OwnerHwnd = ownerHwnd;
        double dx = x2 - x1;
        double dy = y2 - y1;
        Length = Math.Sqrt(dx * dx + dy * dy);
    }

    public double RotationDegrees => Kind switch
    {
        EdgeKind.Floor => 0.0,
        EdgeKind.RightWall => 90.0,
        EdgeKind.Ceiling => 180.0,
        EdgeKind.LeftWall => 270.0,
        _ => 0.0
    };

    /// <summary>Unit vector pointing INTO the empty space (direction of character's head).</summary>
    public (double Nx, double Ny) InwardNormal => Kind switch
    {
        EdgeKind.Floor => (0, -1),
        EdgeKind.RightWall => (1, 0),
        EdgeKind.Ceiling => (0, 1),
        EdgeKind.LeftWall => (-1, 0),
        _ => (0, -1)
    };

    /// <summary>Unit forward (+1) tangent keeping Empty on the right side in screen coordinates.</summary>
    public (double Tx, double Ty) ForwardTangent => Kind switch
    {
        EdgeKind.Floor => (-1, 0),
        EdgeKind.RightWall => (0, -1),
        EdgeKind.Ceiling => (1, 0),
        EdgeKind.LeftWall => (0, 1),
        _ => (-1, 0)
    };

    public (double X, double Y) PointAt(double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return (X1 + (X2 - X1) * t, Y1 + (Y2 - Y1) * t);
    }

    public (double X, double Y, double T, double DistSq) ClosestPoint(double px, double py)
    {
        double dx = X2 - X1;
        double dy = Y2 - Y1;
        double lenSq = dx * dx + dy * dy;
        double t = lenSq < 1e-6 ? 0.0 : Math.Clamp(((px - X1) * dx + (py - Y1) * dy) / lenSq, 0.0, 1.0);
        double cx = X1 + dx * t;
        double cy = Y1 + dy * t;
        double ddx = px - cx;
        double ddy = py - cy;
        return (cx, cy, t, ddx * ddx + ddy * ddy);
    }
}

public sealed class BoundaryLoop
{
    public List<BoundarySegment> Segments { get; }
    public double TotalLength { get; }

    public BoundaryLoop(List<BoundarySegment> segments)
    {
        Segments = segments;
        double acc = 0;
        foreach (var seg in segments)
        {
            seg.LoopStartDist = acc;
            acc += seg.Length;
        }
        TotalLength = acc;
    }

    public double WrapDistance(double dist)
    {
        if (TotalLength <= 1e-6) return 0;
        double m = dist % TotalLength;
        return m < 0 ? m + TotalLength : m;
    }

    public (BoundarySegment Segment, int SegmentIndex, double LocalDist, double X, double Y) SampleAt(double dist)
    {
        double d = WrapDistance(dist);
        for (int i = 0; i < Segments.Count; i++)
        {
            var seg = Segments[i];
            if (d <= seg.LoopStartDist + seg.Length || i == Segments.Count - 1)
            {
                double local = Math.Clamp(d - seg.LoopStartDist, 0, seg.Length);
                double t = seg.Length > 1e-6 ? local / seg.Length : 0;
                var (x, y) = seg.PointAt(t);
                return (seg, i, local, x, y);
            }
        }
        var last = Segments[^1];
        return (last, Segments.Count - 1, 0, last.X1, last.Y1);
    }
}

public sealed class DesktopContourResult
{
    public PixelRect WorkArea { get; init; }
    public List<BoundaryLoop> Loops { get; init; } = new();
    public List<TrackedWindow> Windows { get; init; } = new();
    public bool IsMaximizedFallback { get; init; }
}
