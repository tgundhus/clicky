using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace Clicky;

// Opt-in only. The probe is read-only. View commands can activate the existing Outlook window.
internal static class LiveOutlookChecks
{
    internal static async Task RunAsync(string view)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var token = timeout.Token;
        var catalog = new AppCatalog();
        await catalog.RefreshAsync();
        var settings = new Preferences(Spoken: false);
        bool handoff = view == "handoff";
        var journey = view == "journey" || handoff ? MailPlan.Parse(MailPlanChecks.Request) : new MailPlan([view], "Outlook");
        if (journey == null || view == "journey" && !journey.Views.SequenceEqual(["mail", "today"]))
            throw new Exception("The entire mail sequence must resolve up front.");
        if (MailTarget.Resolve(journey, settings, catalog) is not [{ Desktop: { } app }])
            throw new Exception("New Outlook is not the unique indexed handler.");
        var open = await app.ExistingAsync(token) ?? throw new Exception("No visible verified Outlook window.");
        if (view == "probe")
        {
            await Executor.Shared.OutlookViewAsync(open, "mail", token, checkOnly: true);
            Console.WriteLine("App catalog, live window and selected Mail view verified. No action.");
            return;
        }

        var workflow = WorkflowPlan.Outlook(journey, app);
        var confirm = new Button { Content = "Test Outlook · " + view };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        confirm.Click += (_, _) => start.TrySetResult();
        var panel = new Window { Title = "Glide navigation check", Width = 280, Height = 80,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, ShowInTaskbar = true,
            Content = confirm };
        panel.Closed += (_, _) => start.TrySetCanceled();
        panel.Show();
        try
        {
            await Executor.Shared.PingAsync(token);
            await start.Task.WaitAsync(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var handle = new WindowInteropHelper(panel).Handle;
            var origin = new Destination(handle, Environment.ProcessId, "Glide");
            if (handoff)
            {
                workflow = WorkflowPlan.Parse("Åpne e-posten min og sjekk kalenderen for i dag, deretter åpne kalkulatoren",
                    origin, catalog, settings, []) ?? throw new Exception("Missing local plan.");
                if (workflow.Steps is not [{ Kind: StepKind.Open, App: var first },
                    { Kind: StepKind.OutlookView, Value: "mail" }, { Kind: StepKind.OutlookView, Value: "today" },
                    { Kind: StepKind.Open, App.Name: "Calculator" }] || first != app)
                    throw new Exception("Wrong cross-app plan. Nothing dispatched.");
            }
            var clock = Stopwatch.StartNew();
            var timings = new SessionTimings();
            var runner = new WorkflowRunner(new WorkflowSurface(timings, origin: origin), norwegian: handoff, timings: timings);
            var result = await runner.RunAsync(workflow, origin, (i, step) =>
                Console.WriteLine($"{i + 1} · {step} at {clock.ElapsedMilliseconds} ms"), token);
            if (result.Failure != null || result.Verified != workflow.Steps.Length)
                throw new Exception(result.Failure ?? "Incomplete Outlook sequence.");
            var target = result.Target;
            if (handoff)
            {
                if (result.Summary == null || !workflow.Steps[^1].App!.Matches(target))
                    throw new Exception("Missing calendar summary or wrong final window.");
                Console.WriteLine($"Calendar response and Calculator foreground verified in {clock.ElapsedMilliseconds} ms.");
                Console.WriteLine(timings.Describe());
                return;
            }
            if (open.Window != target.Window || open.ProcessId != target.ProcessId)
                throw new Exception("Outlook window changed.");
            Console.WriteLine($"Navigation with readback took {clock.ElapsedMilliseconds} ms.");
            if (journey.Views[^1] == "today" && result.Summary == null)
                throw new Exception("Missing agenda response.");
            await Executor.Shared.OutlookViewAsync(target, journey.Views[^1], token, checkOnly: true);
            Console.WriteLine("Independent second view check passed.");
            if (journey.Views[^1] == "today")
            {
                clock.Restart();
                var snapshot = await TodayAgenda.ReadAsync(target, token);
                if (snapshot != null && result.Summary != Companion.Summary(snapshot, false))
                    throw new Exception("Calendar summary changed during independent readback.");
                Console.WriteLine($"Local entry count available: {snapshot != null} in {clock.ElapsedMilliseconds} ms.");
            }
        }
        finally { panel.Close(); }
    }
}
