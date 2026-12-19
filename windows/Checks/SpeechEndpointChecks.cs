using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class SpeechEndpointChecks
{
    private const int SampleRate = 16000;

    public static async Task RunAsync()
    {
        var silence = Feed(Audio((6.2, false)), 640);
        if (silence.Count != 1 || silence[0].Signal != SpeechEndpoint.Signal.Silent)
            throw new Exception("Six seconds of silence did not end once as silent.");

        var phrase = Audio((0.3, false), (1.0, true), (1.0, false));
        var ended = Feed(phrase, 640);
        if (ended.Count != 1 || ended[0].Signal != SpeechEndpoint.Signal.Ended)
            throw new Exception("A pause after speech did not end exactly once.");
        double pause = ended[0].Seconds - 1.3;
        if (pause < 0.7 || pause > 1.0) throw new Exception($"Pause ended {pause:0.00} s after speech.");

        var gapped = Feed(Audio((0.3, false), (1.0, true), (0.4, false), (1.0, true), (1.0, false)), 640);
        double gapPause = gapped.Count == 1 ? gapped[0].Seconds - 2.7 : -1;
        if (gapped.Count != 1 || gapped[0].Signal != SpeechEndpoint.Signal.Ended || gapPause < 0.7 || gapPause > 1.0)
            throw new Exception("A 400 ms gap ended speech early or twice.");

        var odd = Feed(phrase, 333);
        if (odd.Count != ended.Count || odd[0].Signal != ended[0].Signal || Math.Abs(odd[0].Seconds - ended[0].Seconds) > 0.02)
            throw new Exception("Odd buffer sizes changed the endpoint.");

        var click = Feed(Audio((0.5, false), (0.06, true), (6.5, false)), 640);
        if (click.Count != 1 || click[0].Signal != SpeechEndpoint.Signal.Silent)
            throw new Exception("A 60 ms click counted as speech.");

        // Active listening keeps one recording open. The endpoint waits again after each silence and each command.
        var waiting = new SpeechEndpoint();
        if (waiting.Add(Audio((5.0, false))) != SpeechEndpoint.Signal.None) throw new Exception("Five seconds of silence ended the wait.");
        waiting.WaitAgain();
        if (waiting.Add(Audio((5.0, false))) != SpeechEndpoint.Signal.None)
            throw new Exception("The wait for speech did not start over after a command finished.");
        if (waiting.Add(Audio((1.2, false))) != SpeechEndpoint.Signal.Silent) throw new Exception("A restarted wait never ended.");
        waiting.WaitAgain();
        if (waiting.Add(Audio((0.3, false), (1.0, true), (1.0, false))) != SpeechEndpoint.Signal.Ended)
            throw new Exception("Speech after a restarted wait was not heard.");
        var speaking = new SpeechEndpoint();
        speaking.Add(Audio((0.3, false), (1.0, true)));
        speaking.WaitAgain();
        if (speaking.Add(Audio((1.0, false))) != SpeechEndpoint.Signal.Ended) throw new Exception("Restarting the wait postponed the end of speech.");
        if (speaking.Speaking) throw new Exception("A finished command still counted as speech.");
        speaking.WaitAgain();
        if (speaking.Add(Audio((0.3, false), (1.0, true), (1.0, false))) != SpeechEndpoint.Signal.Ended)
            throw new Exception("The next command in the same recording was not heard.");

        // Whisper writes a spoken site straight after the verb. The site still opens, and its name is not a refusal.
        foreach (var (heard, request) in new[]
        {
            ("OpenVG.no", "Open VG.no"), ("OpenNRK.no.", "Open NRK.no."), ("OpenGithub.com", "Open Github.com"),
            ("Openvg.no in my browser", "Open vg.no in my browser"), ("ÅpneVG.no", "Åpne VG.no"),
            ("OpenOpenAI.com", "Open OpenAI.com"), ("OpenAI.com", "OpenAI.com"), ("Open VG.no", "Open VG.no"),
            ("Open Outlook", "Open Outlook"), ("Opening hours", "Opening hours"), ("open matter most", "open Mattermost")
        })
            if (Commands.SpokenRequest(heard) != request)
                throw new Exception($"“{heard}” was understood as “{Commands.SpokenRequest(heard)}”.");
        var router = new Commands((_, _) => Task.FromResult<string?>(null));
        foreach (var (heard, address) in new[]
        {
            ("OpenVG.no", "https://vg.no/"), ("OpenNRK.no.", "https://nrk.no/"), ("OpenGithub.com", "https://github.com/"),
            ("Go to VG.no.", "https://vg.no/"), ("Open VG dot no", "https://vg.no/"), ("OpenOpenAI.com", "https://openai.com/")
        })
        {
            var decision = await router.DecideAsync(Commands.SpokenRequest(heard), "chrome", default);
            if (decision.Route != Route.Website || decision.Detail != address) throw new Exception($"“{heard}” returned {decision}.");
        }
        if (Commands.IsSensitiveRequest("search vg.no for the weather") || !Commands.IsSensitiveRequest("no, open vg.no") ||
            !Commands.IsSensitiveRequest("do not open vg.no") || !Commands.IsSensitiveRequest("open it. no"))
            throw new Exception("A .no address was read as a refusal, or a refusal was missed.");
        if ((await router.DecideAsync("Don't open VG.no", "chrome", default)).Route != Route.Hold)
            throw new Exception("A refused site was opened.");

        foreach (var (heard, command) in new[]
        {
            ("Okay, open my calendar", "open my calendar"),
            ("Now open Outlook", "open Outlook"),
            ("And now scroll down", "scroll down"),
            ("Also, zoom in", "zoom in"),
            ("Now", "Now"),
            ("And see if there is anything to do today.", "see if there is anything to do today."),
            ("then open my calendar", "open my calendar"),
            ("And then, find my calendar", "find my calendar"),
            ("og så åpne kalenderen", "åpne kalenderen"),
            ("Så åpne e-posten min", "åpne e-posten min"),
            ("Open my email", "Open my email"),
            ("Android Studio", "Android Studio"),
            ("next tab", "next tab"),
            ("and", "and")
        })
            if (Commands.ContinuedRequest(heard) != command)
                throw new Exception($"“{heard}” continued as “{Commands.ContinuedRequest(heard)}”.");

        // An earlier build saved a third mode under its own key. That choice is active listening now.
        var prior = JsonSerializer.Deserialize<Preferences>("""{"VoiceToggle":true,"VoiceSmart":true}""")!;
        if (!prior.VoiceToggle) throw new Exception("A saved voice mode did not load as active listening.");
        if (JsonSerializer.Deserialize<Preferences>("{}")!.VoiceToggle) throw new Exception("Hold is no longer the default voice mode.");

        string recording = await CheckContinuousRecordingAsync();
        Console.WriteLine($"Active listening checks passed: pause ends at {pause:0.00} s, spoken sites open, connectors are dropped. {recording}");
        Console.WriteLine(await NaturalSpeechChecks.ReplaySessionAsync());
    }

    // One recording, three commands. The microphone is opened once and never closed while a command is transcribed.
    private static async Task<string> CheckContinuousRecordingAsync()
    {
        string? mode = WhisperVoice.TurboInstalled ? "turbo-en" : WhisperVoice.Installed ? "en" :
            Directory.Exists(LocalVoice.ModelPath) ? "fast" : null;
        byte[]? scroll = mode == null ? null : VoiceChecks.Synthesize("scroll down");
        byte[]? calculator = mode == null ? null : VoiceChecks.Synthesize("open calculator");
        if (mode == null || scroll == null || calculator == null)
            return "Continuous recording skipped: it needs a speech model and an English Windows voice.";

        var input = new VoiceChecks.MemoryInput();
        int opened = 0;
        using var voice = new LocalVoice(() => { opened++; return input; });
        var commands = new ConcurrentQueue<string>();
        var pauses = new ConcurrentQueue<bool>();
        var errors = new ConcurrentQueue<string>();
        using var arrived = new SemaphoreSlim(0);
        voice.Heard += (_, text, _) => { commands.Enqueue(text); arrived.Release(); };
        voice.Paused += (_, spoke) => pauses.Enqueue(spoke);
        voice.Error += (_, error) => errors.Enqueue(error);
        await voice.WarmAsync(mode);
        if (!await voice.StartAsync(true).WaitAsync(TimeSpan.FromSeconds(5))) throw new Exception("The continuous recording did not start.");

        async Task WriteAsync(byte[] pcm, bool paced)
        {
            var clock = Stopwatch.StartNew();
            for (int offset = 0; offset < pcm.Length; offset += 640)
            {
                input.Write(pcm[offset..Math.Min(offset + 640, pcm.Length)]);
                // Vosk decodes as it listens and holds two seconds of audio, so feed it at speaking pace.
                double delay = (offset + 640) / 32.0 - clock.Elapsed.TotalMilliseconds;
                if (paced && mode == "fast" && delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay));
            }
        }

        // Longer than any one command may be. Silence between commands is not part of a command.
        await WriteAsync(Audio((40, false)), false);
        await WriteAsync(scroll, true);
        await WriteAsync(Audio((1.0, false)), true);
        // Said while the first command is still being transcribed.
        await WriteAsync(calculator, true);
        await WriteAsync(Audio((1.0, false)), true);
        for (int expected = 0; expected < 2; expected++)
            if (!await arrived.WaitAsync(TimeSpan.FromSeconds(60)))
                throw new Exception($"Heard {commands.Count} of 2 commands. {string.Join(", ", errors)}");
        string[] heard = commands.ToArray();
        if (!heard[0].Contains("scroll", StringComparison.OrdinalIgnoreCase) ||
            !heard[1].Contains("calculator", StringComparison.OrdinalIgnoreCase))
            throw new Exception($"Commands were heard as “{heard[0]}” and “{heard[1]}”.");
        if (opened != 1 || input.Disposed || input.Stops != 0 || !errors.IsEmpty)
            throw new Exception($"The microphone closed between commands. {string.Join(", ", errors)}");
        if (pauses.Count(spoke => spoke) != 2 || pauses.Count(spoke => !spoke) != 6)
            throw new Exception($"Forty quiet seconds and two commands gave {pauses.Count(spoke => !spoke)} quiet and {pauses.Count(spoke => spoke)} spoken pauses.");

        // Pressing the shortcut again ends the recording and still returns a command that had no pause yet.
        await WriteAsync(scroll, true);
        string last = await voice.FinishAsync().WaitAsync(TimeSpan.FromSeconds(60));
        string final = last.Length != 0 ? last : commands.Last();
        if (commands.Count + (last.Length != 0 ? 1 : 0) != 3 || !final.Contains("scroll", StringComparison.OrdinalIgnoreCase))
            throw new Exception($"The command before the stop was lost: “{final}”.");
        await input.Closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (input.Stops != 1 || !errors.IsEmpty) throw new Exception("The continuous recording did not close once.");
        return $"Three commands from one continuous recording ({mode}).";
    }

    // Quiet noise stays under the speech floor; the tone is well above it.
    private static byte[] Audio(params (double Seconds, bool Speech)[] parts)
    {
        var random = new Random(7);
        var pcm = new List<byte>();
        int index = 0;
        foreach (var (seconds, speech) in parts)
        {
            for (int end = index + (int)Math.Round(seconds * SampleRate); index < end; index++)
            {
                short sample = speech ? (short)(6000 * Math.Sin(2 * Math.PI * 220 * index / SampleRate))
                    : (short)random.Next(-30, 31);
                pcm.Add((byte)sample);
                pcm.Add((byte)(sample >> 8));
            }
        }
        return pcm.ToArray();
    }

    private static List<(double Seconds, SpeechEndpoint.Signal Signal)> Feed(byte[] pcm, int size)
    {
        var endpoint = new SpeechEndpoint();
        var signals = new List<(double Seconds, SpeechEndpoint.Signal Signal)>();
        for (int offset = 0; offset < pcm.Length; offset += size)
        {
            int count = Math.Min(size, pcm.Length - offset);
            var signal = endpoint.Add(pcm.AsSpan(offset, count));
            if (signal != SpeechEndpoint.Signal.None) signals.Add(((offset + count) / 2.0 / SampleRate, signal));
        }
        return signals;
    }
}
