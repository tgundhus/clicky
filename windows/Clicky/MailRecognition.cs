using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Clicky;

internal static class MailRecognition
{
    private static readonly Regex Open = new(
        @"\A(?:(?:can|could|would) you |(?:kan|kunne|vil) du )?(?:please |vennligst )?" +
        @"(?:(?<launch>open|launch|start|switch to|åpne|bytt til)|check|show(?: me)?|sjekk(?:e)?|vis(?:e)?(?: meg)?) ");
    private const string Inbox = @"(?:(?<provider>gmail|outlook)(?:[ -](?:inbox|account|mail|innboks(?:en)?|konto(?:en)?))?" +
        @"|inbox|mailbox|email|mail|innboks(?:en)?|postkass(?:e|en|a)|e-?post(?:en)?)";
    private static readonly Regex Reference = new(
        @"\A(?:" + Inbox + @"(?: (?:for|til) (?<key>.+))?|(?<key>.+?) " + Inbox + @")\z");

    private static bool Valid(MailShortcut account) =>
        account is { Provider: "Gmail" or "Outlook" } && Mailboxes.IsAddress(account.Address);

    internal static string Hints(MailShortcut[] accounts)
    {
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int length = 0;
        foreach (var account in accounts.Where(Valid))
        {
            // Spellings only. Omit tags, numeric IDs, domain suffixes and address syntax.
            string[] parts = account.Address.Split('@');
            string[] names = parts[0].Split('+')[0].Split('.', '-', '_');
            foreach (string word in names.Append(parts[1].Split('.')[0]))
            {
                if (word.Length is < 2 or > 24 || !word.All(char.IsAsciiLetter)) continue;
                int added = word.Length + (words.Count == 0 ? 0 : 2);
                if (length + added <= 110 && words.Add(word)) length += added;
            }
        }
        return string.Join(", ", words);
    }

    internal sealed record Request(string Provider, string Key, bool LaunchApp)
    {
        // A plain "open Outlook" still launches the app unless a shortcut was saved.
        internal bool OutlookApp => LaunchApp && Provider == "outlook" && Key == "";

        internal MailShortcut[] Match(MailShortcut[] accounts)
        {
            bool address = Mailboxes.IsAddress(Key);
            return accounts.Where(Valid)
                .Where(account => Provider.Length == 0 || account.Provider.Equals(Provider, StringComparison.OrdinalIgnoreCase))
                .Where(account => Key.Length == 0 || (address
                    ? account.Address.Equals(Key, StringComparison.OrdinalIgnoreCase)
                    : Named(account.Address, Key)))
                .DistinctBy(account => (account.Provider, account.Address.ToLowerInvariant())).ToArray();
        }

        // Shortened names and domain hints can suggest choices but cannot open an inbox by themselves.
        internal bool Direct(MailShortcut[] matches, MailShortcut[] approved)
        {
            if (Key.Length == 0 || matches.Length != 1 || !approved.Contains(matches[0])) return false;
            string address = matches[0].Address.ToLowerInvariant();
            string local = address[..address.IndexOf('@')];
            if (Key == address) return true;
            if (Regex.IsMatch(Key, @"(?:\A| )(?:no|not|never|don't|and|then|instead|ikke|aldri|og|så|deretter)(?: |\z)"))
                return false;
            return Key == local || Key == string.Join(' ', local.Split('.', '-', '_'));
        }
    }

    // Parse the complete command before any app lookup. Bare addresses are not instructions.
    internal static Request? Parse(string phrase)
    {
        if (phrase.Length is 0 or > 600) return null;
        string command = Commands.Normalize(phrase).TrimEnd('?');
        var opening = Open.Match(command);
        if (!opening.Success) return null;
        string text = command[opening.Length..];
        if (text.EndsWith(" please", StringComparison.Ordinal)) text = text[..^7];
        bool launch = opening.Groups["launch"].Success && text is "gmail" or "outlook";
        if (text.StartsWith("my ", StringComparison.Ordinal)) text = text[3..];
        if (text.StartsWith("min ", StringComparison.Ordinal)) text = text[4..];
        if (text.EndsWith(" min", StringComparison.Ordinal)) text = text[..^4];
        var reference = Reference.Match(text);
        string provider = reference.Groups["provider"].Value;
        string key = reference.Success ? reference.Groups["key"].Value : text;
        key = key.Replace(" at ", "@").Replace(" krøllalfa ", "@").Replace(" punktum ", ".")
            .Replace(" dot ", ".").Replace(" plus ", "+").Replace(" pluss ", "+")
            .Replace(" underscore ", "_").Replace(" dash ", "-");
        if (!reference.Success && !Mailboxes.IsAddress(key)) return null;
        return new Request(provider, key, launch);
    }

    private static bool Named(string address, string key)
    {
        string[] parts = address.ToLowerInvariant().Split('@');
        string name = parts[0].Split('+')[0];
        string[] words = name.Split('.', '-', '_');
        return key == parts[0] || key == name || key == string.Join(' ', words) || key == words[0]
            || key == parts[1] || key == parts[1].Split('.')[0];
    }
}
