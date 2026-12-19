using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

// Veya ranks a small list of available effects. A prediction never substitutes for
// a fresh UIA identity, an unambiguous target or the Rust executor's readback.
internal sealed class LocalScreenChoice(
    Func<string, string, string[], CancellationToken, Task<(int Index, double Confidence)?>> rank,
    string[] related)
{
    private static string Describe(ScreenNode n) => n.Operation switch
    {
        "picker" => "Open person chooser for a new direct message",
        "people_focus" => "Focus the people search box",
        "focus" => $"Focus the {n.Label} field",
        "select" => $"Switch to the {n.Label} tab",
        "expand" => $"Expand {n.Label}",
        "collapse" => $"Collapse {n.Label}",
        "press" => $"Press {n.Label}",
        _ => $"Point to {n.Label}"
    };

    internal async Task<ScreenNode?> ChooseAsync(string part, string app, ScreenNode[] nodes, CancellationToken token)
    {
        string subject = ScreenPlanRunner.ObjectText(part);
        var exact = nodes.Where(n => ScreenPlanRunner.Named(subject, n.Label)).ToArray();
        if (exact.Length > 0)
            return exact is [var one] && ScreenPlanRunner.Reached(part, one) ? one : null;

        var visible = new WindowSnapshot(default, nodes.Select(n => new VisibleControl(n.Label, n.Role)).ToArray(), []);
        var liveTerms = visible.Related(subject);
        bool Relevant(ScreenNode n) => liveTerms.Contains(n.Label, StringComparer.OrdinalIgnoreCase);
        var shortlist = nodes.OrderByDescending(Relevant)
            .ThenByDescending(n => related.Contains(n.Label, StringComparer.OrdinalIgnoreCase)).Take(8).ToArray();

        // Score the full shortlist, including competing options, only if a result could be accepted.
        bool unique = nodes.Count(Relevant) == 1;
        bool Eligible(ScreenNode candidate) => candidate.Operation is "picker" or "people_focus"
            ? ScreenPlanRunner.Reached(part, candidate)
            : unique && Relevant(candidate) && MatchesSubject(subject, candidate.Label) && Compatible(part, candidate);
        if (!shortlist.Any(Eligible)) return null;
        var result = await rank(part, app, shortlist.Select(Describe).ToArray(), token);
        token.ThrowIfCancellationRequested();
        if (result is not { Confidence: >= 0.85 and <= 1.0 } score || (uint)score.Index >= shortlist.Length) return null;
        var best = shortlist[score.Index];
        return Eligible(best) ? best : null;
    }

    private static bool Compatible(string part, ScreenNode candidate) => candidate.Operation switch
    {
        "focus" => Regex.IsMatch(part, @"\b(focus|cursor|caret|fokuser|markør|markøren)\b"),
        "select" => Regex.IsMatch(part, @"\b(switch|select|tab|fane|bytt|velg)\b"),
        "expand" => Regex.IsMatch(part, @"\b(expand|reveal|utvid)\b"),
        "collapse" => Regex.IsMatch(part, @"\b(collapse|fold|lukk)\b"),
        "point" => true,
        _ => false
    };

    // A high score for “Arrival city” can't satisfy “Departure city” just
    // because both contain city. Require every requested distinguishing term.
    private static string[] Terms(string value) => Regex.Matches(value.ToLowerInvariant(), @"[\p{L}\p{N}]+")
        .Select(match => match.Value)
        .Where(word => word is not ("the" or "a" or "an" or "tab" or "field" or "box" or "menu" or "button" or "labelled"
            or "labeled" or "called" or "named" or "fane" or "fanen" or "felt" or "feltet" or "meny" or "menyen" or "knapp" or "knappen"))
        .ToArray();

    private static bool MatchesSubject(string subject, string label)
    {
        var wanted = Terms(subject);
        return wanted.Length > 0 && !wanted.Except(Terms(label)).Any();
    }

    internal static bool Conflicts(string subject, string label)
    {
        var wanted = Terms(subject);
        var visible = Terms(label);
        return wanted.Intersect(visible).Any() && wanted.Except(visible).Any();
    }
}
