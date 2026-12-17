using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Clicky;

internal sealed class TeamsLookupException(TeamsStep step, Exception? cause = null) : InvalidOperationException(step switch
{
    TeamsStep.NoMatch => "No visible direct chat matched. Scroll to the person in Teams and try again.",
    TeamsStep.Ambiguous => "Several Teams chats could match. Use the full name or open the direct chat.",
    TeamsStep.Unrecognized => "I can’t identify that Teams row as a direct chat.",
    TeamsStep.WrongChat => "Teams hasn’t opened the matching chat. Nothing was written.",
    TeamsStep.SelectionFailed => "I found the chat, but couldn’t verify that Teams selected it.",
    TeamsStep.TimedOut => "Teams took too long to update. Nothing was written.",
    TeamsStep.MissingTab => "Select the Chat tab in Teams and try again.",
    TeamsStep.MissingHeader => "I couldn’t verify the name above the Teams chat.",
    TeamsStep.MissingEditor => "I couldn’t verify the Teams message box.",
    TeamsStep.MissingWorkspace => "I couldn’t verify the same Teams account and workspace.",
    TeamsStep.MissingWindow => "The Teams window changed. I stopped.",
    _ => "I couldn’t verify the Teams chat."
}, cause)
{
    internal TeamsStep Step { get; } = step;
}

internal sealed partial record TeamsChat
{
    private static readonly Regex Group = new(@"(?:, | (?:og|and|&|\+) )\S", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static string NameKey(string name) => name.Normalize(NormalizationForm.FormC).Replace('’', '\'');

    internal static bool MatchesName(string name, string requested)
    {
        string key = NameKey(requested);
        string actual = NameKey(name);
        return actual.Equals(key, StringComparison.OrdinalIgnoreCase) ||
            !key.Contains(' ') && actual.StartsWith(key + " ", StringComparison.OrdinalIgnoreCase);
    }

    // Count verified people, not substrings in sidebar labels. An unknown
    // status could hide a second match. Never rank it away using recency.
    private static (string Id, string Name) Identify(string requested, (string Id, string Label)[] rows, TeamsTrace? trace)
    {
        string prefix = "Chat " + NameKey(requested) + " ";
        int count = 0;
        (string Id, string Name) selected = default;
        foreach (var (id, label) in rows)
        {
            if (!NameKey(label).StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || Group.IsMatch(label)) continue;
            var parsed = RowLabel.Match(label);
            string name = parsed.Groups[1].Value;
            if (!parsed.Success || name.Length > 80 || !Person.IsMatch(name))
            {
                count++;
                continue;
            }
            if (!MatchesName(name, requested)) continue;
            count++;
            selected = (id, name);
        }
        trace?.Add(TeamsStep.Candidates, rows.Length, count);
        if (count == 0) throw new TeamsLookupException(TeamsStep.NoMatch);
        if (count > 1) throw new TeamsLookupException(TeamsStep.Ambiguous);
        if (selected.Name == null) throw new TeamsLookupException(TeamsStep.Unrecognized);
        trace?.Add(TeamsStep.Unique);
        return selected;
    }

    internal static Switch FindRow(string title, string requested, (string Id, string Label)[] rows, TeamsTrace? trace = null)
    {
        if (Workspace(title) is not { } workspace) throw new TeamsLookupException(TeamsStep.MissingWorkspace);
        var (id, name) = Identify(requested, rows.Where(r => ChatRow.IsMatch(r.Id)).ToArray(), trace);
        return new(name, id, Digest(title), workspace);
    }

    internal static string? ResolveName(string title, string request, string[] rows)
    {
        if (Workspace(title) == null || string.IsNullOrWhiteSpace(request)) return null;
        try
        {
            var (_, name) = Identify(request, rows.Select(label => ("", label)).ToArray(), null);
            return IsOpen(title, name) ? name : null;
        }
        catch (TeamsLookupException) { return null; }
    }

    internal static bool IsOpen(string title, string name) =>
        title.StartsWith("Chat | " + name + " | ", StringComparison.Ordinal);
}
