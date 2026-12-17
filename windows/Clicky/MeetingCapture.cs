using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Clicky;

internal sealed class MeetingCapture : IAsyncDisposable
{
    private const int Rate = 16000, TicksPerFrame = (int)TimeSpan.TicksPerSecond / Rate;
    private const long MaxFrames = 8L * 3600 * Rate;
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<(long Time, string? Error)> end = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Channel<Packet> pending = Channel.CreateBounded<Packet>(new BoundedChannelOptions(512) { SingleReader = true });
    private long started, lastMic;

    internal Task Completion { get; private set; } = Task.CompletedTask;
    internal bool HasCallAudio { get; private set; }
    internal bool HasMicrophoneAudio { get; private set; }

    private MeetingCapture() { }

    internal static async Task<MeetingCapture> StartAsync(int processId, string folder, CancellationToken token,
        long? expectedStart = null)
    {
        token.ThrowIfCancellationRequested();
        if (processId <= 0 || processId == Environment.ProcessId) throw new ArgumentOutOfRangeException(nameof(processId));
        var session = new MeetingCapture();
        session.Completion = Task.Run(() => session.RunAsync(processId, folder, token, expectedStart));
        await Task.WhenAny(session.ready.Task, session.Completion).ConfigureAwait(false);
        if (session.Completion.IsCompleted) await session.Completion.ConfigureAwait(false);
        return session;
    }

    internal async Task StopAsync()
    {
        Finish();
        // Completion reports interruptions separately, including automatic stops.
        try { await Completion.ConfigureAwait(false); }
        catch (IOException) { }
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    private static long Now => Stopwatch.GetElapsedTime(0).Ticks;
    internal TimeSpan Elapsed => TimeSpan.FromTicks(Math.Max(0, Now - started));

    private void Finish(string? error = null)
    {
        if (end.TrySetResult((Now, error))) pending.Writer.TryComplete();
    }

    private async Task RunAsync(int processId, string folder, CancellationToken token, long? expectedStart)
    {
        try
        {
            var storage = CheckFolder(folder);
            using var target = Process.GetProcessById(processId);
            target.Exited += (_, _) => Finish("The meeting app closed.");
            target.EnableRaisingEvents = true;
            token.ThrowIfCancellationRequested();
            if (target.HasExited || expectedStart != null && target.StartTime.ToUniversalTime().Ticks != expectedStart)
                throw new IOException();

            // Never fall back to endpoint loopback, which includes unrelated apps.
            await using var call = await OpenCallAsync(processId, token);
            await using var mic = new WasapiRecorderBuilder().WithFormat(new WaveFormat(Rate, 16, 1))
                .WithCommunicationsMode().Build();
            using var local = new Track(Path.Combine(folder, "mic.wav"));
            using var remote = new Track(Path.Combine(folder, "call.wav"));
            mic.DataAvailable += (data, flags, _, time) => Receive(true, data, flags, time);
            call.DataAvailable += (data, flags, _, time) => Receive(false, data, flags, time);
            mic.RecordingStopped += (_, _) => Finish("The microphone stopped.");
            call.RecordingStopped += (_, _) => Finish("The meeting audio stopped.");

            token.ThrowIfCancellationRequested();
            if (target.HasExited) throw new IOException();
            started = lastMic = Now;
            call.StartRecording();
            mic.StartRecording();
            token.ThrowIfCancellationRequested();
            using var watch = new Timer(_ => CheckTime(Now), null, 1000, 1000);
            if (!end.Task.IsCompleted) ready.TrySetResult();
            // Release both inputs promptly, even if the disk is still flushing.
            var drain = Task.Run(() => DrainAsync(local, remote, storage));
            await Task.WhenAny(end.Task, drain);
            try
            {
                if (mic.CaptureState != CaptureState.Stopped) mic.StopRecording();
                if (call.CaptureState != CaptureState.Stopped) call.StopRecording();
            }
            finally { await drain; }
            long stop = Math.Min((await end.Task).Time, Volatile.Read(ref lastMic) + TimeSpan.TicksPerSecond);
            long frames = Math.Clamp((stop - started) / TicksPerFrame, Math.Max(local.Frames, remote.Frames), MaxFrames);
            local.PadTo(frames);
            remote.PadTo(frames);
            HasMicrophoneAudio = local.HasAudio;
            HasCallAudio = remote.HasAudio;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            throw new IOException(ready.Task.IsCompleted ? "Meeting recording was interrupted." :
                "Couldn’t start recording. Check the meeting app, microphone and free space.");
        }
        if ((await end.Task).Error is string reason) throw new IOException(reason);
    }

    private async Task DrainAsync(Track local, Track remote, DriveInfo storage)
    {
        long nextSpaceCheck = 30 * Rate;
        await foreach (var packet in pending.Reader.ReadAllAsync())
        {
            var track = packet.Mic ? local : remote;
            track.Append(packet.Position, packet.Audio);
            // A quiet process may send no packets. Keep a small reordering window.
            if (packet.Mic) remote.PadTo(local.Frames - 2 * Rate);
            if (local.Frames >= nextSpaceCheck)
            {
                nextSpaceCheck = local.Frames + 30 * Rate;
                if (storage.AvailableFreeSpace < 32 * 1024 * 1024) Finish("Storage is low.");
            }
        }
    }

    internal static async Task<WasapiRecorder> OpenCallAsync(int processId, CancellationToken token)
    {
        var activation = new WasapiRecorderBuilder().WithFormat(new WaveFormat(Rate, 16, 1))
            .WithProcessLoopback((uint)processId, ProcessLoopbackMode.IncludeTargetProcessTree).BuildAsync();
        try { return await activation.WaitAsync(TimeSpan.FromSeconds(8), token); }
        catch
        {
            // Native activation cannot be cancelled. Dispose a late result without starting it.
            _ = DisposeLateAsync();
            throw;
        }

        async Task DisposeLateAsync()
        {
            try { await (await activation).DisposeAsync(); }
            catch (Exception) { }
        }
    }

    private static DriveInfo CheckFolder(string folder)
    {
        var directory = new DirectoryInfo(folder);
        if (directory.Root.FullName.StartsWith(@"\\", StringComparison.Ordinal)) throw new IOException();
        var storage = new DriveInfo(directory.Root.FullName);
        if (storage.DriveType != DriveType.Fixed || storage.AvailableFreeSpace < 64 * 1024 * 1024)
            throw new IOException();
        for (DirectoryInfo? parent = directory; parent != null; parent = parent.Parent)
            if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException();
        if (directory.EnumerateFileSystemInfos().Any()) throw new IOException();
        return storage;
    }

    private void CheckTime(long now)
    {
        if (now - started >= MaxFrames * TicksPerFrame) Finish("The recording reached eight hours.");
        else if (now - Volatile.Read(ref lastMic) > 10 * TimeSpan.TicksPerSecond) Finish("The microphone stopped responding.");
    }

    private readonly record struct Packet(bool Mic, long Position, byte[] Audio);

    private void Receive(bool mic, ReadOnlySpan<byte> data, AudioClientBufferFlags flags, long timestamp)
    {
        if (end.Task.IsCompleted || data.IsEmpty) return;
        if (data.Length > 2 * Rate || data.Length % 2 != 0)
        {
            Finish("The audio format changed.");
            return;
        }
        long now = Now;
        CheckTime(now); // A sleep/resume gap can precede the next timer tick.
        if (end.Task.IsCompleted) return;
        if (mic) Volatile.Write(ref lastMic, now);
        long frame = Position(started, now, timestamp, flags, data.Length / 2);
        byte[] copy = (flags & AudioClientBufferFlags.Silent) != 0 ? new byte[data.Length] : data.ToArray();
        if (!pending.Writer.TryWrite(new Packet(mic, frame, copy))) Finish("Storage couldn't keep up with the meeting.");
    }

    // WASAPI timestamps the first sample of each packet in QPC units of 100 ns.
    internal static long Position(long origin, long now, long timestamp, AudioClientBufferFlags flags, int frames)
    {
        if ((flags & AudioClientBufferFlags.TimestampError) != 0 || timestamp <= 0 ||
            timestamp > now || timestamp < now - 2 * TimeSpan.TicksPerSecond)
            timestamp = now - frames * TicksPerFrame;
        return (timestamp - origin) / TicksPerFrame;
    }

    internal sealed class Track : IDisposable
    {
        private static readonly byte[] Silence = new byte[Rate * 2];
        private readonly FileStream file;
        private readonly WaveFileWriter writer;
        private long lastFlush;
        internal long Frames { get; private set; }
        internal bool HasAudio { get; private set; }

        internal Track(string path)
        {
            file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try { writer = new WaveFileWriter(file, new WaveFormat(Rate, 16, 1)); }
            catch { file.Dispose(); throw; }
        }

        internal void Append(long position, ReadOnlySpan<byte> audio)
        {
            // Ignore sub-5 ms packet jitter. Correct gaps and accumulated clock drift.
            if (Frames > 0 && Math.Abs(position - Frames) < Rate / 200) position = Frames;
            PadTo(position);
            long overlap = Frames - position;
            if (overlap >= audio.Length / 2) return;
            audio = audio[((int)overlap * 2)..];
            if (!HasAudio && audio.ContainsAnyExcept((byte)0)) HasAudio = true;
            Write(audio);
        }

        internal void PadTo(long position)
        {
            if (position > MaxFrames) throw new IOException();
            while (Frames < position) Write(Silence.AsSpan(0, (int)Math.Min(position - Frames, Rate) * 2));
        }

        private void Write(ReadOnlySpan<byte> bytes)
        {
            if (Frames + bytes.Length / 2 > MaxFrames) throw new IOException();
            writer.Write(bytes);
            Frames += bytes.Length / 2;
            if (Frames - lastFlush >= Rate)
            {
                writer.Flush();
                lastFlush = Frames;
            }
        }

        public void Dispose()
        {
            try { writer.Dispose(); }
            finally { file.Dispose(); }
        }
    }
}
