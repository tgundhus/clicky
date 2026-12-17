using System;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

// Opt-in navigation only. Never type, select a recipient, inspect the query, or invoke Go.
// The test sends a fixed request and public UI strings to a local model only.
internal static class LiveMattermostPlanChecks
{
    internal static async Task RunAsync(Preferences? connection)
    {
        if (connection is { ServerSelected: false }) throw new InvalidOperationException("A loopback model is required.");
        using var model = new IntentModel();
        if (connection == null) await model.WarmAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        var surface = new ScreenSurface();
        await Executor.Shared.WarmAsync();
        Console.WriteLine("Waiting for the Mattermost desktop window.");
        Destination target;
        do
        {
            await Task.Delay(100, token);
            target = surface.Foreground();
        } while (!string.Equals(target.Name, "Mattermost", StringComparison.OrdinalIgnoreCase));

        var before = await surface.ReadAsync(target, token);
        bool picker = before.Any(n => n.Operation == "picker");
        if (!picker && before is not [{ Operation: "people_focus", Role: "people" }])
            throw new InvalidOperationException(before is [{ Role: "people", State: "focused" }]
                ? "Search already has focus. Use a different focus inside the dialog for the test."
                : "No unique Mattermost picker or people field.");
        int calls = 0;
        LocalScreenChoice? local = connection == null ? new(async (goal, app, options, ct) =>
        {
            calls++;
            var result = await model.RankScreenAsync(goal, app, options, ct);
            Console.WriteLine($"Local Veya choice score {result?.Confidence:F4}.");
            return result;
        }, []) : null;
        var runner = new ScreenPlanRunner(surface, (instructions, payload, ct) =>
        {
            if (connection == null) throw new Exception("A local-only test reached an AI provider.");
            using var json = JsonDocument.Parse(payload);
            foreach (var item in json.RootElement.GetProperty("controls").EnumerateArray())
            {
                if (item.GetProperty("label").GetString() is not ("Write a direct message" or "Search for people"
                    or "Channel files" or "Channel menu" or "Find channels"))
                    throw new InvalidOperationException("Unexpected screen text. No request made.");
            }
            calls++;
            return ScreenTransport.AskAsync(connection, instructions, payload, ct);
        }, local: local);
        string request = picker ? "Bring up the person chooser for a new direct message." :
            local != null ? "Put the cursor in the people search box." :
            "Put keyboard focus in the person lookup so I can choose a conversation partner.";
        var timer = Stopwatch.StartNew();
        var result = await runner.RunAsync(target, request, _ => { }, token);
        long elapsed = timer.ElapsedMilliseconds;
        if (calls == 0 || result.Verified is < 1 or > 2 || result.Failure != null || result.NeedsProvider ||
            await surface.ReadAsync(target, token) is not [{ Role: "people", State: "focused", Label: "Search for people" }])
            throw new InvalidOperationException($"Mattermost verified {result.Verified}/1 in {calls} turns. {result.Failure}");
        Console.WriteLine($"Mattermost verified {(picker ? "picker open" : "existing picker focus")} in {elapsed} ms, " +
            $"{calls} {(local != null ? "Veya" : "local provider")} turn(s). Independent focused people search readback passed.");
    }
}
