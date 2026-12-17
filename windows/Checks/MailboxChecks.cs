using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class MailboxChecks
{
    public static async Task RunAsync()
    {
        await CheckDiscoveryAsync();
        await CheckBusyPaneAsync();
        await CheckScanSessionAsync();
        var commands = new Commands((_, _) => throw new Exception("A known inbox reached the predictor."));
        foreach (string phrase in new[] { "Open work@example.org", "Could you please check my work inbox?",
            "Open work at example dot org", "Kan du åpne innboksen for work?" })
        {
            var saved = new[] { new MailShortcut("Outlook", "work@example.org") };
            var result = await commands.DecideAsync(phrase, "", default, (text, _) =>
            {
                var request = MailRecognition.Parse(text);
                return Task.FromResult(request != null && request.Direct(request.Match(saved), saved));
            });
            if (result.Route != Route.Handled) throw new Exception("Inbox command lost to a different route.");
        }
        const string programs = @"C:\Program Files", x86 = @"C:\Program Files (x86)";
        const string family = "Microsoft.OutlookForWindows_8wekyb3d8bbwe";
        if (!OutlookScan.KnownImage(@"C:\WindowsApps\Outlook\olk.exe", family, programs, x86)
            || !OutlookScan.KnownImage(programs + @"\Microsoft Office\root\Office16\OUTLOOK.EXE", null, programs, x86)
            || !OutlookScan.KnownImage(x86 + @"\Microsoft Office\Office16\outlook.exe", null, programs, x86)
            || OutlookScan.KnownImage(@"C:\Other\OUTLOOK.EXE", null, programs, x86)
            || OutlookScan.KnownImage(@"C:\Other\olk.exe", null, programs, x86)
            || OutlookScan.KnownImage(@"C:\Other\olk.exe", "Other_8wekyb3d8bbwe", programs, x86)
            || OutlookScan.KnownImage(@"C:\Other\other.exe", family, programs, x86))
            throw new Exception("Window discovery must verify the package or exact Office image.");
        foreach (string heading in new[] { "Mailbox - alex@example.org", "alex@example.org (10)", "alex@example.org, 4 unread items" })
            if (Mailboxes.HeadingAddress(heading) != "alex@example.org") throw new Exception("Mailbox heading missed.");
        foreach (string label in new[] { "message from alex@example.org", "alex@example.org and chris@example.org", "Inbox" })
            if (Mailboxes.HeadingAddress(label) != null) throw new Exception("Unrelated address in folder label accepted.");
        if (!Companion.IsAccountRequest("find my outlook accounts") || !Companion.IsAccountRequest("which accounts are connected") ||
            !Companion.IsAccountRequest("vis outlook-kontoene mine") || !Companion.IsAccountRequest("hvilke e-postkontoer har jeg") ||
            Companion.IsAccountRequest("ikke vis outlook-kontoene mine") ||
            Companion.IsAccountRequest("don't scan outlook accounts") || Companion.IsAccountRequest("show accounts and send a message"))
            throw new Exception("Account request grammar changed.");

        ExpectInbox("Gmail", "test+alias@example.org", "https://mail.google.com/mail/?authuser=test%2Balias%40example.org");
        ExpectInbox("outlook", "test@Outlook.com", "https://outlook.live.com/mail/?login_hint=test%40Outlook.com");
        ExpectInbox("Outlook", "test+alias@example.org",
            "https://outlook.office.com/owa/?path=/mail&login_hint=test%2Balias%40example.org");

        foreach (string invalid in new[] { "", "test", "test@example", "test@-example.org", "test..name@example.org",
                     "test@example.org\n", "a@b.example,c@d.example", "x@example.org?to=another", "x&to=a@example.org",
                     "mailto:x@example.org", "x%0A@example.org", "x@example.org#compose", new string('a', 65) + "@example.org" })
        {
            if (Mailboxes.IsAddress(invalid)) throw new Exception("Malformed mailbox address accepted.");
            ExpectRejection("gmail", invalid);
        }
        ExpectRejection("https://example.org", "test@example.org");
    }

    private static async Task CheckDiscoveryAsync()
    {
        if (Mailboxes.AccountAddress(Encoding.Unicode.GetBytes("work@example.org\0")) != "work@example.org"
            || Mailboxes.AccountAddress("alias@example.org") != "alias@example.org"
            || Mailboxes.AccountAddress(Encoding.Unicode.GetBytes("x@example.org\0another@example.org")) != null
            || Mailboxes.AccountAddress("account label") != null)
            throw new Exception("Classic Outlook account fields must contain a single address.");

        var found = await Mailboxes.DiscoverAsync(CancellationToken.None, TimeSpan.FromSeconds(2),
            _ => throw new UnauthorizedAccessException(),
            _ => Mailboxes.BrowserHints("{"u8, true, "Outlook"),
            _ => Mailboxes.BrowserHints("""
                {"profile":{"info_cache":{"Malformed":{"user_name":42},"Old":false,"Default":{"user_name":"work@example.org"},
                  "Profile 1":{"user_name":"home@gmail.com"},"Profile 2":{"name":"ignored@example.org"}}},
                  "email":"unrelated@example.org"}
                """u8, true, "Outlook"),
            _ => Mailboxes.BrowserHints("""
                {"account_info":[{"email":false},123,{"email":"\uD800"},{"nested":{"email":"ignored@example.org"}},
                  {"email":"WORK@example.org"},{"email":"a@live.com"},{"email":"user@example.net"},
                  {"email":"Some Name <ignored@example.net>"},null],"other":[{"email":"private@example.org"}]}
                """u8, false, "Gmail"),
            _ => [new("Other", "other@example.org"), new("Outlook", "not an email")]);
        if (!found.SequenceEqual([new MailShortcut("Outlook", "a@live.com"), new("Gmail", "home@gmail.com"),
                new("Gmail", "user@example.net"), new("Outlook", "work@example.org")]))
            throw new Exception("Mailbox discovery must isolate failures, restrict fields and deduplicate addresses.");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await Mailboxes.DiscoverAsync(cancelled.Token, TimeSpan.FromSeconds(1), _ => []);
            throw new Exception("Cancelled mailbox scan returned results.");
        }
        catch (OperationCanceledException) { }

        var partial = await Mailboxes.DiscoverAsync(CancellationToken.None, TimeSpan.FromMilliseconds(300),
            _ => [new("Gmail", "home@gmail.com")],
            token => { Task.Delay(Timeout.Infinite, token).GetAwaiter().GetResult(); return []; });
        if (partial.Length != 1) throw new Exception("Timeout discarded other sources.");
    }

    private static async Task CheckScanSessionAsync()
    {
        using var stop = new CancellationTokenSource();
        var entered = new TaskCompletionSource<Executor>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = OutlookScan.RunExclusiveAsync(async (worker, token) =>
        {
            entered.SetResult(worker);
            await release.Task;
            token.ThrowIfCancellationRequested();
            return new OutlookScan.Result([], false, false, new());
        }, stop.Token);
        Executor first;
        try
        {
            first = await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (first == Executor.Shared) throw new Exception("Outlook restore shared the command worker.");
            stop.Cancel();
            try
            {
                await OutlookScan.RunExclusiveAsync((_, _) => throw new Exception("Overlapping Outlook scan."), default);
                throw new Exception("Second Outlook scan completed during cleanup.");
            }
            catch (InvalidOperationException error) when (error.Message.Contains("still finishing")) { }
        }
        finally { release.SetResult(); }
        try { await pending; throw new Exception("Cancelled Outlook scan returned results."); }
        catch (OperationCanceledException) { }
        await OutlookScan.RunExclusiveAsync((worker, _) =>
        {
            if (worker == first || worker == Executor.Shared) throw new Exception("Outlook reused a command session.");
            return Task.FromResult(new OutlookScan.Result([], false, false, new()));
        }, default);
    }

    private static async Task CheckBusyPaneAsync()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        var pending = Task.Run(() => Mailboxes.ReadExclusive(stop.Token, () =>
        {
            entered.SetResult();
            release.Task.GetAwaiter().GetResult();
            return [new("Outlook", "stale@example.org")];
        }));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            stop.Cancel();
            Mailboxes.ReadExclusive(default, () => throw new Exception("A timed-out worker lost its lease."));
        }
        finally { release.SetResult(); }
        try { await pending; throw new Exception("A cancelled scan published old results."); }
        catch (OperationCanceledException) { }
        if (Mailboxes.ReadExclusive(default, () => [new("Gmail", "current@example.org")]).Length != 1)
            throw new Exception("A finished scan failed to release the pane.");
    }

    private static void ExpectInbox(string provider, string address, string expectedUrl)
    {
        if (Mailboxes.InboxUrl(provider, address) != expectedUrl)
            throw new Exception("Mailbox shortcuts must open the selected inbox URL in the default browser.");
    }

    private static void ExpectRejection(string provider, string address)
    {
        try
        {
            Mailboxes.InboxUrl(provider, address);
            throw new Exception("Invalid mailbox shortcut accepted.");
        }
        catch (ArgumentException) { }
    }
}
