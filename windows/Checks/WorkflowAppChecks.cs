using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class WorkflowAppChecks
{
    internal static async Task RunAsync()
    {
        static AppCatalog.Entry App(string name, string file) => new(name, "Synthetic." + file, "", @"C:\Apps\" + file, "");
        var apps = new AppCatalog([
            App("Microsoft Edge", "msedge.exe"), App("Google Chrome", "chrome.exe"),
            App("Mattermost", "Mattermost.exe"), App("Notes", "Notes.exe"),
            App("Studio", "One.exe"), App("STUDIO", "Two.exe"),
            new("Dots", "Example.Dots_pub!App", "Example.Dots_pub", "", "")
        ]);
        var empty = new Preferences();
        var notes = new AppShortcut("Notes", @"C:\Apps\Notes.exe", new string('A', 64));
        var approved = new Preferences(Favorites: [notes]);
        var edge = WorkflowApp.Resolve("edge", apps, empty);
        var notepad = WorkflowApp.Resolve("notisblokk", apps, empty);
        var explorer = WorkflowApp.Resolve("File Explorer", apps, empty);
        var calculator = WorkflowApp.Resolve("Calculator", apps, empty);
        var packaged = WorkflowApp.Resolve("Dots", apps, empty);
        string shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        if (notepad.Name != "Notepad" || edge.Name != "Microsoft Edge" || !edge.IsBrowser ||
            !WorkflowApp.Resolve("Chrome", apps, empty).IsBrowser || WorkflowApp.Resolve("Mattermost", apps, empty).IsBrowser ||
            !edge.MatchesIdentity(@"C:\APPS\msedge.exe", "", "", "") ||
            edge.MatchesIdentity(@"C:\Other\msedge.exe", "", "", "") ||
            !packaged.MatchesIdentity(@"C:\Apps\Dots.exe", "Example.Dots_pub", "Example.Dots_pub!App", "") ||
            packaged.MatchesIdentity(@"C:\Apps\Dots.exe", "Example.Dots_pub", "Example.Dots_pub!Other", "") ||
            packaged.MatchesIdentity(@"C:\Apps\Dots.exe", "Other_pub", "Example.Dots_pub!App", "") ||
            !explorer.MatchesIdentity(shell, "", "", "CabinetWClass") || explorer.MatchesIdentity(shell, "", "", "Shell_TrayWnd") ||
            !notepad.MatchesIdentity(@"C:\Apps\Notepad.exe", "Microsoft.WindowsNotepad_8wekyb3d8bbwe", "", "") ||
            notepad.MatchesIdentity(@"C:\Apps\Notepad.exe", "", "", "Notepad") ||
            !calculator.MatchesIdentity(@"C:\Apps\CalculatorApp.exe", "Microsoft.WindowsCalculator_8wekyb3d8bbwe", "", "") ||
            calculator.MatchesIdentity(@"C:\Apps\CalculatorApp.exe", "Other_pub", "", ""))
            throw new Exception("A workflow app was bound to the wrong executable, package or window.");

        foreach (string name in new[] { "Matter", "Micro", "studio", "Notes.exe", "Open Notes", "Notepad and Edge" })
            Reject(name, apps, empty);
        Reject("Chrome", new AppCatalog([App("Google Chrome", "other.exe")]), empty);
        Reject("Edge", new AppCatalog([App("Edge", "a.exe"), App("Microsoft Edge", "msedge.exe")]), empty);
        Reject("Notes", apps, new Preferences(Favorites: [notes, notes]));
        Reject("Notes", apps, new Preferences(Favorites: [notes with { Fingerprint = new string('x', 64) }]));
        Reject("Notes", apps, new Preferences(Favorites: [notes with { Path = @"C:\Elsewhere\Notes.exe" }]));

        var before = new Destination(8, 10, "Editor");
        var wanted = new Destination(9, 11, "msedge");
        var other = new Destination(9, 12, "msedge");
        int launches = 0;
        Task Launch(CancellationToken _) { launches++; return Task.CompletedTask; }
        bool Match(Destination active) => active == wanted;
        Destination foreground = before;
        if (await edge.OpenAsync(before, () => foreground, Match, token =>
        {
            foreground = wanted;
            return Launch(token);
        }, default) != wanted || launches != 1) throw new Exception("A verified change of foreground failed.");
        if (await edge.OpenAsync(wanted, () => wanted, Match, Launch, default) != wanted || launches != 1)
            throw new Exception("An already active app opened twice.");
        await ExpectStop(edge.OpenAsync(before, () => other, Match, Launch, default));
        if (launches != 1) throw new Exception("A changed window reached the launcher.");
        foreground = before;
        await ExpectStop(edge.OpenAsync(before, () => foreground, Match, token =>
        {
            foreground = other;
            return Launch(token);
        }, default));
        if (launches != 2) throw new Exception("An unverified opening was retried.");
        foreground = before;
        bool interrupted = false;
        await ExpectStop(edge.OpenAsync(before, () => foreground, Match, async token =>
        {
            foreground = other;
            try { await Task.Delay(2000, token); }
            finally { interrupted = token.IsCancellationRequested; }
        }, default));
        if (!interrupted) throw new Exception("A slow launch survived an unexpected foreground change.");
        using var stop = new CancellationTokenSource();
        try
        {
            await edge.OpenAsync(before, () => before, Match, _ => { stop.Cancel(); return Task.CompletedTask; }, stop.Token);
            throw new Exception("Cancelled window handoff did not stop.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        var favorite = WorkflowApp.Resolve("Notes", apps, approved);
        await favorite.OpenAsync(before, () => before, _ => true, Launch, default);
        if (launches != 3) throw new Exception("Active favorites skipped the launcher's fingerprint verification.");
        var reuse = WorkflowApp.Resolve("edge", apps, empty, preferExisting: true);
        int activations = 0;
        foreground = before;
        Task Activate(Destination target, CancellationToken _)
        {
            activations++;
            foreground = target;
            return Task.CompletedTask;
        }
        Task<Destination?> Find(CancellationToken _) => Task.FromResult(WorkflowApp.Frontmost([default, wanted]));
        if (await reuse.OpenAsync(before, () => foreground, Match, Launch, default, Find, Activate) != wanted ||
            activations != 1 || launches != 3)
            throw new Exception("A unique existing window was relaunched.");
        if (await reuse.OpenAsync(wanted, () => foreground, Match, Launch, default,
            _ => throw new Exception("Enumerated windows despite an active match."), Activate) != wanted)
            throw new Exception("An already active window was lost.");
        foreground = before;
        if (WorkflowApp.Frontmost([default, wanted, wanted with { Window = 15 }]) != wanted || WorkflowApp.Frontmost([]) != null)
            throw new Exception("With several open windows, the one in front was not chosen.");
        await ExpectStop(reuse.OpenAsync(before, () => foreground, Match, Launch, default, _ =>
        {
            foreground = other;
            return Task.FromResult<Destination?>(wanted);
        }, Activate));
        if (activations != 1 || launches != 3) throw new Exception("A stale switch was dispatched.");
        var panel = new Destination(71, Environment.ProcessId, "Glide");
        if (!WorkflowApp.IsPanelOrigin(panel, panel.Window) || WorkflowApp.IsPanelOrigin(panel, 72) ||
            WorkflowApp.IsPanelOrigin(panel with { ProcessId = -1 }, panel.Window) ||
            WorkflowApp.IsPanelOrigin(panel with { Window = IntPtr.Zero }, IntPtr.Zero))
            throw new Exception("A different process or Glide window was accepted as the command bar.");
        foreground = panel;
        if (await reuse.OpenAsync(panel, () => foreground, Match, Launch, default, Find, Activate) != wanted ||
            activations != 2 || launches != 3)
            throw new Exception("The foreground command bar did not hand off directly to the chosen app.");
        foreground = panel;
        await ExpectStop(reuse.OpenAsync(panel, () => foreground, Match, Launch, default, _ =>
        {
            foreground = before;
            return Task.FromResult<Destination?>(wanted);
        }, Activate));
        if (activations != 2 || launches != 3) throw new Exception("The previous app regained focus during discovery.");
        foreach (var wrong in new[] { other, wanted with { Window = 15 } })
        {
            foreground = before;
            await ExpectStop(reuse.OpenAsync(before, () => foreground, _ => foreground != before,
                Launch, default, Find, (_, ct) => Activate(wrong, ct)));
        }
        if (activations != 4 || launches != 3) throw new Exception("A switch accepted the wrong process or window.");
        foreground = before;
        if (await reuse.OpenAsync(before, () => foreground, Match, token =>
        {
            foreground = wanted;
            return Launch(token);
        }, default, _ => Task.FromResult(WorkflowApp.Frontmost([])), Activate) != wanted || launches != 4)
            throw new Exception("A closed app did not open.");
        // A slow app can open its first window behind the current one. Glide then brings that window forward.
        foreground = before;
        int looks = 0;
        int raisedBefore = activations;
        if (await reuse.OpenAsync(before, () => foreground, Match, Launch, default,
            _ => Task.FromResult(looks++ == 0 ? null : (Destination?)wanted), Activate) != wanted ||
            activations != raisedBefore + 1 || launches != 5)
            throw new Exception("An app that opened behind the current window was not brought forward.");
        var frame = new Destination(20, 42, "ApplicationFrameHost");
        var cabinet = new Destination(23, 44, "explorer");
        foreground = before;
        int reads = 0;
        if (await WorkflowApp.Resolve("File Explorer", apps, empty).OpenAsync(before, () => foreground,
            active => active == cabinet && ++reads > 1, _ => { foreground = cabinet; return Task.CompletedTask; },
            default) != cabinet || reads != 2) throw new Exception("Stopped before Explorer became visible.");
        int probes = 0;
        foreground = before;
        if (await calculator.OpenAsync(before, () => foreground, active => active == frame && ++probes > 1,
            _ => { foreground = frame; return Task.CompletedTask; }, default) != frame || probes != 2)
            throw new Exception("A cold Calculator frame was accepted before its packaged child was verified.");
        foreground = before;
        await ExpectStop(calculator.OpenAsync(before, () => foreground, active =>
        {
            if (active == frame) foreground = frame with { Window = 21 };
            return active.Window == 21;
        }, _ => { foreground = frame; return Task.CompletedTask; }, default));
        Console.WriteLine("Workflow app preflight, identity binding, foreground change and cancellation passed.");

        static void Reject(string name, AppCatalog apps, Preferences preferences)
        {
            try { WorkflowApp.Resolve(name, apps, preferences); }
            catch (InvalidOperationException) { return; }
            throw new Exception("An ambiguous or unapproved app passed preflight.");
        }

        static async Task ExpectStop(Task<Destination> handoff)
        {
            try { await handoff; }
            catch (InvalidOperationException) { return; }
            throw new Exception("The workflow ignored an unexpected foreground window.");
        }
    }
}
