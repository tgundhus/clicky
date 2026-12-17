using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Clicky;

internal static class QuestionFlowChecks
{
    private static readonly Destination Game = new(563891, 984738, "Wow");
    private const string Quest = "Show me a guide for my current quest";
    private const string Ordinary = "How far away is Saturn?";
    private const string Model = "fixture-vision";
    private const string VersionQuestion = "Hi, I'm playing World of Warcraft. What game version do you think I'm playing, or are you able to tell the version?";
    private const string VersionFollowUp = "What version do you think I’m playing?";
    private const string GameBuild = "1.60.1.71427";

    internal static async Task RunAsync()
    {
        // Exercise the actual chat HTTP client against a disposable IPv4 loopback endpoint.
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        string root = $"http://127.0.0.1:{((IPEndPoint)reservation.LocalEndpoint).Port}/v1/";
        reservation.Stop();
        using var gateway = new HttpListener();
        gateway.Prefixes.Add(root);
        gateway.Start();
        var next = gateway.GetContextAsync();
        var local = new Preferences(Spoken: false, Client: "server", LocalModel: Model, LocalEndpoint: root + "chat/completions");
        if (!local.AutoAsk || !local.ShareWindow || !local.RecentChat || !local.ServerSelected)
            throw new Exception("A selected server must default to automatic questions and relevant screenshots.");
        using var panel = new Companion(local, new Shortcuts((_, _, _) => true, _ => { }, "", ""))
        {
            ShowActivated = false, ShowInTaskbar = false, Topmost = false, Opacity = 0, Left = -20000, Top = -20000
        };

        var current = Game;
        int captures = 0, evidenceReads = 0;
        byte[] jpeg = [];
        string expectedUrl = "";
        panel.CaptureForCheck = (target, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (target != current) throw new Exception("An unrelated window was requested.");
            jpeg = Frame(++captures);
            expectedUrl = "data:image/jpeg;base64," + Convert.ToBase64String(jpeg);
            return Task.FromResult(jpeg);
        };
        panel.EvidenceForCheck = (target, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (target != current) throw new Exception("Metadata belongs to a different window.");
            evidenceReads++;
            return Task.FromResult($"Wow.exe version {GameBuild}.");
        };
        Button? Option(string title) => panel.Options.Children.OfType<Button>().SingleOrDefault(b => Equals(b.Content, title));
        void Click(string title) => (Option(title) ?? throw new Exception($"Missing button '{title}'."))
            .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        async Task IdleAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (panel.Request.IsReadOnly && !next.IsCompleted) await Task.Delay(5, deadline.Token);
            if (next.IsCompleted) throw new Exception("An unexpected question reached the test provider.");
        }

        async Task<JsonElement> ReceiveAsync(string answer, int turns = 2)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var context = await next.WaitAsync(timeout.Token);
            next = gateway.GetContextAsync();
            using var response = context.Response;
            var request = context.Request;
            if (request.HttpMethod != "POST" || request.Url?.AbsolutePath != "/v1/chat/completions" ||
                request.Headers["Authorization"] != null || !request.IsLocal)
                throw new Exception("Unexpected transport or credentials on a local question.");
            byte[] body = new byte[65536];
            int count = await request.InputStream.ReadAtLeastAsync(body, body.Length, false, timeout.Token);
            if (count == body.Length) throw new Exception("Unexpectedly large fixture payload.");
            using var json = JsonDocument.Parse(body.AsMemory(0, count));
            var messages = json.RootElement.GetProperty("messages");
            if (json.RootElement.GetProperty("model").GetString() != Model || messages.GetArrayLength() != turns ||
                messages[turns - 1].GetProperty("role").GetString() != "user")
                throw new Exception($"Unexpected model or message list. Expected {turns} messages, got {messages.GetArrayLength()}.");
            int priorCharacters = messages.EnumerateArray().Skip(1).Take(turns - 2)
                .Sum(message => message.GetProperty("content").GetString()!.Length);
            if (turns > 22 || priorCharacters > 4000)
                throw new Exception("Recent conversation exceeded ten pairs or 4,000 characters.");
            byte[] result = JsonSerializer.SerializeToUtf8Bytes(new { choices = new[] { new { message = new { content = answer } } } });
            response.ContentType = "application/json";
            response.ContentLength64 = result.Length;
            await response.OutputStream.WriteAsync(result, timeout.Token);
            response.Close();
            await IdleAsync();
            return messages.Clone();
        }

        async Task ExchangeAsync(ChatTurn turn, bool visual, ChatTurn[]? history = null, bool spoken = false)
        {
            history ??= [];
            int before = captures, reads = evidenceReads;
            panel.RunQuestionFixture(turn.Request, current, spoken);
            var messages = await ReceiveAsync(turn.Reply, 2 + 2 * history.Length);
            for (int index = 0; index < history.Length; index++)
            {
                // Exact text and role checks also forbid re-sending old screenshots or metadata blocks.
                var user = messages[1 + index * 2];
                var assistant = messages[2 + index * 2];
                if (user.GetProperty("role").GetString() != "user" || user.GetProperty("content").GetString() != history[index].Request ||
                    assistant.GetProperty("role").GetString() != "assistant" || assistant.GetProperty("content").GetString() != history[index].Reply)
                    throw new Exception("A follow-up lost its question, answer or role ordering.");
            }
            string receipt = panel.Asked.Text;
            if (!receipt.Contains(Model) || !panel.Asked.IsVisible || panel.Answer.Text != turn.Reply ||
                history.Length == 0 && receipt.Contains("prior turn") ||
                history.Length == 1 && !receipt.Contains("1 prior turn") ||
                history.Length > 1 && !receipt.Contains($"{history.Length} prior turns"))
                throw new Exception("The question receipt did not reflect the provider or history sent.");
            var content = messages[1 + history.Length * 2].GetProperty("content");
            if (!visual)
            {
                if (captures != before || evidenceReads != reads || !receipt.Contains("Text only") ||
                    content.GetString() != turn.Request)
                    throw new Exception("A text follow-up captured a window, requested metadata or lost the answer.");
                return;
            }
            string metadata = content[1].GetProperty("text").GetString() ?? "";
            if (captures != before + 1 || evidenceReads != reads + 1 || content.GetArrayLength() != 3 ||
                content[0].GetProperty("text").GetString() != turn.Request || !metadata.Contains("World of Warcraft") ||
                !metadata.Contains(GameBuild) || !metadata.Contains(spoken ? "Norwegian" : "English") ||
                content[2].GetProperty("image_url").GetProperty("url").GetString() != expectedUrl ||
                !receipt.Contains("World of Warcraft") || !receipt.Contains("screenshot") || jpeg.Any(b => b != 0) ||
                panel.SessionReport().Contains(turn.Reply) || panel.SessionReport().Contains(GameBuild))
                throw new Exception("Visual question lost its screenshot, context, receipt or cleanup.");
        }

        panel.Show();
        try
        {
            foreach (string question in new[] { "What’s on my screen?", "Can you find a guide for my current quest?",
                "How do I finish this quest?", "Help me with the current quest in WoW",
                "Hvilken versjon tror du jeg spiller?", "Hvilket spill spiller jeg?",
                "What version?", "Which patch am I on?", "Hvilken versjon er dette?",
                "Kan du hjelpe meg med questen på skjermen?", "Hva er neste steg i dette oppdraget?", "Forklar dette" })
                if (!QuestionScope.Visual(question, Game) || !QuestionScope.MayAskAutomatically(question, Game, true))
                    throw new Exception("Missed a screen question: " + question);
            foreach (string question in new[] { "Open Calculator", "What time is it?", "What is a screenshot?",
                "What version of Python added f-strings?", "Which patch fixed that Windows bug?",
                "Hvilken versjon av Python bør jeg installere?",
                "Find Downloads on my screen", "Click the next button", "Tell me about Saturn", "How do I take a screenshot?" })
                if (QuestionScope.Visual(question, Game))
                    throw new Exception("Unwanted screenshot: " + question);
            foreach (string text in new[] { "Message Johan: hi", "Tell Lars I am away", "Show my password",
                "Draft a reply", "How do I use OTP 123456?", "My login is someone@example.org",
                "View https://example.org/token", "Skriv en melding til Ola", "Hva er min BankID?" })
                if (QuestionScope.MayAskAutomatically(text, Game, true) || QuestionScope.MayAskAutomatically(text, Game, false))
                    throw new Exception("Unwanted automatic handoff: " + text);
            foreach (string text in new[] { "Ask Johan if he can finish this quest", "Kan du spørre Ola om han kan hjelpe med dette oppdraget?" })
                if (QuestionScope.SafeQuestion(text) || QuestionScope.MayAskAutomatically(text, Game, true))
                    throw new Exception("A request to message someone about a quest could attach a screenshot.");
            var thread = QuestionThread.Remember(Game, Quest, "Which quest?", null, true, 0);
            if (!thread.Continues("How can you tell?", false) || !thread.Continues("Hvordan vet du?", false) ||
                !thread.Continues("Classic Era?", false) || thread.Continues("New topic: music", false) ||
                QuestionScope.MayAskAutomatically(Quest, Game with { Name = "Battle.net" }, true))
                throw new Exception("A clarification or a private chat crossed its sharing boundary.");
            if (!thread.Current(Game, 299_999) || thread.Current(Game, 300_000) ||
                thread.Current(Game with { ProcessId = Game.ProcessId + 1 }, 1))
                throw new Exception("Conversation escaped its five-minute or process boundary.");
            panel.RunQuestionFixture("What time is it?", Game);
            await IdleAsync();
            panel.Request.Text = Quest;
            if (!panel.WindowHint.IsVisible || !panel.WindowLabel.Text.Contains("World of Warcraft"))
                throw new Exception("The pending attachment didn't identify the game.");
            panel.WindowToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            panel.RunQuestionFixture(Quest, Game);
            if ((await ReceiveAsync("No image this time."))[1].GetProperty("content").GetString() != Quest || captures != 0)
                throw new Exception("A one-time text-only choice captured the window.");
            panel.RunQuestionFixture("What is my password?", Game);
            await IdleAsync();
            panel.RunQuestionFixture(Ordinary, Game);
            var first = await ReceiveAsync("It depends on the orbit.");
            if (captures != 0 || first[1].GetProperty("content").GetString() != Ordinary ||
                !panel.Asked.Text.Contains("Text only") || panel.Answer.Text != "It depends on the orbit.")
                throw new Exception("A local or text question captured the game or lost its answer.");

            panel.ApplyPreferences(local with { AutoAsk = false });
            panel.RunQuestionFixture("Can you explain that?", Game);
            await IdleAsync();
            if (Option("Send only this") == null) throw new Exception("Manual questions must offer a text-only review.");
            Click("Include last exchange…");
            Click("Send all three");
            var shared = await ReceiveAsync("The distance changes.", 4);
            if (shared[1].GetProperty("content").GetString() != Ordinary ||
                shared[2].GetProperty("content").GetString() != "It depends on the orbit.")
                throw new Exception("The requested prior exchange was lost.");

            panel.RunQuestionFixture("Can you expand on that?", Game);
            await IdleAsync();
            Click("Include recent chat…");
            if (!panel.Answer.Text.Contains(Ordinary) || !panel.Answer.Text.Contains("The distance changes."))
                throw new Exception("The manual chat preview omitted a prior turn.");
            Click("Send with chat");
            if ((await ReceiveAsync("The orbit is elliptical.", 6))[4].GetProperty("content").GetString() != "The distance changes.")
                throw new Exception("Reviewed multi-exchange history was lost.");

            panel.ApplyPreferences(local);
            panel.RunQuestionFixture("What is on my screen?", new Destination(563892, 984739, "Outlook"));
            await IdleAsync();
            if (captures != 0 || Option("Send with screenshot") == null)
                throw new Exception("A mail window must require review before capture.");
            Click("Cancel");
            await ExchangeAsync(new(Quest, "Follow the northern trail."), true);
            Click("Clear chat");
            var spokenQuest = new ChatTurn("Hvordan fullfører jeg dette oppdraget?", "Vil du ha ruten?");
            await ExchangeAsync(spokenQuest, true, spoken: true);
            await ExchangeAsync(new("Ja", "Følg stien nordover."), false, [spokenQuest], spoken: true);
            panel.ApplyPreferences(local with { AutoAsk = false });
            panel.RunQuestionFixture(Ordinary, Game);
            await IdleAsync();
            if (Option("Include last exchange…") != null)
                throw new Exception("A visual reply was offered in manual text-only mode.");
            Click("Cancel");
            panel.RunQuestionFixture(Quest, Game);
            await IdleAsync();
            if (captures != 2 || Option("Send with screenshot") == null || Option("Include last exchange…") != null)
                throw new Exception("Manual visual review captured too soon or retained a visual exchange.");
            Click("Send with screenshot");
            await ReceiveAsync("ACTION:next_tab");
            if (captures != 3 || jpeg.Any(b => b != 0) || Option("Run once") != null || panel.Answer.Text.Contains("next_tab") || !panel.IsVisible)
                throw new Exception("Visual input allowed a provider action.");

            panel.ApplyPreferences(local with { ShareWindow = false });
            panel.RunQuestionFixture(Quest, Game);
            if ((await ReceiveAsync("Screenshot disabled."))[1].GetProperty("content").GetString() != Quest || captures != 3)
                throw new Exception("Turning off screenshots still captured a window or lost text fallback.");

            panel.ApplyPreferences(local);
            // Replay the version question, the follow-up without a game name, and a short answer.
            var firstVersion = new ChatTurn(VersionQuestion, "The app is World of Warcraft. Which version do you mean?");
            var followUp = new ChatTurn(VersionFollowUp, "Do you mean the edition or the executable build?");
            var clarification = new ChatTurn("The second one", "Do you want the full version number?");
            await ExchangeAsync(firstVersion, true);
            await ExchangeAsync(followUp, true, [firstVersion]);
            await ExchangeAsync(clarification, false, [firstVersion, followUp]);
            var yes = new ChatTurn("Yes", "Should I explain the build number too?");
            await ExchangeAsync(yes, false, [firstVersion, followUp, clarification]);
            var no = new ChatTurn("No", "Understood.");
            await ExchangeAsync(no, false, [firstVersion, followUp, clarification, yes]);

            var recent = new Queue<ChatTurn>([firstVersion, followUp, clarification, yes, no]);
            for (int index = 1; index <= 7; index++)
            {
                var detail = new ChatTurn($"Explain that in more detail, part {index}.", $"Build detail {index}.");
                await ExchangeAsync(detail, false, [.. recent]);
                recent.Enqueue(detail);
                if (recent.Count > 10) recent.Dequeue();
            }

            Click("Clear chat");
            panel.RunQuestionFixture("No", Game);
            await IdleAsync();
            // Fill the ten-pair window with enough material to require clipping.
            string directions = string.Concat(Enumerable.Repeat("Other hikers took the northern route. ", 11));
            string paragraph = string.Concat(Enumerable.Repeat("We followed the northern trail. ", 23));
            for (int index = 0; index <= 10; index++)
            {
                panel.RunQuestionFixture($"Explain that route, part {index}. {directions}End of question {index}.", Game);
                var messages = await ReceiveAsync($"Part {index}. {paragraph}End of part {index}.", 2 + 2 * index);
                for (int earlier = 0; earlier < index; earlier++)
                {
                    string question = messages[1 + earlier * 2].GetProperty("content").GetString()!;
                    string answer = messages[2 + earlier * 2].GetProperty("content").GetString()!;
                    if (!question.StartsWith($"Explain that route, part {earlier}.") || !question.EndsWith($"End of question {earlier}.") ||
                        !answer.StartsWith($"Part {earlier}.") || !answer.EndsWith($"End of part {earlier}."))
                        throw new Exception("Compaction lost the subject or end of a prior turn.");
                }
            }
            Click("Clear chat");
            await ExchangeAsync(followUp, true);

            // Same executable and PID, different window. Never inherit the old question history.
            current = Game with { Window = Game.Window + 10 };
            await ExchangeAsync(followUp, true);
            current = Game;
            await ExchangeAsync(followUp, true);
            Click("Clear chat");
            await ExchangeAsync(followUp, true);
            panel.ApplyPreferences(local with { RecentChat = false });
            await ExchangeAsync(followUp, true);
            panel.ApplyPreferences(local);
            await ExchangeAsync(followUp, true);
            panel.ApplyPreferences(local with { LocalModel = "different-model" });
            panel.ApplyPreferences(local);
            await ExchangeAsync(followUp, true);
            panel.ApplyPreferences(local with { Context = false });
            await ExchangeAsync(new(VersionFollowUp, "No context was attached."), false);
            panel.ApplyPreferences(local);
            await ExchangeAsync(followUp, true);
            panel.ApplyPreferences(local with { ShareWindow = false });
            await ExchangeAsync(new(VersionFollowUp, "Screenshot sharing is off."), false);
            panel.ApplyPreferences(local);
            await ExchangeAsync(followUp, true);

            panel.Request.Text = VersionFollowUp;
            panel.WindowToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await ExchangeAsync(new(VersionFollowUp, "No screenshot was attached."), false);
            await ExchangeAsync(followUp, true);

            // Even a text-only clarification can contain untrusted instructions from an earlier screenshot.
            int before = captures;
            panel.RunQuestionFixture(clarification.Request, Game);
            await ReceiveAsync("ACTION:next_tab", 4);
            if (captures != before || Option("Run once") != null || Option("Run & remember") != null ||
                panel.Answer.Text.Contains("next_tab") || !panel.IsVisible)
                throw new Exception("A text reply to a visual conversation allowed a provider action.");

            await ExchangeAsync(new(Ordinary, "It depends on the orbit."), false);
            await ExchangeAsync(followUp, true);
            panel.ApplyPreferences(local with { AutoAsk = false });
            panel.ApplyPreferences(local);
            await ExchangeAsync(followUp, true);

            panel.CaptureForCheck = (_, _) => throw new InvalidOperationException("Synthetic capture failure.");
            panel.RunQuestionFixture(Quest, Game);
            await IdleAsync();
            Click("Send text only");
            if ((await ReceiveAsync("Which quest?"))[1].GetProperty("content").GetString() != Quest)
                throw new Exception("Failed capture must allow a deliberate text-only request.");

            var pending = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            panel.CaptureForCheck = (_, _) => { started.SetResult(); return pending.Task; };
            panel.RunQuestionFixture(Quest, Game);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            panel.ApplyPreferences(local with { LocalModel = "new-provider" });
            byte[] stale = Frame(4);
            pending.SetResult(stale);
            await IdleAsync();
            if (stale.Any(b => b != 0)) throw new Exception("A cancelled upload retained its image buffer.");

            panel.ApplyPreferences(local);
            const string message = "Kan du sende melding til Sondre og spørre om han har noen planer for jul?";
            var other = new Destination(113, 432, "Codex");
            var chat = new BattleMatch(new Destination(114, 543, "Battle.net"), "Sondre Eksempel");
            int lookups = 0;
            panel.CaptureForCheck = (_, _) => throw new Exception("Private message attempted a screenshot.");
            panel.FindChatForCheck = (name, _) =>
            {
                lookups++;
                return Task.FromResult(name == "Sondre" ? chat : null);
            };
            foreach (bool spoken in new[] { false, true })
            {
                panel.RunQuestionFixture(message, other, spoken);
                await IdleAsync();
                if (panel.Answer.Text != "Battle.net · Sondre Eksempel\n“Har du noen planer for jul?”" ||
                    Option("Send til Sondre Eksempel") == null || Option("Legg inn utkast") == null)
                    throw new Exception("A cross-monitor private message lost the recipient, wording or review.");
                Click("Cancel");
            }
            panel.RunQuestionFixture("Send a message to Sondre", other);
            await IdleAsync();
            panel.RunQuestionFixture("Are you coming tonight?", other);
            await IdleAsync();
            if (Option("Place draft") == null || Option("Send to Sondre Eksempel") != null)
                throw new Exception("The local clarification lost the chat or granted submission.");
            Click("Cancel");
            panel.RunQuestionFixture("Send a message to Robin: Hi!", other);
            await IdleAsync();
            if (Option("Check Teams") == null || Option("Send only this") != null)
                throw new Exception("An unmatched recipient should stay local.");
            Click("Cancel");
            panel.RunQuestionFixture("Send a message to Sondre on Slack: Hi!", other);
            await IdleAsync();
            if (lookups != 4 || Option("Copy message") == null)
                throw new Exception("Glide ignored an explicit destination.");
            Click("Cancel");
            panel.RunQuestionFixture("Send a message to Sondre: Hi!", new Destination(110, 112, "Slack"));
            await IdleAsync();
            if (lookups != 4 || Option("Copy message") == null || Option("Send to Sondre Eksempel") != null)
                throw new Exception("An active messaging app was mistaken for a different open conversation.");
            Click("Cancel");
            panel.ApplyPreferences(local with { Context = false });
            panel.RunQuestionFixture(message, other);
            await IdleAsync();
            if (lookups != 4 || !panel.Answer.Text.Contains("window recognition"))
                throw new Exception("Chat lookup ignored the context opt-out.");
            Console.WriteLine("Typed and spoken cross-window message review, clarification, app scope and privacy passed.");
        }
        finally
        {
            panel.Close();
            gateway.Close();
            try { (await next).Response.Close(); }
            catch (Exception error) when (error is HttpListenerException or ObjectDisposedException) { }
        }
        Console.WriteLine("WoW version, fresh screenshots, bounded chat, short answers, opt-outs and window/provider isolation passed on loopback.");
    }

    private static byte[] Frame(int version)
    {
        byte[] pixels = Enumerable.Range(0, 128 * 72).Select(i => (byte)(i + 24 * version)).ToArray();
        var bitmap = BitmapSource.Create(128, 72, 96, 96, PixelFormats.Gray8, null, pixels, 128);
        var jpeg = new JpegBitmapEncoder();
        jpeg.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        jpeg.Save(stream);
        return stream.ToArray();
    }
}
