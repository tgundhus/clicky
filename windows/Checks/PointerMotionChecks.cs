using System;
using System.Windows;
using PixelPoint = System.Drawing.Point;
using PixelRect = System.Drawing.Rectangle;

namespace Clicky;

internal static class PointerMotionChecks
{
    internal static void Run()
    {
        // Sweep 1,000 pixels per second at several real and irregular cadences.
        // Filtering per frame instead of by elapsed time changes the trail here.
        var motion = new PointerMotion();
        foreach (int hz in new[] { 30, 60, 90, 120, 144, 165, 240 })
        {
            motion.Reset(new Point(-1000, 80));
            for (int i = 1; i <= hz; i++)
            {
                var target = new Point(-1000 + 1000d * i / hz, 80);
                double previous = motion.Position.X;
                var next = motion.Advance(target, 1000d / hz, true);
                if (next.X <= previous || next.X >= target.X || next.Y != 80)
                    throw new Exception("Follower jumped, stalled or overshot.");
            }
            if (Math.Abs(motion.Position.X + 32) > 0.1) throw new Exception("Trail changed with refresh rate.");
            for (int i = 0; i < Math.Ceiling(hz * 0.18); i++)
                motion.Advance(new Point(0, 80), 1000d / hz, true);
            if (motion.Moving || motion.Position != new Point(0, 80)) throw new Exception("Follower did not settle.");
        }
        motion.Reset(default);
        double t = 0;
        for (int i = 0; i < 20; i++)
        {
            foreach (double delta in new double[] { 8, 6, 29, 4, 13 })
            {
                t += delta;
                motion.Advance(new Point(t, -t), delta, true);
            }
        }
        if (Math.Abs(t - motion.Position.X - 32) > 0.1 || motion.Position.Y != -motion.Position.X)
            throw new Exception("Uneven input changed the trail.");
        var before = motion.Position;
        var reverse = new Point(-450, 340);
        var first = motion.Advance(reverse, 250, true);
        if (first == reverse || first.X >= before.X || first.Y <= before.Y)
            throw new Exception("A delayed frame snapped to the new destination or continued past the turn.");
        if (motion.Advance(reverse, 0, false) != reverse || motion.Moving)
            throw new Exception("Reduced motion did not track directly.");

        CheckEdges();
        Console.WriteLine("Cursor trail, reversals, settling, delayed edge placement and reduced motion passed at 30–240 Hz.");
    }

    private static void CheckEdges()
    {
        var motion = new PointerMotion();
        var screen = new PixelRect(-1920, -1080, 1920, 1080);
        var taskbar = new PixelPoint(-500, -12);
        if (motion.Beside(taskbar, screen, 1, 0) != new Point(-464, 16) ||
            motion.Beside(new PixelPoint(-400, -20), screen, 1, 1700) != new Point(-364, 8) ||
            motion.PlacementDue(1999) || !motion.PlacementDue(2000) ||
            motion.Beside(taskbar, screen, 1, 2000) != new Point(-464, -40) || motion.PlacementDue(2025))
            throw new Exception("A brief taskbar visit flipped the follower, or a settled cursor never woke it.");
        if (motion.Beside(new PixelPoint(-500, -81), screen, 1, 2150) != new Point(-464, -109) ||
            motion.Beside(new PixelPoint(-500, -83), screen, 1, 2160) != new Point(-464, -55))
            throw new Exception("Edge hysteresis did not preserve a stable side.");

        var edge = new PixelPoint(-4, -220);
        motion.Beside(edge, screen, 1, 3000);
        motion.Beside(new PixelPoint(-260, -220), screen, 1, 4500);
        if (motion.Beside(edge, screen, 1, 4600) != new Point(32, -192) || motion.PlacementDue(5000) ||
            motion.Beside(edge, screen, 1, 6600) != new Point(-40, -192))
            throw new Exception("Separate visits to the right edge shared a dwell.");

        var second = new PixelRect(0, 0, 1920, 1080);
        var corner = new PixelPoint(1919, 1079);
        if (motion.Beside(corner, second, 1.5, 6700) != new Point(1973, 1121) ||
            motion.Beside(corner, second, 1.5, 8700, animate: false) != new Point(1865, 1037))
            throw new Exception("A screen change reused an edge placement or ignored DPI and reduced motion.");
        motion.ForgetEdges();
        if (motion.Beside(corner, second, 1, 9000, keepVisible: true) != new Point(1883, 1051))
            throw new Exception("An active caption waited offscreen.");

        foreach (int hz in new[] { 30, 60, 144, 240 })
        {
            motion.ForgetEdges();
            motion.Reset(motion.Beside(corner, second, 1, 0));
            for (int frame = 0; frame < hz / 2; frame++)
            {
                double now = 2000 + frame * 1000d / hz;
                var target = motion.PlacementDue(now) ? motion.Beside(corner, second, 1, now) : motion.Target;
                var p = motion.Advance(target, frame == 0 ? 24 : 1000d / hz, true);
                if (Math.Abs(p.X - corner.X) < 20 && Math.Abs(p.Y - corner.Y) < 20)
                    throw new Exception("The corner transition crossed the cursor.");
            }
            if (motion.Position != new Point(1883, 1051) || motion.Moving || motion.PlacementDue(2600))
                throw new Exception("The corner transition failed to settle above and to the left.");
        }
    }
}
