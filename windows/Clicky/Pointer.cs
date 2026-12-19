using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using PixelPoint = System.Drawing.Point;
using Screen = System.Windows.Forms.Screen;

namespace Clicky;

internal sealed class Pointer : IDisposable
{
    private enum Mode { Idle, Feedback, Listening, Speaking, Outbound, Pointing, Returning }

    // Poll only to wake after rest, an edge dwell or a caption. Active movement
    // samples the latest physical cursor once per WPF frame.
    private readonly DispatcherTimer idle = new(DispatcherPriority.Background);
    private readonly TranslateTransform fraction = new();
    private PointerMotion motion;
    private bool rendering;
    private TimeSpan lastFrame = TimeSpan.MinValue;
    private double lastSample, lastMovement;
    private PixelPoint? lastPixel;
    private readonly Canvas surface = new();
    private readonly Window overlay;
    private readonly IntPtr handle;
    private readonly RotateTransform rotation = new();
    private readonly ScaleTransform pulse = new();
    private readonly Mascot marker = new()
    {
        RenderTransformOrigin = new(0.5, 0.5), Width = 40, Height = 40
    };
    private readonly StackPanel waveform = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 7, 0) };
    private readonly ScaleTransform[] bars = new ScaleTransform[5];
    private readonly TextBlock caption = new()
    {
        MaxWidth = 250, FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
        FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
        TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap
    };
    private readonly Border bubble;
    private Mode mode;
    private bool follow, disposed;
    private double until, flightStart, flightDuration;
    private static double Now => Stopwatch.GetElapsedTime(0).TotalMilliseconds;
    private Point position, origin, destination;
    private string targetLabel = "";
    private string? listenAfterFeedback;
    private PixelPoint? lastCursor;

    public Pointer(bool follow)
    {
        this.follow = follow;
        surface.RenderTransform = fraction;
        var transforms = new TransformGroup();
        transforms.Children.Add(rotation);
        transforms.Children.Add(pulse);
        marker.RenderTransform = transforms;
        marker.Effect = new DropShadowEffect { Color = Color.FromRgb(18, 45, 112), ShadowDepth = 2, BlurRadius = 7, Opacity = 0.75 };
        var barColor = new SolidColorBrush(Color.FromRgb(110, 192, 255));
        for (int index = 0; index < bars.Length; index++)
        {
            bars[index] = new ScaleTransform();
            waveform.Children.Add(new Rectangle
            {
                Width = 2.6, Height = 16, RadiusX = 1.3, RadiusY = 1.3, Fill = barColor,
                Margin = new Thickness(0.9, 0, 0.9, 0), VerticalAlignment = VerticalAlignment.Center,
                RenderTransform = bars[index], RenderTransformOrigin = new(0.5, 0.5)
            });
        }
        var contents = new StackPanel { Orientation = Orientation.Horizontal };
        contents.Children.Add(waveform);
        contents.Children.Add(caption);
        bubble = new Border
        {
            Child = contents, CornerRadius = new CornerRadius(11), Padding = new Thickness(11, 6, 11, 7),
            BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.FromRgb(74, 97, 136)),
            Background = new SolidColorBrush(Color.FromArgb(248, 21, 25, 34)),
            Effect = new DropShadowEffect { BlurRadius = 9, ShadowDepth = 2, Opacity = 0.35 }
        };
        Canvas.SetTop(marker, 12);
        surface.Children.Add(marker);
        surface.Children.Add(bubble);
        overlay = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false,
            IsHitTestVisible = false, Focusable = false, Topmost = true, Width = 64, Height = 64,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000, Content = surface
        };
        handle = new WindowInteropHelper(overlay).EnsureHandle();
        // WPF hit testing alone would still block clicks to windows underneath the visible triangle.
        const int extendedStyle = -20, transparent = 0x20, toolWindow = 0x80, noActivate = 0x08000000;
        SetWindowLong(handle, extendedStyle, GetWindowLong(handle, extendedStyle) | transparent | toolWindow | noActivate);
        overlay.DpiChanged += (_, _) => { lastCursor = null; lastPixel = null; };
        idle.Tick += Wake;
        Clear();
    }

    public bool Follow
    {
        get => follow;
        set
        {
            follow = value;
            if (mode == Mode.Idle) Clear();
        }
    }

    // Active listening carries on after each command. Let what that command did be read first.
    public void ListenAfterFeedback(string text)
    {
        if (disposed) return;
        if (mode == Mode.Feedback) listenAfterFeedback = text;
        else Tell(text, true);
    }

    public void Tell(string text, bool listening = false)
    {
        if (disposed) return;
        listenAfterFeedback = null;
        ResumeFollowing();
        mode = listening ? Mode.Listening : Mode.Feedback;
        until = Now + 1800;
        SetCaption(listening && text.Length > 32 ? "…" + text[^32..] : text);
        Refresh();
    }

    public void Speak(string text)
    {
        if (disposed) return;
        ResumeFollowing();
        mode = Mode.Speaking;
        SetCaption(text.Length > 40 ? text[..39] + "…" : text.ReplaceLineEndings(" "));
        Refresh();
    }

    public void Point(Rect bounds, string label)
    {
        if (disposed || bounds.IsEmpty || !GetCursorPos(out PixelPoint cursor)) return;
        targetLabel = label;
        if (!overlay.IsVisible) position = Beside(cursor, Now);
        motion.ForgetEdges();
        var center = new PixelPoint((int)(bounds.Left + bounds.Width / 2), (int)(bounds.Top + bounds.Height / 2));
        var screen = Screen.FromPoint(center).Bounds;
        double scale = VisualTreeHelper.GetDpi(overlay).DpiScaleX;
        bool facingLeft = bounds.Right + 50 * scale < screen.Right;
        bool facingUp = bounds.Bottom + 52 * scale < screen.Bottom;
        marker.Aim(facingLeft, facingUp);
        double horizontal = facingLeft ? bounds.Right + 17 * scale : bounds.Left - 17 * scale;
        double vertical = facingUp ? bounds.Bottom + 18 * scale : bounds.Top - 18 * scale;
        horizontal = Math.Clamp(horizontal, screen.Left + 32 * scale, screen.Right - 32 * scale);
        vertical = Math.Clamp(vertical, screen.Top + 32 * scale, screen.Bottom - 32 * scale);
        StartFlight(Mode.Outbound, new Point(horizontal, vertical));
        Refresh();
    }

    public void Clear()
    {
        if (disposed) return;
        ResumeFollowing();
        listenAfterFeedback = null;
        mode = Mode.Idle;
        targetLabel = "";
        SetCaption("");
        if (!follow)
        {
            motion.ForgetEdges();
            Sleep();
            lastPixel = null;
            overlay.Hide();
            return;
        }
        Refresh();
    }

    private void SetCaption(string text)
    {
        marker.Expression = mode switch
        {
            Mode.Listening => Mascot.Face.Listening,
            Mode.Speaking => Mascot.Face.Speaking,
            Mode.Pointing => Mascot.Face.Pointing,
            _ => Mascot.Face.Idle
        };
        waveform.Visibility = mode == Mode.Listening ? Visibility.Visible : Visibility.Collapsed;
        caption.Text = text;
        bubble.Visibility = text.Length == 0 && mode != Mode.Listening ? Visibility.Collapsed : Visibility.Visible;
        bubble.Child.InvalidateMeasure();
        bubble.InvalidateMeasure();
        bubble.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Canvas.SetTop(bubble, 32 - bubble.DesiredSize.Height / 2);
        overlay.Width = 64 + Math.Ceiling(bubble.DesiredSize.Width);
    }

    private void ResumeFollowing()
    {
        if (mode is Mode.Outbound or Mode.Pointing or Mode.Returning)
            motion.Reset(position);
    }

    private void Refresh()
    {
        lastCursor = null;
        Update();
    }

    internal void BeginDrag()
    {
        // Mouse capture gives us an immediate wake-up even after a long rest.
        if (disposed || !overlay.IsVisible || mode is Mode.Pointing or Mode.Outbound or Mode.Returning) return;
        lastMovement = Now;
        Animate();
    }

    private void Wake(object? sender, EventArgs args) => Update();

    private void Render(object? sender, EventArgs args)
    {
        if (!rendering || args is not RenderingEventArgs frame || frame.RenderingTime == lastFrame) return;
        lastFrame = frame.RenderingTime;
        Update();
    }

    private void Animate()
    {
        if (rendering) return;
        idle.Stop();
        rendering = true;
        CompositionTarget.Rendering += Render;
    }

    private void Sleep()
    {
        if (rendering)
        {
            CompositionTarget.Rendering -= Render;
            rendering = false;
        }
        if (disposed || !follow && mode == Mode.Idle)
        {
            idle.Stop();
            return;
        }
        idle.Interval = TimeSpan.FromMilliseconds(mode == Mode.Pointing ? 80 : 24);
        idle.Start();
    }

    private void StartFlight(Mode direction, Point endpoint)
    {
        mode = direction;
        origin = position;
        destination = endpoint;
        flightStart = Now;
        flightDuration = Math.Clamp((destination - origin).Length / 6, 100, 225);
        SetCaption("");
    }

    private Point Beside(PixelPoint cursor, double now) =>
        motion.Beside(cursor, Screen.FromPoint(cursor).Bounds, VisualTreeHelper.GetDpi(overlay).DpiScaleX, now,
            keepVisible: mode != Mode.Idle, animate: SystemParameters.ClientAreaAnimation);

    private void Update()
    {
        if (disposed) return;
        if (!GetCursorPos(out PixelPoint cursor)) { Sleep(); return; }
        double now = Now;
        if (mode == Mode.Feedback && now >= until)
        {
            if (listenAfterFeedback is string listening) Tell(listening, true);
            else Clear();
            return;
        }
        if (mode == Mode.Pointing && now >= until)
        {
            if (!follow) { Clear(); return; }
            StartFlight(Mode.Returning, motion.Reset(Beside(cursor, now)));
        }
        bool moving = lastCursor != cursor;
        lastCursor = cursor;
        if (moving) lastMovement = now;
        bool flying = mode is Mode.Outbound or Mode.Returning;
        bool animate = SystemParameters.ClientAreaAnimation;
        bool waveformActive = mode == Mode.Listening && animate;
        double elapsed = now - lastSample;
        lastSample = now;
        bool place = moving || motion.PlacementDue(now);
        if (!place && !flying && !waveformActive && !motion.Moving)
        {
            if (rendering && now - lastMovement > 120) Sleep();
            return;
        }

        double angle = 0, size = 1;
        if (flying)
        {
            if (mode == Mode.Returning)
                destination = motion.Advance(Beside(cursor, now), elapsed, animate);
            double progress = animate ? Math.Clamp((now - flightStart) / flightDuration, 0, 1) : 1;
            double eased = progress * progress * (3 - 2 * progress);
            Vector displacement = destination - origin;
            double rise = Math.Min(90, displacement.Length * 0.2);
            position = origin + displacement * eased - new Vector(0, 2 * rise * eased * (1 - eased));
            if (progress < 1)
            {
                double tilt = Math.Sin(Math.PI * progress);
                angle = 14 * Math.Sign(displacement.X) * tilt;
                size += 0.17 * tilt;
            }
            else if (mode == Mode.Outbound)
            {
                motion.Reset(position);
                mode = Mode.Pointing;
                SetCaption(targetLabel);
                until = now + 2400;
            }
            else { Clear(); return; }
        }
        else if (mode != Mode.Pointing)
        {
            var next = place ? Beside(cursor, now) : motion.Target;
            position = overlay.IsVisible ? motion.Advance(next, elapsed, animate) : motion.Reset(next);
        }
        if (mode == Mode.Listening)
        {
            for (int index = 0; index < bars.Length; index++)
            {
                double beat = animate ? Math.Sin(now * 0.014 + index * 1.25) : 0;
                bars[index].ScaleY = (13 - Math.Abs(2 - index) * 2.5 + beat * 4) / 16;
            }
        }
        if (rotation.Angle != angle) rotation.Angle = angle;
        if (pulse.ScaleX != size) pulse.ScaleX = pulse.ScaleY = size;
        Place();
        if (mode == Mode.Pointing) Sleep();
        else if (flying || waveformActive || motion.Moving || now - lastMovement <= 120) Animate();
        else Sleep();
    }

    // Keep UI Automation and cursor positions in physical pixels. Convert only the overlay's
    // local offsets to WPF units so negative virtual desktop coordinates continue to work.
    private void Place()
    {
        var dpi = VisualTreeHelper.GetDpi(overlay);
        double left = position.X - 32 * dpi.DpiScaleX;
        double top = position.Y - 32 * dpi.DpiScaleY;
        double markerLeft = 12;
        if (bubble.Visibility == Visibility.Visible)
        {
            var screen = Screen.FromPoint(new PixelPoint((int)position.X, (int)position.Y)).Bounds;
            bool onLeft = left + overlay.Width * dpi.DpiScaleX > screen.Right;
            if (onLeft)
            {
                markerLeft += overlay.Width - 64;
                left -= (overlay.Width - 64) * dpi.DpiScaleX;
            }
            left = Math.Clamp(left, screen.Left, Math.Max(screen.Left, screen.Right - overlay.Width * dpi.DpiScaleX));
            top = Math.Clamp(top, screen.Top, Math.Max(screen.Top, screen.Bottom - 64 * dpi.DpiScaleY));
            double bubbleLeft = onLeft ? 10 : 54;
            if (Canvas.GetLeft(bubble) != bubbleLeft) Canvas.SetLeft(bubble, bubbleLeft);
        }
        if (Canvas.GetLeft(marker) != markerLeft) Canvas.SetLeft(marker, markerLeft);
        var pixel = new PixelPoint((int)Math.Round(left), (int)Math.Round(top));
        // SetWindowPos only accepts whole pixels. Keep the remainder on
        // the compositor so slow movement doesn't visibly step or stall.
        fraction.X = (left - pixel.X) / dpi.DpiScaleX;
        fraction.Y = (top - pixel.Y) / dpi.DpiScaleY;
        if (lastPixel != pixel)
        {
            const uint noSize = 1, noZOrder = 4, noActivate = 16;
            if (SetWindowPos(handle, IntPtr.Zero, pixel.X, pixel.Y, 0, 0, noSize | noZOrder | noActivate))
                lastPixel = pixel;
        }
        if (!overlay.IsVisible) overlay.Show();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Sleep();
        idle.Tick -= Wake;
        overlay.Close();
    }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PixelPoint position);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(IntPtr window, int index, int style);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int left, int top, int width, int height, uint flags);
}
