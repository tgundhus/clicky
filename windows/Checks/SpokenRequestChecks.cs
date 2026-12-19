using System;
using System.Linq;

namespace Clicky;

// Talk around a command, requests to bring a window forward and searches on a search site.
internal static class SpokenRequestChecks
{
    internal static void Run()
    {
        foreach (string spoken in new[] { "Put it in focus", "Bring it to the front", "Can you bring that into focus?", "Focus on it", "Ta den frem" })
            if (Commands.FocusTarget(spoken) is not { Name: "it" or "that" or "den" })
                throw new Exception($"Not read as bringing the app just named forward: {spoken}");
        foreach (var (spoken, app) in new[] { ("Minimize Notepad.", "notepad"), ("Please minimize the Calculator app", "calculator"),
            ("Can you minimise Outlook?", "outlook"), ("Minimize this window", ""), ("Minimize it", ""), ("Minimize the window", ""),
            ("Minimer Notisblokk", "notisblokk"), ("Minimer vinduet", "") })
            if (Commands.MinimizeRequest(spoken) != app)
                throw new Exception($"Not read as minimizing “{app}”: {spoken} => {Commands.MinimizeRequest(spoken) ?? "nothing"}");
        foreach (string other in new[] { "Open Notepad", "Minimize", "What does minimize mean?", "Maximize Notepad" })
            if (Commands.MinimizeRequest(other) != null) throw new Exception($"Read as a minimize request by mistake: {other}");
        var browser = new Destination(719240, 581040, "brave");
        foreach (string question in new[] { "What is this about?", "What's this article about?", "Summarize this", "Explain this headline",
            "Hva handler dette om?", "Hva er det for noe?", "Hva handler denne saken om?", "Oppsummer denne artikkelen" })
            if (!QuestionScope.Visual(question, browser)) throw new Exception($"Not read as a question about the screen: {question}");
        const string headline = "Siste, ukjente ber om info om vann i Norge. Hva er det for noe?";
        if (!Companion.SeesWindow(true, new Preferences(Client: "claude", Context: true), headline, browser))
            throw new Exception("A spoken question would be sent without the window the user is looking at.");
        if (Companion.SeesWindow(false, new Preferences(Client: "claude", Context: true), headline, browser) ||
            Companion.SeesWindow(true, new Preferences(Client: "claude", Context: true, ShareWindow: false), headline, browser) ||
            Companion.SeesWindow(true, new Preferences(Client: "claude", Context: true), headline, new Destination(719241, 581041, "KeePass")) ||
            Companion.SeesWindow(true, new Preferences(Client: "claude", Context: true), headline, default))
            throw new Exception("A screenshot would be attached where it is not allowed.");
        foreach (var (spoken, expected) in new (string, AssistantPrompt.Request?)[]
        {
            ("Write fix the failing test in Claude.", new("Claude", "", false, "fix the failing test", false)),
            ("Send summarize my day to ChatGPT", new("ChatGPT", "", false, "summarize my day", true)),
            ("Tell Codex to run the checks and report back", new("Codex", "", false, "run the checks and report back", true)),
            ("Send what is left to do to Claude in the conversation release notes", new("Claude", "release notes", false, "what is left to do", true)),
            ("Write hello there in chat gpt in a new chat", new("ChatGPT", "", true, "hello there", false)),
            ("Open the conversation named release notes in Claude", new("Claude", "release notes", false, "", false)),
            ("Start a new chat in ChatGPT", new("ChatGPT", "", true, "", false)),
            ("Skriv hei på deg i Claude", new("Claude", "", false, "hei på deg", false)),
            ("Finn samtalen budsjett i Claude", new("Claude", "budsjett", false, "", false)),
            ("Ask Claude who wrote Hamlet", null), ("Open Claude", null), ("Write hello in the search box", null),
            ("Send it", null), ("Tell Kari I am late", null), ("Write to Claude", null)
        })
            if (AssistantPrompt.Parse(spoken) != expected) throw new Exception($"Assistant prompt misread: {spoken} -> {AssistantPrompt.Parse(spoken)}");
        ScreenNode Node(string label, string role, string state = "ready") => new(label, role, label, default, state, "point");
        var chats = new[] { Node("New chat", "button"), Node("Start new chat in WayCam", "button"), Node("Release notes", "link"),
            Node("Release notes draft", "link"), Node("Budget 2027", "link"), Node("Budget review", "link"), Node("Prompt", "field", "focused") };
        if (AssistantPrompt.NewChatButton(chats)?.Label != "New chat" || AssistantPrompt.Named(chats, "release notes")?.Label != "Release notes" ||
            AssistantPrompt.Named(chats, "budget") != null || AssistantPrompt.Named(chats, "2027")?.Label != "Budget 2027" ||
            AssistantPrompt.Named(chats, "holiday") != null || AssistantPrompt.PromptField(chats) != "" ||
            AssistantPrompt.PromptField([Node("Do anything", "field")]) != "Do anything" ||
            AssistantPrompt.PromptField([Node("A", "field"), Node("B", "field")]) != null)
            throw new Exception("A conversation, new chat button or prompt box was picked wrongly.");
        if (AppKinds.Of("Slack") != "chat" || AppKinds.Of("ms-teams") != "chat" || AppKinds.Of("olk") != "mail" || AppKinds.Of("claude") != "assistant" ||
            AppKinds.Of("brave") != "browser" || AppKinds.Of("Wow") != "app" || !QuestionScope.Metadata(new Destination(1, 1, "Slack"), "en").Contains("Slack (chat app)"))
            throw new Exception("An app was put in the wrong category.");
        if (QuestionScope.OtherApps(new Destination(1, 1, "brave"), ["brave", "Slack", "slack", "olk", "Wow", "", "claude", "bad\nname"]) !=
            "Also open: Slack (chat), olk (mail), claude (assistant)." || QuestionScope.OtherApps(new Destination(1, 1, "brave"), ["brave", "Wow"]) != "")
            throw new Exception("Other open apps were described wrongly.");
        if (QuestionScope.OtherApps(new Destination(1, 1, "brave"), ["brave", "Slack", "Wow", "Code", "bad\nname"], all: true) != "Also open: Slack (chat), Wow, Code." ||
            !QuestionScope.Metadata(new Destination(1, 1, "brave"), "en", monitor: true).Contains("whole monitor") ||
            !QuestionScope.Metadata(new Destination(1, 1, "brave"), "en").Contains("Current window only") ||
            new Preferences().ShareScreen || !QuestionCapture.MonitorWindowAllowed(new Destination(1, 1, "brave"), 0) ||
            QuestionCapture.MonitorWindowAllowed(new Destination(1, 1, "brave"), 0x11) || QuestionCapture.MonitorWindowAllowed(new Destination(1, 1, "KeePass"), 0) ||
            QuestionCapture.MonitorShareable(default))
            throw new Exception("Whole-monitor sharing was described or allowed wrongly.");
        foreach (var (spoken, kind) in new[]
        {
            ("Open Outlook", SpokenKind.Command), ("What is this about?", SpokenKind.Question), ("Hva handler dette om", SpokenKind.Question),
            ("How do I export this", SpokenKind.Question), ("Write hello there", SpokenKind.Dictation), ("Skriv hei på deg", SpokenKind.Dictation),
            ("Stop", SpokenKind.Stop), ("Yes", SpokenKind.Answer), ("Yes, I am sure.", SpokenKind.Answer), ("Nei takk", SpokenKind.Answer),
            ("No, open Outlook instead", SpokenKind.Correction), ("Actually, open the calendar", SpokenKind.Correction),
            ("Search for", SpokenKind.Fragment), ("Hmm", SpokenKind.Aside), ("Minimize Notepad", SpokenKind.Command)
        })
            if (SpokenInput.Classify(spoken) != kind) throw new Exception($"Spoken input sorted wrongly: {spoken} -> {SpokenInput.Classify(spoken)}");
        if (SpokenInput.Answer("Yes send it") != true || SpokenInput.Answer("ja") != true || SpokenInput.Answer("Cancel that.") != false ||
            SpokenInput.Answer("Yes, and also open Outlook and send the report to everyone") != null || SpokenInput.Answer("Open Outlook") != null ||
            SpokenInput.Answer("yesterday") != null || SpokenInput.Correction("No, open Outlook instead") != "open Outlook instead" ||
            SpokenInput.Correction("I meant the calendar") != "the calendar" || SpokenInput.Correction("Open Outlook") != null)
            throw new Exception("A spoken answer or correction was read wrongly.");
        var sorted = new SpokenQueue();
        if (sorted.Repeats("Open Outlook.", 1000) || !sorted.Repeats("open outlook", 2500) || sorted.Repeats("Open Outlook", 9000) ||
            sorted.Repeats("Open Teams", 9100) || sorted.ReplaceLast("x", null, 0))
            throw new Exception("A repeated sentence was handled wrongly.");
        sorted.Add("Open Teams", null, 0);
        sorted.Add("Open Outlok", null, 0);
        if (!sorted.ReplaceLast("open Outlook instead", null, 0) || sorted.Count != 2 || sorted.Next().Text != "Open Teams" ||
            sorted.Next().Text != "open Outlook instead") throw new Exception("A correction did not replace the last waiting command.");
        sorted.Add("What is this about?", null, 0);
        if (sorted.Describe("Opening") != "Opening · 1 queued (question)") throw new Exception("The queue was described wrongly.");
        foreach (var (spoken, parts) in new (string, string[])[]
        {
            ("Minimize Notepad and open the calculator.", ["Minimize Notepad", "open the calculator."]),
            ("Open my calendar and tell me what I have tomorrow", ["Open my calendar", "tell me what I have tomorrow"]),
            ("Open Brave, go to vg.no and then scroll down", ["Open Brave", "go to vg.no", "scroll down"]),
            ("Can you open Slack, then check my calendar", ["Can you open Slack", "check my calendar"]),
            ("Åpne Outlook og sjekk kalenderen min", ["Åpne Outlook", "sjekk kalenderen min"]),
            ("Open Notepad. Minimize the calculator", ["Open Notepad", "Minimize the calculator"]),
            ("Search for cats and dogs", ["Search for cats and dogs"]), ("Write salt and pepper", ["Write salt and pepper"]),
            ("Open Notepad and Calculator", ["Open Notepad and Calculator"]), ("Open Outlook", ["Open Outlook"]),
            ("I went to the shop and opened the door", ["I went to the shop and opened the door"]),
            ("Open Outlook and stop", ["Open Outlook and stop"])
        })
            if (!SpokenInput.Split(spoken).SequenceEqual(parts)) throw new Exception($"Split wrongly: {spoken} -> {string.Join(" | ", SpokenInput.Split(spoken))}");
        if (TextEntry.Parse("Add and thank you for the help") != new TextEntry.Request("", "and thank you for the help", true) ||
            TextEntry.Parse("Also write see you tomorrow in the message box") != new TextEntry.Request("message", "see you tomorrow", true) ||
            TextEntry.Parse("Legg til hilsen Tobias") != new TextEntry.Request("", "hilsen Tobias", true) ||
            TextEntry.Parse("Write hello there") != new TextEntry.Request("", "hello there") ||
            TextEntry.Parse("Add a new column") != null || TextEntry.Parse("Add the file to the list") != null)
            throw new Exception("A request to add text was read wrongly.");
        var grouped = new SpokenQueue();
        int sentence = grouped.NewGroup();
        grouped.Add("Open Outlook", null, 0, sentence);
        grouped.Add("reply to the first mail", null, 0, sentence);
        grouped.Add("then archive it", null, 0, sentence);
        grouped.Add("Open Notepad", null, 0);
        if (grouped.Next().Text != "Open Outlook" || grouped.Running != sentence || grouped.DropRest(grouped.Running) != 2 || grouped.Count != 1 ||
            grouped.Next().Text != "Open Notepad" || grouped.Running != 0 || grouped.DropRest(grouped.Running) != 0)
            throw new Exception("The rest of a failed sentence was not dropped, or another command was.");
        var queue = new SpokenQueue();
        for (int index = 0; index < SpokenQueue.Capacity; index++)
            if (!queue.Add("open app " + index, "en", index)) throw new Exception("A spoken command was dropped before the queue was full.");
        if (queue.Add("one too many", "en", 99) || queue.Count != SpokenQueue.Capacity || queue.Describe("Opening") != "Opening · 12 queued")
            throw new Exception("The spoken queue did not stop at its capacity.");
        for (int index = 0; index < SpokenQueue.Capacity; index++)
            if (queue.Next() != ("open app " + index, "en", index)) throw new Exception("Spoken commands did not run in the order they were said.");
        if (queue.Count != 0 || queue.Describe("Opening") != "Opening") throw new Exception("The spoken queue did not empty.");
        foreach (string stop in new[] { "Stop.", "Cancel that", "No, stop", "Never mind", "Please stop", "Avbryt", "Glem det" })
            if (!Commands.CancelsWork(stop)) throw new Exception($"Did not stop the running command: {stop}");
        foreach (string command in new[] { "Stop the music", "Open Notepad", "Cancel my meeting", "Don't stop" })
            if (Commands.CancelsWork(command)) throw new Exception($"Stopped the running command by mistake: {command}");
        foreach (var (spoken, command) in new[] {
            ("I want to read the news, open vg.no", "open vg.no"),
            ("I want to read the news. Open bbc.com", "Open bbc.com"),
            ("I want to read the news, OpenVG.no", "OpenVG.no"),
            ("I'd like to check something, so please go to github.com", "go to github.com"),
            ("Let's get some work done, open Outlook", "open Outlook"),
            ("I need to write an email, can you open Outlook", "can you open Outlook"),
            ("I want to open vg.no", "open vg.no"),
            ("I would like you to open Calculator", "open Calculator"),
            ("Jeg vil lese nyheter, åpne vg.no", "åpne vg.no"),
            ("Jeg vil åpne Kalkulator", "åpne Kalkulator"),
            ("It's time to relax, search youtube for jazz", "search youtube for jazz")
        })
            if (Commands.WithoutLeadIn(spoken) != command)
                throw new Exception($"The talk before a command was not dropped: {spoken} => {Commands.WithoutLeadIn(spoken)}");
        foreach (string whole in new[] {
            "open vg.no", "I want to read the news, open it", "I found a page, open that one", "I want to read the news",
            "I want to tell Kari hello, message her", "open notepad, then type I want to read, open vg.no",
            "what happens if I want to read the news, open vg.no", "Jeg vil lese nyheter, åpne den",
            "I want to know what open means"
        })
            if (Commands.WithoutLeadIn(whole) != whole)
                throw new Exception($"A request lost words it needs: {whole} => {Commands.WithoutLeadIn(whole)}");
        if (Commands.Website(Commands.SpokenRequest(Commands.WithoutLeadIn("I want to read the news. OpenVG.no."))) is not
            { Route: Route.Website, Detail: "https://vg.no/" })
            throw new Exception("A spoken reason before a joined site name did not open the site.");

        foreach (var (spoken, name) in new[] {
            ("Bring Outlook into focus", "outlook"), ("Take the Outlook application into focus", "outlook"),
            ("Put Outlook in focus, please", "outlook"), ("Bring the Outlook window to the front", "outlook"),
            ("Can you bring Microsoft Teams to the foreground?", "microsoft teams"), ("Bring up Outlook", "outlook"),
            ("Bring Notepad forward", "notepad"), ("Ta Outlook frem", "outlook"), ("Hent frem Outlook-vinduet", "outlook"),
            ("Sett Outlook i fokus", "outlook")
        })
            if (Commands.FocusTarget(spoken) is not { NamesWindow: true } focus || focus.Name != name)
                throw new Exception($"A request to bring a window forward was missed: {spoken}");
        foreach (var (spoken, name, namesWindow) in new[] {
            ("Focus Outlook", "outlook", false), ("Focus on the Outlook app", "outlook", true),
            ("Focus the search field", "search field", false), ("Fokuser på Outlook", "outlook", false),
            ("Activate the Edge window", "edge", true)
        })
            if (Commands.FocusTarget(spoken) is not { } focus || focus.Name != name || focus.NamesWindow != namesWindow)
                throw new Exception($"A focus request was read wrongly: {spoken}");
        foreach (string other in new[] {
            "open Outlook", "bring me a coffee", "take me to github.com", "put the cursor in the search field",
            "focus", "bring Outlook and Teams to the front then close them all please now"
        })
            if (Commands.FocusTarget(other) is { NamesWindow: true })
                throw new Exception($"A request was mistaken for bringing a window forward: {other}");

        void Search(string spoken, string? currentHost, string? address)
        {
            string? actual = WebSearch.Parse(spoken) is { } search ? WebSearch.Address(search, currentHost) : null;
            if (actual != address) throw new Exception($"A search went to the wrong place: {spoken} on {currentHost} => {actual}");
        }
        Search("Search for cute cats", "www.google.com", "https://www.google.com/search?q=cute%20cats");
        Search("Search for weather in Oslo", "www.google.no", "https://www.google.no/search?q=weather%20in%20oslo");
        Search("Søk etter blåbærpai", "www.google.no", "https://www.google.no/search?q=bl%C3%A5b%C3%A6rpai");
        Search("search for salt and pepper", "www.bing.com", "https://www.bing.com/search?q=salt%20and%20pepper");
        Search("look up rust lifetimes", "duckduckgo.com", "https://duckduckgo.com/?q=rust%20lifetimes");
        Search("search for jazz", "www.youtube.com", "https://www.youtube.com/results?search_query=jazz");
        Search("search for Oslo", "no.wikipedia.org", "https://no.wikipedia.org/w/index.php?search=oslo");
        Search("Search Google for cute cats", null, "https://www.google.com/search?q=cute%20cats");
        Search("Search on YouTube for jazz", "vg.no", "https://www.youtube.com/results?search_query=jazz");
        Search("search for jazz on youtube", null, "https://www.youtube.com/results?search_query=jazz");
        Search("google how to tie a tie", null, "https://www.google.com/search?q=how%20to%20tie%20a%20tie");
        Search("Search the web for \"Glide\" & more?", null, "https://www.google.com/search?q=glide%20%26%20more");
        Search("Søk på nettet etter billige fly", null, "https://www.google.com/search?q=billige%20fly");
        // No search site is open or named, so the request stays with the app in front.
        Search("search for Kari", null, null);
        Search("search for cute cats", "vg.no", null);
        Search("search for cute cats", "mail.google.com", null);
        Search("search for cute cats", "google.com.evil.example", null);
        Search("search for cats, then open the first result", "www.google.com", null);
        Search("search for it", "www.google.com", null);
        Search("google chrome", null, null);
        Search("search for " + new string('x', 60), "www.google.com", null);
        Search("search this page", "www.google.com", null);
        if (Commands.ImmediateShortcut("search this page", false) != "find")
            throw new Exception("Find on page must be decided before a web search.");

        // Dictated text is never reworded, and neither is an exact shortcut.
        foreach (string literal in new[] {
            "Tell Kari I will be late for me please.", "Message Kari saying open vg.no, please", "Okay, write how are you",
            "Open notepad and type okay now open vg.no for me", "next tab", "Go back to the previous page."
        })
            if (Commands.NaturalRequest(literal) != literal)
                throw new Exception($"Words were taken out of a literal request: {literal} => {Commands.NaturalRequest(literal)}");

        foreach (string thought in new[] { "Hmm, let me think.", "Um, okay.", "Hold on.", "Uh... well, let's see.", "La meg tenke." })
            if (!Commands.IsThinkingAloud(thought)) throw new Exception($"Thinking aloud was treated as a request: {thought}");
        foreach (string request in new[] { "Okay, open Outlook", "Stop", "Cancel", "Yes", "No", "Back", "Home", "Wait for the Save button", "Hmm, open vg.no" })
            if (Commands.IsThinkingAloud(request)) throw new Exception($"A request was dropped as thinking aloud: {request}");

        foreach (string half in new[] { "Search for", "Open the", "Go to.", "I want to", "Switch to", "Åpne", "Søk etter" })
            if (!Commands.IsUnfinished(half)) throw new Exception($"A sentence cut by a pause was not held for its second half: {half}");
        foreach (string whole in new[] { "Search for cute cats", "Open Outlook", "Zoom in", "Back", "Yes I want to send", "Go to vg.no" })
            if (Commands.IsUnfinished(whole)) throw new Exception($"A complete sentence was held back: {whole}");

        // Two halves of one sentence become the whole command once joined.
        foreach (var (first, second, whole) in new[]
        {
            ("Open", "Notepad.", "open notepad"),
            ("Calculate 12 times", "8.", "calculate 12 times 8"),
            ("What is 250 minus", "75?", "what is 250 minus 75?"),
            ("Open Calculator and", "Notepad.", "open calculator, then open notepad"),
            ("Take a note,", "call the dentist tomorrow.", "write in notepad “Call the dentist tomorrow”"),
            ("Make a shopping list with", "milk, eggs and bread.", "write in notepad “Shopping list: milk, eggs and bread”"),
            ("Search for", "cheap flights to Oslo.", "search for cheap flights to oslo"),
            ("Go to", "vg.no.", "go to vg.no")
        })
        {
            if (!Commands.IsUnfinished(first)) throw new Exception($"“{first}” was not held for its second half.");
            string joined = first.TrimEnd('.', '!', '?', ',', '…', ' ') + " " + second;
            string request = Commands.SpokenRequest(Commands.NaturalRequest(joined)).TrimEnd('.');
            if (Commands.IsUnfinished(joined) || !request.Equals(whole, StringComparison.OrdinalIgnoreCase))
                throw new Exception($"“{first}” + “{second}” became “{request}”.");
        }
        foreach (string whole in new[] { "Open Notepad", "Calculate 12 times 8", "Log in", "Zoom in", "What is the time", "Take a note, call the dentist" })
            if (Commands.IsUnfinished(whole)) throw new Exception($"A complete sentence was held back: {whole}");

        foreach (var (spoken, line) in new[]
        {
            ("Make a shopping list with milk, eggs and bread.", "Shopping list: milk, eggs and bread"),
            ("Okay, write a note: call the dentist tomorrow.", "Call the dentist tomorrow"),
            ("Add milk and \"oat\" cookies to my shopping list", "Shopping list: milk and oat cookies"),
            ("Lag en handleliste med melk, egg og brød", "Handleliste: melk, egg og brød"),
            ("Note to self: buy flowers", "Buy flowers")
        })
            if (Commands.NoteRequest(spoken) != "write in notepad “" + line + "”")
                throw new Exception($"“{spoken}” became the note {Commands.NoteRequest(spoken)}.");
        foreach (string other in new[] { "Write a note to Kari", "Make a list", "Write hello world", "Note the time", "Add Kari to the meeting" })
            if (Commands.NoteRequest(other) != null) throw new Exception($"“{other}” was taken as a Notepad note.");

        foreach (var (spoken, keys, answer, calculator) in new[]
        {
            ("Calculate 12 times 8.", "12*8=", "96", true),
            ("What is 15 percent of 200?", "200*0.15=", "30", false),
            ("Use the calculator to subtract 5 from 20", "20-5=", "15", true),
            ("what is two plus two", "2+2=", "4", false),
            ("Hva er 7,5 delt på 2,5?", "7.5/2.5=", "3", false),
            ("Calculate 1 divided by 3", "1/3=", "0.3333333333", true)
        })
            if (Sum.Parse(spoken) is not { } sum || sum.Keys != keys || sum.Answer != answer || sum.UseCalculator != calculator)
                throw new Exception($"“{spoken}” was calculated as {Sum.Parse(spoken)}.");
        foreach (string other in new[] { "What is 5 divided by 0?", "2 - 1", "Open 2 tabs", "What is the capital of Australia?", "12 times", "Calculate my taxes" })
            if (Sum.Parse(other) != null) throw new Exception($"“{other}” was taken as a sum.");
        if (!Sum.Shows("Resultatet er 96", 96) || !Sum.Shows("Display is 1,234.5", 1234.5m) || !Sum.Shows("Display is 0.3333333333333333", 1m / 3) ||
            Sum.Shows("Display is 97", 96) || Sum.Shows("Display is 0", 96) || Sum.Shows("", 96))
            throw new Exception("Calculator's display was compared wrongly.");

        // The mail conversation from the test session, sentence by sentence.
        if (MailCompose.Parse("I want to send a mail.") is not { Kind: "Start", To: "", Body: "" } ||
            MailCompose.Continue("Write \"how are you?\"") is not { Kind: "Body", Body: "how are you?" } ||
            MailCompose.Continue("write how are you?") is not { Kind: "Body", Body: "how are you?" } ||
            MailCompose.Continue("Send to test.person90@example.com.") is not { Kind: "Recipient", To: "test.person90@example.com" } ||
            MailCompose.Continue("send it to test person 90 at example dot com") is not { Kind: "Recipient", To: "testperson90@example.com" } ||
            MailCompose.Continue("Yes, I am sure I want to send.") is not { Kind: "Send" } ||
            MailCompose.Continue("Yes") is not { Kind: "Send" } || MailCompose.Continue("Send it") is not { Kind: "Send" } ||
            MailCompose.Continue("Never mind") is not { Kind: "Cancel" } || MailCompose.Continue("Don't send it") is not { Kind: "Cancel" } ||
            MailCompose.Continue("Open vg.no") != null || MailCompose.Continue("send to Kari") != null ||
            MailCompose.Parse("Send an email to test@example.com saying see you at five") is not
                { Kind: "Start", To: "test@example.com", Body: "see you at five" } ||
            MailCompose.Parse("Send an email to Kari") != null || MailCompose.Parse("check my email") != null ||
            MailCompose.Parse("Send a message to Kari") != null)
            throw new Exception("The spoken mail conversation was read wrongly.");
        string compose = MailCompose.ComposeAddress("Gmail", "test.person90@example.com", "how are \"you\"? 50% & more");
        if (compose != "https://mail.google.com/mail/?view=cm&fs=1&to=test.person90%40example.com&body=how%20are%20%27you%27%3F%2050%25%20%26%20more" ||
            !MailCompose.ComposeAddress("Outlook", "a@example.com", "hi").StartsWith("https://outlook.office.com/mail/deeplink/compose?to=a%40example.com&body=hi"))
            throw new Exception($"A mail draft address was built wrongly: {compose}");

        if (!NewsRequest.Known(["github.com", "www.vg.no", "nrk.no", "vg.no.example.org", "mail.google.com"]).SequenceEqual(["www.vg.no", "nrk.no"]) ||
            NewsRequest.Known(["github.com"]).Length != 0 || NewsRequest.Matches("read my news feed about Kari") ||
            NewsRequest.Matches("open the newspaper app settings") || !NewsRequest.Matches("Sjekk nyhetene"))
            throw new Exception("The user's own news site was not found among visited sites, or a visited page was guessed to be news.");

        Console.WriteLine("Lead-in talk, window focus requests and search-site requests resolved locally.");
    }
}
