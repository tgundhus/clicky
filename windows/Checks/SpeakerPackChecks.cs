using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class SpeakerPackChecks
{
    internal static async Task RunAsync()
    {
        const string one = "SPEAKER call 1 0.250 1.800 <NA> <NA> speaker_1 <NA> <NA>";
        const string two = "SPEAKER call 1 1.500 1.550 <NA> <NA> speaker_4 <NA> <NA>";
        var duration = TimeSpan.FromSeconds(3);
        var turns = await Parse(two + "\r\n" + one);
        if (turns.Length != 2 || turns[0].Start.TotalMilliseconds != 250 || turns[0].Speaker != 1 ||
            turns[0].End <= turns[1].Start || turns[1].Speaker != 4 || turns[1].End != duration ||
            (await Parse("")).Length != 0) throw new Exception("Unexpected speaker timeline.");

        foreach (string bad in new[] { one.Replace("_1", "_0"), two.Replace("_4", "_5"), two.Replace("call", "other"),
            one.Replace("0.250", "NaN"), one.Replace("0.250", "-1.0"), two.Replace("1.550", "4.5"),
            one.Replace("1.800", "0"), one[..14], new string('x', 500) })
        {
            try { await Parse(bad); throw new Exception("Invalid speaker timeline accepted."); }
            catch (InvalidDataException) { }
        }
        try { await Parse(one, new CancellationToken(true)); throw new Exception("Cancellation was ignored."); }
        catch (OperationCanceledException) { }

        var root = Directory.CreateTempSubdirectory("GlideSpeakerTest-");
        try
        {
            using var client = new HttpClient(new CorruptDownload());
            string folder = Path.Combine(root.FullName, "pack");
            try
            {
                await SpeakerPack.InstallIntoAsync(folder, client, new Progress<string>(), default);
                throw new Exception("Unverified speaker download accepted.");
            }
            catch (InvalidDataException) { }
            if (root.EnumerateFileSystemInfos().Any()) throw new Exception("Invalid speaker pack was retained.");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "nemo-speech.exe"), "invalid");
            try
            {
                await SpeakerPack.AnalyzeAsync(folder, Path.Combine(root.FullName, "clip.wav"), default);
                throw new Exception("Unverified speaker application accepted.");
            }
            catch (InvalidDataException) { }
        }
        finally { root.Delete(recursive: true); }
        Console.WriteLine("Speaker timeline, overlapping speech, cancellation and pack rejection passed.");

        Task<SpeakerTurn[]> Parse(string text, CancellationToken token = default) =>
            SpeakerPack.ReadTurnsAsync(new StringReader(text), duration, token);
    }

    internal static async Task CheckLiveAsync(string directory, string wavPath)
    {
        var timer = Stopwatch.StartNew();
        var turns = await SpeakerPack.AnalyzeAsync(directory, wavPath, default);
        Console.WriteLine($"Offline diarization returned {turns.Length} regions and " +
            $"{turns.Select(t => t.Speaker).Distinct().Count()} speakers in {timer.Elapsed.TotalSeconds:F2} s.");
        if (turns.Length == 0) throw new Exception("Expected speech in the synthetic test clip.");
    }

    private sealed class CorruptDownload : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[8_704_456]) });
    }
}
