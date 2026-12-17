using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Clicky;

internal static class FirstUseChecks
{
    internal static async Task RunAsync()
    {
        var hotkeys = new Shortcuts((_, _, _) => true, _ => { }, "Ctrl + Alt + G", "Ctrl + Shift + G");
        var settings = new Preferences(Spoken: false, Context: false, RememberAccounts: false,
            Endpoint: "https://private.example.org/v1/chat/completions", Model: "private-model",
            EncryptedToken: "synthetic-token", Vocabulary: "private-vocabulary",
            Mail: [new("Gmail", "person@example.org")], VoiceMode: "turbo-no");
        using var panel = new Companion(settings, hotkeys)
        {
            Opacity = 0, ShowActivated = false, ShowInTaskbar = false, Topmost = false, Left = -20000, Top = -20000
        };
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        panel.Show();
        try
        {
            panel.ShowGuide();
            if (!panel.FirstUse.IsVisible || !panel.FirstKeys.Text.Contains("Ctrl + Alt + G"))
                throw new Exception("First launch did not show the actual registered shortcut.");
            panel.Request.Text = "Private request";
            if (panel.FirstUse.IsVisible || !panel.Go.IsVisible) throw new Exception("First launch blocked typing.");
            panel.Settings.Visibility = Visibility.Visible;
            panel.MainBar.Visibility = Visibility.Collapsed;
            panel.GeneralTab.IsChecked = true;
            Click(panel.TestReport);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var report = panel.ReportText.Text;
            if (!panel.ReportPanel.IsVisible || !report.Contains(Companion.VersionLabel) ||
                !report.Contains("Turbo Norwegian") || new[] { "private", "synthetic-token", "example.org", "person@", @"C:\" }
                    .Any(value => report.Contains(value, StringComparison.OrdinalIgnoreCase)))
                throw new Exception("Test report lacked build data or included private details.");
            Click(panel.TestReport);
            if (panel.ReportPanel.IsVisible) throw new Exception("Could not close test report.");
            panel.ModelsTab.IsChecked = true;
            if (!panel.ModelsPage.IsVisible || panel.GeneralPage.IsVisible)
                throw new Exception("Model settings were not reachable.");
            panel.UpdateLayout();
            if (!Equals(panel.ModelsTab.Content, "Downloads") || !panel.SpeakerInstall.IsVisible ||
                panel.SpeakerInstall.TranslatePoint(new Point(0, panel.SpeakerInstall.ActualHeight), panel.PageHost).Y >
                    panel.PageHost.ActualHeight || panel.SpeakerInstall.IsEnabled == (SpeakerPack.Installed && WhisperVoice.TurboInstalled))
                throw new Exception("Meeting installation must be visible immediately and available when either model is missing.");
        }
        finally { panel.Close(); }
        Console.WriteLine("First-use shortcuts, typing, settings navigation and test report privacy passed.");
    }
}
