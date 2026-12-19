using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Clicky;

public partial class Companion
{
    private CancellationTokenSource? install;
    private Button? recording;
    private object? originalKey;
    private string? providerQuestion;
    private string? settingsDraft;
    private string? cpuLanguage;
    private Button? previewing;
    private static string PreferredLanguage =>
        System.Globalization.CultureInfo.CurrentCulture.TwoLetterISOLanguageName is "nb" or "nn" or "no" ? "no" : "en";

    private void ToggleSettings(object sender, RoutedEventArgs args) => OpenSettings();

    internal void OpenProviderSetup()
    {
        string question = Request.Text;
        OpenSettings();
        providerQuestion = question;
        ProviderTab.IsChecked = true;
        ProviderTab.Focus();
    }

    internal void OpenSettings()
    {
        if (Settings.IsVisible) { Activate(); return; }
        // Never convert a pending message body, approval or pinned transcript into a new command.
        string? unsent = !busy && !reviewing && !reviewingSpeech && awaitingDraft == null ? Request.Text : null;
        Cancel();
        settingsDraft = unsent;
        Open();
        MainBar.Visibility = Visibility.Collapsed;
        Settings.Visibility = Visibility.Visible;
        GeneralTab.IsChecked = true;
        RestoreGeneralSettings();
        Terms.Text = preferences.Vocabulary;
        SpeechEngines.SelectedIndex = VoiceMode.StartsWith("turbo-") ? 0 : VoiceMode == "fast" ? 2 : 1;
        Languages.SelectedValue = VoiceMode == "fast" ? "en" : VoiceMode.Replace("turbo-", "");
        Spoken.IsEnabled = speaker.Available;
        TypeKey.Content = shortcuts.TypeKey ?? "Choose keys";
        TalkKey.Content = shortcuts.TalkKey ?? "Choose keys";
        RestoreVoiceMode();
        LoadProvider();
        UpdateInstalls();
        ShowApps();
        ShowNames();
        GeneralTab.Focus();
    }

    private void CloseSettings(object sender, RoutedEventArgs args)
    {
        string? question = providerQuestion;
        string? text = settingsDraft;
        HideSettings();
        Request.Focus();
        if (string.IsNullOrWhiteSpace(question))
        {
            if (!string.IsNullOrEmpty(text)) { Request.Text = text; Request.CaretIndex = text.Length; }
            return;
        }
        Request.Text = question;
        Request.CaretIndex = question.Length;
        if (preferences.HasProvider)
            OfferGateway(destination, question, [], visual: preferences.Context && preferences.ShareWindow &&
                QuestionScope.Visual(question, destination) && QuestionScope.SafeQuestion(question));
    }

    private void HideSettings()
    {
        if (Settings.Visibility != Visibility.Visible) return;
        providerQuestion = null;
        settingsDraft = null;
        if (previewing != null) speaker.Stop();
        ReportPanel.Visibility = Visibility.Collapsed;
        TestReport.Content = "Test report";
        EndRecording();
        Credential.Clear();
        Address.Clear();
        ResetImport();
        validation?.Cancel();
        CloseNames();
        StopLocalCheck();
        CancelScan();
        Settings.Visibility = Visibility.Collapsed;
        MainBar.Visibility = Visibility.Visible;
    }

    private void SelectPage(object sender, RoutedEventArgs args)
    {
        EndRecording();
        ReportPanel.Visibility = Visibility.Collapsed;
        TestReport.Content = "Test report";
        GeneralPage.Visibility = sender == GeneralTab ? Visibility.Visible : Visibility.Collapsed;
        KeysPage.Visibility = sender == KeysTab ? Visibility.Visible : Visibility.Collapsed;
        ProviderPage.Visibility = sender == ProviderTab ? Visibility.Visible : Visibility.Collapsed;
        ModelsPage.Visibility = sender == ModelsTab ? Visibility.Visible : Visibility.Collapsed;
        if (sender == ModelsTab) UpdateInstalls();
        AppsPage.Visibility = sender == AppsTab ? Visibility.Visible : Visibility.Collapsed;
        Problem.Text = "";
        PageHost.ScrollToHome();
        if (sender == AppsTab)
        {
            _ = DetectAssistantsAsync();
            UpdateMailStatus();
            if (handle != IntPtr.Zero) _ = RefreshOutlookAsync(preferences.Context && destination.Name?.ToLowerInvariant() is "outlook" or "olk");
        }
        else ResetImport();
        if (sender == ProviderTab)
        {
            LoadProvider();
            ScanProviders(sender, args);
        }
        else
        {
            validation?.Cancel();
            StopLocalCheck();
            CancelScan();
        }
    }

    private bool HandleSettingsKey(KeyEventArgs args)
    {
        if (recording != null)
        {
            Key key = args.Key == Key.System ? args.SystemKey : args.Key;
            if (key == Key.Escape) EndRecording();
            else if (Shortcuts.FromKey(key, Keyboard.Modifiers) is string binding) EndRecording(binding);
            else if (key is not (Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt))
                Problem.Text = "Try Ctrl + Alt + a letter, or Ctrl + F8.";
            return true;
        }
        if (args.Key == Key.OemComma && Keyboard.Modifiers == ModifierKeys.Control)
        {
            OpenSettings();
            return true;
        }
        if (args.Key != Key.Escape || !Settings.IsVisible) return false;
        CloseSettings(this, args);
        return true;
    }

    internal void RestoreVoiceMode() =>
        (preferences.VoiceToggle ? ToggleVoice : HoldVoice).IsChecked = true;

    private void ChangeVoiceMode(object sender, RoutedEventArgs args)
    {
        bool toggle = sender == ToggleVoice;
        if (toggle == preferences.VoiceToggle) return;
        EndRecording();
        // A session started in the previous mode must not carry on in the new one.
        EndHandsFree();
        if (!Apply(preferences with { VoiceToggle = toggle }))
        {
            RestoreVoiceMode();
            return;
        }
        Problem.Text = toggle ? "Active listening saved." : "Hold saved.";
        UpdateModels();
    }

    private void RecordKey(object sender, RoutedEventArgs args)
    {
        EndRecording();
        recording = (Button)sender;
        originalKey = recording.Content;
        recording.Content = "Press keys…";
        shortcuts.Recording = EndRecording;
        Problem.Text = "Esc cancels recording.";
    }

    private void EndRecording(string? result = null)
    {
        if (recording == null) return;
        recording.Content = result ?? originalKey;
        recording = null;
        shortcuts.Recording = null;
        Problem.Text = "";
    }

    private void SaveKeys(object sender, RoutedEventArgs args)
    {
        EndRecording();
        string type = (string)TypeKey.Content, talk = (string)TalkKey.Content;
        if (!shortcuts.TryChange(type, talk, out string error, (typeKey, talkKey) =>
            Apply(preferences with { TypeShortcut = typeKey, VoiceShortcut = talkKey })))
        {
            Problem.Text = error;
            return;
        }
        UpdateModels();
        ShortcutsChanged?.Invoke();
        Problem.Text = "Shortcuts saved.";
    }

    private void RestoreGeneralSettings()
    {
        Follow.IsChecked = preferences.Follow;
        Spoken.IsChecked = preferences.Spoken;
        ReviewVoice.IsChecked = preferences.ReviewVoice;
        ReviewVoice.Visibility = preferences.ReviewVoice ? Visibility.Visible : Visibility.Collapsed;
        EnableContext.Visibility = preferences.Context ? Visibility.Collapsed : Visibility.Visible;
    }

    private void EnableWindowContext(object sender, RoutedEventArgs args)
    {
        if (!Apply(preferences with { Context = true })) return;
        RestoreGeneralSettings();
        context.TrackForeground(true);
        StartMemory();
        ShowRecent();
        context.Observe(destination);
        SetStatus();
    }

    private void SaveFollow(object sender, RoutedEventArgs args)
    {
        bool spokenWasOn = preferences.Spoken;
        if (!Apply(preferences with { Follow = Follow.IsChecked == true, Spoken = Spoken.IsChecked == true,
            ReviewVoice = ReviewVoice.IsChecked == true }))
        {
            RestoreGeneralSettings();
            return;
        }
        pointer.Follow = preferences.Follow;
        if (!spokenWasOn && preferences.Spoken && ReplyVoicePack.Installed) _ = WarmRepliesAsync();
        SetStatus();
    }

    private bool Apply(Preferences updated)
    {
        try
        {
            updated.Save();
            ApplyPreferences(updated);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Problem.Text = "Windows could not save these settings.";
            return false;
        }
    }

    internal void ApplyPreferences(Preferences updated)
    {
        if (updated != preferences)
        {
            var old = preferences.ForQuestion();
            var next = updated.ForQuestion();
            if (!updated.Context || !updated.HasProvider || old.Client != next.Client || old.Model != next.Model ||
                old.Provider != next.Provider || old.Endpoint != next.Endpoint || old.EncryptedToken != next.EncryptedToken ||
                old.Codex != next.Codex || old.Claude != next.Claude || preferences.Client != updated.Client)
            {
                screenGrant = null;
                ClearConversation();
            }
            else if (screenGrant == preferences) screenGrant = updated;
            if (screenGrant == null) screenRoutes.Clear();
            if (!updated.RecentChat || updated.ShareWindow != preferences.ShareWindow ||
                (previous?.Visual == true && updated.AutoAsk != preferences.AutoAsk)) ClearConversation();
        }
        preferences = updated;
        UpdateSharing();
        UpdateScreenGrant();
    }

    private void Forget(object sender, RoutedEventArgs args)
    {
        commands.Forget();
        model.ClearScreenRanks();
        providerQuestion = settingsDraft = null;
        screenGrant = null;
        screenRoutes.Clear();
        UpdateScreenGrant();
        lastWorkflow = null;
        timings.Clear();
        teamsTrace.Clear();
        context.Observe(default);
        pointed = null;
        ClearConversation();
        Asked.Text = Answer.Text = "";
        ReportText.Text = ReportPanel.Visibility == Visibility.Visible ? SessionReport() : "";
        Problem.Text = "Chat, learned shortcuts, Teams log and timings cleared.";
    }

    private string VoiceMode => preferences.VoiceMode is "auto" or "fast" or "en" or "no" or "turbo-en" or "turbo-auto" or "turbo-no"
        ? preferences.VoiceMode : WhisperVoice.TurboInstalled ? "turbo-" + (cpuLanguage ?? "auto") :
        WhisperVoice.Installed ? cpuLanguage ?? "auto" : ModelInstaller.VoiceInstalled ? "fast" : "turbo-auto";
    private string SpeechLanguage => Languages.SelectedValue as string ?? "auto";
    private string Selection => SpeechEngines.SelectedIndex switch
    {
        0 => "turbo-" + SpeechLanguage,
        1 => SpeechLanguage,
        2 => "fast",
        _ => VoiceMode
    };
    private bool SpeechInstalled => Selection == "fast" ? ModelInstaller.VoiceInstalled :
        Selection.StartsWith("turbo-") ? WhisperVoice.TurboInstalled : WhisperVoice.Installed;

    private void SaveTerms(object sender, RoutedEventArgs args)
    {
        string[] words = Terms.Text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (words.Any(word => !SpeechTerms.Allowed(word)))
        {
            Problem.Text = "Use short names with letters, numbers, spaces, apostrophes, periods or hyphens.";
            return;
        }
        string terms = string.Join(", ", words.Distinct(StringComparer.OrdinalIgnoreCase));
        if (Apply(preferences with { Vocabulary = terms })) Problem.Text = "Spelling hints saved on this PC.";
    }

    private void LanguageChanged(object sender, SelectionChangedEventArgs args)
    {
        InstallStatus.Text = "";
        UpdateInstalls();
    }

    private void UpdateSpeakerMemory() =>
        ClearSpeakerNames.Visibility = SpeakerMemory.Local.HasFile ? Visibility.Visible : Visibility.Collapsed;

    private async void ForgetSpeakerNames(object sender, RoutedEventArgs args)
    {
        ClearSpeakerNames.IsEnabled = false;
        bool cleared = await Task.Run(SpeakerMemory.Local.Clear);
        if (disposed) return;
        ClearSpeakerNames.IsEnabled = true;
        UpdateSpeakerMemory();
        if (install == null) SpeakerInfo.Text = cleared ? "Speaker names forgotten." : "Couldn’t clear speaker names. Try again.";
    }

    internal static string MeetingInstallAction(bool turbo, bool speakers, bool repair)
    {
        if (repair) return "Repair";
        if (turbo && speakers) return "Installed";
        int size = (turbo ? 0 : WhisperVoice.TurboDownloadSizeMB) + (speakers ? 0 : 156);
        return size >= 1000 ? FormattableString.Invariant($"Install · {size / 1000d:F2} GB") : $"Install · {size} MB";
    }

    private string? meetingInstallStatus;

    private void UpdateInstalls()
    {
        bool changing = Selection != VoiceMode;
        bool turbo = Selection.StartsWith("turbo-");
        if (Selection == "fast") Languages.SelectedValue = "en";
        VocabularyEditor.Visibility = Selection == "fast" ? Visibility.Collapsed : Visibility.Visible;
        string voiceDescription = Selection switch
        {
            "auto" or "turbo-auto" when voice.UsesCpu && SpeechInstalled =>
                "Auto can take several seconds on this CPU. Choose English or Norwegian for faster replies with the same model.",
            "auto" or "turbo-auto" => "Glide listens for your language on each request. Choose one language for faster recognition.",
            "no" or "turbo-no" => "Norwegian dictation and basic Norwegian commands.",
            "fast" => "Fast English recognition for short commands.",
            "turbo-en" => "Larger model for English names and dictation.",
            _ => "Smaller download for English dictation."
        };
        VoiceInfo.Text = voiceDescription + (changing ? " Currently using " + VoiceLabel + "." : "");
        Update(VoiceInstall, changing ? "Use" : voiceStatus, SpeechInstalled, Selection == "fast" ? 41 :
            turbo ? WhisperVoice.TurboDownloadSizeMB : WhisperVoice.DownloadSizeMB);
        VeyaInfo.Text = modelStatus is "Check files" or "Unavailable" && ModelInstaller.VeyaDirectory == ModelInstaller.BundledVeya
            ? "The included model couldn’t load. Run Glide Setup again." :
            ModelInstaller.VeyaInstalled ? "Laya matches commands on this PC." : ModelInstaller.VeyaInstallDescription;
        if (!changing && voiceStatus == "Try Vosk")
            VoiceInfo.Text = "This processor can’t run Whisper. Choose Vosk for English voice commands.";
        Update(VeyaInstall, modelStatus, ModelInstaller.VeyaInstalled, 0);
        bool gettingSpeakers = install != null && installing == SpeakerInstall;
        UpdateSpeakerMemory();
        string action = MeetingInstallAction(WhisperVoice.TurboInstalled, SpeakerPack.Installed, SpeakerPack.NeedsRepair);
        bool ready = action == "Installed";
        SpeakerInstall.Content = gettingSpeakers ? "Cancel" : action;
        SpeakerInstall.Style = (Style)FindResource(ready || gettingSpeakers ? "Secondary" : "Primary");
        SpeakerInstall.IsEnabled = gettingSpeakers || (install == null && !ready);
        SpeakerInfo.Text = meetingInstallStatus ?? (ready ? "Ready · Say “Record my meeting”" : "Speaker names in local transcripts");
        bool installed = ReplyVoicePack.Installed;
        bool downloading = install != null && installing == ReplyInstall;
        ReplyInstall.Content = downloading ? "Cancel" : speaker.NeuralFailed ? "Repair" : installed ? "Installed" : "Get 149 MB";
        ReplyInstall.IsEnabled = downloading || (install == null && (!installed || speaker.NeuralFailed));
        ReplyInfo.Text = downloading ? "Downloading voices to this PC…" : speaker.NeuralFailed ?
            "The voice pack couldn’t load. Repair it to use neural voices." : installed ?
            "Talesyntese for Norwegian · Alba for English. Both run on this PC." :
            "Get local neural voices for Norwegian and English. Until then, Glide uses a matching Windows voice if available.";
        ReplySamples.Visibility = installed && !downloading && !speaker.NeuralFailed ? Visibility.Visible : Visibility.Collapsed;
        if (!ModelInstaller.VeyaInstalled && install == null && modelStatus is not ("Loading" or "Ready"))
        {
            VeyaInstall.Content = ModelInstaller.VeyaInstallAction;
            VeyaInstall.IsEnabled = ModelInstaller.CanInstallVeya;
        }
        SpeechEngines.IsEnabled = install == null && voiceStatus != "Loading";
        Languages.IsEnabled = SpeechEngines.IsEnabled && Selection != "fast";

        void Update(Button button, string status, bool installed, int size)
        {
            bool running = install != null && button == installing;
            button.Content = running ? "Cancel" : status is "Ready" or "Loading" ? status :
                installed ? status == "Use" ? "Use" : "Retry" : size == 0 ? "Download" : $"Get {size} MB";
            button.IsEnabled = running || (install == null && status is not ("Ready" or "Loading"));
        }
    }

    private Button? installing;

    private async Task WarmRepliesAsync()
    {
        string language = VoiceMode.EndsWith("no") ? "no" : VoiceMode.EndsWith("en") ? "en" : PreferredLanguage;
        if (await speaker.WarmAsync(language, default) && !disposed && preferences.Spoken)
            await speaker.WarmAsync(language == "no" ? "en" : "no", default);
        if (!disposed) UpdateInstalls();
    }

    private async void PreviewReply(object sender, RoutedEventArgs args)
    {
        if (previewing != null) { speaker.Stop(); return; }
        var button = (Button)sender;
        string language = (string)button.Tag;
        object label = button.Content;
        previewing = button;
        button.Content = "Stop";
        try
        {
            await speaker.SpeakAsync(language == "no" ? "Hei! Hva kan jeg hjelpe deg med i dag?" :
                "Hello! What can I help you with today?", language, active.Token, () => { });
        }
        catch (Exception) { InstallStatus.Text = "I couldn’t play the sample. Check your audio output."; }
        finally
        {
            button.Content = label;
            previewing = null;
            if (!disposed) UpdateInstalls();
        }
    }

    private async void Install(object sender, RoutedEventArgs args)
    {
        if (install != null) { install.Cancel(); return; }
        bool speech = sender == VoiceInstall;
        bool meeting = sender == SpeakerInstall;
        string mode = Selection;
        installing = (Button)sender;
        using var job = new CancellationTokenSource();
        install = job;
        if (meeting) meetingInstallStatus = "Checking meeting models…";
        InstallStatus.Text = "";
        UpdateInstalls();
        void Status(string message)
        {
            if (meeting) SpeakerInfo.Text = meetingInstallStatus = message;
            else InstallStatus.Text = message;
        }
        try
        {
            var progress = new Progress<string>(message =>
            {
                if (install == job && (!meeting || message != "Installed")) Status(message);
            });
            if (meeting)
            {
                // Turbo is shared with dictation. Keep an implicitly selected Small or Vosk unchanged.
                if (!WhisperVoice.TurboInstalled && preferences.VoiceMode == null && !VoiceMode.StartsWith("turbo-") &&
                    !Apply(preferences with { VoiceMode = VoiceMode }))
                {
                    Status("Couldn’t keep your dictation setting. Try again.");
                    return;
                }
                await WhisperVoice.InstallAsync(progress, job.Token, turbo: true);
                job.Token.ThrowIfCancellationRequested();
                await SpeakerPack.InstallAsync(progress, job.Token);
                meetingInstallStatus = null;
                return;
            }
            if (sender == ReplyInstall)
            {
                await ReplyVoicePack.InstallAsync(progress, job.Token);
                InstallStatus.Text = "Checking voices…";
                bool ready = await speaker.WarmAsync(PreferredLanguage, job.Token);
                if (ready && preferences.Spoken) ready = await speaker.WarmAsync(PreferredLanguage == "no" ? "en" : "no", job.Token);
                InstallStatus.Text = ready ? "Voices ready." : "Couldn’t load the voices.";
                return;
            }
            if (speech && mode != "fast")
            {
                if (!SpeechInstalled || !voice.Ready) await WhisperVoice.InstallAsync(progress, job.Token,
                    turbo: mode.StartsWith("turbo-"));
            }
            else if (!speech || !SpeechInstalled) await ModelInstaller.InstallAsync(speech, progress, job.Token);
            job.Token.ThrowIfCancellationRequested();
            InstallStatus.Text = "Loading…";
            if (speech)
            {
                await voice.WarmAsync(mode);
                job.Token.ThrowIfCancellationRequested();
                if (!Apply(preferences with { VoiceMode = mode })) return;
                voiceStatus = "Ready";
                UpdateModels();
            }
            else await LoadAsync(false);
            InstallStatus.Text = (speech ? voice.Ready : model.Ready) ? "Ready to use." : "The installed model couldn’t load.";
        }
        catch (OperationCanceledException) { Status("Download cancelled."); }
        catch (Exception error) { Status(error.Message); }
        finally
        {
            if (speech && !disposed && (VoiceMode != mode || !voice.Ready)) await LoadAsync(true);
            install = null;
            installing = null;
            if (!disposed) UpdateInstalls();
            if (meeting && !disposed && WhisperVoice.TurboInstalled && VoiceMode.StartsWith("turbo-") &&
                !voice.Ready && voiceStatus == "Setup required") await LoadAsync(true);
        }
    }
}
