using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class ModelChecks
{
    public static async Task RunAsync()
    {
        using var model = new IntentModel();
        await ExpectFailureAsync(model, "Model has not been warmed yet");
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await model.WarmAsync();
        }
        catch (FileNotFoundException exception) when (exception.Message.Contains("setup-veya.ps1"))
        {
            Console.WriteLine("Veya checks skipped. Run windows/setup-veya.ps1 first.");
            return;
        }
        if (!model.Ready) throw new Exception("Veya did not become ready.");
        Console.WriteLine($"Veya load and first prediction {stopwatch.Elapsed.TotalMilliseconds:F1} ms.");
        await ScreenRankingChecks.RunAsync(model);
        await IntentLanguageChecks.RunAsync(model);
        await ScreenPlanChecks.CheckLocalModelAsync(model);
        await CapabilityRankerChecks.RunAsync(model);

        const string request = "Can you scroll lower?";
        string[] examples =
        [
            request, "Move a little further down the page", "Go up a bit on this page",
            "Scroll toward the top please", "Take me to the tab immediately to the right",
            "Switch to the following tab", "Switch one tab to the left", "Show the preceding tab",
            "Make everything on the page bigger", "Increase the browser zoom",
            "Make everything on the page smaller", "Reduce the page magnification",
            "Take me back one page", "Return to the page I just left",
            "Go ahead one page in history", "Navigate forward again"
        ];
        var warm = new double[examples.Length];
        for (int index = 0; index < examples.Length; index++)
        {
            stopwatch.Restart();
            string? result = await model.SuggestAsync(examples[index], CancellationToken.None);
            warm[index] = stopwatch.Elapsed.TotalMilliseconds;
            if (examples[index] == request && result != "scroll_down")
                throw new Exception($"Unexpected Veya suggestion {result}.");
        }
        Array.Sort(warm);
        Console.WriteLine($"Veya warm median {(warm[7] + warm[8]) / 2:F1} ms across {warm.Length} phrases.");

        var timings = new double[1000];
        for (int index = 0; index < timings.Length; index++)
        {
            stopwatch.Restart();
            string? replay = await model.SuggestAsync(request, CancellationToken.None);
            timings[index] = stopwatch.Elapsed.TotalMilliseconds;
            if (replay != "scroll_down") throw new Exception("Inconsistent cached suggestion.");
        }
        Array.Sort(timings);
        Console.WriteLine($"Veya cached suggestion median {timings[500]:F4} ms.");

        try
        {
            await model.SuggestAsync(request, new CancellationToken(true));
            throw new Exception("Cancelled request returned a suggestion.");
        }
        catch (OperationCanceledException) { }

        if (await model.SuggestAsync("Compare these two offers", CancellationToken.None) != null)
            throw new Exception("Veya failed to abstain on an unrelated task.");
        await ExpectFailureAsync(model, "");
        await ExpectFailureAsync(model, new string('x', 601));
        await ExpectFailureAsync(model, new string('\u2603', 500)); // Exceeds the token budget.
        await VeyaPerformanceChecks.RunAsync(model);
    }

    private static async Task ExpectFailureAsync(IntentModel model, string request)
    {
        try
        {
            await model.SuggestAsync(request, CancellationToken.None);
            throw new Exception("Skipped or truncated inference was treated as an unknown request.");
        }
        catch (InvalidOperationException) { }
    }
}
