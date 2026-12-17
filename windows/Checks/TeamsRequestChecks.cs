using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Clicky;

internal static class TeamsRequestChecks
{
    // The fake commit records only the requested operation. No Teams instance,
    // native input, system shortcut registration, account or transport is involved.
    internal static async Task CheckPlacementAsync()
    {
        var target = new Destination(123, 456, "ms-teams");
        var chat = new TeamsChat("Alex Example", "test-editor", "test-workspace", false);
        var send = TeamsRequest.Parse("Åpne Teams, send en melding til Alex - Hei!", false)!;
        var draft = TeamsRequest.Parse("Write to Alex in Teams: Hello!", false)!;
        if (!send.Send || send.Body != "Hei!" || draft.Send ||
            send.Action(false, false) != MessageAction.Send || draft.Action(false, false) != MessageAction.Review ||
            (send with { Body = "The password is fake" }).Action(true, false) != MessageAction.Review)
            throw new Exception("The delivery rule lost the original verb or a sensitive-text guard.");

        using var panel = new Companion(new Preferences(Spoken: false),
            new Shortcuts((_, _, _) => true, _ => { }, "", ""))
        {
            ShowActivated = false, ShowInTaskbar = false, Topmost = false, Opacity = 0, Left = -20000, Top = -20000
        };
        int sent = 0, drafts = 0;
        Task Commit(bool submit, CancellationToken current)
        {
            current.ThrowIfCancellationRequested();
            if (submit) sent++;
            else drafts++;
            return Task.CompletedTask;
        }
        try
        {
            await panel.WithVerifiedTeamsAsync(send, target, chat, false, default, Commit);
            await panel.WithVerifiedTeamsAsync(draft, target, chat, false, default, Commit);
            if (sent != 1 || drafts != 1 || panel.Options.Children.Count != 0)
                throw new Exception("An explicit send or draft needed a redundant action.");
            try
            {
                await panel.WithVerifiedTeamsAsync(send, target, chat with { Recipient = "Bob Example" }, false, default, Commit);
                throw new Exception("The wrong person passed the delivery guard.");
            }
            catch (TeamsLookupException error) when (error.Step == TeamsStep.WrongChat) { }
            try
            {
                await panel.WithVerifiedTeamsAsync(send, target, chat, false, new CancellationToken(true), Commit);
                throw new Exception("Cancelled delivery ran.");
            }
            catch (OperationCanceledException) { }
            await panel.WithVerifiedTeamsAsync(send, target, chat with { Occupied = true }, false, default, Commit);
            if (panel.Options.Children.OfType<Button>().Any(b => Equals(b.Content, "Send to Alex Example")))
                throw new Exception("An existing draft exposed a send button.");
            await panel.WithVerifiedTeamsAsync(send, target, chat, true, default, Commit);
            var button = panel.Options.Children.OfType<Button>().Single(b => Equals(b.Content, "Send to Alex Example"));
            if (sent != 1 || drafts != 1) throw new Exception("An uncertain action ran without review.");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (sent != 2 || drafts != 1) throw new Exception("A review dispatched more than once.");
        }
        finally { panel.Close(); }
        Console.WriteLine("Synthetic Teams sends, drafts, stale recipients, cancellation, review and duplicate clicks passed.");
    }

    internal static void Run()
    {
        const string title = "Chat | Johan Example | Company | Work | Microsoft Teams";
        (string, string)[] rows = [("menur123", "Chat Johan Example Borte Utkast")];
        static void Reject(TeamsStep reason, string name, params (string, string)[] test)
        {
            try { TeamsChat.FindRow(title, name, test); }
            catch (TeamsLookupException error) when (error.Step == reason) { return; }
            throw new Exception($"Expected Teams lookup to report {reason}.");
        }
        var log = new TeamsTrace();
        var different = title.Replace("Johan Example", "Other Person");
        var found = TeamsChat.FindRow(different, "johan", [.. rows,
            ("menur456", "Chat Johan Example og Kari Nord Borte"),
            ("menur789", "Chat Kari Nord, Johan Example"),
            ("menur444", "Chat Johanna Example Away"),
            ("menur333", "Chat Johan-Erik Example Away")], log);
        if (found.Recipient != "Johan Example" || TeamsChat.IsOpen(different, found.Recipient) ||
            !TeamsChat.IsOpen(title, found.Recipient) || !log.Describe().Contains("5 rows · 1 match") ||
            log.Describe().Contains("Example") || log.Describe().Contains("Johan") || log.Describe().Contains("Work"))
            throw new Exception("First-name discovery confused active and visible chats or logged customer data.");
        Reject(TeamsStep.NoMatch, "Johan", ("menur3", "Chat Johan og Sam Available"));
        Reject(TeamsStep.NoMatch, "Johan", ("menur3", "Chat Johanna Other Borte"));
        Reject(TeamsStep.NoMatch, "Johan", ("other", "Chat Johan Example Available"));
        Reject(TeamsStep.Ambiguous, "Johan", [.. rows, ("menur456", "Chat Johan Other Borte")]);
        Reject(TeamsStep.Ambiguous, "Johan", [.. rows, ("menur456", "Chat Johan Other Unknown")]);
        Reject(TeamsStep.Ambiguous, "Johan Example", [.. rows, ("menur456", "Chat Johan Example Busy")]);
        Reject(TeamsStep.Unrecognized, "Johan", ("menur3", "Chat Johan Example Unknown"));
        if (TeamsChat.ResolveName(title, "Johan", ["Chat Johan Example Borte Utkast"]) != "Johan Example" ||
            TeamsChat.FindRow(title, "JOHAN EXAMPLE", [.. rows, ("menur456", "Chat Johan Example Smith Busy")]).Row != "menur123" ||
            TeamsChat.FindRow(title, "a\u030ase", [("menur456", "Chat Åse Nord Available Draft")]).Recipient != "Åse Nord" ||
            TeamsChat.ResolveName(title, "Johan", ["Chat Johan Other Borte"]) != null ||
            TeamsChat.ResolveName(title, "Johan", ["Chat Johan Example Away", "Chat Johan Other Borte"]) != null ||
            TeamsChat.ResolveName(different, "Johan", ["Chat Johan Example Available"]) != null ||
            TeamsChat.Workspace(title) == TeamsChat.Workspace(title.Replace("Work", "Personal")))
            throw new Exception("Teams matched an ambiguous contact or mixed up accounts.");
        static void Expect(string text, string recipient, string body, bool send, bool active = false)
        {
            if (TeamsRequest.Parse(text, active) != new TeamsRequest(recipient, body, send))
                throw new Exception($"Incorrect local Teams parsing for {text}");
        }

        const string requested = "Åpne Teams, send en melding til Johan - kommer du inn?";
        Expect(requested, "Johan", "kommer du inn?", true);
        if (TeamsRequest.Parse($"“{requested}”", false) is not { RequireReview: true, Recipient: "Johan", Body: "kommer du inn?" })
            throw new Exception("A quoted example could submit automatically.");
        Expect("Åpne Microsoft Teams og send melding til Johan Moen – kommer du inn?",
            "Johan Moen", "kommer du inn?", true);
        Expect("åpne teams send en melding til johan kommer du inn?", "johan", "kommer du inn?", true);
        Expect("Åpne Teams. Send en melding til Johan, kommer du inn?", "Johan", "kommer du inn?", true);
        Expect("Åpne Teams. Send en melding til Johan. Kommer du inn?", "Johan", "Kommer du inn?", true);
        Expect("Kan du sende en melding til Åse på Teams og si «Er du der?»", "Åse", "Er du der?", true);
        foreach (string text in new[] {
            "Skriv til Johan på Teams: «Hei, hvordan går det?»",
            "Skriv til Johan på Teams: Hei, hvordan går det?",
            "Skriv til Johan på Teams «Hei, hvordan går det?»",
            "Skriv til Johan på Teams. Hei, hvordan går det?",
            "Skriv til Johan på Teams Hei, hvordan går det?"
        })
        {
            Expect(text, "Johan", "Hei, hvordan går det?", false);
            Expect(text, "Johan", "Hei, hvordan går det?", false, true);
        }
        Expect("Skriv til Ole-Johan på Teams: Hei  der!", "Ole-Johan", "Hei  der!", false);
        Expect("Send en melding til Johan", "Johan", "", false, true);
        Expect("Open Teams, then send a message to Johan - are you coming in?", "Johan", "are you coming in?", true);
        Expect("Please send a direct message on Teams to Anne-Marie O’Neill saying “Can you come in?”",
            "Anne-Marie O’Neill", "Can you come in?", true);
        Expect("Send Johan a message in Teams: Hi!", "Johan", "Hi!", true);
        Expect("Draft a message to Chris: Don't forget to open Mattermost.", "Chris", "Don't forget to open Mattermost.", false, true);
        Expect("In Teams, message Johan: Click Send and then open Notepad", "Johan", "Click Send and then open Notepad", false);

        foreach (string text in new[] {
            "Åpne Teams", "Open Microsoft Teams", "What is Teams?", "Send a message to Johan: Hello",
            "Message Johan: I use Teams.", "Åpne Mattermost, send en melding til Johan: Hei!",
            "Message Johan in Mattermost: Open Teams", "Open Calculator", "Next tab"
        })
            if (TeamsRequest.Parse(text, false) != null) throw new Exception("Teams claimed an unrelated command.");
        if (TeamsRequest.Parse("Open Mattermost, send a message to Johan: Hi", true) != null)
            throw new Exception("The foreground overrode an explicit app.");
        foreach (string text in new[] {
            "Ikke send melding til Johan på Teams: hei", "Åpne Teams, ikke send en melding til Johan - Hei!",
            "Open Teams, do not send a message to Johan: hi", "Send a message to Johan and Sam in Teams: Hi",
            "Send a message to Johan, Sam in Teams: Hi", "Teams, send en melding til Johan, ikke Kari",
            "Send en melding til Johan eller Kari på Teams: Hei", "Teams, send til @all: hello",
            "Åpne Teams, send en melding til Johan og Kari - kommer du inn?", "Teams, message Johan: /logout",
            "Open Teams then send a message to Alex in Mattermost: Hello", "Teams, message Johan: «Hello",
            "Teams, message Johan: one\ntwo", "Teams, send a message to Chris: \u202eText",
            "Teams, send a message to Chris: " + new string('x', 501),
            "Teams, send a message to Anne- Marie: Hello",
            "In Teams, send a message to Alex: Hi, wait, don't send it.",
            "Teams, send to Alex: Hi then send a message to another user",
            "Teams, send to Alex: “Hello” and tell Mia “Bye”",
            "Send til Alex på Teams: Hei, vent, ikke send den",
            "Send melding til Alex på Teams: Hei, avbryt",
            "Send til Alex på Teams: hei, og send til Bea",
            "Teams, send to Alex: if he is available",
            "Teams, send to Alex: Hi via Slack",
            "Teams, send to Alex if ready: Hi",
            "Plan: send a message to Alex in Teams: Hi"
        })
            if (TeamsRequest.Parse(text, false) is not { Recipient: "", Body: "", Send: false })
                throw new Exception($"Unsafe Teams request was not held locally for {text}");
        Console.WriteLine("Teams Norwegian and English parsing, local routing and recipient safeguards passed.");
    }
}
