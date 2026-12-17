using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

// Opt-in readback only. Never pass chat text, account details or handles to a provider.
internal static class LiveTeamsChecks
{
    // Explicit, read-only shape check. The indexed Teams app must have exactly
    // one visible top-level window. This path cannot select, draft or send.
    internal static async Task DiagnoseAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var index = new AppCatalog();
        await index.RefreshAsync();
        var app = TeamsChat.Resolve(index);
        var target = await app.ExistingAsync(deadline.Token) ?? throw new InvalidOperationException("No visible Teams app.");
        var trace = new TeamsTrace();
        var clock = Stopwatch.StartNew();
        try
        {
            var choice = await Desktop.ReadAsync(target.Window, ct =>
                TeamsChat.Inspect(target.Window, "Johan", ct, null, trace), deadline.Token);
            if (target != await app.ExistingAsync(deadline.Token)) throw new TeamsLookupException(TeamsStep.MissingWindow);
            trace.Add(choice.Active ? TeamsStep.ActiveChat : TeamsStep.WrongChat, milliseconds: clock.ElapsedMilliseconds);
        }
        catch (TeamsLookupException error)
        {
            trace.Add(error.Step, milliseconds: clock.ElapsedMilliseconds);
            throw;
        }
        finally { Console.WriteLine(trace.Describe()); }
    }

    internal static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        using var model = new IntentModel();
        var index = new AppCatalog();
        await Task.WhenAll(index.RefreshAsync(), model.WarmAsync());
        var app = TeamsChat.Resolve(index);
        var request = TeamsRequest.Parse("Åpne Teams, send en melding til Johan - kommer du inn?", false);
        if (request is not { Send: true, Recipient: "Johan", Body: "kommer du inn?" }) throw new Exception("Incorrect route.");
        var timer = Stopwatch.StartNew();
        var score = await model.RankScreenAsync("Åpne Teams, send en melding til Johan - kommer du inn?", "Microsoft Teams",
            ["Write a private chat message", "Start a meeting", "Open the calendar"], token);
        Console.WriteLine($"Veya English on Norwegian test. Choice {score?.Index.ToString() ?? "abstain"}, confidence {score?.Confidence:F4}, {timer.ElapsedMilliseconds} ms.");
        Console.WriteLine("Waiting for the indexed Teams app to be active.");
        await Executor.Shared.WarmAsync();
        var target = Destination.Capture(IntPtr.Zero, default);
        while (!app.Matches(target))
        {
            await Task.Delay(80, token);
            target = Destination.Capture(IntPtr.Zero, default);
        }
        // Exercise the same foreground matcher as the opt-in observer without
        // enabling history, opening the user's caches or persisting a visit.
        timer.Restart();
        string? observedApp = await index.ObserveAppAsync(target, token);
        if (observedApp != app.Name || !RecentMemory.ValidAppName(observedApp))
            throw new Exception("The active Teams window did not resolve to its unique indexed app.");
        Console.WriteLine($"Identified the active Teams app in {timer.Elapsed.TotalMilliseconds:F2} ms. No history written.");
        timer.Restart();
        var choice = await Desktop.ReadAsync(target.Window, ct =>
            TeamsChat.Inspect(target.Window, request.Recipient, ct, null, null), token);
        if (!choice.Active) throw new Exception("Unique match found in the sidebar. Read-only verification requires that chat to be open.");
        timer.Restart();
        var chat = await TeamsChat.ReadAsync(app, target, request.Recipient, token, choice.Row.Workspace, choice.Row.Recipient);
        long first = timer.ElapsedMilliseconds;
        var observation = await RecentActivity.ReadAsync(target, token);
        if (observation is not { App: "teams" } || observation.Name != chat.Recipient)
            throw new Exception("The transient recent-chat hint did not match the active chat.");
        long observed = timer.ElapsedMilliseconds;
        if (chat != await TeamsChat.ReadAsync(app, target, request.Recipient, token, observation.Scope, observation.Name)) throw new Exception("Unstable Teams evidence.");
        long second = timer.ElapsedMilliseconds;
        bool occupied = false;
        try { await Executor.Shared.CheckTeamsAsync(target, chat, token); }
        catch (Executor.OccupiedChatException) { occupied = true; }
        if (chat.Occupied != occupied) throw new Exception("Teams draft checks did not agree.");
        Console.WriteLine($"Verified Teams direct chat. Cold read {first} ms, observation {observed - first} ms, with hint {second - observed} ms, Rust {timer.ElapsedMilliseconds - second} ms. Existing draft={chat.Occupied}. No edits or provider calls.");
    }
}
