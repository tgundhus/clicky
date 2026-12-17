using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal sealed record SpeakerMatch(int Number, string Name, string? Identity, string? Alias);

// A speaker number is meaningful only for one recording. Reconcile fresh visual
// indicators with the call track before even looking in the alias store.
internal sealed class SpeakerNames
{
    private sealed record Cue(TimeSpan At, MeetingParticipant Person, int Run);
    private readonly List<Cue> cues = [];
    private MeetingParticipant? active;
    private int run;
    private static readonly TimeSpan Margin = TimeSpan.FromMilliseconds(550);

    internal async Task WatchAsync(Func<CancellationToken, Task<MeetingParticipant[]>> read,
        Func<TimeSpan> elapsed, CancellationToken token)
    {
        try
        {
            int misses = 0;
            while (!token.IsCancellationRequested)
            {
                var before = elapsed();
                var rows = await read(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var after = elapsed();
                if (after - before <= TimeSpan.FromMilliseconds(500)) Observe(before + (after - before) / 2, rows);
                // Back off when the app doesn't expose a visible roster.
                if (rows.Length > 0) misses = 0;
                await Task.Delay(rows.Length == 0 && ++misses >= 4 ? 3000 : 650, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { cues.Clear(); } // An optional UI reader must never abort audio.
    }

    internal void Observe(TimeSpan at, MeetingParticipant[] rows)
    {
        if (rows.Length == 0 || at < TimeSpan.Zero || cues.Count >= 45000 ||
            cues.Count > 0 && at - cues[^1].At < TimeSpan.FromMilliseconds(500)) return;
        MeetingParticipant? person = null;
        foreach (var row in rows)
        {
            if (!row.Speaking) continue;
            if (person != null) return;
            person = row;
        }
        // Missing observations do not turn a frozen highlight into a new run.
        if (person != active) { active = person; run++; }
        if (person != null && SpeakerMemory.ValidName(person.Name)) cues.Add(new(at, person, run));
    }

    internal SpeakerMatch[] Resolve(SpeakerTurn[] turns, string app, SpeakerMemory memory)
    {
        if (turns.Length == 0 || cues.Count < 4) return [];
        var ordered = turns.OrderBy(t => t.Start).ToArray();
        var votes = new Dictionary<int, List<Cue>>();
        int first = 0;
        foreach (var cue in cues)
        {
            var left = cue.At - Margin;
            var right = cue.At + Margin;
            while (first < ordered.Length && ordered[first].End <= left) first++;
            if (first == ordered.Length) break;
            var turn = ordered[first];
            if (turn.Start > left || turn.End < right || turn.Speaker is < 1 or > 4 ||
                first + 1 < ordered.Length && ordered[first + 1].Start < right) continue;
            if (!votes.TryGetValue(turn.Speaker, out var list)) votes[turn.Speaker] = list = [];
            list.Add(cue);
        }

        var matches = new List<SpeakerMatch>();
        foreach (var (number, evidence) in votes.OrderBy(v => v.Key))
        {
            // Two independent speaking runs, each with repeated samples. A
            // conflicting vote vetoes both split voices and merged identities.
            var person = evidence[0].Person;
            if (evidence.Any(c => c.Person != person) ||
                evidence.GroupBy(c => c.Run).Count(group => group.Count() >= 2) < 2 ||
                votes.Any(v => v.Key != number && v.Value.Any(c =>
                    string.Equals(c.Person.Name, person.Name, StringComparison.OrdinalIgnoreCase) ||
                    person.Identity != null && string.Equals(c.Person.Identity, person.Identity, StringComparison.OrdinalIgnoreCase))))
                continue;
            string? alias = person.Identity == null ? null : memory.Find(app, person.Identity, person.Name);
            matches.Add(new(number, person.Name, person.Identity, alias));
        }
        return matches.ToArray();
    }
}
