using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Rect = System.Windows.Rect;

namespace Clicky;

// Optional readback after Rust verified Today. Count visible timed blocks only.
// Do not read event names, values, descriptions, calendar names or account labels.
internal static class TodayAgenda
{
    internal sealed record Snapshot(int Entries, int Calendars);
    internal readonly record struct Day(int Index, int Count);
    internal readonly record struct Column(Rect Bounds, Rect[] Blocks);

    internal static async Task<Snapshot?> ReadAsync(Destination target, CancellationToken token, int days = 0)
    {
        token.ThrowIfCancellationRequested();
        if (!string.Equals(target.Name, "olk", StringComparison.OrdinalIgnoreCase) ||
            target.Window == 0 || Desktop.Foreground() != target.Window) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(800);
        try
        {
            return await Desktop.ReadAsync(target.Window, ct =>
            {
                using var process = OutlookScan.Verify(target);
                if (process == null || Desktop.Foreground() != target.Window) return null;
                var host = AutomationElement.FromHandle(target.Window);
                if (host.Current.ProcessId != target.ProcessId || host.Current.ClassName != "Outlook Host") return null;
                var summary = Read(host, days, ct);
                ct.ThrowIfCancellationRequested();
                return Desktop.Foreground() == target.Window && OutlookScan.OwnsWindow(target) ? summary : null;
            }, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    // Limit counts to a contiguous range the toolbar identifies without inferring
    // the user's first day of week. Other locales, layouts or month boundaries abstain.
    // days selects a later day in the visible range, such as tomorrow. The selected date stays today.
    internal static Day? Locate(DateTime today, string picker, string range, int days = 0)
    {
        var wanted = today.AddDays(days);
        if (days < 0 || wanted.Month != today.Month) return null;
        string date = today.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture);
        if (!picker.EndsWith($", Selected date {date}, Today's date {date}", StringComparison.Ordinal)) return null;
        string month = today.ToString("yyyy, MMMM ", CultureInfo.InvariantCulture);
        if (!range.StartsWith(month, StringComparison.Ordinal)) return null;
        var bounds = Regex.Match(range[month.Length..], @"\A([0-9]{1,2})(?:–([0-9]{1,2}))?, Jump to a specific date or date range\.\z");
        if (!bounds.Success) return null;
        int first = int.Parse(bounds.Groups[1].Value, CultureInfo.InvariantCulture);
        int last = bounds.Groups[2].Success ? int.Parse(bounds.Groups[2].Value, CultureInfo.InvariantCulture) : first;
        if (first < 1 || last > DateTime.DaysInMonth(today.Year, today.Month) ||
            first > today.Day || last < wanted.Day || last - first > 6) return null;
        return new(wanted.Day - first, last - first + 1);
    }

    internal static Snapshot? Count(Rect viewport, IEnumerable<Column> columns)
    {
        if (viewport.IsEmpty || viewport.Width <= 0 || viewport.Height <= 0) return null;
        int entries = 0, calendars = 0;
        double previous = double.NegativeInfinity;
        foreach (var column in columns)
        {
            var bounds = column.Bounds;
            if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Left < previous || bounds.Height < viewport.Height)
                return null;
            previous = bounds.Right;
            Rect visible = Rect.Intersect(bounds, viewport);
            if (visible.IsEmpty || visible.Width <= 0) continue;
            if (visible.Width < bounds.Width - 1 || visible.Height <= 0) return null;
            calendars++;
            foreach (var block in column.Blocks)
            {
                Rect clipped = Rect.Intersect(visible, block);
                if (clipped.IsEmpty || clipped.Height <= 0 || clipped.Width <= 0) return null;
                entries++;
            }
        }
        return entries > 0 ? new(entries, calendars) : null;
    }

    private static readonly TreeWalker Raw = TreeWalker.RawViewWalker;

    private static AutomationElement? Ancestor(AutomationElement element, int pid, string id)
    {
        for (int i = 0; i < 12; i++)
        {
            if (Raw.GetParent(element) is not { } parent || parent.Current.ProcessId != pid) return null;
            if (parent.Current.AutomationId == id) return parent;
            element = parent;
        }
        return null;
    }

    private static AutomationElement[] Find(AutomationElement root, ControlType kind, Condition? extra = null)
    {
        Condition filter = new PropertyCondition(AutomationElement.ControlTypeProperty, kind);
        if (extra != null) filter = new AndCondition(filter, extra);
        return root.FindAll(TreeScope.Descendants, filter).Cast<AutomationElement>().ToArray();
    }

    private static Snapshot? Read(AutomationElement host, int days, CancellationToken token)
    {
        var button = Find(host, ControlType.Button, new PropertyCondition(AutomationElement.AutomationIdProperty,
            "8cbeb86f-83e1-43b5-aaba-cd3514322f0b")).SingleOrDefault();
        if (button == null || button.Current.IsOffscreen || button.Current.FrameworkId != "Chrome" ||
            !button.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle) ||
            ((TogglePattern)toggle).Current.ToggleState != ToggleState.On) return null;
        int pid = button.Current.ProcessId;
        token.ThrowIfCancellationRequested();
        var grid = Find(host, ControlType.DataGrid).SingleOrDefault();
        var toolbar = Find(host, ControlType.ToolBar).SingleOrDefault(t =>
            t.Current.ClassName.StartsWith("fui-Toolbar ", StringComparison.Ordinal));
        if (grid == null || toolbar == null || grid.Current.ProcessId != pid || toolbar.Current.ProcessId != pid ||
            grid.Current.IsOffscreen || toolbar.Current.IsOffscreen) return null;
        // Reject unrelated data grids and toolbars before requesting any date label.
        if (Ancestor(grid, pid, "leftPaneScrollContainer") is not { } left ||
            Ancestor(left, pid, "MainModule") is not { } calendarModule ||
            Ancestor(toolbar, pid, "MainModule") is not { } toolbarModule ||
            !Automation.Compare(calendarModule, toolbarModule)) return null;
        var nav = toolbar.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
        if (nav.Count != 4 || !nav[0].Current.Name.StartsWith("Go to today ", StringComparison.Ordinal)) return null;
        var date = DateTime.Today;
        string picker = grid.Current.Name, range = nav[3].Current.Name;
        if (Locate(date, picker, range, days) is not { } day) return null;

        var module = Raw.GetParent(toolbar);
        if (module == null || module.Current.ProcessId != pid) return null;
        var scroll = Find(module, ControlType.Group,
            new PropertyCondition(AutomationElement.IsScrollPatternAvailableProperty, true)).SingleOrDefault();
        if (scroll == null || scroll.Current.ProcessId != pid || scroll.Current.IsOffscreen) return null;
        Rect viewport = scroll.Current.BoundingRectangle;
        // One structural read per grid, without requesting Name or Value for any slot.
        var layout = new CacheRequest { TreeFilter = Automation.RawViewCondition, TreeScope = TreeScope.Element | TreeScope.Children };
        layout.Add(AutomationElement.ProcessIdProperty);
        layout.Add(AutomationElement.BoundingRectangleProperty);
        var columns = new List<Column>();
        int calendars = 0;
        for (var calendar = Raw.GetFirstChild(scroll); calendar != null; calendar = Raw.GetNextSibling(calendar))
        {
            token.ThrowIfCancellationRequested();
            if (++calendars > 12 || calendar.Current.ProcessId != pid ||
                Raw.GetFirstChild(calendar) is not { } body || Raw.GetNextSibling(body) != null) return null;
            // Exclude hour separators and overlays. Require one full-height slot per date.
            var children = body.GetUpdatedCache(layout).CachedChildren;
            if (children == null || children.Count > 48) return null;
            var slots = children.Cast<AutomationElement>()
                .Where(c => c.Cached.BoundingRectangle.Height >= viewport.Height).ToArray();
            if (slots.Length != day.Count || slots.Any(c => c.Cached.ProcessId != pid)) return null;
            for (int i = 1; i < slots.Length; i++)
                if (slots[i].Cached.BoundingRectangle.Left + 1 < slots[i - 1].Cached.BoundingRectangle.Right)
                    return null;
            var column = slots[day.Index];
            var bounds = column.Cached.BoundingRectangle;
            if (bounds.IsEmpty) return null;
            if (!bounds.IntersectsWith(viewport)) continue;
            if (Raw.GetFirstChild(column) is not { } inside || Raw.GetFirstChild(inside) is not { } slot ||
                slot.Current.ProcessId != pid || !slot.Current.ClassName.Split(' ').Contains("templateColumnContent"))
                return null;
            var blocks = new List<Rect>();
            foreach (var block in Find(slot, ControlType.Button, new PropertyCondition(AutomationElement.IsOffscreenProperty, false)))
            {
                token.ThrowIfCancellationRequested();
                if (blocks.Count >= 128 || block.Current.ProcessId != pid ||
                    Raw.GetParent(block) is not { } parent ||
                    !parent.Current.ClassName.Split(' ').Contains("calendar-SelectionStyles-resizeBoxParent")) return null;
                blocks.Add(block.Current.BoundingRectangle);
            }
            if (column.Current.BoundingRectangle != bounds) return null;
            columns.Add(new(bounds, blocks.ToArray()));
        }
        if (grid.Current.Name != picker || nav[3].Current.Name != range || DateTime.Today != date ||
            scroll.Current.BoundingRectangle != viewport || ((TogglePattern)toggle).Current.ToggleState != ToggleState.On)
            return null;
        return Count(viewport, columns);
    }
}
