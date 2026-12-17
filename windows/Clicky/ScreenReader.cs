using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;
using Condition = System.Windows.Automation.Condition;

namespace Clicky;

// Runtime IDs and rectangles are local execution evidence, never part of a provider prompt.
internal sealed record ScreenNode(string Label, string Role, string RuntimeId, Rect Bounds, string State, string? Operation);

internal static class ScreenReader
{
    private const string NewMessage = "newDirectMessageButton";
    private const string Modal = "moreDmModal";
    private const string People = "Search for people";
    private static readonly Regex SearchId = new(@"\Areact-select-[0-9]{1,6}-input\z");
    private static readonly Regex Sensitive = new(
        @"\b(?:account|address|password|passcode|token|secret|credential|api key|credit card|e-?mail|konto|passord)\b|\d{5}|[a-z0-9]{24}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static Task<ScreenNode[]> ReadAsync(Destination target, CancellationToken token) =>
        Desktop.ReadAsync(target.Window, current =>
        {
            RequireTarget(target, current);
            var root = AutomationElement.FromHandle(target.Window);
            ScreenNode[] nodes;
            if (target.Name.Equals("Mattermost", StringComparison.OrdinalIgnoreCase))
            {
                RequireImage(target.ProcessId);
                nodes = InspectMattermost(root, RequireImage, current);
            }
            else nodes = Inspect(target, root, current);
            RequireTarget(target, current);
            return nodes;
        }, token);

    private static void RequireTarget(Destination target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (target.Window == IntPtr.Zero || target.ProcessId <= 0 || Desktop.Minimized(target.Window) ||
            !IsWindowVisible(target.Window) || !IsWindowEnabled(target.Window) ||
            Destination.Capture(IntPtr.Zero, default) != target)
            throw new InvalidOperationException("The active window changed. I stopped there.");
    }

    private static CacheRequest Properties()
    {
        var cache = new CacheRequest();
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.ProcessIdProperty);
        cache.Add(AutomationElement.IsEnabledProperty);
        cache.Add(AutomationElement.HasKeyboardFocusProperty);
        cache.Add(AutomationElement.RuntimeIdProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        return cache;
    }

    private static readonly Condition Visible = new AndCondition(
        new PropertyCondition(AutomationElement.IsControlElementProperty, true),
        new PropertyCondition(AutomationElement.IsPasswordProperty, false),
        new PropertyCondition(AutomationElement.IsOffscreenProperty, false));

    private static ScreenNode? Node(AutomationElement item, string label, string role, string state, string? operation)
    {
        Rect bounds = item.Cached.BoundingRectangle;
        if (!item.Cached.IsEnabled || bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0 ||
            !double.IsFinite(bounds.Left + bounds.Top + bounds.Right + bounds.Bottom) ||
            item.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty, true) is not int[] { Length: > 0 and <= 64 } id)
            return null;
        string runtimeId = string.Join('.', id.Select(n => n.ToString(CultureInfo.InvariantCulture)));
        return new(label, role, runtimeId, bounds, state, operation);
    }

    // Only read control names at the edge of the chrome tree. Never descend through
    // documents, chat histories, lists or editors. Never request a control's Value.
    internal static ScreenNode[] Inspect(Destination target, AutomationElement root, CancellationToken token)
    {
        bool privateTabs = BrowserEvidence.IsBrowser(target) || target.Name.ToLowerInvariant() is
            "notepad" or "explorer" or "winword" or "excel" or "powerpnt" or "code" or "devenv" or "acrord32";
        var candidates = new List<ScreenNode>();
        var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var containers = new Queue<AutomationElement>();
        containers.Enqueue(root);
        var visible = new AndCondition(Visible, new PropertyCondition(AutomationElement.ProcessIdProperty, target.ProcessId));
        var cache = Properties();
        cache.Add(AutomationElement.IsKeyboardFocusableProperty);
        cache.Add(SelectionItemPattern.IsSelectedProperty);
        cache.Add(ExpandCollapsePattern.ExpandCollapseStateProperty);
        int remaining = 384;
        using var scope = cache.Activate();
        while (containers.TryDequeue(out var parent))
        {
            token.ThrowIfCancellationRequested();
            foreach (AutomationElement item in parent.FindAll(TreeScope.Children, visible))
            {
                token.ThrowIfCancellationRequested();
                if (--remaining < 0) throw new InvalidOperationException("Too many controls to verify in this window.");
                var type = item.Cached.ControlType;
                bool tree = type == ControlType.TreeItem;
                bool toolbar = type == ControlType.ToolBar;
                if (type == ControlType.Pane || type == ControlType.Group || type == ControlType.Custom ||
                    type == ControlType.MenuBar || type == ControlType.Menu || toolbar || type == ControlType.MenuItem ||
                    !privateTabs && (type == ControlType.Tab || type == ControlType.Tree || tree ||
                        type == ControlType.TabItem && item.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty, true) is true))
                    containers.Enqueue(item);
                if (type != ControlType.Button && type != ControlType.Edit && type != ControlType.MenuItem && !toolbar &&
                    (privateTabs || type != ControlType.TabItem && !tree)) continue;

                string label = item.Current.Name;
                if (!SafeName(label)) continue;
                if (!labels.Add(label)) ambiguous.Add(label);
                var node = Classify(item, label, type);
                if (node != null) candidates.Add(node);
            }
        }
        if (candidates.Select(n => n.RuntimeId).Distinct().Count() != candidates.Count)
            throw new InvalidOperationException("I couldn’t distinguish these controls.");
        return candidates.Where(n => !ambiguous.Contains(n.Label)).ToArray();
    }

    internal static bool SafeName(string label) =>
        WindowContext.SafeLabel(label) && label.Trim() == label && label.Any(char.IsLetter) &&
        label.All(c => char.IsLetterOrDigit(c) || " -’'&+()".Contains(c)) && !Sensitive.IsMatch(label);

    private static ScreenNode? Classify(AutomationElement item, string label, ControlType type)
    {
        if (type == ControlType.Edit)
        {
            if (!item.Cached.IsKeyboardFocusable) return null;
            bool focused = item.Cached.HasKeyboardFocus;
            return Node(item, label, "field", focused ? "focused" : "ready", focused ? null : "focus");
        }
        if (type == ControlType.TabItem)
        {
            if (item.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty, true) is not bool selected) return null;
            return Node(item, label, "tab", selected ? "selected" : "ready", selected ? null : "select");
        }

        string role = type == ControlType.Button ? "button" : type == ControlType.TreeItem ? "tree" :
            type == ControlType.ToolBar ? "toolbar" : "menu";
        return item.GetCachedPropertyValue(ExpandCollapsePattern.ExpandCollapseStateProperty, true) switch
        {
            ExpandCollapseState.Collapsed => Node(item, label, role, "collapsed", "expand"),
            ExpandCollapseState.Expanded => Node(item, label, role, "expanded", "collapse"),
            _ when type == ControlType.Button => Node(item, label, role, "ready", "point"),
            _ => null
        };
    }

    // Electron exposes the UI and the conversation in one document. Match chrome
    // IDs first and only emit canonical names. Never read sidebar or post labels.
    internal static ScreenNode[] InspectMattermost(AutomationElement root, Action<int> verifyImage, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var cache = Properties();
        cache.Add(AutomationElement.AutomationIdProperty);
        string[] ids = [Modal, NewMessage, "SidebarChannelNavigatorButton", "channelHeaderDropdownButton", "channelHeaderFilesButton"];
        var controls = new OrCondition(ids.Select(id =>
            new PropertyCondition(AutomationElement.AutomationIdProperty, id)).ToArray());
        using var scope = cache.Activate();
        var matches = root.FindAll(TreeScope.Descendants, new AndCondition(Visible, controls));
        token.ThrowIfCancellationRequested();
        var items = new Dictionary<string, AutomationElement>();
        foreach (AutomationElement item in matches)
        {
            if (!items.TryAdd(item.Cached.AutomationId, item))
                throw new InvalidOperationException("More than one Mattermost control matched.");
            verifyImage(item.Cached.ProcessId);
        }
        if (items.TryGetValue(Modal, out var modal))
        {
            if (!modal.Cached.IsEnabled || modal.Cached.ControlType != ControlType.Window ||
                modal.Current.Name != "Direct Messages") return [];
            var inputs = modal.FindAll(TreeScope.Descendants, new AndCondition(Visible,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox)));
            token.ThrowIfCancellationRequested();
            if (inputs.Count != 1) return [];
            var input = inputs[0];
            if (input.Cached.ProcessId != modal.Cached.ProcessId || !SearchId.IsMatch(input.Cached.AutomationId) ||
                input.Current.Name != People) return [];
            var node = Node(input, People, "people", input.Cached.HasKeyboardFocus ? "focused" : "ready",
                input.Cached.HasKeyboardFocus ? null : "people_focus");
            return node == null ? [] : [node];
        }
        var results = new List<ScreenNode>();
        foreach (var (id, item) in items)
        {
            token.ThrowIfCancellationRequested();
            if (item.Cached.ControlType != ControlType.Button) continue;
            string? label = id switch
            {
                NewMessage when item.Current.Name == "Write a direct message" => "Write a direct message",
                "SidebarChannelNavigatorButton" => "Find channels",
                "channelHeaderDropdownButton" => "Channel menu",
                "channelHeaderFilesButton" => "Channel files",
                _ => null
            };
            if (label != null && Node(item, label, "button", "ready", id == NewMessage ? "picker" : "point") is { } node)
                results.Add(node);
        }
        return results.ToArray();
    }

    private static void RequireImage(int pid)
    {
        using var process = OpenProcess(0x1000, false, pid);
        var path = new StringBuilder(512);
        int size = path.Capacity;
        if (process.IsInvalid || !QueryFullProcessImageNameW(process, 0, path, ref size) ||
            !path.ToString().Equals(@"C:\Program Files\Mattermost\Mattermost.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("I couldn’t verify the Mattermost desktop app.");
    }

    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder image, ref int size);
}
