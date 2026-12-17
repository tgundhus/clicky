using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;

namespace Clicky;

internal static class ProgressTrackChecks
{
    internal static void Run()
    {
        using var panel = new Companion(new Preferences(Spoken: false, RememberAccounts: false),
            new Shortcuts((_, _, _) => true, _ => { }, "Ctrl + Shift + G", ""));
        var steps = new[] { "Open Outlook", "Mail", "Today", "Open Notepad",
            new WorkflowStep(StepKind.Note, "private draft").Label };
        panel.SetStepPlan(steps);
        if (Rows() is not [{ Current: true, Verified: false }, { Label: "Mail", Verified: false }, { Label: "Today" }] ||
            !panel.StepKeys.Text.Contains("Ctrl+Shift+G") || panel.Request.Text.Length != 0)
            throw new Exception("The plan preview does not match the active shortcuts and verified position.");
        panel.ShowStep(2, steps.Length, "Checking today…");
        if (Rows() is not [{ Label: "Mail", Verified: true }, { Label: "Checking today…", Current: true }, { Label: "Open Notepad" }])
            throw new Exception("The checklist did not follow progress.");
        panel.ShowStep(2, steps.Length, steps[2]);
        if (Rows().Count(row => row.Verified) != 1 || panel.StepFill.ScaleX != 0.4)
            throw new Exception("A repeated progress report counted as another verified step.");
        panel.ShowStep(4, steps.Length, steps[^1]);
        if (Rows() is not [{ Verified: true }, { Verified: true }, { Current: true, Label: "Write in Notepad" }] ||
            AutomationProperties.GetName(panel.StepTrack).Contains("private draft"))
            throw new Exception("The final row included private text or the wrong status.");
        panel.SetStepPlan(["Find tab", "Zoom in"]);
        if (Rows() is not [{ Current: true, Verified: false }, { Label: "Zoom in" }])
            throw new Exception("Changing branches retained the previous plan.");
        panel.StepTrack.Visibility = Visibility.Collapsed;
        if (Rows().Length != 0 || panel.StepKeys.Text.Length != 0 || panel.StepTrack.Plan.Length != 0 ||
            AutomationProperties.GetName(panel.StepTrack) != "")
            throw new Exception("Hiding progress retained the previous plan.");
        panel.ShowStep(0, 1, "Planning…");
        if (Rows().Length != 0 || panel.Hint.Text != "Planning…")
            throw new Exception("A dynamic step inherited an unrelated checklist.");

        ProgressTrack.Row[] Rows()
        {
            // Resolve bindings on the hidden fixture without creating a desktop window.
            var content = (FrameworkElement)panel.Content;
            content.Measure(new Size(panel.Width, double.PositiveInfinity));
            content.Arrange(new Rect(content.DesiredSize));
            content.UpdateLayout();
            return panel.StepRows.Items.Cast<ProgressTrack.Row>().ToArray();
        }
    }
}
