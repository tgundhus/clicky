using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

// Select just the next movement from the current observation. Never infer a command
// from the contents of a page, or retry an input for which proof did not arrive.
internal static class AdaptiveNavigation
{
    internal static async Task<BrowserState?> ReachAsync(IWorkflowSurface surface, Destination target, WorkflowStep goal,
        Action<string> progress, Action requireCurrent, Func<Func<CancellationToken, Task<bool>>, string, Task> until,
        CancellationToken token, BrowserState? previous)
    {
        bool allowOpen = goal.Kind == StepKind.SeekOrOpen;
        bool tabs = goal.Kind == StepKind.SeekTab || allowOpen;
        bool domain = tabs && BrowserState.IsDomain(goal.Value);
        string move = tabs ? "next_tab" : goal.Direction!;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        BrowserState view = new(target);
        await until(async check =>
        {
            view = await surface.BrowserAsync(target, check);
            return view.Target == target && (tabs ? view.KnownTabs : view.HasAddress);
        }, "I couldn’t verify the current page.");

        if (previous != null && !previous.SameView(view)) throw Changed();
        while (true)
        {
            requireCurrent();
            if (tabs)
            {
                if (!visited.Add(view.Tabs![view.Selected]))
                {
                    if (allowOpen && visited.Count == view.Tabs.Length) return null;
                    throw Missing();
                }
                progress($"Checking tab {visited.Count} of {view.Tabs.Length}");
            }
            else progress(view.Scroll is double position ? $"Checking page · {position:0}%" : "Checking page");
            requireCurrent();

            if (domain && !view.HasAddress)
                throw new InvalidOperationException("I couldn’t verify the address in this tab.");
            bool found = domain ? view.Host == goal.Value
                : await surface.LocateInPageAsync(view, goal.Value, token) is { IsEmpty: false, Width: > 0, Height: > 0 };
            requireCurrent();
            var confirmed = await surface.BrowserAsync(target, token);
            requireCurrent();
            if (!view.SameView(confirmed) || !tabs && view.Scroll != confirmed.Scroll) throw Changed();
            if (found) return confirmed;

            // One verified circuit returns to the starting tab on a miss. Scrolling
            // must make measurable progress and is also bounded by the goal deadline.
            if (!confirmed.CanVerify(move))
            {
                if (allowOpen && confirmed.Tabs?.Length == 1) return null;
                throw Missing();
            }
            await surface.ShortcutAsync(target, move, token);
            double? lastPosition = null;
            await until(async check =>
            {
                view = await surface.BrowserAsync(target, check);
                if (!confirmed.ChangedAsExpected(move, view)) return false;
                if (tabs) return true;
                // Some browsers animate Page Down over multiple accessibility updates.
                if (lastPosition == view.Scroll) return true;
                lastPosition = view.Scroll;
                return false;
            }, "I couldn’t verify the movement. I stopped before trying anything else.");
        }

        static InvalidOperationException Changed() => new("The page changed while I was checking it.");
        InvalidOperationException Missing() => new(tabs
            ? "I couldn’t find a matching tab. You’re back on the original tab."
            : "I couldn’t find that control or verify any more scrolling.");
    }
}
