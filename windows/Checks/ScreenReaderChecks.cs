using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Clicky;

internal static class ScreenReaderChecks
{
    internal static async Task RunAsync()
    {
        foreach (string label in new[] { "", "  ", "Passwords.csv", "Open file.txt", "user@example.org", "Team #one",
            "API key", "Account", "two\nlines", "Phone 1234567", "https://example.org", @"C:\test", "A\u200fB" })
            if (ScreenReader.SafeName(label)) throw new Exception("A private label entered the control list.");
        try
        {
            await ScreenReader.ReadAsync(default, new CancellationToken(true));
            throw new Exception("A cancelled read was started.");
        }
        catch (OperationCanceledException) { }
        try
        {
            await ScreenReader.ReadAsync(default, default);
            throw new Exception("An invalid target produced screen evidence.");
        }
        catch (InvalidOperationException) { }

        // Synthetic WPF controls, without activating or reading another application.
        var nested = new TextBox();
        AutomationProperties.SetName(nested, "Report filter");
        var tabs = new TabControl { Items = { new TabItem { Header = "Overview" }, new TabItem { Header = "Activity", Content = nested } } };
        var group = new TreeViewItem { Header = "Layouts", Items = { new TreeViewItem { Header = "List" } } };
        var tree = new TreeView { Items = { group } };
        var edit = new TextBox { Text = "Private field value" };
        AutomationProperties.SetName(edit, "Find project");
        var password = new PasswordBox();
        AutomationProperties.SetName(password, "Private field");
        var message = new Button { Content = "Write a direct message" };
        AutomationProperties.SetAutomationId(message, "newDirectMessageButton");
        var channel = new Button { Content = "Private channel" };
        AutomationProperties.SetAutomationId(channel, "channelHeaderDropdownButton");
        var doc = new RichTextBox { Height = 60 };
        doc.Document.Blocks.Add(new System.Windows.Documents.BlockUIContainer(new Button { Content = "Private document" }));
        var panel = new StackPanel { Children = { tabs, tree, edit, password, doc, message, channel,
            new Button { Content = "Unique" }, new Button { Content = "Duplicate" },
            new Button { Content = "duplicate", IsEnabled = false }, new Button { Content = "Hidden", Visibility = Visibility.Collapsed } } };
        var window = new Window
        {
            Content = panel, Width = 460, Height = 520, WindowStyle = WindowStyle.None, AllowsTransparency = true,
            ShowActivated = false, ShowInTaskbar = false, Opacity = 0
        };
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var target = new Destination(new WindowInteropHelper(window).Handle, Environment.ProcessId, "Fixture");
            Task<ScreenNode[]> Read(Destination app) => Desktop.ReadAsync(app.Window, token =>
                ScreenReader.Inspect(app, AutomationElement.FromHandle(app.Window), token), default);
            Task<ScreenNode[]> Chat(Action<int>? check = null) => Desktop.ReadAsync(target.Window, token =>
                ScreenReader.InspectMattermost(AutomationElement.FromHandle(target.Window), check ?? (pid =>
                {
                    if (pid != Environment.ProcessId) throw new Exception("Untrusted test process.");
                }), token), default);

            var before = await Read(target);
            if (before.Any(n => n.Label.StartsWith("Private field") || n.Label is "Private document" or "Duplicate" or "Hidden" ||
                    n.RuntimeId.Length == 0 || n.Bounds.Width <= 0 || n.Bounds.Height <= 0) ||
                !before.Any(n => n is { Label: "Find project", Operation: "focus", Role: "field" }) ||
                !before.Any(n => n is { Label: "Overview", State: "selected", Operation: null }) ||
                !before.Any(n => n is { Label: "Activity", State: "ready", Operation: "select" }) ||
                !before.Any(n => n is { Label: "Layouts", State: "collapsed", Operation: "expand" }) ||
                !before.Any(n => n is { Label: "Unique", Operation: "point" }))
                throw new Exception("Missing, private, disabled, ambiguous or stale control in the fixture.");
            if ((await Read(target with { ProcessId = target.ProcessId + 1 })).Length != 0 ||
                (await Read(target with { Name = "msedge" })).Any(n => n.Role == "tab"))
                throw new Exception("A foreign control or browser tab name was exposed.");
            tabs.SelectedIndex = 1;
            group.IsExpanded = true;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var after = await Read(target);
            if (before.Any(n => n.Label == "Report filter") || !after.Any(n => n.Label == "Report filter" && n.Operation == "focus"))
                throw new Exception("Newly selected tab contents did not appear in the accessible screen.");
            if (!after.Any(n => n is { Label: "Layouts", State: "expanded", Operation: "collapse" } &&
                n.RuntimeId == before.Single(b => b.Label == "Layouts").RuntimeId))
                throw new Exception("Expansion must retain the original tree item identity.");
            if (!after.Any(n => n.Label == "Activity" && n.State == "selected" && n.Operation == null &&
                n.RuntimeId == before.Single(b => b.Label == "Activity").RuntimeId))
                throw new Exception("Selected tab identity was lost.");

            var chat = await Chat();
            if (chat.Length != 2 || !chat.Any(n => n is { Label: "Write a direct message", Operation: "picker" }) ||
                !chat.Any(n => n is { Label: "Channel menu", Operation: "point" }))
                throw new Exception("Mattermost canonical controls were missing or private labels escaped.");
            try
            {
                await Chat(_ => throw new InvalidOperationException("Wrong image."));
                throw new Exception("A renderer image mismatch was accepted.");
            }
            catch (InvalidOperationException error) when (error.Message == "Wrong image.") { }
            var duplicate = new Button { Content = "Write a direct message" };
            AutomationProperties.SetAutomationId(duplicate, "newDirectMessageButton");
            panel.Children.Add(duplicate);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            try
            {
                await Chat();
                throw new Exception("Duplicate picker controls were accepted.");
            }
            catch (InvalidOperationException) { }
            panel.Children.Remove(duplicate);
            message.Content = "Something else";
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if ((await Chat()).Any(n => n.Operation == "picker"))
                throw new Exception("The action did not require an exact button name.");

            var input = new ComboBox();
            AutomationProperties.SetAutomationId(input, "react-select-123-input");
            AutomationProperties.SetName(input, "Search for people");
            var dialog = new Dialog { Content = input };
            AutomationProperties.SetAutomationId(dialog, "moreDmModal");
            AutomationProperties.SetName(dialog, "Direct Messages");
            panel.Children.Add(dialog);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if (await Chat() is not [{ Label: "Search for people", Role: "people", State: "ready", Operation: "people_focus" }])
                throw new Exception("The empty picker must hide other operations and expose no contact data.");
            AutomationProperties.SetAutomationId(input, "react-select-123-input-2");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if ((await Chat()).Length != 0) throw new Exception("An unrelated field impersonated the picker.");
        }
        finally { window.Close(); }
        Console.WriteLine("Screen control isolation, accessibility state and Mattermost picker checks passed.");
    }

    private sealed class Dialog : ContentControl
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);
        private sealed class Peer(Dialog owner) : FrameworkElementAutomationPeer(owner)
        {
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Window;
        }
    }
}
