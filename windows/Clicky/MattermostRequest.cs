using System;
using System.Text.RegularExpressions;

namespace Clicky;

internal sealed record MattermostRequest(string Recipient, string Body, bool Send = false)
{
    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string App = @"matter\s*most";
    private const string Message = @"(?:(?:a|the|en|ei)\s+)?(?:direct |direkte |privat )?(?:message|dm|melding|direktemelding|beskjed)";
    private const string Verb = @"(?:write|(?<send>sende?)|draft|compose|skrive?|lage?)";
    private const string Compose = Verb + @"\s+" + Message;
    private const string ComposeFor = Verb + @"\s+(?:(?:him|her|them|ham|han|henne|dem)\s+)?" + Message;
    private const string Join = @"(?:(?:and then|and|then|og så|og deretter|og|deretter|så)\s+)?";
    private const string Location = @"(?:(?:one of the (?:people|users|contacts)|en av (?:personene|brukerne|kontaktene)|who is|who['’]s|som er) )?" +
        @"(?:in|on|via|using|i|på)\s+" + App;
    private static readonly Regex AppMention = new(@"\b" + App + @"\b", IgnoreCase);
    private static readonly Regex Preamble = new(
        @"^(?:(?:hey|hei) glide,?\s+)?(?:(?:(?:can|could|would) you|(?:kan|kunne|vil) du)\s+)?" +
        @"(?:(?:please|vær så snill(?: å)?),?\s+)?", IgnoreCase);
    private static readonly Regex AppPrefix = new(
        @"^(?:(?:open|launch|start|switch to|go to|in|on|using|åpne|gå til|bytt til|i|på)\s+)?" + App +
        @"\b[ ,.:]*" + Join, IgnoreCase);
    private static readonly Regex Intent = new(
        @"^(?:(?<find>find|search for|look up|open (?:my |the )?chat with|finne?|søke? (?:opp|etter)|åpne (?:chatten|samtalen) med)|" +
        Compose + @"|(?:direct )?message|dm|write to|skrive? til|(?<send>sende?)\s+(?:to|til)|(?<tell>tell)(?!\s+(?:me|duet|dots|grok ?bot)\b)|(?<personFirst>" + Verb + @"))\b" +
        // A connector must be a separate word. Never consume the start of Tom, Ford or Tilly.
        @"(?<location>\s+" + Location + @"\b)?(?:\s+(?:to|for|til)(?=\s|@))?\s*", IgnoreCase);
    private static readonly Regex Messaging = new(
        @"\b(?:message|dm|chat with|direktemelding|melding|beskjed|(?:write|skrive?) (?:(?:not|never|ikke|aldri) )?(?:to|til))\b",
        IgnoreCase);
    private static readonly Regex BodyStart = new(
        @"[ ,]+" + Join + @"(?:say(?:ing)?|(?<ask>ask(?:ing)?|spør(?:re)?)|that(?: (?:says|reads))?|with the text|si(?: at)?|" +
        @"(?:om )?at|som (?:sier|lyder)|med teksten|(?:der|hvor) det står)\b[ ,:]*" +
        @"|:\s*| +- +|[–—]|[ ,]+(?=[""'“‘«])|(?<comma>,\s*)" +
        @"| +(?=(?:hi|hello|hey|what are|how are|can you|hei|hallo|hva gjør|hva skjer|hva driver|hvordan går|kan du)\b)", IgnoreCase);
    private static readonly Regex ContinuesTarget = new(@"^(?:" + Location + "|" + Join + ComposeFor + @")\b", IgnoreCase);
    private static readonly Regex FindThenCompose = new(@"[ ,]+" + Join + ComposeFor + "$", IgnoreCase);
    private static readonly Regex MessageSuffix = new(@"\s+" + Message + @"$", IgnoreCase);
    private static readonly Regex AppSuffix = new(@"[ ,]+" + Location + "$", IgnoreCase);
    private static readonly Regex Person = new(
        @"\A(?:@[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}|[\p{L}\p{N}][\p{L}\p{M}\p{N}.'’_-]*(?: [\p{L}\p{N}][\p{L}\p{M}\p{N}.'’_-]*){0,4})\z");
    private static readonly Regex Ambiguous = new(
        @"\b(?:and|or|both|all|everyone|channel|here|me|him|her|them|no|not|never|don['’]?t|stop|cancel|" +
        @"except|unless|instead|avoid|without|then|also|to|for|in|on|send|write|message|say|delete|open|click|" +
        @"og|eller|både|alle|meg|ham|han|henne|dem|ikke|aldri|stopp|avbryt|uten|så|deretter|også|til|på|i|via|using|" +
        @"skriv|melding|si|slett|åpne|klikk)\b", IgnoreCase);
    private static readonly Regex GreetingOrQuestion = new(
        @"^(?:hi|hey|hello|thanks|what|when|who|where|why|how|can|could|ok|yes|hei|hallo|takk|hva|når|hvem|hvor|hvordan|kan|ja)\b", IgnoreCase);
    private static readonly Regex SecondRecipient = new(
        @"^(?i:and|or|not|og|eller|ikke)\b|^@|^\p{Lu}[\p{L}.'’_-]*(?: \p{Lu}[\p{L}.'’_-]*){0,4}(?:$| (?i:and|or|og|eller) )");
    private static readonly Regex Correction = new(
        @"^(?:(?:wait|stop|cancel|never mind|don['’]?t|do not|vent|stopp|avbryt|glem det)(?: that| it)?[.!?]*$|" +
        @"(?:send|forward|write|skriv|videresend) (?:(?:it|this|den|dette) )?(?:to|til) |(?:click|press|klikk|trykk) (?:på )?send\b)", IgnoreCase);
    private static readonly Regex ExtraStep = new(
        @"\b(?:and then|and|then|og|så|deretter),?\s+(?:send|message|dm|open|click|delete|press|forward|share|write|tell|" +
        @"skriv|åpne|klikk|slett|trykk|videresend|del)\b", IgnoreCase);
    private static readonly Regex UnsafeCharacters = new(@"[\p{Cc}\u200b\u200e\u200f\u2028-\u202E\u2066-\u2069\ufeff]");

    internal static bool ValidRecipient(string text) =>
        text.Length <= 80 && Person.IsMatch(text) &&
        // A dotted or dashed handle is a single identifier, even if a segment looks like a word.
        (text.StartsWith('@') && text.AsSpan().TrimEnd(".-").IndexOfAny('.', '-') >= 0 || !Ambiguous.IsMatch(text));

    internal static bool IsPlainBody(string text) => text.Length <= 500 && !string.IsNullOrWhiteSpace(text) &&
        !text.TrimStart().StartsWith('/') && !UnsafeCharacters.IsMatch(text);

    // Null lets the normal router continue. Missing fields require local clarification.
    // An app mention inside the dictated body alone must never select a destination.
    internal static MattermostRequest? Parse(string text, bool mattermostActive)
    {
        if (!mattermostActive && !text.Contains("matter", StringComparison.OrdinalIgnoreCase)) return null;
        string phrase = Preamble.Replace(text.Trim(), "");
        bool mentioned = AppMention.IsMatch(phrase);
        if (!mattermostActive && !mentioned) return null;

        Match app = AppPrefix.Match(phrase);
        string request = app.Success ? Preamble.Replace(phrase[app.Length..], "") : phrase;
        Match intent = Intent.Match(request);
        if (!intent.Success) return Messaging.IsMatch(request) ? new("", "") : null;
        if (intent.Groups["tell"].Success && !mentioned) return null;
        if (intent.Groups["find"].Success && !mentioned && !Messaging.IsMatch(request)) return null;
        if (intent.Groups["personFirst"].Success && !Messaging.IsMatch(request)) return null;
        if (text.Length > 600 || UnsafeCharacters.IsMatch(text)) return new("", "");

        string content = request[intent.Length..];
        Match separator = BodyStart.Match(content);
        // Speech recognition inserts commas before app names and subsequent commands.
        while (separator.Groups["comma"].Success && ContinuesTarget.IsMatch(content[(separator.Index + separator.Length)..]))
            separator = separator.NextMatch();
        string target = (separator.Success ? content[..separator.Index] : content).TrimEnd(' ', ',', '!', '?');
        bool send = intent.Groups["send"].Success;
        if (intent.Groups["find"].Success)
        {
            // A search alone does not authorize a draft or start a message continuation.
            var compose = FindThenCompose.Match(target.TrimEnd('.'));
            if (!compose.Success) return new("", "");
            send = compose.Groups["send"].Success;
            target = target[..compose.Index].TrimEnd('.');
        }
        else if (!separator.Success && !target.StartsWith('@')) target = target.TrimEnd('.');
        Match location = AppSuffix.Match(target);
        if ((!mattermostActive || intent.Groups["tell"].Success) && !app.Success && !intent.Groups["location"].Success && !location.Success)
            return new("", "");
        if (location.Success) target = target[..location.Index];
        if (intent.Groups["personFirst"].Success)
        {
            Match suffix = MessageSuffix.Match(target);
            if (!suffix.Success) return new("", "");
            target = target[..suffix.Index];
        }
        string recipient = string.Join(' ', target.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (!ValidRecipient(recipient) || send && !recipient.StartsWith('@') &&
            (MessagePolicy.Channel(recipient) != null || Regex.IsMatch(recipient,
                @"\b(?:if|later|when|tomorrow|unless|instead|wait|but|hvis|senere|når|vent|men)\b", IgnoreCase)))
            return new("", "");

        string body = separator.Success ? content[(separator.Index + separator.Length)..].Trim() : "";
        // A bare “at” can be a delivery time, not the start of a Norwegian message.
        if (send && separator.Value.Trim().Equals("at", StringComparison.OrdinalIgnoreCase) &&
            Regex.IsMatch(body, @"^(?:\d|noon\b|midnight\b|lunch\b)", IgnoreCase)) return new("", "");
        if (separator.Groups["comma"].Success && !GreetingOrQuestion.IsMatch(body))
        {
            // A comma can also introduce a list of people. Ask for clarification in that case.
            Match next = BodyStart.Match(body);
            string possibleName = next.Success ? body[..next.Index] : body;
            // Norwegian "at" may simply be a preposition inside an English message.
            bool timePhrase = next.Value.Trim().Equals("at", StringComparison.OrdinalIgnoreCase) && possibleName.Contains(' ');
            if (send || Correction.IsMatch(body) || SecondRecipient.IsMatch(possibleName) || (next.Success && !timePhrase && Person.IsMatch(possibleName)))
                return new("", "");
        }
        if (body.Length != 0 && body[0] is '"' or '\'' or '“' or '‘' or '«')
        {
            char closing = body[0] switch { '“' => '”', '‘' => '’', '«' => '»', _ => body[0] };
            int end = body.LastIndexOf(closing);
            if (end <= 0 || body[(end + 1)..] is not ("" or "." or "!" or "?")) return new("", "");
            if (send && closing is ('"' or '»' or '”') && body.IndexOf(closing, 1) != end) return new("", "");
            body = body[1..end].Trim();
        }
        // An unquoted question about a third party needs wording from the user.
        // The shared chat parser can separately propose a paraphrase for review.
        else if (send && (separator.Groups["ask"].Success || ChatIntent.SendGuard(body) ||
            body.IndexOfAny(['«', '»', '“', '”', '"']) >= 0)) return new("", "");
        if (body.Length > 0 && (!IsPlainBody(body) || ExtraStep.IsMatch(body)))
            return new("", "");
        return new(recipient, body, send);
    }
}
