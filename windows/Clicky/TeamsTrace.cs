using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace Clicky;

internal enum TeamsStep
{
    FirstName, FullName, InvalidRequest, ContextOff, OpeningApp, AppMissing, AppReady, Scanning,
    Candidates, NoMatch, Ambiguous, Unique, Selecting, Selected, ActiveChat, WrongChat, MissingTab,
    MissingHeader, MissingEditor, MissingWorkspace, MissingWindow, DraftDetected, Ready, Verified,
    Expired, SelectionFailed, VerificationFailed, DraftFailed, SendFailed, DraftPlaced, Submitted,
    Cancelled, TimedOut, Unrecognized, DirectSwitch, FocusDenied
}

// No caller-provided text, identifiers or exceptions. Store only bounded numeric
// observations and fixed event codes, in this session's memory.
internal sealed class TeamsTrace
{
    internal const int Capacity = 24;
    private readonly record struct Entry(TeamsStep Step, int? Rows, int? Matches, int? Milliseconds);
    private readonly Queue<Entry> entries = new(Capacity);
    private readonly Lock gate = new();

    internal void Add(TeamsStep step, int? rows = null, int? matches = null, long? milliseconds = null)
    {
        if (!Enum.IsDefined(step)) return;
        var entry = new Entry(step, Limit(rows, 200), Limit(matches, 200), Limit(milliseconds, 60000));
        lock (gate)
        {
            if (entries.Count == Capacity) entries.Dequeue();
            entries.Enqueue(entry);
        }
    }

    private static int? Limit(long? value, int maximum) =>
        value is >= 0 ? (int)Math.Min(value.Value, maximum) : null;

    internal void Clear()
    {
        lock (gate) entries.Clear();
    }

    internal string Describe()
    {
        Entry[] steps;
        lock (gate) steps = entries.ToArray();
        if (steps.Length == 0) return "No Teams lookups this session.";
        var text = new StringBuilder("Teams · newest first");
        for (int i = steps.Length - 1; i >= 0; i--)
        {
            var entry = steps[i];
            text.Append('\n').Append(Label(entry.Step));
            if (entry.Rows is int rows) text.Append($" · {rows}{(rows == 200 ? "+" : "")} {(rows == 1 ? "row" : "rows")}");
            if (entry.Matches is int hits) text.Append($" · {hits}{(hits == 200 ? "+" : "")} {(hits == 1 ? "match" : "matches")}");
            if (entry.Milliseconds is int ms) text.Append($" · {ms}{(ms == 60000 ? "+" : "")} ms");
        }
        return text.ToString();
    }

    private static string Label(TeamsStep step) => step switch
    {
        TeamsStep.FirstName => "First name requested",
        TeamsStep.FullName => "Full name requested",
        TeamsStep.InvalidRequest => "Incomplete or unsupported request",
        TeamsStep.ContextOff => "Window recognition is off",
        TeamsStep.OpeningApp => "Opening Teams",
        TeamsStep.DirectSwitch => "Switching directly from Glide",
        TeamsStep.FocusDenied => "Windows declined the foreground switch",
        TeamsStep.AppMissing => "Couldn’t verify the Teams app",
        TeamsStep.AppReady => "Teams in front",
        TeamsStep.Scanning => "Checking visible chats",
        TeamsStep.Candidates => "Visible chats checked",
        TeamsStep.NoMatch => "No matching direct chat",
        TeamsStep.Unrecognized => "Unrecognized chat row",
        TeamsStep.Ambiguous => "Multiple matches · use the full name",
        TeamsStep.Unique => "One matching direct chat",
        TeamsStep.Selecting => "Opening the matching chat",
        TeamsStep.Selected => "Chat selected",
        TeamsStep.ActiveChat => "Matching chat already open",
        TeamsStep.WrongChat => "Active chat doesn’t match",
        TeamsStep.MissingTab => "Chat tab missing or inactive",
        TeamsStep.MissingHeader => "Couldn’t verify the chat header",
        TeamsStep.MissingEditor => "Couldn’t verify the message box",
        TeamsStep.MissingWorkspace => "Couldn’t verify the workspace",
        TeamsStep.MissingWindow => "Teams window missing or changed",
        TeamsStep.DraftDetected => "Existing draft preserved",
        TeamsStep.Ready => "Message box ready",
        TeamsStep.Verified => "Chat verified",
        TeamsStep.Expired => "Review expired",
        TeamsStep.SelectionFailed => "Couldn’t select the chat",
        TeamsStep.VerificationFailed => "Verification incomplete",
        TeamsStep.DraftFailed => "Couldn’t verify draft placement",
        TeamsStep.SendFailed => "Couldn’t verify submission",
        TeamsStep.DraftPlaced => "Draft verified",
        TeamsStep.Submitted => "Submitted to Teams",
        TeamsStep.Cancelled => "Cancelled",
        TeamsStep.TimedOut => "Teams check timed out",
        _ => throw new ArgumentOutOfRangeException(nameof(step))
    };
}
