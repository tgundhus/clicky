using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Clicky;

// One instance per automatic planning grant. Only digests and a continuation
// flag survive a successful run. Every lookup resolves a new live control.
internal sealed class ScreenRouteMemory
{
    internal readonly record struct Choice(string Key, string Control, bool Final);

    private const int Capacity = 64;
    private readonly Lock gate = new();
    private readonly Dictionary<string, Choice> routes = new(StringComparer.Ordinal);
    private readonly Queue<string> order = new();
    private long generation;
    internal long Generation => Volatile.Read(ref generation);

    internal void Clear()
    {
        lock (gate)
        {
            Interlocked.Increment(ref generation);
            routes.Clear();
            order.Clear();
        }
    }

    private static string Describe(ScreenNode n) => $"{n.Label}\0{n.Role}\0{n.State}\0{n.Operation}";
    internal static string Control(ScreenNode node) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Describe(node))));

    internal static string Key(Destination target, string goal, int clause, List<string> verified,
        ScreenNode[] screen, ScreenNode[] offered) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            target.Name, target.ProcessId, window = target.Window.ToInt64(),
            goal = Commands.Normalize(goal), clause, verified,
            visible = screen.Select(Describe).Order(StringComparer.Ordinal),
            choices = offered.Select(Describe).Order(StringComparer.Ordinal)
        })));

    internal (ScreenNode Control, bool Final)? Find(long session, string key, ScreenNode[] offered)
    {
        Choice choice;
        lock (gate)
            if (generation != session || !routes.TryGetValue(key, out choice)) return null;
        var matches = offered.Where(node => Control(node) == choice.Control).Take(2).ToArray();
        return matches is [var current] ? (current, choice.Final) : null;
    }

    internal void Commit(long session, List<Choice> verified)
    {
        lock (gate)
        {
            if (generation != session) return;
            foreach (var choice in verified)
            {
                if (routes.ContainsKey(choice.Key)) continue;
                if (routes.Count >= Capacity) routes.Remove(order.Dequeue());
                routes.Add(choice.Key, choice);
                order.Enqueue(choice.Key);
            }
        }
    }
}
