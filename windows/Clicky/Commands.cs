using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
        ["make the text bigger"] = "zoom_in", ["make the text smaller"] = "zoom_out",
        ["make everything on the page smaller"] = "zoom_out",
        ["make everything on the page bigger"] = "zoom_in",
        ["scroll down a bit"] = "scroll_down", ["scroll up a bit"] = "scroll_up",
        ["scroll the page down"] = "scroll_down", ["scroll the page up"] = "scroll_up"
    };

    private static readonly HashSet<string> Applications = ["calculator", "notepad", "file explorer"];

    // A press that sends, deletes, pays, installs, signs out or answers a prompt is shown for review first.
    private static readonly Regex Consequential = new(
        @"\b(?:send|sende|sent|reply|svar|post|publish|publiser|share|del|submit|delete|remove|erase|discard|clear|empty|reset|format|" +
        @"slett|fjern|forkast|tøm|tilbakestill|pay|buy|purchase|order|checkout|check out|book|donate|subscribe|unsubscribe|transfer|" +
        @"betal|kjøp|bestill|overfør|install|uninstall|update|upgrade|installer|avinstaller|oppdater|sign out|log out|sign in|log in|" +
        @"logg ut|logg inn|yes|ok|okay|confirm|accept|agree|allow|approve|continue|proceed|apply|save|overwrite|replace|run|execute|" +
        @"ja|bekreft|godta|tillat|godkjenn|fortsett|bruk|lagre|erstatt|kjør|close|exit|quit|end|leave|hang up|lukk|avslutt|forlat|legg på|" +
        @"block|report|unfriend|unfollow|merge|deploy|shut down|restart|sleep|slå av|start på nytt)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool AsksFirst(string label) => Consequential.IsMatch(label);

    // An explicit request that names one visible control exactly may skip the second click,
    // unless its name says the press can have a consequence. The helper still requires the
    // same unique control, bounds, window and runtime ID twice.
    internal static bool DirectNavigation(Decision request, string actual) =>
        request.Route == Route.ConfirmClick && request.Detail.Equals(actual, StringComparison.OrdinalIgnoreCase)
        && !AsksFirst(actual);

    // Keep uncertain navigation, sensitive text and mixed requests on the device.
    // The "no" of a Norwegian address such as vg.no is part of a name, not a refusal.
    private static readonly Regex PrivateOrAmbiguous = new(
        @"\b(?:ikke|aldri|stopp|avbryt|vent|uten|deretter|slett|betal|la være|to ganger|passord(?:et)?|hemmelig|" +
        @"(?<![\p{L}\p{N}]\.)no|not|never|don'?t|won'?t|stop|cancel|wait|except|unless|instead|avoid|without|then|twice|again|delete|erase|" +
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
        @"^(point to|show me|where is|where's|click(?: on)?|press(?: on)?|tap(?: on)?|hit|push|pek på|hvor er|klikk(?: på)?|trykk(?: på)?) (?:the |on the )?(.+?)(?:[ -](?:button|link|menu item|menu|option|icon|knapp(?:en)?|lenk[ea]n?|meny(?:en)?))?\??$");

    // The whole request names one visible control, so nothing but that name decides what happens.
    internal static bool NamesControl(string text) => Target.Match(StripCourtesy(Normalize(text))) is { Success: true } named &&
        Regex.IsMatch(named.Groups[1].Value, "^(?:click|press|tap|hit|push|klikk|trykk)") && named.Groups[2].Value.Split(' ').Length <= 5 &&
        !Regex.IsMatch(named.Groups[2].Value, @"password|passord|passcode|secret|token|key|card|clipboard|@| and | or | then | og | eller ");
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

    // Whisper writes a spoken site straight after the verb: "OpenVG.no", "OpenGithub.com".
    private static readonly Regex JoinedSite = new(
        @"^(?<verb>open|åpne)(?=(?<name>[\p{L}\p{N}-]+)(?:\.[\p{L}\p{N}-]+)*\.\p{L}{2,24}(?:[\s.!?]|$))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // Sites whose own name starts with the verb are left whole.
    private static readonly HashSet<string> SitesNamedOpen = new(StringComparer.OrdinalIgnoreCase)
    {
        "openai", "opentable", "openstreetmap", "opensea", "openoffice", "opensuse", "openvpn", "openrouter",
        "opensource", "opensubtitles", "openweathermap", "openweather", "openlibrary", "opendns", "openstack",
        "openshift", "openreview", "openclassrooms", "openbsd", "openssl", "openssh", "openwrt", "opencv",
        "openproject", "opencollective"
    };

    // Dictation sometimes joins the verb to a site or splits an app's name.
    internal static string SpokenRequest(string text)
    {
        // Whisper sometimes writes a whole sentence inside quotation marks.
        if (Regex.Match(text.Trim(), "^[\"“]([^\"“”]+)[\"”]$") is { Success: true } quoted) text = quoted.Groups[1].Value;
        string request = JoinedSite.Replace(text, joined =>
            SitesNamedOpen.Contains(joined.Groups["verb"].Value + joined.Groups["name"].Value)
                ? joined.Value : joined.Groups["verb"].Value + " ");
        return Regex.Replace(request, @"^(open|launch|start) matter most[.!?]?$", "$1 Mattermost",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static readonly Regex LeadingConnector = new(
        @"^(?:and then|and now|and also|then|and|after that|okay|ok|alright|now|also|og så|og deretter|deretter|så|og)[ ,]+(?=\S)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // In active listening a pause ends a command and Glide runs it. The next command then often
    // opens with the word that would have joined the two: "open my email" … "and find my calendar".
    internal static string ContinuedRequest(string text) => LeadingConnector.Replace(text.TrimStart(), "");

    private const string StandaloneCommand =
        @"(?<command>(?:(?:can|could|would) you |(?:kan|kunne|vil) du )?(?:open|launch|start|go to|go back to|visit|navigate to|switch to|switch back to|" +
        @"take me to|search|google|look up|focus|bring|pull up|check|find|show me|show|click|press|tap|select|choose|expand|collapse|scroll|zoom|klikk|trykk|velg|åpne|gå til|besøk|bytt til|søk|fokuser|sjekk|finn|vis meg|vis)" +
        @"(?:\b|(?<=open|åpne)(?=\S+\.\p{L}{2,})).*)$";
    // People say why before what: "I want to read the news, open vg.no". The reason ends at the punctuation.
    // Norwegian "i Teams, …" names an app and is not a reason.
    private static readonly Regex ReasonThenCommand = new(
        @"^(?:i (?:want|need|have|wish|would|think|guess|am|was|just|really|should|must|wanna|feel)|i'm|i've|i'd|i'll|we|we're|let's|let me|" +
        @"it's|it is|that's|this is|time to|jeg|vi|la oss|la meg|det er) [^,.;:!?]{1,120}[,.;:!?]+ *" +
        @"(?:(?:so|and|then|så|og) )?(?:(?:please|vennligst),? )?" + StandaloneCommand,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // "I want to open vg.no" is the command itself.
    private static readonly Regex WishedCommand = new(
        @"^(?:i (?:want|need|wish|would like|have) (?:you )?to|i'd like (?:you )?to|i wanna|jeg vil|jeg ønsker å|jeg må) " + StandaloneCommand,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // "I want to see my calendar" asks to be shown it.
    private static readonly Regex WishedView = new(
        @"^(?:i (?:want|need|wish|would like|have) to|i'd like to|i wanna|let me|jeg vil|la meg) (?:see|look at|have a look at|take a look at|se|se på) (?<what>\S.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // A command that points back at the reason cannot run without it.
    private static readonly Regex RefersBack = new(
        @"\b(?:it|that|this|them|those|these|there|one|den|det|dem|disse|dit|der)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Drops the talk around one command. Everything from the command verb onward is kept unchanged.
    internal static string WithoutLeadIn(string text)
    {
        string request = text.Trim();
        var match = ReasonThenCommand.Match(request);
        if (!match.Success) match = WishedCommand.Match(request);
        if (!match.Success)
            return WishedView.Match(request) is { Success: true } view && !RefersBack.IsMatch(view.Groups["what"].Value)
                ? "show me " + view.Groups["what"].Value : text;
        string command = match.Groups["command"].Value;
        return RefersBack.IsMatch(command) ? text : command;
    }

    private const RegexOptions Loose = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    // Words a message, note or dictation carries literally. Such a request is never reworded.
    private static readonly Regex CarriesLiteralText = new(
        @"\b(?:message|dm|tell|say|saying|says|write|type|draft|compose|reply|note|send|dictate|paste|copy|skriv|si til|melding|beskjed|svar|notat|kopier|lim inn)\b", Loose);
    private static readonly Regex OpeningFiller = new(
        @"^(?:(?:hey |hei )?glide|okay|ok|alright|all right|right|so|well|now|just|um+|uh+|hm+|er+m|oh|please|go ahead and|and then|and now|then|and|also|" +
        @"og så|og|så|nå|deretter|ok da|greit)[,.!]* +(?=\S)", Loose);
    private static readonly Regex ClosingFiller = new(
        @",? (?:for me|please|right now|real quick|quickly|if you can|if you could|when you can|thanks|thank you|now|again|would you|will you|" +
        @"takk|for meg|er du snill|nå|igjen)[.!?]*$", Loose);
    private static readonly Regex OpenUp = new(@"^(?<lead>(?:(?:can|could|would|will) you )?(?:please )?)(?:open up|fire up|start up) ", Loose);
    private static readonly Regex OpenThe = new(@"^(?<lead>(?:(?:can|could|would|will) you )?(?:please )?open) the (?!(?:first|second|third|next|previous|last|new)\b)", Loose);
    private static readonly Regex Reach = new(
        @"^(?<lead>(?:(?:can|could|would|will) you )?(?:please )?)(?:pull up|bring up|take me (?:over )?to|bring me to|get me to|head (?:over )?to|jump (?:over )?to|hop over to|navigate to|show me) " +
        @"(?:the )?(?<what>[\p{L}\p{N}][\p{L}\p{N} ._+-]{0,59})$", Loose);
    private const string SiteName = @"(?<site>[a-z0-9-]+(?:\.[a-z0-9-]+)*\.[a-z]{2,24})";
    private static readonly Regex LookAtSite = new(
        @"^(?:let's |let me |i want to |i'd like to )?(?:see|check(?: out)?|look at|have a look at|take a look at|show me|read|visit|browse)" +
        @"(?: what(?:'s| is) (?:going on|happening|new|up))?(?: at| on| over at)? " + SiteName + "$", Loose);
    private static readonly Regex SeveralSites = new(
        @"^(?:(?:can|could|would|will) you )?(?:please )?(?:open|go to|visit|show me|pull up|åpne|gå til|vis meg)" +
        @"(?: (?:up )?(?:(?:\p{L}+|\d+) )?(?:new )?(?:tabs|faner) (?:with|for|med))? " +
        @"(?<sites>[a-z0-9.-]+\.[a-z]{2,24}(?:(?:,? (?:and|og|and also|as well as) |, ?)[a-z0-9.-]+\.[a-z]{2,24})+)" +
        @"(?: (?:in|i) (?:separate|new|different|their own|egne|nye|hver sin) (?:browser )?(?:tabs|faner|fane))?$", Loose);
    private const string CalendarNoun = @"(?:calendar|schedule|agenda|meetings|appointments|plans|day|kalender(?:en)?|møter|avtaler|planer)";
    private static readonly Regex CalendarQuestion = new(
        @"^(?:(?:can|could) you )?(?:show me |tell me |check )?(?:what(?:'s| is| do i have| have i got| does)|what i have|do i have (?:any(?:thing)? )?|are there (?:any )?|hva (?:har jeg|står)|har jeg (?:noen? )?)" +
        @"(?: (?:planned|scheduled|going on|coming up))?(?: (?:on|in|for|i|på))? ?(?:my |the |min |mine )?" + CalendarNoun +
        @"(?: (?:look like|looks like|planned|scheduled))?(?: (?:on|for|i|til))? ?(?<date>today|tomorrow|i dag|i morgen)?$", Loose);
    private static readonly Regex DayQuestion = new(
        @"^(?:what do i have|what have i got|what am i doing|what's planned|what is planned|do i have (?:anything|any plans)|hva har jeg|hva skal jeg|har jeg noe)" +
        @"(?: (?:planned|scheduled|going on|on|for|i|på))? (?<date>today|tomorrow|i dag|i morgen)$", Loose);

    // Turns the way people talk into the plain command it means: fillers, a reason before the command and
    // polite endings are dropped, and a few everyday phrasings become the verb Glide already knows.
    // Nothing is ever taken out of a message, a note or other dictated text.
    internal static string NaturalRequest(string text)
    {
        if (text.Length is > 0 and <= 600 && NoteRequest(text) is { } note) return note;
        if (Regex.IsMatch(text.Trim().TrimEnd('.', '!', '?'), @"^(?:(?:can|could) you )?(?:please )?(?:open|give me|i need) (?:something|somewhere|a place) to (?:write|type)(?: in| on)?$", Loose))
            return "open notepad";
        if (text.Length is 0 or > 600 || CarriesLiteralText.IsMatch(text) || BrowserShortcut(Normalize(text)) != null) return text;
        string request = text.Trim();
        for (int pass = 0; pass < 4; pass++)
        {
            string before = request;
            request = OpeningFiller.Replace(request, "");
            request = SpokenRequest(WithoutLeadIn(request));
            if (ClosingFiller.Match(request) is { Success: true, Index: > 0 } closing) request = request[..closing.Index];
            if (request == before) break;
        }
        string phrase = request.TrimEnd('.', '!', '?', ' ');
        // "Ask Claude who wrote Hamlet" is the question itself.
        if (AskAssistant.Match(phrase) is { Success: true } asked) return asked.Groups["question"].Value + "?";
        if (SeveralApps.Match(phrase) is { Success: true } severalApps)
        {
            var named = AppSeparator.Split(severalApps.Groups["apps"].Value)
                .Select(app => Regex.Replace(app.Trim(), @"^(?:the|my|also|a|an) ", "", Loose).Trim()).Where(app => app.Length > 0).ToArray();
            if (named.Length is >= 2 and <= 6 && !named.Any(app => NotAnApp.IsMatch(app) || app.Split(' ').Length > 3))
                return string.Join(", then ", named.Select(app => "open " + app));
        }
        if (CalendarQuestion.Match(phrase) is { Success: true } calendar) return CheckCalendar(calendar.Groups["date"].Value);
        if (DayQuestion.Match(phrase) is { Success: true } day) return CheckCalendar(day.Groups["date"].Value);
        if (Regex.IsMatch(phrase, @"^(?:show me|open|find|see|vis meg|åpne) (?:my|mine) (?:files|filer)$", Loose)) return "open File Explorer";
        if (Regex.IsMatch(phrase, @"^(?:i (?:want|would like|wanna) to )?(?:listen to|play|hear|put on) (?:some |a little )?music$", Loose)) return "open music player";
        // A tab is selected, which Glide can verify. Any other named control is pressed.
        if (Regex.Match(phrase, @"^(?:click|press|tap|hit|select|choose)(?: on)? (?:the )?(?<tab>[\p{L}\p{N}][\p{L}\p{N} ]{0,40}) tab$", Loose) is { Success: true } tab)
            return "go to the " + tab.Groups["tab"].Value + " tab";
        // "Find my calendar" asks for the view, while "find the tab with Inbox" names a tab.
        if (Regex.Match(phrase, @"^(?:find|locate|finn) (?:my |the )?(?<view>calendar|inbox|mail|e-?mail|schedule|agenda)$", Loose) is { Success: true } view)
            return "open my " + view.Groups["view"].Value;
        if (LookAtSite.Match(phrase) is { Success: true } look) return "go to " + look.Groups["site"].Value;
        if (SeveralSites.Match(phrase) is { Success: true } several)
        {
            // Each site opens in its own tab of the default browser.
            var sites = Regex.Matches(several.Groups["sites"].Value, SiteName, Loose).Select(site => site.Groups["site"].Value).Distinct().ToArray();
            if (sites.Length is >= 2 and <= 6) return string.Join(", then ", sites.Select(site => "open " + site));
        }
        request = OpenUp.Replace(request, found => found.Groups["lead"].Value + "open ");
        request = OpenThe.Replace(request, found => found.Groups["lead"].Value + " ");
        if (Reach.Match(request.TrimEnd('.', '!', '?', ' ')) is { Success: true } reach && BrowserShortcut(Normalize(request)) == null)
        {
            string what = reach.Groups["what"].Value;
            bool site = Regex.IsMatch(what, "^" + SiteName + "$", Loose);
            // "Show me my calendar" already belongs to mail and calendar, and "show me the Save button" to pointing.
            bool keep = Regex.IsMatch(request, @"\bshow me\b", Loose) && !site;
            if (!keep) request = (site ? "go to " : "open ") + what;
        }
        return request;

        static string CheckCalendar(string date) => date.ToLowerInvariant() switch
        {
            "" => "check my calendar",
            "tomorrow" or "i morgen" => "check my calendar for tomorrow",
            _ => "check my calendar for today"
        };
    }

    private static readonly Regex AskAssistant = new(
        @"^(?:ask|spør) (?:claude|chat ?gpt|gpt|codex|gemini|the ai|the assistant|ai)(?: to tell me| to explain| about| om)?,? (?<question>.{4,})$", Loose);
    private static readonly Regex SeveralApps = new(
        @"^(?:(?:can|could|would|will) you |kan du )?(?:please )?(?:open|start|launch|run|åpne|start)(?: up)? " +
        @"(?<apps>[\p{L}][\p{L}\p{N} ]*(?:(?:, ?(?:and |og )?| and also | and | og | as well as )[\p{L}][\p{L}\p{N} ]*)+?)(?: for me| please| takk)*$", Loose);
    private static readonly Regex AppSeparator = new(@", ?(?:and |og )?| and also | and | og | as well as ", Loose);
    // The second half of "open Outlook and check my calendar" is another command, not an app.
    private static readonly Regex NotAnApp = new(
        @"^(?:check|go|show|find|search|click|press|switch|open|start|launch|then|zoom|scroll|wait|describe|read|point|close|calculate|" +
        @"new|next|previous|look|navigate|play|list|tell|ask|make|create|add|sjekk|gå|vis|finn|søk|klikk|trykk|bytt|åpne|les|lukk|regn|lag|ny|neste|forrige)\b|\b(?:tab|tabs|page|fane|faner|siden)$", Loose);

    private static readonly Regex ListNote = new(
        @"^(?:(?:open|åpne) (?:notepad|notisblokk) (?:and|og) )?(?:write|make|create|start|lag|skriv)(?: me)? (?:a |an |en |ei |et )?(?:new |ny )?" +
        @"(?<kind>shopping list|grocery list|to-?do list|packing list|list|handleliste|huskeliste|pakkeliste|liste)(?: in notepad| i notisblokk)?(?: ?[:,]| with| of| for| med)+ (?<text>.+)$", Loose);
    private static readonly Regex AddToList = new(
        @"^(?:add|put|legg til|sett) (?<text>.+?) (?:to|on|in|på|i|til) (?:a|the|my|en|ei|min|mi) (?:new )?(?<kind>shopping list|grocery list|to-?do list|packing list|handleliste|huskeliste|pakkeliste)(?: in notepad| i notisblokk)?$", Loose);
    private static readonly Regex PlainNote = new(
        @"^(?:(?:(?:open|åpne) (?:notepad|notisblokk) (?:and|og) )?(?:write|take|make|add|create|skriv|ta|lag)(?: down)? (?:a |an |en |et )?(?:quick |new |short |kort )?(?:note|notat)(?: in notepad| i notisblokk)?" +
        @"(?: that says| saying| that| om at)?|note to self|jot (?:this |that )?down|make a note of|notat til meg selv) ?[:,]? (?<text>.+)$", Loose);

    // "Make a shopping list with milk, eggs and bread", "take a note, call the dentist": one line in Notepad.
    internal static string? NoteRequest(string text)
    {
        string spoken = StripCourtesy(OpeningFiller.Replace(text.Trim(), "")).Trim().TrimEnd('.', '!', ' ');
        string? kind = null, words = null;
        if (ListNote.Match(spoken) is { Success: true } list) (kind, words) = (list.Groups["kind"].Value, list.Groups["text"].Value);
        else if (AddToList.Match(spoken) is { Success: true } added) (kind, words) = (added.Groups["kind"].Value, added.Groups["text"].Value);
        else if (PlainNote.Match(spoken) is { Success: true } plain) words = plain.Groups["text"].Value;
        if (words == null) return null;
        words = Regex.Replace(words, "[\"“”«»‘’]", "").Trim();
        // "Write a note to Kari" or "in Teams" is a message for someone, not a note.
        if (words.Length < 2 || Regex.IsMatch(words, @"^(?:to|til|for|in|i|on|på) \p{L}+$", Loose)) return null;
        string line = kind == null ? char.ToUpperInvariant(words[0]) + words[1..] :char.ToUpperInvariant(kind[0]) + kind[1..].ToLowerInvariant() + ": " + words;
        return line.Length <= 400 ? "write in notepad “" + line + "”" : null;
    }

    private static readonly Regex ThinkingAloud = new(
        @"^(?:(?:h+m+|um+|uh+|er+m?|ah+|oh|eh+|øh+|well|so|okay|ok|alright|right|let me think|let's see|let me see|i'm thinking|" +
        @"thanks|thank you|that's all|that is all|that's it|takk|det var alt|hold on|hang on|one moment|one sec(?:ond)?|just a (?:moment|sec|second)|give me a (?:moment|sec|second)|where was i|what was it|" +
        @"la meg tenke|la meg se|vent litt|et øyeblikk|skal vi se)[,. ]*)+$", Loose);

    // "Hmm, let me think" is said to oneself during active listening. It is neither a command nor a question.
    internal static bool IsThinkingAloud(string text) => text.Length <= 80 && ThinkingAloud.IsMatch(text.Trim().TrimEnd('.', '!', '?', '…'));

    private static readonly Regex EndsMidSentence = new(
        @"(?:^|\s)(?:to|for|and|the|a|an|my|with|open|go to|search for|look up|switch to|navigate to|take me to|og|til|åpne|gå til|søk etter|bytt til|" +
        @"then|of|from|by|times|plus|minus|divided by|multiplied by|ganger|pluss|delt på|calculate|what is|how much is|hva er|regn ut|" +
        @"write|type|skriv|a note|take a note|note to self|et notat|list with|liste med)$", Loose);

    // A sentence that stops on a word which needs another one after it. The speaker paused mid-sentence.
    internal static bool IsUnfinished(string text)
    {
        string spoken = text.Trim().TrimEnd('.', '!', '?', ',', '…', ' ');
        return spoken.Length is > 0 and <= 80 && EndsMidSentence.IsMatch(spoken) && BrowserShortcut(Normalize(spoken)) == null;
    }

    private const string WindowWord = @"(?: app| application| window| program|-?appen|-?vinduet|-?programmet)?";
    private static readonly Regex BringForward = new(
        @"^(?:bring|take|put|get|move|pull|set) (?:the |my )?(?<name>[\p{L}\p{N}][\p{L}\p{N} ._+-]{0,59}?)" + WindowWord +
        @" (?:(?:in|into|in to|to|back in|back into|back to) (?:focus|(?:the )?front|(?:the )?foreground)|forward|up front|back up|" +
        @"in front(?: of me)?|on (?:the |my )?screen)$|" +
        @"^(?:bring up|bring forward|bring back) (?:the |my )?(?<name>[\p{L}\p{N}][\p{L}\p{N} ._+-]{0,59}?)" + WindowWord + "$|" +
        @"^(?:ta|hent|få|sett) (?<name>[\p{L}\p{N}][\p{L}\p{N} ._+-]{0,59}?)" + WindowWord + @" (?:frem|fram|i fokus|i forgrunnen)$|" +
        @"^(?:ta|hent) (?:frem|fram) (?<name>[\p{L}\p{N}][\p{L}\p{N} ._+-]{0,59}?)" + WindowWord + "$",
        RegexOptions.CultureInvariant);
    private static readonly Regex FocusOn = new(
        @"^(?:focus(?: on)?|activate|go back to|switch back to|get back to|return to|take me back to|back to|fokuser(?: på)?|sett fokus på|aktiver|gå tilbake til|tilbake til) (?:the |my )?(?<name>[\p{L}\p{N}][\p{L}\p{N} ._+-]{0,59}?)" + WindowWord + "$",
        RegexOptions.CultureInvariant);

    // "Bring Outlook into focus" always names a window. "Focus the search field" names a control in the current
    // window, so a plain "focus X" is a window request only when the caller knows X as an app.
    internal static (string Name, bool NamesWindow)? FocusTarget(string text)
    {
        string phrase = StripCourtesy(ShortcutGreeting.Replace(Normalize(text), ""));
        if (BringForward.Match(phrase) is { Success: true } bring) return (bring.Groups["name"].Value, true);
        if (FocusOn.Match(phrase) is { Success: true } focus)
            return (focus.Groups["name"].Value, Regex.IsMatch(phrase, @"(?:app|application|window|program|appen|vinduet|programmet)$|^(?:\S+ )*?(?:back to|return to|tilbake til) "));
        return null;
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

    private static readonly Regex Minimize = new(
        @"^(?:minimi[sz]e|minimer) (?:the |my )?(?<name>[\p{L}\p{N}][\p{L}\p{N} ._+-]{0,59}?)" + WindowWord + "$",
        RegexOptions.CultureInvariant);

    // The app to minimize, or an empty name for the window in front: "minimize this", "minimize the window".
    internal static string? MinimizeRequest(string text)
    {
        if (Minimize.Match(StripCourtesy(Normalize(text))) is not { Success: true } match) return null;
        string name = match.Groups["name"].Value;
        return name is "it" or "this" or "that" or "window" or "current" or "active" or "den" or "det" or "dette" or "denne" or
            "vinduet" ? "" : name;
    }

    private static readonly Regex CancelPhrase = new(
        @"^(?:(?:um+|uh+|oh|no|wait|okay|ok|actually|nei|vent)[, ]+)*(?:cancel|stop|never ?mind|forget it|forget that|avbryt|stopp|glem det)(?: that| it| this| det)?$");

    internal static bool CancelsWork(string text) => CancelPhrase.IsMatch(StripCourtesy(Normalize(text)));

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
        if (phrase.Length == 0 || CancelPhrase.IsMatch(phrase))
            return new(Route.Cancel, "");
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
        if (handleApp != null && (!sensitive || mailbox) && !NamesControl(text) && await handleApp(request, token))
            return new(Route.Handled, "");
        token.ThrowIfCancellationRequested();
        if (sensitive && !NamesControl(text)) return new(Route.Hold, "No action taken. Nothing was shared.");
        string normalized = Normalize(request);
        if (normalized.StartsWith("open ", StringComparison.Ordinal) && Applications.Contains(normalized[5..]))
            return new(Route.Open, normalized[5..]);

        Match target = Target.Match(phrase);
        if (target.Success)
        {
            string label = target.Groups[2].Value.Trim();
            bool click = Regex.IsMatch(target.Groups[1].Value, "^(?:click|press|tap|hit|push|klikk|trykk)");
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
