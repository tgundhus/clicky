using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Clicky;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--reply-engine"]) return ReplyEngine.Run();
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        application.Startup += async (_, _) =>
        {
            try
            {
                if (args is ["--plan-window"])
                {
                    LiveEverydayChecks.ShowPlanWindow();
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--check-loopback"])
                {
                    await Task.Run(MeetingCaptureChecks.CheckLoopbackAsync);
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--meeting-fixture", var pack, var audio])
                {
                    await MeetingChecks.CheckAudioAsync(pack, audio);
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--check-meetings", var renders])
                {
                    await MeetingChecks.RunAsync(renders);
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--check-tray", var folder])
                {
                    TrayChecks.Run(folder);
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--check-roles"])
                {
                    await AppRoleChecks.RunAsync();
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--live-form"] or ["--live-form", _])
                {
                    await TextEntryChecks.LiveAsync(args.Length == 2 ? args[1] : null);
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--live-mail", var mailProvider, var mailTo, var mailBody])
                {
                    await TextEntryChecks.LiveMailAsync(mailProvider, mailTo, mailBody);
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--live-sums"] or ["--live-note"] or ["--live-question", _] or ["--live-plan", _])
                {
                    if (args[0] == "--live-sums") await LiveEverydayChecks.SumsAsync();
                    else if (args[0] == "--live-plan" && args[1] == "switch") await LiveEverydayChecks.SwitchAsync();
                    else if (args[0] == "--live-plan") await LiveEverydayChecks.PlanAsync(args[1]);
                    else if (args[0] == "--live-note") await LiveEverydayChecks.NoteAsync();
                    else if (args[1].StartsWith("prompt:", StringComparison.Ordinal)) await LiveEverydayChecks.PromptAsync(args[1][7..]);
                    else if (args[1].StartsWith("switch:", StringComparison.Ordinal)) await LiveEverydayChecks.SwitchesAsync(args[1][7..]);
                    else if (args[1] == "monitor") await LiveEverydayChecks.MonitorAsync();
                    else if (args[1].StartsWith("app:", StringComparison.Ordinal)) await LiveEverydayChecks.AppAsync(args[1][4..]);
                    else if (args[1].StartsWith("sources:", StringComparison.Ordinal)) await LiveEverydayChecks.SourcesAsync(args[1][8..]);
                    else await LiveEverydayChecks.QuestionAsync(args[1]);
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--replay-session"])
                {
                    Console.WriteLine(await NaturalSpeechChecks.ReplaySessionAsync(print: true));
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--check-natural-speech", ..])
                {
                    await NaturalSpeechChecks.RunAsync(print: args.Length > 1);
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--check-model-plan"])
                {
                    await ModelPlanChecks.RunAsync();
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--check-mail-plan"])
                {
                    await OutlookWindowChecks.RunAsync();
                    await MailPlanChecks.RunAsync();
                    await TodayAgendaChecks.RunAsync();
                    await CapabilityRankerChecks.RunAsync();
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--check-active-listening"])
                {
                    await SpeechEndpointChecks.RunAsync();
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--live-outlook-view", "mail" or "calendar" or "today" or "probe" or "journey" or "handoff"])
                {
                    await LiveOutlookChecks.RunAsync(args[1]);
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--check-battle-chat", var name])
                {
                    await BattleChatChecks.CheckLiveAsync(name);
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--check-game-version"])
                {
                    await AppEvidenceChecks.CheckLiveGameAsync();
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--check-questions"])
                {
                    ChatIntentChecks.Run();
                    await BattleChatChecks.RunAsync();
                    await AppEvidenceChecks.RunAsync();
                    await QuestionCaptureChecks.RunAsync();
                    await QuestionFlowChecks.RunAsync();
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--screen-target"])
                {
                    LiveScreenChecks.ShowTarget(application);
                    return;
                }
                if (args is ["--diagnose-teams"])
                {
                    await LiveTeamsChecks.DiagnoseAsync();
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--live-teams"])
                {
                    await LiveTeamsChecks.RunAsync();
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--live-screen-local"])
                {
                    await LiveScreenChecks.RunAsync(null);
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--live-mattermost-veya"])
                {
                    await LiveMattermostPlanChecks.RunAsync(null);
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--live-screen" or "--live-mattermost", var endpoint, var model])
                {
                    var provider = new Preferences(Client: "server", LocalEndpoint: endpoint, LocalModel: model);
                    if (args[0] == "--live-screen") await LiveScreenChecks.RunAsync(provider);
                    else await LiveMattermostPlanChecks.RunAsync(provider);
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--check-motion"])
                {
                    CheckMotion();
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--check-screen"])
                {
                    await CheckScreenAsync();
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--workflow-target"])
                {
                    LiveWorkflowChecks.ShowTarget(application);
                    return;
                }
                if (args is ["--check-workflows"])
                {
                    await CheckWorkflowsAsync();
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--live-browser"] or ["--live-journey"] or ["--live-workflows"] or ["--live-workflows", _])
                {
                    if (args[0] != "--live-workflows") await LiveBrowserChecks.RunAsync(args[0] == "--live-journey");
                    else await LiveWorkflowChecks.RunAsync(args.Length == 2 ? args[1] : "both");
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--speech-hear", var hearMode, _, ..])
                {
                    await SpeechBenchmark.HearAsync(hearMode, args[2..]);
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--speech-benchmark", var mode])
                {
                    await SpeechBenchmark.RunAsync(mode);
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--bilingual-benchmark"])
                {
                    await ReplyChecks.BenchmarkAsync();
                    application.Shutdown(0);
                    return;
                }
                if (args is ["--check-replies"])
                {
                    await ReplyChecks.CheckPackAsync();
                    application.Shutdown(0);
                    return;
                }
                await CheckCommands();
                await ReplyLanguageChecks.RunAsync();
                await ReplyVoicePackChecks.RunAsync();
                ReplyChecks.Run();
                CheckSession();
                CheckMotion();
                await FirstUseChecks.RunAsync();
                await BundledVoiceChecks.RunAsync();
                await CommandJourneyChecks.RunAsync();
                await PlannerChecks.RunAsync();
                ChatIntentChecks.Run();
                await BattleChatChecks.RunAsync();
                await AppEvidenceChecks.RunAsync();
                await QuestionCaptureChecks.RunAsync();
                await QuestionFlowChecks.RunAsync();
                await ProviderChecks.RunAsync();
                LocalModelChecks.Run();
                await ExecutableChecks.RunAsync();
                await ClientChecks.RunAsync();
                await BaselineChecks.RunAsync();
                await ContextChecks.RunAsync();
                await ContextLatencyChecks.RunAsync();
                await NameMemoryChecks.RunAsync();
                MattermostChecks.Run();
                await MattermostChecks.CheckConversationAsync();
                await TurnChecks.RunAsync();
                await CheckWorkflowsAsync();
                await ExecutorChecks.RunAsync();
                await DesktopChecks.RunAsync();
                await ShortcutChecks.RunAsync();
                await SpeechEndpointChecks.RunAsync();
                await MeetingChecks.RunAsync(args is ["--render", var pictures] ? pictures : null);
                TrayChecks.Run(args is ["--render", var destination] ? destination : null);
                await InstallerChecks.RunAsync();
                await AppCatalogChecks.RunAsync();
                await AppRoleChecks.RunAsync();
                await MailboxChecks.RunAsync();
                OutlookProfileChecks.Run();
                MailRecognitionChecks.Run();
                MailDefaultsChecks.Run();
                await OutlookWindowChecks.RunAsync();
                await MailPlanChecks.RunAsync();
                await TodayAgendaChecks.RunAsync();
                await MailCacheChecks.RunAsync();
                if (args.Length == 2 && args[0] == "--render") await Render(args[1]);
                await VoiceChecks.RunAsync();
                await ModelChecks.RunAsync();
                Console.WriteLine("Glide checks passed.");
                application.Shutdown(0);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                application.Shutdown(1);
            }
        };
        return application.Run();
    }

    private static void CheckMotion()
    {
        PointerMotionChecks.Run();
        PanelDragChecks.Run();
    }

    private static async Task CheckScreenAsync()
    {
        await LocalPhraseChecks.RunAsync();
        IntentLanguageChecks.Run();
        await IntentLanguageChecks.CheckLiteralAsync();
        await AppUsageChecks.RunAsync();
        TeamsRequestChecks.Run();
        await TeamsRequestChecks.CheckPlacementAsync();
        CheckMessagePolicy();
        TeamsTraceChecks.Run();
        RecentActivityChecks.Run();
        await RecentMemoryChecks.RunAsync();
        await MemoryIntegrationChecks.RunAsync();
        await ScreenRouteMemoryChecks.RunAsync();
        await ScreenReaderChecks.RunAsync();
        await ScreenTransportChecks.RunAsync();
        await ScreenPlanChecks.RunAsync();
        await ScreenPanelChecks.RunAsync();
    }

    private static void CheckMessagePolicy()
    {
        foreach (var (name, expected) in new[] { ("ms-teams", "Teams"), ("Microsoft Teams", "Teams"),
            ("matter most", "Mattermost"), ("Slack", "Slack"), ("olk", "Email"), ("e-post", "Email"),
            ("Gmail", "Gmail"), ("Battle.net", "Battle.net") })
            if (MessagePolicy.Channel(name) != expected) throw new Exception("Unknown messaging channel.");
        if (MessagePolicy.Channel("Teams Backup") != null || MessagePolicy.Decide(false) != MessageAction.Draft ||
            MessagePolicy.Decide(true) != MessageAction.Send || MessagePolicy.Decide(true, false) != MessageAction.Review ||
            MessagePolicy.Decide(true, review: true) != MessageAction.Review ||
            MessagePolicy.MailBody("Can you send an email to person@example.org: Are you coming?") != "Are you coming?" ||
            MessagePolicy.MailBody("Send en e-post til Liv: Hei!") != "Hei!" ||
            MessagePolicy.MailBody("Send to @person: Hi") != null || MessagePolicy.MailBody("Open my email") != null)
            throw new Exception("Conflicting channel, message wording or send decision.");
    }

    private static async Task CheckWorkflowsAsync()
    {
        await CheckScreenAsync();
        WorkflowPlanChecks.Run();
        await ModelPlanChecks.RunAsync();
        SpokenRequestChecks.Run();
        TextEntryChecks.Run();
        await NaturalSpeechChecks.RunAsync();
        ProgressTrackChecks.Run();
        await WorkflowAppChecks.RunAsync();
        await BrowserEvidenceChecks.RunAsync();
        await ControlEvidenceChecks.RunAsync();
        await WorkflowRunChecks.RunAsync();
        await WorkflowSteeringChecks.RunAsync();
        await AppSearchChecks.RunAsync();
        await VisualLocatorChecks.RunAsync();
        Console.WriteLine("Workflow planning, foreground binding, screen evidence and interruption checks passed.");
    }

    private static void CheckSession()
    {
        var timings = new SessionTimings();
        timings.RecordPlacement(false);
        if (!timings.Describe().Contains("0 verified · 1 unverified")) throw new Exception("Missing uncertain write.");
        for (int i = 1; i <= 68; i++) timings.Add(SessionTimings.Stage.Draft, i);
        string summary = timings.Describe();
        if (!summary.Contains("Verified auto draft (64)") || !summary.Contains("/ 65 ms"))
            throw new Exception("The local performance window was not bounded.");
        timings.Clear();
        if (timings.Describe().Contains("Draft", StringComparison.OrdinalIgnoreCase))
            throw new Exception("A cleared measurement survived.");
        var path = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N") + ".json");
        try
        {
            if (Preferences.Read(path) is not { AutoDraft: true, RememberAccounts: false, FirstLaunch: true, AutoAsk: true, ShareWindow: true })
                throw new Exception("A fresh profile did not use the expected privacy defaults.");
            File.WriteAllText(path, "{\"RememberAccounts\":true,\"AutoDraft\":false}");
            if (Preferences.Read(path) is not { AutoDraft: false, RememberAccounts: true, FirstLaunch: false, AutoAsk: true, ShareWindow: true })
                throw new Exception("Existing preferences were not preserved.");
            File.WriteAllText(path, "{\"AutoAsk\":false,\"ShareWindow\":false}");
            if (Preferences.Read(path) is not { AutoAsk: false, ShareWindow: false, Context: true })
                throw new Exception("A saved choice to disable sharing was ignored.");
            File.WriteAllText(path, "{\"VoiceMode\":\"en\"}");
            if (Preferences.Read(path) is not { VoiceMode: "en", RememberAccounts: false })
                throw new Exception("Upgrading an older profile opted it into address storage.");
            foreach (string invalid in new[] { "null", "{broken", "{\"Mail\":[null]}", "{\"Favorites\":[{}]}",
                "{\"Vocabulary\":null}", "{\"Codex\":{\"Path\":null}}" })
            {
                File.WriteAllText(path, invalid);
                if (Preferences.Read(path) is not { Context: false, RememberAccounts: false, AutoDraft: false, ReviewVoice: true, AutoAsk: false, ShareWindow: false })
                    throw new Exception("A failed preference read re-enabled background behavior.");
            }
        }
        finally { File.Delete(path); }
    }

    private static async Task CheckCommands()
    {
        int calls = 0;
        var commands = new Commands((text, token) =>
        {
            calls++;
            return Task.FromResult<string?>(text == "something new" ? null : "zoom_out");
        });
        async Task Expect(string text, Route expected, string? detail = null, string app = "chrome")
        {
            var result = await commands.DecideAsync(text, app, default);
            if (result.Route != expected || detail != null && result.Detail != detail)
                throw new Exception($"{text} returned {result}");
        }

        foreach (var command in Commands.Labels)
            await Expect(command.Value, Route.Local, command.Key);
        await Expect("Please   next tab!", Route.Local, "next_tab");
        await Expect("open calculator", Route.Open, "calculator");
        await Expect("open vg.no in my browser", Route.Website, "https://vg.no/");
        await Expect("Open VG dot no", Route.Website, "https://vg.no/");
        await Expect("Kan du åpne vg punktum no i nettleseren min?", Route.Website, "https://vg.no/");
        await Expect("Ikke åpne kalkulator", Route.Hold);
        await Expect("Pek på Nedlastinger", Route.Point, "nedlastinger");
        if (!Commands.DirectNavigation(new(Route.ConfirmClick, "downloads"), "Downloads") ||
            Commands.DirectNavigation(new(Route.Point, "downloads"), "Downloads") ||
            Commands.DirectNavigation(new(Route.ConfirmClick, "down"), "Downloads") ||
            Commands.DirectNavigation(new(Route.ConfirmClick, "send"), "Send") ||
            Commands.DirectNavigation(new(Route.Suggest, "settings"), "Settings"))
            throw new Exception("Only an exact request for a safe navigational control may run directly.");
        await Expect(Commands.SpokenRequest("Openvg.no in my browser."), Route.Website, "https://vg.no/");
        if (Commands.SpokenRequest("OpenAI.com") != "OpenAI.com" ||
            Commands.SpokenRequest("Open matter most.") != "Open Mattermost" ||
            !Companion.AsksAboutWindow("What can I do here?"))
            throw new Exception("Speech normalization or context request changed.");
        await Expect("Could you visit https://example.com/SomePath in my default browser?", Route.Website, "https://example.com/SomePath");
        await Expect("don't open vg.no in my browser", Route.Hold);
        await Expect("open vg.no then click send", Route.Hold);
        await Expect("open file:///C:/bad.exe", Route.Hold);
        await Expect("open https://vg.no@bad.example", Route.Hold);
        await Expect("open javascript:alert(1)", Route.Hold);
        await Expect("point to Downloads", Route.Point, "downloads");
        await Expect("where is the Downloads button?", Route.Point, "downloads");
        await Expect("Click search", Route.ConfirmClick, "search");
        await Expect("Click it", Route.FollowUp);
        await Expect("What can I click?", Route.ListButtons);
        await Expect("What time is it?", Route.Answer);
        await Expect("What can you do?", Route.Answer);
        await Expect("How does gravity work?", Route.Unknown);
        await Expect("Do not share this password", Route.Hold);
        string testEndpoint = "https://gateway.example/v1/chat/completions";
        var protectedToken = Preferences.Protect("synthetic", testEndpoint);
        var profile = new Preferences(testEndpoint, "test", EncryptedToken: protectedToken);
        if (profile.ReadToken() != "synthetic" || protectedToken.Contains("synthetic"))
            throw new Exception("Failed to store and recover the gateway credential.");
        try
        {
            (profile with { Endpoint = "https://changed.example" }).ReadToken();
            throw new Exception("Gateway credentials were reused for a different host.");
        }
        catch (InvalidOperationException) { }
        foreach (string request in new[] { "Don't scroll down", "scroll down and click", "Next tab then close it",
                     "send this password", "never go back", "do not zoom in", "click this" })
            await Expect(request, Route.Hold);
        await Expect("Put the cursor in the people search box", Route.Clarify, app: "Mattermost");
        if (calls != 0) throw new Exception("A known, native or blocked request reached browser inference.");
        await Expect("make this tinier", Route.Suggest, "zoom_out");
        await Expect("something new", Route.Unknown);
        commands.Remember("chrome", "make this tinier", "zoom_out");
        await Expect("make this tinier", Route.Local, "zoom_out");
        await Expect("make this tinier", Route.Suggest, "zoom_out", "firefox");
        commands.Forget();
        await Expect("make this tinier", Route.Suggest);
        var cancelled = new CancellationTokenSource();
        var pending = new Commands((_, _) => { cancelled.Cancel(); return Task.FromResult<string?>(null); });
        try
        {
            await pending.DecideAsync("new task", "chrome", cancelled.Token);
            throw new Exception("Cancelled work reached fallback.");
        }
        catch (OperationCanceledException) { }

        var timings = new double[10_000];
        for (int index = 0; index < timings.Length; index++)
        {
            long start = Stopwatch.GetTimestamp();
            await commands.DecideAsync(index % 2 == 0 ? "Scroll down" : "Next tab", "chrome", default);
            timings[index] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        Array.Sort(timings);
        Console.WriteLine($"Known command routing median {timings[5000]:F4} / p95 {timings[9499]:F4} ms.");
    }

    private static async Task Render(string directory)
    {
        Directory.CreateDirectory(directory);
        using var panel = new Companion(new Preferences(Spoken: false, RememberAccounts: false),
            new Shortcuts((_, _, _) => true, _ => { }, "", "")) { ShowActivated = false, Left = -5000, Top = -5000 };
        panel.Show();
        panel.Talk.IsEnabled = true;
        await Save("bar");
        panel.ShowGuide();
        await Save("first-run");
        panel.FirstDone.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        panel.ContextName.Text = "Mattermost";
        panel.ContextButton.Visibility = Visibility.Visible;
        await Save("context");
        panel.SetStepPlan(["Check website domain", "Open Notepad", "Write in Notepad"]);
        panel.ShowStep(1, 3, "Open Notepad");
        panel.ContextButton.Visibility = Visibility.Collapsed;
        panel.Talk.Visibility = Visibility.Collapsed;
        panel.Stop.Visibility = Visibility.Visible;
        await Save("workflow");
        panel.StepTrack.Visibility = Visibility.Collapsed;
        panel.Talk.Visibility = Visibility.Visible;
        panel.Stop.Visibility = Visibility.Collapsed;
        panel.Hint.Text = "Ask Glide";
        panel.ContextButton.Visibility = Visibility.Collapsed;
        panel.Response.Visibility = Visibility.Visible;
        panel.Asked.Visibility = Visibility.Visible;
        panel.Asked.Text = "What can I click?";
        panel.Answer.Text = "I found Search, Downloads and Settings. Say “point to” and a button name.";
        await Save("reply");
        panel.Response.Visibility = Visibility.Collapsed;
        panel.MainBar.Visibility = Visibility.Collapsed;
        panel.Settings.Visibility = Visibility.Visible;
        panel.GeneralTab.IsChecked = true;
        panel.Follow.IsChecked = true;
        panel.Spoken.IsChecked = true;
        panel.SpeechEngines.SelectedIndex = 0;
        panel.Languages.SelectedValue = "auto";
        panel.Models.Text = "Whisper English  ·  Ready      Veya  ·  Ready";
        await Save("settings");
        panel.TestReport.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        await Save("report");
        panel.KeysTab.IsChecked = true;
        panel.RestoreVoiceMode();
        await Save("keys");
        panel.ApplyPreferences(new Preferences(Spoken: false, VoiceToggle: true));
        panel.RestoreVoiceMode();
        await Save("keys-toggle");
        panel.ApplyPreferences(new Preferences(Spoken: false));
        panel.RestoreVoiceMode();
        panel.ProviderTab.IsChecked = true;
        await panel.ScanTask;
        Console.WriteLine($"Client detection · {panel.CodexState.Text} / {panel.ClaudeState.Text}");
        await Save("ai");
        panel.ApplyPreferences(new Preferences(Spoken: false, Client: ClientProvider.Codex));
        panel.PageHost.ScrollToEnd();
        await Save("sharing");
        panel.PageHost.ScrollToHome();
        panel.ApplyPreferences(new Preferences(Spoken: false));
        panel.CodexAdvanced.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        await Save("advanced");
        panel.MoreUse.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        panel.Providers.SelectedItem = panel.Providers.Items[1];
        await Save("gateway");
        panel.UpdateLocalServers([new LocalServer("Ollama", "http://127.0.0.1:11434/v1/chat/completions", ["qwen3:8b", "gemma3:4b"])]);
        panel.ServerUse.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        await Save("local");
        panel.ServerChoices.SelectedIndex = 1;
        await Save("custom");
        panel.ModelsTab.IsChecked = true;
        await Save("models");
        panel.PageHost.ScrollToEnd();
        await Save("models-more");
        panel.AppsTab.IsChecked = true;
        panel.AppCount.Text = "99 apps found";
        panel.NameStatus.Text = "Save an app nickname or a contact’s correct spelling.";
        panel.ReviewCached.Content = "Review 3";
        panel.ReviewCached.Visibility = Visibility.Visible;
        panel.MailHint.Text = "Recent addresses help Glide recognize inbox names.";
        await Save("apps");
        panel.MailOptionsButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        await Save("mail-settings");
        panel.MailOptionsButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        panel.AssistantSetup.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        await Save("prompt");
        panel.Preview(new Baseline([new("Gmail", "work@example.com"), new("Outlook", "a.long.test.account.name@example.org")],
            [new("Mattermost", "Alex", "Alex Morgan")], 0), true);
        if (panel.AcceptSuggestions.IsEnabled || panel.Suggestions.Children.Count != 3)
            throw new Exception("Review must be opt in and include all three suggestions.");
        var suggestion = (System.Windows.Controls.CheckBox)panel.Suggestions.Children[0];
        var choice = (System.Windows.Controls.ComboBox)((System.Windows.Controls.DockPanel)suggestion.Content).Children[0];
        choice.SelectedIndex = 1;
        if (suggestion.Tag is not MailShortcut { Provider: "Outlook" } || suggestion.IsChecked == true)
            throw new Exception("Changing a provider must preserve the review choice.");
        choice.SelectedIndex = 0;
        suggestion.IsChecked = true;
        suggestion.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.CheckBox.ClickEvent));
        if (!panel.AcceptSuggestions.IsEnabled || !Equals(panel.AcceptSuggestions.Content, "Save selected (1)"))
            throw new Exception("Preview selection count was wrong.");
        await Save("review");
        panel.ImportPage.Visibility = Visibility.Collapsed;
        panel.AppOverview.Visibility = Visibility.Visible;
        panel.NameEditor.Visibility = Visibility.Visible;
        panel.Heard.Text = "Alex";
        panel.Correct.Text = "Alex Morgan";
        await Save("names");
        panel.Hide();

        async Task Save(string name)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            panel.UpdateLayout();
            var image = new RenderTargetBitmap((int)panel.ActualWidth * 2, (int)panel.ActualHeight * 2, 192, 192, PixelFormats.Pbgra32);
            image.Render((Visual)panel.Content);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var output = File.Create(Path.Combine(directory, name + ".png"));
            encoder.Save(output);
        }
    }
}
