using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;

namespace Clicky;

internal static class BattleChatChecks
{
    internal static async Task RunAsync()
    {
        BattleMatch first = new(new(101, 11, "Battle.net"), "Åse Solberg");
        BattleMatch second = new(new(102, 12, "Battle.net"), "Åse Hansen");
        BattleMatch single = new(new(103, 13, "Battle.net"), "Åse");
        var send = ChatIntent.Parse("Send en melding til Åse på Battle.net: Hei!")!;
        var implicitApp = send with { App = null };
        var other = new Destination(104, 14, "Notepad");
        if (Companion.BattleAction(send, other, first, true) != MessageAction.Send ||
            Companion.BattleAction(send with { Send = false }, other, first, true) != MessageAction.Draft ||
            Companion.BattleAction(send with { Send = false }, other, first, false) != MessageAction.Review ||
            Companion.BattleAction(send with { Paraphrased = true }, first.Target, first, true) != MessageAction.Review ||
            Companion.BattleAction(implicitApp, first.Target, first, true) != MessageAction.Send ||
            Companion.BattleAction(implicitApp, second.Target, first, true) != MessageAction.Review ||
            Companion.BattleAction(implicitApp, other, first, true) != MessageAction.Review)
            throw new Exception("Chat visibility, paraphrasing or a missing app scope changed the delivery rule.");
        if (BattleChat.Unique("Åse", []) != null ||
            BattleChat.Unique("åse", [first]) != first ||
            BattleChat.Unique("ÅSE HANSEN", [first, second]) != second ||
            BattleChat.Unique("Åse", [first, second]) != null ||
            BattleChat.Unique("Åse", [first, single]) != null ||
            BattleChat.Unique("Åse", [single]) != null ||
            BattleChat.Unique("Åse Solberg", [first, first]) != null ||
            BattleChat.Unique("Ase", [first]) != null ||
            BattleChat.Unique("Ås", [first]) != null ||
            BattleChat.Unique("Solberg", [first]) != null ||
            BattleChat.Unique("Åse Sol", [first]) != null ||
            BattleChat.Unique("Åse", [first with { DisplayName = "Åse og Jens" }]) != null ||
            BattleChat.Unique("Åse", [first with { DisplayName = "Åse \u202eJens" }]) != null ||
            await BattleChat.FindAsync("", default) != null)
            throw new Exception("Battle.net must resolve one exact name or a unique whole first name.");

        try { await BattleChat.FindAsync("Åse", new CancellationToken(true)); }
        catch (OperationCanceledException) { return; }
        throw new Exception("Canceled Battle.net discovery should not inspect open chats.");
    }

    // Explicit opt-in, local and read-only. Never print a contact, message, or window title.
    internal static async Task CheckLiveAsync(string name)
    {
        var clock = Stopwatch.StartNew();
        var match = await BattleChat.FindAsync(name, default);
        if (match == null || match.Target.Window == 0 || match.Target.ProcessId <= 0 ||
            match.Target.Name != "Battle.net" || BattleChat.Unique(name, [match]) != match)
            throw new Exception("No unique Battle.net conversation matched.");
        await Executor.Shared.CheckBattleAsync(match, default);
        Console.WriteLine($"Verified the Battle.net contact header and composer in {clock.ElapsedMilliseconds} ms.");

        // Exercise the full Norwegian route from an unrelated app up to the review only.
        // Use an isolated profile, with no network provider or shortcut bindings.
        if (name.Contains(' ')) return;
        var settings = new Preferences(Context: true, Spoken: false, AutoAsk: false, RememberAccounts: false);
        if (settings.HasProvider) throw new Exception("A local review cannot use a provider.");
        using var panel = new Companion(settings, new Shortcuts((_, _, _) => true, _ => { }, "", ""))
        {
            ShowActivated = false, ShowInTaskbar = false, Topmost = false, Opacity = 0, Left = -20000, Top = -20000,
            CaptureForCheck = (_, _) => throw new Exception("No screen capture expected.")
        };
        panel.Show();
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            clock.Restart();
            panel.RunQuestionFixture($"Kan du sende melding til {name} og spørre om han har noen planer for jul?",
                new Destination(113, 432, "Codex"));
            while (panel.Request.IsReadOnly) await Task.Delay(5, deadline.Token);
            if (panel.Answer.Text != $"Battle.net · {match.DisplayName}\n“Har du noen planer for jul?”" ||
                !panel.Options.Children.OfType<Button>().Any(b => Equals(b.Content, "Send til " + match.DisplayName)))
                throw new Exception("The signed chat and the local message review did not agree.");
            Console.WriteLine($"Norwegian command to verified local review in {clock.ElapsedMilliseconds} ms. No action selected.");
        }
        finally { panel.Close(); }
    }
}
