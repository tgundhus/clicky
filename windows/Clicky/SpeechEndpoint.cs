using System;
using System.Runtime.InteropServices;

namespace Clicky;

internal sealed class SpeechEndpoint
{
    internal enum Signal { None, Ended, Silent }

    private const int FrameBytes = 320 * sizeof(short);
    private const int RecentFrames = 10;
    private const int StartFrames = 6;
    private const int EndFrames = 40;
    private const int SilentFrames = 300;
    private const double InitialFloor = 150, MinimumFloor = 40, MaximumFloor = 1500;
    private const double FloorDecay = 0.95, FloorWeight = 0.05;
    private const double SpeechFloorRatio = 3, MinimumSpeechRms = 350;

    private readonly byte[] frame = new byte[FrameBytes];
    private readonly bool[] recent = new bool[RecentFrames];
    private double floor = InitialFloor;
    private int filled, frames, waitingFrames, speechFrames, quietFrames;
    private bool started, done;

    internal bool Speaking => started && !done;

    // Active listening keeps one recording open for many commands. After a command has ended, or
    // after a stretch of silence, wait for the next command with what is known about the room's noise.
    internal void WaitAgain()
    {
        if (Speaking) return;
        started = false;
        done = false;
        waitingFrames = 0;
        quietFrames = 0;
    }

    internal Signal Add(ReadOnlySpan<byte> pcm)
    {
        var signal = Signal.None;
        while (!pcm.IsEmpty)
        {
            int take = Math.Min(FrameBytes - filled, pcm.Length);
            pcm[..take].CopyTo(frame.AsSpan(filled));
            filled += take;
            pcm = pcm[take..];
            if (filled < FrameBytes) break;
            filled = 0;
            var next = Classify(MemoryMarshal.Cast<byte, short>(frame));
            if (next != Signal.None) signal = next;
        }
        return signal;
    }

    private Signal Classify(ReadOnlySpan<short> samples)
    {
        double energy = 0;
        foreach (short sample in samples) energy += (double)sample * sample;
        double rms = Math.Sqrt(energy / samples.Length);
        bool speech = rms > Math.Max(floor * SpeechFloorRatio, MinimumSpeechRms);
        int slot = frames++ % RecentFrames;
        if (recent[slot]) speechFrames--;
        recent[slot] = speech;
        if (speech) speechFrames++;
        else floor = Math.Clamp(floor * FloorDecay + rms * FloorWeight, MinimumFloor, MaximumFloor);
        if (done) return Signal.None;
        if (!started)
        {
            if (speechFrames >= StartFrames) started = true;
            else if (++waitingFrames >= SilentFrames)
            {
                done = true;
                return Signal.Silent;
            }
            return Signal.None;
        }
        quietFrames = speech ? 0 : quietFrames + 1;
        if (quietFrames < EndFrames) return Signal.None;
        done = true;
        return Signal.Ended;
    }
}
