using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using NAudio.Wave;

namespace Clicky;

internal static class MeetingChecks
{
    internal static async Task RunAsync(string? renders)
    {
        if (Companion.MeetingInstallAction(true, false, false) != "Install · 156 MB" ||
            Companion.MeetingInstallAction(false, true, false) != "Install · 875 MB" ||
            Companion.MeetingInstallAction(false, false, false) != "Install · 1.03 GB" ||
            Companion.MeetingInstallAction(true, true, false) != "Installed" ||
            Companion.MeetingInstallAction(true, true, true) != "Repair")
            throw new Exception("The meeting download must include only missing models.");
        foreach (string request in new[] { "Record my meeting", "Can you record my meeting?", "Glide, start recording this call.",
            "Record and transcribe my meeting", "Please record the current meeting for me.", "Transcribe this meeting",
            "Ta opp møtet", "Kan du ta opp møtet mitt?", "Transkriber møtet", "Start opptak av møtet",
            "Kan du starte opptak av møtet?", "Kunne du transkribere møtet?", "Please, can you record my meeting?" })
            if (MeetingRequest.Parse(request)?.Action != MeetingAction.Record)
                throw new Exception($"Unrecognized recording intent: {request}");
        if (MeetingRequest.Parse("Kan du ta opp Teams-møtet mitt?") != new MeetingRequest(MeetingAction.Record, true, "teams") ||
            MeetingRequest.Parse("Record this meeting in Zoom") != new MeetingRequest(MeetingAction.Record, false, "zoom") ||
            MeetingRequest.Parse("Stopp opptaket!") != new MeetingRequest(MeetingAction.Stop, true) ||
            MeetingRequest.Parse("Kan du stoppe opptaket?") != new MeetingRequest(MeetingAction.Stop, true) ||
            MeetingRequest.Parse("Kan du avslutte opptaket?") != new MeetingRequest(MeetingAction.Stop, true) ||
            MeetingRequest.Parse("Stop recording")?.Action != MeetingAction.Stop ||
            MeetingRequest.Parse("Tar du opp møtet?") != new MeetingRequest(MeetingAction.Status, true) ||
            MeetingRequest.Parse("Are you recording?")?.Action != MeetingAction.Status)
            throw new Exception("Meeting actions lost their language or target.");
        foreach (string request in new[] { "Don't record this meeting", "Ikke ta opp møtet", "Record my meeting and send it",
            "Record this Zoom meeting on Teams", "Start recording", "Record my meeting tomorrow", "Show my meeting transcript" })
            if (MeetingRequest.Parse(request)?.Action != MeetingAction.Help)
                throw new Exception($"Unsupported capture instructions must stay local: {request}");
        foreach (string unrelated in new[] { "Open my calendar", "Check today's meetings", "Write to Sue: record my meeting",
            "How long is the world record?", "Click Recording settings", "Open Teams", "Write to Sam: here is the meeting transcript" })
            if (MeetingRequest.Parse(unrelated) != null) throw new Exception("Meeting routing intercepted an unrelated command.");

        var end = new TaskCompletionSource();
        int checks = 0;
        if (!await MeetingBar.LostCallAsync(end.Task, _ => Task.FromResult(++checks == 2), TimeSpan.Zero, default) || checks != 4)
            throw new Exception("A transient toolbar redraw ended a call or two misses failed to end it.");
        if (await MeetingBar.LostCallAsync(end.Task, _ => throw new Exception(), TimeSpan.Zero, new CancellationToken(true)) ||
            await MeetingBar.LostCallAsync(Task.CompletedTask, _ => throw new Exception(), TimeSpan.Zero, default))
            throw new Exception("An ended recording was checked again.");

        using var panel = new Companion(new Preferences(Spoken: false),
            new Shortcuts((_, _, _) => true, _ => { }, "", ""))
        {
            Topmost = false, Opacity = 0, ShowActivated = false, ShowInTaskbar = false, Left = -20000, Top = -20000
        };
        int scans = 0;
        var source = new MeetingTarget(123, 456, 999, "Teams");
        panel.FindMeeting = (_, _) => { scans++; return Task.FromResult<MeetingTarget?>(source); };
        panel.CaptureForCheck = (_, _) => throw new Exception("Meeting commands must never capture a screen.");
        var target = new Destination(source.Window, source.ProcessId, "ms-teams");
        panel.RunQuestionFixture("Kan du ta opp møtet mitt?", target, true);
        Button? Choice(string name) => panel.Options.Children.OfType<Button>().SingleOrDefault(b => Equals(b.Content, name));
        if (Choice("Ta opp") == null && Choice("Ta opp med navn") == null || !panel.Answer.Text.Contains("Teams") || !panel.Answer.Text.Contains("dempet"))
            throw new Exception("Missing source, microphone or recording choice.");
        panel.RunQuestionFixture("Record my meeting in Zoom", target);
        if (Choice("Record") != null || Choice("Record with names") != null || !panel.Answer.Text.Contains("couldn’t verify"))
            throw new Exception("Meeting app switched without permission.");
        panel.RunQuestionFixture("Stop recording", target);
        if (scans != 2 || !panel.Answer.Text.Contains("No meeting")) throw new Exception("Stop performed discovery.");
        panel.RunQuestionFixture("Record my meeting", target);
        var record = Choice("Record with names") ?? Choice("Record") ?? throw new Exception("Missing recording choice.");
        if ((Choice("Record with names") != null) != (Choice("Numbers only") != null))
            throw new Exception("Missing alternative without name observation.");
        if (renders != null)
        {
            Directory.CreateDirectory(renders);
            panel.UpdateLayout();
            Save((FrameworkElement)panel.Content, "meeting-review");
            var indicator = new MeetingBar();
            indicator.SetRecordingLabel("Recording Teams", "03:42", false);
            var content = (FrameworkElement)indicator.Content;
            content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            content.Arrange(new Rect(content.DesiredSize));
            content.UpdateLayout();
            Save(content, "meeting");
            indicator.SetRecordingLabel("Transcript ready", "", false);
            indicator.StopIcon.Visibility = Visibility.Collapsed;
            indicator.Light.Fill = (System.Windows.Media.Brush)indicator.FindResource("Accent");
            indicator.ActionText.Text = "Show files";
            indicator.Dismiss.Visibility = Visibility.Visible;
            indicator.OfferNames("Teams", [new(1, "Kari Nord", "kari@example.org", "Kari"),
                new(2, "Alex Hill", null, null), new(3, "Jean Dupont", "jean@example.org", null)],
                new SpeakerMemory(Path.Combine(Path.GetFullPath(renders), "unused.bin")));
            indicator.NamesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            content.Arrange(new Rect(content.DesiredSize));
            content.UpdateLayout();
            if (indicator.NamesPanel.Visibility != Visibility.Visible || indicator.NameRows.Items.Count != 3)
                throw new Exception("Speaker name review did not open.");
            Save(content, "meeting-names");
            indicator.Close();
        }
        // A stale target without a bound leave control fails before any hardware opens.
        record.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!panel.Answer.Text.Contains("same call")) throw new Exception("Stale meeting accepted.");
        panel.Hide();
        Console.WriteLine("Meeting commands, source review, stale target, stop and call loss passed.");
        await MeetingTargetChecks.RunAsync();
        MeetingRosterChecks.Run();
        SpeakerMemoryChecks.Run();
        await SpeakerNameChecks.RunAsync();
        await MeetingCaptureChecks.RunAsync();
        await SpeakerPackChecks.RunAsync();
        await MeetingTranscriptChecks.RunAsync();

        void Save(FrameworkElement content, string name)
        {
            var margin = content.Margin;
            var image = new RenderTargetBitmap((int)Math.Ceiling((content.ActualWidth + margin.Left + margin.Right) * 2),
                (int)Math.Ceiling((content.ActualHeight + margin.Top + margin.Bottom) * 2),
                192, 192, System.Windows.Media.PixelFormats.Pbgra32);
            image.Render(content);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var output = File.Create(Path.Combine(renders!, name + ".png"));
            encoder.Save(output);
        }
    }

    // Explicit synthetic input and an isolated, verified model pack only. Never open a live device.
    internal static async Task CheckAudioAsync(string pack, string audio)
    {
        var root = Directory.CreateTempSubdirectory("meeting-");
        try
        {
            string call = Path.Combine(root.FullName, "call.wav");
            File.Copy(audio, call);
            using (var mic = new WaveFileWriter(Path.Combine(root.FullName, "mic.wav"), new WaveFormat(16000, 16, 1)))
            using (var remote = new WaveFileReader(call))
            {
                if (remote.TotalTime > TimeSpan.FromMinutes(2)) throw new Exception("Use a short synthetic fixture.");
                mic.Write(new byte[remote.Length]);
            }
            var start = Stopwatch.GetTimestamp();
            var turns = await SpeakerPack.AnalyzeAsync(Path.GetFullPath(pack), call, default);
            var elapsed = Stopwatch.GetElapsedTime(start);
            int[] used = await MeetingTranscript.WriteAsync(root.FullName, turns, new Progress<int>(), default);
            var lines = File.ReadAllLines(Path.Combine(root.FullName, "transcript.txt"));
            Console.WriteLine($"Model time {elapsed.TotalSeconds:F2} s for speakers, {Stopwatch.GetElapsedTime(start).TotalSeconds:F2} s total.");
            Console.WriteLine(string.Join(Environment.NewLine, lines));
            string[] expected = Path.GetFileName(audio) is "realistic.wav" or "trio.wav"
                ? ["1 (en)", "2 (no)", "3 (en)", "1 (en)", "2 (no)", "3 (en)"]
                : ["1 (en)", "2 (no)", "1 (en)", "2 (no)"];
            int index = -1;
            foreach (string line in lines)
            {
                if (index < 0 || !line.Contains("] Speaker " + expected[index] + "  ")) index++;
                if (index >= expected.Length || !line.Contains("] Speaker " + expected[index] + "  ") || line.Contains("[unclear]"))
                    throw new Exception("Unexpected speaker or language in synthetic dialogue.");
            }
            if (index + 1 != expected.Length) throw new Exception("A bilingual speaker turn was lost.");
            if (!used.SequenceEqual(Enumerable.Range(1, expected.Length / 2))) throw new Exception("Incorrect name review list.");
            await SpeakerNameChecks.CheckFixtureAsync(audio, root.FullName, turns, Path.GetFullPath(pack));
        }
        finally { root.Delete(true); }
    }
}
