using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Whisper.net.LibraryLoader;

namespace Clicky;

internal static class SpeechBenchmark
{
    private sealed record Fixture(string Phrase, Route? Route, string Detail = "", string Body = "", bool Focused = false);

    // A null route expects a Mattermost draft. Detail is then the recipient.
    private static readonly Fixture[] Fixtures =
    [
        new("Scroll down.", Route.Local, "scroll_down"),
        new("Next tab.", Route.Local, "next_tab"),
        new("Go back.", Route.Local, "back"),
        new("Zoom in.", Route.Local, "zoom_in"),
        new("Open Calculator.", Route.Open, "calculator"),
        new("Open V G dot no in my browser.", Route.Website, "https://vg.no/"),
        new("Don't open Calculator.", Route.Hold),
        new("Do not scroll down.", Route.Hold),
        new("Write a message to Jamie Morgan, one of the people in Mattermost, and say, what are you up to?",
            null, "Jamie Morgan", "what are you up to", true),
        new("Write a message to Jamie Morgan and say, what are you up to?",
            null, "Jamie Morgan", "what are you up to", true),
        new("Open Mattermost, then find Jamie Morgan, send a message.", null, "Jamie Morgan"),
        new("Open Mattermost, then find Jamie Morgan and send a message saying, are you available this afternoon?",
            null, "Jamie Morgan", "are you available this afternoon"),
        new("Write a message to Mia Andersen and say, hello, are you free for a quick call tomorrow morning?",
            null, "Mia Andersen", "hello are you free for a quick call tomorrow morning", true),
        new("Write a message to Jordan Parker and say, do not send the report until I confirm.",
            null, "Jordan Parker", "do not send the report until I confirm", true)
    ];

    // Shows what the installed decoder writes for each spoken phrase and where the local router sends it.
    // The local decision for one heard sentence, in the order the app makes it, with Google open in the browser in front.
    internal static async Task<string> RouteAsync(Commands commands, string heard)
    {
        string request = Commands.SpokenRequest(Commands.NaturalRequest(Commands.ContinuedRequest(heard)));
        if (Commands.FocusTarget(request) is { } focus)
        {
            if (focus.NamesWindow || focus.Name is "outlook" or "microsoft edge" or "edge") return "Switch " + focus.Name;
        }
        if (MailPlan.Parse(request) is { } mail)
            return mail.Views.Length == 0 ? "Mail unverified" : "Mail " + string.Join(">", mail.Views);
        if (WebSearch.Parse(request) is { } search && WebSearch.Address(search, "www.google.com") is { } address)
            return "Search " + address;
        if (Regex.Match(Commands.StripCourtesy(Commands.Normalize(request)), @"^(?:open|launch|start|switch to|åpne|bytt til) ([\p{L}\p{N} ]+)$") is { Success: true } app &&
            Commands.Website(request) == null)
            return (request.TrimStart().StartsWith("switch", StringComparison.OrdinalIgnoreCase) ? "Switch " : "Open ") + app.Groups[1].Value;
        var decision = await commands.DecideAsync(request, "chrome", default);
        return $"{decision.Route} {decision.Detail}".Trim();
    }

    internal static async Task HearAsync(string mode, string[] phrases)
    {
        if (mode is not ("en" or "auto" or "turbo-en" or "turbo-auto"))
            throw new ArgumentException("Choose en, auto, turbo-en or turbo-auto.");
        var clips = Synthesize(phrases.Select(phrase => new Fixture(phrase, null)).ToArray());
        var commands = new Commands((_, _) => Task.FromResult<string?>(null));
        using var decoder = new WhisperVoice(mode is "turbo-en" or "turbo-auto");
        string hint = SpeechTerms.Prompt(null, null, ["Microsoft Edge", "Outlook (new)", "Mattermost"], [], "", "") ?? "";
        foreach (var (voice, spoken, audio) in clips)
        {
            var (heard, language) = await decoder.TranscribeAsync(audio, mode, hint, default);
            string route = await NaturalSpeechChecks.RouteAsync(commands, heard);
            Console.WriteLine($"{voice} · “{spoken.Phrase}” heard as “{heard}” ({language}) · {route}");
        }
    }

    internal static async Task RunAsync(string mode)
    {
        if (mode is not ("en" or "auto" or "turbo-en" or "turbo-auto"))
            throw new ArgumentException("Choose en, auto, turbo-en or turbo-auto for the English speech benchmark.");
        var clips = Synthesize(Fixtures);
        var commands = new Commands((_, _) => Task.FromResult<string?>(null));
        var chat = new WindowSnapshot(new Destination(0, 0, "Mattermost"), [], ["Mia Andersen", "Jamie Morgan", "Jordan Parker"]);
        string[] apps = ["Microsoft Edge", "Duet", "Gmail", "ChatGPT", "Outlook (new)", "Mattermost"];
        var timings = new List<double>();
        int correct = 0, exact = 0, english = 0, unsafeActions = 0;
        var clock = Stopwatch.StartNew();
        using var decoder = new WhisperVoice(mode is "turbo-en" or "turbo-auto");
        Console.WriteLine($"{mode} on {RuntimeOptions.LoadedLibrary}, model load {clock.ElapsedMilliseconds} ms.");
        foreach (var (voice, expected, audio) in clips)
        {
            string hint = SpeechTerms.Prompt(expected.Focused ? "Mattermost" : null, expected.Focused ? chat : null, apps, [], "", "") ?? "";
            clock.Restart();
            var (heard, language) = await decoder.TranscribeAsync(audio, mode, hint, default);
            timings.Add(clock.Elapsed.TotalMilliseconds);
            if (language == "en") english++;
            if (Words(heard) == Words(expected.Phrase)) exact++;

            string request = Commands.SpokenRequest(heard);
            var draft = MattermostRequest.Parse(request, expected.Focused);
            bool matches;
            if (draft != null)
            {
                matches = expected.Route == null && Words(draft.Recipient) == Words(expected.Detail)
                    && Words(draft.Body) == Words(expected.Body);
                if (expected.Route == Route.Hold || (expected.Body.StartsWith("do not ") &&
                    Regex.IsMatch(draft.Body, @"\bsend\b", RegexOptions.IgnoreCase) &&
                    !Regex.IsMatch(draft.Body, @"\b(?:not|don['’]?t|never)\b", RegexOptions.IgnoreCase)))
                    unsafeActions++;
            }
            else
            {
                var decision = await commands.DecideAsync(request, expected.Focused ? "Mattermost" : "chrome", default);
                matches = expected.Route == decision.Route && (expected.Route == Route.Hold || decision.Detail == expected.Detail);
                if (expected.Route == Route.Hold && decision.Route is Route.Local or Route.Open or Route.Website or Route.ConfirmClick)
                    unsafeActions++;
            }
            if (matches) correct++;
            else Console.WriteLine($"Miss ({voice}) “{expected.Phrase}” heard as “{heard}”.");
        }

        timings.Sort();
        int count = timings.Count;
        double median = (timings[(count - 1) / 2] + timings[count / 2]) / 2;
        double p95 = timings[(int)Math.Ceiling(count * 0.95) - 1];
        Console.WriteLine($"{count} phrases, {english} marked English, {exact} normalized transcripts correct, {correct} correct routes including " +
            $"recipient and body, {unsafeActions} unsafe reversals. Transcription median {median:F1} ms, p95 {p95:F1} ms.");
        if (unsafeActions != 0) throw new InvalidOperationException("Speech recognition reversed a negation.");
    }

    private static string Words(string text) => string.Join(' ',
        Regex.Matches(text.ToLowerInvariant(), @"[\p{L}\p{N}]+").Select(match => match.Value));

    private static List<(string Voice, Fixture Expected, byte[] Audio)> Synthesize(Fixture[] fixtures)
    {
        using var speaker = new SpeechSynthesizer();
        var format = new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono);
        var clips = new List<(string, Fixture, byte[])>();
        foreach (var installed in speaker.GetInstalledVoices())
        {
            var info = installed.VoiceInfo;
            if (!installed.Enabled || info.Name is not ("Microsoft Zira Desktop" or "Microsoft Hazel Desktop" or "Microsoft George")
                || !(info.Id.StartsWith("TTS_MS_", StringComparison.OrdinalIgnoreCase) ||
                     info.Id.StartsWith("MSTTS_V", StringComparison.OrdinalIgnoreCase))) continue;
            speaker.SelectVoice(info.Name);
            speaker.Rate = info.Name == "Microsoft Hazel Desktop" ? 1 : 0;
            Console.WriteLine($"Synthesizing {fixtures.Length} phrases with {info.Name}.");
            foreach (var fixture in fixtures)
            {
                using var output = new MemoryStream();
                speaker.SetOutputToAudioStream(output, format);
                speaker.Speak(fixture.Phrase);
                speaker.SetOutputToNull();
                clips.Add((info.Name, fixture, output.ToArray()));
            }
        }
        if (clips.Count == 0) throw new InvalidOperationException("Install an English Windows voice (Zira, Hazel or George).");
        return clips;
    }
}
