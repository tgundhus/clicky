using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Clicky;

internal static class BrowserEvidenceChecks
{
    internal static async Task RunAsync()
    {
        Destination browser = new(12, 15, "msedge");
        var before = new BrowserState(browser, ["a", "b", "c"], 0, 25, 100)
            .WithAddress("https://example.org/News?item=private#details");
        if (!before.HasAddress || before.Host != "example.org" || !before.Shows("example.org") ||
            !before.Shows("https://EXAMPLE.org/News") || !before.Shows("example.org/News?item=private#details") ||
            before.ToString().Contains("private"))
            throw new Exception("Browser evidence should expose only the domain.");
        foreach (string wrong in new[] { "example.org.evil.com", "news.example.org", "example.org/news",
            "example.org/News?item=other", "example.org/News#other", "http://example.org/News" })
            if (before.Shows(wrong)) throw new Exception("Mismatched site passed verification.");
        foreach (string invalid in new[] { "example.org.evil.net", "https://example.org@evil.net", "https://user@example.org",
            "https://example.org:8443", "https://evil.net/?q=example.org", "file:///example.org", "example.org\\bad",
            "https://example.org\n", "https://example.org./", "example.org:something", "click example.org" })
            if (before.WithAddress(invalid).Shows("https://example.org/"))
                throw new Exception("Spoofed or malformed location was accepted.");
        foreach (string hidden in new[] { "https://localhost", "192.168.0.2", "[::1]", "corp.lan", "test.localhost",
            "data:text/plain,hello", "chrome://newtab", "internal", "https://exam_ple.org" })
            if (before.WithAddress(hidden).HasAddress) throw new Exception("Hidden or local address escaped.");
        if (!before.WithAddress("vg.no/").Shows("https://vg.no/") || before.WithAddress("www.vg.no").Shows("vg.no") ||
            (before with { Target = new(12, 15, "editor") }).HasAddress)
            throw new Exception("Browser domain comparison failed.");

        void Change(string action, BrowserState after, bool expected)
        {
            if (before.ChangedAsExpected(action, after) != expected)
                throw new Exception($"Unexpected browser outcome for {action}.");
        }
        Change("new_tab", before with { Tabs = ["a", "b", "c", "d"], Selected = 3 }, true);
        Change("new_tab", before with { Tabs = ["a", "b", "c", "d"] }, false);
        Change("new_tab", before with { Tabs = ["x", "b", "c", "d"], Selected = 3 }, false);
        Change("next_tab", before with { Selected = 1 }, true);
        Change("previous_tab", before with { Selected = 2 }, true);
        Change("next_tab", before with { Selected = 2 }, false);
        Change("next_tab", before with { Tabs = ["a", "d", "c"], Selected = 1 }, false);
        Change("next_tab", before with { Selected = 1, Target = new(13, 15, "msedge") }, false);
        Change("back", before.WithAddress("https://example.org/other"), true);
        Change("back", before with { Selected = 1 }, false);
        Change("forward", before.WithAddress(null), false);
        Change("scroll_down", before with { Scroll = 50 }, true);
        Change("scroll_up", before with { Scroll = 50 }, false);
        Change("scroll_up", before.WithAddress("other.org") with { Scroll = 10 }, false);
        Change("zoom_in", before with { Zoom = 125 }, true);
        Change("zoom_out", before with { Zoom = null }, false);
        foreach (string action in new[] { "scroll_down", "zoom_in", "new_tab", "next_tab", "forward", "reload", "find" })
            if (before.ChangedAsExpected(action, before) || new BrowserState(browser).CanVerify(action))
                throw new Exception("Missing or unchanged browser evidence was accepted.");
        if ((before with { Tabs = ["a", "a"] }).CanVerify("next_tab") ||
            (before with { Scroll = double.NaN }).CanVerify("scroll_up"))
            throw new Exception("Invalid browser metadata was accepted.");
        try
        {
            await BrowserEvidence.ReadAsync(browser, new CancellationToken(true));
            throw new Exception("Cancelled browser read was allowed to start.");
        }
        catch (OperationCanceledException) { }
        await CheckChromeAsync();
        Console.WriteLine("Browser origin, tab identity and navigation evidence checks passed.");
    }

    // UIA runs against our own transparent fixture. Never enumerate a user's browser windows.
    private static async Task CheckChromeAsync()
    {
        var address = new TextBox { Text = "https://example.org/News", Width = 160 };
        var decoy = new TextBox { Text = "https://wrong.org/", Width = 160 };
        AutomationProperties.SetName(address, "Address and search bar");
        AutomationProperties.SetName(decoy, "Address and search bar");
        var bar = new ToolBar { Items = { address } };
        var tabs = new TabControl { Items = { new TabItem { Header = "One" }, new TabItem { Header = "Two" } } };
        var content = new StackPanel { Children = { bar, decoy, tabs, new RichTextBox { Height = 160 } } };
        var window = new Window
        {
            Content = content, Width = 440, Height = 370, WindowStyle = WindowStyle.None,
            ShowActivated = false, ShowInTaskbar = false, AllowsTransparency = true, Opacity = 0
        };
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var target = new Destination(new WindowInteropHelper(window).Handle, Environment.ProcessId, "chrome");
            Task<BrowserState> Read() => Desktop.ReadAsync(target.Window, token =>
                BrowserEvidence.Inspect(target, AutomationElement.FromHandle(target.Window), token), default);
            var before = await Read();
            if (!before.Shows("example.org/News") || before.Shows("wrong.org") || !before.CanVerify("next_tab"))
                throw new Exception("The browser chrome fixture did not match its controls.");
            var foreign = await Desktop.ReadAsync(target.Window, token => BrowserEvidence.Inspect(
                target with { ProcessId = target.ProcessId + 1 }, AutomationElement.FromHandle(target.Window), token), default);
            if (foreign.HasAddress || foreign.CanVerify("next_tab"))
                throw new Exception("A renderer process supplied browser chrome evidence.");
            tabs.SelectedIndex = 1;
            bar.Visibility = Visibility.Collapsed;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var after = await Read();
            if (after.HasAddress || !before.ChangedAsExpected("next_tab", after))
                throw new Exception("An untrusted edit was used as a location or the tab transition was lost.");
            content.Children.Insert(0, new TabControl { Items = { new TabItem { Header = "Other list" } } });
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if ((await Read()).KnownTabs) throw new Exception("Competing tab lists must not be combined.");
        }
        finally { window.Close(); }
    }
}
