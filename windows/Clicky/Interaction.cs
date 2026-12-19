using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Clicky;

public partial class Companion
{
    private CancellationTokenSource active = new();
    private bool spokenInput, speaking;
    private string requestLanguage = "";
    private bool reviewingSpeech;
    private Destination speechTarget;
    private string? speechWorkspace;
    private long speechReviewTime;
    private readonly DispatcherTimer activityDelay = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly VoiceReply speaker = new();
    private readonly SessionTimings timings = new();
    private QuestionThread? previous;
    private (Destination Target, string Label, long Time)? pointed;
    private bool listening, finishing, busy, reviewing;
    private readonly DispatcherTimer speechLimit = new() { Interval = TimeSpan.FromSeconds(30) };
    private const string ListeningForCommand = "Listening · pause to run";
    private static readonly TimeSpan QuietLimit = TimeSpan.FromMinutes(2);
    // Active listening: handsFree while the session runs, continuousCapture while its microphone is open,
    // stopRequested once the user has ended it and only the commands already spoken remain.
    private bool handsFree, continuousCapture, stopRequested, followUpSpeech;
    private int captureAttempt;
    private long lastSpeechTime, speechPausedAt;
    private string? spokenLanguage;
    private readonly SpokenQueue spokenQueue = new();
    private readonly DispatcherTimer followUp = new() { Interval = TimeSpan.FromMilliseconds(350) };

    private void SetBusy(bool value)
    {
        busy = value;
        if (!busy && recentDeferred) QueueRecent(recentTarget);
        activityDelay.Stop();
        ActivityStatus.Visibility = Visibility.Collapsed;
        if (busy && !listening) activityDelay.Start();
        shortcuts.ListenForStop(busy || speaking);
        Request.IsReadOnly = busy;
        ShowMicrophone();
        UpdateButtons();
        Stop.Visibility = busy || speaking ? Visibility.Visible : Visibility.Collapsed;
        Brand.Expression = listening ? Mascot.Face.Listening : speaking ? Mascot.Face.Speaking : Mascot.Face.Idle;
        if (!busy && !reviewing && !speaking) SetStatus();
    }

    private void UpdateButtons()
    {
        Go.Visibility = !busy && !reviewing && Request.Text.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
        ContextButton.Visibility = !busy && !reviewing && !speaking && awaitingDraft == null && Request.Text.Length == 0 &&
            preferences.Context && destination.Window != IntPtr.Zero ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Reset()
    {
        runningPlan = null;
        remaining = null;
        shortcuts.EndHold();
        omitWindow = false;
        WindowHint.Visibility = Visibility.Collapsed;
        StepTrack.Visibility = Visibility.Collapsed;
        recoveryMessage = null;
        FinishGuide();
        active.Cancel();
        reviewingSpeech = false;
        speechTarget = default;
        speechWorkspace = null;
        active.Dispose();
        active = new();
        speechLimit.Stop();
        Hint.Text = "Ask Glide";
        Asked.Visibility = Visibility.Collapsed;
        Asked.ToolTip = null;
        speaker.Stop();
        speaking = false;
        if (listening || finishing)
        {
            voice.Cancel();
            continuousCapture = false;
        }
        listening = finishing = reviewing = false;
        pendingTarget = null;
        Options.Children.Clear();
        HideSettings();
        Response.Visibility = Visibility.Collapsed;
        SetBusy(false);
        pointer?.Clear();
    }

    private void EndHandsFree()
    {
        handsFree = false;
        stopRequested = false;
        followUpSpeech = false;
        spokenQueue.Clear();
        followUp.Stop();
        if (continuousCapture)
        {
            continuousCapture = false;
            voice.Cancel();
        }
        ShowMicrophone();
    }

    // The microphone button stays lit for as long as Glide can hear, also while it works on a command.
    private void ShowMicrophone()
    {
        Talk.Visibility = !busy || listening || continuousCapture ? Visibility.Visible : Visibility.Collapsed;
        Talk.Background = listening || continuousCapture ? Brushes.RoyalBlue : Brushes.Transparent;
    }

    private void Cancel()
    {
        EndHandsFree();
        awaitingDraft = null;
        Reset();
        Request.Clear();
        if (IsActive) Request.Focus();
    }

    private void StopWork(object sender, RoutedEventArgs args)
    {
        if (speaking) speaker.Stop();
        else Cancel();
    }

    private void DraftChanged(object sender, TextChangedEventArgs args)
    {
        if (Hint == null) return;
        if (Request.Text.Length != 0) FinishGuide();
        Hint.Visibility = Request.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (busy) return;
        if (reviewing || speaking) Reset();
        UpdateButtons();
        if (Request.Text.Length == 0) omitWindow = false;
        ShowQuestionWindow();
        HideSettings();
        if (awaitingDraft == null) Response.Visibility = Visibility.Collapsed;
    }

    private void Note(string message)
    {
        FinishGuide();
        Reveal();
        UpdateButtons();
        ActivityStatus.Visibility = Visibility.Collapsed;
        Answer.Text = message;
        Response.Visibility = Visibility.Visible;
    }

    private void Review(string message)
    {
        reviewing = true;
        SetBusy(false);
        Note(message);
        AnswerHost.ScrollToHome();
        OptionsHost.ScrollToHome();
        Options.Children.Clear();
        SetStatus();
        if (handle != IntPtr.Zero && !IsActive && Desktop.Foreground() == destination.Window)
        {
            Activate();
            Request.Focus();
        }
    }

    private void Choice(string label, Action action, bool primary = false)
    {
        var token = active.Token;
        Button button = Option(label, () => { if (!token.IsCancellationRequested) action(); });
        if (action == Cancel && label == "Cancel") button.Tag = "Cancel";
        if (primary)
        {
            button.Style = (Style)FindResource("Primary");
            button.Margin = new Thickness(7, 8, 4, 0);
        }
        Options.Children.Add(button);
    }

    private string VoiceKeyHint => shortcuts.TalkKey is not string key ? "Click the microphone to talk." :
        preferences.VoiceToggle ? $"Press {key} and speak. Each pause runs a command. Press again to stop." : $"Hold {key} to talk.";

    // While Glide speaks or shows a choice the microphone is closed, so the voice key starts over instead of stopping.
    private bool CanStopListening => handsFree && (continuousCapture || busy);

    private void VoiceKeyPressed()
    {
        if (CanStopListening)
        {
            StopListening();
            return;
        }
        shortcuts.PressVoice(preferences.VoiceToggle, listening, finishing,
            () => { BeginSpeech(); return listening; }, FinishSpeech);
    }

    private void ToggleSpeech(object sender, RoutedEventArgs args)
    {
        if (!voice.Ready && voiceStatus != "Loading") { OpenModels(sender, args); return; }
        if (CanStopListening) StopListening();
        else if (listening) FinishSpeech();
        else BeginSpeech();
    }

    // Pressing again ends active listening. Glide stops hearing, and still runs what was already said.
    private async void StopListening()
    {
        if (stopRequested) return;
        stopRequested = true;
        if (continuousCapture)
        {
            continuousCapture = false;
            ShowMicrophone();
            if (listening) SetStatus("Transcribing");
            string text = await voice.FinishAsync();
            if (disposed || !handsFree || !stopRequested) return;
            if (text.Length != 0) QueueSpoken(text, voice.RecognizedLanguage);
        }
        if (!listening) ScheduleFollowUp();
        else if (spokenQueue.Count > 0) RunNextSpoken();
        else Cancel();
    }

    private async void BeginSpeech()
    {
        if (listening) return;
        EndHandsFree();
        long start = Stopwatch.GetTimestamp();
        if (runningPlan is { } control)
        {
            if (control.Requested) return;
            control.Change(voice.Ready);
            if (!control.Voice) return;
        }
        else
        {
            var paused = remaining;
            Reset();
            remaining = paused;
            CaptureTarget();
        }
        Reveal();
        if (!voice.Ready)
        {
            Note(voiceStatus == "Loading" ? "Voice is warming up. You can type now." :
                "Choose a speech model to start using voice.");
            if (voiceStatus != "Loading") Choice("Set up voice", () => OpenModels(this, new RoutedEventArgs()), true);
            return;
        }

        listening = true;
        SetBusy(true);
        Request.Clear();
        SetStatus("Opening microphone…");
        speechLimit.Start();
        speechTarget = destination;
        speechWorkspace = preferences.Context ? context.Peek(destination)?.Workspace : null;
        voice.Hint = SpellingHints();
        var token = active.Token;
        try
        {
            // Active listening: one recording stays open, and each pause in it is a command.
            bool activeListening = preferences.VoiceToggle;
            if (!await voice.StartAsync(activeListening) || token.IsCancellationRequested || !listening) return;
            timings.End(SessionTimings.Stage.Capture, start);
            handsFree = continuousCapture = activeListening;
            if (activeListening)
            {
                // Only a single dictation has a time limit. Active listening ends after a long silence instead.
                speechLimit.Stop();
                lastSpeechTime = Environment.TickCount64;
                followUpSpeech = false;
                ShowMicrophone();
            }
            SetStatus(activeListening ? ListeningForCommand : "Listening…");
            pointer.Tell("Listening…", true);
        }
        catch (InvalidOperationException)
        {
            if (disposed || token.IsCancellationRequested) return;
            SpeechInterrupted("Voice isn’t ready. Check the microphone or type your request.");
        }
    }

    internal void SpeechInterrupted(string reason)
    {
        EndHandsFree();
        // A failed recording is not a new conversation. Keep the original destination and deadline.
        Reset();
        Request.Clear();
        if (awaitingDraft is { } draft)
            reason += draft.Body != null ? " Enter the Mattermost @username." : $" Still writing to {draft.Recipient}.";
        Note(reason);
    }

    private async void FinishSpeech()
    {
        if (!listening) return;
        shortcuts.EndHold();
        long start = Stopwatch.GetTimestamp();
        speechLimit.Stop();
        var token = active.Token;
        listening = false;
        finishing = true;
        SetBusy(true);
        SetStatus("Transcribing");
        RefreshSpellingHints();
        if (preferences.Context) speechWorkspace ??= context.Peek(speechTarget)?.Workspace;
        var boundary = runningPlan?.Ready;
        string text = await voice.FinishAsync();
        if (boundary != null) await boundary;
        if (token.IsCancellationRequested) return;
        finishing = false;
        if (text.Length == 0)
        {
            SpeechInterrupted("I didn’t catch that. Try again or type instead.");
            return;
        }
        timings.End(SessionTimings.Stage.Transcription, start);
        spokenLanguage = voice.RecognizedLanguage;
        UseTranscript(text, start);
    }

    private void UseTranscript(string text, long released)
    {
        if (!CanUseTranscript(speechTarget, destination, handle, Desktop.Foreground()))
        {
            if (handsFree)
            {
                // Active listening carries on: only this one command is dropped.
                Reset();
                Request.Clear();
                Note("I couldn’t tell which window that was for. Say it again.");
                ScheduleFollowUp();
                return;
            }
            Cancel();
            Note("The active window changed during dictation. Ask again.");
            return;
        }
        Request.Text = text;
        if (preferences.ReviewVoice)
        {
            EndHandsFree();
            SetBusy(false);
            reviewingSpeech = true;
            speechReviewTime = Environment.TickCount64;
            Request.CaretIndex = Request.Text.Length;
            Activate();
            Request.Focus();
            Note(awaitingDraft is { } pending ? $"Review your message to {pending.Recipient}. Press Enter to continue."
                : $"Review for {speechTarget.Name ?? "Desktop"}. Press Enter to continue.");
            return;
        }
        Run(text, true, released);
    }

    internal static bool CanUseTranscript(Destination original, Destination current, IntPtr panel, IntPtr foreground) =>
        original == current && foreground != IntPtr.Zero && (foreground == panel || foreground == original.Window);

    private void Submit(object sender, RoutedEventArgs args)
    {
        if (busy || reviewing) return;
        if (Request.Text.Length > WorkflowPlan.MaxLength) { Note("Shorten the request to 4,096 characters."); return; }
        string text = Request.Text.Trim();
        if (text.Length == 0) { Request.Focus(); return; }
        if (reviewingSpeech)
        {
            if (Environment.TickCount64 - speechReviewTime >= 60000 ||
                !CanUseTranscript(speechTarget, destination, handle, Desktop.Foreground()))
            {
                Cancel();
                Note("The original window changed or the transcript expired. Ask again.");
                return;
            }
        }
        else CaptureTarget();
        bool includeWindow = args is System.Windows.Input.KeyEventArgs &&
            System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control;
        Run(text, reviewingSpeech, includeWindow: includeWindow);
    }

    internal Func<Destination, CancellationToken, Task<byte[]>>? CaptureForCheck { get; set; }
    internal Func<Destination, CancellationToken, Task<string>>? EvidenceForCheck { get; set; }

    internal void RunQuestionFixture(string text, Destination target, bool fromVoice = false)
    {
        if (handle != IntPtr.Zero || CaptureForCheck == null) throw new InvalidOperationException();
        destination = speechTarget = target;
        Request.Text = text;
        Run(text, fromVoice);
    }

    private void Run(string text, bool fromVoice, long released = 0, bool includeWindow = false)
    {
        long started = fromVoice ? released : Stopwatch.GetTimestamp();
        // A dictated message keeps every word.
        if (awaitingDraft == null) text = Commands.NaturalRequest(text);
        if (fromVoice && awaitingDraft == null) text = Commands.SpokenRequest(text);
        // "Put it in focus" after "open Spotify" means Spotify.
        if (awaitingDraft == null && lastNamedApp != null &&
            Commands.FocusTarget(text) is { Name: "it" or "that" or "this" or "den" or "det" or "denne" })
            text = "switch to " + lastNamedApp;
        else if (awaitingDraft == null && Commands.ImmediateShortcut(text, false) == null && Commands.FocusTarget(text) is { } focus &&
            (focus.NamesWindow || apps.Exact(focus.Name) != null || AppRoles.Named(focus.Name) != null))
            text = "switch to " + focus.Name;
        if (awaitingDraft == null && System.Text.RegularExpressions.Regex.Match(Commands.StripCourtesy(Commands.Normalize(text)),
                @"^(?:open|start|launch|switch to|åpne|start|bytt til) (?:the |my )?(.+)$") is { Success: true } opened &&
            (apps.Exact(opened.Groups[1].Value) != null || AppRoles.Named(opened.Groups[1].Value) != null))
            lastNamedApp = opened.Groups[1].Value;
        spokenInput = fromVoice;
        bool textOnly = omitWindow && !includeWindow;
        var target = fromVoice ? speechTarget : destination;
        var paused = remaining;
        string? workspace = fromVoice ? speechWorkspace : preferences.Context ? context.Peek(target)?.Workspace : null;
        Work("Checking locally…", async token =>
        {
            if (fromVoice && (handle != IntPtr.Zero || CaptureForCheck == null) &&
                !CanUseTranscript(target, destination, handle, Desktop.Foreground()))
                throw new InvalidOperationException("The active window changed during dictation. Ask again.");
            if (awaitingDraft == null && MeetingRequest.Parse(text) is { } meetingRequest)
            {
                await HandleMeetingAsync(meetingRequest, target, token);
                return;
            }
            if (includeWindow && awaitingDraft == null)
            {
                if (!preferences.Context || !preferences.ShareWindow)
                    Note("Enable active window recognition and screenshots in Settings first.");
                else if (!QuestionScope.SafeQuestion(text))
                    Note("Ask a question without private details. Nothing was shared.");
                else
                {
                    requestLanguage = ReplyLanguage.Resolve(text);
                    await AskUnmatchedAsync(target, text, visual: true, token);
                }
                return;
            }
            if (Commands.ImmediateShortcut(text, awaitingDraft != null) is string shortcut)
            {
                token.ThrowIfCancellationRequested();
                if (started != 0) timings.End(fromVoice ? SessionTimings.Stage.VoiceRoute : SessionTimings.Stage.TypedRoute, started);
                await Perform(target, shortcut, token);
                return;
            }
            requestLanguage = ReplyLanguage.Resolve(text, fromVoice ? spokenLanguage : null,
                fromVoice ? VoiceMode : null);
            if (paused != null && await RedirectAsync(paused, text, target, token)) return;
            if (awaitingDraft == null && await TryMailComposeAsync(text, token)) return;
            if (awaitingDraft == null && MessagePolicy.MailBody(text) is { } email)
            {
                ClearConversation();
                string reason = requestLanguage == "no"
                    ? "Jeg kan ikke bekrefte e-postmottakeren her. Ingenting ble sendt."
                    : "I can’t verify an email recipient here. Nothing was sent.";
                if (email.Length == 0) Note(reason);
                else RecoverMessage($"{reason}\n“{email}”", email);
                return;
            }
            long mailStart = Stopwatch.GetTimestamp();
            if (awaitingDraft == null && MailPlan.Parse(text) is { } plan)
            {
                timings.End(SessionTimings.Stage.Decision, mailStart);
                await RouteMailAsync(plan, target, token, text);
                return;
            }
            if (awaitingDraft == null && Commands.Normalize(text) is "vis logg" or "vis teams-logg" or "show log" or "show teams log")
            {
                Note(teamsTrace.Describe());
                AnswerHost.ScrollToHome();
                return;
            }
            if (awaitingDraft == null && await TrySumAsync(text, target, token)) return;
            if (awaitingDraft == null && await TryPressSendAsync(text, target, token)) return;
            if (awaitingDraft == null && await TryMinimizeAsync(text, target, token)) return;
            if (awaitingDraft == null && await TryAssistantPromptAsync(text, target, token)) return;
            if (awaitingDraft == null && await TryWriteAsync(text, target, token)) return;
            if (awaitingDraft == null && await TryNewsAsync(text, token)) return;
            if (awaitingDraft == null && await TryWebSearchAsync(text, target, token)) return;
            if (awaitingDraft == null && await RecallAsync(text, target, token)) return;
            if (awaitingDraft == null && preferences.AutoAsk && preferences.HasProvider &&
                Commands.Normalize(text).TrimEnd('?') is "yes" or "no" or "ja" or "nei" &&
                Conversation(target) is { Answering: true } conversation)
            {
                // This can only answer a provider question. It never confirms an app action.
                await SendQuestionAsync(preferences, target, text, conversation.History, false, token);
                return;
            }
            if (awaitingDraft == null && ChatIntent.Parse(text) is { } chat &&
                await TryChatAsync(chat, target, workspace, token)) return;
            if (awaitingDraft == null && TeamsRequest.Parse(text, IsTeamsApp(target.Name ?? "")) is { } teams)
            {
                await HandleTeamsAsync(teams, target, token);
                return;
            }
            if (awaitingDraft == null && PlanRequest(text) is string goal && await TryScreenTaskAsync(target, goal, token, requested: true)) return;
            // “Find a guide for my current quest” needs the pixels of the game, not a button named “guide”.
            if (awaitingDraft == null && VisualQuestion(text, target) && QuestionScope.SafeQuestion(text) &&
                (preferences.HasProvider && preferences.Context && preferences.ShareWindow || !AsksAboutWindow(text)))
            {
                await AskUnmatchedAsync(target, text, visual: !textOnly, token, textOnly);
                return;
            }
            if (awaitingDraft == null && await TryWorkflowAsync(text, target, token)) return;
            if (await HandleContextAsync(text, target, workspace, token)) return;
            if (ChatIntent.IsPrivateRequest(text)) { MessageHelp(); return; }
            var decision = await commands.DecideAsync(text, target.Name ?? "", token, TryAppRequest);
            token.ThrowIfCancellationRequested();
            // Handled app requests can already include launch time. Keep routing samples comparable.
            if (started != 0 && decision.Route is Route.Local or Route.Open or Route.Website or Route.ConfirmClick or Route.Point)
                timings.End(fromVoice ? SessionTimings.Stage.VoiceRoute : SessionTimings.Stage.TypedRoute, started);
            switch (decision.Route)
            {
                case Route.Handled: break;
                case Route.Cancel: Cancel(); break;
                case Route.Hold:
                    if (Commands.IsSensitiveRequest(text) || !await TryScreenTaskAsync(target, text, token)) Note(decision.Detail);
                    break;
                case Route.Answer: Reply(text, decision.Detail); break;
                case Route.ListButtons:
                    await target.RestoreAsync(handle, token);
                    var names = await Desktop.ListButtonsAsync(target.Window, token);
                    token.ThrowIfCancellationRequested();
                    Reply(text, names.Length == 0 ? "I couldn’t find any named buttons in this window." :
                        "I found " + string.Join(", ", names) + ". Say “point to” and a button name.");
                    break;
                case Route.FollowUp:
                    if (pointed is { } last && last.Target == target && Environment.TickCount64 - last.Time < 30000)
                        await PointAt(target, new Decision(Route.ConfirmClick, last.Label), token);
                    else Note("Ask me to point to the button first.");
                    break;
                case Route.Open:
                    await Executor.Shared.BuiltinAsync(decision.Detail, token);
                    token.ThrowIfCancellationRequested();
                    Done("Opened " + decision.Detail);
                    break;
                case Route.Website:
                    await Executor.Shared.WebsiteAsync(decision.Detail, token);
                    token.ThrowIfCancellationRequested();
                    Done("Opening " + new Uri(decision.Detail).Host);
                    break;
                case Route.Local:
                    await Perform(target, decision.Detail, token);
                    break;
                case Route.Point:
                case Route.ConfirmClick:
                    try { await ResolveControlAsync(target, decision, token); }
                    catch (Desktop.MissingControlException)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!await TryScreenTaskAsync(target, text, token)) throw;
                    }
                    break;
                case Route.Suggest:
                    AskAction(target, text, decision.Detail);
                    break;
                case Route.Clarify:
                    if (await TryScreenTaskAsync(target, text, token)) break;
                    if (await TryModelPlanAsync(target, text, token)) break;
                    AskAction(target, text, null);
                    break;
                case Route.Unknown:
                    if (await TryScreenTaskAsync(target, text, token)) break;
                    if (await TryModelPlanAsync(target, text, token)) break;
                    // A spoken question is usually about what the user is looking at, such as a headline they read out.
                    // Where screenshots are allowed, the provider sees that window with the question.
                    await AskUnmatchedAsync(target, text, visual: SeesWindow(spokenInput, preferences, text, target), token);
                    break;
            }
        });
    }

    private async void Work(string status, Func<CancellationToken, Task> run)
    {
        Reset();
        var token = active.Token;
        SetBusy(true);
        SetStatus(status);
        try
        {
            await run(token);
        }
        catch (Exception error) when (!disposed && !token.IsCancellationRequested)
        {
            pointer?.Clear();
            string reason = error is InvalidOperationException ? error.Message : "Couldn’t complete the request.";
            // The steps said in the same breath depended on this one, so they do not run.
            int skipped = followUpSpeech ? spokenQueue.DropRest(spokenQueue.Running) : 0;
            if (skipped > 0) reason += skipped == 1 ? " I skipped the step after it." : $" I skipped the {skipped} steps after it.";
            if (recoveryMessage is { } message) RecoverMessage(reason, message);
            else Note(reason);
        }
        catch (Exception) when (disposed || token.IsCancellationRequested) { }
        finally
        {
            if (!token.IsCancellationRequested && !disposed && !reviewing && !listening && !finishing)
                SetBusy(false);
            ScheduleFollowUp();
        }
    }

    internal static bool SeesWindow(bool spoken, Preferences settings, string text, Destination target) =>
        spoken && settings.Context && settings.ShareWindow && target.Window != IntPtr.Zero &&
        QuestionScope.MayAskAutomatically(text, target, visual: true);

    private void Done(string response)
    {
        Request.Clear();
        Hide();
        pointer?.Tell(response);
    }

    private async Task Perform(Destination target, string action, CancellationToken token)
    {
        long start = Stopwatch.GetTimestamp();
        if (!Commands.Labels.ContainsKey(action)) throw new InvalidOperationException("Unsupported action.");
        await target.RestoreAsync(handle, token);
        Hide();
        await Executor.Shared.ShortcutAsync(target, action, token);
        token.ThrowIfCancellationRequested();
        timings.End(SessionTimings.Stage.Shortcut, start);
        Done(Commands.Labels[action]);
    }

    private async Task PointAt(Destination target, Decision decision, CancellationToken token, bool direct = false)
    {
        string label = decision.Detail;
        await target.RestoreAsync(handle, token);
        Hide();
        (label, Rect bounds) = await Desktop.LocateControlAsync(target.Window, label, token);
        token.ThrowIfCancellationRequested();
        if (Commands.AsksFirst(label) || !ScreenPlanRunner.EligibleWindow(target)) direct = false;
        pointer.Point(bounds, label);
        pointed = (target, label, Environment.TickCount64);
        Request.Clear();
        if (decision.Route != Route.ConfirmClick) return;
        ulong preview;
        try { preview = await Executor.Shared.PreviewAsync(target, label, bounds, token); }
        catch (Executor.DeniedException)
        {
            Note("I can point to this control. Please click it yourself.");
            return;
        }
        token.ThrowIfCancellationRequested();
        if (direct)
        {
            await Executor.Shared.ClickAsync(target, preview, token);
            token.ThrowIfCancellationRequested();
            Done($"Clicked {label}");
            return;
        }
        Review($"Click “{label}” in {target.Name}?");
        pendingTarget = target;
        Choice("Click button", () => Work("Checking button", async current =>
        {
            await target.RestoreAsync(handle, current);
            Hide();
            await Executor.Shared.ClickAsync(target, preview, current);
            current.ThrowIfCancellationRequested();
            Done($"Clicked {label}");
        }), true);
        Choice("Cancel", Cancel);
    }

    private void AskAction(Destination target, string text, string? suggested, bool vendor = false)
    {
        string source = vendor ? preferences.ForQuestion().Model + " suggests" : "Veya suggests";
        string app = target.Name ?? "the active window";
        pendingTarget = target;
        Review(suggested == null ? $"Choose a shortcut for {app}." :
            $"{source} “{Commands.Labels[suggested]}” in {app}.");
        if (suggested != null)
        {
            Choice("Run once", () => Work("Running", token => Perform(target, suggested, token)), true);
            Choice("Run & remember", () => Work("Running", async token =>
            {
                await Perform(target, suggested, token);
                commands.Remember(target.Name ?? "", text, suggested);
            }));
            Choice("Change", () => AskAction(target, text, null));
            if (!vendor && CanPlan(target, text))
                Choice("Plan on screen", () => OfferScreenTask(target, text, requested: true));
        }
        else
        {
            foreach (var entry in Commands.Labels)
                Choice(entry.Value, () => Work("Running", token => Perform(target, entry.Key, token)));
        }
        Choice("Cancel", Cancel);
    }

    private void Reply(string text, string answer, bool startedReading = false)
    {
        Request.Clear();
        Asked.Text = text;
        Asked.Visibility = Visibility.Visible;
        Note(answer);
        AnswerHost.ScrollToHome();
        if (speaker.Available) Choice("Read aloud", () => Speak(answer));
        if (previous != null) Choice("Clear chat", () => { ClearConversation(); Cancel(); });
        if (!startedReading && spokenInput && preferences.Spoken && speaker.Available) Speak(answer);
    }

    private async void Speak(string answer, Task<string>? remainder = null)
    {
        if (speaking) return;
        var token = active.Token;
        speaking = true;
        // The microphone would transcribe Glide's own voice. Commands that ended before it still run afterwards.
        if (continuousCapture)
        {
            continuousCapture = false;
            listening = false;
            _ = voice.FinishAsync();
            ShowMicrophone();
        }
        if (remainder == null) SetBusy(false);
        SetStatus(requestLanguage == "no" ? "Leser opp" : "Speaking");
        pointer.Speak(answer);
        long start = Stopwatch.GetTimestamp();
        string language = ReplyLanguage.ForReply(answer, requestLanguage);
        try
        {
            await speaker.SpeakAsync(answer, language, token, () => Dispatcher.InvokeAsync(() =>
            {
                if (!disposed && !token.IsCancellationRequested) timings.End(SessionTimings.Stage.FirstAudio, start);
            }), remainder);
        }
        catch (Exception) { /* The text stays visible if the audio device goes away. */ }
        if (token.IsCancellationRequested || disposed) return;
        speaking = false;
        pointer.Clear();
        if (!busy) SetBusy(false);
        ScheduleFollowUp();
    }

    private void OnSpeechPaused(bool spoke)
    {
        if (!handsFree || !continuousCapture) return;
        if (spoke)
        {
            speechPausedAt = Stopwatch.GetTimestamp();
            if (listening) SetStatus("Transcribing");
        }
        // Active listening stays on between commands. A forgotten microphone closes after two quiet minutes.
        else if (listening && Environment.TickCount64 - lastSpeechTime >= QuietLimit.TotalMilliseconds)
        {
            Cancel();
            Note("Active listening stopped after two quiet minutes. Press the voice shortcut to start again.");
        }
    }

    private string? lastNamedApp;
    private string? unfinishedSpeech;
    private long unfinishedSpeechTime;

    // One command of an active listening session. The microphone is still open, so the next one can already be on its way.
    private void OnSpeechHeard(string text, string? language)
    {
        if (!handsFree) return;
        if (text.Length == 0 || awaitingDraft == null && Commands.IsThinkingAloud(text))
        {
            // Noise tripped the pause detector, or the user was thinking aloud.
            if (!listening || !continuousCapture) return;
            Request.Clear();
            SetStatus(ListeningForCommand);
            return;
        }
        lastSpeechTime = Environment.TickCount64;
        if (speechPausedAt != 0) timings.End(SessionTimings.Stage.Transcription, speechPausedAt);
        if (reviewing)
        {
            // A question is on screen. Only a spoken yes or no is an answer to it; nothing else said now may run.
            AnswerReview(SpokenInput.Answer(text));
            return;
        }
        if (awaitingDraft == null && spokenQueue.Repeats(text, Environment.TickCount64)) return;
        // "Stop" said while a command runs ends that command and everything waiting behind it, at once.
        if (awaitingDraft == null && busy && !listening && Commands.CancelsWork(text))
        {
            StopSpokenWork();
            return;
        }
        // A pause in the middle of a sentence cuts it in two: "Search for" … "cute cats". Join the halves.
        if (unfinishedSpeech is { } firstHalf && Environment.TickCount64 - unfinishedSpeechTime < 8000) text = firstHalf + " " + text;
        unfinishedSpeech = null;
        if (awaitingDraft == null && Commands.IsUnfinished(text))
        {
            unfinishedSpeech = text.TrimEnd('.', '!', '?', ',', '…', ' ');
            unfinishedSpeechTime = Environment.TickCount64;
            speechPausedAt = 0;
            if (listening && continuousCapture)
            {
                Request.Text = unfinishedSpeech + " …";
                SetStatus(ListeningForCommand);
            }
            return;
        }
        // "No, open Outlook instead" said while the corrected command still waits takes its place.
        if (awaitingDraft == null && busy && !listening && SpokenInput.Correction(text) is { } corrected)
        {
            if (!spokenQueue.ReplaceLast(corrected, language, speechPausedAt != 0 ? speechPausedAt : Stopwatch.GetTimestamp()))
                QueueSpoken(corrected, language);
            ShowQueued();
            speechPausedAt = 0;
            ScheduleFollowUp();
            return;
        }
        // Several commands in one breath run one after another, unless Glide already knows the sentence as one request.
        if (awaitingDraft == null && SpokenInput.Split(text) is { Length: > 1 } commands && !HandledWhole(text))
        {
            int sentence = spokenQueue.NewGroup();
            foreach (string command in commands) QueueSpoken(command, language, sentence);
        }
        else QueueSpoken(text, language);
        speechPausedAt = 0;
        if (listening) RunNextSpoken();
        else ScheduleFollowUp();
    }

    // A sentence that one of the whole-sentence readers takes (mail, a message, text to write, a verified
    // sequence of steps) is left in one piece: those keep their own checks between steps.
    private bool HandledWhole(string text)
    {
        string request = Commands.SpokenRequest(Commands.NaturalRequest(Commands.ContinuedRequest(text)));
        if (MailCompose.Parse(request) != null || MailPlan.Parse(request) != null || AssistantPrompt.Parse(request) != null ||
            ChatIntent.Parse(request) != null || TextEntry.Parse(request) != null) return true;
        try { return WorkflowPlan.Parse(request, destination, apps, preferences, nameMemory.Entries, whole: true) != null; }
        catch (InvalidOperationException) { return false; }
    }

    private void AnswerReview(bool? answer)
    {
        speechPausedAt = 0;
        if (answer == null)
        {
            SetStatus("Say yes or no");
            return;
        }
        var buttons = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.OfType<Button>(Options.Children));
        var chosen = answer == true ? Array.Find(buttons, button => button.Style == (Style)FindResource("Primary"))
            : Array.Find(buttons, button => button.Tag as string == "Cancel");
        if (chosen != null) chosen.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        else if (answer == false) Cancel();
        else SetStatus("Choose one of the buttons");
    }

    private void QueueSpoken(string text, string? language, int sentence = 0)
    {
        spokenQueue.Add(text, language, speechPausedAt != 0 ? speechPausedAt : Stopwatch.GetTimestamp(), sentence);
        ShowQueued();
    }

    private void StopSpokenWork()
    {
        spokenQueue.Clear();
        unfinishedSpeech = null;
        speechPausedAt = 0;
        Reset();
        Request.Clear();
        ScheduleFollowUp();
    }

    private async void RunNextSpoken()
    {
        var (text, language, paused) = spokenQueue.Next();
        var token = active.Token;
        listening = false;
        if (runningPlan?.Ready is { } boundary)
        {
            finishing = true;
            await boundary;
            if (token.IsCancellationRequested) return;
            finishing = false;
        }
        // A spoken command applies to the window in front when it runs: the user may have moved on while talking,
        // and the previous command may have just opened a window. Between two windows there is briefly none in front.
        for (int attempt = 0; attempt < 10 && Desktop.Foreground() == IntPtr.Zero; attempt++)
        {
            await Task.Delay(50);
            if (token.IsCancellationRequested) return;
        }
        var current = Destination.Capture(handle, destination);
        if (destination != current)
        {
            ClearConversation();
            destination = current;
        }
        speechTarget = destination;
        speechWorkspace = preferences.Context ? context.Peek(destination)?.Workspace : null;
        followUpSpeech = true;
        // A dictated message keeps every word.
        if (awaitingDraft == null) text = Commands.ContinuedRequest(text);
        spokenLanguage = language;
        UseTranscript(text, paused);
    }

    private async void StartContinuousCapture()
    {
        if (!handsFree || stopRequested || continuousCapture || speaking || disposed) return;
        continuousCapture = true;
        int attempt = ++captureAttempt;
        ShowMicrophone();
        voice.Hint = SpellingHints();
        try
        {
            if (await voice.StartAsync(true) || attempt != captureAttempt || !continuousCapture) return;
            continuousCapture = false;
            ShowMicrophone();
        }
        catch (InvalidOperationException) { EndHandsFree(); }
    }

    private bool CanFollowUp()
    {
        if (!handsFree || busy || speaking || listening || finishing) return false;
        if (reviewingSpeech || awaitingDraft != null || runningPlan != null || remaining != null || Settings.IsVisible ||
            reviewing && stopRequested)
        {
            EndHandsFree();
            return false;
        }
        if (!reviewing) return true;
        // A choice on screen needs an answer first, and nothing said meanwhile may run. The microphone stays open
        // so that a spoken yes or no can answer it.
        spokenQueue.Clear();
        followUp.Stop();
        return false;
    }

    private void ScheduleFollowUp()
    {
        if (!CanFollowUp()) return;
        followUp.Stop();
        followUp.Start();
    }

    private void FollowUp()
    {
        followUp.Stop();
        if (!CanFollowUp()) return;
        if (spokenQueue.Count > 0)
        {
            RunNextSpoken();
            StartContinuousCapture();
            return;
        }
        if (stopRequested)
        {
            EndHandsFree();
            SetStatus();
            return;
        }
        CaptureTarget();
        StartContinuousCapture();
        if (!continuousCapture)
        {
            EndHandsFree();
            return;
        }
        // The names worth recognising follow the window that is in front now.
        voice.SetCurrentHint(SpellingHints());
        listening = true;
        lastSpeechTime = Environment.TickCount64;
        Reveal();
        SetBusy(true);
        Request.Clear();
        SetStatus(ListeningForCommand);
        pointer.ListenAfterFeedback("Listening…");
    }

}
