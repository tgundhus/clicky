using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Clicky;

internal static class MeetingCaptureChecks
{
    // Opt-in Windows integration check. Only this process renders digital silence,
    // and only this process tree is observed. No microphone or recorded file.
    internal static async Task CheckLoopbackAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var recorder = await MeetingCapture.OpenCallAsync(Environment.ProcessId, deadline.Token);
        int bytes = 0;
        recorder.DataAvailable += (buffer, _, _, _) => Interlocked.Add(ref bytes, buffer.Length);
        recorder.StartRecording();
        using var silence = new RawSourceWaveStream(new MemoryStream(new byte[32000]), new WaveFormat(16000, 16, 1));
        using var player = new WaveOut();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.PlaybackStopped += (_, e) =>
        {
            if (e.Exception != null) done.TrySetException(e.Exception);
            else done.TrySetResult();
        };
        player.Init(silence);
        player.Play();
        await done.Task.WaitAsync(deadline.Token);
        recorder.StopRecording();
        if (bytes < 16000) throw new Exception("Windows process loopback returned too few frames.");
        Console.WriteLine($"Windows per-process capture received {bytes / 2} frames of test-process audio.");
    }

    internal static async Task RunAsync()
    {
        // Use only synthetic PCM and fabricated packet times. No endpoints are activated.
        const long start = 100 * TimeSpan.TicksPerSecond;
        const int size = 160;
        long Position(long now, long first, AudioClientBufferFlags flags = 0) =>
            MeetingCapture.Position(start, start + now * 625, start + first * 625, flags, size);
        if (Position(500, 290) != 290 || Position(500, 290, AudioClientBufferFlags.TimestampError) != 340 ||
            Position(500, 510) != 340 || Position(500, -50000) != 340)
            throw new Exception("WASAPI timestamps must align to the same epoch with a bounded fallback.");

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "windows", "Clicky", "Clicky.csproj")))
            root = root.Parent;
        if (root == null) throw new Exception("Run meeting capture checks from a Clicky build directory.");
        string directory = Path.Combine(root.FullName, ".tmp", "meeting-cursor", "capture", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string micPath = Path.Combine(directory, "mic.wav"), callPath = Path.Combine(directory, "call.wav");
        try
        {
            try
            {
                await MeetingCapture.StartAsync(0, directory, default);
                throw new Exception("A missing process must not select system loopback.");
            }
            catch (ArgumentOutOfRangeException) { }
            try
            {
                await MeetingCapture.StartAsync(Environment.ProcessId, directory, new CancellationToken(true));
                throw new Exception("Cancelled capture accepted.");
            }
            catch (OperationCanceledException) { }

            using (var mic = new MeetingCapture.Track(micPath))
            using (var call = new MeetingCapture.Track(callPath))
            {
                byte[] samples = new byte[2 * size];
                Array.Fill(samples, (byte)42);
                mic.Append(0, samples);
                mic.Append(size + 2, samples);
                if (mic.Frames != 2 * size || !mic.HasAudio) throw new Exception("Jitter created a gap in speech.");
                call.Append(0, new byte[2 * size]);
                if (call.HasAudio) throw new Exception("Silence was reported as meeting audio.");
                call.Append(Position(16190, 16000), samples);
                call.Append(Position(16190, 16000), samples);
                call.Append(Position(16250, 16080), samples);
                if (call.Frames != 16240 || !call.HasAudio) throw new Exception("Repeated frames were not trimmed.");
                mic.PadTo(32000);
                call.PadTo(32000);
                try
                {
                    call.PadTo(8L * 3600 * 16000 + 1);
                    throw new Exception("Unbounded timestamp filled the disk.");
                }
                catch (IOException) { }
            }

            try
            {
                using var overwrite = new MeetingCapture.Track(micPath);
                throw new Exception("An existing recording was overwritten.");
            }
            catch (IOException) { }

            Check(micPath, 0, 320);
            Check(callPath, 16000, 240);
            Console.WriteLine("Process-only meeting capture guards, PCM timing, silence, overlap and WAV finalization passed.");
        }
        finally
        {
            File.Delete(micPath);
            File.Delete(callPath);
            Directory.Delete(directory);
        }
    }

    private static void Check(string path, int offset, int count)
    {
        using var audio = new WaveFileReader(path);
        if (audio.WaveFormat is not { SampleRate: 16000, BitsPerSample: 16, Channels: 1, Encoding: WaveFormatEncoding.Pcm } ||
            audio.Length != 64000) throw new Exception("Meeting WAV format or duration changed.");
        var data = new byte[audio.Length];
        audio.ReadExactly(data);
        for (int i = 0; i < data.Length; i++)
            if (data[i] != (i >= offset * 2 && i < (offset + count) * 2 ? 42 : 0))
                throw new Exception("The meeting tracks did not preserve their relative timing.");
    }
}
