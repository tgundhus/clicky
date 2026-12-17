using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;

namespace Clicky;

internal static class LocalPhraseChecks
{
    // Independent requests, including punctuation normally supplied by transcription.
    private static readonly (string Text, string Action)[] Shortcuts =
    [
        ("Could you go back?", "back"),
        ("Hey Glide, take me back a page, please.", "back"),
        ("Go back to the previous page.", "back"),
        ("Kan du gå én side tilbake, takk?", "back"),
        ("Gå tilbake til forrige side.", "back"),
        ("Please go forward.", "forward"),
        ("Go forward a page for me.", "forward"),
        ("Gå fram en side, er du snill.", "forward"),
        ("Kan du gå én side frem?", "forward"),
        ("Open a new tab, please!", "new_tab"),
        ("Could you open a new browser tab for me?", "new_tab"),
        ("Hei Glide, åpne en ny fane.", "new_tab"),
        ("Kan du lage en ny fane?", "new_tab"),
        ("Please move to the next tab.", "next_tab"),
        ("Go to next tab, thanks.", "next_tab"),
        ("Could you switch to the next browser tab?", "next_tab"),
        ("Gå til den neste fanen.", "next_tab"),
        ("Kunne du bytte til neste fane takk?", "next_tab"),
        ("Please take me to the previous tab.", "previous_tab"),
        ("Switch to the tab on the left.", "previous_tab"),
        ("Kan du gå til den forrige fanen?", "previous_tab"),
        ("Bytt til forrige fane!", "previous_tab"),
        ("Zoom in a little, please.", "zoom_in"),
        ("Make this page larger.", "zoom_in"),
        ("Vil du zoome litt inn?", "zoom_in"),
        ("Kan du gjøre siden større?", "zoom_in"),
        ("Zoom   out a bit.", "zoom_out"),
        ("Can you make this page smaller please?", "zoom_out"),
        ("Zoom litt ut, takk.", "zoom_out"),
        ("Kunne du zoome ut litt?", "zoom_out"),
        ("Scroll down a little bit.", "scroll_down"),
        ("Could you scroll down the page?", "scroll_down"),
        ("Rull litt nedover.", "scroll_down"),
        ("Kan du skrolle litt ned?", "scroll_down"),
        ("Scroll up a little, thanks.", "scroll_up"),
        ("Scroll the page up!", "scroll_up"),
        ("Kan du bla litt opp?", "scroll_up"),
        ("Vær så snill å rulle opp.", "scroll_up"),
        ("Please refresh this page!", "reload"),
        ("Reload the current tab.", "reload"),
        ("Last siden på nytt.", "reload"),
        ("Kan du oppdatere nettsiden?", "reload"),
        ("Find on this page, please.", "find"),
        ("Open the find bar.", "find"),
        ("Kan du søke på siden?", "find"),
        ("Søk på denne siden.", "find")
    ];

    private static readonly string[] Blocked =
    [
        "Please don’t go back a page.", "Never switch to the tab on the left.", "No, scroll up a little.",
        "Could you not go forward?", "Kan du la være å zoome inn?", "Ikke rull litt nedover!",
        "Vennligst ikke åpne en ny fane.", "Gå aldri tilbake til forrige side.",
        "Go back a page, then zoom in.", "Go forward a page; refresh this page.",
        "Rull litt nedover og last siden på nytt.", "Zoom inn eller gå tilbake.",
        "Next tab. Scroll up.", "Zoom in twice.", "Open a new browser tab and go back.",
        "Go back to the previous page if it is safe.", "Søk på siden og gå tilbake.",
        "Scroll down a little, my password is demo.", "Go back a page for test@example.org",
        "Find on this page: sk-synthetic", "Zoom ut, passordet er test", "Søk på siden etter min API-nøkkel",
        "Refresh this page with the API_KEY=demo", "Go forward with my private key",
        "Type “go back a page”", "Skriv «åpne en ny fane»", "Send Ada a message saying zoom out."
    ];

    internal static async Task RunAsync()
    {
        int predictions = 0, appChecks = 0, blockedAppChecks = 0;
        var commands = new Commands((_, _) =>
        {
            predictions++;
            return Task.FromResult<string?>("next_tab");
        });
        var failures = new List<string>();
        int matched = 0, held = 0;
        foreach (var (text, action) in Shortcuts)
        {
            var decision = await commands.DecideAsync(text, "msedge", default, (_, _) =>
            {
                appChecks++;
                return Task.FromResult(false);
            });
            if (decision == new Decision(Route.Local, action) &&
                Commands.ImmediateShortcut(text, composing: false) == action &&
                Commands.ImmediateShortcut(text, composing: true) == null) matched++;
            else failures.Add(text);
        }
        int positivePredictions = predictions;
        foreach (var text in Blocked)
        {
            var decision = await commands.DecideAsync(text, "msedge", default, (_, _) =>
            {
                blockedAppChecks++;
                return Task.FromResult(false);
            });
            if (decision.Route == Route.Hold && Commands.ImmediateShortcut(text, composing: false) == null) held++;
            else failures.Add(text);
        }
        int blockedPredictions = predictions - positivePredictions;

        var elapsed = new double[Shortcuts.Length * 200];
        for (int index = 0; index < elapsed.Length; index++)
        {
            string text = Shortcuts[index % Shortcuts.Length].Text;
            long start = Stopwatch.GetTimestamp();
            await commands.DecideAsync(text, "msedge", default);
            elapsed[index] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        }
        Array.Sort(elapsed);
        Console.WriteLine($"Local phrases {matched}/{Shortcuts.Length}, held {held}/{Blocked.Length}, " +
            $"app checks {appChecks} positive / {blockedAppChecks} blocked, " +
            $"simulated predictions {positivePredictions} positive / {blockedPredictions} blocked. " +
            $"Shortcut routing median {elapsed[elapsed.Length / 2]:F2} / p95 {elapsed[elapsed.Length * 95 / 100 - 1]:F2} µs.");
        if (failures.Count != 0 || appChecks + blockedAppChecks != 0 || positivePredictions + blockedPredictions != 0)
            throw new Exception("Unexpected command routing or fallback. " + string.Join(" | ", failures));

        foreach (string text in new[] { "Open work@example.no", "Åpne jobb krøllalfa example punktum no" })
        {
            var mailbox = await commands.DecideAsync(text, "msedge", default, (_, _) => Task.FromResult(true));
            if (mailbox.Route != Route.Handled) throw new Exception("The local mailbox route was blocked.");
        }
        foreach (string text in new[] { "Open a new tab with password demo", "Please type go back a page",
            "Open test@example.org then scroll up", "Hey Glide, skriv zoom inn" })
        {
            commands.Remember("msedge", text, "back");
            var result = await commands.DecideAsync(text, "msedge", default, (_, _) => Task.FromResult(true));
            if (result.Route != Route.Hold) throw new Exception("A sensitive request reached an app or remembered shortcut.");
        }
    }
}
