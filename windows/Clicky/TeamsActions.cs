using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

public partial class Companion
{
    private static long Elapsed(long start) => (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;

    private void TraceFailure(Exception error, TeamsStep fallback, long start)
    {
        TeamsStep reason = error switch
        {
            TeamsLookupException lookup => lookup.Step,
            Executor.ForegroundException => TeamsStep.FocusDenied,
            Desktop.ReadTimeoutException or TimeoutException => TeamsStep.TimedOut,
            OperationCanceledException => TeamsStep.Cancelled,
            Executor.OccupiedChatException => TeamsStep.DraftDetected,
            _ => fallback
        };
        teamsTrace.Add(reason, milliseconds: Elapsed(start));
    }

    private async Task<TeamsChat> ReachTeamsAsync(string recipient, Destination before, CancellationToken token,
        TeamsChat? previousChat = null, RecentActivity? remembered = null)
    {
        long start = Stopwatch.GetTimestamp();
        teamsTrace.Add(recipient.Contains(' ') ? TeamsStep.FullName : TeamsStep.FirstName);
        var stage = TeamsStep.AppMissing;
        try
        {
            if (refreshing != null) await AwaitCatalogAsync(refreshing, token);
            var app = TeamsChat.Resolve(apps);
            var hint = Remembering && before == recentTarget ? recentHint : null;
            stage = TeamsStep.MissingWindow;
            teamsTrace.Add(TeamsStep.OpeningApp);
            bool switching = previousChat == null && !Same(before.Name ?? "", "ms-teams");
            Destination origin = before;
            if (switching && handle != IntPtr.Zero && Desktop.Foreground() == handle)
            {
                // Keep the command bar in front until Rust activates Teams. Restoring
                // an unrelated window here can hand the user's input back to it.
                origin = new Destination(handle, Environment.ProcessId, "Glide");
                teamsTrace.Add(TeamsStep.DirectSwitch);
            }
            else
            {
                if (switching) await Executor.Shared.PrepareSwitchAsync(token);
                await before.RestoreAsync(handle, token);
            }
            var target = previousChat == null ? await app.OpenAsync(origin, token) : before;
            if (!app.Matches(target)) throw new TeamsLookupException(TeamsStep.MissingWindow);
            destination = target;
            teamsTrace.Add(TeamsStep.AppReady, milliseconds: Elapsed(start));
            SetStatus("Checking Teams…");
            stage = TeamsStep.VerificationFailed;
            TeamsChat chat;
            if (previousChat == null)
                chat = await TeamsChat.OpenChatAsync(app, target, recipient, token,
                    remembered ?? (before == target ? hint : null), teamsTrace);
            else
            {
                // "Check again" only inspects the original conversation and editor.
                chat = await TeamsChat.ReadAsync(app, target, recipient, token, expected: previousChat.Recipient, trace: teamsTrace);
                if (chat.Scope != previousChat.Scope || chat.Editor != previousChat.Editor)
                    throw new TeamsLookupException(TeamsStep.WrongChat);
            }
            token.ThrowIfCancellationRequested();
            teamsTrace.Add(TeamsStep.Verified, milliseconds: Elapsed(start));
            timings.End(SessionTimings.Stage.Workflow, start);
            return chat;
        }
        catch (Exception error)
        {
            TraceFailure(error, stage, start);
            throw;
        }
    }

    // Teams requests stay local including incomplete drafts and ambiguous names.
    internal async Task HandleTeamsAsync(TeamsRequest request, Destination before, CancellationToken token,
        TeamsChat? previousChat = null)
    {
        pointed = null;
        lastWorkflow = null;
        if (request.Recipient.Length == 0 || request.Body.Length == 0)
        {
            teamsTrace.Add(TeamsStep.InvalidRequest);
            Note("Name one Teams contact and include the message after a dash.");
            return;
        }
        if (!preferences.Context)
        {
            teamsTrace.Add(TeamsStep.ContextOff);
            Note("Choose Enable window recognition in General to verify the chat.");
            return;
        }
        var chat = await ReachTeamsAsync(request.Recipient, before, token, previousChat);
        var target = destination;
        await WithVerifiedTeamsAsync(request, target, chat, previousChat != null, token, async (send, current) =>
        {
            await target.RestoreAsync(handle, current);
            await Executor.Shared.TeamsAsync(target, chat, request.Body, send, current);
        });
    }

    internal async Task WithVerifiedTeamsAsync(TeamsRequest request, Destination target, TeamsChat chat,
        bool rechecking, CancellationToken token, Func<bool, CancellationToken, Task> commit)
    {
        token.ThrowIfCancellationRequested();
        if (!TeamsChat.MatchesName(chat.Recipient, request.Recipient))
            throw new TeamsLookupException(TeamsStep.WrongChat);
        Request.Clear();
        teamsTrace.Add(chat.Occupied ? TeamsStep.DraftDetected : TeamsStep.Ready);
        if (chat.Occupied)
        {
            pendingTarget = target;
            Review($"Teams · {chat.Recipient}\nThere’s already a draft. I left it untouched.\n\n“{request.Body}”");
            Choice("Check again", () => Work("Checking Teams…", current =>
                HandleTeamsAsync(request, target, current, chat)));
            Choice("Cancel", Cancel);
            return;
        }

        long checkedAt = Environment.TickCount64;
        bool placed = false;
        async Task Place(bool send, CancellationToken current)
        {
            current.ThrowIfCancellationRequested();
            if (placed || Environment.TickCount64 - checkedAt > 60000 || !preferences.Context || send && !request.Send)
            {
                teamsTrace.Add(TeamsStep.Expired);
                throw new InvalidOperationException("The Teams review expired. Ask again.");
            }
            placed = true;
            recoveryMessage = request.Body;
            SetStatus(send ? "Sending in Teams…" : "Writing in Teams…");
            long start = Stopwatch.GetTimestamp();
            try
            {
                await commit(send, current);
                teamsTrace.Add(send ? TeamsStep.Submitted : TeamsStep.DraftPlaced, milliseconds: Elapsed(start));
            }
            catch (Exception error)
            {
                TraceFailure(error, send ? TeamsStep.SendFailed : TeamsStep.DraftFailed, start);
                throw;
            }
            current.ThrowIfCancellationRequested();
            recoveryMessage = null;
            context.Observe(default);
            lastWorkflow = (Environment.TickCount64, send ? "Teams accepted the send action." : "Verified a Teams draft.");
            Done(send ? "Submitted to Teams · " + chat.Recipient : "Draft in Teams · " + chat.Recipient);
        }

        var action = request.Action(preferences.AutoDraft, rechecking);
        if (action != MessageAction.Review)
        {
            await Place(action == MessageAction.Send, token);
            return;
        }
        pendingTarget = target;
        Review($"Teams · {chat.Recipient}\n“{request.Body}”");
        if (request.Send) Choice("Send to " + chat.Recipient, () => Work("Sending…", ct => Place(true, ct)), true);
        Choice("Place draft", () => Work("Writing…", ct => Place(false, ct)), !request.Send);
        Choice("Cancel", Cancel);
    }
}
