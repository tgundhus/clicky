using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Clicky;

internal static class WorkflowRunChecks
{
    private static readonly Destination Browser = new(11, 101, "msedge");
    private static readonly Destination Calculator = new(12, 102, "Calculator");
    private static readonly Destination Notepad = new(13, 103, "Notepad");
    private static readonly Destination Outlook = new(14, 104, "olk");
    private static readonly Destination Teams = new(15, 105, "ms-teams");
    private static readonly Rect Bounds = new(100, 70, 50, 20);

    // Only dispatches change the fake desktop. Polls can read it repeatedly without replaying a step.
    internal sealed class Surface : IWorkflowSurface, IScreenSurface
    {
        internal Destination Active = Browser;
        internal BrowserState Page = new BrowserState(Browser, ["one", "two", "three"], 0)
            .WithAddress("https://old.example/private?secret=yes");
        internal ControlState Button = new(Browser, "settings", Bounds, "42");
        internal Rect? Located = Bounds;
        internal Func<string, Rect?>? Find;
        internal string[] Names = ["Search", "Open Calculator"];
        internal string? Written;
        internal readonly List<string> Sent = [];
        internal Action<string>? OnDispatch;
        internal ScreenNode[] Tabs = [new("Calendar", "tab", "1", Bounds, "ready", "select")];
        internal bool ConfirmTab = true;
        public IScreenSurface Screen => this;

        public Destination Foreground() => Active;
        public Task RestoreAsync(Destination target, IntPtr panel, CancellationToken token) => Task.CompletedTask;

        private void Dispatch(string operation)
        {
            Sent.Add(operation);
            OnDispatch?.Invoke(operation);
        }

        public Task<Destination> OpenAsync(WorkflowApp app, Destination current, CancellationToken token)
        {
            if (current != Active) throw new Exception("Stale app launch.");
            Destination target = app.Name switch
            {
                "Calculator" => Calculator, "Notepad" => Notepad, "Outlook" => Outlook, "Microsoft Teams" => Teams,
                _ => throw new Exception("Unexpected app.")
            };
            Active = target;
            Dispatch(app.Name);
            return Task.FromResult(target);
        }

        public Task<ScreenNode[]> ReadAsync(Destination target, CancellationToken token)
        {
            if (target != Teams || Active != Teams) throw new Exception("Read from stale window.");
            return Task.FromResult(Tabs);
        }
        public Task NavigateAsync(Destination target, ScreenNode control, CancellationToken token)
        {
            if (target != Teams || Active != Teams || control is not { Label: "Calendar", Role: "tab", Operation: "select" })
                throw new Exception("Unverified tab dispatch.");
            if (ConfirmTab) Tabs = [control with { State = "selected", Operation = null }];
            Dispatch("select");
            return Task.CompletedTask;
        }
        public Task OutlookViewAsync(Destination current, WorkflowApp app, string view, bool checkOnly, CancellationToken token)
        {
            if (current != Outlook || Active != Outlook || app.Name != "Outlook")
                throw new Exception("Stale Outlook binding.");
            Dispatch(checkOnly ? "verify " + view : view);
            return Task.CompletedTask;
        }
        public Task<TodayAgenda.Snapshot?> ReadTodayAsync(Destination current, int days, CancellationToken token)
        {
            if (current != Outlook || Active != Outlook) throw new Exception("Stale calendar lookup.");
            Dispatch("read");
            return Task.FromResult<TodayAgenda.Snapshot?>(new(2, 1));
        }

        public Task VisitAsync(string url, CancellationToken token)
        {
            Active = Browser;
            Dispatch(url);
            return Task.CompletedTask;
        }

        public Task<BrowserState> BrowserAsync(Destination current, CancellationToken token) => Task.FromResult(Page);
        public Task<ControlState> ControlAsync(Destination current, string label, CancellationToken token) => Task.FromResult(Button);

        public Task ShortcutAsync(Destination current, string action, CancellationToken token)
        {
            Dispatch(action);
            return Task.CompletedTask;
        }

        public Task ClickAsync(Destination current, string label, Rect bounds, CancellationToken token)
        {
            if (bounds != Bounds || current != Browser || current != Active) throw new Exception("Stale click.");
            Dispatch(label);
            return Task.CompletedTask;
        }

        public Task<Rect?> LocateAsync(Destination current, string label, CancellationToken token)
        {
            if (current != Active) throw new Exception("Stale lookup.");
            return Task.FromResult(Find == null ? Located : Find(label));
        }
        public Task<WindowSnapshot> SnapshotAsync(Destination current, CancellationToken token) =>
            Task.FromResult(new WindowSnapshot(current, [new("Search", "button")], []));
        public Task<string[]> ButtonsAsync(Destination current, CancellationToken token) => Task.FromResult(Names);

        public Task NoteAsync(Destination current, string text, CancellationToken token)
        {
            if (current != Notepad || Active != current) throw new Exception("Wrong note destination.");
            Written = text;
            Dispatch("write");
            return Task.CompletedTask;
        }
    }

    private static Task<WorkflowResult> Run(Surface surface, WorkflowPlan plan, CancellationToken token = default,
        Action<int, string>? progress = null, Destination? initial = null) =>
        new WorkflowRunner(surface, verificationMilliseconds: 100)
            .RunAsync(plan, initial ?? Browser, progress ?? ((_, _) => { }), token);

    private static void Check(WorkflowResult result, Surface surface, bool success, int verified, params string[] sent)
    {
        if ((result.Failure == null) != success || result.Verified != verified || !surface.Sent.SequenceEqual(sent))
            throw new Exception($"Workflow mismatch. Verified {result.Verified}, sent [{string.Join(", ", surface.Sent)}]. {result.Failure}");
    }

    private static WorkflowPlan Parse(string text) =>
        WorkflowPlan.Parse(text, Browser, new AppCatalog(), new Preferences(), []) ??
            throw new Exception($"Expected a local workflow for {text}.");

    private static async Task CheckRebindingAsync()
    {
        const string package = "Microsoft.OutlookForWindows_8wekyb3d8bbwe";
        var apps = new AppCatalog([
            new("Outlook", package + "!Microsoft.OutlookforWindows", package, "", ""),
            new("Microsoft Teams", "Synthetic.Teams", "", @"C:\Apps\ms-teams.exe", "")
        ]);
        WorkflowPlan Bound(string request) => WorkflowPlan.Parse(request, Browser, apps, new(), []) ??
            throw new Exception("Expected a bound cross-window workflow.");

        var plan = Bound("Open Teams, then go to Calendar, then open Calculator");
        var desktop = new Surface();
        var timings = new SessionTimings();
        var result = await new WorkflowRunner(desktop, timings: timings).RunAsync(plan, Browser, (_, _) => { }, default);
        Check(result, desktop, true, 3, "Microsoft Teams", "select", "Calculator");
        if (!timings.Describe().Contains("Steps · 3 verified · 0 unverified") || timings.Describe().Contains("Calendar"))
            throw new Exception("Cross-window telemetry double-counted a nested action or leaked the goal.");

        var tab = desktop.Tabs.Single() with { State = "ready", Operation = "select" };
        foreach (var invalid in new ScreenNode[][] {
            [], [tab with { Role = "button", Operation = "expand", State = "collapsed" }],
            [tab with { Label = "Calendar Settings" }], [tab, tab with { RuntimeId = "other" }]
        })
        {
            desktop = new() { Tabs = invalid };
            Check(await Run(desktop, plan), desktop, false, 1, "Microsoft Teams");
        }
        desktop = new() { ConfirmTab = false };
        Check(await Run(desktop, plan), desktop, false, 1, "Microsoft Teams", "select");
        desktop = new();
        desktop.OnDispatch = op => { if (op == "select") desktop.Active = Browser; };
        Check(await Run(desktop, plan), desktop, false, 1, "Microsoft Teams", "select");

        plan = Bound("Open Outlook, then check my calendar for today, then open Calculator");
        desktop = new();
        result = await new WorkflowRunner(desktop, norwegian: true).RunAsync(plan, Browser, (_, _) => { }, default);
        Check(result, desktop, true, 4, "Outlook", "mail", "today", "read", "verify today", "Calculator");
        if (result.Summary?.Contains("2 tidsblokker") != true || result.Target != Calculator)
            throw new Exception("The calendar answer did not survive switching apps.");
        var later = Bound("Open Outlook, then check my meetings for tomorrow");
        desktop = new();
        result = await new WorkflowRunner(desktop).RunAsync(later, Browser, (_, _) => { }, default);
        Check(result, desktop, true, 3, "Outlook", "mail", "tomorrow", "read", "verify tomorrow");
        if (result.Summary?.StartsWith("Tomorrow I can see 2 timed entries") != true)
            throw new Exception("Tomorrow's meetings were not counted in the calendar.");

        desktop = new();
        desktop.OnDispatch = op => { if (op == "read") desktop.Active = Browser; };
        Check(await Run(desktop, plan), desktop, false, 2, "Outlook", "mail", "today", "read");
        desktop = new();
        result = await new WorkflowRunner(desktop).RunAsync(plan, Browser, (_, _) => { }, default,
            checkpoint: (i, _) => { if (i == 2) desktop.Active = Browser; return Task.CompletedTask; });
        Check(result, desktop, false, 2, "Outlook", "mail");
    }

    internal static async Task RunAsync()
    {
        await CheckRebindingAsync();
        const string literal = "Open Calculator then click Settings";
        var note = Parse($"Open Calculator then open Notepad then type “{literal}”");
        var desktop = new Surface();
        var progress = new List<(int Step, string Text)>();
        var result = await Run(desktop, note, progress: (step, text) => progress.Add((step, text)));
        Check(result, desktop, true, 3, "Calculator", "Notepad", "write");
        if (desktop.Written != literal || result.Target != Notepad ||
            !progress.Select(item => item.Step).Distinct().SequenceEqual([0, 1, 2]) ||
            progress.Any(item => item.Text.Contains(literal)))
            throw new Exception("A literal note became an instruction or leaked into progress.");

        desktop = new();
        result = await Run(desktop, Parse("Open Calculator then describe it"));
        Check(result, desktop, true, 2, "Calculator");
        if (result.Summary is not string summary || !summary.Contains("Calculator") || !summary.Contains("Search"))
            throw new Exception("Description did not use the new window.");

        var site = Parse("Open example.org then copy the current domain into Notepad");
        desktop = new();
        desktop.OnDispatch = action =>
        {
            if (action == "https://example.org/") desktop.Page = desktop.Page.WithAddress("https://example.org/private?secret=yes");
        };
        Check(await Run(desktop, site), desktop, true, 4, "https://example.org/", "Notepad", "write");
        if (desktop.Written != "example.org") throw new Exception("Website handoff exposed more than the domain.");
        desktop = new();
        Check(await Run(desktop, site), desktop, false, 0, "https://example.org/");

        var capture = Parse("Copy the visible buttons into Notepad");
        desktop = new();
        Check(await Run(desktop, capture), desktop, true, 3, "Notepad", "write");
        if (desktop.Written?.Contains("Open Calculator") != true) throw new Exception("Button data was lost.");
        desktop = new() { Names = [] };
        Check(await Run(desktop, capture), desktop, false, 0);

        var navigate = Parse("Next tab then show me Search");
        desktop = new();
        desktop.OnDispatch = _ => desktop.Page = desktop.Page with { Selected = 1 };
        result = await Run(desktop, navigate);
        Check(result, desktop, true, 2, "next_tab");
        if (result.Point != Bounds) throw new Exception("Missing final pointer target.");
        desktop = new();
        desktop.OnDispatch = _ => desktop.Page = desktop.Page with { Selected = 2 };
        Check(await Run(desktop, navigate), desktop, false, 0, "next_tab");
        desktop = new() { Page = new BrowserState(Browser) };
        Check(await Run(desktop, navigate), desktop, false, 0);
        var newTab = Parse("Click New tab then point to Search");
        desktop = new();
        desktop.OnDispatch = _ => desktop.Page = desktop.Page with { Tabs = ["one", "two", "three", "four"], Selected = 3 };
        Check(await Run(desktop, newTab), desktop, true, 2, "new tab");

        var click = Parse("Click Settings then open Calculator");
        desktop = new();
        desktop.OnDispatch = _ => desktop.Button = desktop.Button with { Surface = true };
        Check(await Run(desktop, click), desktop, true, 2, "settings", "Calculator");
        desktop = new();
        Check(await Run(desktop, click), desktop, false, 0, "settings");
        desktop = new() { Button = new ControlState(Browser, "settings") };
        Check(await Run(desktop, click), desktop, false, 0);

        var wait = Parse("Wait for Search then open Notepad");
        desktop = new() { Located = null };
        Check(await Run(desktop, wait), desktop, false, 0);
        var guard = Parse("If you can see Search, open Calculator and then open Notepad");
        Check(await Run(desktop, guard), desktop, false, 0);
        desktop = new();
        Check(await Run(desktop, guard), desktop, true, 3, "Calculator", "Notepad");
        desktop = new();
        Check(await Run(desktop, Parse("Show me History in Calculator")), desktop, true, 2, "Calculator");
        desktop = new() { Page = new BrowserState(Browser).WithAddress("https://example.org") };
        Check(await Run(desktop, site), desktop, true, 4, "Notepad", "write");
        desktop = new() { Active = default };
        Check(await Run(desktop, note, initial: default(Destination)), desktop, false, 0);
        desktop = new();
        desktop.OnDispatch = _ => desktop.Active = new(12, 999, "Calculator");
        Check(await Run(desktop, note), desktop, false, 0, "Calculator");

        desktop = new();
        desktop.OnDispatch = operation =>
        {
            if (operation == "write") throw new InvalidOperationException("Lost editor receipt.");
        };
        Check(await Run(desktop, note), desktop, false, 2, "Calculator", "Notepad", "write");

        using var stop = new CancellationTokenSource();
        desktop = new();
        desktop.OnDispatch = _ => stop.Cancel();
        try
        {
            await Run(desktop, click, stop.Token);
            throw new Exception("Cancelling during a click was reported as normal completion.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        if (!desktop.Sent.SequenceEqual(["settings"])) throw new Exception("A cancelled workflow continued.");

        var chat = new Destination(14, 104, "Mattermost");
        desktop = new() { Active = chat };
        var draft = new MattermostRequest("Alex", literal);
        var prepare = new WorkflowPlan([new(StepKind.Wait, "Search"), new(StepKind.Draft, "", Draft: draft)]);
        result = await Run(desktop, prepare, initial: chat);
        Check(result, desktop, true, 1);
        if (result.Draft != draft || result.Point != null || result.Target != chat)
            throw new Exception("A pending Mattermost draft was lost or prematurely verified.");

        await CheckGoalsAsync();
        Console.WriteLine("Offline workflow handoff, adaptive goals, verification, focus changes and cancellation passed.");
        await CheckPanelAsync();
    }

    private const string ChooseApp = "If Search is visible, open Calculator otherwise if Results is visible, open Notepad";

    private static async Task CheckGoalsAsync()
    {
        static Surface Tabs(int count = 3, int start = 0)
        {
            var ids = Enumerable.Range(1, count).Select(i => $"tab-{i}").ToArray();
            var tabs = new Surface { Page = new BrowserState(Browser, ids, start) };
            tabs.OnDispatch = action =>
            {
                if (action != "next_tab") return;
                if (tabs.Sent.Count > count) throw new Exception("Repeated a full circuit of the tabs.");
                tabs.Page = tabs.Page with { Selected = (tabs.Page.Selected + 1) % count };
            };
            return tabs;
        }

        var eightMoves = Enumerable.Repeat("next_tab", 8).ToArray();
        var desktop = Tabs(10);
        Check(await Run(desktop, Parse(string.Join(" then ", Enumerable.Repeat("Next tab", 8)))), desktop, true, 8, eightMoves);
        desktop = Tabs(180);
        var longPlan = Parse(string.Join(" then ", Enumerable.Repeat("Next tab", 160)));
        Check(await Run(desktop, longPlan), desktop, true, 160, Enumerable.Repeat("next_tab", 160).ToArray());
        var seek = Parse("Find the tab with Glide orchard");
        var handoff = Parse("Find the tab with Glide orchard then open Calculator");
        desktop = Tabs();
        Check(await Run(desktop, seek), desktop, true, 1);
        desktop = Tabs(10);
        desktop.Find = label => label.Equals("Glide orchard", StringComparison.OrdinalIgnoreCase) &&
            desktop.Page.Selected == 8 ? Bounds : null;
        Check(await Run(desktop, handoff), desktop, true, 2, [.. eightMoves, "Calculator"]);

        // A page can show a control named vg.no. Only the actual address proves a domain match.
        desktop = Tabs();
        desktop.Page = desktop.Page.WithAddress("https://vg.no.example/");
        desktop.OnDispatch += _ => desktop.Page = desktop.Page.WithAddress("https://vg.no/article");
        Check(await Run(desktop, Parse("Find the tab with vg.no")), desktop, true, 1, "next_tab");
        var reuseSite = Parse("Find or open vg.no");
        Check(await Run(desktop, reuseSite), desktop, true, 1, "next_tab");
        desktop = Tabs(2);
        Check(await Run(desktop, reuseSite), desktop, false, 0); // unreadable address must not trigger a visit
        desktop.Page = desktop.Page.WithAddress("https://other.org/");
        desktop.OnDispatch += action =>
        {
            if (action == "https://vg.no/") desktop.Page = desktop.Page.WithAddress("vg.no");
        };
        Check(await Run(desktop, reuseSite), desktop, true, 1, "next_tab", "next_tab", "https://vg.no/");

        desktop = Tabs(start: 1);
        desktop.Located = null;
        Check(await Run(desktop, handoff), desktop, false, 0, "next_tab", "next_tab", "next_tab");
        if (desktop.Page.Selected != 1) throw new Exception("Exhausted tab search left the wrong tab active.");
        desktop = Tabs();
        desktop.Located = null;
        desktop.OnDispatch = _ => desktop.Page = desktop.Page with { Selected = 1, Tabs = ["one", "two", "three"] };
        Check(await Run(desktop, handoff), desktop, false, 0, "next_tab");
        desktop = Tabs();
        desktop.Find = _ => { desktop.Active = Notepad; return null; };
        Check(await Run(desktop, handoff), desktop, false, 0);
        desktop = Tabs();
        desktop.Find = _ => { desktop.Page = desktop.Page with { Selected = 1 }; return Bounds; };
        Check(await Run(desktop, handoff), desktop, false, 0);

        using var stop = new CancellationTokenSource();
        desktop = Tabs();
        desktop.Located = null;
        desktop.OnDispatch += _ => stop.Cancel();
        try
        {
            await Run(desktop, handoff, stop.Token);
            throw new Exception("Cancellation during tab search was swallowed.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        if (!desktop.Sent.SequenceEqual(["next_tab"])) throw new Exception("Tab search continued after cancellation.");

        var scroll = Parse("Scroll down until Results is visible then open Notepad");
        desktop = new();
        desktop.Page = desktop.Page with { Scroll = 20 };
        desktop.Find = _ => { desktop.Page = desktop.Page with { Scroll = 80 }; return Bounds; };
        Check(await Run(desktop, scroll), desktop, false, 0);
        desktop = new();
        var lookup = Parse("Find the tab with vg.no then copy the domain to Notepad");
        desktop.Page = desktop.Page.WithAddress("vg.no");
        var swapped = await Run(desktop, lookup, progress: (index, _) =>
        {
            if (index == 1) desktop.Page = desktop.Page.WithAddress("other.org") with { Selected = 1 };
        });
        Check(swapped, desktop, false, 1);
        desktop = new();
        desktop.Page = desktop.Page with { Scroll = 50 };
        desktop.Find = label => label.Equals("Results", StringComparison.OrdinalIgnoreCase) &&
            desktop.Page.Scroll == 100 ? Bounds : null;
        desktop.OnDispatch = action =>
        {
            if (action == "scroll_down") desktop.Page = desktop.Page with { Scroll = desktop.Page.Scroll + 25 };
        };
        Check(await Run(desktop, scroll), desktop, true, 2, "scroll_down", "scroll_down", "Notepad");
        desktop = new() { Located = null };
        desktop.Page = desktop.Page with { Scroll = 20 };
        Check(await Run(desktop, scroll), desktop, false, 0, "scroll_down");

        var branch = Parse(ChooseApp);
        desktop = new() { Find = label => label.Equals("Search", StringComparison.OrdinalIgnoreCase) ? Bounds : null };
        Check(await Run(desktop, branch), desktop, true, 2, "Calculator");
        desktop = new() { Find = label => label.Equals("Results", StringComparison.OrdinalIgnoreCase) ? Bounds : null };
        Check(await Run(desktop, branch), desktop, true, 2, "Notepad");
        desktop = new() { Located = null };
        Check(await Run(desktop, branch), desktop, false, 0);
        desktop = new() { Find = _ => throw new InvalidOperationException("Ambiguous result.") };
        Check(await Run(desktop, branch), desktop, false, 0);
        desktop = new();
        var pointed = await Run(desktop, Parse("Find Results on screen"));
        Check(pointed, desktop, true, 1);
        if (pointed.Point != Bounds) throw new Exception("Screen location did not use the live accessible match.");
    }

    private static async Task CheckPanelAsync()
    {
        using var panel = new Companion(new Preferences(Spoken: false), new Shortcuts((_, _, _) => true, _ => { }, "", ""))
        {
            ShowActivated = false, ShowInTaskbar = false, Opacity = 0, Topmost = false, Left = -20000, Top = -20000
        };
        var desktop = new Surface();
        bool progress = false;
        desktop.OnDispatch = _ => progress |= panel.StepTrack.Visibility == Visibility.Visible && panel.Hint.Text.Contains("2 of 2");
        async Task Ask(string text)
        {
            panel.Request.Text = text;
            if (!await panel.TryWorkflowAsync(text, desktop.Active, default, desktop))
                throw new Exception("Workflow escaped into the generic router.");
        }
        panel.Show();
        try
        {
            foreach (string routed in new[] { "Switch to next tab", "Switch to Outlook", "Bytt til neste fane" })
                if (await panel.TryWorkflowAsync(routed, desktop.Active, default, desktop))
                    throw new Exception("Standalone shortcut or mailbox was intercepted by the planner.");
            await Ask("Open Notepad and type ‘Private fixture, then open Calculator’");
            if (panel.Request.Text != "" || panel.StepTrack.Visibility != Visibility.Collapsed || !progress ||
                panel.Options.Children.Count != 0 || desktop.Written != "Private fixture, then open Calculator")
                throw new Exception("Unexpected confirmation, leaked note or stale progress in the bar.");
            await Ask("What did you do?");
            if (!panel.Answer.Text.Contains("2 of 2 verified") || panel.Answer.Text.Contains("Private fixture") ||
                panel.SessionReport().Contains("Private fixture"))
                throw new Exception("The receipt was missing or contained note text.");
            await Ask("Open Calculator then click Submit");
            if (desktop.Sent.Count != 2 || !panel.Answer.Text.Contains("Nothing ran"))
                throw new Exception("The bar did not block the entire unsupported sequence.");
            await Ask("If you can see Search, open Calculator");
            if (desktop.Active != Calculator) throw new Exception("Conditional workflow did not run in the bar.");
            desktop.Find = label => label.Equals("Results", StringComparison.OrdinalIgnoreCase) ? Bounds : null;
            await Ask(ChooseApp);
            await Ask("What did you do?");
            if (desktop.Active != Notepad || !panel.Answer.Text.Contains("Notepad") || panel.Answer.Text.Contains("Calculator"))
                throw new Exception("The bar reported the unselected alternative.");
        }
        finally { panel.Close(); }
    }
}
