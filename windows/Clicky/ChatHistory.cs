using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Clicky;

// Oldest turn first. Previous image bytes, application metadata and control labels are never serialized here.
internal sealed record ChatHistory(params ChatTurn[] Turns)
{
    internal void Validate()
    {
        if (Turns is not { Length: >= 1 and <= 10 } || Turns.Any(turn => turn == null ||
            string.IsNullOrWhiteSpace(turn.Request) || turn.Request.Length > 600 ||
            string.IsNullOrWhiteSpace(turn.Reply) || turn.Reply.Length > 2048) ||
            Turns.Sum(x => x.Request.Length + x.Reply.Length) > 4000)
            throw new InvalidOperationException("Invalid recent conversation.");
    }
}

// A conversation stays in one window. Retain only text actually used in the most recent exchange.
internal sealed record QuestionThread(Destination Target, ChatHistory History, bool Visual, long Updated)
{
    internal const int Lifetime = 5 * 60 * 1000;
    private static readonly Regex Reference = new(
        @"\b(?:it|that|those|them|this one|the other|you said|your answer|follow[ -]?up|the (?:first|second|third|last) one|" +
        @"den|det|disse|dette|samme|du sa|svaret ditt|den (?:første|andre|siste))\b");
    private static readonly Regex Continued = new(
        @"^(?:why|how so|how (?:can|do|did) you (?:tell|know)|and|but|also|continue|go on|what about|which one|what else|can you elaborate|more details|" +
        @"hvorfor|hvordan da|hvordan (?:vet|ser) du|fortsett|og|men|hva med|hvilken av|mer om|utdyp|forklar nærmere)\b");

    internal bool Current(Destination target, long now) =>
        Target == target && now - Updated is >= 0 and < Lifetime;

    internal bool Answering => History.Turns[^1].Reply.TrimEnd(' ', '\r', '\n', '”', '"', '»', '*').EndsWith('?');

    internal bool Continues(string text, bool visual)
    {
        string phrase = Commands.Normalize(text).TrimEnd('?');
        if (Regex.IsMatch(phrase, @"^(?:new (?:topic|question)|unrelated|change of topic|nytt (?:tema|spørsmål)|bytt tema)\b"))
            return false;
        if (visual) return Visual || Reference.IsMatch(phrase) || Continued.IsMatch(phrase);
        if (Reference.IsMatch(phrase) || Continued.IsMatch(phrase)) return true;
        // Likely an answer to the provider's clarification, including names and one-word replies.
        if (Answering && (!text.TrimEnd().EndsWith('?') || Regex.IsMatch(phrase, @"^[\p{L}\p{Nd}.-]+(?: [\p{L}\p{Nd}.-]+)?$")))
            return true;
        return !Visual && !Regex.IsMatch(phrase, @"^(?:who|what|where|when|how|hvem|hva|hvor|når|hvordan)\b");
    }

    internal static QuestionThread Remember(Destination target, string question, string answer,
        ChatHistory? sent, bool visual, long now)
    {
        var last = new ChatTurn(Clip(question, 400), Clip(answer, 768));
        if (sent == null) return new(target, new ChatHistory(last), visual, now);
        var turns = sent.Turns.TakeLast(9).Select(x => new ChatTurn(Clip(x.Request, 120), Clip(x.Reply, 190)))
            .Append(last).ToArray();
        return new(target, new ChatHistory(turns), visual, now);
    }

    // Preserve both the subject and a possible clarification at the end of a long answer.
    private static string Clip(string value, int limit)
    {
        value = value.Trim();
        if (value.Length <= limit) return value;
        int head = limit * 2 / 3;
        int tail = value.Length - (limit - head - 3);
        if (char.IsHighSurrogate(value[head - 1])) head--;
        if (char.IsLowSurrogate(value[tail])) tail++;
        return value[..head] + " … " + value[tail..];
    }
}
