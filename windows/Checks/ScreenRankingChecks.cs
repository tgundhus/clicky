using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class ScreenRankingChecks
{
    internal static async Task RunAsync(IntentModel model)
    {
        string[] choices = ["Focus the Harvest filter field", "Switch to the Warehouse view tab", "Focus the Inventory code field"];
        const string request = "focus the inventory code";
        using var cold = new IntentModel();
        if (await cold.RankScreenAsync(request, "Studio", choices, default) != null)
            throw new Exception("An unloaded model returned a screen suggestion.");

        var timer = Stopwatch.StartNew();
        var selection = await model.RankScreenAsync(request, "Studio", choices, default);
        double first = timer.Elapsed.TotalMilliseconds;
        if (selection is not { Index: 2, Confidence: >= 0.85 and <= 1 })
            throw new Exception("Veya did not recognize the inventory field.");
        timer.Restart();
        for (int index = 0; index < 100; index++)
            if (await model.RankScreenAsync(request, "Studio", choices, default) != selection)
                throw new Exception("A cached screen suggestion changed.");
        double cached = timer.Elapsed.TotalMilliseconds / 100;

        Array.Reverse(choices);
        if (await model.RankScreenAsync(request, "Studio", choices, default) is not { Index: 0 } ||
            await model.RankScreenAsync("Focus the harvest filter field", "Studio", choices, default) is not { Index: 2 })
            throw new Exception("A screen suggestion survived reordered options or a changed request.");
        if (await model.RankScreenAsync("Compare prices", "Studio", choices, default) != null ||
            await model.RankScreenAsync(request, "Studio", [choices[0], choices[0]], default) != null ||
            await model.RankScreenAsync(request, "Studio", [], default) != null ||
            await model.RankScreenAsync(request, "Studio", Enumerable.Range(0, 10).Select(i => $"Tab {i}").ToArray(), default) != null ||
            await model.RankScreenAsync("invalid\0key", "Studio", choices, default) != null)
            throw new Exception("An unrelated or ambiguous screen request returned a suggestion.");
        try
        {
            await model.RankScreenAsync(request, "Studio", choices, new CancellationToken(true));
            throw new Exception("A cancelled request returned a cached screen suggestion.");
        }
        catch (OperationCanceledException) { }

        string[] picker = ["Open person chooser for a new direct message"];
        if (await model.RankScreenAsync("bring up the person chooser for starting a private conversation",
                "Mattermost", picker, default) is not { Index: 0 } ||
            await model.RankScreenAsync("open channel files", "Mattermost", picker, default) != null ||
            await model.RankScreenAsync("put the cursor in the people search box",
                "Mattermost", ["Focus the people search box"], default) is not { Index: 0 })
            throw new Exception("Veya failed to distinguish the Mattermost people picker and other requests.");
        model.ClearScreenRanks();
        Console.WriteLine($"Veya screen ranking passed. First {first:F1} ms, mean of 100 cache hits {cached:F4} ms.");
    }
}
