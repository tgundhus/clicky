using System;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class MeetingTargetChecks
{
    internal static async Task RunAsync()
    {
        const string teamsId = "MSTeams_8wekyb3d8bbwe!MSTeams";
        const string slackId = "com.tinyspeck.slackdesktop_8yrtsj140pw4g!Slack";
        if (MeetingTarget.Identify("MS-TEAMS.EXE", _ => false, () => teamsId) != "Teams" ||
            MeetingTarget.Identify("ms-teams.exe", _ => true, () => slackId) != null ||
            MeetingTarget.Identify("Zoom.exe", s => s == "Zoom Video Communications, Inc.", () => null) != "Zoom" ||
            MeetingTarget.Identify("slack.exe", s => s == "Slack Technologies, LLC", () => null) != "Slack" ||
            MeetingTarget.Identify("Slack.exe", _ => false, () => slackId) != "Slack" ||
            MeetingTarget.Identify("Slack.exe", _ => false, () => slackId + ".test") != null ||
            MeetingTarget.Identify("Slack.exe", _ => false, () => teamsId) != null ||
            MeetingTarget.Identify("Discord.exe", _ => false, () => teamsId) != null ||
            MeetingTarget.Identify("msedgewebview2.exe", _ => true, () => teamsId) != null ||
            MeetingTarget.Identify("chrome.exe", _ => true, () => slackId) != null ||
            await MeetingTarget.FindAsync(new(1, 32, "msedge"), default) != null)
            throw new Exception("Meeting capture must require the native app identity.");

        var source = new MeetingTarget(101, 40, 42, "Teams");
        var slack = source with { App = "Slack" };
        if (slack.Bind([(45, "Leave huddle (Ctrl+Shift+H)", "1"), (45, "Mute (Ctrl+Shift+Space)", "2")]) == null ||
            slack.Bind([(45, "Leave huddle", "1"), (45, "Unmute microphone (Ctrl + Shift + Spacebar)", "2")]) == null ||
            slack.Bind([(45, "Legg på", "1"), (45, "Opphev demping (Ctrl + Skift + Mellomrom)", "2")]) == null ||
            slack.Bind([(45, "Leave huddle", "1"), (45, "Mute notifications (Ctrl+Shift+Space)", "2")]) != null)
            throw new Exception("Slack huddle microphone shortcuts were misclassified.");
        foreach (string phrase in new[] { "Record this Slack huddle", "Record my huddle in Slack", "Record the huddle" })
            if (MeetingRequest.Parse(phrase) != new MeetingRequest(MeetingAction.Record, false, "slack"))
                throw new Exception("Huddle must target the Slack call.");
        if (MeetingRequest.Parse("Record a Slack huddle in Teams")?.Action != MeetingAction.Help ||
            MeetingRequest.Parse("Stop recording this huddle")?.Action != MeetingAction.Stop)
            throw new Exception("Huddle commands must respect conflicting apps and stop requests.");
        using (var release = new ManualResetEventSlim())
        {
            var background = Desktop.ReadAsync(99, token => { release.Wait(1200, token); return 1; }, default, true);
            var queued = MeetingTarget.ReadAsync(101, _ => source, default, background: true);
            release.Set();
            await background;
            if (await queued != source) throw new Exception("A busy background slot was mistaken for a lost call.");
        }
        var call = source.Bind([(45, "Leave (Ctrl+Shift+H)", "1"), (45, "Unmute mic (Ctrl+Shift+M)", "2")]);
        if (call == null || source.Bind([(45, "Forlat møtet", "1"), (45, "Slå av lyden (Ctrl + Skift + M)", "3")]) != call ||
            source.Bind([(45, "Legg på", "1"), (45, "Opphev demping", "4")]) != call ||
            source.Bind([(45, "Legg på Ctrl + Skift + H", "1"), (45, "Slå på mikrofon", "4")]) != call ||
            (source with { App = "Zoom" }).Bind([(53, "End (Alt+Q)", "9"), (53, "Mute my audio, Alt+A", "11")]) == null ||
            source.Bind([(45, "End", "1"), (45, "Mute", "2")]) != null ||
            source.Bind([(45, "Mute", "2"), (45, "Hang up", "8")]) == call ||
            source.Bind([(45, "Mute", "2"), (46, "Hang up", "1")]) != null ||
            source.Bind([(45, "Leave channel", "1"), (45, "Mute", "2")]) != null ||
            source.Bind([(45, "Join now", "1"), (45, "Mute", "2")]) != null ||
            source.Bind([(45, "Disconnect", "1"), (45, "Mute notifications", "2")]) != null ||
            source.Bind([(45, "Hang up", "1")]) != null ||
            source.Bind([(45, "Hang up", "1"), (45, "Mute (not a shortcut)", "2")]) != null ||
            source.Bind([(45, "Hang up", "1"), (45, "Mute (Ctrl+notifications)", "2")]) != null)
            throw new Exception("A single visible leave control and microphone must share the call renderer.");

        var preferred = new Destination(101, 40, "ms-teams");
        if (MeetingTarget.Unique(preferred, [call]) != call ||
            MeetingTarget.Unique(preferred, [call, call with { Window = 202 }]) != null ||
            MeetingTarget.Unique(preferred, [call with { ProcessId = 79 }]) != null ||
            MeetingTarget.Unique(default, [source]) != null ||
            MeetingTarget.Unique(default, [call]) != call ||
            call == call with { Started = 43 } || call == call with { Window = 105 } ||
            call == call with { ProcessId = 41 } || call == call with { App = "Slack" })
            throw new Exception("Meeting capture must remain pinned to one unambiguous call.");

        try
        {
            source.Bind([(45, "Leave", "1"), (45, "Mute", "2"), (45, "Hang up", "3")]);
            throw new Exception("Duplicate leave controls must block recording.");
        }
        catch (InvalidOperationException) { }

        try { await MeetingTarget.FindAsync(default, new CancellationToken(true)); }
        catch (OperationCanceledException)
        {
            Console.WriteLine("Meeting app identity, call controls, ambiguity and stale source checks passed.");
            return;
        }
        throw new Exception("Discovery ignored cancellation.");
    }
}
