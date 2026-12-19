using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Clicky;

// All effects still go through the paired Rust executor. These are live reads, never
// the foreground prefetch used to help speech recognition and ordinary suggestions.
internal sealed class WorkflowSurface(SessionTimings? timings = null, Action<Rect>? preview = null,
    Destination origin = default) : IWorkflowSurface
{
    public Task RestoreAsync(Destination target, IntPtr panel, CancellationToken token) =>
        target.RestoreAsync(panel, token);

    public Destination Foreground() => origin.Window != IntPtr.Zero && WorkflowApp.IsPanelOrigin(origin, Desktop.Foreground())
        ? origin : Destination.Capture(IntPtr.Zero, default);

    public async Task<Destination> OpenAsync(WorkflowApp app, Destination current, CancellationToken token)
    {
        using var timing = timings?.Measure(SessionTimings.Stage.SwitchApp);
        return await app.OpenAsync(current, token);
    }

    public async Task OutlookViewAsync(Destination current, WorkflowApp app, string view, bool checkOnly,
        CancellationToken token)
    {
        if (!app.Matches(current)) throw new InvalidOperationException("Outlook is no longer active.");
        using var timing = checkOnly ? null : timings?.Measure(SessionTimings.Stage.View);
        // Outlook's week shows tomorrow beside today. Rust verifies today. The agenda readback then counts tomorrow's column.
        await Executor.Shared.OutlookViewAsync(current, view == "tomorrow" ? "today" : view, token, checkOnly: checkOnly);
    }

    public async Task<TodayAgenda.Snapshot?> ReadTodayAsync(Destination current, int days, CancellationToken token)
    {
        using var timing = timings?.Measure(SessionTimings.Stage.Agenda);
        return await TodayAgenda.ReadAsync(current, token, days);
    }

    public IScreenSurface Screen { get; } = new ScreenSurface();
    public Action<Rect>? Preview => preview;

    public Task VisitAsync(string url, CancellationToken token) => Executor.Shared.WebsiteAsync(url, token);

    public Task<BrowserState> BrowserAsync(Destination current, CancellationToken token) =>
        BrowserEvidence.ReadAsync(current, token);

    public Task ShortcutAsync(Destination current, string action, CancellationToken token) =>
        Executor.Shared.ShortcutAsync(current, action, token);

    public Task<ControlState> ControlAsync(Destination current, string label, CancellationToken token) =>
        ControlEvidence.ReadAsync(current, label, token);

    public async Task ClickAsync(Destination current, string label, Rect bounds, CancellationToken token)
    {
        if (!Commands.DirectNavigation(new(Route.ConfirmClick, label), label)) throw new Executor.DeniedException();
        preview?.Invoke(bounds);
        ulong receipt = await Executor.Shared.PreviewAsync(current, label, bounds, token);
        token.ThrowIfCancellationRequested();
        await Executor.Shared.ClickAsync(current, receipt, token);
    }

    public async Task<Rect?> LocateAsync(Destination current, string label, CancellationToken token)
    {
        try { return await Desktop.LocateAsync(current.Window, label, token); }
        catch (Desktop.MissingControlException) { return null; }
    }

    public async Task<Rect?> LocateInPageAsync(BrowserState view, string label, CancellationToken token)
    {
        if (view.DocumentId == null) throw new InvalidOperationException("I need one readable page to check.");
        try { return await Desktop.LocateAsync(view.Target.Window, label, token, view.DocumentId); }
        catch (Desktop.MissingControlException) { return null; }
    }

    public Task<Rect?> VisualAsync(Destination current, string label, CancellationToken token) =>
        VisualLocator.FindAsync(current, label, token);

    public Task<WindowSnapshot> SnapshotAsync(Destination current, CancellationToken token) =>
        Desktop.ReadAsync(current.Window, check => WindowContext.ReadWindow(current, check), token);

    public Task<string[]> ButtonsAsync(Destination current, CancellationToken token) =>
        Desktop.ListButtonsAsync(current.Window, token);

    public Task NoteAsync(Destination current, string text, CancellationToken token) =>
        Executor.Shared.NotepadAsync(current, text, token);
}
