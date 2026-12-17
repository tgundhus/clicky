using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;

namespace Clicky;

internal static class MattermostChecks
{
    // This fixture never starts Glide, registers keys, opens a chat or talks to a provider.
    private sealed class Editor : IDraftEditor
    {
        public int Lookups, Writes, Submissions;
        public bool ForSend, LoseReceipt;
        public CancellationTokenSource? AfterPlacement;
        public string? Recipient;
        public string? Text;
        public bool Ambiguous;
        public string Workspace = "https://chat.example.org/team";
        public string Handle = "@alex_morgan";
        public CancellationTokenSource? Interrupt;

        public Task<Executor.DraftPreview> PrepareAsync(Destination target, MattermostRequest draft,
            string? workspace, CancellationToken token)
        {
            Lookups++;
            Recipient = draft.Recipient;
            if (Ambiguous && !draft.Recipient.StartsWith('@')) throw new Executor.RecipientException(true);
            if (Text != null) throw new InvalidOperationException("Existing draft");
            Interrupt?.Cancel();
            return Task.FromResult(new Executor.DraftPreview(1, Workspace, Handle));
        }

        public Task PlaceAsync(Destination target, Executor.DraftPreview preview, string body, bool forSend, CancellationToken token)
        {
            if (preview.Handle != Handle || preview.Workspace != Workspace || Text != null)
                throw new Exception("An unverified draft reached the editor.");
            Writes++;
            Text = body;
            ForSend = forSend;
            AfterPlacement?.Cancel();
            return Task.CompletedTask;
        }

        public Task SubmitAsync(Destination target, Executor.DraftPreview preview, string body, CancellationToken token)
        {
            if (!ForSend || preview.Handle != Handle || preview.Workspace != Workspace || body != Text ||
                target != new Destination(1, 42, "Mattermost") || token.IsCancellationRequested)
                throw new Exception("Submission lacked its matching verified placement.");
            ForSend = false;
            Submissions++;
            if (LoseReceipt) throw new InvalidOperationException("Response lost");
            return Task.CompletedTask;
        }
    }

    internal static async Task CheckConversationAsync()
    {
        var target = new Destination(1, 42, "Mattermost");
        var editor = new Editor();
        const string workspace = "https://chat.example.org/team";
        const string message = "Hei, er du noe ledig i kveld?";
        Companion Panel(bool direct = true) => new(new Preferences(Spoken: false, RememberAccounts: false, AutoDraft: direct),
            new Shortcuts((_, _, _) => true, _ => { }, "", ""), editor)
            { ShowActivated = false, ShowInTaskbar = false, Topmost = false, Opacity = 0, Left = -20000, Top = -20000 };

        using var panel = Panel();
        async Task Ask(string text, string? team = workspace, CancellationToken token = default)
        {
            if (!panel.IsVisible) panel.Show();
            if (!await panel.HandleContextAsync(text, target, team, token))
                throw new Exception("A Mattermost turn escaped local handling.");
        }
        try
        {
            await Ask("Find Alex in Mattermost");
            await Ask("Message Anne, wait");
            await Ask("Message Anne, send to Bob");
            if (editor.Lookups != 0) throw new Exception("An ambiguous request reached the editor.");
            await Ask("Open Mattermost, then find Alex Morgan, write a message");
            if (editor.Lookups != 0 || !panel.Answer.Text.Contains("Alex Morgan")) throw new Exception("Missing body prompt.");
            await Ask(message);
            if (editor.Text != message || editor.Writes != 1 || editor.Submissions != 0 || editor.ForSend || panel.IsVisible)
                throw new Exception("A complete, unambiguous request should produce one unsent draft and dismiss.");
            try { await Ask("Message Alex Morgan: Hi"); throw new Exception("An existing draft was replaced."); }
            catch (InvalidOperationException error) when (error.Message == "Existing draft") { }
            if (editor.Text != message || editor.Writes != 1) throw new Exception("The previous draft changed.");

            editor.Text = null;
            editor.Ambiguous = true;
            await Ask("Skriv til Alex: " + message);
            await Ask("@all");
            if (editor.Writes != 1 || !panel.Answer.Text.Contains("@username")) throw new Exception("Recipient was ambiguous.");
            await Ask("@alex_morgan");
            if (editor.Writes != 2 || editor.Text != message) throw new Exception("Correction lost the unsent body.");
            editor.Text = null;
            editor.Ambiguous = false;
            await Ask("Message Alex Morgan");
            await Ask(message, workspace + "2");
            if (editor.Writes != 2) throw new Exception("A continuation crossed workspaces.");

            editor.Workspace += "2";
            try { await Ask("Message Alex Morgan: Hi"); throw new Exception("Wrong workspace accepted."); }
            catch (InvalidOperationException error) when (error.Message.Contains("workspace changed")) { }
            editor.Workspace = workspace;
            try { await Ask("Message @alex2: Hi"); throw new Exception("Wrong username accepted."); }
            catch (InvalidOperationException error) when (error.Message.Contains("username changed")) { }
            using var cancel = new CancellationTokenSource();
            editor.Interrupt = cancel;
            try { await Ask("Message Alex Morgan: Hi", workspace, cancel.Token); throw new Exception("Cancellation failed."); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            editor.Interrupt = null;
            if (editor.Writes != 2) throw new Exception("Interrupted request wrote a draft.");
            await Ask("Vis ytelse");
            if (!panel.Answer.Text.Contains("2 verified · 0 unverified") ||
                !panel.Answer.Text.Contains("Username requests · 1") || panel.Answer.Text.Contains("alex", StringComparison.OrdinalIgnoreCase) ||
                panel.Answer.Text.Contains(message))
                throw new Exception("Draft metrics lost an outcome or included request content.");
        }
        finally { panel.Close(); }

        using var review = Panel(false);
        review.Show();
        try
        {
            editor.Handle = "@tom_morgan";
            await review.HandleContextAsync("Message Tom Morgan: Hello", target, workspace, default);
            if (editor.Recipient != "Tom Morgan" || editor.Writes != 2 || !review.Answer.Text.Contains(editor.Handle) ||
                !review.Answer.Text.Contains("chat.example.org/team"))
                throw new Exception("Review did not preserve the full identity.");
            var place = review.Options.Children.OfType<Button>().Single(button => Equals(button.Content, "Place draft"));
            place.RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
            place.RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
            if (editor.Writes != 3 || editor.Text != "Hello") throw new Exception("Repeated review duplicated a draft.");
        }
        finally { review.Close(); }

        editor = new Editor();
        using var send = Panel(false);
        send.Show();
        try
        {
            async Task Request(string text, CancellationToken token = default)
            {
                if (!send.IsVisible) send.Show();
                if (!await send.HandleContextAsync(text, target, workspace, token)) throw new Exception("Escaped local send.");
            }
            await Request("Send en melding til Alex Morgan: «Hei!»");
            if (editor.Writes != 1 || editor.Submissions != 1 || editor.Text != "Hei!" || send.IsVisible)
                throw new Exception("Explicit send did not submit exactly once.");
            try { await Request("Send to @alex_morgan: Hello"); throw new Exception("Existing draft was replaced."); }
            catch (InvalidOperationException error) when (error.Message == "Existing draft") { }
            editor.Text = null;
            using var interrupted = new CancellationTokenSource();
            editor.AfterPlacement = interrupted;
            try { await Request("Send to @alex_morgan: Hello", interrupted.Token); throw new Exception("Ignored cancellation."); }
            catch (OperationCanceledException) when (interrupted.IsCancellationRequested) { }
            if (editor.Submissions != 1 || editor.Writes != 2) throw new Exception("Sent after cancellation.");
            editor.AfterPlacement = null;
            editor.LoseReceipt = true;
            editor.Text = null;
            try { await Request("Send to @alex_morgan: Hi"); throw new Exception("Expected unverified submission."); }
            catch (InvalidOperationException error) when (error.Message.Contains("confirm submission")) { }
            if (editor.Submissions != 2 || editor.Writes != 3) throw new Exception("Repeated an uncertain send.");
            editor.LoseReceipt = false;
            editor.Text = null;
            await Request("Send a message to Alex Morgan");
            await Request("Hello");
            if (editor.Writes != 3 || !send.Options.Children.OfType<Button>().Any(b => Equals(b.Content, "Send to @alex_morgan")))
                throw new Exception("An incomplete command silently sent a follow-up.");
            var approve = send.Options.Children.OfType<Button>().Single(b => Equals(b.Content, "Send to @alex_morgan"));
            approve.RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
            approve.RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent));
            if (editor.Submissions != 3 || editor.Writes != 4 || editor.Text != "Hello")
                throw new Exception("Submission did not consume a single approval.");
        }
        finally { send.Close(); }
        Console.WriteLine("Synthetic draft and send, corrections, workspace changes, interruption and one-use submission passed.");
    }

    internal static void Run()
    {
        static void Expect(string text, bool active, string recipient, string body, bool send = false)
        {
            if (MattermostRequest.Parse(text, active) != new MattermostRequest(recipient, body, send))
                throw new Exception($"Unexpected local Mattermost draft for {text}");
        }

        Expect("Write a message to Alex Morgan, one of the people in Mattermost, and say, 'What are you up to?'",
            false, "Alex Morgan", "What are you up to?");
        Expect("write a message to alex morgan one of the people in matter most and say what are you up to",
            false, "alex morgan", "what are you up to");
        Expect("Open Mattermost, then find Alex Morgan, send a message.", false, "Alex Morgan", "", true);
        Expect("open matter most then find alex morgan and send a message saying hi there",
            false, "alex morgan", "hi there", true);
        Expect("DM @alex.m: Keep My Case!", true, "@alex.m", "Keep My Case!");
        Expect("Message Tom: Hello", true, "Tom", "Hello");
        Expect("Message Tora Johansen: Hei", true, "Tora Johansen", "Hei");
        Expect("Message Ford, are you free?", true, "Ford", "are you free?");
        Expect("DM Tilly: Hi", true, "Tilly", "Hi");
        Expect("Message Tom J. saying Hey", true, "Tom J.", "Hey");
        Expect("DM @alex.no: Hi", true, "@alex.no", "Hi");
        Expect("DM @john.s.: Hello", true, "@john.s.", "Hello");
        Expect("Skriv til Tor-Arne på Mattermost: Hei!", false, "Tor-Arne", "Hei!");
        Expect("Send en melding til Tilde på Mattermost og si hei", false, "Tilde", "hei", true);
        Expect("Write a message to Tom Morgan, who is in Mattermost, and say hello", false, "Tom Morgan", "hello");
        Expect("Skriv til Tora, som er på Mattermost, og si hei", false, "Tora", "hei");
        Expect("Message Tom: Wait.", true, "Tom", "Wait.");
        Expect("Message Anne and say wait", true, "Anne", "wait");
        Expect("Message Alex: don't open that", true, "Alex", "don't open that");
        Expect("Tell Alex in Mattermost that I'm running late.", false, "Alex", "I'm running late.");
        Expect("Tell Alex in Mattermost: Wait.", true, "Alex", "Wait.");
        Expect("Message Tom, don't forget the meeting.", true, "Tom", "don't forget the meeting.");
        Expect("Could you please send a direct message to Anne-Marie O’Neil on Mattermost saying “I'm in.”",
            false, "Anne-Marie O’Neil", "I'm in.", true);
        Expect("Please write a message to Alex Morgan and say what are you up to?", true,
            "Alex Morgan", "what are you up to?");
        Expect("In Mattermost, message Søren ‘Ready?’", false, "Søren", "Ready?");
        Expect("Message Alex Morgan", true, "Alex Morgan", "");
        Expect("Open Mattermost, find Alex and write a message saying hello", false, "Alex", "hello");
        Expect("Open Mattermost. Then find Alex. Send him a message saying hello.", false, "Alex", "hello.", true);
        Expect("Send Alex Morgan a message in Mattermost saying See you!", false, "Alex Morgan", "See you!", true);
        Expect("Draft a message to Alex that says \"Please don't send anything.\"", true, "Alex", "Please don't send anything.");
        Expect("Message Alex, what are you doing?", true, "Alex", "what are you doing?");
        Expect("message alex what are you doing", true, "alex", "what are you doing");
        Expect("Message Alex that I'm on my way!", true, "Alex", "I'm on my way!");
        Expect("Message Alex, see you at 14:30!", true, "Alex", "see you at 14:30!");
        Expect("Send a message in Mattermost to Ana saying Ça va?", false, "Ana", "Ça va?", true);
        Expect("Message Alex, what do you say about meeting at 16:30?", true,
            "Alex", "what do you say about meeting at 16:30?");
        Expect("Send a DM to Åse, Hei, er du ledig?", true, "Åse", "Hei, er du ledig?", true);
        Expect("Open Mattermost, then message Alex, møtes vi kl. 12?", false, "Alex", "møtes vi kl. 12?");
        Expect("Skriv en melding til Håkon Østby, en av personene i Mattermost, og si: «Hva driver du med?»",
            false, "Håkon Østby", "Hva driver du med?");
        Expect("Kan du sende en melding til Åse på Mattermost og si We're on for Friday?", false,
            "Åse", "We're on for Friday?", true);
        Expect("Åpne Mattermost, finn Håkon Østby, send en melding.", false, "Håkon Østby", "", true);
        Expect("åpne matter most og finn åse og send henne en melding som sier hei hva skjer",
            false, "åse", "hei hva skjer", true);
        Expect("Åpne Mattermost og søk opp Pia. Skriv en melding med teksten: Hei der!", false, "Pia", "Hei der!");
        Expect("Skriv til @test.bruker at jeg er på vei.", true, "@test.bruker", "jeg er på vei.");
        Expect("Send Alex en melding i Mattermost: Déjà vu  på Café Øst?", false, "Alex", "Déjà vu  på Café Øst?", true);
        Expect("Skriv en melding til Ada, ses vi i morgen?", true, "Ada", "ses vi i morgen?");
        Expect("Skriv en melding til Ada og spør hva som skjer", true, "Ada", "hva som skjer");
        Expect("skriv til ada hva driver du med", true, "ada", "hva driver du med");
        Expect("Skriv til Ada og si at jeg er på vei.", true, "Ada", "jeg er på vei.");
        Expect("Skriv en melding på Mattermost til Ada: Hei æøå!", false, "Ada", "Hei æøå!");
        Expect("Skriv til Per på Mattermost", false, "Per", "");
        Expect("Kan du skrive en melding til Øyvind?", true, "Øyvind", "");
        Expect("hei glide, gå til mattermost og send en beskjed til jon om at vi er klare", false, "jon", "vi er klare", true);
        Expect("Send til @alex_morgan på Mattermost - Hei", false, "@alex_morgan", "Hei", true);
        Expect("Send to Alex in Mattermost: Hello", false, "Alex", "Hello", true);
        Expect("Write to Alex: “Please send this”", true, "Alex", "Please send this");
        Expect("Send to Alex: Wait, don't send", true, "", "");
        Expect("Send en melding til Alex: Hei, vent, ikke send", true, "", "");
        Expect("Send a message to Alex and ask if he has plans", true, "", "");
        Expect("Send a message to Alex and ask him about his plans", true, "", "");
        Expect("Send a message to Alex later: Hi", true, "", "");
        Expect("Send a message to Alex at 9: Hi", true, "", "");
        Expect("Send to Alex: Hi “there", true, "", "");
        Expect("Send a message to Alex and ask “Can you come?”", true, "Alex", "Can you come?", true);
        var apps = new AppCatalog([new("Mattermost", "Synthetic.Chat", "", @"C:\Apps\Mattermost.exe", "")]);
        if (WorkflowPlan.Parse("Open Calculator then open Mattermost and send a message to Alex: Hello",
                new(123, 123, "Editor"), apps, new(), [])?.Steps[^1].Draft is not { Send: true, Body: "Hello" })
            throw new Exception("A multi-step command dropped explicit send intent.");

        foreach (string text in new[] { "open Mattermost", "what is Mattermost?", "next tab", "find", "open mail", "write a poem",
            "Åpne Mattermost", "gå til neste fane", "skriv en vits", "finn innstillinger", "fortell meg om været",
            "Tell me about Mattermost", "Tell Duet to describe Mattermost", "Tell Alex: hello" })
            if (MattermostRequest.Parse(text, true) != null) throw new Exception("An unrelated request became a draft.");
        foreach (string text in new[] { "message Alex: Hello", "send a message to Alex", "write a message in Teams",
            "Skriv en melding til Alex på Teams", "Skriv til Åse: Hei!" })
            if (MattermostRequest.Parse(text, false) != null) throw new Exception("A message outside Mattermost became a draft.");
        foreach (string text in new[]
        {
            "Don't message Alex saying hi", "Never send a message to Alex", "Message Alex and Sam: Hi",
            "Message Alex, Sam: Hi", "Message @all: Hello", "Message #team: Hello", "Message @alex: /logout",
            "Find Alex in Mattermost", "Find Alex in Mattermost saying hi", "Open Mattermost, then find Alex",
            "Message Alex, wait", "Message Alex, don't.", "Message Alex, Bob and Chris", "Skriv til Alex, avbryt",
            "Message Rosa, send to Alex", "Message Anne, click send", "Skriv til Alex, send til Tora",
            "Message Alex: Hi! Then, click send", "Message Alex: Hello. Then, send this to Bob.",
            "Message @channel: Hello", "Message @everyone: Hi", "Message @here: Hello", "Message @all.: Hi",
            "Message Sam: hello and then delete everything", "Message Sam: 'hello' then click send",
            "Message Sam: hello\nclick send", "Message Alex: hello\u2028click send",
            "Message Sam: 'hello' and send a message to 'Alex'", "Message @alex: hello\tworld",
            "Message Sam, Alex and Chris: Hi", "Message Sam, @other: Hi", "Message Sam, Pat saying hi",
            "Message Sam, Alex", "Skriv til Per, ikke Kari", "Skriv til Lars i Teams: Hei",
            "Skriv til @.bruker: hei", "Skriv til Ola eller Kari: Hei", "Skriv til Ola og Kari at det er fint",
            "Ikke send melding til Lars: hei", "Skriv ikke en melding til Alex", "Skriv aldri til Per: Hei",
            "Send en melding til Ola, Kari: Hei", "Skriv til @all: Hei", "Skriv til Ida: «/logout»",
            "Skriv til Åse: hei og deretter slett meldingen", "Skriv til Åse: hei\u200b",
            "Message @alex: " + new string('a', 501), "Message @" + new string('a', 65) + ": Hi"
        })
            Expect(text, true, "", "");
        Expect("Message Alex: let’s use Mattermost", false, "", "");
        Expect("Ikke skriv til Alex på Mattermost: hei", false, "", "");
        foreach (string body in new[] { "", " ", " /logout", "one\ntwo", "one\u2029two", "Hi\u200e", new string('a', 501) })
            if (MattermostRequest.IsPlainBody(body)) throw new Exception("Unsafe follow-up draft accepted.");
        if (!MattermostRequest.IsPlainBody(new string('æ', 500))) throw new Exception("Valid follow-up draft was blocked.");
    }
}
