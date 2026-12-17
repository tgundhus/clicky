using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;

namespace Clicky;

internal static class CommandJourneyChecks
{
    internal static async Task RunAsync()
    {
        // Save each address twice so even an exact typed or dictated address opens a chooser.
        MailShortcut[] accounts =
        [
            new("Outlook", "work@example.org"), new("Gmail", "work@example.org"),
            new("Outlook", "shared.alpha+red@example.org"), new("Gmail", "shared.alpha+red@example.org"),
            new("Outlook", "family@example.org"), new("Gmail", "family@example.org")
        ];
        var settings = new Preferences(Mail: accounts, Context: false, Spoken: false, RememberAccounts: false);
        var bindings = new Shortcuts((_, _, _) => true, _ => { }, "", "");
        using var panel = new Companion(settings, bindings)
        {
            ShowActivated = false, ShowInTaskbar = false, Topmost = false, Opacity = 0, Left = -20000, Top = -20000
        };
        using var model = new IntentModel();
        int predictionRequests = 0;
        var commands = new Commands((text, token) =>
        {
            predictionRequests++;
            return model.SuggestIfReadyAsync(text, token);
        });

        // Never call Start. No desktop observation, app indexing, hotkeys or model loading.
        panel.Show();
        try
        {
            await Expect("Tell me a joke", Route.Unknown);
            if (predictionRequests != 1 || model.Ready || panel.Response.IsVisible)
                throw new Exception("The unloaded model should leave an unmatched question for the sharing preview.");
            await Expect("What is gravity?", Route.Unknown);
            foreach (string request in new[] { "switch to next tab", "switch to the next tab",
                "Could you please switch to the next tab?", "Bytt til neste fane", "Gå til neste fane.",
                "Kan du bytte til neste fane?" })
                await Expect(request, Route.Local, "next_tab");
            foreach (string request in new[] { "switch to previous tab", "switch to the previous tab",
                "Please switch to the previous tab.", "Bytt til forrige fane", "Gå til forrige fane" })
                await Expect(request, Route.Local, "previous_tab");
            await Expect("Open a new tab", Route.Local, "new_tab");
            await Expect("Switch to the next tab, please.", Route.Local, "next_tab");
            await Expect("Kan du bytte til neste fane, takk?", Route.Local, "next_tab");
            await Expect("What time is it please?", Route.Answer);
            await Expect("Åpne en ny fane", Route.Local, "new_tab");
            await Expect("Rull ned", Route.Local, "scroll_down");
            await Expect("Kan du rulle ned?", Route.Local, "scroll_down");
            var calculator = await commands.DecideAsync("Kan du åpne kalkulator?", "msedge", default);
            if (calculator != new Decision(Route.Open, "calculator"))
                throw new Exception($"Unexpected Norwegian calculator decision. Got {calculator}.");
            foreach (var request in new[] { "Open Calculator please", "Please, open Calculator, please.",
                "Launch Calculator, please!", "Kan du åpne kalkulatoren, takk?" })
            {
                // Capture the normalized app command without starting a process.
                string? routed = null;
                var result = await commands.DecideAsync(request, "msedge", default, (value, _) =>
                {
                    routed = value;
                    return Task.FromResult(false);
                });
                if (result != new Decision(Route.Open, "calculator") || routed != "open calculator")
                    throw new Exception($"Unexpected app command for “{request}”.");
            }
            foreach (var request in new[] { "Open Calculator and Notepad", "Open Outlook or Gmail",
                "Open Calculator. Open Notepad.", "Åpne kalkulator og notisblokk", "Bytt til Outlook eller Gmail",
                "Open Calculator but don't run it", "Åpne ikke kalkulatoren", "Open a work inbox then open Gmail" })
            {
                var result = await commands.DecideAsync(request, "msedge", default, (_, _) =>
                    throw new Exception($"Mixed request reached the app handler: {request}"));
                if (result.Route != Route.Hold) throw new Exception($"Mixed request was not held: {request}");
            }
            foreach (string request in new[] { "Don't switch to the next tab", "Never switch to previous tab",
                "Switch to the next tab then click send", "Ikke bytt til neste fane", "Aldri gå til forrige fane",
                "Rull ned og gå tilbake", "Neste fane og oppdater siden" })
                await Expect(request, Route.Hold);

            foreach (string request in new[] { "Could you please check my work inbox?", "Check my work inbox",
                "Open work@example.org", "Open work at example dot org", "Sjekk innboksen for work",
                "Åpne work krøllalfa example punktum org" })
                await ExpectInboxes(request, accounts[..2]);
            await ExpectInboxes("Open shared dot alpha plus red at example dot org", accounts[2..4]);
            await ExpectInboxes("Åpne shared punktum alpha pluss red krøllalfa example punktum org", accounts[2..4]);
            await ExpectInboxes("Switch to Outlook", accounts.Where(account => account.Provider == "Outlook").ToArray());
            await ExpectInboxes("Kan du vise innboksen min?", accounts);
            await ExpectInboxes("Open my inbox", accounts);

            if (predictionRequests != 1) throw new Exception("Deterministic routing reached the optional model.");
        }
        finally { panel.Close(); }

        async Task Expect(string text, Route route, string? detail = null)
        {
            panel.Answer.Text = "";
            panel.Options.Children.Clear();
            int appCalls = 0;
            Task<bool> HandleApp(string request, CancellationToken token)
            {
                appCalls++;
                if (MailRecognition.Parse(request) is { } inbox)
                {
                    var choices = inbox.Match(accounts);
                    if (choices.Length < 2 || inbox.Direct(choices, accounts))
                        throw new Exception("Refusing to run a mailbox test without multiple candidates.");
                }
                return panel.TryAppRequest(request, token);
            }

            var result = await commands.DecideAsync(text, "msedge", default, HandleApp);
            if (result.Route != route || detail != null && result.Detail != detail)
                throw new Exception($"Unexpected route for “{text}”. Got {result}.");
            if (route == Route.Local && appCalls != 0)
                throw new Exception($"The app matcher intercepted “{text}” before shortcut resolution.");
            if (route != Route.Handled && (panel.Answer.Text.Length != 0 || panel.Options.Children.Count != 0))
                throw new Exception($"Unexpected app prompt for “{text}”.");
        }

        async Task ExpectInboxes(string request, MailShortcut[] expected)
        {
            await Expect(request, Route.Handled);
            var buttons = panel.Options.Children.OfType<Button>().Select(button => button.Content as string).ToArray();
            var visible = buttons.Where(label => label?.Contains('@') == true).ToArray();
            var page = expected.Take(5).Select(item => $"{item.Provider}  {item.Address}");
            if (!visible.SequenceEqual(page) || buttons.Contains("Next") != (expected.Length > 5) || !buttons.Contains("Cancel"))
                throw new Exception($"Unexpected mailbox choices for “{request}”.");
        }
    }
}
