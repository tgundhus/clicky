using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;

namespace Clicky;

internal static class ControlEvidenceChecks
{
    internal static async Task RunAsync()
    {
        var app = new Destination(12, 34, "Example");
        var button = new ControlState(app, "settings", new Rect(-30, 10, 20, 20), "1.25");
        foreach (string label in new[] { "settings", "downloads", "help", "menu", "more options", "find" })
        {
            var before = button with { Label = label };
            var opened = before with { Surface = true };
            if (!before.CanVerify || !before.ChangedAsExpected(opened) || opened.CanVerify ||
                before.ChangedAsExpected(before) || before.ChangedAsExpected(new(app, label)) ||
                before.ChangedAsExpected(opened with { Target = new(12, 35, "Example") }) ||
                before.ChangedAsExpected(opened with { Target = new(13, 34, "Example") }) ||
                before.ChangedAsExpected(opened with { Label = "unrelated" }))
                throw new Exception("Expected only a newly observed surface on the same target.");
        }
        foreach (string label in new[] { "show details", "hide details", "expand", "collapse" })
        {
            var before = button with { Label = label };
            var changed = before with { Alternate = true };
            if (!before.ChangedAsExpected(changed) || changed.CanVerify ||
                before.ChangedAsExpected(changed with { ButtonId = "1.26" }) ||
                before.ChangedAsExpected(before with { Surface = true }))
                throw new Exception("A label transition must belong to the same button.");
        }
        var menu = button with { Label = "menu", Expansion = ExpandCollapseState.Collapsed };
        var expanded = menu with { Expansion = ExpandCollapseState.Expanded };
        if (!menu.ChangedAsExpected(expanded) || expanded.CanVerify ||
            menu.ChangedAsExpected(menu with { Alternate = true, Expansion = null }) ||
            (button with { Target = default }).CanVerify ||
            menu.ChangedAsExpected(expanded with { ButtonId = "2.14" }) ||
            menu.ChangedAsExpected(menu with { Expansion = ExpandCollapseState.PartiallyExpanded }) ||
            (button with { Label = "save" }).CanVerify || (button with { Bounds = default }).CanVerify)
            throw new Exception("Invalid menu state or unsupported label accepted.");
        var collapse = expanded with { Label = "collapse" };
        if (!collapse.ChangedAsExpected(collapse with { Expansion = ExpandCollapseState.Collapsed }) ||
            collapse.ChangedAsExpected(collapse with { Alternate = true }))
            throw new Exception("A collapse must agree with the control’s exposed state.");
        if ((await ControlEvidence.ReadAsync(default, "find", default)).CanVerify ||
            (await ControlEvidence.ReadAsync(app, "submit", default)).CanVerify)
            throw new Exception("Invalid control started a lookup.");
        try
        {
            await ControlEvidence.ReadAsync(app, "find", new CancellationToken(true));
            throw new Exception("Control evidence ignored cancellation.");
        }
        catch (OperationCanceledException) { }
        Console.WriteLine("Control verification rejected ambiguous, stale and cross-window results.");
    }
}
