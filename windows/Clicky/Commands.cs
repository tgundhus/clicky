using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal enum Route { Handled, Cancel, Hold, Answer, ListButtons, FollowUp, Local, Open, Website, Point, ConfirmClick, Suggest, Clarify, Unknown }
internal sealed record Decision(Route Route, string Detail);

internal sealed class Commands(Func<string, CancellationToken, Task<string?>> predict)
{
    internal static readonly Dictionary<string, string> Labels = new()
    {
        ["scroll_up"] = "Scroll up", ["scroll_down"] = "Scroll down",
        ["next_tab"] = "Next tab", ["previous_tab"] = "Previous tab",
        ["zoom_in"] = "Zoom in", ["zoom_out"] = "Zoom out",
        ["back"] = "Go back", ["forward"] = "Go forward",
        ["new_tab"] = "New tab", ["find"] = "Find on page", ["reload"] = "Reload"
    };

    private static readonly Dictionary<string, string> Shortcuts = new()
    {
        ["back"] = "back", ["forward"] = "forward",
        ["go back one page"] = "back", ["go forward one page"] = "forward",
        ["open a new tab"] = "new_tab", ["open new tab"] = "new_tab",
        ["switch tabs"] = "next_tab", ["neste fane"] = "next_tab", ["forrige fane"] = "previous_tab",
        ["ny fane"] = "new_tab", ["åpne ny fane"] = "new_tab", ["åpne en ny fane"] = "new_tab",
        ["zoom inn"] = "zoom_in", ["zoom ut"] = "zoom_out", ["oppdater siden"] = "reload",
        ["gå tilbake"] = "back", ["gå frem"] = "forward", ["gå fram"] = "forward", ["søk på siden"] = "find",
        ["refresh"] = "reload", ["reload the page"] = "reload", ["refresh the page"] = "reload",
        ["find"] = "find", ["open find"] = "find",
        ["increase the browser zoom"] = "zoom_in", ["decrease the browser zoom"] = "zoom_out",
        ["make the page bigger"] = "zoom_in", ["make the page smaller"] = "zoom_out",
        ["make everything on the page smaller"] = "zoom_out",
        ["make everything on the page bigger"] = "zoom_in",
        ["scroll down a bit"] = "scroll_down", ["scroll up a bit"] = "scroll_up",
        ["scroll the page down"] = "scroll_down", ["scroll the page up"] = "scroll_up"
    };

    private static readonly HashSet<string> Applications = ["calculator", "notepad", "file explorer"];

    // Only an explicit exact request for one navigational control may skip the second click.
    // The helper still requires the same unique control, bounds, window and runtime ID twice.
    internal static bool DirectNavigation(Decision request, string actual) =>
        request.Route == Route.ConfirmClick && request.Detail.Equals(actual, StringComparison.OrdinalIgnoreCase)
        && actual.ToLowerInvariant() is "downloads" or "menu" or "help" or "more options" or "settings"
            or "show details" or "hide details" or "expand" or "collapse" or "find" or "new tab"
            or "zoom in" or "zoom out";

    // Keep uncertain navigation, sensitive text and mixed requests on the device.
    private static readonly Regex PrivateOrAmbiguous = new(
        @"\b(?:ikke|aldri|stopp|avbryt|vent|uten|deretter|slett|betal|la være|to ganger|passord(?:et)?|hemmelig|" +
        @"no|not|never|don'?t|won'?t|stop|cancel|wait|except|unless|instead|avoid|without|then|twice|again|delete|erase|" +
        @"send|submit|pay|buy|purchase|passwords?|passcode|token|secret|api[ _-]?(?:key|nøkkel)|private key|credit card|clipboard)\b" +
        @"|(?:sk-|bearer )\S+|@|^(?:type|write|dictate|paste|skriv|lim inn|dikter)\b",
        RegexOptions.CultureInvariant);
    private static readonly Regex Navigation = new(
        @"\b(?:scroll(?:ing|ed|e)?|tabs?|back|forward|zoom(?:ing|ed|e)?|pages?|magnification|history|click|press|point|reload|refresh|" +
        @"button|window|mouse|cursor|fane[nr]?|rulle?|skrolle?|bla|tilbake|fram|frem|siden|oppdatere?|klikk|trykk)\b");
    private static readonly Regex OpenAction = new(
        @"^(?:open|launch|start|switch to|go to|visit|åpne|bytt til|gå til|besøk) ");
    private static readonly Regex MixedAction = new(
        @"(?:^|[ ,])(?:and|or|then|but|if|instead|not|never|don't|dont|og|eller|så|deretter|men|hvis|ikke|aldri)(?:[ ,]|$)" +
        @"|(?:[.!?] |[;,] ?)(?:open|launch|start|switch|click|press|go|scroll|zoom|reload|refresh|next|previous|åpne|bytt|gå|klikk|trykk|rull|skroll|oppdater|neste|forrige)\b");
    private static readonly Regex Target = new(
        @"^(point to|show me|where is|where's|click|press|pek på|hvor er|klikk på|trykk på) (?:the )?(.+?)(?: button)?\??$");
    private static readonly Regex WebsiteRequest = new(
        @"^(?:please )?(?:(?:can|could|would) you |(?:kan|kunne|vil) du )?(?:please |vennligst )?(?:open|go to|visit|browse to|navigate to|take me to|åpne|gå til|besøk) " +
        @"(?<address>\S+(?: (?:dot|punktum) [a-z]{2,24})?)(?: in (?:(?:my|the) )?(?:default )?browser| i (?:standard)?nettleseren(?: min)?)?(?: please)?[.?!]?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex WebHost = new(
        @"^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly Dictionary<(string App, string Phrase), string> approved = new();

    static Commands()
    {
        foreach (var command in Labels)
            Shortcuts[command.Value.ToLowerInvariant()] = command.Key;

        // Expand only fixed phrases. A target name, quantity or extra instruction must never
        // be discarded to make a shortcut match.
        Add("back", "go back a page", "go back 1 page", "take me back", "take me back a page", "take me back one page",
            "go back to the previous page", "go to the previous page", "tilbake", "gå tilbake til forrige side", "gå tillbake");
        Add("forward", "go forward a page", "go forward 1 page", "take me forward a page", "take me forward one page");
        foreach (string count in new[] { "en", "én", "1" })
            foreach (string direction in new[] { "tilbake", "frem", "fram" })
                Add(direction == "tilbake" ? "back" : "forward",
                    $"gå {direction} {count} side", $"gå {count} side {direction}");

        Add("new_tab", "new browser tab", "open a new browser tab", "open another tab", "create a new tab",
            "lag en ny fane", "lage en ny fane", "åpne ei ny fane", "åpne en ny nettleserfane");
        Add("reload", "reload page", "refresh page", "refresh this page", "reload this page", "reload this tab",
            "refresh this tab", "refresh the current tab", "reload the current tab", "last siden på nytt",
            "laste siden på nytt", "oppdater nettsiden", "oppdatere nettsiden", "oppdatere siden", "oppdater denne siden");
        Add("find", "open the find bar", "find on this page", "find on the page", "search this page",
            "search on this page", "søk på denne siden", "søke på denne siden", "søke på siden");
        foreach (var (order, side, norwegian) in new[] { ("next", "right", "neste"), ("previous", "left", "forrige") })
        {
            string action = order + "_tab";
            Add(action, $"{order} browser tab", $"switch one tab to the {side}");
            foreach (string verb in new[] { "switch to", "move to", "go to", "take me to" })
                Add(action, $"{verb} {order} tab", $"{verb} the {order} tab", $"{verb} the {order} browser tab",
                    $"{verb} the tab on the {side}", $"{verb} the tab to the {side}");
            foreach (string verb in new[] { "gå til", "bytt til", "bytte til" })
                Add(action, $"{verb} den {norwegian} fanen", $"{verb} {norwegian} fane");
        }
        foreach (var (direction, norwegian) in new[] { ("down", "ned"), ("up", "opp") })
        {
            string action = "scroll_" + direction;
            Add(action, $"scroll {direction} the page", $"scroll {direction} a little", $"scroll {direction} a little bit");
            foreach (string verb in new[] { "scroll", "scrolle", "skroll", "skrolle", "rull", "rulle", "bla" })
                Add(action, $"{verb} {norwegian}", $"{verb} {norwegian}over", $"{verb} litt {norwegian}",
                    $"{verb} litt {norwegian}over", $"{verb} {norwegian} litt");
        }
        Add("zoom_in", "make this page bigger", "make this page larger", "make the page larger",
            "gjør siden større", "gjøre siden større");
        Add("zoom_out", "make this page smaller", "gjør siden mindre", "gjøre siden mindre");
        foreach (var (direction, norwegian) in new[] { ("in", "inn"), ("out", "ut") })
            Add("zoom_" + direction, $"zoom {direction} a bit", $"zoom {direction} a little", $"zoom {direction} a little bit",
                $"zoom litt {norwegian}", $"zoom {norwegian} litt", $"zoome {norwegian}",
                $"zoome litt {norwegian}", $"zoome {norwegian} litt");

        static void Add(string action, params string[] phrases)
        {
            foreach (string phrase in phrases) Shortcuts.Add(phrase, action);
        }
    }

    internal static string Normalize(string text) =>
        string.Join(' ', text.ToLowerInvariant().Replace('’', '\'').Split((char[]?)null,
            StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.', '!');

    // Dictation sometimes joins the verb to a short domain or splits an app's name.
    internal static string SpokenRequest(string text)
    {
        string request = Regex.Replace(text, @"^open(?=[a-z]{2}\.[a-z]{2} in (?:my |the )?browser[.!?]?$)",
            "Open ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return Regex.Replace(request, @"^(open|launch|start) matter most[.!?]?$", "$1 Mattermost",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    internal void Forget() => approved.Clear();

    internal void Remember(string app, string request, string action)
    {
        if (app.Length == 0 || !Labels.ContainsKey(action) || approved.Count >= 128) return;
        approved[(app, Normalize(request))] = action;
    }

    internal static Decision? Website(string text)
    {
        // Parse the complete request before testing for negation. The .no TLD is part of a host.
        var match = WebsiteRequest.Match(string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
        if (!match.Success) return null;
        string address = match.Groups["address"].Value.TrimEnd('.', '?', '!');
        address = address.Replace(" dot ", ".", StringComparison.OrdinalIgnoreCase).Replace(" punktum ", ".", StringComparison.OrdinalIgnoreCase);
        if (!address.Contains('.') && !address.Contains(':') && !address.Contains('\\')) return null;
        const string invalid = "Give me one website address, like vg.no.";
        if (address.IndexOfAny(['\\', '"', '<', '>', '@']) >= 0) return new(Route.Hold, invalid);
        if (!address.Contains("://")) address = "https://" + address;
        if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? site) ||
            site.Scheme is not ("http" or "https") || !site.IsDefaultPort ||
            site.UserInfo.Length != 0 || !WebHost.IsMatch(site.Host))
            return new(Route.Hold, invalid);
        return new(Route.Website, site.AbsoluteUri);
    }

    private static string? LocalAnswer(string phrase, string app) => phrase.TrimEnd('?') switch
    {
        "hei" or "hei glide" or "hei, glide" or "heisann" or "hallo" or "hallo glide" or "hallo, glide" or
            "god morgen" or "god dag" or "god kveld" or "hvordan går det" or "hvordan har du det" =>
            "Hei! Hva kan jeg hjelpe deg med?",
        "korleis går det" => "Hei! Kva kan eg hjelpe deg med?",
        "hva heter du" or "hvem er du" or "hva er navnet ditt" => "Jeg heter Glide og er skrivebordsassistenten din.",
        "kva heiter du" or "kven er du" => "Eg heiter Glide og er skrivebordsassistenten din.",
        "hva er klokka" or "hva er klokken" or "hvor mye er klokka" or "hvor mye er klokken" or
            "hva er klokka nå" or "hva er klokken nå" or "hvor mye er klokka nå" or "hvor mye er klokken nå" =>
            $"Klokken er {DateTime.Now:HH:mm}.",
        "kva er klokka" or "kor mykje er klokka" => $"Klokka er {DateTime.Now:HH:mm}.",
        "hvilken dag er det" or "hvilken dag er det i dag" or "hva er datoen" or "hva er datoen i dag" =>
            $"I dag er det {DateTime.Today.ToString("D", CultureInfo.GetCultureInfo("nb-NO"))}.",
        "kva dag er det" or "kva dag er det i dag" or "kva er datoen" or "kva er datoen i dag" =>
            $"I dag er det {DateTime.Today.ToString("D", CultureInfo.GetCultureInfo("nn-NO"))}.",
        "hvilken app er jeg i" or "hvilken app er aktiv" or "hvilken app er dette" =>
            app.Length == 0 ? "Velg et vindu først." : $"Du er i {app}.",
        "hjelp" or "hjelp meg" or "hjelpe meg" or "hva kan du gjøre" or "hva kan du hjelpe meg med" or
            "hvordan bruker jeg glide" => "Jeg kan åpne apper og nettsider, bytte fane og skrive utkast i Mattermost.",
        "kva kan du gjere" or "kva kan du hjelpe meg med" or "korleis bruker eg glide" =>
            "Eg kan opne appar og nettsider, byte fane og skrive utkast i Mattermost.",
        "takk" or "takk glide" or "takk, glide" or "tusen takk" => "Bare hyggelig!",
        "hello" or "hey" or "hi" or "hello glide" or "hey glide" or "hi glide" =>
            "Hi, I’m Glide. Ask me what I can do, or tell me what you’re looking for.",
        "what's your name" or "who are you" or "what is your name" =>
            "I’m Glide, your little desktop companion.",
        "help" or "what can you do" or "how do i use this" =>
            "Try “Open Calculator” or “What can I see here?” With a provider, say “Plan on screen” followed by a task.",
        "what time is it" or "what's the time" or "what is the time" => $"It’s {DateTime.Now:t}.",
        "what day is it" or "what's the date" or "what is the date" or "what day is it today" => $"Today is {DateTime.Today:D}.",
        "what app is this" or "what app am i in" or "which app is active" =>
            app.Length == 0 ? "Select a window and ask me again." : $"You’re in {app}.",
        "thank you" or "thanks" or "thanks glide" => "You’re welcome!",
        _ => null
    };

    private static readonly Regex Courtesy = new(
        @"^(?:(?:please|vennligst),? )?(?:(?:can|could|would) you |(?:kan|kunne|vil) du )?(?:(?:please|vennligst),? )?");

    internal static string StripCourtesy(string phrase)
    {
        phrase = Courtesy.Replace(phrase.TrimEnd('?'), "");
        if (phrase.EndsWith(" please", StringComparison.Ordinal)) return phrase[..^7].TrimEnd(',');
        if (phrase.EndsWith(", takk", StringComparison.Ordinal)) return phrase[..^6];
        return phrase;
    }

    private static readonly Regex ShortcutGreeting = new(@"^(?:hey |hei )?glide,? ");
    private static readonly Regex ShortcutCourtesy = new(@"^vær så snill (?:å )?|,? (?:for me|for meg|thanks|takk|er du snill)$");

    internal static string? BrowserShortcut(string phrase)
    {
        if (Shortcuts.TryGetValue(phrase, out string? action)) return action;
        string command = StripCourtesy(ShortcutGreeting.Replace(phrase, ""));
        if (Shortcuts.TryGetValue(command, out action)) return action;
        return Shortcuts.GetValueOrDefault(ShortcutCourtesy.Replace(command, ""));
    }

    // Run before app, workflow and contact discovery. A pending dictation always
    // owns the next line, even when its entire body sounds like a command.
    internal static string? ImmediateShortcut(string text, bool composing) =>
        !composing && text.Length <= 600 ? BrowserShortcut(Normalize(text)) : null;

    internal static bool IsSensitiveRequest(string text) =>
        PrivateOrAmbiguous.IsMatch(StripCourtesy(ShortcutGreeting.Replace(Normalize(text), "")));

    private static string AppRequest(string text, string phrase)
    {
        if (phrase.StartsWith("åpne ") || phrase.StartsWith("start ") || phrase.StartsWith("launch "))
            phrase = "open " + phrase[(phrase.IndexOf(' ') + 1)..];
        if (phrase.StartsWith("bytt til ")) phrase = "switch to " + phrase[9..];
        return phrase switch
        {
            "open kalkulator" or "open kalkulatoren" => "open calculator",
            "open notisblokk" => "open notepad",
            "open filutforsker" or "open filutforskeren" => "open file explorer",
            _ => phrase.StartsWith("open ") || phrase.StartsWith("switch to ") ? phrase : text
        };
    }

    // Draft continuation consumes the entire line, including anything that looks like a command.
    // Exact shortcuts and sites take precedence over the broader app-name matcher.
    internal async Task<Decision> DecideAsync(string text, string app, CancellationToken token,
        Func<string, CancellationToken, Task<bool>>? handleApp = null)
    {
        token.ThrowIfCancellationRequested();
        if (text.Length > 600) return new(Route.Hold, "Use a shorter request.");
        string phrase = Normalize(text);
        if (BrowserShortcut(phrase) is string direct) return new(Route.Local, direct);
        phrase = StripCourtesy(phrase);
        if (phrase is "cancel" or "stop" or "never mind" or "avbryt" or "stopp" or "") return new(Route.Cancel, "");
        if (LocalAnswer(phrase, app) is string answer) return new(Route.Answer, answer);
        if (phrase.TrimEnd('?') is "what can i click" or "what buttons are there" or "what buttons can you see" or "show buttons")
            return new(Route.ListButtons, "");
        if (phrase is "click it" or "click that") return new(Route.FollowUp, "");
        if (!text.Contains('@') && Website(text) is { } site) return site;
        // The app callback can launch an exact match. Reject compound instructions
        // before either that callback or the learned shortcuts can act on them.
        if (MixedAction.IsMatch(phrase) && (OpenAction.IsMatch(phrase) || Navigation.IsMatch(phrase)))
            return new(Route.Hold, "Use one command at a time. Nothing was shared.");
        string request = AppRequest(text, phrase);
        // Mailbox commands can contain @ or a .no domain. Only a complete local mailbox
        // request should reach the app callback when the text would otherwise be held.
        bool sensitive = IsSensitiveRequest(text);
        bool mailbox = sensitive && MailRecognition.Parse(request) is { } inbox && Mailboxes.IsAddress(inbox.Key);
        if (handleApp != null && (!sensitive || mailbox) && await handleApp(request, token))
            return new(Route.Handled, "");
        token.ThrowIfCancellationRequested();
        if (sensitive) return new(Route.Hold, "No action taken. Nothing was shared.");
        string normalized = Normalize(request);
        if (normalized.StartsWith("open ", StringComparison.Ordinal) && Applications.Contains(normalized[5..]))
            return new(Route.Open, normalized[5..]);

        Match target = Target.Match(phrase);
        if (target.Success)
        {
            string label = target.Groups[2].Value.Trim();
            bool click = target.Groups[1].Value is "click" or "press" or "klikk på" or "trykk på";
            if (label.Length is 0 or > 100 || label is "it" or "that" or "this")
                return new(Route.Hold, "Say the name of one visible control.");
            return new(click ? Route.ConfirmClick : Route.Point, label);
        }

        if (approved.TryGetValue((app, Normalize(text)), out string? remembered))
            return new(Route.Local, remembered);

        // A factual question about a command should never turn into a proposed click.
        if (Regex.IsMatch(phrase, @"^(hva|hvem|hvorfor|hvordan|når|hvilken|forklar|what|why|who|how|when|which|explain|tell me about)\b"))
            return new(Route.Unknown, "No local answer.");
        // The fixed browser classifier cannot resolve a native control. Leave
        // that to the screen matcher instead of paying for two inferences.
        bool browser = app.ToLowerInvariant() is "chrome" or "msedge" or "brave" or "firefox" or "opera" or "vivaldi";
        string? suggestion = browser ? await predict(text, token) : null;
        token.ThrowIfCancellationRequested();
        if (suggestion != null && Labels.ContainsKey(suggestion))
            return new(Route.Suggest, suggestion);
        return Navigation.IsMatch(phrase)
            ? new(Route.Clarify, "Choose the action you meant.")
            : new(Route.Unknown, "No local match.");
    }
}
