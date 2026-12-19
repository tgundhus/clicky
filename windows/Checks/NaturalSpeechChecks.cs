using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Clicky;

// Replays things people actually say, in the order the app decides them, and names where each one goes.
// The fixture is a browser showing Google in front, with new Outlook, Edge and Notepad installed.
internal static class NaturalSpeechChecks
{
    private const string OutlookPackage = "Microsoft.OutlookForWindows_8wekyb3d8bbwe";
    private static readonly AppCatalog Apps = new([
        new("Outlook", OutlookPackage + "!Microsoft.OutlookforWindows", OutlookPackage, "", ""),
        new("Microsoft Edge", "Synthetic.Edge", "", @"C:\Apps\msedge.exe", ""),
        new("Paint", "Synthetic.Paint", "", @"C:\Apps\mspaint.exe", ""),
        new("Word", "Synthetic.Word", "", @"C:\Apps\winword.exe", ""),
        new("Excel", "Synthetic.Excel", "", @"C:\Apps\excel.exe", ""),
        new("PowerPoint", "Synthetic.PowerPoint", "", @"C:\Apps\powerpnt.exe", ""),
        new("Spotify", "Synthetic.Spotify", "", @"C:\Apps\Spotify.exe", "")
    ]);
    private static readonly Preferences Settings = new(Context: true);
    private static readonly Destination Browser = new(2, 43, "msedge");

    internal static async Task<string> RouteAsync(Commands commands, string heard)
    {
        if (Commands.IsThinkingAloud(heard)) return "Ignored";
        string request = Commands.SpokenRequest(Commands.NaturalRequest(Commands.ContinuedRequest(heard)));
        if (Commands.ImmediateShortcut(request, false) is { } shortcut) return "Shortcut " + shortcut;
        if (Commands.FocusTarget(request) is { } focus &&
            (focus.NamesWindow || Apps.Exact(focus.Name) != null || AppRoles.Named(focus.Name) != null))
            return "Switch " + focus.Name;
        if (MailCompose.Parse(request) is { } compose) return "Compose " + compose.Describe();
        if (MailPlan.Parse(request) is { } mail)
            return mail.Views.Length == 0 ? "Mail unverified" : "Mail " + string.Join(">", mail.Views);
        if (Sum.Parse(request) is { } sum) return (sum.UseCalculator ? "Calculator " : "Answer ") + sum.Describe() + " = " + sum.Answer;
        if (TextEntry.AsksToPressSend(request)) return "Click send";
        if (TextEntry.Parse(request) is { } entry) return $"Write {entry.Label}: {entry.Text}".Replace(" :", ":");
        if (NewsRequest.Matches(request)) return "News";
        if (WebSearch.Parse(request) is { } search && WebSearch.Address(search, "www.google.com") is { } address)
            return "Search " + address;
        if (request.Length >= 6 && request.Contains(' ') && WorkflowPlan.Candidate(request))
        {
            try
            {
                if (WorkflowPlan.Parse(request, Browser, Apps, Settings, []) is { } plan)
                    return "Plan " + string.Join(" > ", plan.Steps.Select(step => step.Label));
            }
            catch (InvalidOperationException error)
            {
                if (!Commands.NamesControl(request))
                    return Companion.TaskRequest(request) && ScreenPlanRunner.IsSafeGoal(request) ? "Screen task" : "Plan rejected: " + error.Message;
            }
        }
        if (Regex.Match(Commands.StripCourtesy(Commands.Normalize(request)), @"^(?:open|launch|start|switch to|åpne|bytt til) ([\p{L}\p{N} ]+)$") is { Success: true } app &&
            Commands.Website(request) == null && !Regex.IsMatch(app.Groups[1].Value, @" (?:menu|tab|pane|panel|list)$"))
            return "Open " + app.Groups[1].Value;
        var decision = await commands.DecideAsync(request, "msedge", default);
        if (decision.Route == Route.Unknown && QuestionScope.SafeQuestion(request) &&
            Regex.IsMatch(request, @"^(?:what|why|who|whose|how|when|where|which|is|are|does|do|did|explain|tell me|hva|hvem|hvorfor|hvordan|når|hvor|forklar)\b", RegexOptions.IgnoreCase))
            return "Question for the provider";
        if (decision.Route is Route.Unknown or Route.Clarify && Companion.TaskRequest(request) && ScreenPlanRunner.IsSafeGoal(request))
            return "Screen task";
        return $"{decision.Route} {decision.Detail}".Trim();
    }

    // What the user said in their own test sessions, then the same wishes in everyday words.
    private static readonly (string Spoken, string Route)[] Sentences =
    [
        ("I want to read the news, open vg.no.", "Website https://vg.no/"),
        ("I want to read the news, openvg.no.", "Website https://vg.no/"),
        ("Okay, now navigate to google.com.", "Website https://google.com/"),
        ("Can you search for cute cat videos?", "Search https://www.google.com/search?q=cute%20cat%20videos"),
        ("Open Outlook.", "Open outlook"),
        ("I would like to see my email, could you open Outlook for me?", "Open outlook"),
        ("Take the Outlook application into focus.", "Switch outlook"),
        ("Open my mail and check my calendar.", "Mail mail>calendar"),
        ("Open my mail.", "Mail mail"),
        ("Check my calendar.", "Mail calendar"),
        ("Open Outlook and check my calendar.", "Mail mail>calendar"),
        ("Open Notepad and write hello there.", "Plan Open Notepad > Write in Notepad"),
        ("Now open my calendar.", "Mail calendar"),
        ("And find my calendar.", "Mail calendar"),
        ("Check my meetings for tomorrow.", "Mail tomorrow"),
        ("Could you bring Outlook back up for me?", "Switch outlook"),
        ("Can you get Outlook in front of me?", "Switch outlook"),
        ("What do I have on my calendar tomorrow?", "Mail tomorrow"),
        ("Show me what's on my schedule for tomorrow.", "Mail tomorrow"),
        ("What does my day look like tomorrow?", "Mail tomorrow"),
        ("Do I have any meetings today?", "Mail today"),
        ("What's on my calendar?", "Mail calendar"),
        ("What do I have tomorrow?", "Mail tomorrow"),
        ("Let's look something up, search Google for the weather in Oslo.", "Search https://www.google.com/search?q=the%20weather%20in%20oslo"),
        ("Pull up my inbox, please.", "Mail mail"),
        ("I need to check my mail.", "Mail mail"),
        ("I want to see my calendar.", "Mail calendar"),
        ("I want to read the newspaper.", "News"),
        ("Show me the news.", "News"),
        ("Let's catch up on the headlines.", "News"),
        ("Jeg vil lese avisen.", "News"),
        ("Open vg.no and bbc.com in separate tabs.", "Plan Open vg.no > Open bbc.com"),
        ("Open vg.no and bbc.com.", "Plan Open vg.no > Open bbc.com"),
        ("Open vg.no, bbc.com and nrk.no.", "Plan Open vg.no > Open bbc.com > Open nrk.no"),
        ("Open a new tab and go to nrk.no.", "Plan New tab > Open nrk.no"),
        ("Open three tabs with vg.no, nrk.no and e24.no.", "Plan Open vg.no > Open nrk.no > Open e24.no"),
        ("I'm done here, go back to the browser.", "Switch browser"),
        ("Go back to Outlook.", "Switch outlook"),
        ("Switch back to Edge.", "Switch edge"),
        ("Hmm, let me think.", "Ignored"),
        ("Um, okay.", "Ignored"),
        ("Hold on.", "Ignored"),
        ("I want to send a mail.", "Compose Start"),
        ("I want to send an email.", "Compose Start"),
        ("Can you write a new email?", "Compose Start"),
        ("Send an email to kari@example.com saying how are you?", "Compose Start to kari@example.com “how are you”"),
        ("Take me to YouTube.", "Open youtube"),
        ("Could you please open up the calculator for me?", "Open calculator"),
        ("Let's see what's going on at github.com.", "Website https://github.com/"),
        ("Go ahead and open Notepad.", "Open notepad"),
        ("Find me some jazz on YouTube.", "Search https://www.youtube.com/results?search_query=jazz"),
        ("Search YouTube for lo-fi music, please.", "Search https://www.youtube.com/results?search_query=lo-fi%20music"),
        ("Google how to tie a tie.", "Search https://www.google.com/search?q=how%20to%20tie%20a%20tie"),
        ("Okay so, um, open Spotify for me please.", "Open spotify"),
        ("Alright, zoom in a little, please.", "Shortcut zoom_in"),
        ("Go back to the previous page.", "Shortcut back"),
        ("Can you scroll down a bit?", "Shortcut scroll_down"),
        ("Open a new tab.", "Shortcut new_tab"),
        ("Next tab.", "Shortcut next_tab"),
        ("Well, now take me to nrk.no.", "Website https://nrk.no/"),
        ("I think I need some music, open Spotify.", "Open spotify"),
        ("Please bring the Edge window to the front.", "Switch edge"),
        ("Open the calculator.", "Open calculator"),
        ("Fire up Notepad.", "Open notepad"),
        ("Head over to wikipedia.org.", "Website https://wikipedia.org/"),
        ("Show me the Downloads button.", "Point downloads"),
        ("Point to Settings.", "Point settings"),
        ("Write hello world.", "Write: hello world"),
        ("Type cute cats in the search box.", "Write search: cute cats"),
        ("Paste thank you so much into the subject field.", "Write subject: thank you so much"),
        ("Can you write see you at five in the text box?", "Write: see you at five"),
        ("Skriv hei på deg.", "Write: hei på deg"),
        ("Click send.", "Click send"),
        ("Press the send button.", "Click send"),
        ("Send it.", "Click send"),
        ("Trykk på send.", "Click send"),
        ("Write to Kari.", "Hold No action taken. Nothing was shared."),
        ("Write that down.", "Hold No action taken. Nothing was shared."),
        ("Open Calculator and Notepad.", "Plan Open Calculator > Open Notepad"),
        ("Open Notepad, Calculator and Paint.", "Plan Open Notepad > Open Calculator > Open Paint"),
        ("Can you open up the calculator and also notepad for me?", "Plan Open Calculator > Open Notepad"),
        ("Start Notepad and then open Calculator.", "Plan Open Notepad > Open Calculator"),
        ("Open Word and Excel.", "Plan Open Word > Open Excel"),
        ("Åpne Kalkulator og Notisblokk.", "Plan Open Calculator > Open Notepad"),
        ("Open Notepad and write a shopping list: milk, eggs and bread.", "Plan Open Notepad > Write in Notepad"),
        ("Make a shopping list with milk, eggs and bread.", "Plan Open Notepad > Write in Notepad"),
        ("Write a note: call the dentist tomorrow.", "Plan Open Notepad > Write in Notepad"),
        ("Take a note, call the dentist tomorrow.", "Plan Open Notepad > Write in Notepad"),
        ("Note to self: buy flowers.", "Plan Open Notepad > Write in Notepad"),
        ("Add milk, eggs and bread to a shopping list in Notepad.", "Plan Open Notepad > Write in Notepad"),
        ("Open Notepad and write remember the meeting at three.", "Plan Open Notepad > Write in Notepad"),
        ("Jot down pick up the kids at four.", "Plan Open Notepad > Write in Notepad"),
        ("Lag en handleliste med melk, egg og brød.", "Plan Open Notepad > Write in Notepad"),
        ("Calculate 12 times 8.", "Calculator 12 × 8 = 96"),
        ("What is 12 times 8?", "Answer 12 × 8 = 96"),
        ("What is 15 percent of 200?", "Answer 200 × 0.15 = 30"),
        ("Use the calculator to add 45 and 55.", "Calculator 45 + 55 = 100"),
        ("Open the calculator and calculate 144 divided by 12.", "Calculator 144 ÷ 12 = 12"),
        ("How much is 250 minus 75?", "Answer 250 − 75 = 175"),
        ("What is 3.5 plus 2.25?", "Answer 3.5 + 2.25 = 5.75"),
        ("Hva er 12 ganger 8?", "Answer 12 × 8 = 96"),
        ("Calculate 7 x 6.", "Calculator 7 × 6 = 42"),
        ("What is the capital of Australia?", "Question for the provider"),
        ("Why is the sky blue?", "Question for the provider"),
        ("Explain what a pull request is.", "Question for the provider"),
        ("Ask Claude how tall Mount Everest is.", "Question for the provider"),
        ("Who wrote Hamlet?", "Question for the provider"),
        ("Switch to Notepad.", "Plan Open Notepad"),
        ("Go back to the calculator.", "Switch calculator"),
        ("Open notepad and write hello world.", "Plan Open Notepad > Write in Notepad"),
        ("Åpne vg.no.", "Website https://vg.no/"),
        ("Jeg vil lese nyheter, åpne vg.no.", "Website https://vg.no/"),
        ("Kan du åpne Outlook for meg?", "Open outlook"),
        ("Hva har jeg i kalenderen i morgen?", "Mail tomorrow"),
        ("Sjekk kalenderen min i morgen.", "Mail tomorrow"),
        ("Søk etter billige fly til Oslo.", "Search https://www.google.com/search?q=billige%20fly%20til%20oslo"),
        ("Ta Outlook frem.", "Switch outlook"),
        ("Gå tilbake til Outlook.", "Switch outlook"),
        ("Click Save as.", "ConfirmClick save as"),
        ("Click on the Sport link.", "ConfirmClick sport"),
        ("Press the Settings button.", "ConfirmClick settings"),
        ("Can you click on Downloads for me?", "ConfirmClick downloads"),
        ("Tap the Reply button.", "ConfirmClick reply"),
        ("Hit the Play button.", "ConfirmClick play"),
        ("Click the File menu.", "ConfirmClick file"),
        ("Please press Cancel.", "ConfirmClick cancel"),
        ("Click on Next.", "ConfirmClick next"),
        ("Klikk på Innstillinger.", "ConfirmClick innstillinger"),
        ("Trykk på Neste.", "ConfirmClick neste"),
        ("Klikk Sport-lenken.", "ConfirmClick sport"),
        ("Could you press the Subscribe button?", "ConfirmClick subscribe"),
        ("Click Delete.", "ConfirmClick delete"),
        ("Press OK.", "ConfirmClick ok"),
        ("Click the Sign in button.", "ConfirmClick sign in"),
        ("Now click on Insert.", "ConfirmClick insert"),
        ("I'd like you to click View.", "ConfirmClick view"),
        ("Just click the Home tab.", "Screen task"),
        ("Push the Start button.", "ConfirmClick start"),
        ("Where is the Share button?", "Point share"),
        ("Show me the Format menu.", "Point format"),
        ("Point to Extensions.", "Point extensions"),
        ("Open the File menu.", "Screen task"),
        ("Go to the Insert tab.", "Screen task"),
        ("Switch to the View tab.", "Screen task"),
        ("Expand the Folders pane.", "Screen task"),
        ("Put the cursor in the search box.", "Screen task"),
        ("Type hello world in the search box.", "Write search: hello world"),
        ("Write meeting at ten in the Subject field.", "Write Subject: meeting at ten"),
        ("Skriv hei på deg i søkefeltet.", "Write søk: hei på deg"),
        ("Scroll down.", "Shortcut scroll_down"),
        ("Scroll down a bit, please.", "Shortcut scroll_down"),
        ("Go back.", "Shortcut back"),
        ("Go back to the previous page.", "Shortcut back"),
        ("Open a new tab.", "Shortcut new_tab"),
        ("Click View.", "ConfirmClick view"),
        ("I would like you to click View.", "ConfirmClick view"),
        ("I want you to click the View button.", "ConfirmClick view"),
        ("Next tab.", "Shortcut next_tab"),
        ("Refresh the page.", "Shortcut reload"),
        ("Zoom in a little.", "Shortcut zoom_in"),
        ("Make the text bigger.", "Shortcut zoom_in"),
        ("Open Spotify.", "Open spotify"),
        ("Start Word for me.", "Open word"),
        ("Launch Excel and PowerPoint.", "Plan Open Excel > Open PowerPoint"),
        ("Open Settings.", "Open settings"),
        ("Open File Explorer.", "Open file explorer"),
        ("Show me my files.", "Open file explorer"),
        ("I want to listen to some music.", "Open music player"),
        ("Open something to write in.", "Open notepad"),
        ("Open YouTube.", "Open youtube"),
        ("Go to nrk.no.", "Website https://nrk.no/"),
        ("Take me to github.com.", "Website https://github.com/"),
        ("Open wikipedia.org and bbc.com.", "Plan Open wikipedia.org > Open bbc.com"),
        ("Search for flights to Bergen.", "Search https://www.google.com/search?q=flights%20to%20bergen"),
        ("Google the weather tomorrow.", "Search https://www.google.com/search?q=the%20weather%20tomorrow"),
        ("Look up the opening hours for Vinmonopolet.", "Search https://www.google.com/search?q=the%20opening%20hours%20for%20vinmonopolet"),
        ("Search YouTube for piano lessons.", "Search https://www.youtube.com/results?search_query=piano%20lessons"),
        ("Søk etter oppskrift på vafler.", "Search https://www.google.com/search?q=oppskrift%20p%C3%A5%20vafler"),
        ("How do I take a screenshot?", "Question for the provider"),
        ("Who is the prime minister of Norway?", "Question for the provider"),
        ("Explain what this window is for.", "Question for the provider"),
        ("What can I click?", "ListButtons"),
        ("Um, wait, never mind.", "Cancel"),
        ("Okay.", "Ignored"),
        ("Thanks, that's all.", "Ignored"),
        ("Hmm, let me think.", "Ignored"),
        ("Stop.", "Cancel"),
        ("Cancel that.", "Cancel"),
    ];

    // The user's own test session, spoken into one continuous recording the way active listening hears it:
    // natural sentences, pauses between them, one pause in the middle of a sentence and one moment of thinking aloud.
    private static readonly (string Spoken, double PauseSeconds, string[] Routes)[] Session =
    [
        ("I want to read the news, open vg.no.", 1.3, ["Website https://vg.no/"]),
        ("Okay, now navigate to google.com.", 1.3, ["Website https://google.com/"]),
        ("Search for", 1.2, []),
        ("cute cat videos.", 1.3, ["Search https://www.google.com/search?q=cute%20cat%20videos", "Search https://www.google.com/search?q=cutecat%20videos"]),
        ("Hmm, let me think.", 1.3, ["Ignored", "Unknown No local match."]),
        ("Open Outlook.", 1.3, ["Open outlook"]),
        ("Take the Outlook application into focus.", 1.3, ["Switch outlook"]),
        ("Open my calendar.", 1.3, ["Mail calendar"]),
        ("What do I have on my calendar tomorrow?", 1.3, ["Mail tomorrow"]),
        ("I want to read the newspaper.", 1.3, ["News"]),
        ("Open Calculator and", 1.2, []),
        ("Notepad.", 1.3, ["Plan Open Calculator > Open Notepad"]),
        ("Calculate 12 times 8.", 1.3, ["Calculator 12 × 8 = 96"]),
        ("What is 250 minus", 1.2, []),
        ("75?", 1.3, ["Answer 250 − 75 = 175"]),
        ("Make a shopping list with milk, eggs and bread.", 1.3, ["Plan Open Notepad > Write in Notepad"]),
        ("What is the capital of Australia?", 1.3, ["Question for the provider"]),
        ("I want to send a mail.", 1.3, ["Compose Start"]),
        ("Write how are you.", 1.3, ["Compose Body “how are you”", "Compose Body “how are you?”"]),
        ("Send to test at example dot com.", 1.3, ["Compose Recipient to test@example.com"]),
        ("Yes, I am sure I want to send.", 1.3, ["Compose Send"])
    ];

    internal static async Task<string> ReplaySessionAsync(bool print = false)
    {
        string? mode = WhisperVoice.TurboInstalled ? "turbo-en" : WhisperVoice.Installed ? "en" : null;
        var clips = Session.Select(sentence => VoiceChecks.Synthesize(sentence.Spoken)).ToArray();
        if (mode == null || clips.Any(clip => clip == null)) return "Session replay skipped: it needs a Whisper model and an English Windows voice.";

        var input = new VoiceChecks.MemoryInput();
        using var voice = new LocalVoice(() => input);
        var heardSentences = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var arrived = new System.Threading.SemaphoreSlim(0);
        voice.Heard += (_, text, _) => { heardSentences.Enqueue(text); arrived.Release(); };
        await voice.WarmAsync(mode);
        if (!await voice.StartAsync(true).WaitAsync(TimeSpan.FromSeconds(5))) throw new Exception("The session recording did not start.");

        var quiet = new Random(7);
        byte[] Silence(double seconds)
        {
            var pcm = new byte[(int)(seconds * 16000) * 2];
            for (int index = 0; index < pcm.Length; index += 2) pcm[index] = (byte)quiet.Next(0, 31);
            return pcm;
        }
        void Write(byte[] pcm)
        {
            for (int offset = 0; offset < pcm.Length; offset += 640) input.Write(pcm[offset..Math.Min(offset + 640, pcm.Length)]);
        }

        var commands = new Commands((_, _) => Task.FromResult<string?>(null));
        var failures = new List<string>();
        string? firstHalf = null;
        bool composing = false;
        Write(Silence(1.0));
        for (int index = 0; index < Session.Length; index++)
        {
            var (spoken, pause, routes) = Session[index];
            Write(clips[index]!);
            Write(Silence(pause));
            if (!await arrived.WaitAsync(TimeSpan.FromSeconds(60))) throw new Exception($"“{spoken}” was never heard.");
            if (!heardSentences.TryDequeue(out string? heard)) throw new Exception("A heard sentence was lost.");
            // The same joining the app does when a pause cuts a sentence in two.
            string sentence = firstHalf == null ? heard : firstHalf + " " + heard;
            firstHalf = null;
            string route;
            if (Commands.IsThinkingAloud(sentence)) route = "Ignored";
            else if (Commands.IsUnfinished(sentence))
            {
                firstHalf = sentence.TrimEnd('.', '!', '?', ',', '…', ' ');
                route = "(waiting for the rest)";
            }
            else if (composing && MailCompose.Continue(sentence) is { } step) route = "Compose " + step.Describe();
            else route = await RouteAsync(commands, sentence);
            if (route.StartsWith("Compose", StringComparison.Ordinal)) composing = true;
            if (print) Console.WriteLine($"said “{spoken}” · heard “{heard}” · {route}");
            if (routes.Length == 0 ? firstHalf == null : !routes.Contains(route))
                failures.Add($"“{spoken}” was heard as “{heard}” and went to “{route}”.");
        }
        await voice.FinishAsync().WaitAsync(TimeSpan.FromSeconds(60));
        if (failures.Count > 0) throw new Exception("The replayed session went wrong:\n" + string.Join("\n", failures));
        return $"Replayed a {Session.Length}-sentence spoken session in one recording ({mode}); every sentence reached its action.";
    }

    internal static async Task RunAsync(bool print = false)
    {
        var commands = new Commands((_, _) => Task.FromResult<string?>(null));
        var failures = new List<string>();
        foreach (var (spoken, expected) in Sentences)
        {
            string actual = await RouteAsync(commands, spoken);
            if (print) Console.WriteLine($"(\"{spoken}\", \"{actual}\"),");
            if (actual != expected) failures.Add($"“{spoken}” went to “{actual}”, expected “{expected}”.");
        }
        if (failures.Count > 0 && !print) throw new Exception("Natural speech was misread:\n" + string.Join("\n", failures));
        // Understanding a sentence must stay far below anything a person can notice.
        var times = new List<double>();
        foreach (var (spoken, _) in Sentences)
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            await RouteAsync(commands, spoken);
            times.Add(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        times.Sort();
        if (!print && times[times.Count / 2] > 5) throw new Exception($"Understanding a sentence took {times[times.Count / 2]:0.0} ms at the median.");
        Console.WriteLine($"Natural speech: {Sentences.Length - failures.Count} of {Sentences.Length} everyday sentences reached the expected action. " +
            $"Median {times[times.Count / 2]:0.00} ms, slowest {times[^1]:0.00} ms per sentence.");
    }
}
