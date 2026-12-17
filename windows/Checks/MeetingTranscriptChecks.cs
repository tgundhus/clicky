using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Clicky;

internal static class MeetingTranscriptChecks
{
    private static TimeSpan At(int seconds) => TimeSpan.FromSeconds(seconds);

    internal static async Task RunAsync()
    {
        SpeakerTurn[] turns = [new(At(1), At(4), 1), new(At(3), At(5), 2), new(At(5), At(7), 2)];
        if (MeetingTranscript.Speaker(turns, At(1), At(3)) != "Speaker 1" ||
            MeetingTranscript.Speaker(turns, At(3), At(4)) != "Multiple speakers" ||
            MeetingTranscript.Speaker(turns, At(4), At(7)) != "Speaker 2" ||
            MeetingTranscript.Speaker(turns, At(7), At(9)) != "Call" ||
            MeetingTranscript.Speaker([new(At(0), At(10), 1), new(At(2), At(2).Add(TimeSpan.FromMilliseconds(20)), 2)],
                At(0), At(10)) != "Multiple speakers" ||
            MeetingTranscript.Speaker([new(At(0), At(1), 1), new(At(0), At(1), 1)], At(0), At(5)) != "Call" ||
            MeetingTranscript.Speaker([], At(1), At(2)) != "Call")
            throw new Exception("Speaker labels must reflect the specific time interval.");

        byte[] audio = new byte[32000 * 5];
        audio.AsSpan(32000, 32000).Fill(3);
        audio.AsSpan(32000 * 3).Fill(5);
        if (MeetingTranscript.SpeechWindow(audio) != (25600, 70400))
            throw new Exception("A language switch across a pause was merged into one window.");
        byte[] late = new byte[32000 * 28];
        late.AsSpan(^3200).Fill(1);
        if (MeetingTranscript.SpeechWindow(late).End > late.Length - 3200)
            throw new Exception("The start of a word was clipped at the window boundary.");

        var folder = Temp();
        try
        {
            string mic = Path.Combine(folder.FullName, "mic.wav");
            string call = Path.Combine(folder.FullName, "call.wav");
            string result = Path.Combine(folder.FullName, "transcript.txt");
            using (var writer = new WaveFileWriter(mic, new WaveFormat(16000, 16, 1))) writer.Write(new byte[32000 * 60]);
            File.Copy(mic, call);
            using var cancel = new CancellationTokenSource();
            try
            {
                await MeetingTranscript.WriteAsync(folder.FullName, [], new ProgressCounter(cancel), cancel.Token);
                throw new Exception("Meeting transcription ignored cancellation.");
            }
            catch (OperationCanceledException) { }
            if (File.Exists(result) || folder.GetFiles("*.part").Length > 0)
                throw new Exception("Cancellation left a partial transcript.");
            var progress = new ProgressCounter();
            await MeetingTranscript.WriteAsync(folder.FullName, [], progress, default);
            if (File.ReadAllText(result).Trim() != "No speech detected." || progress.Last != 100)
                throw new Exception("Silence produced a phantom meeting transcript.");
            File.WriteAllText(result, "original");
            try
            {
                await MeetingTranscript.WriteAsync(folder.FullName, [], new ProgressCounter(), default);
                throw new Exception("Replaced an existing transcript.");
            }
            catch (IOException) { }
            if (File.ReadAllText(result) != "original" || folder.GetFiles("*.part").Length > 0)
                throw new Exception("Existing transcript was damaged.");
            await NamedCopyAsync(folder);
        }
        finally { folder.Delete(true); }
        Console.WriteLine("Local meeting speaker alignment, silence, cancellation and transcript integrity passed.");
    }

    private static async Task NamedCopyAsync(DirectoryInfo folder)
    {
        const string original = "[00:00:00.000] Speaker 1 (en)  Please keep Speaker 1 (en)  and Speaker 2.\n" +
            "[00:00:01.134] Call (en)  [00:00:01.134] Speaker 1 (en)  Embedded label.\r\n" +
            "[00:00:01.500] Mic (no)  Jeg hører deg.\r\n[00:00:02.521] Multiple speakers (und)  [unclear]\r\n" +
            "[00:00:03.006] Speaker 2 (no)  Vær så god.\n[00:00:04.005] Speaker 3 (en)  Thanks.\n" +
            "[00:60:04.001] Speaker 4 (en)  Invalid minute.\n[00:00:05.000] Speaker 4 (en) Missing space.\n" +
            "[07:59:59.999] Speaker 1 (und)  End.";
        string source = Path.Combine(folder.FullName, "transcript.txt");
        string named = Path.Combine(folder.FullName, "transcript-named.txt");
        File.WriteAllText(source, original);
        Task Export(Dictionary<int, string> names, CancellationToken token = default) =>
            MeetingTranscript.WriteNamedAsync(folder.FullName, names, token);
        foreach (var labels in new Dictionary<int, string>[] {
            new(), new() { [0] = "Alex" }, new() { [5] = "Alex" }, new() { [1] = "Alex\nAlias" },
            new() { [1] = "Kari", [2] = "KARI" }, new() { [1] = "Åse", [2] = "A\u030Ase" },
            new() { [1] = "" }, new() { [4] = "Alex" } })
        {
            try
            {
                await Export(labels);
                throw new Exception("An invalid or unmatched mapping produced a named transcript.");
            }
            catch (InvalidDataException) { }
        }
        var names = new Dictionary<int, string> { [1] = "Alex", [2] = "Åse" };
        try
        {
            await Export(names, new CancellationToken(true));
            throw new Exception("Ignored named transcript cancellation.");
        }
        catch (OperationCanceledException) { }
        using (var oversized = File.OpenWrite(source)) oversized.SetLength(8 * 1024 * 1024 + 1);
        try
        {
            await Export(names);
            throw new Exception("Exported an oversized input.");
        }
        catch (InvalidDataException) { }
        File.WriteAllText(source, original);
        if (File.Exists(named) || folder.GetFiles("*.part").Length != 0) throw new Exception("Incomplete copy left on disk.");
        await Export(names);
        try
        {
            await Export(new() { [1] = "Other" });
            throw new Exception("A second export overwrote a named transcript.");
        }
        catch (IOException) { }
        string expected = original.Replace("00.000] Speaker 1", "00.000] Speaker 1 · Alex")
            .Replace("03.006] Speaker 2", "03.006] Speaker 2 · Åse").Replace("59.999] Speaker 1", "59.999] Speaker 1 · Alex");
        if (File.ReadAllText(source) != original || File.ReadAllText(named) != expected || folder.GetFiles("*.part").Length != 0)
            throw new Exception("Name export changed the source, spoken words, line breaks or unrelated labels.");
        Console.WriteLine("Local named transcript copy, privacy boundaries, cancellation and integrity passed.");
    }

    private sealed class ProgressCounter(CancellationTokenSource? cancel = null) : IProgress<int>
    {
        internal int Last { get; private set; } = -1;
        public void Report(int value)
        {
            if (value <= Last || value > 100) throw new Exception("Invalid meeting progress.");
            Last = value;
            cancel?.Cancel();
        }
    }

    private static DirectoryInfo Temp()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "windows", "Clicky", "Clicky.csproj")))
            root = root.Parent;
        if (root == null) throw new Exception("Run meeting checks from a Clicky build directory.");
        return Directory.CreateDirectory(Path.Combine(root.FullName, ".tmp", "meeting-cursor", "decode", Guid.NewGuid().ToString("N")));
    }

    // Optional integration check using Glide's own synthesized English and Norwegian clips.
    internal static async Task CheckAudioAsync(string syntheticFolder)
    {
        var folder = Temp();
        try
        {
            void Write(string track, params string[] sources)
            {
                using var writer = new WaveFileWriter(Path.Combine(folder.FullName, track), new WaveFormat(16000, 16, 1));
                foreach (string source in sources)
                {
                    long limit = writer.Length + 32000 * 5;
                    if (source.Length > 0)
                    {
                        using var file = new WaveFileReader(Path.Combine(syntheticFolder, "Glide-" + source + ".wav"));
                        var pcm = new SampleToWaveProvider16(new WdlResamplingSampleProvider(file.ToSampleProvider(), 16000));
                        byte[] buffer = new byte[4096];
                        int size;
                        while ((size = pcm.Read(buffer)) > 0) writer.Write(buffer, 0, size);
                    }
                    writer.Write(new byte[limit - writer.Length]);
                }
            }
            Write("mic.wav", "", "English", "");
            Write("call.wav", "English", "", "Norsk");
            SpeakerTurn[] turns = [new(At(0), At(4), 1), new(At(10), At(14), 2)];
            await MeetingTranscript.WriteAsync(folder.FullName, turns, new ProgressCounter(), default);
            var lines = File.ReadAllLines(Path.Combine(folder.FullName, "transcript.txt"));
            Console.WriteLine(string.Join(Environment.NewLine, lines));
            if (!lines[0].Contains("Speaker 1 (en)") || !lines.Any(line => line.Contains("Mic (en)")) ||
                !lines[^1].Contains("Speaker 2 (no)") || lines.Any(line => line.Contains("[unclear]")))
                throw new Exception("Synthetic bilingual meeting labels were lost or out of sequence.");
        }
        finally { folder.Delete(true); }
    }
}
