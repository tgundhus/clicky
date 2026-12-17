using System;
using System.Drawing;
using System.Drawing.Text;
using System.Threading;
using System.Threading.Tasks;
using Rect = System.Windows.Rect;

namespace Clicky;

internal static class VisualLocatorChecks
{
    internal static Task RunAsync() => Task.Run(async () =>
    {
        try
        {
            await VisualLocator.FindAsync(default, "Search", new CancellationToken(true));
            throw new Exception("A cancelled visual lookup proceeded.");
        }
        catch (OperationCanceledException) { }

        try
        {
            await VisualLocator.FindAsync(default, "Search", default);
            throw new Exception("A missing target proceeded to visual lookup.");
        }
        catch (InvalidOperationException) { }

        try
        {
            VisualLocator.Recognize(new Rect(0, 0, 10000, 8000), "Search",
                _ => throw new Exception("An oversized window reached capture."), default);
            throw new Exception("Visual lookup accepted an oversized window.");
        }
        catch (InvalidOperationException) { }

        if (VisualLocator.CreateEngine() == null)
        {
            Console.WriteLine("Skipping synthetic visual lookup. No Windows OCR language is installed.");
            return;
        }

        using var stop = new CancellationTokenSource();
        try
        {
            VisualLocator.Recognize(new Rect(0, 0, 128, 128), "Search", _ => stop.Cancel(), stop.Token);
            throw new Exception("Visual lookup ignored cancellation during painting.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        Rect? Read(string phrase, int scale = 1, bool duplicate = false)
        {
            var frame = new Rect(-1400, 50, 640 * scale, 160 * scale);
            return VisualLocator.Recognize(frame, phrase, dc =>
            {
                using var graphics = Graphics.FromHdc(dc);
                graphics.Clear(Color.White);
                graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                using var font = new Font("Segoe UI", 30 * scale, GraphicsUnit.Pixel);
                graphics.DrawString("Find my search", font, Brushes.Black, 40 * scale, 28 * scale);
                if (duplicate) graphics.DrawString("Find my search", font, Brushes.Black, 40 * scale, 90 * scale);
            }, default);
        }

        foreach (int scale in new[] { 1, 2 })
        {
            if (Read("MY  search", scale) is not Rect match
                || !match.Contains(-1400 + 155 * scale, 50 + 48 * scale)
                || match.Contains(-1400 + 65 * scale, 50 + 48 * scale)
                || match.Width < 100 * scale || match.Height > 50 * scale)
                throw new Exception("Visual lookup missed a phrase or used the wrong monitor coordinates.");
        }
        if (Read("ear") != null || Read("Find search") != null)
            throw new Exception("Visual lookup returned an incomplete phrase.");
        try
        {
            Read("my search", duplicate: true);
            throw new Exception("Visual lookup accepted ambiguous text.");
        }
        catch (InvalidOperationException error) when (error.Message.Contains("more than once")) { }
    });
}
