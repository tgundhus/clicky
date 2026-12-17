using System;
using System.Windows;
using System.Windows.Interop;
using PixelPoint = System.Drawing.Point;

namespace Clicky;

internal static class PanelDragChecks
{
    internal static void Run()
    {
        // Use a real layered HWND with synthetic coordinates, without moving
        // the desktop cursor or activating a user window.
        var panel = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, ShowInTaskbar = false,
            ShowActivated = false, IsHitTestVisible = false, Opacity = 0, ResizeMode = ResizeMode.NoResize,
            Left = -9000, Top = -9000, Width = 476, Height = 82
        };
        panel.Show();
        try
        {
            var origin = panel.PointToScreen(default);
            var drag = new PanelDrag(new WindowInteropHelper(panel).Handle, new Point(48, 36), origin);
            PixelPoint cursor = new((int)origin.X + 48, (int)origin.Y + 36);
            void Check(int x, int y, double scale, int? frame, Point expected)
            {
                var sample = new PixelPoint(cursor.X + x, cursor.Y + y);
                if (!drag.MoveTo(sample, new DpiScale(scale, scale), frame is int f ? TimeSpan.FromTicks(f) : null) ||
                    panel.PointToScreen(default) != expected || panel.IsActive)
                    throw new Exception("Panel drag changed focus, drifted or ignored the frame boundary.");
            }

            Check(0, 0, 1, 0, origin);
            if (drag.Moved) throw new Exception("A stationary grip counted as a move.");
            Check(80, -15, 1, 1, origin + new Vector(80, -15));
            if (!drag.Moved) throw new Exception("Panel movement was not remembered.");
            Check(99, 30, 1, 1, origin + new Vector(80, -15));
            Check(154, 60, 1, 2, origin + new Vector(154, 60));
            Check(154, 60, 1.25, 3, origin + new Vector(142, 51));
            Check(-41, 28, 1.5, null, origin + new Vector(-65, 10));
        }
        finally { panel.Close(); }
        Console.WriteLine("Layered panel drag, frame coalescing, DPI offset and release placement passed.");
    }
}
