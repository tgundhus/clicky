using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using Condition = System.Windows.Automation.Condition;

namespace Clicky;

// A missing/ambiguous read has neither a button nor a surface. Disappearance is never proof.
internal sealed record ControlState(Destination Target, string Label, Rect Bounds = default,
    string? ButtonId = null, bool Alternate = false, ExpandCollapseState? Expansion = null, bool Surface = false)
{
    internal bool CanVerify => Target.Window != IntPtr.Zero && Target.ProcessId > 0 &&
        !string.IsNullOrEmpty(ButtonId) && !Alternate && Bounds.Width > 0 && Bounds.Height > 0 &&
        !Surface && Label switch
        {
            "menu" or "more options" or "expand" or "show details" => Expansion is null or ExpandCollapseState.Collapsed,
            "collapse" or "hide details" => Expansion is null or ExpandCollapseState.Expanded,
            "find" or "downloads" or "settings" or "help" => true,
            _ => false
        };

    internal bool ChangedAsExpected(ControlState after)
    {
        if (!CanVerify || Target != after.Target || Label != after.Label) return false;
        if (after.Surface && Label is "find" or "downloads" or "settings" or "help" or "menu" or "more options")
            return true;
        if (ButtonId != after.ButtonId) return false;
        return Label switch
        {
            "menu" or "more options" =>
                Expansion == ExpandCollapseState.Collapsed && after.Expansion == ExpandCollapseState.Expanded,
            "expand" or "show details" =>
                (Expansion == ExpandCollapseState.Collapsed && after.Expansion == ExpandCollapseState.Expanded) ||
                (after.Alternate && after.Expansion is null or ExpandCollapseState.Expanded),
            "collapse" or "hide details" =>
                (Expansion == ExpandCollapseState.Expanded && after.Expansion == ExpandCollapseState.Collapsed) ||
                (after.Alternate && after.Expansion is null or ExpandCollapseState.Collapsed),
            _ => false
        };
    }
}

internal static class ControlEvidence
{
    internal static async Task<ControlState> ReadAsync(Destination target, string label, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        label = label.ToLowerInvariant();
        if (target.Window == IntPtr.Zero || target.ProcessId <= 0 ||
            label is not ("menu" or "more options" or "expand" or "collapse" or "show details" or "hide details"
                or "find" or "downloads" or "settings" or "help"))
            return new(target, label);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(700);
        try
        {
            return await Desktop.ReadAsync(target.Window, current =>
            {
                RequireTarget(target);
                var state = Inspect(target, label, current);
                current.ThrowIfCancellationRequested();
                RequireTarget(target);
                return state;
            }, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("The app took too long to show the control state.");
        }
    }

    private static void RequireTarget(Destination target)
    {
        if (Desktop.Foreground() != target.Window || Desktop.Minimized(target.Window) ||
            Destination.Capture(IntPtr.Zero, default) != target)
            throw new InvalidOperationException("The active window changed.");
    }

    private static Condition Role(ControlType role) => new PropertyCondition(AutomationElement.ControlTypeProperty, role);
    private static Condition Named(string name) =>
        new PropertyCondition(AutomationElement.NameProperty, name, PropertyConditionFlags.IgnoreCase);

    // Ask UIA for only the exact button, its inverse and the specific expected surface.
    // No input values, document text, arbitrary tab names or cached window snapshots.
    private static ControlState Inspect(Destination target, string label, CancellationToken token)
    {
        string? inverse = label switch
        {
            "expand" => "collapse", "collapse" => "expand",
            "show details" => "hide details", "hide details" => "show details", _ => null
        };
        var button = new AndCondition(Role(ControlType.Button),
            inverse == null ? Named(label) : new OrCondition(Named(label), Named(inverse)));
        Condition? surface = label switch
        {
            "find" => new AndCondition(Role(ControlType.Edit),
                new PropertyCondition(AutomationElement.HasKeyboardFocusProperty, true),
                new OrCondition(Named("find"), Named("find what"), Named("find in page"), Named("find on page"),
                    Named("find in document"))),
            "menu" or "more options" => new AndCondition(Role(ControlType.Menu), Named(label)),
            "settings" or "downloads" or "help" => new AndCondition(
                new OrCondition(Role(ControlType.Pane), Role(ControlType.Window), Role(ControlType.Group)), Named(label)),
            _ => null
        };
        var match = new AndCondition(
            new PropertyCondition(AutomationElement.ProcessIdProperty, target.ProcessId),
            new PropertyCondition(AutomationElement.IsControlElementProperty, true),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
            new PropertyCondition(AutomationElement.IsPasswordProperty, false),
            surface == null ? button : new OrCondition(button, surface));
        var properties = new CacheRequest();
        properties.Add(AutomationElement.ControlTypeProperty);
        properties.Add(AutomationElement.BoundingRectangleProperty);
        properties.Add(AutomationElement.IsEnabledProperty);
        if (inverse != null) properties.Add(AutomationElement.NameProperty);
        properties.Add(ExpandCollapsePattern.ExpandCollapseStateProperty);
        var root = AutomationElement.FromHandle(target.Window);
        AutomationElementCollection matches;
        using (properties.Activate()) matches = root.FindAll(TreeScope.Descendants, match);

        var empty = new ControlState(target, label);
        if (matches.Count > 2) return empty; // At most one button and one outcome.
        var result = empty;
        foreach (AutomationElement element in matches)
        {
            token.ThrowIfCancellationRequested();
            Rect bounds = element.Cached.BoundingRectangle;
            if (bounds.Width <= 0 || bounds.Height <= 0) continue;
            if (element.Cached.ControlType != ControlType.Button)
            {
                if (result.Surface) return empty;
                result = result with { Surface = true };
                continue;
            }
            if (result.ButtonId != null || !element.Cached.IsEnabled) return empty;
            int[] id = element.GetRuntimeId();
            if (id.Length == 0) return empty;
            bool alternate = inverse != null && string.Equals(element.Cached.Name, inverse, StringComparison.OrdinalIgnoreCase);
            result = result with
            {
                Bounds = bounds, ButtonId = string.Join(".", id), Alternate = alternate,
                Expansion = element.GetCachedPropertyValue(ExpandCollapsePattern.ExpandCollapseStateProperty, true) as ExpandCollapseState?
            };
        }
        return result;
    }
}
