using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Windows.Storage;

namespace Clicky;

// The recording has its own visible lifetime. Hiding the command bar, switching
// apps or asking another question must never hide the stop control.
internal partial class MeetingBar : Window
{
    private readonly CancellationTokenSource stop = new(), cancelText = new();
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private Task<MeetingCapture>? opening;
    private bool closed, no;
    private string folder = "";
    internal bool Running { get; private set; }
    internal bool Recording => Running && !stop.IsCancellationRequested;
    internal string Status => Label.Text;

    internal MeetingBar()
    {
        InitializeComponent();
        SizeChanged += (_, _) => FitToMonitor();
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(() => FitToMonitor());
    }

    private void FitToMonitor(nint meeting = default)
    {
        if (closed || !IsVisible || PresentationSource.FromVisual(this) is not HwndSource window) return;
        var area = System.Windows.Forms.Screen.FromHandle(meeting == 0 ? window.Handle : meeting).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        var position = PointToScreen(default);
        double right = Math.Max(area.Left, area.Right - ActualWidth * dpi.DpiScaleX);
        double bottom = Math.Max(area.Top, area.Bottom - ActualHeight * dpi.DpiScaleY);
        double x = meeting == 0 ? Math.Clamp(position.X, area.Left, right) : right;
        double y = meeting == 0 ? Math.Clamp(position.Y, area.Top, bottom) : area.Top;
        if (Math.Abs(position.X - x) >= 1) Left += (x - position.X) / dpi.DpiScaleX;
        if (Math.Abs(position.Y - y) >= 1) Top += (y - position.Y) / dpi.DpiScaleY;
    }

    internal void Begin(MeetingTarget source, bool transcript, bool speakers, bool norwegian, bool names)
    {
        no = norwegian;
        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left, area.Right - 330);
        Top = area.Top + 4;
        SetRecordingLabel((no ? "Starter " : "Starting ") + source.App, "00:00", no);
        Show();
        FitToMonitor(source.Window);
        Running = true;
        _ = RecordAsync(source, transcript, speakers, names);
    }

    internal void SetRecordingLabel(string title, string duration, bool norwegian)
    {
        Label.Text = title;
        Elapsed.Text = duration;
        SetAction(norwegian ? "Stopp" : "Stop");
    }

    private void SetAction(string title)
    {
        ActionText.Text = title;
        System.Windows.Automation.AutomationProperties.SetName(ActionButton, title);
    }

    private async Task RecordAsync(MeetingTarget source, bool transcript, bool speakers, bool names)
    {
        try
        {
            folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Clicky", "Meetings", DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss") + "-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(folder);
            opening = MeetingCapture.StartAsync(source.ProcessId, folder, stop.Token, source.Started);
            await using var capture = await opening;
            if (closed) return;
            long started = Stopwatch.GetTimestamp();
            Label.Text = (no ? "Tar opp " : "Recording ") + source.App;
            clock.Tick += (_, _) =>
            {
                var time = Stopwatch.GetElapsedTime(started);
                Elapsed.Text = time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss");
            };
            clock.Start();
            var evidence = new SpeakerNames();
            var observing = names && transcript && speakers
                ? Task.Run(() => evidence.WatchAsync(source.ParticipantsAsync, () => capture.Elapsed, stop.Token))
                : Task.CompletedTask;
            try
            {
                if (await LostCallAsync(capture.Completion, source.StillInCallAsync, TimeSpan.FromSeconds(5), stop.Token))
                    Warn("Stopped because Glide lost the call.", "Stoppet fordi Glide mistet samtalen.");
            }
            finally
            {
                StopRecording();
                await capture.StopAsync();
                await observing;
            }
            if (closed) return;
            if (capture.Completion.IsFaulted)
                Warn("Recording was interrupted. Check the files.", "Opptaket ble avbrutt. Sjekk filene.");
            if (!capture.HasCallAudio) Warn("No call audio detected.", "Ingen lyd fra samtalen.");
            if (!capture.HasMicrophoneAudio) Warn("No mic audio detected.", "Ingen lyd fra mikrofonen.");
            if (transcript && (capture.HasCallAudio || capture.HasMicrophoneAudio))
                await TranscribeAsync(speakers && capture.HasCallAudio, names ? evidence : null, source.App);
            else Label.Text = no ? "Opptak lagret" : "Recording saved";
        }
        catch (OperationCanceledException)
        {
            Label.Text = opening?.IsCompletedSuccessfully == true
                ? (no ? "Opptak lagret" : "Recording saved") : (no ? "Avbrutt" : "Cancelled");
        }
        catch (Exception)
        {
            Label.Text = no ? "Kunne ikke fullføre" : "Couldn’t finish";
            if (opening?.IsCompletedSuccessfully == true)
                Warn("Check the local audio files.", "Sjekk de lokale lydfilene.");
            else Warn("Check the meeting app, mic and disk space.", "Sjekk møteappen, mikrofonen og ledig plass.");
        }
        finally
        {
            clock.Stop();
            Running = false;
            opening = null;
            if (!closed)
            {
                Light.Fill = (Brush)FindResource(Warning.IsVisible ? "Muted" : "Accent");
                StopIcon.Visibility = Visibility.Collapsed;
                SetAction(no ? "Vis filer" : "Show files");
                ActionButton.IsEnabled = true;
                ActionButton.Visibility = Directory.Exists(folder) ? Visibility.Visible : Visibility.Collapsed;
                Dismiss.Visibility = Visibility.Visible;
            }
        }
    }

    // One missed reading can be a transient toolbar redraw. Never rebind another call.
    internal static async Task<bool> LostCallAsync(Task completion, Func<CancellationToken, Task<bool>> verify,
        TimeSpan interval, CancellationToken token)
    {
        int missing = 0;
        try
        {
            while (!token.IsCancellationRequested && !completion.IsCompleted)
            {
                if (await Task.WhenAny(completion, Task.Delay(interval, token)) == completion) break;
                token.ThrowIfCancellationRequested();
                bool live = await verify(token);
                missing = live ? 0 : missing + 1;
                if (missing >= 2) return true;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        return false;
    }

    private async Task TranscribeAsync(bool speakers, SpeakerNames? evidence, string app)
    {
        var token = cancelText.Token;
        SetAction(no ? "Avbryt" : "Cancel");
        ActionButton.IsEnabled = true;
        StopIcon.Visibility = Visibility.Collapsed;
        Light.Fill = (Brush)FindResource("Accent");
        SpeakerTurn[] turns = [];
        if (speakers)
        {
            Label.Text = no ? "Skiller talere" : "Separating speakers";
            try
            {
                turns = await SpeakerPack.AnalyzeAsync(Path.Combine(folder, "call.wav"), token);
            }
            catch (Exception) when (!token.IsCancellationRequested) { }
            if (turns.Length == 0)
                Warn("Speaker labels unavailable. Using Mic and Call.", "Kunne ikke skille talere. Bruker Mic og Call.");
        }
        token.ThrowIfCancellationRequested();
        Label.Text = no ? "Transkriberer" : "Transcribing";
        var progress = new Progress<int>(n => { if (Running && !closed) Elapsed.Text = $"{n}%"; });
        int[] used = await Task.Run(() => MeetingTranscript.WriteAsync(folder, turns, progress, token), token);
        Elapsed.Text = "";
        Label.Text = no ? "Transkripsjon klar" : "Transcript ready";
        if (evidence == null || used.Length == 0 || closed) return;
        var matches = await Task.Run(() => evidence.Resolve(turns, app, SpeakerMemory.Local));
        var rows = used.Select(id => matches.FirstOrDefault(m => m.Number == id) ?? new SpeakerMatch(id, "", null, null));
        if (!closed) OfferNames(app, rows.ToArray(), SpeakerMemory.Local);
    }

    private void Warn(string english, string norwegian)
    {
        Warning.Text += (Warning.Text.Length > 0 ? "\n" : "") + (no ? norwegian : english);
        Warning.Visibility = Visibility.Visible;
    }

    internal bool StopRecording()
    {
        if (!Recording) return false;
        clock.Stop();
        stop.Cancel();
        ActionButton.IsEnabled = false;
        Label.Text = no ? "Lagrer" : "Saving";
        if (opening?.IsCompletedSuccessfully == true) _ = opening.Result.StopAsync();
        return true;
    }

    private async void HandleAction(object sender, RoutedEventArgs args)
    {
        if (StopRecording()) return;
        if (Running) { cancelText.Cancel(); ActionButton.IsEnabled = false; return; }
        // Only a direct click can reveal the app-created directory. No command or model text is a path.
        try
        {
            var local = await StorageFolder.GetFolderFromPathAsync(folder);
            if (await Windows.System.Launcher.LaunchFolderAsync(local)) return;
        }
        catch (Exception) { }
        Warning.Text = folder;
        Warning.Visibility = Visibility.Visible;
    }

    private void MoveBar(object sender, MouseButtonEventArgs args)
    {
        if (args.LeftButton != MouseButtonState.Pressed) return;
        DragMove();
        FitToMonitor();
    }

    private void DismissBar(object sender, RoutedEventArgs args) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (Running && !closed)
        {
            e.Cancel = true;
            if (!StopRecording()) cancelText.Cancel();
        }
        base.OnClosing(e);
    }

    internal void Shutdown()
    {
        if (closed) return;
        closed = true;
        clock.Stop();
        stop.Cancel();
        cancelText.Cancel();
        // The capture worker has no UI dependencies. Flush WAV headers even on tray Quit.
        if (opening != null)
        {
            try { opening.GetAwaiter().GetResult().StopAsync().GetAwaiter().GetResult(); }
            catch (Exception) { }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        Shutdown();
        base.OnClosed(e);
    }
}
