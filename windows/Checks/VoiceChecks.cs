using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using LocalSynthesizer = Windows.Media.SpeechSynthesis.SpeechSynthesizer;

namespace Clicky;

internal static class VoiceChecks
{
    public static async Task RunAsync()
    {
        foreach (string mode in new[] { "auto", "turbo-auto" })
        {
            foreach (string code in new[] { "no", "nb", "nn", "en", "sv" })
                if (WhisperVoice.LanguageFor(mode, code) != code) throw new Exception($"Lost {code} in {mode}.");
            if (WhisperVoice.LanguageFor(mode) != null || WhisperVoice.LanguageFor(mode, "auto") != null)
                throw new Exception("Missing Whisper language was guessed.");
        }
        if (WhisperVoice.LanguageFor("no", "en") != "no" || WhisperVoice.LanguageFor("turbo-no", "en") != "no" ||
            WhisperVoice.LanguageFor("en", "no") != "en" || WhisperVoice.LanguageFor("turbo-en", "no") != "en")
            throw new Exception("A forced decoder language was overridden.");

        foreach (bool turbo in new[] { false, true })
        {
            using var invalid = new MemoryStream([1, 2, 3]);
            try
            {
                await WhisperVoice.CopyVerifiedAsync(invalid, Stream.Null, new Progress<string>(), default, turbo);
                throw new Exception("Truncated Whisper model accepted.");
            }
            catch (InvalidDataException) { }
            try
            {
                await WhisperVoice.InstallAsync(new Progress<string>(), new CancellationToken(true), turbo);
                throw new Exception("Cancelled speech model installation continued.");
            }
            catch (OperationCanceledException) { }
        }

        var devices = new ConcurrentQueue<MemoryInput>();
        using var voice = new LocalVoice(() => devices.TryDequeue(out var device)
            ? device : throw new InvalidOperationException("Unexpected device open."));
        var errors = new ConcurrentQueue<string>();
        voice.Error += (_, error) => errors.Enqueue(error);
        async Task<MemoryInput> BeginAsync()
        {
            var input = new MemoryInput();
            devices.Enqueue(input);
            Task<bool> started = voice.StartAsync();
            if (voice.RecognizedLanguage != null) throw new Exception("Language leaked into the next recording.");
            if (started != voice.StartAsync() || !await started.WaitAsync(TimeSpan.FromSeconds(5)) || !input.Started)
                throw new Exception("A repeated hotkey opened another device or listening was announced early.");
            return input;
        }

        byte[]? norwegianSpeech = null;
        if (WhisperVoice.Installed || WhisperVoice.TurboInstalled)
        {
            norwegianSpeech = await SynthesizeNorwegianAsync();
            if (norwegianSpeech == null) Console.WriteLine("Norwegian speech check skipped. No local Norwegian voice.");
        }
        foreach (bool turbo in new[] { false, true })
        {
            string model = turbo ? "Whisper Large v3 Turbo" : "Whisper Small";
            if (!(turbo ? WhisperVoice.TurboInstalled : WhisperVoice.Installed))
            {
                Console.WriteLine($"{model} checks skipped. Download in Settings first.");
                continue;
            }
            await voice.WarmAsync(turbo ? "turbo-en" : "en");
            if (!voice.Ready) throw new Exception("Whisper did not warm up.");
            await CheckCaptureAsync(voice, devices, errors);
            voice.Hint = "Mattermost, Jordan Parker";
            var empty = await BeginAsync();
            empty.Write(new byte[32000]);
            if (await voice.FinishAsync() != "" || voice.RecognizedLanguage != null)
                throw new Exception("Whisper hallucinated speech or language from silence.");

            var noise = new byte[64000];
            var random = new Random(1729);
            for (int offset = 0; offset < noise.Length; offset += 2)
                BitConverter.TryWriteBytes(noise.AsSpan(offset), (short)random.Next(-500, 501));
            var staticInput = await BeginAsync();
            staticInput.Write(noise);
            voice.SetCurrentHint("Mattermost, Jordan Parker");
            if (await voice.FinishAsync() != "") throw new Exception("Whisper emitted a command from background noise.");

            var beforeSwitch = await BeginAsync();
            beforeSwitch.Write(new byte[640]);
            await voice.WarmAsync(turbo ? "turbo-no" : "no").WaitAsync(TimeSpan.FromSeconds(5));
            if (!beforeSwitch.Disposed || beforeSwitch.Stops != 1 || await voice.FinishAsync() != "" || !errors.IsEmpty)
                throw new Exception("Switching speech languages left the previous recording active.");
            var norwegian = await BeginAsync();
            norwegian.Write(new byte[32000]);
            if (await voice.FinishAsync() != "" || voice.RecognizedLanguage != null)
                throw new Exception("Norwegian mode transcribed silence.");
            if (norwegianSpeech != null)
            {
                var forced = await BeginAsync();
                forced.Write(norwegianSpeech);
                if ((await voice.FinishAsync()).Length == 0 || voice.RecognizedLanguage != "no")
                    throw new Exception($"{model} lost the forced Norwegian language.");
            }
            await voice.WarmAsync(turbo ? "turbo-en" : "en");

            if (Synthesize("Write a message to Jordan Parker and say, what are you up to?") is { } speech)
            {
                var request = await BeginAsync();
                request.Write(speech);
                voice.SetCurrentHint("Mattermost, Jordan Parker");
                var release = Stopwatch.StartNew();
                string text = await voice.FinishAsync();
                Console.WriteLine($"{model} English, synthetic message, release to result {release.Elapsed.TotalMilliseconds:F1} ms.");
                if (voice.RecognizedLanguage != "en" || !text.Contains("Jordan Parker", StringComparison.OrdinalIgnoreCase)
                    || !text.Contains("what are you up to", StringComparison.OrdinalIgnoreCase))
                    throw new Exception($"Incorrect Whisper English message '{text}'. {string.Join(", ", errors)}");

                var quiet = new byte[speech.Length];
                for (int offset = 0; offset + 1 < speech.Length; offset += 2)
                    BitConverter.TryWriteBytes(quiet.AsSpan(offset), (short)(BitConverter.ToInt16(speech, offset) / 32));
                var distant = await BeginAsync();
                distant.Write(quiet);
                var draining = voice.FinishAsync();
                var interrupted = await BeginAsync();
                if (!(await draining).Contains("what are you up to", StringComparison.OrdinalIgnoreCase))
                    throw new Exception($"{model} lost the quiet message.");
                if (voice.RecognizedLanguage != null)
                    throw new Exception("The previous decoder published a language during the next recording.");
                interrupted.Write(speech);
                var pending = voice.FinishAsync();
                release.Restart();
                voice.Cancel();
                if (voice.RecognizedLanguage != null) throw new Exception("Cancelled speech retained its language.");
                var next = await BeginAsync();
                Console.WriteLine($"{model} interrupted, next capture ready in {release.Elapsed.TotalMilliseconds:F1} ms.");
                if (!interrupted.Disposed) throw new Exception("Two capture devices were open together.");
                next.Write(speech);
                var replacement = voice.FinishAsync();
                if (await pending != "") throw new Exception("Whisper submitted a cancelled transcription.");
                if (!(await replacement).Contains("what are you up to", StringComparison.OrdinalIgnoreCase))
                    throw new Exception($"{model} lost the next request after an interruption.");
                await voice.WarmAsync(turbo ? "turbo-auto" : "auto");
                var detected = await BeginAsync();
                detected.Write(speech);
                release.Restart();
                text = await voice.FinishAsync();
                Console.WriteLine($"{model} Auto ({voice.RecognizedLanguage}), synthetic message, release to result {release.Elapsed.TotalMilliseconds:F1} ms.");
                if (voice.RecognizedLanguage != "en" || !text.Contains("what are you up to", StringComparison.OrdinalIgnoreCase)
                    || !errors.IsEmpty)
                    throw new Exception($"Incorrect auto-language transcription '{text}'. {string.Join(", ", errors)}");
            }
            if (norwegianSpeech != null)
            {
                await voice.WarmAsync(turbo ? "turbo-auto" : "auto");
                var detected = await BeginAsync();
                voice.SetCurrentHint("Microsoft Teams, Outlook, Mattermost");
                detected.Write(norwegianSpeech);
                var release = Stopwatch.StartNew();
                string text = await voice.FinishAsync();
                Console.WriteLine($"{model} Auto ({voice.RecognizedLanguage}), Norwegian synthetic message, release to result {release.Elapsed.TotalMilliseconds:F1} ms.");
                if (voice.RecognizedLanguage is not ("no" or "nb" or "nn") ||
                    !text.Contains("Johan", StringComparison.OrdinalIgnoreCase))
                    throw new Exception($"{model} lost the Norwegian language in Auto.");
                voice.Cancel();
                if (voice.RecognizedLanguage != null) throw new Exception("Cancellation retained a previous language.");
            }
        }

        if (!Directory.Exists(LocalVoice.ModelPath))
        {
            Console.WriteLine(@"Vosk checks skipped. Run windows\setup-voice.ps1 first.");
            return;
        }
        await voice.WarmAsync();
        if (!voice.Ready) throw new Exception("Local recognizer did not warm up.");
        await CheckCaptureAsync(voice, devices, errors);
        var cancelled = await BeginAsync();
        cancelled.Write(new byte[640]);
        voice.Cancel();
        if (await voice.FinishAsync() != "") throw new Exception("Cancelled speech was submitted.");
        var silence = await BeginAsync();
        silence.Write(new byte[3200]);
        if (await voice.FinishAsync() != "" || !cancelled.Disposed || !silence.Disposed || !errors.IsEmpty)
            throw new Exception("Voice cancellation or silence handling failed.");

        byte[]? samples = Synthesize("scroll down");
        if (samples is null)
        {
            Console.WriteLine("Speech synthesis check skipped. No English SAPI voice installed.");
            return;
        }
        var partials = new ConcurrentQueue<string>();
        // Stall the previous decoder deterministically while the next device opens.
        var decoding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        long previousId = 0;
        void HoldDecoder(long id, string text)
        {
            previousId = id;
            decoding.TrySetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Decoder stalled.");
        }
        voice.Partial += HoldDecoder;
        var previous = await BeginAsync();
        for (int offset = 0; offset < samples.Length; offset += 640)
            previous.Write(samples[offset..Math.Min(offset + 640, samples.Length)]);
        MemoryInput simulated;
        try
        {
            await decoding.Task.WaitAsync(TimeSpan.FromSeconds(5));
            voice.Cancel();
            simulated = await BeginAsync();
            if (!previous.Disposed) throw new Exception("Previous recording device was still in use.");
            if (voice.IsCurrent(previousId)) throw new Exception("A queued partial crossed into the next recording.");
        }
        finally
        {
            voice.Partial -= HoldDecoder;
            resume.Set();
        }
        voice.Partial += (_, text) => partials.Enqueue(text);
        var clock = Stopwatch.StartNew();
        for (int offset = 0; offset < samples.Length; offset += 640)
        {
            simulated.Write(samples[offset..Math.Min(offset + 640, samples.Length)]);
            double delay = (offset + 640) / 32.0 - clock.Elapsed.TotalMilliseconds;
            if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay));
        }
        clock.Restart();
        string transcript = await voice.FinishAsync();
        Console.WriteLine($"Local voice, synthetic speech, release to final result {clock.Elapsed.TotalMilliseconds:F1} ms.");
        if (!errors.IsEmpty || transcript != "scroll down" || voice.RecognizedLanguage != "en" || partials.IsEmpty || !simulated.Disposed)
            throw new Exception($"Incorrect local transcription '{transcript}'. {string.Join(", ", errors)}");
        if (await voice.FinishAsync() != "") throw new Exception("Duplicate voice submission.");
    }

    private static async Task CheckCaptureAsync(LocalVoice voice, ConcurrentQueue<MemoryInput> devices,
        ConcurrentQueue<string> errors)
    {
        var limit = TimeSpan.FromSeconds(5);
        foreach (bool cancel in new[] { false, true })
        {
            var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var allowOpen = new ManualResetEventSlim();
            var delayed = new MemoryInput(input =>
            {
                opening.TrySetResult();
                if (!allowOpen.Wait(limit)) throw new TimeoutException("Microphone never resumed.");
                input.Write(new byte[640]);
            });
            devices.Enqueue(delayed);
            var started = voice.StartAsync();
            try
            {
                await opening.Task.WaitAsync(limit);
                if (cancel) voice.Cancel();
                var result = voice.FinishAsync();
                if (!started.IsCompletedSuccessfully || await started || !result.IsCompletedSuccessfully || await result != "")
                    throw new Exception("Key release before microphone readiness waited on the driver or accepted late audio.");
            }
            finally { allowOpen.Set(); }
            await delayed.Closed.Task.WaitAsync(limit);
            if (delayed.Stops != 1 || !errors.IsEmpty) throw new Exception("A cancelled device leaked or failed.");
        }

        var failed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnFailure(long id, string _) => failed.TrySetResult(id);
        voice.Error += OnFailure;
        try
        {
            var denied = new MemoryInput(input => input.Fail(new UnauthorizedAccessException()));
            devices.Enqueue(denied);
            if (await voice.StartAsync().WaitAsync(limit)) throw new Exception("Listening reported after immediate disconnect.");
            long failedId = await failed.Task.WaitAsync(limit);
            if (voice.RecognizedLanguage != null || !voice.IsCurrent(failedId) || !denied.Disposed || denied.Stops != 0 ||
                !errors.TryDequeue(out string? error) || !error.Contains("microphone access") || !errors.IsEmpty)
                throw new Exception("Microphone denial was lost or the stopped device was stopped twice.");
            var recovered = new MemoryInput();
            devices.Enqueue(recovered);
            if (!await voice.StartAsync().WaitAsync(limit) || voice.IsCurrent(failedId))
                throw new Exception("A delayed device error could cancel the replacement recording.");
            if (await voice.FinishAsync().WaitAsync(limit) != "" || !recovered.Disposed || !errors.IsEmpty)
                throw new Exception("Recording did not recover from microphone denial.");
        }
        finally { voice.Error -= OnFailure; }
    }

    internal static byte[]? Synthesize(string text)
    {
        using var stream = new MemoryStream();
        using var speaker = new SpeechSynthesizer();
        speaker.SetOutputToAudioStream(stream,
            new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
        var voice = speaker.GetInstalledVoices().Where(item => item.Enabled).Select(item => item.VoiceInfo)
            .FirstOrDefault(info => info.Culture.TwoLetterISOLanguageName == "en" &&
                (info.Id.StartsWith("TTS_MS_", StringComparison.OrdinalIgnoreCase) ||
                 info.Id.StartsWith("MSTTS_V", StringComparison.OrdinalIgnoreCase)));
        if (voice?.Culture.TwoLetterISOLanguageName != "en") return null;
        speaker.SelectVoice(voice.Name);
        speaker.Speak(text);
        return stream.ToArray();
    }

    private static async Task<byte[]?> SynthesizeNorwegianAsync()
    {
        var voice = LocalSynthesizer.AllVoices.FirstOrDefault(info => info.Language is "nb-NO" or "nn-NO" or "no-NO");
        if (voice == null) return null;
        using var speaker = new LocalSynthesizer { Voice = voice };
        using var audio = await speaker.SynthesizeTextToStreamAsync(
            "Skriv til Johan på Teams og si at jeg blir fem minutter forsinket.");
        using var file = new WaveFileReader(audio.AsStreamForRead());
        var resampled = new SampleToWaveProvider16(new WdlResamplingSampleProvider(file.ToSampleProvider(), 16000));
        using var output = new MemoryStream();
        byte[] buffer = new byte[4096];
        int count;
        while ((count = resampled.Read(buffer)) > 0) output.Write(buffer, 0, count);
        return output.ToArray();
    }

    internal sealed class MemoryInput(Action<MemoryInput>? start = null) : IWaveIn
    {
        public WaveFormat WaveFormat { get; set; } = new WaveFormat(16000, 16, 1);
        public event EventHandler<WaveInEventArgs>? DataAvailable;
        public event EventHandler<StoppedEventArgs>? RecordingStopped;
        public bool Started { get; private set; }
        public bool Disposed { get; private set; }
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Stops { get; private set; }
        public void StartRecording() { Started = true; start?.Invoke(this); }
        public void Fail(Exception error) => RecordingStopped?.Invoke(this, new StoppedEventArgs(error));
        public void Write(byte[] samples) => DataAvailable?.Invoke(this, new WaveInEventArgs(samples, samples.Length));
        public void StopRecording() { Stops++; RecordingStopped?.Invoke(this, new StoppedEventArgs(null)); }
        public void Dispose() { Disposed = true; Closed.TrySetResult(); }
    }
}
