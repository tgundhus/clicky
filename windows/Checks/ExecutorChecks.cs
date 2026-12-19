using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Clicky;

internal static class ExecutorChecks
{
    public static async Task RunAsync()
    {
        using var engine = new Executor();
        var start = Stopwatch.GetTimestamp();
        await engine.PingAsync(default);
        Console.WriteLine($"Rust engine verification, startup and first reply {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms.");
        try
        {
            await engine.PingAsync(new CancellationToken(true));
            throw new Exception("A cancelled request proceeded.");
        }
        catch (OperationCanceledException) { }
        // Real subprocess, synthetic targets. No valid action is issued to the desktop.
        await Reject(engine.WebsiteAsync("file:///example.exe", default), true);
        await Reject(engine.WebsiteAsync("https://example.org@localhost/", default), true);
        await Reject(engine.BuiltinAsync("cmd", default), true);
        foreach (string rejected in new[] { " ", "x\ny", "\u202etext", "a\0b", new string('x', 401) })
        {
            if (Executor.ValidNotepadText(rejected)) throw new Exception("Invalid note passed preflight.");
            await Reject(engine.NotepadAsync(default, rejected, default), true);
        }
        if (!Executor.ValidNotepadText("Hei 👋") || Executor.ValidNotepadText("\ud800"))
            throw new Exception("Unexpected Unicode note validation.");
        await Reject(engine.NotepadAsync(default, "Synthetic note", default));
        await Reject(engine.FavoriteAsync(new AppShortcut("Example", @"C:\Fake\Example.exe", "bad"), default), true);
        await Reject(engine.InstalledAsync(new("Example", "Test", "", @"C:\Fake\Example.exe", "--arbitrary"), default), true);
        foreach (string action in Commands.Labels.Keys)
            await Reject(engine.ShortcutAsync(default, action, default));
        await Reject(engine.PreviewAsync(default, "Delete\n", new Rect(1, 1, 10, 10), default), true);
        await Reject(engine.ClickAsync(default, 1, default));
        await Reject(engine.RestoreOutlookAsync(default));
        await Reject(engine.ReturnOutlookAsync(default, 1));
        await Reject(engine.PrepareDraftAsync(default, new MattermostRequest("Ava Example", "/command"), null, default), true);
        await Reject(engine.PrepareDraftAsync(default, new MattermostRequest("Ava Example", "How are you?"), null, default));
        var preview = Executor.ParsePreview(1, "https://chat.example.org/team\n@ava_example");
        if (preview.Handle != "@ava_example" || preview.Workspace != "https://chat.example.org/team")
            throw new Exception("Wrong draft identity.");
        await Reject(engine.PlaceDraftAsync(default, preview, "How are you?", default));
        await Reject(engine.SubmitDraftAsync(default, preview, "How are you?", default));
        foreach (string invalid in new[] { "", "https://chat.example.org/team\n@ava\n@another", "file:///x\n@user",
            "https://chat.example.org/team\n#channel" })
        {
            try { Executor.ParsePreview(2, invalid); throw new Exception("Invalid preview accepted."); }
            catch (InvalidOperationException) { }
        }
        try
        {
            await engine.ShortcutAsync(default, "unsupported_action", default);
            throw new Exception("Unsupported shortcut was accepted.");
        }
        catch (InvalidOperationException error) when (error.InnerException is System.IO.IOException) { }
        // Malformed commands close the pipe. A separate request should get a new worker.
        await engine.PingAsync(default);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => engine.PingAsync(default)));
        await Measure(engine);
    }

    private static async Task Measure(Executor engine)
    {
        var latencies = new double[500];
        for (int index = 0; index < latencies.Length; index++)
        {
            long start = Stopwatch.GetTimestamp();
            await engine.PingAsync(default).ConfigureAwait(false);
            latencies[index] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        Array.Sort(latencies);
        Console.WriteLine($"Warm Rust IPC ping median {latencies[250]:F3} / p95 {latencies[474]:F3} ms.");
    }

    private static async Task Reject(Task task, bool denied = false)
    {
        try { await task; }
        catch (Executor.DeniedException) when (denied) { return; }
        catch (InvalidOperationException error) when (!denied && error.Message.StartsWith("The app or control changed")) { return; }
        throw new Exception("The executor accepted an invalid action.");
    }
}
