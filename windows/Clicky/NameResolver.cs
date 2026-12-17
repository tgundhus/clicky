using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Clicky;

// Similarity only orders the choices offered for human review. An exact ID, path,
// or direct-message destination must still be resolved independently by the executor.
internal static class NameResolver
{
    private static string Key(string name) => string.Concat(name.ToLowerInvariant().Normalize(NormalizationForm.FormD)
        .Where(char.IsLetterOrDigit));

    internal static string[] Suggest(string scope, string heard, IEnumerable<string> known, NameMapping[] saved)
    {
        var vocabulary = saved.Where(entry => entry.Scope == scope).ToArray();
        var choices = known.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (scope == "Mattermost")
            choices = choices.Concat(vocabulary.Select(item => item.Name)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        string query = Key(heard);
        if (query.Length is < 2 or > 80 || heard.StartsWith('@')) return [];
        var aliases = vocabulary.Where(item => Key(item.Alias) == query).Select(item => item.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return choices.Select(name => (Name: name, Rank: Score(name)))
            .Where(item => item.Rank < 100).OrderBy(item => item.Rank)
            .ThenBy(item => item.Name.Length).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(5).Select(item => item.Name).ToArray();

        int Score(string name)
        {
            if (aliases.Contains(name)) return 0;
            string candidate = Key(name);
            if (candidate == query) return 1;
            if (name.Split(' ').Any(part => Key(part) == query)) return 2;
            if (query.Length < 3) return 100;
            if (candidate.StartsWith(query, StringComparison.Ordinal)) return 3;
            int limit = query.Length switch { <= 4 => 1, <= 8 => 2, _ => 3 };
            if (Math.Abs(candidate.Length - query.Length) > limit) return 100;
            int edits = Distance(query, candidate);
            return edits <= limit ? 4 + edits : 100;
        }
    }

    private static int Distance(string left, string right)
    {
        Span<int> row = stackalloc int[right.Length + 1];
        for (int index = 0; index < row.Length; index++) row[index] = index;
        for (int source = 1; source <= left.Length; source++)
        {
            int diagonal = row[0];
            row[0] = source;
            for (int target = 1; target <= right.Length; target++)
            {
                int previous = row[target];
                row[target] = left[source - 1] == right[target - 1] ? diagonal :
                    1 + Math.Min(diagonal, Math.Min(previous, row[target - 1]));
                diagonal = previous;
            }
        }
        return row[^1];
    }
}
