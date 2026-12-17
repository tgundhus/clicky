using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Clicky;

internal static class TurnChecks
{
    private const string Team = "https://chat.example.org/design";
    private static readonly Destination Chat = new(23, 45, "Mattermost");

    private sealed class Editor : IDraftEditor
    {
        public int Lookups;
        public bool LoseReceipt;
        public string? Written;

        public Task<Executor.DraftPreview> PrepareAsync(Destination target, MattermostRequest draft, string? workspace,
            CancellationToken token)
        {
            if (target != Chat || (workspace != null && workspace != Team)) throw new Exception("Wrong target.");
            return Task.FromResult(new Executor.DraftPreview((ulong)++Lookups, Team, "@pat"));
        }

        public Task SubmitAsync(Destination target, Executor.DraftPreview preview, string body, CancellationToken token) =>
            throw new Exception("A draft continuation attempted submission.");

        public Task PlaceAsync(Destination target, Executor.DraftPreview preview, string body, bool forSend, CancellationToken token)
        {
            if (forSend || Written != null || target != Chat || preview.Handle != "@pat" || preview.Sequence != (ulong)Lookups)
                throw new Exception("Repeated or outdated placement.");
            Written = body;
            if (LoseReceipt) throw new InvalidOperationException("Check the message box.");
            return Task.CompletedTask;
        }
    }

    internal static async Task RunAsync()
    {
        if (!Companion.CanUseTranscript(Chat, Chat, 24, 23) || !Companion.CanUseTranscript(Chat, Chat, 24, 24) ||
            Companion.CanUseTranscript(Chat, Chat, 24, 25) || Companion.CanUseTranscript(Chat, Chat, 24, 0) ||
            Companion.CanUseTranscript(Chat, new(23, 99, "Mattermost"), 24, 23))
            throw new Exception("Unexpected foreground change accepted during speech review.");

        var editor = new Editor();
        using var panel = new Companion(new Preferences(Spoken: false, AutoDraft: true),
            new Shortcuts((_, _, _) => true, _ => { }, "", ""), editor)
        {
            Opacity = 0, ShowActivated = false, ShowInTaskbar = false, Topmost = false, Left = -20000, Top = -20000
        };
        Button Find(string label) => panel.Options.Children.OfType<Button>().Single(button => Equals(button.Content, label));
        void Click(string label) => Find(label).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        async Task Ask(string message, string? team)
        {
            panel.Request.Text = message;
            if (!await panel.HandleContextAsync(message, Chat, team, default))
                throw new Exception("A draft follow-up escaped to general commands.");
        }
        panel.Show();
        try
        {
            await Ask("Message Pat", Team);
            panel.Request.Text = "Partial";
            panel.SpeechInterrupted("Microphone disconnected.");
            if (panel.Request.Text.Length != 0 || !panel.Answer.Text.Contains("Pat"))
                throw new Exception("A microphone failure dropped the active draft or retained partial audio.");
            await Ask("Open Calculator", Team + "2");
            if (panel.Request.Text != "" || editor.Lookups != 0 || !Find("Copy message").IsEnabled)
                throw new Exception("Expired message text remained executable.");
            Click("Cancel");

            // Without an observed team, require review of the actual destination. Edits keep that review.
            await Ask("Message Pat", null);
            await Ask("Hello", Team);
            if (editor.Written != null || !panel.Answer.Text.Contains(Team[8..]))
                throw new Exception("A two-step draft crossed an unverified workspace.");
            Click("Edit");
            if (panel.Request.Text != "Hello") throw new Exception("The editor lost the draft.");
            await Ask("Hei igjen", Team);
            if (editor.Written != null || !panel.Answer.Text.Contains("Hei igjen") || editor.Lookups != 2)
                throw new Exception("Editing bypassed a required review.");

            editor.LoseReceipt = true;
            var place = Find("Place draft");
            place.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            place.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (editor.Written != "Hei igjen" || !Find("Copy message").IsEnabled ||
                panel.Request.Text != "" || !panel.SessionReport().Contains("0 verified · 1 unverified"))
                throw new Exception("An uncertain draft was retried, lost, or reported as verified.");
        }
        finally { panel.Close(); }
        Console.WriteLine("Speech focus, draft expiry, edit review and lost-receipt checks passed.");
    }
}
