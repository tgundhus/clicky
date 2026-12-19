using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;

namespace Clicky;

internal static class Desktop
{
    internal sealed class ReadTimeoutException() : InvalidOperationException(
        "The app didn't respond in time. Check the window before retrying.");
    internal sealed class ReadBusyException() : InvalidOperationException(
        "A window is still responding. Please try again shortly.");

    internal sealed class MissingControlException() : InvalidOperationException("No visible control has that exact name.");
    private static readonly HashSet<IntPtr> Reading = [];
    private static bool backgroundRead;
    private static bool rosterRead;

    public static IntPtr Foreground() => GetForegroundWindow();
    internal static bool Minimized(IntPtr window) => IsIconic(window);

    private static void RequireForeground(IntPtr window, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (window == IntPtr.Zero || Foreground() != window || !IsWindowEnabled(window) || IsIconic(window))
            throw new InvalidOperationException("The active window changed. Try again in the original window.");
    }

    public static Task<string[]> ListButtonsAsync(IntPtr window, CancellationToken token)
    {
        return RunAutomationAsync(window, requestToken => VisibleButtonLabels(window, requestToken), token);
    }

    internal static string[] VisibleButtonLabels(IntPtr window, CancellationToken token)
    {
        var labels = new List<string>(10);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var containers = new Queue<AutomationElement>();
        containers.Enqueue(AutomationElement.FromHandle(window));
        var properties = new CacheRequest();
        properties.Add(AutomationElement.ControlTypeProperty);
        properties.Add(AutomationElement.IsOffscreenProperty);
        properties.Add(AutomationElement.IsPasswordProperty);
        properties.Add(AutomationElement.BoundingRectangleProperty);
        // Inspect roles one level at a time. Never request document or field contents,
        // and only fetch names for buttons after verifying their role and visibility.
        using var scope = properties.Activate();
        int remaining = 256;
        while (containers.TryDequeue(out AutomationElement? container))
        {
            token.ThrowIfCancellationRequested();
            var children = container.FindAll(TreeScope.Children, System.Windows.Automation.Condition.TrueCondition);
            foreach (AutomationElement child in children)
            {
                token.ThrowIfCancellationRequested();
                if (remaining-- == 0) return labels.ToArray();
                ControlType role = child.Cached.ControlType;
                if (child.Cached.IsPassword || child.Cached.IsOffscreen || role == ControlType.Document
                    || role == ControlType.Edit || role == ControlType.Text || role == ControlType.TabItem
                    || role == ControlType.ComboBox || role == ControlType.Image)
                    continue;
                if (role != ControlType.Button)
                {
                    containers.Enqueue(child);
                    continue;
                }
                Rect bounds = child.Cached.BoundingRectangle;
                if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0) continue;
                string label = child.Current.Name.Trim();
                if (label.Length > 45 || !WindowContext.SafeLabel(label))
                    continue;
                if (seen.Add(label)) labels.Add(label);
                if (labels.Count == 10) return labels.ToArray();
            }
        }
        return labels.ToArray();
    }

    public static Task<Rect> LocateAsync(IntPtr window, string label, CancellationToken token, string? documentId = null)
    {
        return RunAutomationAsync(window, requestToken =>
            FindVisibleControl(window, label, requestToken, documentId).Cached.BoundingRectangle, token);
    }

    // The control's own name goes to the helper, which accepts nothing but an exact match.
    public static Task<(string Name, Rect Bounds)> LocateControlAsync(IntPtr window, string label, CancellationToken token)
    {
        return RunAutomationAsync(window, requestToken =>
        {
            var control = FindVisibleControl(window, label, requestToken);
            return (control.Cached.Name, control.Cached.BoundingRectangle);
        }, token);
    }

    private static readonly ControlType[] Pressable =
        [ControlType.Button, ControlType.Hyperlink, ControlType.MenuItem, ControlType.SplitButton, ControlType.ListItem, ControlType.TabItem];

    // “Send (Ctrl-Enter)”, “Search…” and “Save as...” are still the Send, Search and Save as the user named.
    internal static bool Abbreviates(string label, string name)
    {
        if (!name.StartsWith(label, StringComparison.OrdinalIgnoreCase)) return false;
        string rest = name[label.Length..].TrimStart();
        return rest.Length > 0 && (rest[0] is '(' or '…' or ':' or '-' or '–' or '.' or ',' || rest.All(c => !char.IsLetterOrDigit(c)));
    }

    internal static AutomationElement FindVisibleControl(IntPtr window, string label, CancellationToken token = default, string? documentId = null)
    {
        if (string.IsNullOrWhiteSpace(label))
            throw new InvalidOperationException("Name a control in the active window.");
        var match = new AndCondition(
            new PropertyCondition(AutomationElement.NameProperty, label, PropertyConditionFlags.IgnoreCase),
            new PropertyCondition(AutomationElement.IsControlElementProperty, true),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false));
        AutomationElement root = AutomationElement.FromHandle(window);
        if (documentId != null)
        {
            // Browser chrome (including other tab titles) must never satisfy a page-content goal.
            root = root.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
                new PropertyCondition(AutomationElement.IsOffscreenProperty, false)))
                ?? throw new InvalidOperationException("I couldn’t read the active page.");
            if (string.Join('.', root.GetRuntimeId()) != documentId)
                throw new InvalidOperationException("I couldn’t confirm the active document.");
        }
        AutomationElement? result = null;
        // Fetch the properties in the same cross-process call as the search. Never reuse this
        // snapshot across requests or rely on cached properties to authorize a click.
        var properties = new CacheRequest();
        properties.Add(AutomationElement.BoundingRectangleProperty);
        properties.Add(AutomationElement.ControlTypeProperty);
        properties.Add(AutomationElement.IsPasswordProperty);
        properties.Add(AutomationElement.NameProperty);
        AutomationElementCollection matches;
        using (properties.Activate())
        {
            matches = root.FindAll(TreeScope.Descendants, match);
            if (matches.Count == 0)
            {
                var pressable = new AndCondition(
                    new OrCondition(Pressable.Select(kind => (System.Windows.Automation.Condition)
                        new PropertyCondition(AutomationElement.ControlTypeProperty, kind)).ToArray()),
                    new PropertyCondition(AutomationElement.IsControlElementProperty, true),
                    new PropertyCondition(AutomationElement.IsOffscreenProperty, false));
                foreach (AutomationElement candidate in root.FindAll(TreeScope.Descendants, pressable))
                {
                    token.ThrowIfCancellationRequested();
                    Rect bounds = candidate.Cached.BoundingRectangle;
                    if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0 || candidate.Cached.IsPassword ||
                        !Abbreviates(label, candidate.Cached.Name)) continue;
                    if (result != null) throw new InvalidOperationException("Several controls have that name. Choose a more specific label.");
                    result = candidate;
                }
                return result ?? throw new MissingControlException();
            }
        }
        foreach (AutomationElement candidate in matches)
        {
            token.ThrowIfCancellationRequested();
            Rect bounds = candidate.Cached.BoundingRectangle;
            if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0 || candidate.Cached.IsPassword)
                continue;
            if (result != null)
            {
                // WPF can expose the caption as a second control inside its named button.
                if (candidate.Cached.ControlType == ControlType.Text
                    && TreeWalker.ControlViewWalker.GetParent(candidate) is { } parent
                    && Automation.Compare(parent, result))
                    continue;
                throw new InvalidOperationException("Several controls have that name. Choose a more specific label.");
            }
            result = candidate;
        }
        return result ?? throw new MissingControlException();
    }

    private static Task<TResult> RunAutomationAsync<TResult>(
        IntPtr window, Func<CancellationToken, TResult> work, CancellationToken token)
    {
        return ReadAsync(window, requestToken =>
        {
            RequireForeground(window, requestToken);
            TResult result = work(requestToken);
            RequireForeground(window, requestToken);
            return result;
        }, token);
    }

    internal static Task<TResult> ReadAsync<TResult>(
        IntPtr window, Func<CancellationToken, TResult> work, CancellationToken token, bool background = false) =>
        ReadAsync(window, work, token, background ? Slot.Background : Slot.Foreground);

    // An optional speaker observation may stall in a UIA provider. Give it one
    // isolated slot so it can never occupy the slot used to verify the call.
    internal static Task<TResult> ReadRosterAsync<TResult>(Func<CancellationToken, TResult> work, CancellationToken token) =>
        ReadAsync(0, work, token, Slot.Roster);

    private enum Slot { Foreground, Background, Roster }

    private static async Task<TResult> ReadAsync<TResult>(
        IntPtr window, Func<CancellationToken, TResult> work, CancellationToken token, Slot slot)
    {
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        CancellationToken requestToken = deadline.Token;
        // A native read can remain stuck after WaitAsync times out. Keep its slot until
        // the worker actually exits. A different window can still use the other slot.
        lock (Reading)
        {
            if (slot == Slot.Roster)
            {
                if (rosterRead) throw new ReadBusyException();
                rosterRead = true;
            }
            else
            {
                if (Reading.Count + (backgroundRead ? 1 : 0) >= 2 ||
                    (slot == Slot.Background ? backgroundRead || Reading.Contains(window) : !Reading.Add(window)))
                    throw new ReadBusyException();
                if (slot == Slot.Background) backgroundRead = true;
            }
        }
        try
        {
            // Let the delegate enter its finally block even when cancelled before scheduling.
            return await Task.Run(() =>
            {
                try
                {
                    requestToken.ThrowIfCancellationRequested();
                    return work(requestToken);
                }
                finally
                {
                    lock (Reading)
                    {
                        if (slot == Slot.Roster) rosterRead = false;
                        else if (slot == Slot.Background) backgroundRead = false;
                        else Reading.Remove(window);
                    }
                }
            }).WaitAsync(requestToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new ReadTimeoutException();
        }
        catch (Exception error) when (error is ElementNotAvailableException or ElementNotEnabledException
                                      or COMException or UnauthorizedAccessException or ArgumentException)
        {
            throw new InvalidOperationException("That control is no longer available.", error);
        }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
}
