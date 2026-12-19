using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using NAudio.Wave;
using Vosk;

namespace Clicky;

internal sealed class LocalVoice : IDisposable
{
    private const int SampleRate = 16000;
    private const int FrameMilliseconds = 20;
    private const int MaximumSeconds = 31;
    private readonly Func<IWaveIn> createInput;
    private readonly object gate = new();
    private Task? warmup;
    private string mode = "fast";
    private WhisperVoice? whisper;
    private Model? model;
    private VoskRecognizer? recognizer;
    private Task lastRecording = Task.CompletedTask;
    private Task<string> lastTranscript = Task.FromResult("");
    private Press? currentPress;
    private string? recognizedLanguage;
    private long generation;
    private bool disposed;

    // Active listening records without interruption. An empty buffer marks the pause between two commands.
    private static readonly byte[] CommandEnd = [];
    // Speech is recognised a moment after it starts, so this much audio from before then belongs to the command.
    private const int LeadBytes = SampleRate * sizeof(short) * 3 / 5;

    private sealed class Press(long generation, string hint, bool continuous)
    {
        public readonly long Generation = generation;
        public readonly bool Continuous = continuous;
        public string Hint = hint;
        public readonly TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly CancellationTokenSource Stop = new();
        public bool Cancelled => Stop.IsCancellationRequested;
    }

    public LocalVoice() : this(() => new WaveIn
    {
        DeviceNumber = -1, // WAVE_MAPPER uses the default input, unlike fixed device zero.
        WaveFormat = new WaveFormat(SampleRate, 16, 1),
        BufferMilliseconds = FrameMilliseconds,
        NumberOfBuffers = 4
    }) { }

    internal LocalVoice(Func<IWaveIn> createInput) => this.createInput = createInput;

    public event Action<long, string>? Partial;
    public event Action<long, string>? Error;
    // A continuous recording reports each pause: true after a command, false after six seconds without speech.
    public event Action<long, bool>? Paused;
    // One command of a continuous recording, transcribed while the microphone keeps recording the next.
    public event Action<long, string, string?>? Heard;
    // UI callbacks can still be queued when the user cancels or starts another press.
    internal bool IsCurrent(long id) { lock (gate) return !disposed && id == generation; }
    public bool Ready => !disposed && warmup?.IsCompletedSuccessfully == true;
    internal bool UsesCpu => Ready && whisper?.UsesCpu == true;
    public string? RecognizedLanguage { get { lock (gate) return recognizedLanguage; } }
    public string Hint { private get; set; } = "";

    internal static string ModelPath => Environment.GetEnvironmentVariable("CLICKY_VOICE_MODEL")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Clicky", "models", "vosk-model-small-en-us-0.15");

    public Task WarmAsync(string requested = "fast")
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (requested is not ("en" or "no" or "auto" or "turbo-en" or "turbo-no" or "turbo-auto" or "fast"))
                throw new ArgumentException("Unknown speech mode.");
            if (requested == mode && warmup is { IsFaulted: false }) return warmup;
            Cancel();
            mode = requested;
            // A decoder can only be replaced after its last load and recording have both ended.
            warmup = Task.WhenAll(warmup ?? Task.CompletedTask, lastTranscript).ContinueWith(previous =>
            {
                _ = previous.Exception;
                if (requested == "fast")
                {
                    whisper?.Dispose();
                    whisper = null;
                    if (recognizer == null) LoadModel();
                    return;
                }
                recognizer?.Dispose();
                recognizer = null;
                model?.Dispose();
                model = null;
                bool turbo = requested is "turbo-en" or "turbo-no" or "turbo-auto";
                if (whisper?.IsTurbo == turbo) return;
                whisper?.Dispose();
                whisper = null;
                whisper = new WhisperVoice(turbo);
            }, TaskScheduler.Default);
            return warmup;
        }
    }

    // Vosk 0.3.38 wraps a failed native load in a non-null managed object. Checking
    // its handle before decoding lets a partial install fail without crashing the app.
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "getCPtr")]
    private static extern HandleRef NativeHandle(Model? declaringType, Model instance);

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "getCPtr")]
    private static extern HandleRef NativeHandle(VoskRecognizer? declaringType, VoskRecognizer instance);

    private void LoadModel()
    {
        if (!File.Exists(Path.Combine(ModelPath, "am", "final.mdl")))
            throw new FileNotFoundException(@"Missing speech model. Run windows\setup-voice.ps1.");
        Vosk.Vosk.SetLogLevel(-1);
        model = new Model(ModelPath);
        try
        {
            if (NativeHandle(null, model).Handle == IntPtr.Zero)
                throw new InvalidDataException("Unable to load the English speech model.");
            recognizer = new VoskRecognizer(model, SampleRate);
            if (NativeHandle(null, recognizer).Handle == IntPtr.Zero)
                throw new InvalidDataException("Unable to initialize speech recognition.");
        }
        catch
        {
            recognizer?.Dispose();
            recognizer = null;
            model.Dispose();
            model = null;
            throw;
        }
    }

    public Task<bool> StartAsync(bool continuous = false)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!Ready) throw new InvalidOperationException("Speech recognition is still loading.");
            if (currentPress is { Released.Task.IsCompleted: false }) return currentPress.Started.Task;

            var press = new Press(++generation, Hint, continuous);
            recognizedLanguage = null;
            Hint = "";
            currentPress = press;
            // Reopen the device as soon as the previous recording closes, even if its
            // decoder is still draining. Each press owns a bounded queue of PCM frames.
            var audio = Channel.CreateBounded<byte[]>(whisper == null ? 100 : MaximumSeconds * 1000 / FrameMilliseconds);
            Task previousRecording = lastRecording;
            Task recording = lastRecording = Task.Run(() => CaptureAsync(press, audio.Writer, previousRecording));
            Task previousTranscript = lastTranscript;
            string captureMode = mode;
            lastTranscript = Task.Run(async () =>
            {
                string text = "";
                string? language = null;
                try
                {
                    await previousTranscript.ConfigureAwait(false);
                    if (!press.Cancelled) (text, language) = await DecodeAsync(press, audio.Reader, captureMode);
                }
                catch (Exception exception)
                {
                    if (IsCurrent(press.Generation)) Error?.Invoke(press.Generation, exception switch
                    {
                        UnauthorizedAccessException or NAudio.MmException =>
                            "Check your input device and allow desktop microphone access in Windows Settings.",
                        InvalidOperationException or IOException => "Recording stopped. Check your microphone and try a shorter request.",
                        _ => "Voice recognition failed. Choose another speech model in Settings."
                    });
                }
                finally
                {
                    press.Released.TrySetResult();
                    await recording.ConfigureAwait(false);
                    lock (gate)
                    {
                        if (press.Cancelled) text = "";
                        // A later press can already own the microphone while this decoder drains.
                        if (currentPress == press)
                        {
                            recognizedLanguage = text.Length == 0 ? null : language;
                            currentPress = null;
                        }
                        press.Stop.Dispose();
                    }
                }
                return text;
            });
            return press.Started.Task;
        }
    }

    public Task<string> FinishAsync()
    {
        lock (gate)
        {
            if (currentPress is null) return Task.FromResult("");
            // A slow driver can deliver its first frames after key-up. If release wins
            // the race with readiness, discard the whole recording without waiting for it.
            if (currentPress.Started.TrySetResult(false))
            {
                Cancel();
                return Task.FromResult("");
            }
            if (!currentPress.Released.TrySetResult()) return Task.FromResult("");
            return lastTranscript;
        }
    }

    public void SetCurrentHint(string hint)
    {
        lock (gate)
        {
            if (currentPress is { Released.Task.IsCompleted: false }) currentPress.Hint = hint;
        }
    }

    public void Cancel()
    {
        lock (gate)
        {
            generation++;
            recognizedLanguage = null;
            if (currentPress is null) return;
            currentPress.Started.TrySetResult(false);
            currentPress.Stop.Cancel();
            currentPress.Released.TrySetResult();
            currentPress = null;
        }
    }

    private async Task<(string Text, string? Language)> DecodeAsync(Press press, ChannelReader<byte[]> audio, string captureMode)
    {
        if (whisper != null)
        {
            using var samples = new MemoryStream();
            await foreach (byte[] buffer in audio.ReadAllAsync())
            {
                if (press.Cancelled) return ("", null);
                if (buffer.Length != 0)
                {
                    samples.Write(buffer);
                    continue;
                }
                // A pause ended this command. The microphone is already recording the next one.
                var command = await whisper.TranscribeAsync(samples.GetBuffer().AsMemory(0, (int)samples.Length),
                    captureMode, press.Hint, press.Stop.Token);
                samples.SetLength(0);
                if (!press.Cancelled) Heard?.Invoke(press.Generation, command.Text, command.Language);
            }
            // Nothing was said after the last pause.
            if (press.Continuous && samples.Length == 0) return ("", null);
            return await whisper.TranscribeAsync(samples.GetBuffer().AsMemory(0, (int)samples.Length),
                captureMode, press.Hint, press.Stop.Token);
        }
        string committed = "";
        string previousPartial = "";
        int samplesSincePartial = 0;
        string final;
        try
        {
            await foreach (byte[] buffer in audio.ReadAllAsync())
            {
                if (press.Cancelled) break;
                if (buffer.Length == 0)
                {
                    string command = Append(committed, recognizer!.FinalResult(), "text");
                    committed = previousPartial = "";
                    samplesSincePartial = 0;
                    Heard?.Invoke(press.Generation, command, "en");
                    continue;
                }
                samplesSincePartial += buffer.Length / sizeof(short);
                bool endpoint = recognizer!.AcceptWaveform(buffer, buffer.Length);
                if (!endpoint && samplesSincePartial < SampleRate / 10) continue;
                samplesSincePartial = 0;
                // A pause may end a segment while the user is still holding the hotkey.
                if (endpoint) committed = Append(committed, recognizer.Result(), "text");
                string partial = endpoint ? committed : Append(committed, recognizer.PartialResult(), "partial");
                if (partial == previousPartial || press.Released.Task.IsCompleted) continue;
                previousPartial = partial;
                Partial?.Invoke(press.Generation, partial);
            }
        }
        finally
        {
            final = recognizer!.FinalResult(); // Flush even cancelled audio between presses.
        }
        return press.Cancelled ? ("", null) : (Append(committed, final, "text"), "en");
    }

    private async Task CaptureAsync(Press press, ChannelWriter<byte[]> writer, Task previousRecording)
    {
        try
        {
            await previousRecording.ConfigureAwait(false);
            if (press.Released.Task.IsCompleted) return;
            using var input = createInput();
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int bytes = 0;
            SpeechEndpoint? endpoint = press.Continuous ? new SpeechEndpoint() : null;
            var lead = new Queue<byte[]>();
            int leadBytes = 0;
            input.DataAvailable += (_, data) =>
            {
                if (press.Cancelled) return;
                byte[] buffer = data.BufferSpan.ToArray();
                var signal = endpoint?.Add(buffer) ?? SpeechEndpoint.Signal.None;
                if (endpoint is { Speaking: false } && signal != SpeechEndpoint.Signal.Ended)
                {
                    // Nobody is speaking. Keep only the moment before the next command starts.
                    lead.Enqueue(buffer);
                    leadBytes += buffer.Length;
                    while (leadBytes > LeadBytes) leadBytes -= lead.Dequeue().Length;
                    if (signal != SpeechEndpoint.Signal.Silent) return;
                    endpoint.WaitAgain();
                    if (!press.Released.Task.IsCompleted) Paused?.Invoke(press.Generation, false);
                    return;
                }
                Exception? problem = null;
                while (problem == null && lead.TryDequeue(out byte[]? earlier)) problem = Keep(earlier);
                lead.Clear();
                leadBytes = 0;
                problem ??= Keep(buffer);
                if (problem == null && signal == SpeechEndpoint.Signal.Ended)
                {
                    if (writer.TryWrite(CommandEnd))
                    {
                        bytes = 0;
                        endpoint!.WaitAgain();
                        if (!press.Released.Task.IsCompleted) Paused?.Invoke(press.Generation, true);
                    }
                    else problem = new InvalidOperationException("Audio buffer full. Please try again.");
                }
                if (problem == null) return;
                writer.TryComplete(problem);
                press.Released.TrySetResult();

                Exception? Keep(byte[] audio)
                {
                    if ((bytes += audio.Length) > MaximumSeconds * SampleRate * sizeof(short))
                        return new InvalidOperationException("Please use a shorter voice request.");
                    // Refuse a potentially truncated command if the decoder falls behind.
                    return writer.TryWrite(audio) ? null : new InvalidOperationException("Audio buffer full. Please try again.");
                }
            };
            input.RecordingStopped += (_, args) =>
            {
                press.Started.TrySetResult(false);
                if (args.Exception is not null) stopped.TrySetException(args.Exception);
                else if (!press.Released.Task.IsCompleted)
                    stopped.TrySetException(new IOException("Microphone disconnected."));
                else stopped.TrySetResult();
                press.Released.TrySetResult();
            };
            if (press.Released.Task.IsCompleted) return;
            input.StartRecording();
            press.Started.TrySetResult(true);
            await press.Released.Task;
            if (!stopped.Task.IsCompleted) input.StopRecording();
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(1));
        }
        catch (Exception error) { writer.TryComplete(error); }
        finally
        {
            press.Started.TrySetResult(false);
            writer.TryComplete();
        }
    }

    private static string Append(string text, string json, string property)
    {
        using var document = JsonDocument.Parse(json);
        string addition = document.RootElement.GetProperty(property).GetString()!.Trim();
        return text.Length == 0 ? addition : addition.Length == 0 ? text : $"{text} {addition}";
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            Cancel();
            // Never free native handles underneath a pending model load or final audio frame.
            _ = Task.WhenAll(warmup ?? Task.CompletedTask, lastTranscript).ContinueWith(_ =>
            {
                whisper?.Dispose();
                recognizer?.Dispose();
                model?.Dispose();
            }, TaskScheduler.Default);
        }
    }
}
