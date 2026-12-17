using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

// UI dispatcher only. A hotkey queues a change immediately. Let the current action
// finish its readback before surrendering the foreground or accepting a new target.
internal sealed class WorkflowControl(CancellationToken parent) : IDisposable
{
    private readonly CancellationTokenSource run = CancellationTokenSource.CreateLinkedTokenSource(parent);
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal CancellationToken Token => run.Token;
    internal Task Ready => ready.Task;
    internal bool Requested { get; private set; }
    internal bool Voice { get; private set; }
    internal int? Boundary { get; private set; }

    internal void Change(bool voice)
    {
        if (Requested) return;
        Requested = true;
        Voice = voice;
    }

    internal Task Checkpoint(int index, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Requested) return Task.CompletedTask;
        Boundary = index;
        run.Cancel();
        return Task.FromCanceled(run.Token);
    }

    public void Dispose()
    {
        ready.TrySetResult();
        run.Dispose();
    }
}

// No stored instructions, transcripts or screen text. Only independent app opens
// or the remaining Outlook views can be resumed. No guards, drafts or clicks.
internal sealed record RemainingWork(Destination Target, long At, MailPlan? Mail, WorkflowStep[] Opens)
{
    internal string Hint => Mail == null && Opens.Length == 0 ? "Give a new command" : "Continue, skip or change the task";

    internal static RemainingWork? From(WorkflowPlan plan, int next, Destination target, long now)
    {
        if (plan.Alternative != null || next < 0 || next >= plan.Steps.Length ||
            plan.Steps.Any(s => s.Kind is StepKind.Require or StepKind.Wait)) return null;
        var rest = plan.Steps[next..];
        if (rest.All(s => s.Kind == StepKind.Open)) return new(target, now, null, rest);
        if (rest.All(s => s.Kind == StepKind.OutlookView))
            return new(target, now, new(rest.Select(s => s.Value).ToArray(), "Outlook"), []);
        return null;
    }

    internal bool Valid(Destination current, long now) => Target == current && now - At is >= 0 and < 60000;

    internal static string? Provider(string command) => command switch
    {
        "use gmail instead" or "use google instead" or "bruk gmail i stedet" or "bruk gmail isteden" => "Google",
        "use outlook instead" or "bruk outlook i stedet" or "bruk outlook isteden" => "Outlook",
        _ => null
    };
}

public partial class Companion
{
    private WorkflowControl? runningPlan;
    private RemainingWork? remaining;

    private void ChangePlan(WorkflowControl control)
    {
        if (control.Requested) return;
        control.Change(false);
        Hint.Text = "Checking the current step…";
    }

    private void PausePlan(WorkflowControl control, WorkflowPlan? plan, bool finished)
    {
        destination = Destination.Capture(handle, destination);
        remaining = plan != null && control.Boundary is int index
            ? RemainingWork.From(plan, index, destination, Environment.TickCount64) : null;
        string status = control.Boundary is int verified ? $"{verified} steps verified. Paused." :
            finished ? "The last step finished." : "Stopped. Check the last action.";
        remaining ??= new(destination, Environment.TickCount64, null, []);
        lastWorkflow = (Environment.TickCount64, status);
        Request.Clear();
        pointer?.Clear();
        Reveal();
        if (control.Voice)
        {
            speechTarget = destination;
            speechWorkspace = null;
            return;
        }
        SetBusy(false);
        Hint.Text = remaining.Hint;
        Note(status + (remaining.Mail != null ? " You can say “use Gmail instead”." : ""));
        Activate();
        Request.Focus();
    }

    private async Task<bool> RedirectAsync(RemainingWork paused, string text, Destination target, CancellationToken token)
    {
        string command = Commands.Normalize(text).TrimEnd('.', '?', '!');
        bool skip = command is "skip" or "skip it" or "skip this step" or "hopp over" or "hopp over dette";
        string? provider = RemainingWork.Provider(command);
        if (command is "stop" or "cancel" or "stopp" or "avbryt") { Cancel(); return true; }
        if (!skip && provider == null && command is not ("continue" or "resume" or "fortsett")) return false;
        if (!paused.Valid(target, Environment.TickCount64))
        {
            Note("The original window changed or the pause expired. Give a new command.");
            return true;
        }
        if (paused.Mail is { } mail)
        {
            string[] views = skip ? mail.Views[1..] : mail.Views;
            if (views.Length == 0) Done("Skipped the last step");
            else await RouteMailAsync(new(views, provider ?? mail.Provider), target, token);
        }
        else if (paused.Opens.Length == 0 || provider != null) Note("Give a new command. I won’t repeat the last action.");
        else
        {
            var steps = skip ? paused.Opens[1..] : paused.Opens;
            if (steps.Length == 0) Done("Skipped the last step");
            else await ExecutePlanAsync(new(steps), text, target, token);
        }
        return true;
    }
}
