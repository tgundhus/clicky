using System;
using System.Linq;
using System.Threading;

namespace Clicky;

internal static class MeetingRosterChecks
{
    internal static void Run()
    {
        if (!MeetingRoster.IsRoster("Participants (4)") || !MeetingRoster.IsRoster("Deltakere i møtet") ||
            !MeetingRoster.IsRoster("Participant gallery") || !MeetingRoster.IsRoster("Huddle participants") ||
            MeetingRoster.IsRoster("Chat participants") || MeetingRoster.IsRoster("Participants in the lobby") ||
            MeetingRoster.IsRoster("Captions") || !MeetingRoster.Excluded("Meeting chat") ||
            !MeetingRoster.Excluded("Direkteteksting") || !MeetingRoster.Excluded("Live captions"))
            throw new Exception("Only a visible meeting roster or gallery can identify participants.");

        var roster = MeetingRoster.Resolve([("Ola Nordmann (du)", "Dempet"),
            ("Åse Øst, Arrangør, E-post: Ase@EXAMPLE.org", "Snakker nå"),
            ("Jean-Luc O’Neill, unmuted", ""), ("Zoë", "Not speaking")]);
        if (!roster.SequenceEqual([new MeetingParticipant("Åse Øst", "ase@example.org", true),
            new("Jean-Luc O’Neill", null, false), new("Zoë", null, false)]) ||
            MeetingRoster.Resolve([("Speaking: Anna", "")]) is not [{ Name: "Anna", Speaking: true }] ||
            MeetingRoster.Resolve([("Åse snakker nå", "")]) is not [{ Name: "Åse", Speaking: true }] ||
            MeetingRoster.Resolve([("Jane Doe, Speaking", "Email: jane@example.org"), ("You", "muted")])
                is not [{ Name: "Jane Doe", Identity: "jane@example.org", Speaking: true }])
            throw new Exception("Expected only explicitly identified remote participants and speaking cues.");

        static void Reject(params (string, string)[] rows)
        {
            if (MeetingRoster.Resolve(rows).Length != 0) throw new Exception("An ambiguous roster was accepted.");
        }
        var localTurn = MeetingRoster.Resolve([("You", "Speaking"), ("Ola", "Unmuted")]);
        if (localTurn is not [{ Name: "Ola", Speaking: false }])
            throw new Exception("A local turn must separate remote turns without identifying the local speaker.");
        Reject(("You", "Speaking"), ("Ola", "Speaking"));
        var remoteTurn = MeetingRoster.Resolve([("You", "Unmuted"), ("Ola", "Speaking")]);
        var alternating = new SpeakerNames();
        foreach (int second in new[] { 1, 2, 4, 7, 8 })
            alternating.Observe(TimeSpan.FromSeconds(second), second == 4 ? localTurn : remoteTurn);
        if (alternating.Resolve([new(TimeSpan.Zero, TimeSpan.FromSeconds(3), 1),
                new(TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(9), 1)], "Slack",
                new SpeakerMemory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "unused.bin")))
            is not [{ Number: 1, Name: "Ola", Identity: null }])
            throw new Exception("Two remote turns in a one-to-one call were collapsed into one.");
        Reject(("Ola (You)", ""), ("Ola is speaking", ""));
        Reject(("Åse", "Snakker"), ("A\u030ase", "Dempet"));
        Reject(("Ola", "Snakker"), ("Åse", "Active speaker"));
        Reject(("Ola", "Speaking"), ("ola", "Muted"));
        Reject(("Ola, E-post: a@example.org", "Snakker"), ("Anna", "Email: A@example.org"));
        Reject(("Ola, muted", "Speaking"));
        Reject(("Ola", "Was speaking"));
        Reject(("Anonymous", "Speaking"));
        Reject(("Ukjent taler", "Snakker"));
        Reject(("Ola", "Email: not-an-email"));
        Reject(("Ola", "participant-123"));
        Reject(("Ola <a@example.org>", "Speaking"));
        Reject(("Ola\nAnna", "Speaking"));
        Reject(("Ola: this is a message", "Speaking"));
        Reject(Enumerable.Range(1, 65).Select(i => (new string('a', i), "")).ToArray());
        if (MeetingRoster.ValidName("Åse ") || MeetingRoster.ValidName("Åse\n") || MeetingRoster.ValidName(""))
            throw new Exception("An invalid profile name was accepted.");

        // A delayed UIA provider retains only the roster slot after cancellation.
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        var stalled = Desktop.ReadRosterAsync(_ =>
        {
            entered.Set();
            release.Wait(3000);
            done.Set();
            return 1;
        }, cancel.Token);
        try
        {
            if (!entered.Wait(2000)) throw new Exception("Roster worker did not start.");
            cancel.Cancel();
            try { stalled.GetAwaiter().GetResult(); throw new Exception("Roster cancellation was ignored."); }
            catch (OperationCanceledException) { }
            try
            {
                Desktop.ReadRosterAsync(_ => 2, default).GetAwaiter().GetResult();
                throw new Exception("An unfinished UIA read released its slot early.");
            }
            catch (Desktop.ReadBusyException) { }
            if (!Desktop.ReadAsync(42, _ => true, default, background: true).GetAwaiter().GetResult())
                throw new Exception("An optional speaker lookup obstructed call verification.");
        }
        finally
        {
            release.Set();
            done.Wait(2000);
        }
        Console.WriteLine("Meeting roster, speaker ambiguity and UIA slot isolation checks passed.");
    }
}
