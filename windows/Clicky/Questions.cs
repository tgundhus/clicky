using System;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;

namespace Clicky;

public partial class Companion
{
    private bool omitWindow;
    private readonly DispatcherTimer conversationExpiry = new() { Interval = TimeSpan.FromMilliseconds(QuestionThread.Lifetime) };

    private void ClearConversation()
    {
        conversationExpiry.Stop();
        previous = null;
    }

    private QuestionThread? Conversation(Destination target)
    {
        if (previous == null) return null;
        if (preferences.RecentChat && previous.Current(target, Environment.TickCount64)) return previous;
        ClearConversation();
        return null;
    }

    private bool VisualQuestion(string text, Destination target) =>
        QuestionScope.Visual(text, target) || (Conversation(target)?.Visual == true &&
            Commands.Normalize(text).TrimEnd('?') is "which version" or "what version" or "hvilken versjon" or
            "what about now" or "what about this one" or "and now" or "og nå" or "hva med nå" or "hva med denne");

    private void ToggleQuestionWindow(object sender, RoutedEventArgs args)
    {
        omitWindow = !omitWindow;
        ShowQuestionWindow();
        Request.Focus();
    }

    private void ShowQuestionWindow()
    {
        bool show = !busy && !reviewing && awaitingDraft == null && preferences.HasProvider &&
            preferences.Context && preferences.ShareWindow && ScreenPlanRunner.EligibleWindow(destination) &&
            VisualQuestion(Request.Text, destination) && QuestionScope.SafeQuestion(Request.Text);
        WindowHint.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) { WindowLabel.Text = ""; return; }
        string provider = PlannerName(preferences);
        WindowLabel.Text = omitWindow ? $"Text only · {provider}" : $"{QuestionScope.App(destination)} screenshot · {provider}";
        WindowToggle.Content = omitWindow ? "Include image" : "Text only";
    }

    private void UpdateSharing()
    {
        AutoAsk.IsChecked = preferences.AutoAsk;
        RecentChat.IsChecked = preferences.RecentChat;
        ShareWindow.IsChecked = preferences.ShareWindow && preferences.Context;
        ShareWindow.IsEnabled = preferences.Context;
        ShareScreen.IsChecked = preferences.ShareScreen && preferences.ShareWindow && preferences.Context;
        ShareScreen.IsEnabled = preferences.Context && preferences.ShareWindow;
        AutomationProperties.SetHelpText(AutoAsk, !preferences.HasProvider
            ? "Choose a provider to answer questions Glide can’t handle. Turn this on to send those questions without asking first."
            : $"Send unanswered questions directly to {PlannerName(preferences)}. Turn this off to review each question first.");
        AutomationProperties.SetHelpText(ShareWindow, !preferences.Context ? "Enable active window recognition in General first." :
            "Share a fresh image of the active window, its app and version, and names of other open apps you mention. The image can include private details. Use Ctrl + Enter to request an image explicitly.");
    }

    private void ChangeSharing(object sender, RoutedEventArgs args)
    {
        if (!Apply(preferences with { AutoAsk = AutoAsk.IsChecked == true, RecentChat = RecentChat.IsChecked == true,
            ShareWindow = preferences.Context ? ShareWindow.IsChecked == true : preferences.ShareWindow,
            ShareScreen = preferences.Context && ShareWindow.IsChecked == true ? ShareScreen.IsChecked == true : preferences.ShareScreen }))
            UpdateSharing();
    }

    private async Task AskUnmatchedAsync(Destination target, string text, bool visual, CancellationToken token,
        bool textOnly = false)
    {
        token.ThrowIfCancellationRequested();
        var user = preferences;
        bool attach = visual && user.Context && user.ShareWindow;
        if (user.HasProvider && user.AutoAsk && QuestionScope.MayAskAutomatically(text, target, attach))
        {
            var thread = textOnly ? null : Conversation(target);
            var history = thread?.Continues(text, attach) == true ? thread.History : null;
            await SendQuestionAsync(user, target, text, history, attach, token);
            return;
        }
        string[] related = !visual && user.Context && !user.HasProvider ? context.Peek(target)?.Related(text) ?? [] : [];
        OfferGateway(target, text, related, visual: attach);
    }

    // Only a submitted question can use AutoAsk. Opening settings, exploring a control or
    // switching from “Plan & run” to “Ask only” must not silently start a second request.
    private void OfferGateway(Destination target, string text, string[] related, bool chatOnly = false, bool visual = false)
    {
        if (ChatIntent.IsPrivateRequest(text)) { MessageHelp(); return; }
        if (!chatOnly && PlanRequest(text) is { } goal && OfferScreenTask(target, goal, requested: true)) return;
        if (related.Length > 0)
        {
            pendingTarget = target;
            Review($"I found these controls in {target.Name}.");
            foreach (string name in related)
                Choice($"Show {name}", () => Work("Locating", current => PointAt(target, new(Route.Point, name), current)));
            Choice("Ask a model", () => OfferGateway(target, text, []));
            if (!chatOnly && CanPlan(target, text))
                Choice("Plan on screen", () => OfferScreenTask(target, text, requested: true));
            Choice("Cancel", Cancel);
            return;
        }
        var user = preferences;
        var connection = user.ForQuestion();
        if (!user.HasProvider)
        {
            Review("I couldn’t match that to a local command.");
            Choice("Set up AI", OpenProviderSetup);
        }
        else
        {
            string recipient = PlannerName(user);
            if (visual)
            {
                pendingTarget = target;
                bool eligible = ScreenPlanRunner.EligibleWindow(target);
                Review(eligible ? $"Share one screenshot of {QuestionScope.App(target)} and this question with {recipient}?\n“{text}”" :
                    $"This window can’t be shared. Send just the question to {recipient}?\n“{text}”");
                if (eligible) Choice("Send with screenshot", () => Send(null, true), true);
                Choice("Send text only", () => Send(null));
            }
            else
            {
                Review($"Send this text to {recipient}?\n“{text}”");
                Choice(connection.ClientSelected ? "Send question" : "Send only this", () => Send(null), true);
                if (!chatOnly && CanPlan(target, text))
                    Choice("Plan on screen", () => OfferScreenTask(target, text, requested: true));
            }
            if (Conversation(target) is { } thread && thread.Visual == visual &&
                (!visual || ScreenPlanRunner.EligibleWindow(target)))
            {
                var history = thread.History;
                bool single = history.Turns.Length == 1 && !visual;
                Choice(single ? "Include last exchange…" : "Include recent chat…", () =>
                {
                    string detail = string.Join("\n\n", history.Turns.Select(t => $"You   {t.Request}\nGlide   {t.Reply}"));
                    string screenshot = visual ? $" and one new screenshot of {QuestionScope.App(target)}" : "";
                    Review($"Send these messages{screenshot} to {recipient}?\n\n{detail}\n\nYou   {text}");
                    AnswerHost.ScrollToHome();
                    Choice(single ? "Send all three" : visual ? "Send chat and screenshot" : "Send with chat",
                        () => Send(history, visual), true);
                    Choice("Cancel", Cancel);
                });
            }
        }
        if (!visual && preferences.Context && target.Window != IntPtr.Zero)
            Choice("Explore window", () => Explore(target));
        if (!visual) Choice("Choose shortcut", () => AskAction(target, text, null));
        Choice("Cancel", Cancel);

        void Send(ChatHistory? context, bool attach = false) =>
            Work("Connecting", token => SendQuestionAsync(user, target, text, context, attach, token));
    }

    private async Task SendQuestionAsync(Preferences user, Destination target, string text, ChatHistory? context,
        bool attach, CancellationToken token)
    {
        void CheckConnection()
        {
            token.ThrowIfCancellationRequested();
            if (user != preferences || !user.HasProvider)
                throw new InvalidOperationException("Provider or sharing settings changed. Ask again.");
        }
        CheckConnection();
        string recipient = PlannerName(user);
        byte[]? jpeg = null;
        QuestionImage? image = null;
        try
        {
            if (attach)
            {
                if (!user.Context || !user.ShareWindow || !QuestionScope.SafeQuestion(text))
                    throw new InvalidOperationException("Window sharing is off for this request.");
                SetStatus($"Capturing {QuestionScope.App(target)}…");
                long start = Stopwatch.GetTimestamp();
                try
                {
                    if (!ScreenPlanRunner.EligibleWindow(target))
                        throw new InvalidOperationException("This window can’t be shared.");
                    var capture = handle == 0 ? CaptureForCheck : null;
                    var evidence = capture == null ? AppEvidence.ReadAsync(target, token, handle, text) :
                        EvidenceForCheck?.Invoke(target, token) ?? Task.FromResult("");
                    bool monitor = capture == null && user.ShareScreen && QuestionCapture.MonitorShareable(target, handle);
                    jpeg = capture == null ? await QuestionCapture.CaptureAsync(target, token, handle, monitor) : await capture(target, token);
                    string version = await evidence;
                    if (capture == null && (target != destination || !QuestionCapture.IsCurrent(target, handle)))
                        throw new InvalidOperationException("Switch to the original app and ask again.");
                    string others = QuestionScope.OtherApps(target, WorkflowApp.OpenWindows(token).Select(open =>
                    {
                        try { using var process = Process.GetProcessById(open.ProcessId); return process.ProcessName; }
                        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return ""; }
                    }).ToArray(), all: monitor);
                    string details = QuestionScope.Metadata(target, requestLanguage, (version + " " + others).Trim(), monitor);
                    if (details.Length > QuestionImage.MaxMetadata) details = QuestionScope.Metadata(target, requestLanguage, version, monitor);
                    image = new QuestionImage(jpeg, details);
                    image.Validate();
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    CheckConnection();
                    pendingTarget = target;
                    Review(error is InvalidOperationException ? error.Message : "Couldn’t capture the window. Nothing was shared.");
                    Choice("Try again", () => Work("Capturing", ct => SendQuestionAsync(user, target, text, context, true, ct)), true);
                    Choice("Send text only", () => Work("Connecting", ct => SendQuestionAsync(user, target, text, null, false, ct)));
                    Choice("Cancel", Cancel);
                    return;
                }
                timings.End(SessionTimings.Stage.Screenshot, start);
            }
            CheckConnection();
            if (context != null && (Conversation(target)?.History != context ||
                (handle != 0 && !CanUseTranscript(target, destination, handle, Desktop.Foreground()))))
                throw new InvalidOperationException("The conversation expired. Ask again to start a new chat.");
            SetStatus(attach ? $"{recipient} · {QuestionScope.App(target)} screenshot" : $"Waiting for {recipient}…");
            await StreamQuestionAsync(user.ForQuestion(), recipient, target, text, context, image, token);
        }
        finally
        {
            if (jpeg != null) CryptographicOperations.ZeroMemory(jpeg);
        }
    }

    private async Task StreamQuestionAsync(Preferences connection, string recipient, Destination target,
        string text, ChatHistory? context, QuestionImage? image, CancellationToken token)
    {
        string endpoint = connection.Endpoint;
        string modelName = connection.Model;
        long start = Stopwatch.GetTimestamp();
        bool finished = false, received = false;
        string? prefix = null;
        TaskCompletionSource<string>? tail = null;
        var progress = new Progress<string>(partial =>
        {
            if (finished || token.IsCancellationRequested || !busy || partial.Length == 0) return;
            if (!received) timings.End(SessionTimings.Stage.FirstText, start);
            received = true;
            Note(partial);
            if (prefix == null && spokenInput && preferences.Spoken && speaker.Available &&
                VoiceReply.FirstSentence(partial) is { } sentence)
            {
                prefix = sentence;
                tail = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Speak(sentence, tail.Task);
            }
        });
        PlannerReply reply;
        try
        {
            reply = connection.ClientSelected
                ? await ClientProvider.AskAsync(connection.Client, connection.OptionsFor(connection.Client), text, context, token, progress: progress, image: image)
                : await Planner.AskAsync(endpoint, modelName, text, progress, token, context,
                    connection.Provider, connection.ReadToken(), image);
            token.ThrowIfCancellationRequested();
        }
        catch
        {
            if (tail != null && !token.IsCancellationRequested) speaker.Stop();
            tail?.TrySetResult("");
            throw;
        }
        finally { finished = true; }
        if (!received) timings.End(SessionTimings.Stage.FirstText, start);
        tail?.TrySetResult(prefix != null && reply.SuggestedAction == null && reply.Text.StartsWith(prefix, StringComparison.Ordinal)
            ? reply.Text[prefix.Length..] : "");
        timings.End(SessionTimings.Stage.Reply, start);
        if (image == null && context == null && reply.SuggestedAction != null && Commands.Labels.ContainsKey(reply.SuggestedAction))
            AskAction(target, text, reply.SuggestedAction, vendor: true);
        else
        {
            bool fromScreen = image != null || (context != null && previous?.Visual == true);
            ClearConversation();
            if (preferences.RecentChat && target == destination &&
                (QuestionScope.MayAskAutomatically(text, target, image != null) || context != null))
            {
                previous = QuestionThread.Remember(target, text, reply.Text, context, fromScreen, Environment.TickCount64);
                conversationExpiry.Start();
            }
            Reply(text, reply.Text, tail != null);
            int count = context?.Turns.Length ?? 0;
            Asked.ToolTip = image?.Metadata;
            string history = count == 0 ? "" : count == 1 ? " · 1 prior turn" : $" · {count} prior turns";
            Asked.Text = $"{recipient} · {(image == null ? "Text only" : QuestionScope.App(target) + " screenshot")}{history}\n{text}";
        }
    }
}
