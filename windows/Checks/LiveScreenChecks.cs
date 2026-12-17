using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Clicky;

// Opt-in. Run the real provider and executor against a separate, disposable WPF process.
internal static class LiveScreenChecks
{
    private const string Title = "Glide screen test";

    internal static void ShowTarget(Application application)
    {
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = "Activate this window, then leave it in front.", Margin = new Thickness(0, 0, 0, 14) });
        var tabs = new TabControl();
        foreach (string title in new[] { "Overview", "Itinerary", "Expenses" })
            tabs.Items.Add(new TabItem { Header = title, Padding = new Thickness(12, 5, 12, 5) });
        tabs.SelectedIndex = 0;
        panel.Children.Add(tabs);

        // Only the active page is exposed. Selection never moves focus into an editor.
        var fields = new StackPanel { Visibility = Visibility.Collapsed };
        panel.Children.Add(fields);
        var arrival = AddField("Arrival city");
        var departure = AddField("Departure city");
        tabs.SelectionChanged += (_, _) =>
            fields.Visibility = tabs.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;

        var window = new Window
        {
            Title = Title, Width = 410, Height = 300, Content = panel,
            WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromMinutes(3) };
        timeout.Tick += (_, _) => window.Close();
        bool focused = false;
        departure.GotKeyboardFocus += (_, _) => focused = tabs.SelectedIndex == 1;
        window.Closed += (_, _) =>
        {
            timeout.Stop();
            // Independent of UIA and the provider's response, the fixture must have
            // received keyboard focus on the requested page without any typing.
            application.Shutdown(focused && tabs.SelectedIndex == 1 &&
                arrival.Text.Length == 0 && departure.Text.Length == 0 ? 0 : 1);
        };
        timeout.Start();
        window.Show();

        TextBox AddField(string name)
        {
            fields.Children.Add(new TextBlock { Text = name, Margin = new Thickness(0, 12, 0, 3) });
            var field = new TextBox { Padding = new Thickness(5) };
            AutomationProperties.SetName(field, name);
            fields.Children.Add(field);
            return field;
        }
    }

    internal static async Task RunAsync(Preferences? connection)
    {
        var provider = connection?.ForQuestion();
        if (provider != null && (!provider.GatewaySelected || !ProviderDiscovery.IsLocalEndpoint(provider.Endpoint) ||
            provider.Provider != "" || provider.EncryptedToken != ""))
            throw new InvalidOperationException("Use a local model without credentials for the live screen test.");
        using var model = new IntentModel();
        if (connection == null) await model.WarmAsync();
        if (Environment.ProcessPath is not string executable ||
            !string.Equals(Path.GetFileName(executable), "Glide.Checks.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Run Glide.Checks.exe directly for live checks.");
        using var fixture = Process.Start(new ProcessStartInfo(executable, "--screen-target")
        {
            UseShellExecute = false, CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Could not start the screen test.");
        try
        {
            Console.WriteLine($"Waiting for {Title} to become active.");
            await Executor.Shared.WarmAsync();
            var target = await WaitForFixtureAsync(fixture);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(70));
            var initial = await ScreenReader.ReadAsync(target, timeout.Token);
            if (!initial.Any(item => item is { Label: "Itinerary", Operation: "select" }) ||
                initial.Any(item => item.Label == "Departure city"))
                throw new InvalidOperationException("The fixture did not start on the expected page.");

            int calls = 0;
            var runner = new ScreenPlanRunner(new ScreenSurface(), async (instructions, payload, token) =>
            {
                calls++;
                if (connection == null) throw new Exception("A known workflow reached a provider.");
                string output = await ScreenTransport.AskAsync(connection, instructions, payload, token);
                var choice = ScreenPlanRunner.Parse(output);
                Console.WriteLine($"Turn {calls} chose {choice.Id}, final={choice.Final}.");
                return output;
            }, local: connection == null ? new(model.RankScreenAsync, []) : null);
            var timer = Stopwatch.StartNew();
            var receipt = await runner.RunAsync(target, "Select the Itinerary tab, then focus the Departure city field.",
                Console.WriteLine, timeout.Token);
            long elapsed = timer.ElapsedMilliseconds;
            if (receipt.Failure != null || receipt.Verified != 2 || calls != (connection == null ? 0 : 2))
                throw new InvalidOperationException($"Verified {receipt.Verified}/2 with {calls} provider turns. {receipt.Failure}");
            var after = await ScreenReader.ReadAsync(target, timeout.Token);
            if (!after.Any(item => item is { Label: "Itinerary", Role: "tab", State: "selected" }) ||
                !after.Any(item => item is { Label: "Departure city", Role: "field", State: "focused" }) ||
                Destination.Capture(IntPtr.Zero, default) != target)
                throw new InvalidOperationException("The active fixture did not retain the expected selection and focus.");
            if (!fixture.CloseMainWindow()) throw new InvalidOperationException("Could not close the screen test.");
            await fixture.WaitForExitAsync(timeout.Token);
            if (fixture.ExitCode != 0) throw new InvalidOperationException("The fixture did not confirm empty editor focus.");
            Console.WriteLine($"Verified tab selection and newly visible field focus in {elapsed} ms across {calls} local provider turns.");
        }
        finally
        {
            if (!fixture.HasExited) fixture.CloseMainWindow();
            Executor.Shared.Dispose();
        }
    }

    private static async Task<Destination> WaitForFixtureAsync(Process fixture)
    {
        long deadline = Environment.TickCount64 + 60_000;
        while (!fixture.HasExited && Environment.TickCount64 < deadline)
        {
            fixture.Refresh();
            var active = Destination.Capture(IntPtr.Zero, default);
            if (active.ProcessId == fixture.Id && active.Window == fixture.MainWindowHandle) return active;
            await Task.Delay(100);
        }
        throw new InvalidOperationException("Screen test window did not become active.");
    }
}
