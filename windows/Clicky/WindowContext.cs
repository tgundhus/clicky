using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace Clicky;

internal sealed record VisibleControl(string Label, string Role, bool Selected = false);

internal sealed record WindowSnapshot(Destination Target, VisibleControl[] Controls, string[] Contacts)
{
    internal string? Workspace { get; init; }
    internal string? SelectedTab => Controls.FirstOrDefault(item => item.Role == "tab" && item.Selected)?.Label;

    internal string VoiceHint
    {
        get
        {
            if (!string.Equals(Target.Name, "Mattermost", StringComparison.OrdinalIgnoreCase)) return "";
            string hint = "Mattermost";
            foreach (string contact in Contacts)
            {
                if (hint.Length + contact.Length + 2 > 200) break;
                hint += ", " + contact;
            }
            return hint;
        }
    }

    internal string Summary()
    {
        if (Target.Window == IntPtr.Zero) return "Select a window and ask again.";
        if (Controls.Length == 0) return $"I couldn’t identify any visible controls in {Target.Name}.";
        string headline = SelectedTab is string tab ? $"“{tab}” is selected in {Target.Name}." : $"You’re in {Target.Name}.";
        var examples = Controls.Where(item => !item.Selected).GroupBy(item => item.Role)
            .SelectMany(group => group.Take(2)).Select(item => $"“{item.Label}”")
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToArray();
        if (examples.Length == 0) return headline;
        string options = examples.Length == 1 ? examples[0] : string.Join(", ", examples[..^1]) + " or " + examples[^1];
        return $"{headline} I can point to {options}.";
    }

    internal string[] Find(string phrase)
    {
        string query = phrase.Trim();
        if (query.Length is 0 or > 80) return [];
        var names = Controls.Select(item => item.Label).Distinct(StringComparer.OrdinalIgnoreCase);
        string? exact = names.FirstOrDefault(name => name.Equals(query, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return [exact];
        var qualified = Regex.Match(query, @"^(?:the )?(.+) (button|tab|menu|field|link|box)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (qualified.Success)
        {
            string role = qualified.Groups[2].Value.ToLowerInvariant();
            if (role == "box") role = "field";
            query = qualified.Groups[1].Value.Trim();
            names = Controls.Where(item => item.Role == role).Select(item => item.Label).Distinct(StringComparer.OrdinalIgnoreCase);
            exact = names.FirstOrDefault(name => name.Equals(query, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return [exact];
        }
        if (query.Length < 2) return [];
        return names.Where(name => name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(name => name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            .ThenBy(name => name.Length).Take(6).ToArray();
    }

    // Unknown questions can still refer to controls in this app. Rank suggestions only.
    // A match never substitutes for a command or authorizes a click.
    internal string[] Related(string question)
    {
        static string[] Terms(string value) => Regex.Matches(value.ToLowerInvariant(), @"[\p{L}\p{N}]{4,}")
            .Select(match => match.Value.TrimEnd('s'))
            .Where(term => term.Length > 3 && term is not ("what" or "which" or "where" or "would" or "could"
                or "this" or "that" or "want" or "need" or "open" or "show" or "help" or "please"
                or "have" or "there" or "with" or "from" or "about" or "window" or "button" or "here"))
            .ToArray();
        var words = Terms(question).ToHashSet(StringComparer.Ordinal);
        if (words.Count == 0) return [];
        return Controls.Select(control => control.Label).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(label => (Label: label, Score: Terms(label).Intersect(words).Count()))
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score).ThenBy(item => item.Label.Length)
            .Take(3).Select(item => item.Label).ToArray();
    }
}

// Keep only one short-lived local snapshot. This is a search aid, never evidence that an
// action is still safe. The executor must resolve the live target again after review.
internal sealed class WindowContext : IDisposable
{
    private const int Lifetime = 3000, ReadTimeout = 500;
    private readonly object sync = new();
    private readonly Func<Destination, bool> isCurrent;
    private readonly Func<Destination, CancellationToken, WindowSnapshot> inspect;
    private readonly Timer expiry;
    private Destination destination;
    private WindowSnapshot? snapshot;
    private long capturedAt;
    private readonly HashSet<Destination> running = [];
    private Lookup? pending;
    private bool disposed;
    private readonly WindowEvent onWindowChanged;
    private IntPtr eventHook;
    internal event Action? OutlookFocused;
    internal event Action<Destination>? ActivityChanged;
    internal event Action<Destination>? ForegroundAppChanged;
    private readonly WindowEvent onTitleChanged;
    private IntPtr titleHook;
    private Destination titleTarget;
    private bool observeTitles;

    private sealed class Lookup
    {
        internal readonly long Started = Environment.TickCount64;
        internal readonly CancellationTokenSource Stop = new(ReadTimeout);
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal WindowContext() : this(IsCurrent, ReadWindow) { }

    internal WindowContext(Func<Destination, bool> isCurrent, Func<Destination, WindowSnapshot> inspect)
        : this(isCurrent, (target, _) => inspect(target)) { }

    private WindowContext(Func<Destination, bool> isCurrent, Func<Destination, CancellationToken, WindowSnapshot> inspect)
    {
        this.isCurrent = isCurrent;
        this.inspect = inspect;
        onWindowChanged = ForegroundChanged;
        onTitleChanged = TitleChanged;
        expiry = new Timer(_ => Expire());
    }

    // Prefetch once on a focus change. No timer polls other apps while Glide is hidden.
    // If registration fails, capture still runs when the user summons the bar.
    internal void TrackForeground(bool enabled)
    {
        const uint foregroundEvent = 3, skipOwnProcess = 2;
        if (enabled && eventHook == IntPtr.Zero)
            eventHook = SetWinEventHook(foregroundEvent, foregroundEvent, IntPtr.Zero,
                onWindowChanged, 0, 0, skipOwnProcess);
        if (!enabled && eventHook != IntPtr.Zero)
        {
            UnhookWinEvent(eventHook);
            eventHook = IntPtr.Zero;
        }
    }

    private void ForegroundChanged(IntPtr hook, uint kind, IntPtr window, int objectId, int childId, uint thread, uint time)
    {
        if (eventHook != hook || window == IntPtr.Zero || window != Desktop.Foreground()) return;
        var target = Destination.Capture(IntPtr.Zero, default);
        Observe(target);
        ForegroundAppChanged?.Invoke(target);
        if (observeTitles) WatchTitle(target);
        if (target.Name?.ToLowerInvariant() is "olk" or "outlook") OutlookFocused?.Invoke();
    }

    // Listen only to the foreground application's title change notifications.
    // The callback never reads text. A short debounce handles rapid tab changes.
    internal void TrackActivity(bool enabled)
    {
        observeTitles = enabled;
        WatchTitle(enabled ? Destination.Capture(IntPtr.Zero, default) : default);
    }

    private void WatchTitle(Destination target)
    {
        if (titleHook != IntPtr.Zero) UnhookWinEvent(titleHook);
        titleHook = IntPtr.Zero;
        titleTarget = RecentActivity.Supports(target) ? target : default;
        if (titleTarget != default)
        {
            const uint nameChanged = 0x800c, skipOwnProcess = 2;
            titleHook = SetWinEventHook(nameChanged, nameChanged, IntPtr.Zero, onTitleChanged,
                (uint)target.ProcessId, 0, skipOwnProcess);
        }
        ActivityChanged?.Invoke(titleTarget);
    }

    private void TitleChanged(IntPtr hook, uint kind, IntPtr window, int objectId, int childId, uint thread, uint time)
    {
        if (observeTitles && hook == titleHook && window == titleTarget.Window && objectId == 0 &&
            childId == 0 && window == Desktop.Foreground()) ActivityChanged?.Invoke(titleTarget);
    }

    private void Expire()
    {
        lock (sync)
        {
            if (disposed || snapshot == null) return;
            long remaining = capturedAt + Lifetime - Environment.TickCount64;
            if (remaining <= 0) snapshot = null;
            else expiry.Change(remaining, Timeout.Infinite);
        }
    }

    internal void Observe(Destination target)
    {
        lock (sync)
        {
            if (disposed) return;
            if (target.Window == IntPtr.Zero || !isCurrent(target)) target = default;
            SelectTarget(target);
            StartRead();
        }
    }

    private void SelectTarget(Destination target)
    {
        if (target == destination) return;
        AbandonRead();
        destination = target;
        snapshot = null;
    }

    // Native UIA calls can outlast cancellation. One slot is enough in normal use. A
    // second lets a new window respond even while the previous provider is stuck.
    // Beyond that, only the latest destination is remembered. Never queue more jobs.
    private void StartRead()
    {
        Destination target = destination;
        if (disposed || target == default || Fresh() || pending != null || running.Count >= 2 || !running.Add(target))
            return;
        var lookup = new Lookup();
        pending = lookup;
        _ = Task.Run(() => Read(target, lookup));
    }

    private void AbandonRead()
    {
        if (pending == null) return;
        pending.Stop.Cancel();
        pending.Ready.TrySetResult();
        pending = null;
    }

    private bool Fresh() => snapshot != null && Environment.TickCount64 - capturedAt < Lifetime;

    internal WindowSnapshot? Peek(Destination target)
    {
        lock (sync)
            return !disposed && destination == target && Fresh() && isCurrent(target) ? snapshot : null;
    }

    internal async Task<WindowSnapshot> GetAsync(Destination target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Lookup? lookup;
        lock (sync)
        {
            if (disposed || target.Window == IntPtr.Zero || !isCurrent(target))
            {
                // A late request for an inactive window must not evict a newer read.
                if (target == destination) SelectTarget(default);
                return new(target, [], []);
            }
            SelectTarget(target);
            if (Fresh()) return snapshot!;
            StartRead();
            lookup = pending;
        }
        if (lookup != null)
        {
            // All waiters share the original deadline. A hung read can't take another
            // full timeout for every subsequent question about the same window.
            long remaining = lookup.Started + ReadTimeout - Environment.TickCount64;
            if (remaining > 0)
            {
                try { await lookup.Ready.Task.WaitAsync(TimeSpan.FromMilliseconds(remaining), token).ConfigureAwait(false); }
                catch (TimeoutException) { }
            }
        }
        token.ThrowIfCancellationRequested();
        return Peek(target) ?? new WindowSnapshot(target, [], []);
    }

    private void Read(Destination target, Lookup lookup)
    {
        WindowSnapshot? result = null;
        try
        {
            if (!lookup.Stop.IsCancellationRequested && isCurrent(target))
                result = inspect(target, lookup.Stop.Token);
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException or ArgumentException
                                       or InvalidOperationException or ElementNotAvailableException or NotSupportedException
                                       or TimeoutException or InvalidCastException or OperationCanceledException)
        {
            // Windows may destroy controls or deny accessibility access during a query.
        }
        finally
        {
            lock (sync)
            {
                running.Remove(target);
                if (pending == lookup)
                {
                    pending = null;
                    if (result?.Target == target && !lookup.Stop.IsCancellationRequested
                        && Environment.TickCount64 - lookup.Started < ReadTimeout && isCurrent(target))
                    {
                        snapshot = result;
                        capturedAt = lookup.Started;
                        expiry.Change(Lifetime, Timeout.Infinite);
                    }
                }
                else StartRead();
                lookup.Ready.TrySetResult();
                lookup.Stop.Dispose();
            }
        }
    }

    private static bool IsCurrent(Destination target)
    {
        if (target.Window == IntPtr.Zero || target.ProcessId <= 0 || !IsWindowVisible(target.Window)
            || IsIconic(target.Window) || GetWindowThreadProcessId(target.Window, out int owner) == 0
            || owner != target.ProcessId) return false;
        IntPtr foreground = Desktop.Foreground();
        // The command panel can take focus between hotkey capture and the background read.
        return foreground == target.Window || (GetWindowThreadProcessId(foreground, out int active) != 0
            && active == Environment.ProcessId);
    }

    private static readonly Dictionary<ControlType, string> Roles = new()
    {
        [ControlType.Button] = "button", [ControlType.MenuItem] = "menu", [ControlType.Edit] = "field",
        [ControlType.Hyperlink] = "link", [ControlType.TabItem] = "tab"
    };

    private static Condition OfTypes(IEnumerable<ControlType> types) => new OrCondition(types.Select(type =>
        new PropertyCondition(AutomationElement.ControlTypeProperty, type)).ToArray());

    private static Condition Visible(Condition roles) => new AndCondition(roles,
        new PropertyCondition(AutomationElement.IsControlElementProperty, true),
        new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
        new PropertyCondition(AutomationElement.IsPasswordProperty, false));

    private static readonly string[] MattermostIds = ["SidebarChannelNavigatorButton", "newDirectMessageButton",
        "post_textbox", "channelHeaderDropdownButton", "channelHeaderFilesButton"];

    private static Condition ChatControls() => Visible(new OrCondition(MattermostIds.Select(id =>
        new PropertyCondition(AutomationElement.AutomationIdProperty, id)).Append(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink)).ToArray()));

    internal static WindowSnapshot ReadWindow(Destination target, CancellationToken token = default)
    {
        bool mattermost = string.Equals(target.Name, "Mattermost", StringComparison.OrdinalIgnoreCase);
        bool browser = target.Name.ToLowerInvariant() is "chrome" or "msedge" or "brave" or "firefox" or "vivaldi" or "opera";
        var controls = new List<VisibleControl>();
        var contacts = new List<string>();
        var workspace = new WorkspaceMatch();
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var containers = new Queue<AutomationElement>();
        token.ThrowIfCancellationRequested();
        containers.Enqueue(AutomationElement.FromHandle(target.Window));
        // Generic traversal deliberately stops at documents, messages, text, lists and edits.
        // Mattermost exposes its entire app inside a document. Filter its controls by stable
        // sidebar/header IDs before asking for any labels, never reading post contents.
        var branches = Visible(OfTypes([ControlType.Pane, ControlType.Group, ControlType.Window,
            ControlType.ToolBar, ControlType.MenuBar, ControlType.Menu, ControlType.Tab, ControlType.Custom]));
        var leaves = mattermost ? ChatControls() :
            Visible(OfTypes(Roles.Keys.Where(type => !browser || type != ControlType.TabItem)));
        var properties = new CacheRequest();
        properties.Add(AutomationElement.ControlTypeProperty);
        properties.Add(AutomationElement.BoundingRectangleProperty);
        if (mattermost) properties.Add(AutomationElement.AutomationIdProperty);
        else
        {
            properties.AutomationElementMode = AutomationElementMode.None;
            properties.Add(AutomationElement.NameProperty);
            properties.Add(SelectionItemPattern.IsSelectedProperty);
        }
        long deadline = Environment.TickCount64 + 400;
        int remaining = 64;
        while (remaining-- > 0 && containers.TryDequeue(out AutomationElement? container))
        {
            token.ThrowIfCancellationRequested();
            if (Environment.TickCount64 >= deadline || controls.Count == 48) break;
            AutomationElementCollection matches;
            using (properties.Activate())
                matches = container.FindAll(mattermost ? TreeScope.Descendants : TreeScope.Children, leaves);
            foreach (AutomationElement element in matches)
            {
                token.ThrowIfCancellationRequested();
                if (Environment.TickCount64 >= deadline)
                {
                    workspace.Incomplete();
                    break;
                }
                if (!mattermost && controls.Count == 48) break;
                var bounds = element.Cached.BoundingRectangle;
                if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0) continue;
                if (!Roles.TryGetValue(element.Cached.ControlType, out string? role)) continue;
                bool contact = false;
                if (mattermost)
                {
                    string id = element.Cached.AutomationId;
                    if (role == "link")
                    {
                        if (!id.StartsWith("sidebarItem_", StringComparison.Ordinal)) continue;
                        // Derive the server/team from DM links only. Discard the full URL and
                        // keep checking agreement even when the list of labels is full.
                        contact = workspace.Observe(element.GetCurrentPropertyValue(ValuePattern.ValueProperty) as string);
                        // A long channel list can precede the entire direct message section.
                        if (!contact && controls.Count >= 24) continue;
                    }
                    else if (!MattermostIds.Contains(id)) continue;
                    if (controls.Count == 48) continue;
                }
                token.ThrowIfCancellationRequested();
                string label = (mattermost ? element.Current.Name : element.Cached.Name).Trim();
                if (!SafeLabel(label) || !known.Add(role + "\n" + label)) continue;
                bool selected = role == "tab" && !mattermost &&
                    element.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty) is true;
                controls.Add(new(label, role, selected));
                if (contact && label.Any(char.IsLetterOrDigit)
                    && label.All(character => char.IsLetterOrDigit(character) || " ._-’'".Contains(character)))
                    contacts.Add(label);
            }
            token.ThrowIfCancellationRequested();
            if (mattermost || controls.Count == 48 || Environment.TickCount64 >= deadline) break;
            foreach (AutomationElement child in container.FindAll(TreeScope.Children, branches))
            {
                if (containers.Count >= remaining) break;
                containers.Enqueue(child);
            }
        }
        return new(target, controls.ToArray(), contacts.ToArray()) { Workspace = workspace.Identity };
    }

    private static readonly Regex DirectRoute = new(
        @"\A(https://(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\.)*[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?" +
        @"/[a-z0-9][a-z0-9_-]{0,63})/messages/@[a-z0-9][a-z0-9._-]{0,63}\z");

    internal static bool DirectMessage(string value) => value.Length <= 2048 && DirectRoute.IsMatch(value);

    internal sealed class WorkspaceMatch
    {
        private bool incomplete;
        private string? workspace;
        internal string? Identity => incomplete ? null : workspace;
        internal void Incomplete() => incomplete = true;

        internal bool Observe(string? value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 2048)
            {
                Incomplete();
                return false;
            }
            var match = DirectRoute.Match(value);
            if (!match.Success)
            {
                if (value.Contains("/messages/", StringComparison.OrdinalIgnoreCase)) Incomplete();
                return false;
            }
            string candidate = match.Groups[1].Value.ToLowerInvariant();
            workspace ??= candidate;
            if (candidate != workspace) Incomplete();
            return true;
        }
    }

    internal static bool SafeLabel(string label) => label.Length is > 0 and <= 64 && !label.Any(char.IsControl)
        && !label.Contains("://") && !label.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
        && !label.Any(character => char.GetUnicodeCategory(character) == System.Globalization.UnicodeCategory.Format)
        && label.IndexOfAny(['@', '\\', '\u2028', '\u2029']) < 0;

    public void Dispose()
    {
        TrackActivity(false);
        TrackForeground(false);
        lock (sync)
        {
            disposed = true;
            AbandonRead();
            snapshot = null;
            destination = default;
            expiry.Dispose();
        }
    }

    private delegate void WindowEvent(IntPtr hook, uint kind, IntPtr window, int objectId, int childId, uint thread, uint time);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module,
        WindowEvent callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
}
