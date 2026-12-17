using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Clicky;

// UI-thread only. Fixed stage labels and bounded samples, never content or target identifiers.
internal sealed class SessionTimings
{
    internal enum Stage { Panel, Capture, Transcription, VoiceRoute, TypedRoute, Shortcut, Draft, Screenshot, FirstText, Reply, FirstAudio, Workflow,
        Route, Rank, SwitchApp, View, Agenda, Perception, Decision, Dispatch, Verification }
    private readonly Dictionary<Stage, Queue<double>> batches = new();
    private const int Capacity = 64;
    private int verified, unverified, corrections;
    private int verifiedSteps, unverifiedSteps, generation;

    internal void RecordStep(bool verified)
    {
        if (verified) verifiedSteps++;
        else unverifiedSteps++;
    }

    internal void RecordPlacement(bool verified)
    {
        if (verified) this.verified++;
        else unverified++;
    }

    internal void AskedForHandle() => corrections++;

    internal void End(Stage stage, long started) => Add(stage, Stopwatch.GetElapsedTime(started).TotalMilliseconds);

    // Dispose on exceptions too, so slow timeouts aren't dropped from the tail.
    internal Measurement Measure(Stage stage) => new(this, stage, generation);

    internal readonly struct Measurement(SessionTimings owner, Stage stage, int session) : IDisposable
    {
        private readonly long started = Stopwatch.GetTimestamp();
        public void Dispose()
        {
            if (owner.generation == session) owner.End(stage, started);
        }
    }

    internal void Add(Stage stage, double milliseconds)
    {
        if (!batches.TryGetValue(stage, out var values))
            batches.Add(stage, values = new Queue<double>(Capacity));
        if (values.Count == Capacity) values.Dequeue();
        values.Enqueue(milliseconds);
    }

    internal void Clear()
    {
        generation++;
        batches.Clear();
        verified = unverified = corrections = 0;
        verifiedSteps = unverifiedSteps = 0;
    }

    internal string Describe()
    {
        var lines = new List<string>();
        if (verifiedSteps != 0 || unverifiedSteps != 0)
            lines.Add($"Steps · {verifiedSteps} verified · {unverifiedSteps} unverified");
        if (verified != 0 || unverified != 0 || corrections != 0)
            lines.Add($"Drafts · {verified} verified · {unverified} unverified\nUsername requests · {corrections}");
        if (batches.Count == 0 && lines.Count == 0) return "No timings yet. Try a voice command or a browser shortcut.";
        if (batches.Count != 0) lines.Add("This session · median / p95");
        foreach (Stage stage in Enum.GetValues<Stage>())
        {
            if (!batches.TryGetValue(stage, out var values)) continue;
            var samples = values.ToArray();
            Array.Sort(samples);
            int n = samples.Length;
            double median = (samples[(n - 1) / 2] + samples[n / 2]) / 2;
            double p95 = samples[(int)Math.Ceiling(n * .95) - 1];
            string name = stage switch
            {
                Stage.Panel => "Hotkey to frame",
                Stage.Capture => "Mic ready",
                Stage.Transcription => "Release to text",
                Stage.VoiceRoute => "Release to command",
                Stage.TypedRoute => "Enter to command",
                Stage.Shortcut => "Shortcut dispatch",
                Stage.Draft => "Verified auto draft",
                Stage.Screenshot => "Window capture",
                Stage.FirstText => "Provider first text",
                Stage.Reply => "Provider reply",
                Stage.FirstAudio => "Reply to first audio",
                Stage.Workflow => "Verified sequence",
                Stage.Route => "Destination lookup",
                Stage.Rank => "Veya decision",
                Stage.SwitchApp => "App activation",
                Stage.View => "View change and check",
                Stage.Agenda => "Calendar readback",
                Stage.Perception => "Perception",
                Stage.Decision => "Decision",
                Stage.Dispatch => "Dispatch",
                Stage.Verification => "Verification",
                _ => throw new ArgumentOutOfRangeException()
            };
            lines.Add($"{name} ({n})   {median:0.#} / {p95:0.#} ms");
        }
        return string.Join("\n", lines);
    }
}
