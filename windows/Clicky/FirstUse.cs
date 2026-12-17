using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;

namespace Clicky;

public partial class Companion
{
    internal readonly TeamsTrace teamsTrace = new();

    internal static string VersionLabel => typeof(Companion).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    // A one-time hint under the real input. The field, hotkeys and tray already work.
    internal void ShowGuide()
    {
        FirstUse.Visibility = Visibility.Visible;
        UpdateGuide();
    }

    private void UpdateGuide()
    {
        string open = shortcuts.TypeKey is string ask
            ? $"Press {ask} to bring Glide back." : "Click the tray icon to bring Glide back.";
        string talk = voice.Ready
            ? VoiceKeyHint
            : voiceStatus == "Loading" ? "Voice is warming up. You can type now." : "Add a speech model to talk to Glide.";
        FirstKeys.Text = open + "\n" + talk;
        FirstSetup.Content = voice.Ready ? "Voice & language" : "Set up voice";
        FirstSetup.Visibility = voiceStatus == "Loading" ? Visibility.Collapsed : Visibility.Visible;
    }

    private void DismissGuide(object sender, RoutedEventArgs args)
    {
        FinishGuide();
        Request.Focus();
    }

    private void FinishGuide()
    {
        if (FirstUse.Visibility != Visibility.Visible) return;
        FirstUse.Visibility = Visibility.Collapsed;
        if (preferences.FirstLaunch) Apply(preferences with { FirstLaunch = false });
    }

    private void OpenModels(object sender, RoutedEventArgs args)
    {
        OpenSettings();
        ModelsTab.IsChecked = true;
        ModelsTab.Focus();
    }

    // Explicit allowlist. Do not serialize settings, user text, process names, paths or account metadata.
    internal string SessionReport()
    {
        string backend = voice.Ready && VoiceMode != "fast" ? voice.UsesCpu ? " · CPU" : " · Vulkan" : "";
        return $"Glide {VersionLabel} · Windows build {Environment.OSVersion.Version.Build} · {RuntimeInformation.ProcessArchitecture}\n" +
            $"{VoiceLabel} · {voiceStatus}{backend}\nVeya · {modelStatus}\n" +
            $"Reply voice · {(speaker.NeuralFailed ? "Check files" : speaker.NeuralReady ? "Neural" : ReplyVoicePack.Installed ? "Installed" : "Windows")}\n" +
            $"Shortcuts · {(shortcuts.TypeKey != null && shortcuts.TalkKey != null ? "Registered" : "Check settings")}\n\n" +
            teamsTrace.Describe() + "\n\n" + timings.Describe();
    }

    private void ShowReport(object sender, RoutedEventArgs args)
    {
        bool showing = ReportPanel.Visibility != Visibility.Visible;
        ReportPanel.Visibility = showing ? Visibility.Visible : Visibility.Collapsed;
        TestReport.Content = showing ? "Hide report" : "Test report";
        Problem.Text = "";
        if (showing)
        {
            ReportText.Text = SessionReport();
            ReportPanel.UpdateLayout();
            CopyReport.Focus();
            ReportPanel.BringIntoView(new Rect(0, 0, 1, Math.Min(ReportPanel.ActualHeight, PageHost.ActualHeight)));
        }
        else PageHost.ScrollToHome();
    }

    private void CopyTestReport(object sender, RoutedEventArgs args)
    {
        try
        {
            Clipboard.SetText(ReportText.Text);
            Problem.Text = "Report copied. Paste it into your feedback.";
        }
        catch (ExternalException) { Problem.Text = "The clipboard is busy. Try copying again."; }
    }
}
