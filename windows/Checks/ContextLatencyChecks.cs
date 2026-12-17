using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class ContextLatencyChecks
{
    internal static async Task RunAsync()
    {
        CheckWorkspace();
        await CheckBackgroundReads();
        await CheckExplicitReads();
    }

    private static void CheckWorkspace()
    {
        var workspace = new WindowContext.WorkspaceMatch();
        if (workspace.Observe("https://chat.example.org/team/channels/general") || workspace.Identity != null ||
            !workspace.Observe("https://CHAT.example.org/team/messages/@alex") ||
            !workspace.Observe("https://chat.example.org/team/messages/@jamie") ||
            workspace.Identity != "https://chat.example.org/team")
            throw new Exception("Expected only the common server and team of valid DM links.");
        foreach (string conflicting in new[] { "https://chat.example.org/other/messages/@alex",
            "https://other.example.org/team/messages/@alex", "https://chat.example.org/team/messages/@alex?other",
            "https://user@chat.example.org/team/messages/@alex", "" })
        {
            var mixed = new WindowContext.WorkspaceMatch();
            mixed.Observe("https://chat.example.org/team/messages/@alex");
            mixed.Observe(conflicting);
            mixed.Observe("https://chat.example.org/team/messages/@alex");
            if (mixed.Identity != null) throw new Exception("An ambiguous workspace was trusted.");
        }
        workspace.Incomplete();
        if (workspace.Identity != null) throw new Exception("A partial scan yielded a trusted workspace.");
    }

    private static async Task CheckBackgroundReads()
    {
        var first = new Destination(1, 10, "Stalled");
        var second = new Destination(2, 11, "Also stalled");
        var healthy = new Destination(3, 12, "Editor");
        var latest = new Destination(4, 13, "Latest");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        int reads = 0;
        using var context = new WindowContext(_ => true, target =>
        {
            Interlocked.Increment(ref reads);
            if (target == first || target == second)
            {
                (target == first ? started : bothStarted).TrySetResult();
                release.Wait(TimeSpan.FromSeconds(8));
            }
            return new(target, [new("Search", "button"), new("Search results", "button")], []);
        });
        try
        {
            context.Observe(first);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var expired = await context.GetAsync(first, default);
            await Task.Delay(30);
            if (expired.Controls.Length != 0 || !context.GetAsync(first, default).IsCompletedSuccessfully)
                throw new Exception("A stalled lookup received a fresh timeout.");

            long before = Stopwatch.GetTimestamp();
            var response = await context.GetAsync(healthy, default);
            if (response.Find("the Search button") is not ["Search"] || reads != 2)
                throw new Exception("An unrelated stalled provider blocked the healthy window.");
            Console.WriteLine($"Window context with one blocked provider, synthetic {Stopwatch.GetElapsedTime(before).TotalMilliseconds:F2} ms.");

            context.Observe(second);
            await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            for (int index = 0; index < 100; index++)
                context.Observe(new Destination(100 + index, 100 + index, "Skipped"));
            var saturated = context.GetAsync(latest, default);
            if (!saturated.IsCompletedSuccessfully || (await saturated).Controls.Length != 0 || reads != 3)
                throw new Exception("Busy readers must refuse extra work without blocking.");
        }
        finally { release.Set(); }

        for (int retry = 0; retry < 100 && context.Peek(latest) == null; retry++) await Task.Delay(10);
        if (context.Peek(latest) == null || reads != 4 || context.Peek(first) != null || context.Peek(second) != null)
            throw new Exception("Only the latest window should refresh after stalled providers return.");
    }

    private static async Task CheckExplicitReads()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var waiting = Desktop.ReadAsync(10, _ =>
        {
            started.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(8));
            return false;
        }, stop.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            stop.Cancel();
            try { await waiting; throw new Exception("Cancellation was ignored."); }
            catch (OperationCanceledException) { }
            try
            {
                await Desktop.ReadAsync(10, _ => true, default);
                throw new Exception("A cancelled native reader was started again before it returned.");
            }
            catch (InvalidOperationException) { }
            if (!await Desktop.ReadAsync(11, _ => true, default))
                throw new Exception("A different window should remain available.");
        }
        finally { release.Set(); }
    }
}
