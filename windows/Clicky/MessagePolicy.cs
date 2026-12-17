using System;
using System.Text.RegularExpressions;

namespace Clicky;

internal enum MessageAction { Draft, Review, Send }

// Identifying a channel never grants the ability to send there. Only a channel's
// verified native adapter can submit the exact text to the verified recipient.
internal static class MessagePolicy
{
    internal const string ChannelPattern =
        @"(?:battle[ .]?net|bnet|discord|slack|(?:(?:microsoft|ms) +)?teams|matter *most|gmail|outlook|e-?(?:mail|post))";

    private static readonly (string Channel, string[] Aliases)[] Channels =
    [
        ("Email", ["email", "epost", "outlook", "olk", "thunderbird", "microsoftoutlook"]),
        ("Gmail", ["gmail"]),
        ("Slack", ["slack"]),
        ("Mattermost", ["mattermost"]),
        ("Teams", ["teams", "msteams", "microsoftteams"]),
        ("Discord", ["discord"]),
        ("Battle.net", ["battlenet", "bnet"])
    ];

    internal static string? Channel(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string alias = name.Replace(" ", "").Replace("-", "").Replace(".", "").ToLowerInvariant();
        foreach (var entry in Channels)
            if (Array.IndexOf(entry.Aliases, alias) >= 0) return entry.Channel;
        return null;
    }

    internal static MessageAction Decide(bool explicitSend, bool literal = true, bool review = false)
    {
        if (review || !literal) return MessageAction.Review;
        return explicitSend ? MessageAction.Send : MessageAction.Draft;
    }

    // Keep mail addressed to a person out of chat discovery, including when a
    // different messaging app is in front. A browser launch is no delivery proof.
    private static readonly Regex AddressedMail = new(
        @"\A(?:(?:can you|could you|kan du|kunne du|please|vennligst) )?" +
        @"(?:(?:in|on|i|på) (?:gmail|outlook)[, ]+)?(?:(?:sende?|write|skrive?|compose|draft) " +
        @"(?:(?:an?|en) )?(?:e-?mail|e-?post|mail)(?: (?:to|til))? |(?:e-?mail|e-?post) (?:to |til )?|" +
        @"(?:sende?|write|skrive?) (?:to|til) (?=[^@\s:]+@[^@\s:]+\.))[^:\r\n]{1,254}(?:: *(?<body>.+))?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string? MailBody(string text)
    {
        if (text.Length is 0 or > 600 || !text.Contains(' ')) return null;
        var mail = AddressedMail.Match(text.Trim());
        if (!mail.Success) return null;
        string body = mail.Groups["body"].Value.Trim();
        return body.Length is > 0 and <= 400 && !Regex.IsMatch(body, @"[\p{Cc}\p{Cf}\u2028\u2029]") ? body : "";
    }
}
