using System;
using System.Linq;

namespace Clicky;

internal static class WorkflowPlanChecks
{
    internal static void Run()
    {
        var editor = new Destination(1, 42, "Editor");
        var browser = new Destination(2, 43, "msedge");
        const string package = "Microsoft.OutlookForWindows_8wekyb3d8bbwe";
        var apps = new AppCatalog([
            new("GrokBot", "Synthetic.Grok", "", @"C:\Apps\Grok.exe", ""),
            new("GrokBot Preview", "Synthetic.Preview", "", @"C:\Apps\Preview.exe", ""),
            new("Mattermost", "Synthetic.Chat", "", @"C:\Apps\Mattermost.exe", ""),
            new("Microsoft Teams", "Synthetic.Teams", "", @"C:\Apps\ms-teams.exe", ""),
            new("Outlook", package + "!Microsoft.OutlookforWindows", package, "", ""),
            new("my email", "Synthetic.Distractor", "", @"C:\Apps\Nothing.exe", ""),
            new("Microsoft Edge", "Synthetic.Edge", "", @"C:\Apps\msedge.exe", "")
        ]);
        var settings = new Preferences(Context: true);
        WorkflowStep[] Steps(string text, Destination? target = null) =>
            WorkflowPlan.Parse(text, target ?? editor, apps, settings, [])?.Steps
                ?? throw new Exception($"Workflow was skipped for {text}");

        void Reject(string text, Destination? target = null, NameMapping[]? names = null)
        {
            try { WorkflowPlan.Parse(text, target ?? editor, apps, settings, names ?? []); }
            catch (InvalidOperationException) { return; }
            throw new Exception($"Expected the entire sequence to be rejected locally for {text}");
        }

        foreach (string question in new[] {
            "What if I open Calculator?", "How do I switch to another app?",
            "Why is Calendar missing in Teams and Outlook?", "I need help with tabs in my app",
            "In Outlook, how do I open Calendar?", "What is new in Notepad?",
            "Hvordan åpner jeg kalenderen i Teams?", "Hva hvis det regner i dag og i morgen?",
            "I kalenderen, hva står det der?", "Hva skjer hvis jeg bytter til Teams?"
        })
            if (WorkflowPlan.Candidate(question)) throw new Exception($"A question entered workflow parsing: {question}");
        foreach (string request in new[] {
            "Open Outlook and check my calendar for today, then open Calculator",
            "Open my email, check my calendar for today, then open Calculator",
            "Åpne e-posten min og sjekk kalenderen min for i dag, så åpne kalkulatoren"
        })
            if (!WorkflowPlan.Candidate(request) || MailPlan.Parse(request) != null || Steps(request) is not
                [{ Kind: StepKind.Open, App.Name: "Outlook" }, { Kind: StepKind.OutlookView, Value: "mail" },
                 { Kind: StepKind.OutlookView, Value: "today" }, { Kind: StepKind.Open, App.Name: "Calculator" }])
                throw new Exception($"A mixed sequence lost its verified Outlook steps: {request}");
        foreach (string request in new[] {
            "Open Teams, then go to Calendar", "Go to Calendar in Teams",
            "In Teams, go to Calendar", "Kan du åpne Teams og gå til Calendar?"
        })
            if (!WorkflowPlan.Candidate(request) || MailPlan.Parse(request) != null || Steps(request) is not
                [{ Kind: StepKind.Open, App.Name: "Microsoft Teams" }, { Kind: StepKind.SelectTab, Value: "calendar" }])
                throw new Exception($"A scoped navigation escaped the explicit app: {request}");
        Reject("Open my email then open Nonexistent");
        foreach (string request in new[] { "Open Calculator then check my calendar tomorrow", "Open Calculator then open my calendar tomorrow" })
            if (Steps(request) is not [{ Kind: StepKind.Open, App.Name: "Calculator" }, { Kind: StepKind.Open, App.Name: "Outlook" },
                { Kind: StepKind.OutlookView, Value: "tomorrow" }])
                throw new Exception($"A sequence lost tomorrow's calendar: {request}");
        Reject("Open Calculator then check my calendar in two days");
        Reject("In Teams, check my calendar for today");
        Reject("Open Teams then go to Delete");
        Reject("Open Teams then go to Settings then click Submit");
        Reject("Open Google Calendar then open Calculator");
        settings = settings with { MailDefault = "Google" };
        Reject("Open my email then open Calculator");
        settings = settings with { MailDefault = "" };

        const string literalCalendar = "Open Notepad and type “Open my email and check my calendar for today”";
        if (MailPlan.Parse(literalCalendar) != null || Steps(literalCalendar) is not
            [{ App.Name: "Notepad" }, { Kind: StepKind.Note, Value: "Open my email and check my calendar for today" }])
            throw new Exception("A literal became an Outlook instruction.");

        const string body = "Call Sam and then open Notes";
        var note = Steps($"Open Calculator, then open Notepad and type ‘{body}’");
        if (note is not [{ Kind: StepKind.Open, App.Name: "Calculator" }, { Kind: StepKind.Open, App.Name: "Notepad" },
                { Kind: StepKind.Note, Value: body }] || note[2].Label.Contains(body))
            throw new Exception("Quoted text must stay verbatim in one note and out of progress labels.");
        if (Steps("Open Calculator. Next, type in Notepad ‘Hello’") is not
                [{ App.Name: "Calculator" }, { App.Name: "Notepad" }, { Kind: StepKind.Note, Value: "Hello" }])
            throw new Exception("A later note must explicitly switch to Notepad.");
        if (Steps("I Notisblokk, skriv «Hei og velkommen!»") is not
                [{ App.Name: "Notepad" }, { Kind: StepKind.Note, Value: "Hei og velkommen!" }] ||
            Steps("Åpne kalkulatoren og så åpne notisblokk og skriv «Lars og Kari»") is not
                [{ App.Name: "Calculator" }, { App.Name: "Notepad" }, { Kind: StepKind.Note, Value: "Lars og Kari" }])
            throw new Exception("Norwegian note text or app order changed.");

        if (Steps("Open GrokBot and Mattermost") is not [{ App.Name: "GrokBot" }, { App.Name: "Mattermost" }] ||
            Steps("Open Edge and then click the Settings button") is not
                [{ App.Name: "Microsoft Edge" }, { Kind: StepKind.Click, Value: "settings" }])
            throw new Exception("Expected only exact installed apps and a recognized navigation control.");
        if (Steps("Open vg.no and copy the current website domain to Notepad") is not
                [{ Kind: StepKind.Site, Value: "https://vg.no/" }, { Kind: StepKind.Domain },
                 { App.Name: "Notepad" }, { Kind: StepKind.WriteCapture }] ||
            Steps("Copy the visible buttons into Notepad") is not
                [{ Kind: StepKind.Buttons }, { App.Name: "Notepad" }, { Kind: StepKind.WriteCapture }])
            throw new Exception("Capture must precede switching to Notepad.");
        if (Steps("Next tab and zoom in", browser) is not
                [{ Kind: StepKind.Shortcut, Value: "next_tab" }, { Kind: StepKind.Shortcut, Value: "zoom_in" }])
            throw new Exception("A browser sequence should reuse the foreground browser.");

        string longPlan = string.Join(" then ", Enumerable.Repeat("Next tab", 48));
        var longSteps = Steps(longPlan, browser);
        if (longSteps.Length != 48 || longSteps.Any(s => s is not { Kind: StepKind.Shortcut, Value: "next_tab" }))
            throw new Exception("A long request was truncated or reordered.");
        Reject(longPlan + " then click Submit", browser);
        Reject(longPlan + new string(' ', WorkflowPlan.MaxLength), browser);
        if (WorkflowPlan.Parse("Go to vg.no in my browser", editor, apps, settings, []) != null)
            throw new Exception("A standalone address was intercepted by app scoping.");
        foreach (var (request, kind) in new[] {
            ("Find the tab with Glide orchard", StepKind.SeekTab),
            ("Scroll down until Results is visible", StepKind.ScrollUntil),
            ("Find Results on screen", StepKind.ScreenPoint),
            ("Hvor er Resultater på skjermen?", StepKind.ScreenPoint),
            ("Hvor finner jeg Resultater på skjermen?", StepKind.ScreenPoint)
        })
        {
            if (!WorkflowPlan.Candidate(request) || Steps(request, browser) is not [var goal] || goal.Kind != kind)
                throw new Exception($"A standalone goal missed the workflow router: {request}");
        }
        Reject("Find the tab with Glide orchard");
        if (Steps("Find the tab with Glide orchard in Edge") is not
            [{ App.Name: "Microsoft Edge" }, { Kind: StepKind.SeekTab, Value: "glide orchard" }])
            throw new Exception("A named browser suffix must bind before searching.");
        Reject("Scroll down until Results is visible");
        Reject("Find or open http://localhost");
        Reject("Find or open vg.no then click Send", browser);
        if (Steps("Find or open www.vg.no then copy the domain to Notepad") is not
            [{ Kind: StepKind.SeekOrOpen }, { Kind: StepKind.Domain }, { App.Name: "Notepad" }, { Kind: StepKind.WriteCapture }])
            throw new Exception("Conditional site discovery must preserve the domain handoff.");
        if (Steps("Finn fanen med vg.no og rull opp til Resultater er synlig", browser) is not
                [{ Kind: StepKind.SeekTab, Value: "vg.no" }, { Kind: StepKind.ScrollUntil, Direction: "scroll_up", Value: "resultater" }])
            throw new Exception("A Norwegian domain request or scroll direction was lost.");
        Reject("Find the tab with Glide orchard then click Submit", browser);
        Reject("Find Results on screen then click Settings", browser);
        Reject("If Search is visible, open Calculator otherwise open Notepad");
        Reject("If Search is visible, open Calculator otherwise if Results is visible, click Submit");
        Reject("If Search is visible, click Submit otherwise if Results is visible, open Notepad");
        Reject("If Search is visible, open Calculator otherwise if Results is visible, type in Notepad 'secret'");

        const string message = "Open Mattermost then message Lars Christian: Hello";
        if (WorkflowPlan.Parse(message, editor, apps, settings, []) != null ||
            MattermostRequest.Parse(message, false) is not { Recipient: "Lars Christian", Body: "Hello" })
            throw new Exception("A standalone Mattermost request must stay with its dedicated parser.");
        if (Steps("Open Calculator then open Mattermost and message Lars Christian: Hi") is not
                [{ App.Name: "Calculator" }, { App.Name: "Mattermost" },
                 { Kind: StepKind.Draft, Draft: { Recipient: "Lars Christian", Body: "Hi" } }])
            throw new Exception("A draft in a longer sequence must stay bound to Mattermost.");

        foreach (string text in new[] {
            "Open Calculator then open Grok", "Open Calculator then click Submit", "Type in Notepad",
            "If Search is visible, click Submit", "If you can see Search, open Calculator then erase everything",
            "Open Calculator and then run an unknown action", "Open Calculator then don't open Notepad",
            "Åpne Notisblokk og slett alt", "Open Notepad then type my password",
            "Open Notepad then type my passcode", "Open Calculator then show me API key",
            "Open Notepad then type “Hi” and open Calculator", "Open Notepad and type \"unfinished",
            "Next tab and zoom in", "Copy the website domain to Notepad"
        }) Reject(text);
        Reject("Open Calculator then next tab", browser);
        Reject("Next tab then reload", browser);
        Reject("Open Calculator then open GrokBot", names: [new("app", "GrokBot", "Mattermost")]);
        Reject("Copy the visible buttons into Notepad", names: [new("app", "Notepad", "GrokBot")]);
        settings = settings with { Context = false };
        Reject("Open Calculator and Notepad");
        Reject("Find the tab with Glide orchard", browser);
        Reject("Find Results on screen");
    }
}
