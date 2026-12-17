using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Rect = System.Windows.Rect;

namespace Clicky;

// For explicit pointer requests only. A visual match is never an actionable control.
internal static class VisualLocator
{
    private const uint RenderFullContent = 2;
    private const uint RootAncestor = 2;
    private const string Stale = "The window changed. Try again in the original window.";

    internal static Task<Rect?> FindAsync(Destination target, string phrase, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (target.Window == IntPtr.Zero || target.ProcessId <= 0 || target.ProcessId == Environment.ProcessId)
            throw new InvalidOperationException(Stale);

        return Desktop.ReadAsync<Rect?>(target.Window, current =>
        {
            Rect frame = CheckFrame(target, current);
            Rect? match = Recognize(frame, phrase, dc =>
            {
                if (CheckFrame(target, current) != frame) throw new InvalidOperationException(Stale);
                // Ask just this HWND to paint. Never copy the desktop or overlapping windows.
                if (!PrintWindow(target.Window, dc, RenderFullContent))
                    throw new InvalidOperationException("This window can't be read visually.");
                if (CheckFrame(target, current) != frame) throw new InvalidOperationException(Stale);
            }, current);

            if (CheckFrame(target, current) != frame) throw new InvalidOperationException(Stale);
            if (match is not Rect bounds) return null;
            var center = new Point((int)(bounds.Left + bounds.Width / 2), (int)(bounds.Top + bounds.Height / 2));
            return GetAncestor(WindowFromPoint(center), RootAncestor) == target.Window ? bounds : null;
        }, token);
    }

    private static Rect CheckFrame(Destination target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IntPtr window = target.Window;
        if (Desktop.Foreground() != window || Desktop.Minimized(window) || !IsWindowVisible(window)
            || !IsWindowEnabled(window) || window == GetShellWindow()
            || GetWindowThreadProcessId(window, out int pid) == 0 || pid != target.ProcessId)
            throw new InvalidOperationException(Stale);

        var flags = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
        flags.Add(AutomationElement.ProcessIdProperty);
        flags.Add(AutomationElement.IsPasswordProperty);
        using var scope = flags.Activate();
        AutomationElement? focus = AutomationElement.FocusedElement;
        if (focus == null || focus.Cached.ProcessId != pid
            || focus.GetCachedPropertyValue(AutomationElement.IsPasswordProperty, true) is not false
            || (GetWindowDisplayAffinity(window, out uint affinity) && affinity != 0))
            throw new InvalidOperationException("I can't read this window safely.");

        token.ThrowIfCancellationRequested();
        if (Desktop.Foreground() != window || !GetWindowRect(window, out var rect)
            || rect.Right <= rect.Left || rect.Bottom <= rect.Top)
            throw new InvalidOperationException(Stale);
        return new Rect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
    }

    internal static Rect? Recognize(Rect frame, string phrase, Action<IntPtr> draw, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(phrase) || phrase.Length > 120)
            throw new InvalidOperationException("Give me a short phrase to point to.");
        if (frame.Width < 1 || frame.Height < 1 || frame.Width * frame.Height > 16_777_216
            || Math.Max(frame.Width, frame.Height) > OcrEngine.MaxImageDimension)
            throw new InvalidOperationException("Resize the window to search for text.");

        var engine = CreateEngine()
            ?? throw new InvalidOperationException("Install Windows text recognition for your language.");
        using var bitmap = Paint((int)frame.Width, (int)frame.Height, draw, token);
        token.ThrowIfCancellationRequested();
        var scan = engine.RecognizeAsync(bitmap).AsTask(token).GetAwaiter().GetResult();
        token.ThrowIfCancellationRequested();
        var words = phrase.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Rect? match = null;
        foreach (var line in scan.Lines)
        {
            token.ThrowIfCancellationRequested();
            var source = line.Words;
            int lastStart = source.Count - words.Length;
            for (int i = 0; i <= lastStart; i++)
            {
                Rect bounds = Rect.Empty;
                int j = 0;
                for (; j < words.Length; j++)
                {
                    var word = source[i + j];
                    if (!string.Equals(word.Text, words[j], StringComparison.OrdinalIgnoreCase)) break;
                    var box = word.BoundingRect;
                    bounds.Union(new Rect(box.X, box.Y, box.Width, box.Height));
                }
                if (j != words.Length) continue;
                if (match != null)
                    throw new InvalidOperationException("I found that text more than once. Try a longer phrase.");
                match = bounds;
            }
        }
        if (match is not Rect result) return null;
        if (scan.TextAngle is double angle && angle != 0)
        {
            var transform = System.Windows.Media.Matrix.Identity;
            transform.RotateAt(angle, frame.Width / 2, frame.Height / 2);
            result.Transform(transform);
        }
        // Both GetWindowRect (PerMonitorV2) and the unscaled image use physical pixels.
        result.Offset(frame.Left, frame.Top);
        return frame.Contains(result) ? result : null;
    }

    internal static OcrEngine? CreateEngine()
    {
        if (OcrEngine.TryCreateFromUserProfileLanguages() is { } preferred) return preferred;
        foreach (var language in OcrEngine.AvailableRecognizerLanguages)
            if (OcrEngine.TryCreateFromLanguage(language) is { } installed) return installed;
        return null;
    }

    private static SoftwareBitmap Paint(int width, int height, Action<IntPtr> draw, CancellationToken token)
    {
        byte[] pixels = new byte[checked(width * height * 4)];
        var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            using var image = new Bitmap(width, height, width * 4, PixelFormat.Format32bppRgb, pin.AddrOfPinnedObject());
            using var graphics = Graphics.FromImage(image);
            IntPtr dc = graphics.GetHdc();
            try { draw(dc); }
            finally { graphics.ReleaseHdc(dc); }
            token.ThrowIfCancellationRequested();
            return SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Bgra8,
                width, height, BitmapAlphaMode.Ignore);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pixels);
            pin.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out WindowRect rect);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
}
