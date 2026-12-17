using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Clicky;

internal static class TeamsTraceChecks
{
    internal static void Run()
    {
        var trace = new TeamsTrace();
        string empty = trace.Describe();
        trace.Add((TeamsStep)999999);
        if (trace.Describe() != empty) throw new Exception("Unknown Teams event recorded.");
        foreach (var step in Enum.GetValues<TeamsStep>())
        {
            trace.Clear();
            trace.Add(step);
            if (trace.Describe().Split('\n') is not [_, { Length: > 0 }])
                throw new Exception("Missing Teams event label.");
        }
        trace.Clear();
        trace.Add(TeamsStep.FirstName);
        trace.Add(TeamsStep.Candidates, 31, 1, 42);
        trace.Add(TeamsStep.Verified, -1, -1, -1);
        if (trace.Describe().Split('\n') is not [_, "Chat verified", "Visible chats checked · 31 rows · 1 match · 42 ms",
            "First name requested"]) throw new Exception("Teams event order or count formatting changed.");
        trace.Add(TeamsStep.Scanning, int.MaxValue, int.MaxValue, long.MaxValue);
        if (!trace.Describe().Contains("200+ rows · 200+ matches · 60000+ ms"))
            throw new Exception("Teams log retained unbounded values.");
        Parallel.For(0, TeamsTrace.Capacity * 3, i =>
        {
            trace.Add(TeamsStep.NoMatch, i, 0);
            if (trace.Describe().Split('\n').Length > TeamsTrace.Capacity + 1)
                throw new Exception("Concurrent Teams log exceeded the session limit.");
        });
        if (trace.Describe().Split('\n').Length != TeamsTrace.Capacity + 1 ||
            trace.Describe().Contains("First name requested")) throw new Exception("Teams log retained old events.");
        trace.Clear();
        if (trace.Describe() != empty) throw new Exception("Teams log survived session reset.");

        using var panel = new Companion(new Preferences(Spoken: false, Context: false, Vocabulary: "Synthetic name"),
            new Shortcuts((_, _, _) => true, _ => { }, "", ""));
        panel.Request.Text = "Message text must stay out of the report";
        panel.teamsTrace.Add(TeamsStep.Ambiguous);
        panel.Answer.Text = panel.teamsTrace.Describe();
        panel.TestReport.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var report = panel.ReportText.Text;
        if (!report.Contains("Multiple matches") || report.Contains(panel.Request.Text) || report.Contains("Synthetic name"))
            throw new Exception("Teams report missing diagnostics or exposing user input.");
        var buttons = ((DockPanel)panel.TestReport.Parent).Children.OfType<Button>();
        buttons.Single(button => Equals(button.Content, "Clear session")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (panel.teamsTrace.Describe() != empty || panel.ReportText.Text.Contains("Multiple matches") ||
            panel.Answer.Text.Length != 0)
            throw new Exception("Cleared Teams events remained in the report.");
        // Exercise both local shortcuts through the actual submit button.
        using var bar = new Companion(new Preferences(Spoken: false, Context: false),
            new Shortcuts((_, _, _) => true, _ => { }, "", ""))
        {
            ShowActivated = false, ShowInTaskbar = false, Topmost = false, Opacity = 0, Left = -20000, Top = -20000
        };
        bar.Show();
        try
        {
            for (int i = 0; i < TeamsTrace.Capacity; i++) bar.teamsTrace.Add(TeamsStep.Candidates, 33, 1, 75);
            foreach (string command in new[] { "Vis logg.", "Show log" })
            {
                bar.Request.Text = command;
                bar.Go.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                bar.UpdateLayout();
                if (bar.Answer.Text != bar.teamsTrace.Describe() || !bar.Answer.IsVisible ||
                    bar.AnswerHost.ScrollableHeight <= 0 || bar.AnswerHost.ScrollableWidth > 0 ||
                    bar.AnswerHost.VerticalOffset > 0) throw new Exception("Local Teams log missing, clipped or scrolled.");
                bar.AnswerHost.ScrollToEnd();
                bar.UpdateLayout();
                if (bar.AnswerHost.VerticalOffset <= 0) throw new Exception("Cannot scroll the Teams log.");
            }
        }
        finally { bar.Close(); }
        Console.WriteLine("Bounded Teams diagnostics, concurrent writes, log shortcuts, report privacy and clearing passed.");
    }
}
