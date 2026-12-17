using System;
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

    private void SetBusy(bool value)
    {
        busy = value;
        if (!busy && recentDeferred) QueueRecent(recentTarget);
        activityDelay.Stop();
        ActivityStatus.Visibility = Visibility.Collapsed;
        if (busy && !listening) activityDelay.Start();
        shortcuts.ListenForStop(busy || speaking);
        Request.IsReadOnly = busy;
        Talk.Visibility = !busy || listening ? Visibility.Visible : Visibility.Collapsed;
        Talk.Background = listening ? Brushes.RoyalBlue : Brushes.Transparent;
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
        if (listening || finishing) voice.Cancel();
        listening = finishing = reviewing = false;
        pendingTarget = null;
        Options.Children.Clear();
        HideSettings();
        Response.Visibility = Visibility.Collapsed;
        SetBusy(false);
        pointer?.Clear();
    }

    private void Cancel()
    {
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
        preferences.VoiceToggle ? $"Press {key} to start and again to finish." : $"Hold {key} to talk.";

    private void VoiceKeyPressed() => shortcuts.PressVoice(preferences.VoiceToggle, listening, finishing,
        () => { BeginSpeech(); return listening; }, FinishSpeech);

    private void ToggleSpeech(object sender, RoutedEventArgs args)
    {
        if (!voice.Ready && voiceStatus != "Loading") { OpenModels(sender, args); return; }
        if (listening) FinishSpeech();
        else BeginSpeech();
    }

    private async void BeginSpeech()
    {
        if (listening) return;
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
            if (!await voice.StartAsync() || token.IsCancellationRequested || !listening) return;
            timings.End(SessionTimings.Stage.Capture, start);
            SetStatus(preferences.VoiceToggle && shortcuts.TalkKey is string key
                ? $"Listening · {key.Replace(" ", "")} to finish" : "Listening…");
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
        if (!CanUseTranscript(speechTarget, destination, handle, Desktop.Foreground()))
        {
            Cancel();
            Note("The active window changed during dictation. Ask again.");
            return;
        }
        timings.End(SessionTimings.Stage.Transcription, start);
        Request.Text = text;
        if (preferences.ReviewVoice)
        {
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
        Run(text, true, start);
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
        if (fromVoice && awaitingDraft == null) text = Commands.SpokenRequest(text);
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
            requestLanguage = ReplyLanguage.Resolve(text, fromVoice ? voice.RecognizedLanguage : null,
                fromVoice ? VoiceMode : null);
            if (paused != null && await RedirectAsync(paused, text, target, token)) return;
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
                await RouteMailAsync(plan, target, token);
                return;
            }
            if (awaitingDraft == null && Commands.Normalize(text) is "vis logg" or "vis teams-logg" or "show log" or "show teams log")
            {
                Note(teamsTrace.Describe());
                AnswerHost.ScrollToHome();
                return;
            }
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
                    AskAction(target, text, null);
                    break;
                case Route.Unknown:
                    if (await TryScreenTaskAsync(target, text, token)) break;
                    await AskUnmatchedAsync(target, text, visual: false, token);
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
            if (recoveryMessage is { } message) RecoverMessage(reason, message);
            else Note(reason);
        }
        catch (Exception) when (disposed || token.IsCancellationRequested) { }
        finally
        {
            if (!token.IsCancellationRequested && !disposed && !reviewing && !listening && !finishing)
                SetBusy(false);
        }
    }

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
        Rect bounds = await Desktop.LocateAsync(target.Window, label, token);
        token.ThrowIfCancellationRequested();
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
    }

}
