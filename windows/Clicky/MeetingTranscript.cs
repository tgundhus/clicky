using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;

namespace Clicky;

internal static class MeetingTranscript
{
    private const int Rate = 16000;
    private const int BytesPerSecond = Rate * sizeof(short);
    private static TimeSpan Time(long bytes) => TimeSpan.FromSeconds((double)bytes / BytesPerSecond);

    internal static async Task<int[]> WriteAsync(string folder, SpeakerTurn[] turns, IProgress<int> percent, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var mic = new WaveFileReader(Path.Combine(folder, "mic.wav"));
        using var call = new WaveFileReader(Path.Combine(folder, "call.wav"));
        foreach (var track in new[] { mic, call })
            if (track.WaveFormat is not { Encoding: WaveFormatEncoding.Pcm, Channels: 1, SampleRate: Rate, BitsPerSample: 16 }
                || track.Length % 2 != 0)
                throw new InvalidDataException("Expected 16 kHz mono PCM16 meeting audio.");

        turns = turns.OrderBy(turn => turn.Start).ToArray();
        int firstTurn = 0, lastProgress = -1;
        // Process the track that is behind. Only one window of text can be waiting for
        // the other track to catch up, even when one participant speaks for hours.
        var pending = new PriorityQueue<string, TimeSpan>();
        var speakers = new HashSet<int>();
        byte[] buffer = new byte[28 * BytesPerSecond];
        string partial = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".part");
        WhisperVoice? voice = null;
        try
        {
            await using (var output = new StreamWriter(new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
            {
                while (mic.Position < mic.Length || call.Position < call.Length)
                {
                    token.ThrowIfCancellationRequested();
                    bool local = call.Position == call.Length || (mic.Position < mic.Length && mic.Position <= call.Position);
                    var track = local ? mic : call;
                    long offset = track.Position;
                    int bytes = (int)Math.Min(buffer.Length, track.Length - offset);
                    if (!local)
                    {
                        while (firstTurn < turns.Length && turns[firstTurn].End <= Time(offset)) firstTurn++;
                        bytes = TurnBoundary(turns.AsSpan(firstTurn), Time(offset), bytes);
                    }
                    track.ReadExactly(buffer, 0, bytes);
                    var (start, end) = SpeechWindow(buffer.AsSpan(0, bytes));
                    if (end < bytes) track.Position = offset + end;
                    var samples = WhisperVoice.ConvertSpeech(buffer.AsSpan(start, end - start));
                    if (samples.Length != 0)
                    {
                        voice ??= new WhisperVoice(turbo: true);
                        await DecodeAsync(voice, samples, Time(offset + start), local, firstTurn, turns, pending, speakers, token);
                    }
                    long through = Math.Min(mic.Position == mic.Length ? long.MaxValue : mic.Position,
                        call.Position == call.Length ? long.MaxValue : call.Position);
                    while (pending.TryPeek(out _, out var time) && (through == long.MaxValue || time <= Time(through)))
                        await output.WriteLineAsync(pending.Dequeue());

                    int progress = (int)(99 * (mic.Position + call.Position) / (mic.Length + call.Length));
                    if (progress > lastProgress) percent.Report(lastProgress = progress);
                }
                await output.FlushAsync(token);
                if (output.BaseStream.Position == 0) await output.WriteLineAsync("No speech detected.");
            }
            token.ThrowIfCancellationRequested();
            File.Move(partial, Path.Combine(folder, "transcript.txt"));
            percent.Report(100);
            return speakers.Order().ToArray();
        }
        finally
        {
            voice?.Dispose();
            File.Delete(partial);
        }
    }

    // Only the generated label at the start of a row is eligible. A speaker
    // number mentioned in the conversation must survive the export verbatim.
    internal static async Task WriteNamedAsync(string folder, IReadOnlyDictionary<int, string> names, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var labels = new Dictionary<int, string>(names);
        if (labels.Count is < 1 or > 4 ||
            labels.Any(pair => pair.Key is < 1 or > 4 || pair.Value == null || !SpeakerMemory.ValidName(pair.Value)) ||
            labels.Values.Select(name => name.Normalize()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != labels.Count)
            throw new InvalidDataException("Use a distinct name for each speaker.");

        string original = Path.Combine(folder, "transcript.txt");
        if (!Path.IsPathFullyQualified(folder) || Path.GetFullPath(folder).StartsWith(@"\\", StringComparison.Ordinal) ||
            File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint) ||
            File.GetAttributes(original).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Expected the local meeting transcript.");
        using var input = File.OpenRead(original);
        if (input.Length > 8 * 1024 * 1024) throw new InvalidDataException("The transcript is too large.");
        using var reader = new StreamReader(input, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
        string text = await reader.ReadToEndAsync(token);
        var prefix = new Regex(@"^\[0[0-7]:[0-5][0-9]:[0-5][0-9]\.[0-9]{3}\] Speaker ([1-4])(?= \([a-z]{2,3}\)  \S)",
            RegexOptions.Multiline);
        string partial = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            await using (var output = new StreamWriter(new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
            {
                int offset = 0;
                for (var match = prefix.Match(text); match.Success; match = match.NextMatch())
                {
                    token.ThrowIfCancellationRequested();
                    if (!labels.TryGetValue(match.Groups[1].ValueSpan[0] - '0', out string? name)) continue;
                    int end = match.Index + match.Length;
                    await output.WriteAsync(text.AsMemory(offset, end - offset), token);
                    await output.WriteAsync(" · " + name);
                    offset = end;
                }
                if (offset == 0) throw new InvalidDataException("No matching speaker labels.");
                await output.WriteAsync(text.AsMemory(offset), token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(partial, Path.Combine(folder, "transcript-named.txt"));
        }
        finally { File.Delete(partial); }
    }

    // Keep adjacent voices from being decoded as a single sentence. Leave true
    // overlaps together so the transcript can flag them instead of guessing.
    private static int TurnBoundary(ReadOnlySpan<SpeakerTurn> turns, TimeSpan offset, int bytes)
    {
        for (int i = 1; i < turns.Length; i++)
        {
            var turn = turns[i];
            if (turn.Start >= offset + Time(bytes)) break;
            if (turn.Speaker == turns[i - 1].Speaker || turn.Start < turns[i - 1].End ||
                turn.Start - offset < TimeSpan.FromMilliseconds(500)) continue;
            return 2 * (int)Math.Round((turn.Start - offset).TotalSeconds * Rate);
        }
        return bytes;
    }

    // Re-detect language after a pause. Prefer a quieter split near the end of
    // Whisper's context when there's continuous speech. Retain 200 ms at each edge.
    internal static (int Start, int End) SpeechWindow(ReadOnlySpan<byte> audio)
    {
        // Capture inserts exact zeros when the meeting app isn't rendering audio.
        // Skip these blocks without two per-sample energy scans.
        if (!audio.ContainsAnyExcept((byte)0)) return (audio.Length, audio.Length);
        var pcm = MemoryMarshal.Cast<byte, short>(audio);
        const int frame = Rate / 50;
        int first = -1, last = -1, quiet = 0;
        long lowest = long.MaxValue;
        for (int i = 0; i + frame <= pcm.Length; i += frame)
        {
            long energy = 0;
            foreach (int sample in pcm.Slice(i, frame)) energy += sample * sample;
            if (energy > 24 * 24 * frame)
            {
                if (first < 0) first = i;
                last = i + frame;
            }
            else if (first >= 0 && i - last >= Rate * 4 / 5)
                return (2 * Math.Max(0, first - Rate / 5), 2 * (last + Rate / 5));

            if (i >= Rate * 24 && energy < lowest) (lowest, quiet) = (energy, i);
        }
        if (first < 0) return (audio.Length, audio.Length);
        // If speech only just began, let the next window start before that word.
        if (pcm.Length == Rate * 28 && first > pcm.Length - Rate / 2)
        {
            int next = 2 * (first - Rate / 5);
            return (next, next);
        }
        int end = pcm.Length == Rate * 28 && quiet > first + Rate / 2 ? quiet : pcm.Length;
        return (2 * Math.Max(0, first - Rate / 5), 2 * end);
    }

    private static async Task DecodeAsync(WhisperVoice voice, float[] samples, TimeSpan offset, bool local,
        int firstTurn, SpeakerTurn[] turns, PriorityQueue<string, TimeSpan> pending, HashSet<int> speakers, CancellationToken token)
    {
        await using var processor = voice.CreateBuilder().WithThreads(Math.Min(Environment.ProcessorCount, voice.UsesCpu ? 8 : 4))
            .WithNoContext().WithLanguageDetection().WithTemperature(0).WithTemperatureInc(0).WithProbabilities().Build();
        var duration = TimeSpan.FromSeconds((double)samples.Length / Rate);
        await foreach (var part in processor.ProcessAsync(samples, token))
        {
            if (part.Start < TimeSpan.Zero || part.Start >= duration || part.End <= part.Start) continue;
            var start = offset + part.Start;
            var end = offset + (part.End > duration ? duration : part.End);
            string text = part.Text.Trim().ReplaceLineEndings(" ");
            if (text.Length == 0 || text.StartsWith('♪') || text.StartsWith('♫') ||
                (text.StartsWith('[') && text.EndsWith(']'))) continue;
            if (!(part.Probability >= 0.35f && part.NoSpeechProbability < 0.6f) ||
                Regex.IsMatch(text, @"(.{1,40})\1{5,}")) text = "[unclear]";
            string label = local ? "Mic" : Speaker(turns.AsSpan(firstTurn), start, end, speakers);
            string language = WhisperVoice.LanguageFor("auto", part.Language) ?? "und";
            pending.Enqueue($@"[{start:hh\:mm\:ss\.fff}] {label} ({language})  {text}", start);
        }
    }

    internal static string Speaker(ReadOnlySpan<SpeakerTurn> turns, TimeSpan start, TimeSpan end, HashSet<int>? used = null)
    {
        int? speaker = null;
        long covered = 0;
        var through = start;
        foreach (var turn in turns)
        {
            if (turn.Start >= end) break;
            if (turn.End <= start || turn.End <= turn.Start) continue;
            if (speaker != null && speaker != turn.Speaker) return "Multiple speakers";
            speaker = turn.Speaker;
            if (turn.End <= through) continue;
            covered += Math.Min(end.Ticks, turn.End.Ticks) - Math.Max(through.Ticks, turn.Start.Ticks);
            through = turn.End;
        }
        if (speaker == null || covered < (end - start).Ticks / 3) return "Call";
        used?.Add(speaker.Value);
        return $"Speaker {speaker}";
    }
}
