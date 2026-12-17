using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Clicky;

public partial class Companion
{
    // Only pass the preflighted display labels, never a request, captured text or a draft.
    internal void SetStepPlan(IEnumerable<string> labels)
    {
        var plan = labels.ToArray();
        StepTrack.Plan = plan.Length > 1 ? plan : [];
        if (plan.Length > 0) ShowStep(0, plan.Length, plan[0]);
    }
}

internal sealed class ProgressTrack : StackPanel
{
    internal sealed record Row(string Label, bool Verified, bool Current)
    {
        public string Description => $"{(Verified ? "Verified" : Current ? "In progress" : "Upcoming")} · {Label}";
    }

    private sealed record Preview(string? Keys, Row[] Rows);
    internal string[] Plan { get; set; } = [];

    internal string Update(int index, int count, string label, string? shortcut)
    {
        string title = count == 1 ? label : $"{index + 1} of {count}   {label}";
        if (count > 1 && Plan.Length == count)
        {
            // Keep the window steady even on long sequences. Only advancing the
            // verified index earns a check, never a progress update within a step.
            int size = Math.Min(3, count);
            int start = Math.Clamp(index - 1, 0, count - size);
            var rows = new Row[size];
            for (int i = start; i < start + size; ++i)
                rows[i - start] = new(i == index ? label : Plan[i], i < index, i == index);
            string? key = shortcut?.Replace(" + ", "+");
            DataContext = new Preview(key is { Length: < 19 } ? key + " to change" : key, rows);
            title = $"Step {index + 1} of {count}";
            AutomationProperties.SetName(this, $"{title}. {label}. {index} verified.");
        }
        else
        {
            DataContext = null;
            AutomationProperties.SetName(this, title);
        }
        return title;
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs args)
    {
        base.OnPropertyChanged(args);
        if (args.Property != VisibilityProperty || Visibility == Visibility.Visible) return;
        Plan = [];
        DataContext = null;
        AutomationProperties.SetName(this, "");
    }
}
