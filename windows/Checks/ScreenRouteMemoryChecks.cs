using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Clicky;

internal static class ScreenRouteMemoryChecks
{
    private static readonly Destination App = new(4119, 5572, "Studio");
    private const string Goal = "Focus the starting location";

    private sealed class Surface(Destination target, bool moved = false) : IScreenSurface
    {
        private readonly ScreenNode route = new("Route", "tab", moved ? "44" : "10",
            new Rect(moved ? 75 : 5, 5, 100, 30), "ready", "select");
        private readonly ScreenNode field = new("Starting location code", "field", "52", new Rect(4, 35, 120, 30), "ready", "focus");
        internal ScreenNode Other = new("Budget", "tab", "33", new Rect(220, 5, 120, 30), "ready", "select");
        internal int Inputs, Calls, Reads, Ranks;
        internal bool FailLast;
        internal Action? OnProvider;
        public Destination Foreground() => target;

        public Task<ScreenNode[]> ReadAsync(Destination current, CancellationToken token)
        {
            Reads++;
            ScreenNode[] items = Inputs == 0 ? [route, Other] :
                [route with { State = "selected", Operation = null }, Other,
                    Inputs == 1 ? field : field with { State = "focused", Operation = null }];
            if (moved) Array.Reverse(items);
            return Task.FromResult(items);
        }

        public Task NavigateAsync(Destination current, ScreenNode control, CancellationToken token)
        {
            if (control != (Inputs++ == 0 ? route : field)) throw new Exception("Stale control or wrong action.");
            if (FailLast && Inputs == 2) throw new InvalidOperationException("Missing receipt.");
            return Task.CompletedTask;
        }

        internal async Task CheckAsync(ScreenRouteMemory? memory, int expectedCalls, string goal = Goal,
            bool success = true, bool provider = true)
        {
            Task<string> Ask(string instructions, string payload, CancellationToken token)
            {
                Calls++;
                OnProvider?.Invoke();
                using var json = JsonDocument.Parse(payload);
                var label = Inputs == 0 ? route.Label : field.Label;
                var id = json.RootElement.GetProperty("controls").EnumerateArray()
                    .Single(c => c.GetProperty("label").GetString() == label).GetProperty("id").GetInt32();
                return Task.FromResult(JsonSerializer.Serialize(new { next = id, final = Inputs == 1 }));
            }
            var local = new LocalScreenChoice((_, _, _, _) =>
            {
                Ranks++;
                return Task.FromResult<(int, double)?>(null);
            }, []);
            var runner = new ScreenPlanRunner(this, provider ? Ask : null, local: local, memory: memory);
            var result = await runner.RunAsync(target, goal, _ => { }, default);
            if (Calls != expectedCalls || success != (result.Failure == null && !result.NeedsProvider) ||
                success && (result.Verified != 2 || Inputs != 2 || Reads < 5))
                throw new Exception($"Unexpected screen cache result. Calls {Calls}, actions {Inputs}, {result.Failure}");
        }
    }

    internal static async Task RunAsync()
    {
        var memory = new ScreenRouteMemory();
        var first = new Surface(App);
        await first.CheckAsync(memory, 2);
        var repeat = new Surface(App, moved: true);
        await repeat.CheckAsync(memory, 0, "FOCUS   the starting location.");
        if (first.Ranks != 1 || repeat.Ranks != 0)
            throw new Exception($"Unexpected Veya calls. First run {first.Ranks}, cached run {repeat.Ranks}.");
        await new Surface(App).CheckAsync(null, 2);
        var offline = new Surface(App);
        await offline.CheckAsync(memory, 0, success: false, provider: false);
        if (offline.Inputs != 0) throw new Exception("A route survived revocation of provider access.");

        await new Surface(App with { Window = 120 }).CheckAsync(memory, 2);
        await new Surface(App with { ProcessId = 215 }).CheckAsync(memory, 2);
        await new Surface(App with { Name = "Other" }).CheckAsync(memory, 2);
        await new Surface(App).CheckAsync(memory, 2, "Focus the origin");
        var changed = new Surface(App);
        changed.Other = changed.Other with { Label = "Travel costs" };
        await changed.CheckAsync(memory, 2);
        memory.Clear();
        await new Surface(App) { FailLast = true }.CheckAsync(memory, 2, success: false);
        await new Surface(App).CheckAsync(memory, 2);
        memory.Clear();
        var revoked = new Surface(App) { OnProvider = memory.Clear };
        await revoked.CheckAsync(memory, 1, success: false);
        if (revoked.Inputs != 0) throw new Exception("The revoked provider action ran.");
        await new Surface(App).CheckAsync(memory, 2);

        var candidate = changed.Other;
        string Key(List<string> prior) => ScreenRouteMemory.Key(App, Goal, 0, prior, [candidate], [candidate]);
        if (Key(["Expanded tools"]) == Key(["Selected tools"])) throw new Exception("Interchanged route history.");
        long epoch = memory.Generation;
        memory.Clear();
        memory.Commit(epoch, [new(Key([]), ScreenRouteMemory.Control(candidate), true)]);
        if (memory.Find(memory.Generation, Key([]), [candidate]) != null)
            throw new Exception("An old callback restored a cleared route.");
        Console.WriteLine("Verified screen route memory. First run 2 provider calls, repeat 0. Changed and incomplete runs stayed isolated.");
    }
}
