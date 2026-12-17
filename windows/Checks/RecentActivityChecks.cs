using System;
using System.Linq;
using System.Threading;

namespace Clicky;

internal static class RecentActivityChecks
{
    internal static void Run()
    {
        if (RecentActivity.Supports(default) || RecentActivity.Supports(new(1, 2, "word")) ||
            !RecentActivity.Supports(new(1, 2, "MS-Teams"))) throw new Exception("Unexpected activity target.");
        try
        {
            RecentActivity.ReadAsync(default, new CancellationToken(true)).GetAwaiter().GetResult();
            throw new Exception("Cancelled observation started.");
        }
        catch (OperationCanceledException) { }

        const string title = "Chat | Sølvi Nord | Example AS | account@example.test | Microsoft Teams";
        const string header = "Sølvi Nord Borte";
        const string row = "Chat Sølvi Nord Borte Utkast";
        var chat = RecentActivity.Teams(title, header, [row]);
        if (chat is not { App: "teams", Name: "Sølvi Nord", Scope.Length: 64 } ||
            !chat.Scope.All(char.IsAsciiHexDigitUpper) || chat.ToString().Contains("account") ||
            RecentActivity.Teams(title.Replace("account@", "other@"), header, [row])?.Scope == chat.Scope ||
            RecentActivity.Teams(title.Replace("Example AS", "Sample AB"), header, [row])?.Scope == chat.Scope ||
            RecentActivity.Teams(title.Replace("Chat |", "Meeting |"), header, [row]) != null ||
            RecentActivity.Teams(title, header, [row, row]) != null ||
            RecentActivity.Teams(title, header, []) != null ||
            RecentActivity.Teams(title, header, ["Chat Someone Else Borte"]) != null ||
            RecentActivity.Teams(title, "Sølvi Nord Group", ["Chat Sølvi Nord Group"]) != null ||
            RecentActivity.Teams(title.Replace("Sølvi Nord", "Sølvi, Jon"), header, [row]) != null)
            throw new Exception("Chat scope or direct-chat verification failed.");

        if (chat.Scope != TeamsChat.Workspace(title) ||
            RecentActivity.TeamsSidebar(title, header, 255, [("menur123", row)]) != chat ||
            RecentActivity.TeamsSidebar(title, header, 256, [("menur123", row)]) != null ||
            RecentActivity.TeamsSidebar(title, header, 2, [("listItemr123", row)]) != null ||
            RecentActivity.TeamsSidebar(title, header, 2, [("menur1", row), ("menur2", "Chat Sølvi Nord Unknown")]) != null ||
            RecentActivity.TeamsSidebar(title, "Sølvi Nord Opptatt", 2, [("menur1", row)]) != null ||
            RecentActivity.TeamsSidebar(title.Replace("Example AS", " "), header, 2, [("menur1", row)]) != null ||
            RecentActivity.TeamsSidebar(title.Replace("account@example.test", " "), header, 2, [("menur1", row)]) != null)
            throw new Exception("Teams sidebar accepted unrelated, stale, oversized or ambiguous evidence.");
        try
        {
            TeamsChat.ReadRows(null!, new CancellationToken(true));
            throw new Exception("Cancelled Teams sidebar read started.");
        }
        catch (OperationCanceledException) { }

        if (RecentActivity.Slack("Anne-Marie Hart (DM) - Example - Slack") is not
                { App: "slack", Name: "Anne-Marie Hart", Scope.Length: 64 } ||
            RecentActivity.Slack("Anne Hart | Test | Slack") != null ||
            RecentActivity.Slack("#support (DM) - Example - Slack") != null ||
            RecentActivity.Slack("Alex Hart, Pat Hart (DM) - Example - Slack") != null)
            throw new Exception("An ambiguous Slack conversation was accepted.");

        const string link = "https://chat.example.org/engineering/messages/@anne";
        var dm = RecentActivity.Mattermost("Anne Hart", "Write to @anne", link);
        if (dm is not { App: "mattermost", Name: "Anne Hart", Scope.Length: 64 } ||
            RecentActivity.Mattermost("Anne Hart", "Write to Anne Hart", link) != dm ||
            RecentActivity.Mattermost("Anne Hart", "Write to @someone", link) != null ||
            RecentActivity.Mattermost("Anne Hart", "Write to Anne Hart", link.Replace("messages", "channels")) != null ||
            RecentActivity.Mattermost("Anne Hart", "Write to @anne", link.Replace("engineering", "sales"))?.Scope == dm.Scope)
            throw new Exception("Mattermost scope or direct-message verification failed.");

        const string secure = "https://VG.no/secret?name=private#anchor";
        if (RecentActivity.Website("News - Google Chrome", "Profile 1", secure) != new RecentActivity("web", "", "vg.no") ||
            RecentActivity.Website("News - InPrivate", "Personal", secure) != null ||
            RecentActivity.Website("News", "Incognito", secure) != null ||
            RecentActivity.Website("News", "Gjest", secure) != null ||
            RecentActivity.Website("News", "Profile (Private)", secure) != null ||
            RecentActivity.Website("News", "Unknown", secure) != null)
            throw new Exception("Private or unknown browsing profile was accepted.");
        foreach (string url in new[] { "http://vg.no", "vg.no", "https://user@vg.no", "https://127.0.0.1",
            "https://localhost", "https://abc.lan", "https://example.org:8080", "file:///readme.txt" })
            if (RecentActivity.Website("News", "Personal", url) != null)
                throw new Exception("Unsupported recent host was accepted.");
        Console.WriteLine("Recent contact scope, foreground eligibility, private-profile and host filtering passed.");
    }
}
