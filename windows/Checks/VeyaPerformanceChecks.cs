using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class VeyaPerformanceChecks
{
    internal static async Task RunAsync(IntentModel model)
    {
        const string cached = "Can you scroll lower?";
        const string abstain = "Compare these two offers";
        const string fresh = "Take me to the tab directly to my right please";
        string? expected = await model.SuggestAsync(cached, default);
        if (expected != "scroll_down" || await model.SuggestAsync(abstain, default) != null)
            throw new Exception("Unexpected Veya baseline for the concurrent cache check.");

        using var stop = new CancellationTokenSource();
        var pending = model.SuggestAsync(fresh, stop.Token);
        var hit = model.SuggestAsync(cached, default);
        var cachedAbstention = model.SuggestAsync(abstain, default);
        if (!hit.IsCompletedSuccessfully || !cachedAbstention.IsCompletedSuccessfully ||
            await hit != expected || await cachedAbstention != null)
            throw new Exception("A cached Veya suggestion or abstention queued behind another inference.");

        var watch = Stopwatch.StartNew();
        stop.Cancel();
        try { await pending; } // A fast prediction may have finished before cancellation.
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            Console.WriteLine($"Veya cancellation returned in {watch.Elapsed.TotalMilliseconds:F2} ms.");
        }

        // Both requests must still work as the cancelled native call drains.
        var first = model.SuggestAsync(fresh, default);
        var second = model.SuggestAsync(fresh, default);
        if (await first != await second) throw new Exception("Concurrent Veya suggestions disagreed.");
    }
}
