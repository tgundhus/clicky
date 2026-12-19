using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Clicky;

// Determines what a submitted question needs. No desktop reads, saved vocabulary or provider calls.
internal static class QuestionScope
{
    private static readonly Regex Version = new(
        @"\b(?:versions?|edition|build|patch|expansion|release|variant|versjon(?:en)?|utgave(?:n)?|oppdatering|utvidelse)\b");
    private static readonly Regex Playing = new(
        @"\b(?:playing|i play|am i running|am i using|is running|current game|this game|this app|this program|i'm running|i'm using|" +
        @"spiller|spelar|bruker jeg|jeg bruker|kjører jeg|jeg kjører|dette spillet|denne appen|dette programmet)\b");
    // A bare version question can refer to the foreground game. “What version of Python …” cannot.
    private static readonly Regex GameVersion = new(
        @"\b(?:game|wow|warcraft|spill(?:et)?)\b|^(?:what|which) (?:version|patch|build|edition|expansion)(?: is this| am i on)?$|" +
        @"^(?:hvilken|hva slags) (?:versjon|utgave|oppdatering)(?: er dette| er jeg på)?$");
    private static readonly Regex Quest = new(
        @"\b(?:quests?|quest(?:en|et|ene|logg(?:en)?|s?guide)|oppdrag(?:et|ene)?|quest[- ]?tracker|mission|objectives?|walkthrough)\b");
    private static readonly Regex Current = new(
        @"\b(?:my|this|current|active|highlighted|selected|visible|tracked|nåværende|dette|denne|valgte|aktivt?|mitt|min|på skjermen)\b");
    private static readonly Regex Visible = new(
        @"\b(?:on (?:my |the |this )?screen|on-screen|(?:this|the|my) screenshot|what (?:can |do )you see|what am i looking at|in (?:this|the current) (?:window|game|app|image|picture)|" +
        @"(?:this|the current|the highlighted|the selected) (?:error|dialog|chart|graph|image|picture|page|warning|screenshot|puzzle|level|menu|map|item|boss|article|story|headline|text|post|video)|" +
        @"på (?:denne )?skjermen|skjermbildet|hva ser du|hva ser jeg på|i dette (?:vinduet|spillet|bildet)|" +
        @"(?:denne|dette) (?:feilen|meldingen|bildet|kartet|vinduet|siden|nivået|gåten|grafen|saken|artikkelen|overskriften|teksten|nyheten|videoen))\b");
    private static readonly Regex Contextual = new(
        @"^(?:explain this|explain what i see|summari[sz]e this|what(?: is|'s) (?:this|that|it) about|oppsummer (?:dette|denne)|hva handler (?:dette|denne|det|den) om|hva er det for noe|describe (?:this|the screen)|what(?: is|'s) this|what does this mean|what should i (?:do|click) (?:here|next)|" +
        @"how (?:do|can|should) i (?:fix|solve|use|complete|beat) this|help me with this|forklar dette|beskriv (?:dette|skjermen)|hva er dette|hva betyr dette|" +
        @"hva (?:skal|bør) jeg (?:gjøre|trykke på) (?:her|nå|videre)|hvordan (?:fikser|løser|bruker|klarer) jeg dette|hjelp meg med dette)\b");
    private static readonly Regex Action = new(
        @"^(?:open|switch|launch|go to|scroll|point|highlight|locate|select|focus|move|press|click|type|copy|paste|compose|draft|message|tell (?!me\b)|" +
        @"reply|dm|dial|call|share|log in|sign in|make a payment|åpne|bytt|start|gå til|rull|pek|marker|velg|flytt|trykk|klikk|kopier|svar til|si til|ring|del|logg inn)\b");
    private static readonly Regex Private = new(
        @"\b(?:dm|(?<!error )(?<!warning )messages?|chat|melding(?:en|er|ene)?|beskjed|e-?post|e-?mail|sms|otp|pin(?:kode)?|credentials?|bankid|login code|verification code|" +
        @"engangskode|sikkerhetskode|passphrase|recovery (?:phrase|code)|seed phrase|authorization|access key|personnummer|fødselsnummer|" +
        @"my (?:account|address|inbox|contacts)|kontoen min|teams|mattermost|slack|gmail|outlook)\b|[a-z]:\\|https?://|www\.|\d(?:[ -]?\d){5,}|\S{48,}|(?:^| )\S+=\S+");
    private static readonly Regex ReviewWindow = new(
        @"^(?:ms-teams|msteams|teams|microsoft teams|mattermost|slack|discord|battle\.net|whatsapp|telegram|signal|outlook|olk|thunderbird|winword|excel|onenote|msrdc|mstsc|anydesk|teamviewer)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string Phrase(string text) => Commands.StripCourtesy(Commands.Normalize(text)).TrimEnd('?');

    internal static bool SafeQuestion(string text) =>
        text.Length is > 0 and <= 600 && !text.Any(char.IsControl) && !Commands.IsSensitiveRequest(text) &&
        !Private.IsMatch(Phrase(text)) && !ChatIntent.IsPrivateRequest(text) && MailPlan.Parse(text) == null &&
        MailRecognition.Parse(text) == null;

    private static readonly Regex MailWord = new(@"\b(?:e-?mails?|e-?post(?:en)?|gmail|outlook|inbox)\b");

    // A mail or calendar request the user chose to send for a plan may name mail itself. Addresses, named inboxes,
    // messages to people and every other private detail still stay local.
    internal static bool SafeMailPlanRequest(string text) =>
        text.Length is > 0 and <= 600 && !text.Any(char.IsControl) && !Commands.IsSensitiveRequest(text) &&
        !Private.IsMatch(MailWord.Replace(Phrase(text), "")) && !ChatIntent.IsPrivateRequest(text) &&
        MailPlan.Parse(text) is { Views.Length: 0 } && MailRecognition.Parse(text) == null;

    // A request for advice about the current game is a question even if it begins with “find” or “show”.
    internal static bool Visual(string text, Destination target)
    {
        if (text.Length is 0 or > 600 || Commands.IsSensitiveRequest(text)) return false;
        string phrase = Phrase(text);
        if (Action.IsMatch(phrase)) return false;
        bool game = AppEvidence.GameName(target.Name) != null;
        if (Version.IsMatch(phrase) && (Playing.IsMatch(phrase) || game && GameVersion.IsMatch(phrase))) return true;
        if (Regex.IsMatch(phrase, @"\b(?:(?:which|what) game (?:do you think )?(?:am i|i'm|i am) playing|hvilket spill (?:tror du )?(?:jeg spiller|spiller jeg))\b")) return true;
        bool quest = Quest.IsMatch(phrase);
        if (quest && (Current.IsMatch(phrase) || game ||
            Regex.IsMatch(phrase, @"\b(?:questen|questet|oppdraget)\b"))) return true;
        if (game && Regex.IsMatch(phrase,
            @"\b(?:guide|walkthrough|boss|dungeon|current objective|next objective|what (?:do|should) i do|hva (?:skal|gjør) jeg|hjelp meg (?:her|videre))\b")) return true;
        // Keep commands like “find the Downloads button on screen” on the local OCR/navigation path.
        if (Regex.IsMatch(phrase, @"^(?:find|show me|where is|where's|finn|vis meg|hvor er)\b") &&
            !Regex.IsMatch(phrase, @"\b(?:how|why|guide|hvordan|hvorfor)\b")) return false;
        return Visible.IsMatch(phrase) || Contextual.IsMatch(phrase) ||
            phrase is "what can i see here" or "what do i do here" or "hva gjør jeg her";
    }

    internal static bool MayAskAutomatically(string text, Destination target, bool visual) =>
        SafeQuestion(text) && !Action.IsMatch(Phrase(text)) &&
        (!visual || (ScreenPlanRunner.EligibleWindow(target) && !ReviewWindow.IsMatch(target.Name)));

    internal static string App(Destination target)
    {
        string name = target.Name ?? "";
        if (AppEvidence.GameName(name) is { } game) return game;
        return Regex.IsMatch(name, @"\A[\p{L}\p{Nd}][\p{L}\p{Nd} ._-]{0,47}\z") ? name : "Windows app";
    }

    // Which other kinds of apps have a window on screen, by process name only: never titles, documents or accounts.
    // With the whole monitor shared, every running app that has a window is named, not only the ones with a known kind.
    internal static string OtherApps(Destination target, IEnumerable<string> processes, bool all = false)
    {
        var others = processes.Where(name => name.Length > 0 && !name.Equals(target.Name, StringComparison.OrdinalIgnoreCase))
            .Select(name => (Name: name, Kind: AppKinds.Of(name))).Where(app => all || app.Kind is not ("" or "app"))
            .Where(app => Regex.IsMatch(app.Name, @"\A[\p{L}\p{Nd}][\p{L}\p{Nd} ._-]{0,31}\z"))
            .DistinctBy(app => app.Name, StringComparer.OrdinalIgnoreCase).Take(all ? 14 : 8)
            .Select(app => app.Kind is "" or "app" ? app.Name : $"{app.Name} ({app.Kind})").ToArray();
        return others.Length == 0 ? "" : "Also open: " + string.Join(", ", others) + ".";
    }

    internal static string Metadata(Destination target, string language, string evidence = "", bool monitor = false)
    {
        string locale = language switch { "no" => "Norwegian", "en" => "English", _ => "infer from the question" };
        string kind = AppKinds.Of(target.Name);
        return $"Windows foreground app: {App(target)}{(kind is "" or "app" ? "" : $" ({kind} app)")}. " + (evidence.Length == 0 ? "" : evidence + " ") +
            $"Question language: {locale}. {(monitor ? "The image shows the whole monitor that app is on" : "Current window only")}. Local command matching found no answer.";
    }
}
