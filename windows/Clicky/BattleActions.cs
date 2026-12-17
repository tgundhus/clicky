using System;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

public partial class Companion
{
    internal Func<string, CancellationToken, Task<BattleMatch?>>? FindChatForCheck { get; set; }

    private void MessageHelp()
    {
        ClearConversation();
        Note(requestLanguage == "no"
            ? "Oppgi én person og skriv meldingen etter et kolon. Ingenting ble sendt."
            : "Name one person and put the message after a colon. Nothing was sent.");
    }

    private Task<BattleMatch?> FindChatAsync(string name, CancellationToken token) =>
        handle == 0 && FindChatForCheck != null ? FindChatForCheck(name, token) : BattleChat.FindAsync(name, token);

    private async Task<bool> TryChatAsync(ChatIntent request, Destination before, string? workspace, CancellationToken token)
    {
        string? app = request.App ?? MessagePolicy.Channel(before.Name);
        // Preserve the existing app-specific handlers for commands that already name a destination.
        if (app is "Teams" or "Mattermost" && !request.Paraphrased) return false;

        ClearConversation();
        if (!preferences.Context)
        {
            Note("Choose Enable window recognition in General to verify a chat. Nothing was shared.");
            return true;
        }
        Task Teams(CancellationToken ct) =>
            HandleTeamsAsync(new(request.Recipient, request.Body, request.Send, RequireReview: true), before, ct);
        Task Mattermost(CancellationToken ct) => ReviewRecipientAsync(before, new(request.Recipient, request.Body),
            workspace, ct, requireReview: true);
        if (app == "Teams") { await Teams(token); return true; }
        if (app == "Mattermost") { await Mattermost(token); return true; }

        var chat = app is null or "Battle.net" ? await FindChatAsync(request.Recipient, token) : null;
        token.ThrowIfCancellationRequested();
        if (chat == null)
        {
            string reason = app switch
            {
                null => $"I couldn’t verify a unique open chat with {request.Recipient}.",
                "Battle.net" => $"Open a separate Battle.net chat with {request.Recipient} and try the full name.",
                _ => $"I can’t verify the recipient in {app} yet."
            };
            if (request.Body.Length == 0) { Note(reason); return true; }
            RecoverMessage($"{reason}\n“{request.Body}”", request.Body);
            if (app == null)
            {
                pendingTarget = before;
                Choice("Check Teams", () => Work("Checking Teams…", Teams));
                Choice("Mattermost draft", () => Work("Finding chat…", Mattermost));
            }
            return true;
        }

        if (request.Body.Length == 0)
        {
            Request.Clear();
            awaitingDraft = new(before, chat.DisplayName, Environment.TickCount64, null, Battle: chat);
            Note(requestLanguage == "no" ? $"Hva vil du skrive til {chat.DisplayName} på Battle.net?" :
                $"What would you like to write to {chat.DisplayName} on Battle.net?");
            if (handle != 0) { if (!IsActive) Activate(); Request.Focus(); }
            return true;
        }
        var action = BattleAction(request, before, chat, preferences.AutoDraft);
        if (action == MessageAction.Review) ReviewBattle(request, before, chat);
        else
        {
            Request.Clear();
            await PlaceBattleAsync(request, before, chat, action == MessageAction.Send, token);
        }
        return true;
    }

    internal static MessageAction BattleAction(ChatIntent request, Destination before, BattleMatch chat, bool autoDraft)
    {
        // A visible chat in another window is a suggestion, not a destination.
        bool scoped = request.App == "Battle.net" || request.App == null && before == chat.Target;
        return MessagePolicy.Decide(request.Send, !request.Paraphrased, !scoped || !request.Send && !autoDraft ||
            Commands.IsSensitiveRequest(request.Body));
    }

    private async Task PlaceBattleAsync(ChatIntent request, Destination before, BattleMatch chat, bool send, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        recoveryMessage = request.Body;
        if (!preferences.Context || send && !request.Send || BattleChat.Unique(request.Recipient, [chat]) != chat)
            throw new InvalidOperationException("The chat changed. Nothing was sent.");
        var foreground = Desktop.Foreground();
        if (handle == 0 || !CanUseTranscript(before, destination, handle, foreground))
            throw new InvalidOperationException("The active window changed. Nothing was sent.");
        var origin = foreground == handle ? new Destination(handle, Environment.ProcessId, "Glide") : before;
        if (origin == before && origin != chat.Target) await Executor.Shared.PrepareSwitchAsync(token);
        SetStatus(send ? "Sending in Battle.net…" : "Writing in Battle.net…");
        await Executor.Shared.BattleAsync(origin, chat, request.Body, send, token);
        token.ThrowIfCancellationRequested();
        recoveryMessage = null;
        destination = chat.Target;
        context.Observe(default);
        Done((send ? "Submitted to Battle.net · " : "Draft in Battle.net · ") + chat.DisplayName);
    }

    private void ReviewBattle(ChatIntent request, Destination before, BattleMatch chat)
    {
        Request.Clear();
        pendingTarget = before;
        long checkedAt = Environment.TickCount64;
        bool placed = false;
        void Place(bool send) => Work("Checking Battle.net…", async token =>
        {
            recoveryMessage = request.Body;
            if (placed || !preferences.Context || send && !request.Send || Environment.TickCount64 - checkedAt >= 60000 ||
                await FindChatAsync(request.Recipient, token) != chat)
                throw new InvalidOperationException("The chat changed or the review expired. Nothing was sent.");
            token.ThrowIfCancellationRequested();
            placed = true;
            await PlaceBattleAsync(request, before, chat, send, token);
        });

        bool no = requestLanguage == "no";
        Review($"Battle.net · {chat.DisplayName}\n“{request.Body}”");
        if (request.Send) Choice((no ? "Send til " : "Send to ") + chat.DisplayName, () => Place(true), true);
        Choice(no ? "Legg inn utkast" : "Place draft", () => Place(false), !request.Send);
        Choice("Cancel", Cancel);
    }
}
