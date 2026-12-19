using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Clicky;

internal static class TodayAgendaChecks
{
    internal static async Task RunAsync()
    {
        var date = new DateTime(2026, 12, 17);
        const string picker = "2026 December, Selected date December 17, 2026, Today's date December 17, 2026";
        const string range = "2026, December 14–18, Jump to a specific date or date range.";
        if (TodayAgenda.Locate(date, picker, range) != new TodayAgenda.Day(3, 5) ||
            TodayAgenda.Locate(date.AddDays(1), picker, range) != null ||
            TodayAgenda.Locate(date, picker, range, 1) != new TodayAgenda.Day(4, 5) ||
            TodayAgenda.Locate(date, picker, range, 2) != null ||
            TodayAgenda.Locate(new DateTime(2026, 12, 31), picker.Replace("December 17", "December 31"),
                range.Replace("14–18", "28–31"), 1) != null ||
            TodayAgenda.Locate(date, picker.Replace("Selected date December 17", "Selected date December 16"), range) != null ||
            TodayAgenda.Locate(date, picker, range.Replace("14–18", "18–19")) != null ||
            TodayAgenda.Locate(date, picker, range.Replace("14–18", "11–22")) != null)
            throw new Exception("Calendar date and range must agree.");

        var visible = new Rect(20, 30, 300, 120);
        TodayAgenda.Column first = new(new Rect(30, -60, 80, 400), [new Rect(40, 20, 30, 20), new Rect(40, 75, 30, 50)]);
        TodayAgenda.Column second = new(new Rect(125, -60, 80, 400), []);
        TodayAgenda.Column outside = new(new Rect(330, -60, 80, 400), [new Rect(340, 85, 30, 50)]);
        if (TodayAgenda.Count(visible, [first, second, outside]) != new TodayAgenda.Snapshot(2, 2) ||
            TodayAgenda.Count(visible, [second, outside]) != null || TodayAgenda.Count(visible, [first, first]) != null ||
            TodayAgenda.Count(visible, [first with { Blocks = [new Rect(40, -30, 30, 10)] }]) != null ||
            TodayAgenda.Count(visible, [first, outside with { Bounds = new Rect(300, -60, 80, 400) }]) != null ||
            await TodayAgenda.ReadAsync(default, default) != null)
            throw new Exception("Visible calendar blocks must be bounded and unambiguous.");
        try { await TodayAgenda.ReadAsync(default, new CancellationToken(true)); }
        catch (OperationCanceledException) { return; }
        throw new Exception("Agenda cancellation did not propagate.");
    }
}
