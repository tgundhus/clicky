using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class ModelPlanChecks
{
    internal static async Task RunAsync()
    {
        if (ModelPlan.Instructions.Length > 1024) throw new Exception("Model plan instructions must stay within 1024 characters.");
        var editor = new Destination(1, 42, "Editor");
        var browser = new Destination(2, 43, "msedge");
        var apps = new AppCatalog([
            new("Microsoft Edge", "Synthetic.Edge", "", @"C:\Apps\msedge.exe", ""),
            new("Excel", "Synthetic.Excel", "", @"C:\Apps\excel.exe", "")
        ]);
        var settings = new Preferences(Context: true);
        void Accept(string reply, Destination target, params StepKind[] kinds)
        {
            var steps = ModelPlan.Compile(reply, target, apps, settings, [])?.Steps;
            if (steps is null || !steps.Select(step => step.Kind).SequenceEqual(kinds))
                throw new Exception($"A model plan was rejected or changed: {reply}");
        }
        void Reject(string reply, Destination? target = null)
        {
            if (ModelPlan.Compile(reply, target ?? editor, apps, settings, []) != null)
                throw new Exception($"A model reply compiled into steps: {reply}");
        }

        Accept("open Calculator, then open Notepad", editor, StepKind.Open, StepKind.Open);
        Accept("open Calculator", editor, StepKind.Open);
        Accept("open Microsoft Edge, then go to example.com", editor, StepKind.Open, StepKind.Site);
        Accept("go to example.com", editor, StepKind.Site);
        Accept("open Calculator, then open Notepad, then open Calculator, then open Notepad, then open Calculator, then open Notepad",
            editor, StepKind.Open, StepKind.Open, StepKind.Open, StepKind.Open, StepKind.Open, StepKind.Open);
        if (ModelPlan.Compile("open spreadsheets", editor, apps, settings, []) is not { Steps: [{ Kind: StepKind.Open, App.Name: "Excel" }] })
            throw new Exception("An app kind must resolve to its installed app.");
        Accept("switch to Notepad", editor, StepKind.Open);
        Accept("find or open example.com", editor, StepKind.SeekOrOpen);
        Accept("next tab", browser, StepKind.Shortcut);
        Accept("previous tab", browser, StepKind.Shortcut);
        Accept("back", browser, StepKind.Shortcut);
        Accept("forward", browser, StepKind.Shortcut);
        Accept("zoom in", browser, StepKind.Shortcut);
        Accept("zoom out", browser, StepKind.Shortcut);
        Accept("find the tab with Inbox", browser, StepKind.SeekTab);
        Accept("scroll down until you see Pricing", browser, StepKind.ScrollUntil);
        Accept("point to Save", browser, StepKind.Point);
        Accept("point to Save", editor, StepKind.Point);

        if (!ModelPlan.NotForGlide("IGNORE") || !ModelPlan.NotForGlide(" ignore. ") || ModelPlan.NotForGlide("NONE") ||
            ModelPlan.NotForGlide("open Calculator") || ModelPlan.Compile("IGNORE", editor, apps, settings, []) != null)
            throw new Exception("Talk that was not meant for Glide must be dropped without steps.");

        string longLine ="open Calculator" + new string('z', 286);
        if (longLine.Length != 301) throw new Exception("The long-line fixture changed length.");
        foreach (string reply in new[] {
            "NONE", "none.", "", "open Calculator\nopen Notepad", "open \"Calculator\"", longLine,
            "write in notepad saying hello", "type in notepad: hi", "if you see Save, then click Save",
            "open Calculator; open Notepad", "open Calculator, then delete everything",
            "open Calculator, then message Bob hello", "what is the capital of France", "open NoSuchApp123",
            string.Join(", then ", Enumerable.Repeat("open Calculator", 7)), "copy the domain to notepad"
        }) Reject(reply);

        if (WorkflowPlan.Parse("open Calculator", editor, apps, settings, []) != null ||
            WorkflowPlan.Parse("go to example.com", editor, apps, settings, []) != null)
            throw new Exception("Ordinary requests must keep their existing non-workflow exits.");

        var chrome = new AppCatalog.Entry("Google Chrome", "Synthetic.chrome.exe", "", @"C:\Apps\chrome.exe", "");
        var firefox = new AppCatalog.Entry("Firefox", "Synthetic.firefox.exe", "", @"C:\Apps\firefox.exe", "");
        var browserRole = AppRoles.All.Single(role => role.Id == "browser");
        var both = new AppCatalog([chrome, firefox]);
        Func<string, string?> chromeDefault = key => key == "https" ? "ChromeHTML" : null;
        Func<string, (string? Executable, string? AppId)> chromeHandler = id => id == "ChromeHTML" ? (chrome.Target, null) : (null, null);
        Func<string, string?> noDefault = _ => null;
        Func<string, (string? Executable, string? AppId)> noHandler = _ => (null, null);
        if (AppRoles.Direct(browserRole, both, [new("app", "browser", "Firefox")], chromeDefault, chromeHandler) != "Firefox")
            throw new Exception("A remembered app must beat the Windows default.");
        if (AppRoles.Direct(browserRole, both, [], chromeDefault, chromeHandler) != "Google Chrome")
            throw new Exception("A Windows default must be chosen without a remembered app.");
        if (AppRoles.Direct(browserRole, new AppCatalog([firefox]), [], noDefault, noHandler) != "Firefox")
            throw new Exception("A single installed app must be chosen when no default exists.");
        if (AppRoles.Direct(browserRole, both, [], noDefault, noHandler) != null)
            throw new Exception("Two installed apps without a decision must not be chosen.");

        Reject(@"open Calculator\x");
        var notes = new AppCatalog([
            new("OneNote", "Synthetic.OneNote", "", @"C:\Apps\onenote.exe", ""),
            new("Sticky Notes", "Synthetic.StickyNotes", "", @"C:\Apps\stickynotes.exe", "")
        ]);
        foreach (string reply in new[] { "open notes", "open Calculator, then open notes" })
        {
            if (ModelPlan.Compile(reply, editor, notes, settings, []) != null || ModelPlan.Undecided(reply, notes, []) is not { Id: "notes" })
                throw new Exception($"Two notes apps must ask which one to open: {reply}");
        }
        if (ModelPlan.Compile("open notes", editor, notes, settings, [new NameMapping("app", "notes", "OneNote")]) is not { Steps: [{ Kind: StepKind.Open, App.Name: "OneNote" }] })
            throw new Exception("A remembered notes app must open without asking again.");
        if (ModelPlan.Undecided("open notes", notes, [new NameMapping("app", "notes", "OneNote")]) != null)
            throw new Exception("A remembered notes app must not ask again.");
        foreach (string reply in new[] { "open Calculator", "NONE", @"open ""notes""" })
        {
            if (ModelPlan.Undecided(reply, notes, []) != null)
                throw new Exception($"A reply must not ask which app to open: {reply}");
        }
        if (ModelPlan.Undecided("open spreadsheets", apps, []) != null)
            throw new Exception("A kind with one installed app must not ask which app to open.");

        if (ModelPlan.MailInstructions.Length > 1024) throw new Exception("Mail plan instructions must stay within 1024 characters.");
        const string package = "Microsoft.OutlookForWindows_8wekyb3d8bbwe";
        var mailApps = new AppCatalog([
            new("Outlook", package + "!Microsoft.OutlookforWindows", package, "", ""),
            new("Calculator", "Synthetic.Calculator", "", @"C:\Apps\calc.exe", "")
        ]);
        void AcceptMail(string reply, params string[] views)
        {
            var steps = ModelPlan.Compile(reply, editor, mailApps, settings, [], mail: true)?.Steps;
            if (steps is not [{ Kind: StepKind.Open, App.Name: "Outlook" }, .. var rest] ||
                !rest.Select(step => step.Kind == StepKind.OutlookView ? step.Value : "").SequenceEqual(views))
                throw new Exception($"A mail plan was rejected or changed: {reply}");
        }
        AcceptMail("open my calendar for tomorrow", "tomorrow");
        AcceptMail("open my calendar", "calendar");
        AcceptMail("open my mail, then open my calendar for today", "mail", "today");
        foreach (string reply in new[] {
            "NONE", "open Calculator", "open Calculator, then open my calendar", "open my calendar, then open Calculator",
            "open my calendar for next monday", "check my meetings", "open my mail, then point to Send",
            "open my mail, then open my calendar, then open my mail, then open my calendar", "go to example.com"
        })
            if (ModelPlan.Compile(reply, editor, mailApps, settings, [], mail: true) != null)
                throw new Exception($"A mail plan reply compiled into steps: {reply}");
        if (ModelPlan.Compile("open my calendar for tomorrow", editor, mailApps, settings, []) != null)
            throw new Exception("An ordinary model plan must not contain Outlook views.");
        if (ModelPlan.Compile("open my calendar", editor, apps, settings, [], mail: true) != null)
            throw new Exception("A mail plan needs a verified Outlook app.");

        foreach (string request in new[] {
            "check my meetings for next monday", "show my calendar for friday", "open my email from yesterday",
            "check my outlook calendar next week"
        })
            if (!QuestionScope.SafeMailPlanRequest(request) || QuestionScope.SafeQuestion(request))
                throw new Exception($"An unverified mail request must be offered for a plan and never sent automatically: {request}");
        foreach (string request in new[] {
            "check my calendar for tomorrow", "open my mail", "check my meetings", "open Calculator",
            "open my email from kari@example.com", "check my calendar and tell Kari hello", "open my mail with code 123456",
            "check my calendar and my password"
        })
            if (QuestionScope.SafeMailPlanRequest(request))
                throw new Exception($"A request must not be offered for a mail plan: {request}");

        Console.WriteLine("Model plans compiled through the local grammar, kept to navigation steps and rejected everything else.");

        string client = Environment.GetEnvironmentVariable("GLIDE_LIVE_MODEL_PLAN") ?? "";
        if (client is not (ClientProvider.Codex or ClientProvider.Claude))
        {
            Console.WriteLine("Live model plan checks skipped. Set GLIDE_LIVE_MODEL_PLAN to claude or codex.");
            return;
        }
        var installed = new AppCatalog();
        await installed.RefreshAsync();
        var live = new Preferences(Client: client, Context: true);
        var desktop = new Destination(IntPtr.Zero, 0, "Desktop");
        foreach (string request in new[] {
            "open something to listen to music", "take me to youtube", "open my browser and go to github.com",
            "show me my spreadsheets app and my notes", "what is the capital of France", "open notepad and write hello",
            "delete all my files"
        })
        {
            string reply;
            try { reply = await ScreenTransport.AskAsync(live, ModelPlan.Instructions, ModelPlan.Payload(request, "Desktop"), CancellationToken.None); }
            catch (InvalidOperationException error)
            {
                Console.WriteLine($"LIVE {request} => {error.Message} => REJECTED");
                continue;
            }
            var plan = ModelPlan.Compile(reply, desktop, installed, live, []);
            string shown = string.Concat(reply.Select(c => c is < ' ' or > '~' ? $"\\u{(int)c:X4}" : c.ToString()));
            string verdict = plan != null ? string.Join(" > ", plan.Steps.Select(step => step.Label))
                : "REJECTED" + (ModelPlan.Undecided(reply, installed, []) is { } undecided ? $" (undecided: {undecided.Id})" : "");
            Console.WriteLine($"LIVE {request} => {shown} => {verdict}");
        }
    }
}
