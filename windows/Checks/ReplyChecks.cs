using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Clicky;

internal static class ReplyChecks
{
    internal static void Run()
    {
        if (!VoiceReply.Matches("nb-NO", "no") || !VoiceReply.Matches("nn-NO", "no") ||
            VoiceReply.Matches("en-US", "no") || VoiceReply.Matches("en-GB", "") ||
            VoiceReply.FirstSentence("ACTION:back. Next") != null ||
            VoiceReply.FirstSentence("Jeg kan hjelpe. Hva") != "Jeg kan hjelpe." ||
            VoiceReply.FirstSentence("Det er 2.5 timer") != null)
            throw new Exception("Unsafe partial reply or wrong voice.");
        string longAnswer = new string('x', 256) + " Nå er jeg klar. Good morning!";
        var parts = VoiceReply.Phrases(longAnswer).ToArray();
        if (parts.Any(p => p.Length is 0 or > 240) || !parts.Contains("Good morning!") ||
            VoiceReply.Phrases("[[en]] <audio>\nhei\u0001").Any(s => s.Contains('<') || s.Contains('[') || s.Any(char.IsControl)))
            throw new Exception("Unbounded or non-plain voice input.");
        Console.WriteLine("Speech boundaries, voice isolation and plain text checks passed.");
    }

    // Opt-in. Only these synthetic phrases can be written as audio samples.
    internal static async Task CheckPackAsync()
    {
        Run();
        using (await ReplyVoicePack.OpenVerifiedAsync(ReplyVoicePack.DirectoryPath, default))
        {
            ReplyPhonemeChecks.Run(ReplyVoicePack.DirectoryPath);
            ReplySynthesisChecks.Run(ReplyVoicePack.DirectoryPath);
        }
        using var engine = new ReplyEngine();
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "windows", "Clicky", "Clicky.csproj")))
            root = root.Parent;
        if (root == null) throw new Exception("Run from a Clicky build directory.");
        string path = Directory.CreateDirectory(Path.Combine(root.FullName, ".tmp", "glide-voice", "samples")).FullName;
        using var decoder = WhisperVoice.TurboInstalled ? new WhisperVoice(true) : null;
        foreach (var (language, text) in new[] {
            ("no", "Hei! Hva kan jeg hjelpe deg med i dag?"),
            ("en", "Hello! What can I help you with today?")
        })
        {
            var watch = Stopwatch.StartNew();
            await engine.RenderAsync(language, "", default);
            Console.WriteLine($"{language} warm-up {watch.Elapsed.TotalMilliseconds:F1} ms.");
            using var sample = new MemoryStream();
            foreach (string phrase in VoiceReply.Phrases(text))
            {
                watch.Restart();
                byte[] pcm = await engine.RenderAsync(language, phrase, default);
                if (pcm.Length < 4400 || !pcm.Any(v => v != 0)) throw new Exception("Missing spoken reply.");
                Console.WriteLine($"{language} synthesized {pcm.Length / 44100d:F2}s in {watch.Elapsed.TotalMilliseconds:F1} ms.");
                sample.Write(pcm);
                sample.Write(new byte[4410]);
            }
            var format = new WaveFormat(22050, 16, 1);
            using (var file = new WaveFileWriter(Path.Combine(path, language + ".wav"), format))
                file.Write(sample.GetBuffer(), 0, (int)sample.Length);
            if (decoder == null) continue;
            var (transcript, tag) = await decoder.TranscribeAsync(Resample(sample.ToArray()), "turbo-auto", "", default);
            Console.WriteLine($"Heard ({tag}) {transcript}");
            if (tag != language || ReplyLanguage.Resolve(transcript, tag) != language)
                throw new Exception("Wrong language after round trip.");
        }
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            await engine.RenderAsync("no", "Hei.", cancellation.Token);
            throw new Exception("A cancelled request completed.");
        }
        catch (OperationCanceledException) { }
        if ((await engine.RenderAsync("no", "Velkommen tilbake.", default)).Length == 0)
            throw new Exception("Language switch after cancellation failed.");
    }

    private static byte[] Resample(byte[] pcm)
    {
        using var stream = new RawSourceWaveStream(new MemoryStream(pcm), new WaveFormat(22050, 16, 1));
        var resampled = new SampleToWaveProvider16(new WdlResamplingSampleProvider(stream.ToSampleProvider(), 16000));
        using var bytes = new MemoryStream();
        byte[] block = new byte[4096];
        int read;
        while ((read = resampled.Read(block)) > 0) bytes.Write(block, 0, read);
        return bytes.ToArray();
    }

    // Score both passes on the same audio. No access to a microphone, user vocabulary or desktop.
    internal static async Task BenchmarkAsync()
    {
        static string Words(string text) => Regex.Replace(text.ToLowerInvariant(), @"[^\p{L}\d]+", " ").Trim();
        (string Language, string Phrase)[] cases =
        [
            ("no", "Hva er klokka?"), ("no", "Hva er klokka nå?"), ("no", "Åpne kalkulatoren."),
            ("no", "Gå tilbake."), ("no", "Neste fane."), ("no", "Hei, hvordan går det?"),
            ("no", "Skriv til Johan på Teams, hei, hvordan går det?"), ("no", "Hvilken app er jeg i?"),
            ("no", "Hva kan du hjelpe meg med?"),
            ("no", "Kan du finne samtalen min med Lars Christian i Mattermost?"),
            ("no", "Åpne Teams og finn Johan."), ("no", "Hva er datoen i dag?"),
            ("en", "What time is it?"), ("en", "Open Calculator."), ("en", "Go back."),
            ("en", "Next tab."), ("en", "What can you do?"), ("en", "What day is it today?")
        ];
        using var decoder = new WhisperVoice(true);
        using var engine = new ReplyEngine();
        var clips = new byte[cases.Length][];
        for (int index = 0; index < cases.Length; index++)
        {
            var (language, text) = cases[index];
            var pcm = await engine.RenderAsync(language, text, default);
            clips[index] = [.. Resample(pcm), .. new byte[3200]];
        }
        foreach (string terms in new[] { "", "Teams, Mattermost, Outlook, Edge, Johan, Lars Christian" })
        {
            int languages = 0, exact = 0;
            var times = new double[cases.Length];
            for (int i = 0; i < cases.Length; i++)
            {
                var (language, expected) = cases[i];
                long start = Stopwatch.GetTimestamp();
                var (heard, detected) = await decoder.TranscribeAsync(clips[i], "turbo-auto", terms, default);
                times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                string resolved = ReplyLanguage.Resolve(heard, detected);
                if (resolved == language) languages++;
                if (Words(heard) == Words(expected)) exact++;
                else Console.WriteLine($"{language} → {resolved} | {expected} → {heard}");
            }
            Array.Sort(times);
            double median = (times[(times.Length - 1) / 2] + times[times.Length / 2]) / 2;
            Console.WriteLine($"Hints {terms.Length != 0}, language {languages}/{cases.Length}, exact words {exact}/{cases.Length}, " +
                $"median {median:F0} ms, max {times[^1]:F0} ms.");
        }
    }
}
