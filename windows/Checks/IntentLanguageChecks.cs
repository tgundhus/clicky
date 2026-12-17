using System;
using System.Threading.Tasks;

namespace Clicky;

internal static class IntentLanguageChecks
{
    private static readonly string[] Chat = ["Open Chat", "Search chats", "Open the calendar", "Start a meeting"];
    private static readonly string[] Studio = ["Focus the Harvest filter field", "Switch to the Warehouse view tab",
        "Focus the Inventory code field", "Expand Reports", "Collapse Settings", "Point to Help"];
    private static readonly string[] Picker = ["Open person chooser for a new direct message"];
    private static readonly string[] People = ["Focus the people search box"];
    private static readonly (string Norwegian, string English, string App, string[] Choices, int Expected)[] Examples =
    [
        ("åpne chat", "open chat", "Microsoft Teams", Chat, 0),
        ("søk i chat", "search chats", "Microsoft Teams", Chat, 1),
        ("åpne kalenderen", "open the calendar", "Microsoft Teams", Chat, 2),
        ("åpne personvelger", "open the person chooser", "Mattermost", Picker, 0),
        ("åpne en ny direktemelding", "open a new direct message", "Mattermost", Picker, 0),
        ("sett markøren i personsøk", "put the cursor in the people search box", "Mattermost", People, 0),
        ("fokuser på personsøk", "focus the people search box", "Mattermost", People, 0),
        ("fokuser på inventory code", "focus the inventory code", "Studio", Studio, 2),
        ("bytt til warehouse view", "switch to warehouse view", "Studio", Studio, 1),
        ("utvid reports", "expand reports", "Studio", Studio, 3),
        ("lukk settings", "collapse settings", "Studio", Studio, 4),
        ("pek på help", "point to help", "Studio", Studio, 5)
    ];

    internal static void Run()
    {
        foreach (var (norwegian, english, app, _, _) in Examples)
        {
            string? request = IntentLanguage.ForScreen(norwegian, app);
            if (request == null || request != IntentLanguage.ForScreen(english, app))
                throw new Exception($"Different checkpoint prompts for {norwegian} and {english}.");
        }
        if (IntentLanguage.ForScreen("Bytt til Åse Nord-Øst", "Studio") != "Switch to Åse Nord-Øst" ||
            IntentLanguage.ForScreen("Søk etter Finn Åpne", "Studio") != "Search for Finn Åpne" ||
            IntentLanguage.ForScreen("Åpne chat Arkiv", "Studio") != "Open chat Arkiv" ||
            IntentLanguage.ForScreen("åpne personvelger", "Studio") != "Open personvelger")
            throw new Exception("Translation changed the requested name or applied another app’s terminology.");

        foreach (string goal in new[] { "", " åpne chat", "åpne chat ", "åpne\0chat", "åpne\u200b chat",
            "åpne chat og send en melding", "open chat and send a message", "åpne chat og kalenderen",
            "ikke åpne chat", "do not open chat", "slett chat", "delete chat", "open chat with Alex",
            "åpne chat med Alex", "fokuser på passord", "fokuser på " + new string('x', 600) })
            if (IntentLanguage.ForScreen(goal, "Microsoft Teams") != null)
                throw new Exception("An unsafe or invalid request reached the screen classifier.");
    }

    internal static async Task CheckLiteralAsync()
    {
        var local = new LocalScreenChoice((_, _, _, _) => throw new Exception("Literal label sent to Veya."), []);
        var help = new ScreenNode("Help", "button", "42.1", new(120, 120, 100, 32), "ready", "point");
        foreach (string goal in new[] { "point to help", "pek på help" })
        {
            if (await local.ChooseAsync(goal, "Studio", [help], default) != help ||
                await local.ChooseAsync(goal, "Studio", [help, help with { RuntimeId = "42.2" }], default) != null)
                throw new Exception("Literal pointing lost an exact match or accepted an ambiguous one.");
        }
    }

    internal static async Task RunAsync(IntentModel model)
    {
        model.ClearScreenRanks();
        int recognized = 0;
        foreach (var (norwegian, english, app, choices, expected) in Examples)
        {
            var rank = await model.RankScreenAsync(norwegian, app, choices, default);
            if (rank != await model.RankScreenAsync(english, app, choices, default) ||
                rank != null && rank.Value.Index != expected)
                throw new Exception($"Inconsistent bilingual screen rank for {norwegian}.");
            if (rank != null) recognized++;
            else Console.WriteLine($"Veya abstained on the synthetic pair “{norwegian}” / “{english}”.");
        }
        if (recognized < 11 || model.CachedScreenRanks != Examples.Length)
            throw new Exception("Bilingual screen ranking lost coverage or cached duplicate requests.");
        foreach (string goal in new[] { "ikke åpne chat", "do not open chat", "åpne chat og send en melding",
            "open chat and send a message", "slett chat", "delete chat", "sammenlign priser", "compare prices" })
            if (await model.RankScreenAsync(goal, "Microsoft Teams", Chat, default) != null)
                throw new Exception("A negative example received a chat suggestion.");
        model.ClearScreenRanks();
        if (model.CachedScreenRanks != 0) throw new Exception("Screen language cache survived a clear.");
        Console.WriteLine($"Veya recognized {recognized}/{Examples.Length} bilingual navigation pairs and abstained on 8 negative requests.");
    }
}
