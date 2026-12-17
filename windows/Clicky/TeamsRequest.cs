using System;
using System.Text.RegularExpressions;

namespace Clicky;

// Send records what the user said. Choosing a chat and verifying delivery are
// separate operations. A malformed message stays on this device.
internal sealed record TeamsRequest(string Recipient, string Body, bool Send, bool RequireReview = false)
{
    private static readonly TeamsRequest Blocked = new("", "", false);
    private const RegexOptions Ignore = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
    private const string App = @"(?:(?:Microsoft|MS) +)?Teams\b";
    private const string Location = @"(?:in|on|via|using|i|på) +" + App;
    private const string Message = @"(?:(?:a|the|en|ei) +)?(?:(?:direct|private|direkte|privat) +)?(?:message|dm|melding|direktemelding|beskjed)";
    private static readonly Regex MentionsTeams = new(@"\bTeams\b", Ignore);
    private static readonly Regex MentionsMattermost = new(@"\bmatter *most\b", Ignore);
    private static readonly Regex Messaging = new(
        @"\b(?:sende?|message|dm|melding|direktemelding|beskjed|(?:write|skrive?) +(?:to|til)|chat with)\b", Ignore);
    private static readonly Regex UnsafeCharacters = new(@"[\p{Cc}\p{Cf}\u2028\u2029]");
    private static readonly Regex Courtesy = new(
        @"^(?:(?:hey|hei) glide,? +)?(?:(?:(?:can|could|would) you|(?:kan|kunne|vil) du) +)?" +
        @"(?:(?:please|vær så snill(?: å)?),? +)?", Ignore);
    private static readonly Regex Prefix = new(
        @"^(?:(?:open|launch|switch to|go to|in|on|start|åpne|gå til|bytt til|i|på) +)?" + App +
        @"[ ,.:]*(?:(?:and then|and|then|og så|og deretter|og|så|deretter),? +)?", Ignore);
    private static readonly Regex Intent = new(
        @"^(?:(?:(?<send>sende?)|draft|compose|write|skrive?) +(?:" + Message + @" +)?(?:(?<app>" + Location +
        @") +)?(?:to|til)|(?:direct +)?(?:message|dm)(?: +to)?|(?<first>(?<send>sende?)|write|skrive?)) +", Ignore);
    private static readonly Regex AppSuffix = new(@"[ ,]+" + Location + "$", Ignore);
    private static readonly Regex MessageSuffix = new(@" +" + Message + "$", Ignore);
    private const string Greeting = @"(?:hei|hallo|kommer du|kan du|er du|blir du|hva|hvordan|hi|hello|hey|can you|are you|will you|what|how)\b";
    private static readonly Regex BodyStart = new(
        @" +- +|[–—]|: *|[ ,]+(?:(?:and|og) +)?(?:say(?:ing)?|that says|with the text|si(?: at)?|med teksten|som sier)\b[ ,:]*" +
        @"|[ ,]+(?=[""“«]|" + Greeting + @")|(?<unclear>,)(?! *" + Location + @")", Ignore);
    private static readonly Regex Name = new(@"\A\p{L}[\p{L}\p{M}]*(?:[ '’\-]\p{L}[\p{L}\p{M}]*){0,6}\z");
    private static readonly Regex InvalidName = new(
        @"\b(?:du|you|kanalen|kanal|chat|team|teamet|ingen|nothing|nobody|vent|wait|men|but|unntatt|pluss|plus|sende|skrive|" +
        @"if|when|later|om|hvis|når|senere|" + MessagePolicy.ChannelPattern + @")\b", Ignore);

    internal MessageAction Action(bool autoDraft, bool rechecking) =>
        MessagePolicy.Decide(Send, review: RequireReview || rechecking || !Send && !autoDraft ||
            Commands.IsSensitiveRequest(Body));

    internal static TeamsRequest? Parse(string text, bool teamsActive)
    {
        if ((!teamsActive && !MentionsTeams.IsMatch(text)) || !Messaging.IsMatch(text)) return null;
        if (text.Length > 600 || UnsafeCharacters.IsMatch(text)) return Blocked;
        string phrase = text.Trim();
        bool wrapped = phrase.Length >= 2 && phrase[0] is '"' or '“' or '«' && phrase[^1] == Closing(phrase[0]);
        if (wrapped) phrase = phrase[1..^1].Trim();
        phrase = Courtesy.Replace(phrase, "");
        var prefix = Prefix.Match(phrase);
        string request = prefix.Success ? Courtesy.Replace(phrase[prefix.Length..], "") : phrase;
        var intent = Intent.Match(request);
        string content = request[intent.Length..];
        var separator = BodyStart.Match(content);
        string target = (separator.Success ? content[..separator.Index] : content).TrimEnd(' ', '.', '?', '!');
        var suffix = AppSuffix.Match(target);
        bool scoped = prefix.Success || intent.Groups["app"].Success || suffix.Success;
        if (MentionsMattermost.IsMatch(target)) return scoped || MentionsTeams.IsMatch(target) ? Blocked : null;
        if (!intent.Success || separator.Groups["unclear"].Success) return Blocked;
        // "Message Johan: open Teams" contains no Teams destination.
        if (!scoped && !teamsActive) return MentionsTeams.IsMatch(target) ? Blocked : null;

        if (suffix.Success) target = target[..suffix.Index];
        if (intent.Groups["first"].Success)
        {
            var message = MessageSuffix.Match(target);
            if (!message.Success) return Blocked;
            target = target[..message.Index];
        }
        string recipient = string.Join(' ', target.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (!Name.IsMatch(recipient) || !MattermostRequest.ValidRecipient(recipient) || InvalidName.IsMatch(recipient))
            return Blocked;
        if (!separator.Success) return new(recipient, "", false);

        string body = content[(separator.Index + separator.Length)..].Trim();
        bool send = intent.Groups["send"].Success;
        if (body.Length > 0 && body[0] is '"' or '“' or '«')
        {
            int end = body.IndexOf(Closing(body[0]), 1);
            if (end <= 0 || body[(end + 1)..] is not ("" or "." or "!" or "?")) return Blocked;
            body = body[1..end].Trim();
        }
        else if (send && (ChatIntent.SendGuard(body) || body.IndexOfAny(['«', '»', '“', '”', '"']) >= 0))
            return Blocked;
        if (!MattermostRequest.IsPlainBody(body)) return Blocked;
        return new(recipient, body, send, wrapped);
    }

    private static char Closing(char opening) => opening switch { '“' => '”', '«' => '»', _ => opening };
}
