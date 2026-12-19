using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Clicky;

internal interface IWorkflowSurface
{
    Task RestoreAsync(Destination target, IntPtr panel, CancellationToken token);
    Destination Foreground();
    Task<Destination> OpenAsync(WorkflowApp app, Destination current, CancellationToken token);
    Task OutlookViewAsync(Destination current, WorkflowApp app, string view, bool checkOnly, CancellationToken token) =>
        throw new NotSupportedException();
    Task<TodayAgenda.Snapshot?> ReadTodayAsync(Destination current, int days, CancellationToken token) =>
        throw new NotSupportedException();
    IScreenSurface Screen => throw new NotSupportedException();
    Action<Rect>? Preview => null;
    Task VisitAsync(string url, CancellationToken token);
    Task<BrowserState> BrowserAsync(Destination current, CancellationToken token);
    Task ShortcutAsync(Destination current, string action, CancellationToken token);
    Task<ControlState> ControlAsync(Destination current, string label, CancellationToken token);
    Task ClickAsync(Destination current, string label, Rect bounds, CancellationToken token);
    Task<Rect?> LocateAsync(Destination current, string label, CancellationToken token);
    Task<Rect?> LocateInPageAsync(BrowserState view, string label, CancellationToken token) => LocateAsync(view.Target, label, token);
    Task<Rect?> VisualAsync(Destination current, string label, CancellationToken token) => Task.FromResult<Rect?>(null);
    Task<WindowSnapshot> SnapshotAsync(Destination current, CancellationToken token);
    Task<string[]> ButtonsAsync(Destination current, CancellationToken token);
    Task NoteAsync(Destination current, string text, CancellationToken token);
}

internal sealed record WorkflowResult(Destination Target, int Verified, string? Failure = null,
    string? Summary = null, Rect? Point = null, MattermostRequest? Draft = null);

internal sealed class WorkflowRunner(IWorkflowSurface surface, int verificationMilliseconds = 2400,
    bool norwegian = false, SessionTimings? timings = null)
{
    internal async Task<WorkflowResult> RunAsync(WorkflowPlan plan, Destination initial,
        Action<int, string> progress, CancellationToken token, Action<WorkflowStep[]>? selectPath = null,
        Func<int, CancellationToken, Task>? checkpoint = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        var request = limit.Token;
        var current = initial;
        BrowserState? page = null;
        string? capture = null, summary = null;
        Rect? point = null;
        int verified = 0;
        bool dispatched = false, timedProof = false;
        try
        {
            var steps = plan.Steps;
            while (verified < steps.Length)
            {
                if (checkpoint != null)
                {
                    RequireCurrent();
                    limit.CancelAfter(Timeout.InfiniteTimeSpan);
                    await checkpoint(verified, token);
                }
                limit.CancelAfter(TimeSpan.FromSeconds(25));
                RequireCurrent();
                var step = steps[verified];
                progress(verified, step.Label);
                RequireCurrent();
                if (page != null && step.Kind is not (StepKind.Domain or StepKind.SeekTab or StepKind.ScrollUntil or StepKind.Shortcut))
                    CheckPage(await surface.BrowserAsync(current, request));
                switch (step.Kind)
                {
                    case StepKind.SearchApps:
                        var hit = await AppSearch.ReachAsync(step.Candidates!, step.Value, surface, current,
                            active => current = active, label => progress(verified, label), request);
                        point = hit.Bounds;
                        break;
                    case StepKind.SeekOrOpen:
                    case StepKind.SeekTab:
                    case StepKind.ScrollUntil:
                        if (step.Kind != StepKind.SeekOrOpen || BrowserEvidence.IsBrowser(current))
                        {
                            page = await AdaptiveNavigation.ReachAsync(surface, current, step,
                                label => progress(verified, label), RequireCurrent, Until, request, page);
                            if (page != null) break;
                        }
                        // Only the explicit "find or open" goal can reach this branch.
                        progress(verified, "Opening " + step.Value);
                        RequireCurrent();
                        await Visit("https://" + step.Value + "/");
                        break;
                    case StepKind.ScreenPoint:
                        point = await surface.LocateAsync(current, step.Value, request);
                        RequireCurrent();
                        point ??= await surface.VisualAsync(current, step.Value, request);
                        if (point is not { IsEmpty: false, Width: > 0, Height: > 0 })
                            throw new InvalidOperationException("I couldn’t locate that text in this window.");
                        break;
                    case StepKind.Open:
                        using (Dispatch()) current = await surface.OpenAsync(step.App!, current, request);
                        page = null;
                        break;
                    case StepKind.OutlookView:
                        if (step.App == null || step.Value is not ("mail" or "calendar" or "today" or "tomorrow"))
                            throw new InvalidOperationException("The Outlook view couldn’t be verified.");
                        using (Dispatch()) await surface.OutlookViewAsync(current, step.App, step.Value, false, request);
                        RequireCurrent();
                        if (step.Value is "today" or "tomorrow")
                        {
                            bool tomorrow = step.Value == "tomorrow";
                            TodayAgenda.Snapshot? agenda;
                            using (timings?.Measure(SessionTimings.Stage.Perception))
                                agenda = await surface.ReadTodayAsync(current, tomorrow ? 1 : 0, request);
                            RequireCurrent();
                            using (Proof())
                                await surface.OutlookViewAsync(current, step.App, step.Value, true, request);
                            summary = Companion.Summary(agenda, norwegian, tomorrow);
                        }
                        break;
                    case StepKind.SelectTab:
                        // Each tab request gets a fresh, single-window proof. No provider fallback
                        // can reinterpret the remaining plan after we have already switched apps.
                        var screen = new ScreenPlanRunner(surface.Screen, null, verificationMilliseconds,
                            timings: timings, preview: surface.Preview, exactTab: true);
                        var result = await screen.RunAsync(current, "go to " + step.Value,
                            label => progress(verified, label), request);
                        if (result.Failure != null || result.NeedsProvider || result.Point != null)
                            throw new InvalidOperationException(result.Failure ?? "I couldn’t verify that tab.");
                        break;
                    case StepKind.Site:
                        if (BrowserEvidence.IsBrowser(current))
                        {
                            var activePage = await surface.BrowserAsync(current, request);
                            RequireCurrent();
                            // Do not launch a second tab and count the old one as proof of completion.
                            if (activePage.Target == current && activePage.Shows(step.Value)) { page = activePage; break; }
                        }
                        await Visit(step.Value);
                        break;
                    case StepKind.Shortcut:
                    case StepKind.Click when step.Value is "new tab" or "zoom in" or "zoom out":
                        string action = step.Value.Replace(' ', '_');
                        var before = new BrowserState(current);
                        await Until(async check =>
                        {
                            before = await surface.BrowserAsync(current, check);
                            CheckPage(before);
                            return before.Target == current && before.CanVerify(action);
                        }, "This browser doesn’t expose enough information to verify that change.");
                        RequireCurrent();
                        if (step.Kind == StepKind.Shortcut)
                        {
                            using (Dispatch()) await surface.ShortcutAsync(current, action, request);
                        }
                        else
                        {
                            var button = await surface.LocateAsync(current, step.Value, request);
                            if (button == null) throw new Desktop.MissingControlException();
                            RequireCurrent();
                            using (Dispatch()) await surface.ClickAsync(current, step.Value, button.Value, request);
                        }
                        await Until(async check =>
                        {
                            page = await surface.BrowserAsync(current, check);
                            return before.ChangedAsExpected(action, page);
                        }, "I couldn’t verify the browser change. Check the tab before trying again.");
                        break;
                    case StepKind.Click:
                        var control = new ControlState(current, step.Value);
                        await Until(async check =>
                        {
                            control = await surface.ControlAsync(current, step.Value, check);
                            return control.Target == current && control.Label == step.Value && control.CanVerify;
                        }, "I couldn’t verify a unique button and its current state.");
                        if (page != null) CheckPage(await surface.BrowserAsync(current, request));
                        RequireCurrent();
                        using (Dispatch()) await surface.ClickAsync(current, step.Value, control.Bounds, request);
                        await Until(async check => control.ChangedAsExpected(await surface.ControlAsync(current, step.Value, check)),
                            "The button was invoked, but I couldn’t verify the result.");
                        break;
                    case StepKind.Require:
                        if (await surface.LocateAsync(current, step.Value, request) is not { IsEmpty: false, Width: > 0, Height: > 0 })
                        {
                            RequireCurrent();
                            if (verified == 0 && steps == plan.Steps && plan.Alternative != null)
                            {
                                steps = plan.Alternative;
                                selectPath?.Invoke(steps);
                                continue;
                            }
                            throw new InvalidOperationException("That control isn’t visible. Nothing ran.");
                        }
                        break;
                    case StepKind.Point:
                    case StepKind.Wait:
                        Rect? bounds = null;
                        await Until(async check =>
                        {
                            bounds = await surface.LocateAsync(current, step.Value, check);
                            return bounds is { IsEmpty: false, Width: > 0, Height: > 0 };
                        }, "I couldn’t find that visible control.");
                        if (step.Kind == StepKind.Point) point = bounds;
                        break;
                    case StepKind.Describe:
                        await Until(async check =>
                        {
                            var snapshot = await surface.SnapshotAsync(current, check);
                            if (snapshot.Target != current || snapshot.Controls.Length == 0) return false;
                            summary = snapshot.Summary();
                            return true;
                        }, "I couldn’t read any controls in this window.");
                        break;
                    case StepKind.Buttons:
                        var buttons = await surface.ButtonsAsync(current, request);
                        if (page != null) CheckPage(await surface.BrowserAsync(current, request));
                        capture = string.Join(", ", buttons.Where(WindowContext.SafeLabel).Take(10));
                        if (!Executor.ValidNotepadText(capture))
                            throw new InvalidOperationException("No short list of visible button names was available.");
                        break;
                    case StepKind.Domain:
                        var state = await surface.BrowserAsync(current, request);
                        CheckPage(state);
                        if (state.Target != current || state.Host == null)
                            throw new InvalidOperationException("I couldn’t verify the domain of the active page.");
                        capture = state.Host;
                        break;
                    case StepKind.Note:
                    case StepKind.WriteCapture:
                        string? note = step.Kind == StepKind.Note ? step.Value : capture;
                        if (note == null || !Executor.ValidNotepadText(note) ||
                            !string.Equals(current.Name, "notepad", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("I need an empty Notepad editor for that step.");
                        using (Dispatch()) await surface.NoteAsync(current, note, request); // Rust verifies readback.
                        capture = null;
                        break;
                    case StepKind.Draft when verified == steps.Length - 1 && step.Draft != null:
                        // The existing DM transaction owns recipient resolution, optional review and readback.
                        if (!string.Equals(current.Name, "mattermost", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("Mattermost is no longer active.");
                        return new(current, verified, Draft: step.Draft);
                    default: throw new InvalidOperationException("I couldn’t verify this step.");
                }
                if (dispatched)
                {
                    using (timedProof ? null : Proof()) RequireCurrent();
                    timings?.RecordStep(true);
                    dispatched = false;
                }
                else RequireCurrent();
                verified++;
            }
            return new(current, verified, Summary: summary, Point: point);
        }
        catch (Exception error)
        {
            if (dispatched) timings?.RecordStep(false);
            token.ThrowIfCancellationRequested();
            string message = error switch
            {
                OperationCanceledException => "The check took too long. Check the app before trying again.",
                InvalidOperationException => error.Message,
                _ => "I couldn’t confirm the result. Check the app before trying again."
            };
            return new(current, verified, message);
        }

        SessionTimings.Measurement? Dispatch()
        {
            RequireCurrent();
            dispatched = true;
            timedProof = false;
            return timings?.Measure(SessionTimings.Stage.Dispatch);
        }

        SessionTimings.Measurement? Proof()
        {
            timedProof = true;
            return timings?.Measure(SessionTimings.Stage.Verification);
        }

        void RequireCurrent()
        {
            request.ThrowIfCancellationRequested();
            if (current.Window == IntPtr.Zero || current.ProcessId <= 0 || current != surface.Foreground())
                throw new InvalidOperationException("The active window changed. I stopped there.");
        }

        async Task Visit(string url)
        {
            using (Dispatch()) await surface.VisitAsync(url, request);
            using (Proof()) page = await WaitForSite(current, url, request);
            current = page.Target;
        }

        void CheckPage(BrowserState observed)
        {
            RequireCurrent();
            if (page != null && !page.SameView(observed))
                throw new InvalidOperationException("The active tab or page changed. I stopped there.");
        }

        // Only observations repeat. Never replay an action when a receipt is lost.
        async Task Until(Func<CancellationToken, Task<bool>> read, string failure)
        {
            using var timing = dispatched ? Proof() : timings?.Measure(SessionTimings.Stage.Perception);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(request);
            wait.CancelAfter(verificationMilliseconds);
            try
            {
                while (true)
                {
                    RequireCurrent();
                    bool done = await read(wait.Token);
                    wait.Token.ThrowIfCancellationRequested();
                    if (done) return;
                    await Task.Delay(40, wait.Token);
                }
            }
            catch (OperationCanceledException) when (!request.IsCancellationRequested)
            {
                throw new InvalidOperationException(failure);
            }
        }
    }

    private async Task<BrowserState> WaitForSite(Destination origin, string url, CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(verificationMilliseconds * 2);
        Destination? browser = null;
        try
        {
            while (true)
            {
                wait.Token.ThrowIfCancellationRequested();
                var active = surface.Foreground();
                if (browser != null && active != browser || active != origin && active.Window != IntPtr.Zero &&
                    !BrowserEvidence.IsBrowser(active)) throw new InvalidOperationException("Another window became active.");
                if (BrowserEvidence.IsBrowser(active))
                {
                    if (active != origin) browser = active;
                    var page = await surface.BrowserAsync(active, wait.Token);
                    wait.Token.ThrowIfCancellationRequested();
                    if (page.Target == active && page.Shows(url) && active == surface.Foreground()) return page;
                }
                await Task.Delay(45, wait.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("The browser didn’t confirm the requested address.");
        }
    }
}
