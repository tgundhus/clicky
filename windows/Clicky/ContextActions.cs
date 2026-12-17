using System;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Clicky;

internal interface IDraftEditor
{
    Task<Executor.DraftPreview> PrepareAsync(Destination target, MattermostRequest draft, string? workspace, CancellationToken token);
    Task PlaceAsync(Destination target, Executor.DraftPreview preview, string body, bool forSend, CancellationToken token);
    Task SubmitAsync(Destination target, Executor.DraftPreview preview, string body, CancellationToken token);
}

public partial class Companion
{
    private sealed class MattermostEditor(Companion panel) : IDraftEditor
    {
        public async Task<Executor.DraftPreview> PrepareAsync(Destination target, MattermostRequest draft,
            string? workspace, CancellationToken token)
        {
            await target.RestoreAsync(panel.handle, token);
            return await Executor.Shared.PrepareDraftAsync(target, draft, workspace, token);
        }

        public async Task PlaceAsync(Destination target, Executor.DraftPreview preview, string body, bool forSend, CancellationToken token)
        {
            await target.RestoreAsync(panel.handle, token);
            await Executor.Shared.PlaceDraftAsync(target, preview, body, token, forSend);
        }

        // Never restore focus between placement and submission. A focus change invalidates the receipt.
        public Task SubmitAsync(Destination target, Executor.DraftPreview preview, string body, CancellationToken token) =>
            Executor.Shared.SubmitDraftAsync(target, preview, body, token);
    }

    private readonly IDraftEditor draftEditor;
    private sealed record DraftPrompt(Destination Target, string Recipient, long Time, string? Workspace,
        string? Body = null, bool RequireReview = false, Action<bool>? OnVerified = null, BattleMatch? Battle = null,
        bool Send = false);
    private DraftPrompt? awaitingDraft;
    private string? recoveryMessage;

    // Never leave a message body in the command field after its destination expires.
    private void RecoverMessage(string reason, string message)
    {
        Request.Clear();
        Review(reason);
        Choice("Copy message", () =>
        {
            try
            {
                Clipboard.SetText(message);
                Cancel();
                Note("Message copied.");
            }
            catch (System.Runtime.InteropServices.ExternalException) { Note("Clipboard busy. Try copying again."); }
        });
        Choice("Cancel", Cancel);
    }

    private void ShowContext(object sender, RoutedEventArgs args) => Explore(destination);

    private void Explore(Destination target) => Work("Reading controls", async token =>
    {
        var snapshot = await context.GetAsync(target, token);
        token.ThrowIfCancellationRequested();
        if (snapshot.Controls.Length == 0) { Note(snapshot.Summary()); return; }
        pendingTarget = target;
        Review(snapshot.SelectedTab is { } tab ? $"{target.Name}  ·  {tab}" : $"Point to a control in {target.Name}");
        foreach (string name in snapshot.Controls.Where(item => !item.Selected)
            .Select(item => item.Label).Distinct(StringComparer.OrdinalIgnoreCase).Take(6))
            Choice(name, () => Work("Locating", current => PointAt(target, new(Route.Point, name), current)));
        Choice("Cancel", Cancel);
    });

    internal static bool AsksAboutWindow(string text) => Commands.Normalize(text).TrimEnd('?') is
        "what can i do here" or "what can i see here" or "what can you see" or "what do you see" or "what do you see here" or
        "what is on my screen" or "what's on my screen" or "what's on screen" or "what is on screen" or
        "what's in this window" or "where am i" or "what's selected" or "what is selected" or
        "what am i looking at" or "describe this window" or "what can i do in this app" or
        "hva ser du" or "hva ser du her" or "hva kan jeg gjøre her" or "hva er på skjermen";

    internal async Task<bool> HandleContextAsync(string text, Destination target, string? workspace, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pending = awaitingDraft;
        awaitingDraft = null;
        if (pending is { } continuation)
        {
            if (Commands.Normalize(text) is "cancel" or "stop" or "never mind" or "avbryt" or "stopp") Cancel();
            else if (target != continuation.Target || Environment.TickCount64 - continuation.Time >= 60000 ||
                (continuation.Workspace != null && workspace != null && !Same(continuation.Workspace, workspace)))
                RecoverMessage("The draft expired or you switched windows. Start a new message.", continuation.Body ?? text);
            else if (continuation.Battle is { } chat)
            {
                if (!preferences.Context || !MattermostRequest.IsPlainBody(text))
                    RecoverMessage("I couldn’t verify this draft. Try a single line of plain text.", text);
                else
                    ReviewBattle(new(chat.DisplayName, text, false, false, "Battle.net"), target, chat);
            }
            else if (continuation.Body is string body)
            {
                if (!text.StartsWith('@') || !MattermostRequest.ValidRecipient(text))
                {
                    awaitingDraft = continuation;
                    Note("Enter one Mattermost @username or press Esc to cancel.");
                }
                else
                {
                    Request.Clear();
                    await ResolveDraftAsync(target, new(text, body, continuation.Send), continuation.Workspace ?? workspace, token,
                        requireReview: continuation.RequireReview, onVerified: continuation.OnVerified);
                }
            }
            else if (!MattermostRequest.IsPlainBody(text))
            {
                awaitingDraft = continuation;
                Note("Use one line of plain text for your message.");
            }
            else
            {
                Request.Clear();
                await ReviewRecipientAsync(target, new(continuation.Recipient, text, continuation.Send), continuation.Workspace ?? workspace, token,
                    continuation.RequireReview, continuation.OnVerified);
            }
            return true;
        }

        string command = Commands.Normalize(text).TrimEnd('?');
        if (command is "what apps are open" or "which apps are open" or "what apps do i have open" or
            "show open apps" or "hvilke apper er åpne" or "hvilke apper har jeg åpne" or "vis åpne apper")
        {
            if (!preferences.Context) { Note("Enable active window recognition in General first."); return true; }
            var names = await Task.Run(() => AppEvidence.OpenApps(token).Select(n => AppEvidence.GameName(n) ?? n)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).Take(40).ToArray(), token);
            token.ThrowIfCancellationRequested();
            Reply(text, (requestLanguage == "no" ? "Synlige apper" : "Visible apps") + "\n" + string.Join(", ", names));
            return true;
        }
        if (command is "show performance" or "show timings" or "glide performance" or "vis ytelse")
        {
            Reply(text, timings.Describe());
            return true;
        }
        if (IsAccountRequest(command))
        {
            await ShowOutlookAccountsAsync(token, false);
            return true;
        }
        if (AsksAboutWindow(text))
        {
            if (!preferences.Context) Note("Turn on active window recognition in Settings → General.");
            else
            {
                var snapshot = await context.GetAsync(target, token);
                token.ThrowIfCancellationRequested();
                Reply(text, snapshot.Summary());
            }
            return true;
        }

        if (MattermostRequest.Parse(text, Same(target.Name ?? "", "Mattermost")) is { } message)
        {
            if (!preferences.Context)
                Note("Turn on active window recognition to find a Mattermost chat.");
            else if (message.Recipient == "")
            {
                if (!await TryScreenTaskAsync(target, text, token)) Note("Name one person in Mattermost and tell me what to write.");
            }
            else if (message.Body.Length == 0)
            {
                bool inChat = Same(target.Name ?? "", "Mattermost");
                if (inChat && workspace == null && handle != IntPtr.Zero)
                {
                    workspace = (await context.GetAsync(target, token)).Workspace;
                    token.ThrowIfCancellationRequested();
                }
                Request.Clear();
                Reveal();
                if (handle != IntPtr.Zero) { if (!IsActive) Activate(); Request.Focus(); }
                awaitingDraft = new(target, message.Recipient, Environment.TickCount64, workspace,
                    RequireReview: message.Send || inChat && workspace == null, Send: message.Send);
                Note(requestLanguage == "no" ? $"Hva vil du skrive til {message.Recipient} i Mattermost?" :
                    $"What would you like to write to {message.Recipient} in Mattermost?");
                if (spokenInput && preferences.Spoken && speaker.Available) Speak(Answer.Text);
            }
            else await ReviewRecipientAsync(target, message, workspace, token);
            return true;
        }

        if (!preferences.Context || Commands.BrowserShortcut(command) != null) return false;
        string phrase = Commands.Normalize(text).TrimEnd('?');
        Match find = Regex.Match(phrase, @"^(?:please )?(?:find|locate|highlight|where can i find|take me to|go to) (.+)$");
        if (!find.Success || find.Groups[1].Value.Contains('.') || phrase.Contains(" dot ") ||
            phrase.Contains(" tab") || phrase.Contains("://")) return false;
        var visible = await context.GetAsync(target, token);
        token.ThrowIfCancellationRequested();
        string[] matches = visible.Find(find.Groups[1].Value);
        if (matches.Length == 0) return false;
        await ChooseControlAsync(target, Route.Point, matches, token);
        return true;
    }

    private async Task ResolveControlAsync(Destination target, Decision decision, CancellationToken token)
    {
        if (preferences.Context)
        {
            var snapshot = await context.GetAsync(target, token);
            token.ThrowIfCancellationRequested();
            var names = snapshot.Find(decision.Detail);
            if (names.Length == 1 && Commands.DirectNavigation(decision, names[0]))
            {
                await PointAt(target, decision, token, direct: true);
                return;
            }
            if (names.Length > 0)
            {
                await ChooseControlAsync(target, decision.Route, names, token);
                return;
            }
        }
        await PointAt(target, decision, token, Commands.DirectNavigation(decision, decision.Detail));
    }

    private async Task ChooseControlAsync(Destination target, Route route, string[] names, CancellationToken token)
    {
        if (names.Length == 1)
        {
            await PointAt(target, new(route, names[0]), token);
            return;
        }
        pendingTarget = target;
        Review($"Which control in {target.Name}?");
        foreach (string name in names)
            Choice(name, () => Work("Checking control", current => PointAt(target, new(route, name), current)));
        Choice("Cancel", Cancel);
    }

    private async Task ReviewRecipientAsync(Destination target, MattermostRequest draft, string? workspace,
        CancellationToken token, bool requireReview = false, Action<bool>? onVerified = null)
    {
        var snapshot = Same(target.Name ?? "", "Mattermost") ? context.Peek(target) : null;
        workspace ??= snapshot?.Workspace;
        var saved = nameMemory.ForWorkspace(workspace);
        var pinned = saved.FirstOrDefault(item => item.Workspace != null && item.Scope == "Mattermost" &&
            item.Name.StartsWith('@') && !draft.Recipient.StartsWith('@') && Same(item.Alias, draft.Recipient));
        if (pinned != null)
        {
            await ResolveDraftAsync(target, draft with { Recipient = pinned.Name }, workspace, token, requireReview: requireReview, onVerified: onVerified);
            return;
        }
        string[] names = NameResolver.Suggest("Mattermost", draft.Recipient, snapshot?.Contacts ?? [], saved);
        // Suggestions help the user disambiguate. Only the live helper can establish the destination.
        if (names.Length == 0 || (names.Length == 1 && Same(names[0], draft.Recipient)))
        {
            await ResolveDraftAsync(target, draft, workspace, token, requireReview: requireReview, onVerified: onVerified);
            return;
        }
        pendingTarget = target;
        Review($"Who did you mean by “{draft.Recipient}” in Mattermost?");
        foreach (string name in names)
            Choice(name, () => Work("Finding chat…", current =>
                ResolveDraftAsync(target, draft with { Recipient = name }, workspace, current, draft.Recipient, requireReview, onVerified)));
        if (!names.Any(name => Same(name, draft.Recipient)))
            Choice($"Look for {draft.Recipient}", () => Work("Finding chat…", current =>
                ResolveDraftAsync(target, draft, workspace, current, requireReview: requireReview, onVerified: onVerified)));
        if (names.Length == 1 && !Same(names[0], draft.Recipient))
            Choice($"Remember {names[0]}…", () => Work("Verifying the chat…", current =>
                ResolveDraftAsync(target, draft with { Recipient = names[0] }, workspace, current, draft.Recipient, true, onVerified)));
        Choice("Cancel", Cancel);
    }

    private async Task ResolveDraftAsync(Destination original, MattermostRequest draft, string? workspace,
        CancellationToken token, string? heard = null, bool requireReview = false, Action<bool>? onVerified = null)
    {
        long started = Stopwatch.GetTimestamp();
        recoveryMessage = draft.Body;
        SetStatus($"Finding {draft.Recipient} in Mattermost…");
        Destination target = original;
        if (!Same(original.Name ?? "", "Mattermost"))
        {
            if (Desktop.Foreground() != original.Window && Desktop.Foreground() != handle)
                throw new InvalidOperationException("The active window changed. Ask again.");
            var open = FindMattermost();
            if (open == null || Desktop.Minimized(open.Value.Window))
            {
                if (refreshing != null) await AwaitCatalogAsync(refreshing, token);
                await apps.LaunchAsync("Mattermost", token);
                target = await WaitForMattermostAsync(token);
            }
            else
            {
                target = open.Value;
                if (!IsActive && Desktop.Foreground() == original.Window) Activate();
            }
        }
        destination = target;
        Executor.DraftPreview preview;
        try
        {
            preview = await draftEditor.PrepareAsync(target, draft, workspace, token);
        }
        catch (Executor.RecipientException error)
        {
            token.ThrowIfCancellationRequested();
            Request.Clear();
            timings.AskedForHandle();
            workspace ??= context.Peek(target)?.Workspace;
            awaitingDraft = new(target, draft.Recipient, Environment.TickCount64, workspace, draft.Body,
                requireReview || workspace == null || draft.Send, onVerified, Send: draft.Send);
            Note(draft.Recipient.StartsWith('@')
                ? $"I couldn’t verify {draft.Recipient} in this workspace. Check the @username or press Esc. I’ve kept your message."
                : $"{error.Message} Enter the exact @username. I’ve kept your message.");
            if (handle != IntPtr.Zero) { Activate(); Request.Focus(); }
            return;
        }
        token.ThrowIfCancellationRequested();
        if (workspace != null && !Same(preview.Workspace, workspace))
            throw new InvalidOperationException("The Mattermost workspace changed. Ask again.");
        if (draft.Recipient.StartsWith('@') && !Same(preview.Handle, draft.Recipient))
            throw new InvalidOperationException("The Mattermost username changed. Ask again.");

        async Task Place(bool send, CancellationToken current)
        {
            current.ThrowIfCancellationRequested();
            if (!preferences.Context || send && !draft.Send) throw new Executor.DeniedException();
            recoveryMessage = draft.Body;
            SetStatus($"Placing draft for {preview.Handle}…");
            bool verified = false;
            try
            {
                await draftEditor.PlaceAsync(target, preview, draft.Body, send, current);
                verified = true;
            }
            finally { timings.RecordPlacement(verified); }
            current.ThrowIfCancellationRequested();
            recoveryMessage = null;
            if (send)
            {
                SetStatus($"Sending to {preview.Handle}…");
                try { await draftEditor.SubmitAsync(target, preview, draft.Body, current); }
                catch (InvalidOperationException error)
                {
                    throw new InvalidOperationException("I couldn’t confirm submission. Check the chat before trying again.", error);
                }
                current.ThrowIfCancellationRequested();
            }
            onVerified?.Invoke(send);
            Done(send ? $"Submitted to {preview.Handle}" : $"Draft ready · {preview.Handle} · Unsent");
        }

        var action = MessagePolicy.Decide(draft.Send,
            review: requireReview || (!draft.Send && !preferences.AutoDraft) ||
                draft.Send && (heard != null || Commands.IsSensitiveRequest(draft.Body)));
        if (action != MessageAction.Review)
        {
            await Place(action == MessageAction.Send, token);
            timings.End(SessionTimings.Stage.Draft, started);
            return;
        }

        pendingTarget = target;
        Review($"{draft.Recipient}  ·  {preview.Handle}\n{preview.Workspace[8..]}\n\n{draft.Body}");
        Asked.Text = draft.Send ? "Check recipient and message" : "Draft · Unsent drafts can sync";
        Asked.Visibility = Visibility.Visible;
        if (draft.Send)
            Choice($"Send to {preview.Handle}", () => Work("Sending…", current => Place(true, current)), true);
        Choice("Place draft", () => Work("Placing draft…", current => Place(false, current)), !draft.Send);
        if (heard != null && !Same(heard, draft.Recipient)) OfferMapping("Mattermost", heard, preview.Handle, preview.Workspace);
        Choice("Edit", () =>
        {
            Cancel();
            Request.Text = draft.Body;
            Request.CaretIndex = Request.Text.Length;
            awaitingDraft = new(target, preview.Handle, Environment.TickCount64, preview.Workspace, RequireReview: true,
                OnVerified: onVerified, Send: draft.Send);
            Note($"Editing your message to {preview.Handle}. Press Enter to review.");
        });
        Choice("Cancel", Cancel);
    }

    private static Destination? FindMattermost()
    {
        Destination? found = null;
        var processes = Process.GetProcessesByName("Mattermost");
        try
        {
            foreach (var process in processes)
            {
                IntPtr window = process.MainWindowHandle;
                if (window == IntPtr.Zero) continue;
                if (found != null) throw new InvalidOperationException("Select one Mattermost window and ask again.");
                found = new Destination(window, process.Id, "Mattermost");
            }
        }
        finally { foreach (var process in processes) process.Dispose(); }
        return found;
    }

    private static async Task<Destination> WaitForMattermostAsync(CancellationToken token)
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (FindMattermost() is { } found && !Desktop.Minimized(found.Window) && Desktop.Foreground() == found.Window)
                return found;
            await Task.Delay(100, token);
        }
        throw new InvalidOperationException("Select your Mattermost workspace and ask again.");
    }
}
