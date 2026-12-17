using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;

namespace Clicky;

// A foreground observation is a spelling and ranking hint, never an execution target.
// Discard account, title and URL data before returning to the timer.
internal sealed record RecentActivity(string App, string Scope, string Name)
{
    private static readonly Regex Person = new(@"\A\p{L}[\p{L}\p{M}'’-]*(?: \p{L}[\p{L}\p{M}'’-]*){1,5}\z");
    private static readonly Regex Private = new(@"incognito|inkognito|private|privat|guest|gjest|tor window",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NormalProfile = new(
        @"\A(?:profile|profil|personal|personlig|work|arbeid|job|jobb|profile settings|profilinnstillinger)(?:\b|:)|\((?:profile|profil)\)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SlackTitle = new(
        @"\A(?<person>[^|]+) \(DM\)(?<sep> [-–|] )(?<workspace>[^|]+)\k<sep>Slack\z");

    internal static bool IsPrivateWindow(ReadOnlySpan<char> title) => Private.IsMatch(title);

    internal static bool Supports(Destination target) => target.Window != IntPtr.Zero && target.ProcessId > 0 &&
        target.Name?.ToLowerInvariant() is "ms-teams" or "slack" or "mattermost" or "chrome" or "msedge" or "brave";

    internal static async Task<RecentActivity?> ReadAsync(Destination target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Supports(target) || Desktop.Foreground() != target.Window) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(500);
        try
        {
            return await Desktop.ReadAsync<RecentActivity?>(target.Window, current =>
            {
                bool Active() => !current.IsCancellationRequested && Destination.Capture(IntPtr.Zero, default) == target &&
                    !Desktop.Minimized(target.Window) && IsWindowVisible(target.Window) && IsWindowEnabled(target.Window);
                string app = target.Name.ToLowerInvariant();
                if (!Active() || !KnownProcess(app, target.ProcessId)) return null;
                var root = AutomationElement.FromHandle(target.Window);
                string title = root.Current.Name;
                if (root.Current.ProcessId != target.ProcessId || title.Length is 0 or > 512 || !Active()) return null;
                var result = app switch
                {
                    "ms-teams" => Teams(target, root, title, current),
                    "slack" => Slack(title),
                    "mattermost" => Mattermost(target, root, current),
                    _ => Browser(target, root, title, current)
                };
                return result != null && Active() && root.Current.Name == title && Active() ? result : null;
            }, deadline.Token, background: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (InvalidOperationException) { return null; } // Commands, busy apps and stale elements take precedence.
    }

    private static bool KnownProcess(string app, int pid)
    {
        using var process = OpenProcess(0x1000, false, pid);
        if (process.IsInvalid) return false;
        var buffer = new StringBuilder(4096);
        int length = buffer.Capacity;
        if (app == "ms-teams")
            return GetApplicationUserModelId(process, ref length, buffer) == 0 &&
                buffer.ToString() == "MSTeams_8wekyb3d8bbwe!MSTeams";
        if (!QueryFullProcessImageNameW(process, 0, buffer, ref length)) return false;
        string image = buffer.ToString();
        string relative = app switch
        {
            "chrome" => @"Google\Chrome\Application\chrome.exe",
            "msedge" => @"Microsoft\Edge\Application\msedge.exe",
            "brave" => @"BraveSoftware\Brave-Browser\Application\brave.exe",
            "mattermost" => @"Mattermost\Mattermost.exe",
            "slack" => @"slack\slack.exe",
            _ => ""
        };
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] roots = [Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), local];
        if (roots.Any(root => root.Length > 0 && image.Equals(Path.Combine(root, relative), StringComparison.OrdinalIgnoreCase)))
            return true;
        return app == "slack" && local.Length > 0 && Regex.IsMatch(image, @"\A" +
            Regex.Escape(Path.Combine(local, "slack")) + @"\\app-\d+(?:\.\d+){1,4}\\slack\.exe\z",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    }

    private static RecentActivity? Contact(string app, string workspace, string person) =>
        workspace.Length is > 0 and <= 325 && workspace == workspace.Trim() && !workspace.Any(char.IsControl) &&
        person.Length <= 64 && Person.IsMatch(person)
            ? new(app, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(workspace))), person) : null;

    internal static RecentActivity? Slack(string title)
    {
        if (title.Length > 300) return null;
        var match = SlackTitle.Match(title);
        return match.Success ? Contact("slack", match.Groups["workspace"].Value, match.Groups["person"].Value) : null;
    }

    private static AndCondition Visible(Condition filter) => new(filter,
        new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
        new PropertyCondition(AutomationElement.IsPasswordProperty, false),
        new PropertyCondition(AutomationElement.IsEnabledProperty, true));

    private static Condition Id(string id) => new PropertyCondition(AutomationElement.AutomationIdProperty, id);
    private static Condition Role(ControlType type) => new PropertyCondition(AutomationElement.ControlTypeProperty, type);

    private static RecentActivity? Teams(Destination target, AutomationElement root, string title, CancellationToken token)
    {
        if (title.Split(" | ") is not ["Chat", var person, var org, var account, "Microsoft Teams"] ||
            !Person.IsMatch(person) || string.IsNullOrWhiteSpace(org) || string.IsNullOrWhiteSpace(account)) return null;
        var properties = new CacheRequest();
        properties.Add(AutomationElement.ProcessIdProperty);
        properties.Add(AutomationElement.BoundingRectangleProperty);
        properties.Add(AutomationElement.AutomationIdProperty);
        properties.Add(AutomationElement.ControlTypeProperty);
        properties.Add(SelectionItemPattern.IsSelectedProperty);
        AutomationElement[] items;
        using (properties.Activate())
            items = root.FindAll(TreeScope.Descendants, Visible(new OrCondition(
                Id("com.microsoft.chattabs.chat"), Role(ControlType.ListItem)))).Cast<AutomationElement>().ToArray();
        token.ThrowIfCancellationRequested();
        if (items.Length > 256 || items.Where(e => e.Cached.ControlType == ControlType.TabItem &&
            e.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty, true) is true).ToArray() is not [var tab]) return null;
        // Only request names beside the chat tab and in the chat sidebar. Message
        // list items below the header can also use generated Fluent UI IDs.
        var bounds = tab.Cached.BoundingRectangle;
        if (bounds.IsEmpty || Desktop.Foreground() != target.Window) return null;
        var headers = items.Where(e => e.Cached.ProcessId == tab.Cached.ProcessId && e.Cached.ControlType == ControlType.ListItem &&
            e.Cached.BoundingRectangle.Top < bounds.Bottom && e.Cached.BoundingRectangle.Bottom > bounds.Top &&
            e.Cached.AutomationId.StartsWith("listItemr", StringComparison.Ordinal)).Select(e => e.Current.Name)
            .Where(name => name.StartsWith(person + " ", StringComparison.Ordinal)).ToArray();
        token.ThrowIfCancellationRequested();
        if (headers is not [var header] || Desktop.Foreground() != target.Window) return null;
        var rows = TeamsChat.ReadRows(root, token, filter:
            new PropertyCondition(AutomationElement.ProcessIdProperty, tab.Cached.ProcessId));
        return TeamsSidebar(title, header, items.Length, rows);
    }

    internal static RecentActivity? TeamsSidebar(string title, string header, int controls, (string Id, string Label)[] rows) =>
        controls + rows.Length > 256 ? null : Teams(title, header, rows
            .Where(row => row.Id.StartsWith("menur", StringComparison.Ordinal)).Select(row => row.Label).ToArray());

    internal static RecentActivity? Teams(string title, string header, string[] rows)
    {
        if (title.Split(" | ") is not ["Chat", var person, var org, var account, "Microsoft Teams"] ||
            string.IsNullOrWhiteSpace(org) || string.IsNullOrWhiteSpace(account) ||
            TeamsChat.ResolveName(title, person, rows) != person || !header.StartsWith(person + " ", StringComparison.Ordinal) ||
            !rows.Any(row => row == "Chat " + header || row == "Chat " + header + " Utkast" || row == "Chat " + header + " Draft"))
            return null;
        string status = header[(person.Length + 1)..];
        return status is "Borte" or "Tilgjengelig" or "Opptatt" or "Ikke forstyrr" or "Frakoblet" or "I et møte" or
            "I en samtale" or "Straks tilbake" or "Away" or "Available" or "Busy" or "Do not disturb" or "Offline" or
            "In a meeting" or "In a call" or "Be right back" ? Contact("teams", org + " | " + account, person) : null;
    }

    private static RecentActivity? Mattermost(Destination target, AutomationElement root, CancellationToken token)
    {
        var controls = root.FindAll(TreeScope.Descendants, Visible(new OrCondition(
            Id("moreDmModal"), Id("channelHeaderDropdownButton"), Id("post_textbox")))).Cast<AutomationElement>().ToArray();
        if (controls.Length != 2 || controls.Where(e => e.Current.ControlType == ControlType.Button &&
            e.Current.AutomationId == "channelHeaderDropdownButton").ToArray() is not [var header] ||
            controls.Where(e => e.Current.ControlType == ControlType.Edit && e.Current.AutomationId == "post_textbox")
                .ToArray() is not [var editor]) return null;
        token.ThrowIfCancellationRequested();
        const string suffix = " channel menu";
        var label = header.Current.Name;
        if (!label.EndsWith(suffix, StringComparison.Ordinal)) return null;
        string name = label[..^suffix.Length];
        if (!Person.IsMatch(name) || header.Current.ProcessId != editor.Current.ProcessId) return null;
        var links = root.FindAll(TreeScope.Descendants, Visible(new AndCondition(Role(ControlType.Hyperlink),
            new PropertyCondition(AutomationElement.NameProperty, name),
            new PropertyCondition(AutomationElement.ProcessIdProperty, editor.Current.ProcessId))));
        token.ThrowIfCancellationRequested();
        if (Desktop.Foreground() != target.Window || links.Count != 1 ||
            !links[0].Current.AutomationId.StartsWith("sidebarItem_", StringComparison.Ordinal))
            return null;
        string prompt = editor.Current.Name;
        return Mattermost(name, prompt.Length == 0 ? editor.Current.HelpText : prompt,
            links[0].GetCurrentPropertyValue(ValuePattern.ValueProperty, true) as string);
    }

    internal static RecentActivity? Mattermost(string person, string prompt, string? route)
    {
        if (route == null || !WindowContext.DirectMessage(route)) return null;
        int separator = route.IndexOf("/messages/", StringComparison.Ordinal);
        if (separator < 0 || (prompt != "Write to " + person && prompt != "Write to " + route[(separator + 10)..])) return null;
        return Contact("mattermost", route[..separator].ToLowerInvariant(), person);
    }

    internal static RecentActivity? Website(string title, string profile, string address)
    {
        if (Private.IsMatch(title) || Private.IsMatch(profile) || !NormalProfile.IsMatch(profile) ||
            !address.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || address.Length > 4096 ||
            address.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '\\' or '@') ||
            !Uri.TryCreate(address, UriKind.Absolute, out var url) || !url.IsDefaultPort || url.UserInfo != "" ||
            !BrowserState.IsDomain(url.Host)) return null;
        return new("web", "", url.Host);
    }

    private static RecentActivity? Browser(Destination target, AutomationElement root, string title, CancellationToken token)
    {
        if (root.Current.ClassName != "Chrome_WidgetWin_1" || Private.IsMatch(title)) return null;
        AutomationElement? address = null;
        string? profile = null;
        var queue = new Queue<(AutomationElement Node, bool Toolbar)>();
        queue.Enqueue((root, false));
        int remaining = 192;
        var visible = Visible(new PropertyCondition(AutomationElement.ProcessIdProperty, target.ProcessId));
        var properties = new CacheRequest();
        properties.Add(AutomationElement.ControlTypeProperty);
        properties.Add(AutomationElement.ClassNameProperty);
        properties.Add(AutomationElement.AutomationIdProperty);
        using var scope = properties.Activate();
        while (queue.TryDequeue(out var parent))
        {
            token.ThrowIfCancellationRequested();
            foreach (AutomationElement child in parent.Node.FindAll(TreeScope.Children, visible))
            {
                if (--remaining < 0) return null;
                var role = child.Cached.ControlType;
                if (parent.Toolbar && (role == ControlType.Edit || role == ControlType.ComboBox) &&
                    (child.Cached.ClassName is "OmniboxViewViews" or "OmniboxView" ||
                     child.Cached.AutomationId is "addressEditBox" or "address-bar"))
                {
                    if (address != null) return null;
                    address = child;
                }
                else if (role == ControlType.Button && (child.Cached.ClassName is "AvatarToolbarButton" or "ProfileButton" ||
                    child.Cached.AutomationId is "profile-button" or "ProfileButton"))
                {
                    if (profile != null) return null;
                    profile = child.Current.Name;
                }
                else if (role == ControlType.ToolBar || role == ControlType.Pane || role == ControlType.Custom ||
                    role == ControlType.Group || role == ControlType.ComboBox)
                    queue.Enqueue((child, parent.Toolbar || role == ControlType.ToolBar));
            }
        }
        if (Desktop.Foreground() != target.Window || address == null || profile == null || Private.IsMatch(profile) || !NormalProfile.IsMatch(profile) ||
            address.Current.HasKeyboardFocus || address.Current.IsPassword) return null;
        token.ThrowIfCancellationRequested();
        var value = address.GetCurrentPropertyValue(ValuePattern.ValueProperty, true) as string;
        return value == null || address.Current.HasKeyboardFocus || address.Current.IsOffscreen
            ? null : Website(title, profile, value);
    }

    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder image, ref int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref int length, StringBuilder id);
}
