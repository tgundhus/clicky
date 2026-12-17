using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Clicky;

// Opt-in interactive checks. Keep real UI content, summaries and OS error details out of the report.
internal static class LiveWorkflowChecks
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int length);
    private const string Title = "Glide workflow test";

    // Destination.Capture deliberately excludes the current process. Give the fixture its own PID.
    internal static void ShowTarget(Application application)
    {
        var panel = new StackPanel { Margin = new Thickness(20) };
        var painted = new TextBlock { Text = "Mountain Ridge", FontSize = 30, Margin = new Thickness(10) };
        System.Windows.Automation.AutomationProperties.SetName(painted, "Fixture image");
        panel.Children.Add(painted);
        panel.Children.Add(new TextBlock { Text = "Select this window to start. Leave the foreground unchanged." });
        foreach (string label in new[] { "Overview", "Schedule", "Tasks", "Activity", "Timeline" })
            panel.Children.Add(new Button { Content = label, Margin = new Thickness(0, 6, 0, 0) });
        var results = new Button { Content = "Results", Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Hidden };
        panel.Children.Add(results);
        var window = new Window
        {
            Title = Title,
            Content = panel,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        // Model a slow control without delaying the runner or revealing any real app data.
        window.Activated += async (_, _) =>
        {
            await Task.Delay(700);
            results.Visibility = Visibility.Visible;
        };
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromMinutes(3) };
        timeout.Tick += (_, _) => window.Close();
        window.Closed += (_, _) => application.Shutdown();
        timeout.Start();
        window.Show();
        ((Button)panel.Children[2]).Focus();
    }

    internal static async Task RunAsync(string mode = "both")
    {
        if (mode is not ("both" or "calculator" or "explorer"))
            throw new ArgumentException("Choose both, calculator or explorer.");
        if (Environment.ProcessPath is not string executable ||
            !string.Equals(Path.GetFileName(executable), "Glide.Checks.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Run Glide.Checks.exe directly for live checks.");

        using var fixture = Process.Start(new ProcessStartInfo(executable, "--workflow-target")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Could not start the test window.");
        try
        {
            var surface = new WorkflowSurface();
            Console.WriteLine($"Waiting for {Title} to become active.");
            await Executor.Shared.WarmAsync();
            var current = await WaitForFixtureAsync(surface, fixture);
            await PrepareAsync(surface, current);
            if (mode == "both")
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var visual = WorkflowPlan.Parse("Find Mountain Ridge on screen", current, new AppCatalog(), new Preferences(), [])!;
                if (await surface.LocateAsync(current, "Mountain Ridge", timeout.Token) != null)
                    throw new InvalidOperationException("Fixture exposed the caption directly.");
                var watch = Stopwatch.StartNew();
                var result = await new WorkflowRunner(surface).RunAsync(visual, current, (_, _) => { }, timeout.Token);
                if (result.Point == null || result.Verified != 1 || result.Failure != null)
                    throw new InvalidOperationException("Live OCR failed. " + result.Failure);
                Console.WriteLine($"Verified visual-only text via Windows OCR in {watch.ElapsedMilliseconds} ms.");
            }
            if (mode != "explorer")
                current = await CheckAsync(surface, current, "Calculator", mode == "both");
            if (mode != "calculator")
                await CheckAsync(surface, current, "File Explorer");
        }
        finally
        {
            Executor.Shared.Dispose();
            // Never close a user's Calculator or Explorer. Only the test fixture is ours.
            if (!fixture.HasExited) fixture.CloseMainWindow();
        }
    }

    internal static async Task PrepareAsync(WorkflowSurface surface, Destination current)
    {
        // Exercise the permission transfer and restoration used for typed commands.
        var begin = new Button { Content = "Run Glide test" };
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        begin.Click += (_, _) => submitted.TrySetResult();
        var bar = new Window
        {
            Title = "Glide test command bar", Width = 350, Height = 100,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = begin
        };
        bar.Show();
        try
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            IntPtr panel = new System.Windows.Interop.WindowInteropHelper(bar).Handle;
            Console.WriteLine("Press Run Glide test in the test command bar.");
            await submitted.Task.WaitAsync(wait.Token);
            await Executor.Shared.PrepareSwitchAsync(wait.Token);
            await surface.RestoreAsync(current, panel, wait.Token);
        }
        finally { bar.Close(); }
    }

    private static async Task<Destination> WaitForFixtureAsync(WorkflowSurface surface, Process fixture)
    {
        long deadline = Environment.TickCount64 + 90_000;
        while (!fixture.HasExited && Environment.TickCount64 < deadline)
        {
            fixture.Refresh();
            var active = surface.Foreground();
            if (active.ProcessId == fixture.Id && active.Window == fixture.MainWindowHandle) return active;
            await Task.Delay(100);
        }
        throw new InvalidOperationException("Test window did not become active.");
    }

    private static async Task<Destination> CheckAsync(WorkflowSurface surface, Destination initial,
        string name, bool observeFixture = false)
    {
        const string observations = "Wait for Overview then wait for Schedule then wait for Tasks then " +
            "wait for Activity then wait for Timeline then wait for Results then ";
        string command = (observeFixture ? observations + "Switch to " : "Open ") + $"{name} then describe this window";
        int expected = observeFixture ? 8 : 2;
        var plan = WorkflowPlan.Parse(command, initial, new AppCatalog([]), new Preferences(Context: true), []);
        if (plan == null || plan.Steps.Length != expected || plan.Steps[^1].Kind != StepKind.Describe ||
            plan.Steps[^2].Kind != StepKind.Open || plan.Steps[^2].App is not { } app || app.Name != name)
            throw new InvalidOperationException($"{name} plan did not match the requested steps.");
        for (int i = 0; i < expected - 2; i++)
            if (plan.Steps[i].Kind != StepKind.Wait)
                throw new InvalidOperationException($"{name} plan contained an unexpected step.");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var timer = Stopwatch.StartNew();
        var job = new WorkflowRunner(surface).RunAsync(plan, initial, (_, _) => { }, timeout.Token);
        var previous = initial;
        while (!job.IsCompleted)
        {
            var focus = surface.Foreground();
            if (focus != previous && focus.Name?.ToLowerInvariant() is "explorer" or "calculatorapp" or "applicationframehost")
            {
                var windowClass = new StringBuilder(80);
                GetClassName(focus.Window, windowClass, windowClass.Capacity);
                Console.WriteLine($"{timer.ElapsedMilliseconds} ms {focus.Name} {windowClass} hwnd={focus.Window} pid={focus.ProcessId} matches={app.Matches(focus)}");
            }
            previous = focus;
            await Task.WhenAny(job, Task.Delay(10));
        }
        var result = await job;
        if (result.Failure != null || result.Verified != expected || string.IsNullOrWhiteSpace(result.Summary))
        {
            var actual = surface.Foreground();
            var finalClass = new StringBuilder(80);
            if (actual.Name?.ToLowerInvariant() is "explorer" or "calculatorapp" or "applicationframehost")
                GetClassName(actual.Window, finalClass, finalClass.Capacity);
            await Task.Delay(450);
            Console.WriteLine($"On failure class={finalClass}, hwnd={actual.Window}. 450 ms later same={surface.Foreground() == actual} matches={app.Matches(surface.Foreground())}.");
            string identity = actual.Name?.ToLowerInvariant() is "calculatorapp" or "calculator" or "applicationframehost"
                or "explorer" or "calc" or "glide.checks" ? actual.Name : "unrelated";
            throw new InvalidOperationException($"{name} verified {result.Verified}/{expected} steps. {result.Failure} " +
                $"Foreground={identity}, matches={app.Matches(actual)}, PID={actual.ProcessId}.");
        }
        var target = result.Target;
        if (surface.Foreground() != target || target == initial || !app.Matches(target))
            throw new InvalidOperationException($"{name} foreground identity did not match.");
        var elapsed = timer.ElapsedMilliseconds;
        var evidence = await surface.SnapshotAsync(target, timeout.Token);
        if (evidence.Target != target || evidence.Controls.Length == 0 || surface.Foreground() != target)
            throw new InvalidOperationException($"{name} had no fresh foreground evidence.");
        Console.WriteLine($"{name} verified {result.Verified}/{expected} steps in {elapsed} ms. " +
            $"Foreground matched. Fresh controls: {evidence.Controls.Length}.");
        return target;
    }
}
