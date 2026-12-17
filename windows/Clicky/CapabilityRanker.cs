using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

// The caller scopes the request to one known app and its available views. Only the
// view name comes back. Account choice and live target verification stay local.
internal static class CapabilityRanker
{
    // A one-choice prompt can force an unrelated request onto the only available view.
    // Classify meaning first, then bind only a view that the caller actually offered.
    private static readonly string[] Meanings =
        ["View my email inbox and correspondence", "View my calendar, agenda and schedule"];
    private static readonly Regex Navigation = new(
        @"\A(?:open|go to|switch to|pull up|show(?: me)?|bring up|check|get me to|take me to|bring me to|display|launch|let me see) [a-z][a-z '-]*\z");

    internal static async Task<string?> ChooseAsync(IntentModel model, string text, string app,
        string[] views, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!model.Ready || views is not (["mail"] or ["calendar"] or ["mail", "calendar"] or ["calendar", "mail"]) ||
            !ScreenPlanRunner.IsSafeGoal(text)) return null;
        string request = Commands.StripCourtesy(Commands.Normalize(text));
        if (!Navigation.IsMatch(request)) return null;

        string? only = views.Length == 1 ? views[0] : null;
        var result = await model.RankScreenAsync(request, app, Meanings, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (result is not { Confidence: >= 0.85 and <= 1, Index: 0 or 1 } score) return null;
        string winner = score.Index == 0 ? "mail" : "calendar";
        return only == null || only == winner ? winner : null;
    }
}
