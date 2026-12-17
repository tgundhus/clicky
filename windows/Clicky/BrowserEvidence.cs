using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace Clicky;

// Only the domain is readable, for an explicit handoff. Keep no URL, tab titles, history or page text.
internal sealed record BrowserState(Destination Target, string[]? Tabs = null, int Selected = -1,
    double? Scroll = null, int? Zoom = null)
{
    private sealed record Location(string Host, string? Path, string? Query, string? Fragment, string Scheme)
    {
        private static readonly Regex Domain = new(
            @"\A(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}\z", RegexOptions.CultureInvariant);

        internal static Location? Parse(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 4096 ||
                value.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch) || ch is '\\' or '@')) return null;
            bool explicitScheme = value.Contains("://", StringComparison.Ordinal);
            if (!Uri.TryCreate(explicitScheme ? value : "https://" + value, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https") || !uri.IsDefaultPort || uri.UserInfo != "" ||
                uri.HostNameType != UriHostNameType.Dns || uri.Host.Length > 253 || !Domain.IsMatch(uri.Host) ||
                uri.Host.Split('.')[^1] is "local" or "localhost" or "lan" or "internal" or "home" or "arpa")
                return null;
            return new(uri.Host, uri.AbsolutePath == "/" ? null : Hash(uri.AbsolutePath),
                Hash(uri.Query), Hash(uri.Fragment), explicitScheme ? uri.Scheme : "");
        }

        private static string? Hash(string value) => value == "" ? null :
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        internal bool SamePage(Location other) => Host == other.Host && Path == other.Path &&
            Query == other.Query && Fragment == other.Fragment;
    }

    private Location? Page { get; init; }
    internal string? DocumentId { get; init; }
    internal string? Host => BrowserEvidence.IsBrowser(Target) ? Page?.Host : null;
    internal bool HasAddress => Host != null;
    internal BrowserState WithAddress(string? address) => this with { Page = Location.Parse(address) };

    internal bool Shows(string site)
    {
        if (Page == null || Location.Parse(site) is not { } requested || !BrowserEvidence.IsBrowser(Target))
            return false;
        return Page.Host == requested.Host &&
            (Page.Scheme == "" || requested.Scheme == "" || Page.Scheme == requested.Scheme) &&
            (requested.Path == null || Page.Path == requested.Path) &&
            (requested.Query == null || Page.Query == requested.Query) &&
            (requested.Fragment == null || Page.Fragment == requested.Fragment);
    }

    internal static bool IsDomain(string label) => Location.Parse(label)?.Host == label;
    internal bool SameView(BrowserState other) => Target == other.Target &&
        KnownTabs == other.KnownTabs && (!KnownTabs || Selected == other.Selected && Tabs!.SequenceEqual(other.Tabs!)) &&
        Page == other.Page && DocumentId == other.DocumentId;
    internal bool KnownTabs => Tabs is { Length: > 0 } && Selected >= 0 && Selected < Tabs.Length &&
        Tabs.All(id => !string.IsNullOrEmpty(id)) && Tabs.Distinct().Count() == Tabs.Length;

    internal bool CanVerify(string action) => BrowserEvidence.IsBrowser(Target) && action switch
    {
        "next_tab" or "previous_tab" => KnownTabs && Tabs!.Length > 1,
        "new_tab" => KnownTabs,
        "back" or "forward" => KnownTabs && Page != null,
        "scroll_down" => Page != null && Scroll is >= 0 and < 100,
        "scroll_up" => Page != null && Scroll is > 0 and <= 100,
        "zoom_in" or "zoom_out" => Page != null && Zoom is > 0 and <= 1000,
        _ => false
    };

    internal bool ChangedAsExpected(string action, BrowserState after)
    {
        if (Target != after.Target || !CanVerify(action)) return false;
        if (action == "new_tab")
            return after.KnownTabs && after.Tabs!.Length == Tabs!.Length + 1 &&
                !Tabs.Contains(after.Tabs[after.Selected]) &&
                Tabs.SequenceEqual(after.Tabs.Where((_, i) => i != after.Selected));
        if (action is "next_tab" or "previous_tab")
        {
            int direction = action == "next_tab" ? 1 : -1;
            return after.KnownTabs && Tabs!.SequenceEqual(after.Tabs!) &&
                (Selected + direction + Tabs!.Length) % Tabs.Length == after.Selected;
        }
        if (Page == null || after.Page == null) return false;
        if (KnownTabs && (!after.KnownTabs || Selected != after.Selected || !Tabs!.SequenceEqual(after.Tabs!))) return false;
        if (action is "back" or "forward") return !Page.SamePage(after.Page);
        if (!Page.SamePage(after.Page)) return false;
        return action switch
        {
            "scroll_down" => after.Scroll > Scroll && after.Scroll <= 100,
            "scroll_up" => after.Scroll < Scroll && after.Scroll >= 0,
            "zoom_in" => after.Zoom > Zoom && after.Zoom <= 1000,
            "zoom_out" => after.Zoom < Zoom && after.Zoom > 0,
            _ => false
        };
    }
}

internal static class BrowserEvidence
{
    internal static bool IsBrowser(Destination target) => target.Window != IntPtr.Zero && target.ProcessId > 0 &&
        target.Name?.ToLowerInvariant() is "chrome" or "msedge" or "brave" or "firefox" or "vivaldi" or "opera";

    internal static Task<BrowserState> ReadAsync(Destination target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsBrowser(target)) throw new InvalidOperationException("Select a supported browser.");
        // Desktop bounds both the caller's wait and outstanding native workers, including hung UIA providers.
        return Desktop.ReadAsync(target.Window, current =>
        {
            RequireBrowser(target, current);
            BrowserState result = Inspect(target, AutomationElement.FromHandle(target.Window), current);
            RequireBrowser(target, current);
            return result;
        }, token);
    }

    private static void RequireBrowser(Destination target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string expected = target.Name.Equals("firefox", StringComparison.OrdinalIgnoreCase)
            ? "MozillaWindowClass" : "Chrome_WidgetWin_1";
        var name = new StringBuilder(64);
        if (Destination.Capture(IntPtr.Zero, default) != target || Desktop.Minimized(target.Window) ||
            !IsWindowEnabled(target.Window) || !IsWindowVisible(target.Window) ||
            GetClassName(target.Window, name, name.Capacity) == 0 || name.ToString() != expected)
            throw new InvalidOperationException("The browser window changed.");
    }

    private static readonly Regex Percentage = new(@"(?<![\d.,])(\d{1,4})\s*%", RegexOptions.CultureInvariant);

    internal static BrowserState Inspect(Destination target, AutomationElement root, CancellationToken token)
    {
        var queue = new Queue<(AutomationElement Element, bool Toolbar, AutomationElement? Strip, bool Renderer)>();
        queue.Enqueue((root, false, null, false));
        var tabs = new List<string>();
        AutomationElement? owner = null;
        int selected = -1, documents = 0, addresses = 0, zoomControls = 0;
        bool invalidTabs = false;
        AutomationElement? address = null;
        string? documentId = null;
        double? scroll = null;
        int? zoom = null;
        var properties = new CacheRequest();
        properties.Add(AutomationElement.ControlTypeProperty);
        properties.Add(AutomationElement.IsOffscreenProperty);
        properties.Add(AutomationElement.IsPasswordProperty);
        properties.Add(AutomationElement.ProcessIdProperty);
        properties.Add(AutomationElement.BoundingRectangleProperty);
        properties.Add(AutomationElement.RuntimeIdProperty);
        properties.Add(SelectionItemPattern.IsSelectedProperty);

        int budget = 384;
        while (queue.TryDequeue(out var branch))
        {
            token.ThrowIfCancellationRequested();
            AutomationElementCollection children;
            using (properties.Activate())
                children = branch.Element.FindAll(TreeScope.Children, Condition.TrueCondition);
            foreach (AutomationElement child in children)
            {
                token.ThrowIfCancellationRequested();
                if (--budget < 0) return new(target); // An incomplete tab strip could imply a false wraparound.
                var info = child.Cached;
                var role = info.ControlType;
                if (info.IsPassword) continue;
                bool renderer = branch.Renderer || info.ProcessId != target.ProcessId;
                if (!renderer && role == ControlType.TabItem && branch.Strip != null)
                {
                    // Edge wraps its actual tab list in another Tab container. Only
                    // count the nearest owner of real items, and reject competing lists.
                    owner ??= branch.Strip;
                    if (!ReferenceEquals(owner, branch.Strip)) invalidTabs = true;
                    if (child.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty, true) is not bool active ||
                        child.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty, true) is not int[] { Length: > 0 } id)
                    {
                        invalidTabs = true;
                        continue;
                    }
                    if (active)
                    {
                        if (selected != -1 || info.IsOffscreen) invalidTabs = true;
                        selected = tabs.Count;
                    }
                    tabs.Add(string.Join('.', id));
                    continue;
                }
                if (info.IsOffscreen) continue;
                if (role == ControlType.Document)
                {
                    // Only the outer scroll position. Never walk a site's accessibility tree.
                    if (info.BoundingRectangle.IsEmpty || info.BoundingRectangle.Height <= 0) continue;
                    documents++;
                    if (child.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty, true) is int[] { Length: > 0 } doc)
                        documentId = string.Join('.', doc);
                    if (child.GetCurrentPropertyValue(ScrollPattern.VerticalScrollPercentProperty, true) is double value &&
                        value is >= 0 and <= 100) scroll = value;
                    continue;
                }
                // Chromium can host the outer document in a separate renderer process. Once
                // across that boundary, only walk containers to the document, never back to chrome.
                if (renderer)
                {
                    if (role == ControlType.Pane || role == ControlType.Group || role == ControlType.Custom)
                        queue.Enqueue((child, false, null, true));
                    continue;
                }
                if (branch.Toolbar && (role == ControlType.Edit || role == ControlType.ComboBox) &&
                    IsAddress(child) && child.Current.IsEnabled && !info.BoundingRectangle.IsEmpty &&
                    info.BoundingRectangle.Width > 0 &&
                    child.GetCurrentPropertyValue(AutomationElement.IsValuePatternAvailableProperty) is true)
                {
                    addresses++;
                    address = child;
                    continue;
                }
                if (branch.Toolbar && role == ControlType.Button &&
                    child.Current.AutomationId is "urlbar-zoom-button" or "zoom-button" or "ZoomButton")
                {
                    zoomControls++;
                    Match match = Percentage.Match(child.Current.Name);
                    if (match.Success && int.TryParse(match.Groups[1].Value, out int value)) zoom = value;
                    continue;
                }
                if (role == ControlType.Pane || role == ControlType.Group || role == ControlType.Custom ||
                    role == ControlType.ToolBar || role == ControlType.Tab || role == ControlType.ComboBox)
                    queue.Enqueue((child, branch.Toolbar || role == ControlType.ToolBar,
                        role == ControlType.Tab ? child : branch.Strip, false));
            }
        }

        var state = new BrowserState(target, !invalidTabs && owner != null ? tabs.ToArray() : null, selected,
            documents == 1 ? scroll : null, zoomControls == 1 ? zoom : null)
            { DocumentId = documents == 1 ? documentId : null };
        if (addresses != 1 || documents != 1 || address == null) return state;
        token.ThrowIfCancellationRequested();
        if (address.Current.IsPassword || address.Current.HasKeyboardFocus || address.Current.IsOffscreen)
            return state;
        string? location = address.GetCurrentPropertyValue(ValuePattern.ValueProperty, true) as string;
        return address.Current.HasKeyboardFocus ? state : state.WithAddress(location);
    }

    // A field named by a page, a toolbar search box, or a partially typed address cannot prove navigation.
    private static bool IsAddress(AutomationElement edit) =>
        edit.Current.ClassName is "OmniboxViewViews" or "OmniboxView" ||
        edit.Current.AutomationId is "urlbar-input" or "addressEditBox" or "address-bar" ||
        edit.Current.Name is "Address and search bar" or "Search or enter web address" or
            "Adresse- og søkefelt" or "Adresse- og søkelinje";

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int length);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
}
