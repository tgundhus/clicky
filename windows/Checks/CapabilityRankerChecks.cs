using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class CapabilityRankerChecks
{
    internal static async Task RunAsync()
    {
        using var model = new IntentModel();
        if (await CapabilityRanker.ChooseAsync(model, "Pull up my agenda", "Outlook", ["mail", "calendar"], default) != null)
            throw new Exception("A cold ranker should return without waiting for Veya.");
        if (!ModelInstaller.VeyaInstalled)
        {
            Console.WriteLine("Capability checks skipped. Install Veya first.");
            return;
        }
        await model.WarmAsync();
        await RunAsync(model);
    }

    internal static async Task RunAsync(IntentModel model)
    {
        string[] both = ["mail", "calendar"];
        Task<string?> Rank(string text, string[] views) =>
            CapabilityRanker.ChooseAsync(model, text, "Outlook", views, default);

        model.ClearScreenRanks();
        const string mail = "Bring up my correspondence";
        const string calendar = "Pull up my agenda";
        foreach (string[] views in new string[][] { [], ["mail", "mail"], ["calendar", "files"], ["Mail"] })
            if (await Rank(mail, views) != null) throw new Exception("Invalid view bindings reached Veya.");
        foreach (string text in new[] { "Don't pull up my agenda", "Reply to my email", "Delete my meetings",
            "Bring up my correspondence and check my schedule", "Show my password", "How do I open my email?",
            "Open settings.\nPull up my agenda", "Go to my inbox then pay", "Open my mail for someone@example.org" })
            if (await Rank(text, both) != null) throw new Exception("An unsafe request received a navigation suggestion.");
        if (model.CachedScreenRanks != 0) throw new Exception("An ineligible request triggered model inference.");

        var watch = Stopwatch.StartNew();
        foreach (var (text, expected) in new[] {
            (mail, "mail"), ("Show me my latest correspondence", "mail"),
            (calendar, "calendar"), ("Show me my meetings", "calendar")
        })
        {
            if (await Rank(text, both) != expected)
                throw new Exception("Veya missed a view paraphrase: " + text);
            if (await Rank(text, ["calendar", "mail"]) != expected || await Rank(text, [expected]) != expected ||
                await Rank(text, [expected == "mail" ? "calendar" : "mail"]) != null)
                throw new Exception("A missing or reordered view redirected a navigation suggestion.");
        }
        if (model.CachedScreenRanks != 4 ||
            await Rank("Can you bring up my correspondence?", both) != "mail" || model.CachedScreenRanks != 4)
            throw new Exception("A repeated view request missed the Veya cache.");
        double elapsed = watch.Elapsed.TotalMilliseconds;
        if (await Rank("Open settings", both) != null || await Rank("Go to the weather", both) != null)
            throw new Exception("Veya failed to abstain on an unrelated app request.");
        try
        {
            await CapabilityRanker.ChooseAsync(model, mail, "Outlook", both, new CancellationToken(true));
            throw new Exception("A cancelled request returned a cached view.");
        }
        catch (OperationCanceledException) { }
        model.ClearScreenRanks();
        Console.WriteLine($"Veya resolved four mail and calendar paraphrases in {elapsed:F1} ms total, including repeat and missing-view checks.");
    }
}
