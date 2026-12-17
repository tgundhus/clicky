using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Clicky;

internal static class DesktopChecks
{
    public static async Task RunAsync()
    {
        await ExpectRejection(Desktop.ListButtonsAsync(IntPtr.Zero, default));
        try
        {
            await Desktop.LocateAsync(IntPtr.Zero, "search", new CancellationToken(true));
            throw new Exception("A cancelled request continued.");
        }
        catch (OperationCanceledException) { }

        // Exercise real UI Automation without activating a window or sending desktop input.
        var panel = new StackPanel();
        panel.Children.Add(new Button { Content = "Search" });
        panel.Children.Add(new Button { Content = "Menu" });
        panel.Children.Add(new Button { Content = "Menu" });
        panel.Children.Add(new Button { Content = "Hidden", Visibility = Visibility.Collapsed });
        var textBox = new TextBox { Text = "Private text" };
        var passwordBox = new PasswordBox();
        AutomationProperties.SetName(textBox, "Private field");
        AutomationProperties.SetName(passwordBox, "Login");
        panel.Children.Add(textBox);
        panel.Children.Add(passwordBox);
        panel.Children.Add(new TextBlock { Text = "Other document content" });
        panel.Children.Add(new Button { Content = "  SEARCH " });
        panel.Children.Add(new Button { Content = new string('A', 46) });
        panel.Children.Add(new Button { Content = "user@example.com" });
        panel.Children.Add(new Button { Content = "https://example.com" });
        var otherTree = new TreeView();
        AutomationProperties.SetName(otherTree, "Unrelated tree");
        otherTree.Items.Add(new TreeViewItem { Header = "unrelated@example.org" });
        panel.Children.Add(otherTree);
        var folders = new TreeView();
        AutomationProperties.SetName(folders, "Folder pane");
        var mailbox = new TreeViewItem { Header = "work@example.org", IsExpanded = true };
        mailbox.Items.Add(new TreeViewItem { Header = "nested@example.org" });
        folders.Items.Add(mailbox);
        folders.Items.Add(new TreeViewItem { Header = "home@gmail.com" });
        folders.Items.Add(new TreeViewItem { Header = "Favorites" });
        panel.Children.Add(folders);
        var window = new Window
        {
            Content = panel, Width = 200, Height = 510, WindowStyle = WindowStyle.None,
            ShowActivated = false, ShowInTaskbar = false, AllowsTransparency = true, Opacity = 0
        };
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            IntPtr handle = new WindowInteropHelper(window).Handle;
            await Task.Run(() =>
            {
                AutomationElement search = Desktop.FindVisibleControl(handle, "search");
                if (search.Cached.ControlType != ControlType.Button || search.Cached.BoundingRectangle.IsEmpty)
                    throw new Exception("Expected the parent button, not its nested caption.");
                string[] labels = Desktop.VisibleButtonLabels(handle, default);
                if (!labels.AsSpan().SequenceEqual(new[] { "Search", "Menu" }))
                    throw new Exception("Only distinct, visible, short button names should be listed.");
                var addresses = Mailboxes.Headings(AutomationElement.FromHandle(handle), default);
                if (!addresses.SequenceEqual([new MailShortcut("Outlook", "work@example.org"), new("Gmail", "home@gmail.com")]))
                    throw new Exception("Expected both mailbox headings, excluding nested folders and unrelated addresses.");
            });
            foreach (string label in new[] { "Menu", "Sear", "Hidden", "" })
                await ExpectRejection(Task.Run(() => Desktop.FindVisibleControl(handle, label)));
            for (int index = 0; index < 12; index++)
                panel.Children.Add(new Button { Content = $"Option {index}" });
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if ((await Task.Run(() => Desktop.VisibleButtonLabels(handle, default))).Length != 10)
                throw new Exception("The button list should stop at ten unique labels.");
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task ExpectRejection(Task action)
    {
        try { await action; }
        catch (InvalidOperationException) { return; }
        throw new Exception("An unsafe or ambiguous target was accepted.");
    }
}
