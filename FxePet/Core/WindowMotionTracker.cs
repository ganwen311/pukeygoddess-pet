using FxePet.Geometry;

namespace FxePet.Core;

/// <summary>
/// Tracks recent positions of visible windows to support:
/// 1. Smoothly riding along a moving/resizing window;
/// 2. Detecting rapid back-and-forth window shaking to trigger the dizzy-fall easter egg.
/// </summary>
public sealed class WindowMotionTracker
{
    private readonly record struct Sample(double TimeSec, PixelRect Rect);

    private sealed class WindowHistory
    {
        public readonly List<Sample> Samples = new(32);
        public PixelRect PreviousRect;
        public PixelRect CurrentRect;
        public bool HasPrevious;
        public double LastShakeTriggerSec = -10;
    }

    private readonly Dictionary<IntPtr, WindowHistory> _histories = new();
    private readonly HashSet<IntPtr> _seenThisTick = new();

    public void Update(IReadOnlyList<TrackedWindow> windows, double nowSec)
    {
        _seenThisTick.Clear();

        foreach (var w in windows)
        {
            _seenThisTick.Add(w.Hwnd);

            if (!_histories.TryGetValue(w.Hwnd, out var h))
            {
                h = new WindowHistory
                {
                    CurrentRect = w.Rect,
                    PreviousRect = w.Rect,
                    HasPrevious = false
                };
                _histories[w.Hwnd] = h;
            }
            else
            {
                h.PreviousRect = h.CurrentRect;
                h.CurrentRect = w.Rect;
                h.HasPrevious = true;
            }

            h.Samples.Add(new Sample(nowSec, w.Rect));

            // Keep ~0.65s window of history
            int pruneCount = 0;
            while (pruneCount < h.Samples.Count && nowSec - h.Samples[pruneCount].TimeSec > 0.65)
            {
                pruneCount++;
            }
            if (pruneCount > 0)
            {
                h.Samples.RemoveRange(0, pruneCount);
            }
        }

        // Remove disappeared windows
        if (_histories.Count > _seenThisTick.Count)
        {
            var toRemove = new List<IntPtr>();
            foreach (var hwnd in _histories.Keys)
            {
                if (!_seenThisTick.Contains(hwnd))
                    toRemove.Add(hwnd);
            }
            foreach (var hwnd in toRemove)
                _histories.Remove(hwnd);
        }
    }

    public bool IsWindowPresent(IntPtr hwnd) => _seenThisTick.Contains(hwnd);

    public bool TryGetRectDelta(IntPtr hwnd, out int dLeft, out int dTop, out int dRight, out int dBottom)
    {
        dLeft = dTop = dRight = dBottom = 0;
        if (!_histories.TryGetValue(hwnd, out var h) || !h.HasPrevious)
            return false;

        dLeft = h.CurrentRect.Left - h.PreviousRect.Left;
        dTop = h.CurrentRect.Top - h.PreviousRect.Top;
        dRight = h.CurrentRect.Right - h.PreviousRect.Right;
        dBottom = h.CurrentRect.Bottom - h.PreviousRect.Bottom;
        return true;
    }

    public bool TryConsumeShakeEvent(IntPtr hwnd, double nowSec, out double throwVx)
    {
        throwVx = 0;
        if (!_histories.TryGetValue(hwnd, out var h))
            return false;

        if (nowSec - h.LastShakeTriggerSec < 1.8)
            return false;

        if (h.Samples.Count < 5)
            return false;

        // Analyze horizontal and vertical reversals over the last 0.55s
        var (revX, travelX, lastVx) = CountReversals(h.Samples, nowSec, horizontal: true);
        var (revY, travelY, _) = CountReversals(h.Samples, nowSec, horizontal: false);

        bool shakenX = revX >= 3 && travelX >= 170;
        bool shakenY = revY >= 3 && travelY >= 140;

        if (shakenX || shakenY)
        {
            h.LastShakeTriggerSec = nowSec;
            throwVx = Math.Clamp(lastVx * 0.25, -240, 240);
            return true;
        }

        return false;
    }

    private static (int Reversals, double TotalTravel, double LastVel) CountReversals(
        List<Sample> samples,
        double nowSec,
        bool horizontal)
    {
        int reversals = 0;
        double totalTravel = 0;
        int lastDir = 0;
        double anchorCoord = 0;
        double prevCoord = 0;
        double prevTime = 0;
        double lastVel = 0;
        bool initialized = false;

        const double reversalThresholdPx = 22.0;

        foreach (var s in samples)
        {
            if (nowSec - s.TimeSec > 0.55) continue;

            double c = horizontal
                ? (s.Rect.Left + s.Rect.Right) * 0.5
                : (s.Rect.Top + s.Rect.Bottom) * 0.5;

            if (!initialized)
            {
                anchorCoord = prevCoord = c;
                prevTime = s.TimeSec;
                initialized = true;
                continue;
            }

            double dt = s.TimeSec - prevTime;
            if (dt > 1e-4)
            {
                lastVel = (c - prevCoord) / dt;
            }

            double deltaFromPrev = c - prevCoord;
            totalTravel += Math.Abs(deltaFromPrev);

            double deltaFromAnchor = c - anchorCoord;
            if (lastDir == 0)
            {
                if (Math.Abs(deltaFromAnchor) >= reversalThresholdPx)
                {
                    lastDir = Math.Sign(deltaFromAnchor);
                    anchorCoord = c;
                }
            }
            else if (lastDir > 0)
            {
                if (c > anchorCoord)
                {
                    anchorCoord = c;
                }
                else if (anchorCoord - c >= reversalThresholdPx)
                {
                    reversals++;
                    lastDir = -1;
                    anchorCoord = c;
                }
            }
            else
            {
                if (c < anchorCoord)
                {
                    anchorCoord = c;
                }
                else if (c - anchorCoord >= reversalThresholdPx)
                {
                    reversals++;
                    lastDir = 1;
                    anchorCoord = c;
                }
            }

            prevCoord = c;
            prevTime = s.TimeSec;
        }

        return (reversals, totalTravel, lastVel);
    }
}
