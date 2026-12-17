using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Clicky;

internal static class ScreenPanelChecks
{
    private static readonly Destination Studio = new(719234, 581037, "Studio");
    private const string Goal = "Focus the Harvest filter";

    private sealed class Surface : IScreenSurface
    {
        private ScreenNode field = new("Harvest filter", "field", "42.374916", new Rect(45, 65, 140, 20), "ready", "focus");
        internal int Dispatches;

        public Destination Foreground() => Studio;
        public Task<ScreenNode[]> ReadAsync(Destination target, CancellationToken token) =>
            Task.FromResult<ScreenNode[]>([field]);

        public Task NavigateAsync(Destination target, ScreenNode control, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (target != Studio || control != field || ++Dispatches != 1)
                throw new Exception("The panel dispatched an unexpected control.");
            field = field with { State = "focused", Operation = null };
            return Task.CompletedTask;
        }
    }

    internal static async Task RunAsync()
    {
        foreach (string prefix in new[] { "Plan:", "Plan on screen", "planlegg:", "Planlegg på skjermen" })
            if (Companion.PlanRequest($"{prefix}   {Goal}  ") != Goal || Companion.PlanRequest(prefix + "  ") != null)
                throw new Exception("The screen request prefix did not isolate a nonempty task.");
        if (Companion.PlanRequest("How do I plan on screen?") != null)
            throw new Exception("A question was mistaken for a screen request.");

        var local = new Preferences(Spoken: false, Client: "server", LocalModel: "fixture-model",
            LocalEndpoint: "http://127.0.0.1:8080/v1/chat/completions");
        using var panel = new Companion(local, new Shortcuts((_, _, _) => true, _ => { }, "", ""))
        {
            ShowActivated = false, ShowInTaskbar = false, Topmost = false, Opacity = 0, Left = -20000, Top = -20000
        };
        Button[] Options() => panel.Options.Children.OfType<Button>().ToArray();
        Button Option(string label) => Options().Single(button => Equals(button.Content, label));
        static void Invoke(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        void Grant()
        {
            if (!panel.AutoPlan.IsEnabled || panel.AutoPlan.IsChecked == true)
                throw new Exception("Automatic sharing must start off for each new provider.");
            panel.AutoPlan.IsChecked = true;
            Invoke(panel.AutoPlan);
            if (panel.AutoPlan.IsChecked != true) throw new Exception("The planning opt-in did not stick.");
        }

        panel.Show();
        try
        {
            panel.ApplyPreferences(local with { Context = false });
            if (panel.AutoPlan.IsEnabled || panel.OfferScreenTask(Studio, Goal) ||
                !panel.OfferScreenTask(Studio, Goal, requested: true) || Options().Length != 0)
                throw new Exception("Window recognition was disabled and the panel offered screen sharing.");
            panel.ApplyPreferences(local with { Client = "off" });
            if (panel.AutoPlan.IsEnabled || !panel.OfferScreenTask(Studio, Goal, requested: true) ||
                !Options().Select(button => button.Content).SequenceEqual(["Choose provider", "Cancel"]))
                throw new Exception("The panel did not offer setup for an explicit task without a provider.");
            Invoke(Option("Cancel"));

            panel.ApplyPreferences(local);
            foreach (var setting in new[] { panel.AutoAsk, panel.RecentChat, panel.ShareWindow, panel.AutoPlan })
                if (setting.ToolTip is not ToolTip || ToolTipService.GetShowsToolTipOnKeyboardFocus(setting) != true ||
                    !ToolTipService.GetShowOnDisabled(setting) || string.IsNullOrWhiteSpace(AutomationProperties.GetHelpText(setting)))
                    throw new Exception($"Missing accessible provider hint for {setting.Name}.");
            if (ReferenceEquals(panel.RecentChat.ToolTip, panel.AutoPlan.ToolTip) ||
                !AutomationProperties.GetHelpText(panel.RecentChat).Contains("10 exchanges"))
                throw new Exception("Provider tooltips need individual owners and chat scope.");
            if (panel.OfferScreenTask(Studio, "How do I focus the Harvest filter?") ||
                panel.OfferScreenTask(Studio, "Show the password field") || Options().Length != 0)
                throw new Exception("An ordinary question or sensitive request entered screen planning.");
            panel.Request.Text = Goal;
            if (!panel.OfferScreenTask(Studio, Goal) || !panel.Answer.Text.Contains(Goal) ||
                !panel.Answer.Text.Contains(local.LocalModel) || !panel.Answer.Text.Contains(Studio.Name) ||
                !Options().Select(button => button.Content).SequenceEqual(["Plan & run", "Ask only", "Cancel"]))
                throw new Exception("Missing task, recipient, app or sharing choice in the initial review.");
            Invoke(Option("Ask only"));
            if (!panel.Answer.Text.Contains(Goal) || !panel.Answer.Text.Contains(local.LocalModel) ||
                panel.Answer.Text.Contains(Studio.Name) || !Equals(Options().First().Content, "Send only this") ||
                Options().Any(button => Equals(button.Content, "Plan on screen")))
                throw new Exception("Ask only did not switch to a separate text-only preview.");
            Invoke(Option("Cancel"));

            Grant();
            panel.ApplyPreferences(local with { ReviewVoice = true });
            if (panel.AutoPlan.IsChecked != true) throw new Exception("Unrelated settings cancelled the grant.");
            panel.ApplyPreferences(local with { LocalModel = "another-model" });
            if (!AutomationProperties.GetHelpText(panel.AutoPlan).Contains("another-model"))
                throw new Exception("Stale model in sharing details.");
            Grant();
            panel.ApplyPreferences(local with { Client = ClientProvider.Claude });
            Grant();
            panel.ApplyPreferences(local);
            Grant();
            var settingsButtons = ((DockPanel)panel.TestReport.Parent).Children.OfType<Button>();
            Invoke(settingsButtons.Single(button => Equals(button.Content, "Clear session")));
            if (panel.AutoPlan.IsChecked == true || !panel.OfferScreenTask(Studio, Goal, requested: true) ||
                !Equals(Options().First().Content, "Plan & run"))
                throw new Exception("Clear session retained automatic screen sharing.");
            Invoke(Option("Cancel"));

            var surface = new Surface();
            panel.Request.Text = Goal;
            await panel.RunScreenTaskAsync(Studio, Goal, default, surface,
                (_, _, _) => Task.FromResult("""{"next":1,"final":true}"""));
            if (surface.Dispatches != 1 || panel.Request.Text.Length != 0 || panel.StepTrack.Visibility != Visibility.Collapsed ||
                Options().Length != 0 || panel.SessionReport().Contains("Harvest"))
                throw new Exception("The screen task left stale progress, a confirmation or private text in diagnostics.");
            panel.Show();
            if (!await panel.TryWorkflowAsync("What did you do?", Studio, default) ||
                !panel.Answer.Text.Contains("Focused Harvest filter"))
                throw new Exception("The verified screen change was missing from the recap.");
        }
        finally { panel.Close(); }
        Console.WriteLine("Screen planning review, text-only preview, session grants and verified recap passed.");
    }
}
