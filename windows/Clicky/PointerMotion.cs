using System;
using System.Windows;
using PixelPoint = System.Drawing.Point;
using PixelRect = System.Drawing.Rectangle;

namespace Clicky;

// Positions stay fractional until the final native window move.
internal struct PointerMotion
{
    private const double TrailMs = 32;
    private Point target;
    private PixelRect display;
    private Edge right, bottom;
    private double nextTurn;
    internal Point Position { get; private set; }
    internal Point Target => target;
    internal bool Moving => Position != target;

    // A settled follower still needs one placement check when a dwell expires.
    internal bool PlacementDue(double now) => bottom.Due(now) || right.Due(now);

    internal void ForgetEdges()
    {
        right = bottom = default;
        nextTurn = 0;
    }

    internal Point Beside(PixelPoint cursor, PixelRect screen, double scale, double now,
        bool keepVisible = false, bool animate = true)
    {
        if (screen != display)
        {
            ForgetEdges();
            display = screen;
        }
        // At a corner, let the first move settle before crossing the other axis.
        // Otherwise the diagonal trail cuts straight through the cursor.
        double separation = animate ? 120 : 0;
        bool above = bottom.Update((screen.Bottom - cursor.Y) / scale, 60, now, keepVisible, separation, ref nextTurn);
        bool left = right.Update((screen.Right - cursor.X) / scale, 68, now, keepVisible, separation, ref nextTurn);
        return new Point(cursor.X + (left ? -36 : 36) * scale, cursor.Y + (above ? -28 : 28) * scale);
    }

    private struct Edge
    {
        private bool flipped;
        private double? due;
        internal bool Due(double now) => due <= now;

        internal bool Update(double room, double limit, double now, bool keepVisible, double separation, ref double nextTurn)
        {
            // Brief taskbar visits keep the normal offset. Once moved, allow
            // a little extra space before returning to prevent boundary jitter.
            bool near = room <= limit + (flipped ? 22 : 0);
            if (near == flipped) due = null;
            else
            {
                due ??= near ? now + 2000 : now;
                if (separation > 0 && due < nextTurn) due = nextTurn;
                if (keepVisible || Due(now))
                {
                    flipped = near;
                    due = null;
                    nextTurn = now + separation;
                }
            }
            return flipped;
        }
    }

    internal Point Reset(Point point) => Position = target = point;

    internal Point Advance(Point next, double elapsedMs, bool animate)
    {
        if (!animate) return Reset(next);
        if (elapsedMs <= 0)
        {
            target = next;
            return Position;
        }
        // Integrate a first-order filter over a linearly moving target. This gives
        // the same trail at different refresh rates and no spring overshoot.
        // A blocked dispatcher must not turn a pause into one large jump.
        double span = Math.Min(elapsedMs, 40) / TrailMs;
        double blend = 1 - Math.Exp(-span);
        Position += (target - Position) * blend + (next - target) * (1 - blend / span);
        target = next;
        if ((target - Position).LengthSquared < 0.04) Position = target;
        return Position;
    }
}
