using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Clicky;

public partial class Companion : Window, IDisposable
{
    private readonly LocalVoice voice = new();
    private readonly IntentModel model = new();
    private readonly WindowContext context = new();
    private readonly NameMemory nameMemory = new();
    private readonly Commands commands;
    private Preferences preferences;
    private Pointer pointer = null!;
    private Shortcuts shortcuts = null!;
    private IntPtr handle;
    private Destination destination;
    private Destination? pendingTarget;
    private string voiceStatus = "Loading";
    private string modelStatus = "Loading";
    private bool disposed, moved;
    private PanelDrag? panelDrag;
    private DispatcherOperation? pendingDrag;
    private long panelRequested;
    private readonly DispatcherTimer watch = new() { Interval = TimeSpan.FromMilliseconds(200) };
    internal event Action? ShortcutsChanged;
    internal string? TrayShortcut => shortcuts.TypeKey;
    internal string? PauseShortcut => shortcuts.PauseKey;
    internal string TrayHint => Paused ? $"Glide · Paused\nResume   {shortcuts.PauseKey}"
        : $"Glide   {shortcuts.TypeKey}\nTalk   {shortcuts.TalkKey}";
    internal bool Paused { get; private set; }

    public Companion() : this(Preferences.Read(), null) { }

    internal Companion(Preferences initial, Shortcuts? bindings, IDraftEditor? editor = null)
    {
        InitializeComponent();
        draftEditor = editor ?? new MattermostEditor(this);
        preferences = initial;
        ShowRecent();
        shortcuts = bindings!;
        Build.Text = VersionLabel;
        conversationExpiry.Tick += (_, _) => ClearConversation();
        activityDelay.Tick += (_, _) =>
        {
            activityDelay.Stop();
            if (busy && !listening && Request.Text.Length != 0 && Response.Visibility != Visibility.Visible)
                ActivityStatus.Visibility = Visibility.Visible;
        };
        Endpoint.TextChanged += (_, _) => Credential.Clear();
        Deactivated += (_, _) =>
        {
            EndPanelDrag();
            EndRecording();
        };
        Brand.MouseMove += DragInput;
        Brand.MouseLeftButtonUp += (_, _) => EndPanelDrag(released: true);
        Brand.LostMouseCapture += (_, _) => EndPanelDrag();
        Brand.IsVisibleChanged += (_, _) => { if (!Brand.IsVisible) EndPanelDrag(); };
        commands = new Commands(model.SuggestIfReadyAsync);
    }

    internal void Start()
    {
        handle = new WindowInteropHelper(this).EnsureHandle();
        context.OutlookFocused += OnOutlookFocused;
        context.TrackForeground(preferences.Context);
        context.ActivityChanged += QueueRecent;
        context.ForegroundAppChanged += QueueAppUsage;
        appDelay.Tick += ObserveAppUsage;
        recentDelay.Tick += RememberForeground;
        StartMemory();
        speechLimit.Tick += (_, _) =>
        {
            SpeechInterrupted("Voice stopped after 30 seconds. Try a shorter request.");
        };
        pointer = new Pointer(preferences.Follow);
        shortcuts = new Shortcuts(handle, () =>
        {
            if (runningPlan != null) ChangePlan(runningPlan);
            else if (IsActive) DismissPanel();
            else
            {
                panelRequested = System.Diagnostics.Stopwatch.GetTimestamp();
                CompositionTarget.Rendering -= MeasurePanel;
                CompositionTarget.Rendering += MeasurePanel;
                Open();
            }
        }, VoiceKeyPressed, FinishSpeech, Cancel, CaptureTarget, TogglePause,
            preferences.TypeShortcut, preferences.VoiceShortcut);
        watch.Tick += (_, _) => { if (!IsActive && !busy && !reviewing) CaptureTarget(); };
        IsVisibleChanged += (_, _) => watch.IsEnabled = IsVisible;
        SizeChanged += (_, _) => KeepInWorkArea();
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(KeepInWorkArea);
        Closing += (_, args) =>
        {
            if (!disposed && !Dispatcher.HasShutdownStarted)
            {
                args.Cancel = true;
                DismissPanel();
            }
        };
        voice.Partial += (generation, text) => Dispatcher.BeginInvoke(() =>
        {
            if (!listening || disposed || !voice.IsCurrent(generation)) return;
            Request.Text = text;
            Request.CaretIndex = text.Length;
            pointer.Tell(text, true);
        });
        voice.Paused += (generation, spoke) => Dispatcher.BeginInvoke(() =>
        {
            if (disposed || !voice.IsCurrent(generation)) return;
            OnSpeechPaused(spoke);
        });
        voice.Heard += (generation, text, language) => Dispatcher.BeginInvoke(() =>
        {
            if (disposed || !voice.IsCurrent(generation)) return;
            OnSpeechHeard(text, language);
        });
        followUp.Tick += (_, _) => FollowUp();
        voice.Error += (generation, error) => Dispatcher.BeginInvoke(() =>
        {
            if (disposed || !voice.IsCurrent(generation)) return;
            if (listening || finishing) SpeechInterrupted(error);
            // The microphone failed in the background. The command that is running carries on.
            else if (continuousCapture) EndHandsFree();
        });
        UpdateModels();
        Open();
        if (preferences.FirstLaunch) ShowGuide();
        _ = LoadNamesAsync();
        _ = LoadMailAsync();
        _ = RefreshAppsAsync();
        if (!preferences.FirstLaunch && (shortcuts.TypeKey == null || shortcuts.TalkKey == null))
        {
            Note("A shortcut is already in use. See settings for alternatives.");
        }
        _ = LoadAsync(true);
        _ = LoadAsync(false);
        if (preferences.Spoken && ReplyVoicePack.Installed) _ = WarmRepliesAsync();
    }

    private async Task LoadAsync(bool speech)
    {
        string message;
        try
        {
            if (speech)
            {
                string selected = VoiceMode;
                await voice.WarmAsync(selected);
                // Auto uses a full encoder window. On CPU a short question can take
                // ten seconds. Respect an explicit choice, including Auto.
                if (preferences.VoiceMode == null && voice.UsesCpu && selected.EndsWith("auto"))
                {
                    cpuLanguage = PreferredLanguage;
                    await voice.WarmAsync(VoiceMode);
                }
            }
            else await model.WarmAsync();
            message = "Ready";
        }
        catch (Exception error)
        {
            message = error switch
            {
                FileNotFoundException => "Setup required",
                PlatformNotSupportedException when speech => "Try Vosk",
                InvalidDataException => "Check files",
                _ => "Unavailable"
            };
        }
        if (disposed) return;
        if (speech) voiceStatus = message;
        else modelStatus = message;
        UpdateModels();
    }

    private string VoiceLabel => VoiceMode switch
    {
        "turbo-auto" => "Turbo Auto",
        "turbo-en" => "Turbo English",
        "turbo-no" => "Turbo Norwegian",
        "no" => "Whisper Norwegian",
        "auto" => "Whisper Auto",
        "fast" => "Vosk English",
        _ => "Whisper English"
    };

    private void UpdateModels()
    {
        Models.Text = $"{VoiceLabel}  ·  {voiceStatus}      Veya  ·  {modelStatus}";
        UpdateInstalls();
        Talk.IsEnabled = voice.Ready || voiceStatus != "Loading";
        Talk.ToolTip = voice.Ready ? VoiceKeyHint :
            voiceStatus == "Loading" ? "Voice is warming up" : "Set up voice in Downloads";
        if (FirstUse.Visibility == Visibility.Visible) UpdateGuide();
        if (ReportPanel.Visibility == Visibility.Visible) ReportText.Text = SessionReport();
        if (!busy && !reviewing && !speaking) SetStatus();
    }

    private string? activity;

    private void ShowQueued()
    {
        if (busy && !listening && activity != null) ActivityStatus.Text = spokenQueue.Describe(activity);
    }

    private void SetStatus(string? value = null)
    {
        if (busy && value != null) ActivityStatus.Text = spokenQueue.Describe(activity = value);
        Brand.ToolTip = value ?? $"Drag to move  ·  {destination.Name ?? "Desktop"}";
        if (Request.Text.Length == 0) Hint.Text = value ?? (awaitingDraft is { } draft
            ? draft.Body != null ? "@username" : $"Message {draft.Recipient}" : remaining?.Hint ?? "Ask Glide");
        ContextName.Text = destination.Name ?? "";
        UpdateButtons();
    }

    private void CaptureTarget()
    {
        if (reviewing && pendingTarget is { } original &&
            Desktop.Foreground() != handle && Desktop.Foreground() != original.Window)
        {
            Cancel();
            Note("The active window changed. Ask again in the new window.");
        }
        if (busy || reviewing) return;
        if (reviewingSpeech)
        {
            if (Desktop.Foreground() != handle && Desktop.Foreground() != speechTarget.Window)
            {
                Cancel();
                Note("The active window changed. Dictate again in the intended window.");
            }
            return;
        }
        if (destination.Window == IntPtr.Zero || Desktop.Foreground() != destination.Window)
        {
            var current = Destination.Capture(handle, destination);
            if (destination != current)
            {
                ClearConversation();
                destination = current;
                ShowQuestionWindow();
            }
        }
        if (preferences.Context) context.Observe(destination);
        if (!speaking) SetStatus();
    }

    private void Reveal()
    {
        if (IsVisible) return;
        if (!moved)
        {
            var area = Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea;
            double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            Left = area.Left / scale + (area.Width / scale - Width) / 2;
            Top = area.Top / scale + 5;
        }
        Show();
        KeepInWorkArea();
    }

    // A bar dragged to an edge should still expand into a reachable settings panel.
    private void KeepInWorkArea()
    {
        if (!IsVisible || disposed || handle == IntPtr.Zero || !IsLoaded || panelDrag != null) return;
        var area = Forms.Screen.FromHandle(handle).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        var start = PointToScreen(new Point(0, 0));
        double height = area.Height / dpi.DpiScaleY;
        PageHost.MaxHeight = Math.Clamp(height - 205, 112, 388);
        OptionsHost.MaxHeight = Math.Clamp(height * 0.3, 75, 160);
        AnswerHost.MaxHeight = Math.Clamp(height - OptionsHost.MaxHeight - 178, 60, 200);
        double x = Math.Clamp(start.X, area.Left, Math.Max(area.Left, area.Right - ActualWidth * dpi.DpiScaleX));
        double y = Math.Clamp(start.Y, area.Top, Math.Max(area.Top, area.Bottom - ActualHeight * dpi.DpiScaleY));
        if (Math.Abs(start.X - x) >= 1) Left += (x - start.X) / dpi.DpiScaleX;
        if (Math.Abs(start.Y - y) >= 1) Top += (y - start.Y) / dpi.DpiScaleY;
    }

    private void MeasurePanel(object? sender, EventArgs args)
    {
        CompositionTarget.Rendering -= MeasurePanel;
        if (IsVisible && !disposed) timings.End(SessionTimings.Stage.Panel, panelRequested);
    }

    internal void Open()
    {
        if (Paused) SetPaused(false);
        CaptureTarget();
        Reveal();
        Activate();
        if (!busy) Request.Focus();
    }

    private void MovePanel(object sender, MouseButtonEventArgs args)
    {
        if (args.LeftButton != MouseButtonState.Pressed || panelDrag != null || disposed || handle == IntPtr.Zero) return;
        var grip = args.GetPosition(this);
        if (!Brand.CaptureMouse()) return;
        args.Handled = true;
        panelDrag = new PanelDrag(handle, grip, PointToScreen(default));
        pointer?.BeginDrag();
        CompositionTarget.Rendering += DragFrame;
    }

    // WPF can throttle Rendering while the layered window has no new content.
    // Queue one fresh sample when mouse input arrives in a gap between frames.
    private void DragInput(object sender, MouseEventArgs args)
    {
        if (pendingDrag != null || panelDrag is not { NeedsInputSample: true }) return;
        pendingDrag = Dispatcher.InvokeAsync(() =>
        {
            pendingDrag = null;
            if (panelDrag is { NeedsInputSample: true }) UpdateDrag(null);
        }, DispatcherPriority.Render);
    }

    private void DragFrame(object? sender, EventArgs args) =>
        UpdateDrag(((RenderingEventArgs)args).RenderingTime);

    private void UpdateDrag(TimeSpan? frame)
    {
        if (panelDrag == null) return;
        if (!Brand.IsMouseCaptured || !Brand.IsVisible) EndPanelDrag();
        else if (Mouse.LeftButton != MouseButtonState.Pressed) EndPanelDrag(released: true);
        else if (!panelDrag.Move(VisualTreeHelper.GetDpi(this), frame))
            EndPanelDrag();
    }

    private void EndPanelDrag(bool released = false)
    {
        if (panelDrag is not { } drag) return;
        panelDrag = null;
        CompositionTarget.Rendering -= DragFrame;
        pendingDrag?.Abort();
        pendingDrag = null;
        if (released && Brand.IsMouseCaptured && Brand.IsVisible && !disposed)
            drag.Move(VisualTreeHelper.GetDpi(this));
        moved |= drag.Moved;
        if (Brand.IsMouseCaptured) Brand.ReleaseMouseCapture();
        KeepInWorkArea();
    }

    private void HandleKey(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape && panelDrag != null)
        {
            EndPanelDrag();
            args.Handled = true;
            return;
        }
        if (Settings.IsVisible && (Providers.IsDropDownOpen || Languages.IsDropDownOpen || SpeechEngines.IsDropDownOpen ||
            MailProvider.IsDropDownOpen || InstalledModels.IsDropDownOpen || ServerChoices.IsDropDownOpen || NameScope.IsDropDownOpen ||
            Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true })) return;
        if (HandleSettingsKey(args)) { args.Handled = true; return; }
        if (Settings.IsVisible) return;
        if (args.Key == Key.Escape)
        {
            if (busy || reviewing || speaking) Cancel();
            else DismissPanel();
            args.Handled = true;
        }
        if (args.Key == Key.Enter && Request.IsKeyboardFocused && !busy && !reviewing)
        {
            args.Handled = true;
            Submit(sender, args);
        }
    }

    private void Dismiss(object sender, RoutedEventArgs args) => DismissPanel();

    internal void TogglePause() => SetPaused(!Paused);

    // Paused behaves like Quit for everything the user can see or hear, but keeps the loaded
    // models so Resume is instant. Only the pause chord and the tray stay live.
    internal void SetPaused(bool pause)
    {
        if (disposed || pause == Paused) return;
        Paused = pause;
        if (pause)
        {
            EndPanelDrag();
            EndRecording();
            Cancel();
            Hide();
            // Stopping saves what was captured. Pause must never leave the microphone open.
            meetingBar?.StopRecording();
            shortcuts.Suspend();
            context.TrackForeground(false);
            appDelay.Stop();
            appRead?.Cancel();
            recentDelay.Stop();
            recentRead?.Cancel();
            StopMailRefresh();
            pointer.Follow = false;
        }
        else
        {
            string[] lost = shortcuts.Resume();
            context.TrackForeground(preferences.Context);
            pointer.Follow = preferences.Follow;
            if (lost.Length != 0)
            {
                Reveal();
                Activate();
                Note($"{string.Join(" and ", lost)} {(lost.Length == 1 ? "was" : "were")} taken by another app while Glide was paused. Choose another shortcut in Settings.");
            }
        }
        ShortcutsChanged?.Invoke();
    }

    private void DismissPanel()
    {
        Cancel();
        Hide();
    }

    private void Quit(object sender, RoutedEventArgs args) => Application.Current.Shutdown();

    private static Button Option(string label, Action action)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 7, 1, 0) };
        button.Click += (_, _) => action();
        return button;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        meetingBar?.Shutdown();
        EndPanelDrag();
        CompositionTarget.Rendering -= MeasurePanel;
        watch.Stop();
        ClearConversation();
        activityDelay.Stop();
        install?.Cancel();
        StopLocalCheck();
        validation?.Cancel();
        accountScan?.Cancel();
        StopMailRefresh();
        context.OutlookFocused -= OnOutlookFocused;
        context.ActivityChanged -= QueueRecent;
        context.ForegroundAppChanged -= QueueAppUsage;
        appDelay.Stop();
        appRead?.Cancel();
        recentDelay.Stop();
        recentRead?.Cancel();
        CancelScan();
        context.Dispose();
        shortcuts.Dispose();
        active.Cancel();
        speaker.Dispose();
        EndHandsFree();
        voice.Dispose();
        pointer?.Dispose();
        model.Dispose();
        active.Dispose();
    }
}
