using System;
using System.Text.RegularExpressions;

namespace Clicky;

// Parse a single direct message locally. Delivery still needs a verified recipient,
// destination and original literal text. Indirect questions require review.
internal sealed record ChatIntent(string Recipient, string Body, bool Send, bool Paraphrased, string? App)
{
    private const RegexOptions Ignore = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Channel = MessagePolicy.ChannelPattern;
    private const string Where = @"(?:via|in|on|using|i|på) +";
    private const string Message = @"(?:(?:en|ei|a|the) +)?(?:(?:direkte|privat|direct|private) +)?(?:melding|beskjed|direktemelding|message|dm)";
    private const string Ask = @"(?:ask(?:ing)?|spør(?:re)?|høre?(?= +om\b))";
    private static readonly Regex Unsafe = new(@"[\p{Cc}\p{Cf}\u2028\u2029]");
    private static readonly Regex Courtesy = new(
        @"^(?:(?:hei|hey) +glide,? +)?(?:(?:please|vennligst),? +)?(?:(?:kan|kunne|vil) +du +|(?:could|can|would) +you +)?" +
        @"(?:(?:please|vennligst|vær så snill(?: å)?),? +)?", Ignore);
    private static readonly Regex AppPrefix = new(@"^(?:" + Where + @")?(" + Channel + @")\b[, :]+", Ignore);
    private static readonly Regex AppSuffix = new(@"[ ,]+" + Where + @"(" + Channel + @")$", Ignore);
    private static readonly Regex Intent = new(
        @"^(?:(?<verb>sende?|skrive?|write|draft|compose) +(?:" + Message + @" +)?(?:" + Where + @"(?<app>" + Channel +
        @") +)?(?:til|to)|(?:(?:direct +)?message|dm|text)(?: +to)?|(?<ask>" + Ask + @")|(?<first>sende?|skrive?|write)) +", Ignore);
    private static readonly Regex MessageSuffix = new(@" +" + Message + @"$", Ignore);
    private static readonly Regex BodyStart = new(
        @"[ ,]+(?:(?:og|and) +)?(?:(?<ask>" + Ask + @")(?: +(?:ham|han|henne|him|her|them))?|si(?: +at)?|som +sier|med +teksten|say(?:ing)?|that +says|with +the +text)\b[ ,:]*" +
        @"|[ ,]+(?=(?:om|if|whether)\b|[""«“‘']|(?:hei|hallo|kan du|er du|kommer du|hva|hvordan|hi|hey|hello|can you|are you|what|how)\b)" +
        @"|: *| +- +|[–—]", Ignore);
    private static readonly Regex BadName = new(
        @"\b(?:can|could|would|you|it|this|that|the|them|please|ask|draft|text|stop|wait|but|team|chat|group|if|when|later|hvis|når|senere|kanal|kunne|vil|du|den|denne|dette|ingen|noen|men|vent|pluss|spør(?:re)?|sende|skrive|med|om|fra|chatgpt|glide|claude|luna|" +
        Channel + @")\b", Ignore);
    private static readonly Regex Correction = new(
        @"^(?:wait|stop|cancel|don't|don’t|do not|not|instead|no|ikke|nei|aldri|stopp|vent|avbryt|eller|glem det)\b|" +
        @"\b(?:ikke|aldri|don['’]?t|do not|never) +(?:sende?|skriv|write|message|dm)\b|" +
        @"\b(?:og|så|deretter|and|then),? +(?:sende?|skriv|åpne|videresend|slett|klikk|write|open|delete|forward|click|message|dm|tell|ask|spør(?:re)?)\b", Ignore);
    private static readonly Regex DirectQuestion = new(
        @"^(?:hva|hvem|når|hvordan|hvor|hvorfor|hvilke[ntr]?|(?:er|har|kan|vil|kommer|blir|skal) du|" +
        @"how|what|why|when|where|who|which|(?:are|will|would|have|do|could|can) you)\b", Ignore);
    private static readonly Regex DeliveryChange = new(
        @"\b(?:cancel|never mind|hold on|wait|do not send|don['’]?t send|instead|unless|only if|if he|if she|if they|" +
        @"vent|avbryt|stopp|glem det|i stedet|isteden|bare hvis|ikke send|hvis han|hvis hun|hvis de)\b|" +
        @"^(?:if|whether|om|hvis|ask|tell|spør(?:re)?|si til)\b|[ ,]+" + Where + Channel + @"[.!?]*$", Ignore);

    // A correction after the body separator is not part of the message. All
    // local adapters apply this check to unquoted sends before any navigation.
    internal static bool SendGuard(string body) => Correction.IsMatch(body) || DeliveryChange.IsMatch(body);
    private static readonly Regex Indirect = new(
        @"^(?:(?:om +(?:han|hun|ho|hen|de|du) +(?<no>har|er|kan|vil|skal|blir|kommer|ønsker|trenger|får|rekker|må|hadde|kunne))|" +
        @"(?:(?:if|whether) +(?:he|she|they|you) +(?<en>has|have|is|are|can|will|would|should|could|does|do|plans?|wants?|needs?))) +(?<rest>.+)$", Ignore);
    private static readonly Regex Private = new(
        @"^(?:sende?|skrive?|write|compose|draft|text|message|dm|reply)\b.{0,120}\b(?:melding|beskjed|direktemelding|message|dm|til|to)\b" +
        @"|^(?:(?:ikke|aldri|do not|don['’]?t|never) +)?(?:sende?|message|dm|tell|text|reply|spør(?:re)?|ask)\s+(?!me\b|meg\b|glide\b|chatgpt\b|claude\b|luna\b)" +
        @"|\b(?:melding|beskjed|direktemelding|message|dm) +(?:til|to)\b", Ignore);

    internal static bool IsPrivateRequest(string text) =>
        Private.IsMatch(Courtesy.Replace(AppPrefix.Replace(Courtesy.Replace(text.Trim(), ""), ""), ""));

    internal static ChatIntent? Parse(string text)
    {
        if (text.Length is 0 or > 600 || Unsafe.IsMatch(text)) return null;
        string command = Courtesy.Replace(text.Trim(), "");
        var prefix = AppPrefix.Match(command);
        if (prefix.Success) command = Courtesy.Replace(command[prefix.Length..], "");
        var intent = Intent.Match(command);
        if (!intent.Success) return null;
        string rest = command[intent.Length..];
        var split = BodyStart.Match(rest);
        string target = (split.Success ? rest[..split.Index] : rest).TrimEnd(' ', '.', '?', '!');
        var suffix = AppSuffix.Match(target);
        if (suffix.Success) target = target[..suffix.Index];
        if (intent.Groups["first"].Success)
        {
            var message = MessageSuffix.Match(target);
            if (!message.Success) return null;
            target = target[..message.Index];
        }
        string? app = null;
        foreach (string location in new[] { prefix.Groups[1].Value, intent.Groups["app"].Value, suffix.Groups[1].Value })
        {
            if (location.Length == 0) continue;
            if (app != null) return null;
            app = MessagePolicy.Channel(location);
            if (app == null) return null;
        }
        string recipient = string.Join(' ', target.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (!MattermostRequest.ValidRecipient(recipient) || BadName.IsMatch(recipient) ||
            !Regex.IsMatch(recipient, @"\A\p{L}[\p{L}\p{M}]*(?:[- '’]\p{L}[\p{L}\p{M}]*)*\z")) return null;
        if (!split.Success) return new(recipient, "", false, false, app);

        string body = rest[(split.Index + split.Length)..].Trim();
        bool send = (intent.Groups["verb"].Value + intent.Groups["first"].Value).StartsWith("send", StringComparison.OrdinalIgnoreCase);
        bool paraphrased = false;
        if (body.Length > 0 && body[0] is '"' or '“' or '«' or '‘' or '\'')
        {
            char end = body[0] switch { '“' => '”', '«' => '»', '‘' => '’', _ => body[0] };
            int last = end is '\'' or '’' ? body.LastIndexOf(end) : body.IndexOf(end, 1);
            if (last <= 0 || body[(last + 1)..] is not ("" or "?" or "." or "!")) return null;
            body = body[1..last].Trim();
        }
        else
        {
            if (Correction.IsMatch(body) || body.IndexOfAny(['«', '»', '“', '”', '"']) >= 0) return null;
            bool asking = intent.Groups["ask"].Success || split.Groups["ask"].Success;
            if (Regex.IsMatch(body, @"^(?:om|if|whether)\b", Ignore))
            {
                if (!asking) return null;
                var indirect = Indirect.Match(body.TrimEnd('?', '.', '!'));
                if (!indirect.Success) return null;
                string ending = indirect.Groups["rest"].Value;
                string verb = indirect.Groups["no"].Value;
                if (Regex.IsMatch(ending, verb.Length > 0 ? @"\b(?:han|hun|de|jeg|meg|ikke|aldri)\b" :
                    @"\b(?:he|she|they|me|i|not|never)\b", Ignore)) return null;
                string start = verb.Length > 0 ? verb.ToLowerInvariant() + " du" :
                    indirect.Groups["en"].Value.ToLowerInvariant() switch
                    {
                        "has" or "have" => "do you have", "is" or "are" => "are you", "does" or "do" => "do you",
                        "wants" or "want" => "do you want", "needs" or "need" => "do you need",
                        "plans" or "plan" => "do you plan", var other => other + " you"
                    };
                body = char.ToUpperInvariant(start[0]) + start[1..] + " " + ending + "?";
                paraphrased = true;
            }
            else if (asking && !DirectQuestion.IsMatch(body)) return null;
            if (send && SendGuard(body)) return null;
        }
        if (!MattermostRequest.IsPlainBody(body)) return null;
        return new(recipient, body, send, paraphrased, app);
    }
}
