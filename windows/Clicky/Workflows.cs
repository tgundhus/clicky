using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Clicky;

public partial class Companion
{
    // The short receipt contains action labels, never captured text or a note. No disk history.
    private (long Time, string Text)? lastWorkflow;

    internal void ShowStep(int index, int count, string label)
    {
        activityDelay.Stop();
        ActivityStatus.Visibility = Visibility.Collapsed;
        StepFill.ScaleX = (double)index / count;
        Hint.Text = StepTrack.Update(index, count, label, shortcuts?.TypeKey);
        StepTrack.Visibility = Visibility.Visible;
    }

    internal async Task<bool> TryWorkflowAsync(string text, Destination target, CancellationToken token,
        IWorkflowSurface? surface = null)
    {
        if (text.Length < 6 || !text.Contains(' ')) return false;
        if (text.Length > WorkflowPlan.MaxLength) { Note("Shorten the request to 4,096 characters."); return true; }
        if (Commands.Normalize(text).TrimEnd('?') is "what did you do" or "show last workflow" or "hva gjorde du")
        {
            Reply(text, lastWorkflow is { } last && Environment.TickCount64 - last.Time < 60000
                ? last.Text : "No recent sequence to show.");
            return true;
        }
        if (!WorkflowPlan.Candidate(text)) return false;
        WorkflowPlan? plan;
        try
        {
            using var decision = timings.Measure(SessionTimings.Stage.Decision);
            // Only wait for a cold index if a plan actually needs an app that isn't ready yet.
            try { plan = WorkflowPlan.Parse(text, target, apps, preferences, nameMemory.Entries); }
            catch (WorkflowApp.MissingAppException) when (refreshing != null)
            {
                await AwaitCatalogAsync(refreshing, token);
                token.ThrowIfCancellationRequested();
                plan = WorkflowPlan.Parse(text, target, apps, preferences, nameMemory.Entries);
            }
        }
        catch (InvalidOperationException error)
        {
            token.ThrowIfCancellationRequested();
            if (surface == null && Commands.NamesControl(text)) return false;
            if (error is not CatalogTimeoutException && surface == null && !MailPlan.MentionsCapability(text) &&
                await TryScreenTaskAsync(target, text, token)) return true;
            lastWorkflow = (Environment.TickCount64, "No steps ran.");
            Note(error.Message);
            return true;
        }
        if (plan == null) return false;
        return await ExecutePlanAsync(plan, text, target, token, surface);
    }

    private async Task<bool> ExecutePlanAsync(WorkflowPlan plan, string text, Destination target, CancellationToken token,
        IWorkflowSurface? surface = null, bool panelOrigin = false)
    {
        long start = Stopwatch.GetTimestamp();
        Request.Clear();
        pointed = null;
        lastWorkflow = null;
        int count = plan.Steps.Length;
        void Remember(int verified, string status)
        {
            var labels = plan.Steps.Skip(Math.Max(0, verified - 4)).Take(Math.Min(4, verified)).Select(step => step.Label);
            lastWorkflow = (Environment.TickCount64, $"{verified} of {count} verified. {status}" +
                (verified > 0 ? "\n" + string.Join("  →  ", labels) : ""));
        }

        using var control = new WorkflowControl(token);
        runningPlan = control;
        WorkflowResult? outcome = null;
        SetStepPlan(plan.Steps.Select(step => step.Label));
        try
        {
            if (!panelOrigin && surface == null && (plan.Steps.Any(NeedsFocus) || plan.Alternative?.Any(NeedsFocus) == true))
                await Executor.Shared.PrepareSwitchAsync(control.Token);
            surface ??= new WorkflowSurface(timings, PreviewStep, panelOrigin ? target : default);
            if (!panelOrigin) await surface.RestoreAsync(target, handle, control.Token);
            var runner = new WorkflowRunner(surface, norwegian: requestLanguage == "no", timings: timings);
            outcome = await runner.RunAsync(plan, target, (index, label) =>
            {
                Remember(index, "Stopped before verifying the next step.");
                ShowStep(index, count, label);
            }, control.Token, selected =>
            {
                plan = new(selected);
                count = selected.Length;
                SetStepPlan(selected.Select(step => step.Label));
            }, control.Checkpoint);
        }
        catch (OperationCanceledException) when (control.Boundary != null && !token.IsCancellationRequested)
        {
            // Already verified effects stay put. Only the unfinished suffix can be redirected.
        }
        finally
        {
            if (runningPlan == control) runningPlan = null;
            if (!token.IsCancellationRequested)
            {
                StepTrack.Visibility = Visibility.Collapsed;
                if (control.Requested) PausePlan(control, plan, outcome is { Failure: null, Draft: null });
            }
        }
        token.ThrowIfCancellationRequested();
        if (control.Requested) return true;
        var result = outcome!;
        destination = result.Target;
        context.Observe(default);
        if (result.Failure is { } problem)
        {
            string stopped = $"Stopped at {plan.Steps[result.Verified].Label}.";
            Remember(result.Verified, stopped);
            Note($"{result.Verified} of {count} verified. {stopped}\n{problem}");
            return true;
        }
        if (result.Draft is { } draft)
        {
            Remember(result.Verified, "The final draft has a separate verification check.");
            if (Desktop.Foreground() != destination.Window)
                throw new InvalidOperationException("Mattermost is no longer active.");
            var window = await context.GetAsync(destination, token);
            token.ThrowIfCancellationRequested();
            if (Destination.Capture(IntPtr.Zero, default) != destination)
                throw new InvalidOperationException("The target window changed.");
            await ReviewRecipientAsync(destination, draft, window.Workspace, token,
                onVerified: sent => Remember(count, sent ? "Message submitted." : "Draft verified and left unsent."));
            return true;
        }

        timings.End(SessionTimings.Stage.Workflow, start);
        Remember(count, "Finished.");
        if (result.Summary is { } summary)
            Reply(plan.Steps.Any(step => step.Kind == StepKind.OutlookView)
                ? plan.Steps.Any(step => step is { Kind: StepKind.OutlookView, Value: "tomorrow" }) ? "Outlook · Tomorrow" : "Outlook · Today"
                : text, summary);
        if (result.Point is { } bounds)
        {
            string label = plan.Steps[^1].Value;
            if (result.Summary == null) Hide();
            pointer.Point(bounds, label);
            if (plan.Steps[^1].Kind == StepKind.Point) pointed = (destination, label, Environment.TickCount64);
        }
        else if (result.Summary == null)
            Done(plan.Steps[^1].Kind is StepKind.WriteCapture or StepKind.Note
                ? $"Verified {count} steps · Note unsaved" : count == 1 ? "Verified" : $"Verified {count} steps");
        return true;

        static bool NeedsFocus(WorkflowStep step) => step.Kind is StepKind.Open or StepKind.SearchApps or StepKind.Site or StepKind.SeekOrOpen;
    }

    private void PreviewStep(Rect bounds) => pointer?.Point(bounds, "");
}
