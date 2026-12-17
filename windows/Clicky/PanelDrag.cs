using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using PixelPoint = System.Drawing.Point;

namespace Clicky;

// Sample the latest cursor at composition time even if mouse input arrives
// much faster than the display. Keep the grip in DIPs across DPI changes.
internal sealed class PanelDrag(IntPtr window, Point grip, Point origin)
{
    private PixelPoint previous = new((int)origin.X, (int)origin.Y);
    private TimeSpan? lastFrame;
    private long lastMove;
    internal bool Moved { get; private set; }
    // Bound extra input updates to about one per 240 Hz frame. Actual
    // render events and the final release always bypass this guard.
    internal bool NeedsInputSample => !Moved || Stopwatch.GetElapsedTime(lastMove).TotalMilliseconds >= 4;

    internal bool Move(DpiScale dpi, TimeSpan? frame = null) =>
        GetCursorPos(out var cursor) && MoveTo(cursor, dpi, frame);

    internal bool MoveTo(PixelPoint cursor, DpiScale dpi, TimeSpan? frame = null)
    {
        // WPF can raise Rendering multiple times for a single frame. Mouse-up
        // passes no frame so the bar always lands at the final cursor position.
        if (frame.HasValue && frame == lastFrame) return true;
        if (frame.HasValue) lastFrame = frame;
        var next = new PixelPoint(cursor.X - (int)Math.Round(grip.X * dpi.DpiScaleX),
                                  cursor.Y - (int)Math.Round(grip.Y * dpi.DpiScaleY));
        if (next == previous) return true;
        lastMove = Stopwatch.GetTimestamp();
        const uint noSize = 1, noZOrder = 4, noActivate = 16;
        if (!SetWindowPos(window, IntPtr.Zero, next.X, next.Y, 0, 0, noSize | noZOrder | noActivate)) return false;
        previous = next;
        Moved = true;
        return true;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PixelPoint position);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int left, int top, int width, int height, uint flags);
}
