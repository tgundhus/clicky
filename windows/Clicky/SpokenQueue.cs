using System;
using System.Collections.Generic;
using System.Linq;

namespace Clicky;

// Commands spoken while Glide still works on an earlier one wait here and run in the order they were said.
internal sealed class SpokenQueue
{
    internal const int Capacity = 12;
    private readonly List<(string Text, string? Language, long Paused)> waiting = new();
    // Commands split from one sentence share a number. When one of them fails, the rest of that sentence is dropped.
    private readonly List<int> groups = new();
    private int lastGroup;

    internal int NewGroup() => ++lastGroup;
    // The sentence that the command handed out last belongs to, or 0.
    internal int Running { get; private set; }

    internal int DropRest(int group)
    {
        if (group == 0) return 0;
        int dropped = 0;
        for (int index = waiting.Count - 1; index >= 0; index--)
            if (groups[index] == group)
            {
                waiting.RemoveAt(index);
                groups.RemoveAt(index);
                dropped++;
            }
        return dropped;
    }
    private string lastHeard = "";
    private long lastHeardTime;

    // The recogniser sometimes reports one sentence twice. The same words again within three seconds are one command.
    internal bool Repeats(string text, long now)
    {
        string heard = Commands.Normalize(text);
        bool repeated = heard.Length > 0 && heard == lastHeard && now - lastHeardTime < 3000;
        lastHeard = heard;
        lastHeardTime = now;
        return repeated;
    }

    // "No, open Outlook instead": the command still waiting at the end is the one being corrected.
    internal bool ReplaceLast(string text, string? language, long paused)
    {
        if (waiting.Count == 0) return false;
        waiting[^1] = (text, language, paused);
        groups[^1] = 0;
        return true;
    }

    internal int Count => waiting.Count;

    internal bool Add(string text, string? language, long paused, int group = 0)
    {
        if (waiting.Count >= Capacity) return false;
        waiting.Add((text, language, paused));
        groups.Add(group);
        return true;
    }

    internal (string Text, string? Language, long Paused) Next()
    {
        var next = waiting[0];
        Running = groups[0];
        waiting.RemoveAt(0);
        groups.RemoveAt(0);
        return next;
    }

    internal void Clear()
    {
        waiting.Clear();
        groups.Clear();
    }

    // Shown beside the running command, so the user sees that what they said next was heard.
    internal string Describe(string status)
    {
        if (waiting.Count == 0) return status;
        var kinds = waiting.Select(item => SpokenInput.Name(SpokenInput.Classify(item.Text))).Distinct().ToArray();
        return kinds.Length == 1 && kinds[0] != "command" ? $"{status} · {waiting.Count} queued ({kinds[0]})" : $"{status} · {waiting.Count} queued";
    }
}
