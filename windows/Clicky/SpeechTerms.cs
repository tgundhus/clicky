using System;
using System.Collections.Generic;
using System.Linq;

namespace Clicky;

internal static class SpeechTerms
{
    // Only known product spellings can come from Start. Never copy arbitrary shortcut labels.
    private static readonly string[] Products =
        ["Mattermost", "Teams", "Slack", "Outlook", "Gmail", "Duet", "Dots", "GrokBot", "ChatGPT", "Claude", "Copilot", "Grok", "Edge"];

    private static IEnumerable<string> InstalledProducts(IEnumerable<string> installed)
    {
        var names = installed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Contains("Outlook (new)") || names.Contains("Outlook (classic)")) names.Add("Outlook");
        if (names.Contains("Grok Bot")) names.Add("GrokBot");
        if (names.Contains("Microsoft Edge")) names.Add("Edge");
        if (names.Contains("Microsoft Teams")) names.Add("Teams");
        return Products.Where(names.Contains);
    }

    internal static bool Allowed(string term) => term.Length is > 0 and <= 64 &&
        term.Any(char.IsLetterOrDigit) && term.All(character =>
            char.IsLetterOrDigit(character) || character is ' ' or '.' or '-' or '\'');

    internal static string? Prompt(string? channel, WindowSnapshot? snapshot, IEnumerable<string> installed,
        NameMapping[] mappings, string vocabulary, string mail, bool refresh = false, string[]? recentApps = null)
    {
        IEnumerable<string> priority;
        if (channel == "Mattermost")
        {
            // A long utterance can outlive the three-second cache. Keep this press's
            // initial hints unless a fresh snapshot supplies usable contact spellings.
            string[] visible = (snapshot?.VoiceHint ?? "Mattermost").Split(',').Select(Clean).Where(Allowed).ToArray();
            if (refresh && visible.Length <= 1) return null;
            var saved = mappings.Where(item => item.Scope == "Mattermost").Select(item => item.Name);
            priority = visible.Concat(saved);
        }
        else
        {
            priority = InstalledProducts(installed);
            if (recentApps is { Length: > 0 })
            {
                // Reorder the existing product allowlist only. A Start shortcut
                // label is never a free-form prompt for the speech model.
                var ranking = recentApps.Select(name => name.ToLowerInvariant() switch
                {
                    "microsoft teams" => "Teams", "microsoft edge" => "Edge", "grok bot" => "GrokBot",
                    "outlook (new)" or "outlook (classic)" => "Outlook", _ => name
                }).ToArray();
                priority = AppCatalog.Rank(priority, ranking);
            }
        }

        // Personal spellings help local dictation in messaging apps only. No mapping
        // grants a chat identity or authorizes placement in another workspace.
        if (channel != null)
            priority = priority.Concat(mappings.Where(item => item.Scope == "contact").Select(item => item.Name));
        var applications = mappings.Where(item => item.Scope == "app").Select(item => item.Name);
        var terms = priority.Concat(vocabulary.Split(',')).Concat(applications);
        if (channel != "Mattermost") terms = terms.Concat(mail.Split(','));
        var words = new List<string>();
        int length = 0;
        foreach (string raw in terms)
        {
            string term = Clean(raw);
            int added = term.Length + (words.Count == 0 ? 0 : 2);
            if (length + added > 200 || !Allowed(term) || words.Contains(term, StringComparer.OrdinalIgnoreCase)) continue;
            words.Add(term);
            length += added;
        }
        return string.Join(", ", words);
    }

    private static string Clean(string term) => term.Trim().Replace('’', '\'');
}
