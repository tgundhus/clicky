using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using NAudio.Wave;

namespace Clicky;

internal static class SpeakerNameChecks
{
    private static readonly MeetingParticipant Kari = new("Kari Nord", "kari@example.org", true);
    private static readonly MeetingParticipant Alex = new("Alex Hill", null, true);
    private static TimeSpan At(double seconds) => TimeSpan.FromSeconds(seconds);

    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("speakers-");
        try
        {
            var store = new SpeakerMemory(Path.Combine(root.FullName, "aliases.bin"));
            SpeakerTurn[] turns = [new(At(0), At(4), 1), new(At(4), At(8), 2),
                new(At(8), At(12), 1), new(At(12), At(16), 2)];
            var names = new SpeakerNames();
            var stale = new SpeakerNames();
            var edge = new SpeakerNames();
            var ambiguous = new SpeakerNames();
            for (int i = 0; i < 16; i++)
            {
                var person = (i / 4) % 2 == 0 ? Kari : Alex;
                names.Observe(At(i + .22), [person]);
                stale.Observe(At(i + .2), i is 4 or 5 or 6 or 7 ? [] : [Kari]);
                edge.Observe(At(i + .12), i % 4 == 0 ? [person] : []);
                ambiguous.Observe(At(i + .18), [Kari, Alex]);
            }

            var matches = names.Resolve(turns, "Teams", store);
            if (matches is not [{ Number: 1, Name: "Kari Nord", Alias: null }, { Number: 2, Name: "Alex Hill", Identity: null }] ||
                names.Resolve(turns[..2], "Teams", store).Length != 0 || stale.Resolve(turns, "Teams", store).Length != 0 ||
                edge.Resolve(turns, "Teams", store).Length != 0 || ambiguous.Resolve(turns, "Teams", store).Length != 0 ||
                names.Resolve([.. turns, new(At(0), At(8), 3)], "Teams", store).Length != 0 ||
                names.Resolve(turns.Select(t => t with { Speaker = 1 }).ToArray(), "Teams", store).Length != 0 ||
                names.Resolve([.. turns[..3], new(At(12), At(16), 1)], "Teams", store).Length != 0 || store.HasFile)
                throw new Exception("Speaker evidence failed to isolate repeated, exclusive matches.");

            var changed = new SpeakerNames();
            for (int i = 0; i < 16; i++)
                changed.Observe(At(i + .2), [(i / 4) % 2 != 0 ? Alex : i < 4 ? Kari : Kari with { Identity = "other@example.org" }]);
            if (changed.Resolve(turns, "Teams", store) is not [{ Number: 2 }])
                throw new Exception("A changed participant identity was accepted.");

            var stopped = new CancellationToken(true);
            int reads = 0;
            await names.WatchAsync(_ => { reads++; return Task.FromResult(new[] { Kari }); }, () => At(18), stopped);
            if (reads != 0) throw new Exception("Observation continued after stop.");

            var rows = matches.Select(m => new MeetingBar.NameRow(m, false)).ToArray();
            if (rows.Any(r => r.Remember) || rows[1].CanRemember != Visibility.Collapsed)
                throw new Exception("Names were remembered by default or without an identity.");
            rows[0].Name = "Kari";
            rows[0].Remember = rows[1].Remember = true;
            string transcript = Path.Combine(root.FullName, "transcript.txt");
            File.WriteAllText(transcript, "[00:00:01.000] Speaker 1 (no)  Hei!\n[00:00:05.000] Speaker 2 (en)  Hello!");
            string copy = Path.Combine(root.FullName, "transcript-named.txt");
            File.WriteAllText(copy, "untouched");
            try
            {
                await MeetingBar.SaveCopyAsync(root.FullName, "Teams", store, rows, default);
                throw new Exception("Replaced an existing named copy.");
            }
            catch (IOException) { }
            if (store.HasFile) throw new Exception("Remembered somebody after an unsuccessful export.");
            File.Delete(copy);
            rows[1].Name = "";
            if (!await MeetingBar.SaveCopyAsync(root.FullName, "Teams", store, rows, default) ||
                !File.ReadAllText(copy).Contains("Speaker 1 · Kari (no)") ||
                !File.ReadAllText(copy).Contains("Speaker 2 (en)") || File.ReadAllText(transcript).Contains("Kari"))
                throw new Exception("Checking one name affected other speakers or the original.");

            var swapped = turns.Select(t => t with { Speaker = 3 - t.Speaker }).ToArray();
            if (names.Resolve(swapped, "Teams", store) is not [{ Number: 1, Alias: null }, { Number: 2, Alias: "Kari" }] ||
                names.Resolve(swapped, "Slack", store).Any(m => m.Alias != null) ||
                new SpeakerNames().Resolve(swapped, "Teams", store).Length != 0 ||
                !store.Clear() || names.Resolve(swapped, "Teams", store).Any(m => m.Alias != null))
                throw new Exception("Remembered names crossed identities, apps or meetings.");
        }
        finally { root.Delete(true); }
        Console.WriteLine("Fresh speaker evidence, ambiguous audio, review, export and confirmed alias reuse passed.");
    }

    // Cue times belong to the synthetic dialogue script, independent of the model's predicted turns.
    internal static async Task CheckFixtureAsync(string file, string folder, SpeakerTurn[] turns, string pack)
    {
        double[] starts = Path.GetFileName(file) switch
        {
            "duet.wav" => [0, 8.5, 17, 23.2],
            "trio.wav" => [0, 8.5, 17, 26.1, 32.3, 40.6],
            "realistic.wav" => [0, 8.5, 17, 24.6, 30.8, 39.2],
            _ => []
        };
        if (starts.Length == 0) return;
        int count = starts.Length / 2;
        string[] people = ["Alex Hill", "Kari Nord", "Jean Dupont"];
        string[] addresses = ["alex@example.org", "kari@example.org", "jean@example.org"];

        // Rotate at the silence between the first two turns. Run both models again
        // so the returning participant really changes speaker number.
        const int split = 8;
        string next = Directory.CreateDirectory(Path.Combine(folder, "return")).FullName;
        string call = Path.Combine(next, "call.wav");
        double lastStart;
        using (var input = new WaveFileReader(Path.Combine(folder, "call.wav")))
        using (var output = new WaveFileWriter(call, input.WaveFormat))
        using (var mic = new WaveFileWriter(Path.Combine(next, "mic.wav"), input.WaveFormat))
        {
            int rate = input.WaveFormat.AverageBytesPerSecond;
            byte[] firstTurn = new byte[split * rate];
            input.ReadExactly(firstTurn);
            input.CopyTo(output);
            output.Write(new byte[rate]);
            output.Write(firstTurn);
            mic.Write(new byte[input.Length + rate]);
            lastStart = input.TotalTime.TotalSeconds - split + 1;
        }
        var subsequent = await SpeakerPack.AnalyzeAsync(pack, call, default);
        int[] used = await MeetingTranscript.WriteAsync(next, subsequent, new Progress<int>(), default);
        if (!used.SequenceEqual(Enumerable.Range(1, count))) throw new Exception("The return meeting lost a speaker.");

        // Simulate two client rosters against the same audio. No desktop or live accounts.
        string cache = Path.Combine(folder, "test-aliases.bin");
        foreach (string app in new[] { "Teams", "Slack" })
        {
            string alias = app == "Teams" ? "Kari N" : "KN";
            for (int meeting = 0; meeting < 2; meeting++)
            {
                var store = new SpeakerMemory(cache);
                var audioTurns = meeting == 0 ? turns : subsequent;
                var evidence = new SpeakerNames();
                for (int i = 0; i < starts.Length; i++)
                {
                    int index = (i + meeting) % starts.Length;
                    double start = meeting == 0 ? starts[i] : index == 0 ? lastStart : starts[index] - split;
                    var rows = MeetingRoster.Resolve(Enumerable.Range(0, count).Select(person =>
                    {
                        bool active = index % count == person;
                        return app == "Teams"
                            ? ($"{people[person]}, E-post: {addresses[person]}", active ? "Snakker nå" : "Dempet")
                            : ($"{people[person]}, Email: {addresses[person]}", active ? "Speaking" : "Unmuted");
                    }));
                    for (double t = 1; t < 4.6; t += .74) evidence.Observe(At(start + t), rows);
                }
                var matches = evidence.Resolve(audioTurns, app, store);
                if (matches.Length != count || matches.Any(m => m.Name != people[(m.Number - 1 + meeting) % count] ||
                    m.Alias != (meeting == 1 && m.Name == Kari.Name ? alias : null)) ||
                    new SpeakerNames().Resolve(audioTurns, app, store).Length != 0)
                    throw new Exception($"Incorrect identity, cross-app alias or stale cue in simulated {app} meeting {meeting + 1}.");

                var review = matches.Select(m => new MeetingBar.NameRow(m, false)).ToArray();
                var returning = review.Single(r => r.Match.Name == Kari.Name);
                if (returning.Origin != (meeting == 0 ? "New match" : "Remembered"))
                    throw new Exception("The review must distinguish fresh suggestions from remembered names.");
                if (meeting == 0) { returning.Name = alias; returning.Remember = true; }
                string source = meeting == 0 ? folder : next;
                string export = Directory.CreateDirectory(Path.Combine(source, app)).FullName;
                File.Copy(Path.Combine(source, "transcript.txt"), Path.Combine(export, "transcript.txt"));
                if (!await MeetingBar.SaveCopyAsync(export, app, store, review, default) || !store.HasFile ||
                    !File.ReadAllText(Path.Combine(export, "transcript-named.txt")).Contains($"Speaker {2 - meeting} · {alias} (no)"))
                    throw new Exception("Named transcript did not follow the Norwegian speaker into the next meeting.");
                Console.WriteLine($"Simulated {app} roster, meeting {meeting + 1}: {count}/{count} matched. " +
                    $"Speaker {returning.Match.Number} · {alias} ({(meeting == 0 ? "confirmed" : "recalled")}).");
            }
        }
    }
}
