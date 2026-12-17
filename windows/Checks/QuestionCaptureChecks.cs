using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;

namespace Clicky;

internal static class QuestionCaptureChecks
{
    // This check never opens a capture session or reads the user's display.
    internal static async Task RunAsync()
    {
        var own = new Destination(1, Environment.ProcessId, "Glide");
        if (QuestionCapture.IsCurrent(default) || QuestionCapture.IsCurrent(own, 1))
            throw new Exception("A missing or local window qualified for capture.");
        var browser = new Destination(1, 27, "msedge");
        var game = new Destination(1, 27, "Wow");
        foreach (string title in new[] { "", "News – InPrivate", "Guide - Incognito", "Nyheter - Inkognito",
            "Privat nettlesing", "Gjest", "Google Password Manager", "Passordbehandling" })
            if (QuestionCapture.AllowTitle(browser, title))
                throw new Exception("A private browser caption passed capture checks.");
        if (QuestionCapture.AllowTitle(game, "Credential Manager") || QuestionCapture.AllowTitle(game, "Bitwarden") ||
            !QuestionCapture.AllowTitle(browser, "Quest guide - Microsoft Edge") ||
            !QuestionCapture.AllowTitle(game, "World of Warcraft"))
            throw new Exception("Unexpected sensitive-window classification.");
        try
        {
            await QuestionCapture.CaptureAsync(own, default);
            throw new Exception("The companion captured itself.");
        }
        catch (InvalidOperationException) { }
        try
        {
            await QuestionCapture.CaptureAsync(default, new CancellationToken(true));
            throw new Exception("Capture ignored cancellation.");
        }
        catch (OperationCanceledException) { }
        foreach (var (width, height) in new[] { (0, 20), (320, 0), (int.MaxValue, 10), (8192, 8192) })
        {
            try
            {
                QuestionCapture.CheckSize(width, height);
                throw new Exception("Capture accepted invalid frame dimensions.");
            }
            catch (InvalidOperationException) { }
        }
        await Task.Run(async () =>
        {
            byte[] dark = new byte[640 * 360 * 4];
            for (int i = 3; i < dark.Length; i += 4) dark[i] = 255;
            // A protected black interior with chrome must not count as useful content.
            Array.Fill(dark, (byte)255, 0, 640 * 30 * 4);
            await RejectAsync(dark);
            new Random(6).NextBytes(dark);
            for (int i = 3; i < dark.Length; i += 4) dark[i] = 0;
            await RejectAsync(dark);
            await RoundTripAsync(640, 360);
            await RoundTripAsync(3840, 2160);
        });
        Console.WriteLine("Window-only capture guards, blank-frame rejection and synthetic JPEG limits passed.");
    }

    private static SoftwareBitmap BitmapOf(byte[] pixels, int width, int height) =>
        SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Bgra8,
            width, height, BitmapAlphaMode.Straight);

    private static async Task RejectAsync(byte[] pixels)
    {
        using var bitmap = BitmapOf(pixels, 640, 360);
        try
        {
            await QuestionCapture.EncodeAsync(bitmap, default);
            throw new Exception("A blank or transparent surface was encoded.");
        }
        catch (InvalidOperationException) { }
    }

    private static async Task RoundTripAsync(int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        if (width <= 640)
        {
            // Equal peak brightness does not mean a blank surface.
            for (int i = 0; i < pixels.Length; i += 4) pixels[i + (i < pixels.Length / 2 ? 0 : 2)] = 255;
        }
        else new Random(42).NextBytes(pixels);
        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        using var bitmap = BitmapOf(pixels, width, height);
        byte[] bytes = await QuestionCapture.EncodeAsync(bitmap, default);
        new QuestionImage(bytes, "Synthetic app").Validate();
        using var stream = new MemoryStream(bytes);
        using var decoded = new Bitmap(stream);
        bool expectedWidth = width <= 2560 ? decoded.Width == width : decoded.Width is 2560 or 1920 or 1280;
        if (!expectedWidth || decoded.Height * width != decoded.Width * height)
            throw new Exception("The window image was cropped, distorted or unexpectedly enlarged.");
    }
}
