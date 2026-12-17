using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace Clicky;

// Only opaque context identifiers and the resolved display name survive inspection.
// The title contains the signed-in account. Never put it in a prompt or a receipt.
internal sealed partial record TeamsChat(string Recipient, string Editor, string Scope, bool Occupied)
{
    private const string Package = "MSTeams_8wekyb3d8bbwe";
    private static readonly Regex Person = new(@"\A\p{L}[\p{L}\p{M}'’-]*(?: \p{L}[\p{L}\p{M}'’-]*){1,5}\z");
    private static readonly Regex ChatRow = new(@"\Amenur[a-z0-9]{1,32}\z");
    private static readonly Regex Header = new(@"^listItemr[a-z0-9]+$");
    private const string ChatTab = "com.microsoft.chattabs.chat";
    private const string EditorPrefix = "new-message-";
    private static readonly Regex RowLabel = new(
        @"\AChat (.+?) (?:Borte|Tilgjengelig|Opptatt|Ikke forstyrr|Frakoblet|I et møte|I en samtale|Straks tilbake|" +
        @"Away|Available|Busy|Do not disturb|Offline|In a meeting|In a call|Be right back)(?: Utkast| Draft)?\z");
    internal sealed record Switch(string Recipient, string Row, string Scope, string Workspace);

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string? Workspace(string title) =>
        title.Split(" | ", StringSplitOptions.None) is ["Chat", _, { Length: > 0 } org, { Length: > 0 } account, "Microsoft Teams"]
            && !string.IsNullOrWhiteSpace(org) && !string.IsNullOrWhiteSpace(account) ? Digest(org + " | " + account) : null;

    internal static async Task<TeamsChat> OpenChatAsync(WorkflowApp app, Destination target, string requested,
        CancellationToken token, RecentActivity? hint = null, TeamsTrace? trace = null)
    {
        trace?.Add(TeamsStep.Scanning);
        // A hint only saves a discovery pass if this chat is still active. Never
        // let a cached first name narrow the list or switch workspaces.
        string? workspace = null;
        if (hint is { App: "teams" } && MatchesName(hint.Name, requested))
        {
            workspace = hint.Scope;
            try
            {
                var current = await ReadAsync(app, target, requested, token, workspace, hint.Name, trace);
                trace?.Add(TeamsStep.ActiveChat);
                return current;
            }
            catch (TeamsLookupException e) when (e.Step == TeamsStep.WrongChat) { }
        }
        var choice = await Desktop.ReadAsync(target.Window, current =>
        {
            if (!app.Matches(target)) throw new TeamsLookupException(TeamsStep.MissingWindow);
            var result = Inspect(target.Window, requested, current, workspace, trace);
            if (!app.Matches(target)) throw new TeamsLookupException(TeamsStep.MissingWindow);
            return result;
        }, token);
        if (choice.Active) trace?.Add(TeamsStep.ActiveChat);
        else
        {
            trace?.Add(TeamsStep.Selecting);
            try { await Executor.Shared.SelectTeamsAsync(target, choice.Row, token); }
            catch (InvalidOperationException error)
            {
                throw new TeamsLookupException(TeamsStep.SelectionFailed, error);
            }
            trace?.Add(TeamsStep.Selected);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (!choice.Active) deadline.CancelAfter(2400);
        try
        {
            while (true)
            {
                try
                {
                    return await ReadAsync(app, target, requested, deadline.Token, choice.Row.Workspace, choice.Row.Recipient);
                }
                catch (TeamsLookupException e) when (!choice.Active && e.Step is
                    (TeamsStep.WrongChat or TeamsStep.MissingTab or TeamsStep.MissingHeader or TeamsStep.MissingEditor or TeamsStep.NoMatch)
                    && app.Matches(target))
                {
                    await Task.Delay(70, deadline.Token);
                }
            }
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TeamsLookupException(TeamsStep.TimedOut, error);
        }
    }

    // The opt-in diagnostic and actual switch use the same read-only discovery.
    internal static (Switch Row, bool Active) Inspect(IntPtr window, string requested, CancellationToken token,
        string? workspace, TeamsTrace? trace)
    {
        var root = AutomationElement.FromHandle(window);
        string title = root.Current.Name;
        if (workspace != null && workspace != Workspace(title)) throw new TeamsLookupException(TeamsStep.MissingWorkspace);
        var rows = ReadRows(root, token);
        if (root.Current.Name != title) throw new TeamsLookupException(TeamsStep.MissingWindow);
        var row = FindRow(title, requested, rows, trace);
        return (row, IsOpen(title, row.Recipient));
    }

    internal static (string Id, string Label)[] ReadRows(AutomationElement root, CancellationToken token,
        int? renderer = null, Condition? filter = null)
    {
        token.ThrowIfCancellationRequested();
        var cache = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.AutomationIdProperty);
        cache.Add(AutomationElement.ProcessIdProperty);
        using var scope = cache.Activate();
        var visibleRows = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem),
            new PropertyCondition(AutomationElement.IsPasswordProperty, false),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
            new PropertyCondition(AutomationElement.IsEnabledProperty, true));
        var rows = root.FindAll(TreeScope.Descendants, filter == null ? visibleRows : new AndCondition(visibleRows, filter));
        token.ThrowIfCancellationRequested();
        if (rows.Count > 200) throw new TeamsLookupException(TeamsStep.VerificationFailed);
        return rows.Cast<AutomationElement>().Where(e => renderer == null || e.Cached.ProcessId == renderer)
            .Select(e => (e.Cached.AutomationId, e.Cached.Name)).ToArray();
    }

    internal static WorkflowApp Resolve(AppCatalog apps)
    {
        var entries = apps.NamesInStart.Select(apps.Exact)
            .Where(e => e is { Package: Package, Id: Package + "!MSTeams", Target: "", Arguments: "" }).ToArray();
        if (entries is not [AppCatalog.Entry entry])
            throw new InvalidOperationException("I couldn’t verify Microsoft Teams in Start. Refresh Apps and try again.");
        return WorkflowApp.Resolve(entry.Name, apps, new Preferences(), preferExisting: true);
    }

    internal static Task<TeamsChat> ReadAsync(WorkflowApp app, Destination target, string requested, CancellationToken token,
        string? workspace = null, string? expected = null, TeamsTrace? trace = null) =>
        Desktop.ReadAsync(target.Window, current =>
        {
            RequireWindow();
            var root = AutomationElement.FromHandle(target.Window);
            string title = root.Current.Name;
            if (Workspace(title) is not { } scopeId || workspace != null && workspace != scopeId)
                throw new TeamsLookupException(TeamsStep.MissingWorkspace);
            if (expected != null && !IsOpen(title, expected)) throw new TeamsLookupException(TeamsStep.WrongChat);
            var query = new OrCondition(new[] { ControlType.Edit, ControlType.ListItem, ControlType.TabItem }
                .Select(type => new PropertyCondition(AutomationElement.ControlTypeProperty, type)).ToArray());
            var cache = new CacheRequest();
            cache.Add(AutomationElement.AutomationIdProperty);
            cache.Add(AutomationElement.ControlTypeProperty);
            cache.Add(AutomationElement.ProcessIdProperty);
            cache.Add(AutomationElement.BoundingRectangleProperty);
            cache.Add(SelectionItemPattern.IsSelectedProperty);
            AutomationElement[] items;
            using (cache.Activate()) items = root.FindAll(TreeScope.Descendants, new AndCondition(query,
                new PropertyCondition(AutomationElement.IsPasswordProperty, false),
                new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
                new PropertyCondition(AutomationElement.IsEnabledProperty, true))).Cast<AutomationElement>().ToArray();
            current.ThrowIfCancellationRequested();
            if (items.Length > 256 || items.Where(e => e.Cached.ControlType == ControlType.TabItem &&
                e.Cached.AutomationId == ChatTab && e.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty, true) is true)
                .ToArray() is not [var tab]) throw new TeamsLookupException(TeamsStep.MissingTab);
            int renderer = tab.Cached.ProcessId;
            var tabBounds = tab.Cached.BoundingRectangle;
            if (tabBounds.IsEmpty) throw new TeamsLookupException(TeamsStep.MissingTab);
            var row = FindRow(title, requested, ReadRows(root, current, renderer), trace);
            var name = row.Recipient;
            if (!IsOpen(title, name) || expected != null && name != expected)
                throw new TeamsLookupException(TeamsStep.WrongChat);
            var headers = items.Where(e => e.Cached.ProcessId == renderer && e.Cached.ControlType == ControlType.ListItem &&
                e.Cached.BoundingRectangle.Top < tabBounds.Bottom && e.Cached.BoundingRectangle.Bottom > tabBounds.Top &&
                Header.IsMatch(e.Cached.AutomationId) && e.Current.Name.StartsWith(name + " ", StringComparison.Ordinal)).ToArray();
            if (headers is not [var header] || header.FindAll(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                    new PropertyCondition(AutomationElement.NameProperty, name),
                    new PropertyCondition(AutomationElement.IsOffscreenProperty, false))).Count != 1)
                throw new TeamsLookupException(TeamsStep.MissingHeader);

            var editors = items.Where(e => e.Cached.ProcessId == renderer && e.Cached.ControlType == ControlType.Edit &&
                e.Cached.AutomationId.StartsWith(EditorPrefix, StringComparison.Ordinal)).ToArray();
            if (editors is not [var editor] || !Guid.TryParseExact(editor.Cached.AutomationId[EditorPrefix.Length..], "D", out _) ||
                editor.Current.Name is not ("Skriv en melding" or "Type a message") ||
                !editor.Current.ClassName.Split(' ').Contains("ck-editor__editable") ||
                !editor.TryGetCurrentPattern(TextPattern.Pattern, out var pattern)) throw new TeamsLookupException(TeamsStep.MissingEditor);

            var range = ((TextPattern)pattern).DocumentRange;
            bool occupied = range.GetText(3) is not ("" or "\n" or "\r" or "\r\n") || range.GetChildren().Length != 0;
            RequireWindow();
            if (title != root.Current.Name) throw new TeamsLookupException(TeamsStep.MissingWindow);
            return new TeamsChat(name, editor.Cached.AutomationId, Digest(title), occupied);

            void RequireWindow()
            {
                current.ThrowIfCancellationRequested();
                if (!app.Matches(target) || !target.Name.Equals("ms-teams", StringComparison.OrdinalIgnoreCase))
                    throw new TeamsLookupException(TeamsStep.MissingWindow);
            }
        }, token);
}
