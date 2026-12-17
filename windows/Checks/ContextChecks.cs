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

internal static class ContextChecks
{
    private static void CheckSpeechTerms(WindowSnapshot chat, NameMapping[] mappings)
    {
        string[] installed = ["Microsoft Edge", "Private Shortcut", "Duet", "Gmail", "ChatGPT",
            "Outlook (new)", "mattermost"];
        string? outside = SpeechTerms.Prompt(null, chat, installed, mappings, "Veya, https://example.org", "mailword");
        if (outside != "Mattermost, Outlook, Gmail, Duet, ChatGPT, Edge, Veya, mailword" ||
            SpeechTerms.Prompt(null, null, ["Private Shortcut"], [], "Veya", "") != "Veya")
            throw new Exception("Only installed products should lead app hints. Keep chat names scoped.");
        if (SpeechTerms.Prompt(null, null, installed, [], "", "", recentApps:
            ["Private Shortcut", "Teams", "Microsoft Edge", "Outlook (new)"]) != "Edge, Outlook, Mattermost, Gmail, Duet, ChatGPT")
            throw new Exception("A non-product or missing app leaked into ranked voice hints.");

        string vocabulary = "ada example, " + string.Join(", ", Enumerable.Range(1, 50).Select(index => $"Term{index}"));
        string? initial = SpeechTerms.Prompt("Mattermost", chat, installed, mappings, vocabulary, "mailword");
        if (initial is not { Length: <= 200 } || !initial.StartsWith("Mattermost, Ada Example, Alex Lee, Term1, ") ||
            initial.Contains("Duet") || initial.Contains("mailword"))
            throw new Exception("Visible and saved contacts must fit ahead of general vocabulary.");

        string? Refresh(WindowSnapshot? snapshot) =>
            SpeechTerms.Prompt("Mattermost", snapshot, installed, mappings, vocabulary, "mailword", refresh: true);
        if (Refresh(null) != null || Refresh(chat with { Contacts = [] }) != null ||
            Refresh(chat with { Contacts = ["unusable_address"] }) != null || Refresh(chat) != initial)
            throw new Exception("Only a fresh contact snapshot should replace the hints captured at press time.");
    }

    internal static async Task CheckDelayedRequestsAsync()
    {
        var active = new Destination(1, 42, "Editor");
        var old = new Destination(2, 43, "Chat");
        int reads = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        using var context = new WindowContext(target => target == active, target =>
        {
            Interlocked.Increment(ref reads);
            started.TrySetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(5))) throw new Exception("Context worker didn't resume.");
            return new(target, [new("Search", "button")], []);
        });
        context.Observe(active);
        Task<WindowSnapshot> waiting;
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            waiting = context.GetAsync(active, default);
            if ((await context.GetAsync(old, default)).Controls.Length != 0)
                throw new Exception("A delayed request saw the newer window's controls.");
        }
        finally { resume.Set(); }
        var result = await waiting;
        if (result.Find("Search") is not ["Search"])
            throw new Exception("A delayed request cancelled the active window's prefetch.");
        await context.GetAsync(old, default);
        if (await context.GetAsync(active, default) != result || reads != 1)
            throw new Exception("A delayed request evicted the active window's snapshot.");
        context.Observe(default);
        if (context.Peek(active) != null) throw new Exception("Clearing recognition retained a snapshot.");
    }

    internal static async Task RunAsync()
    {
        await CheckDelayedRequestsAsync();
        NameMapping[] names = [new("app", "team chat", "Mattermost"), new("Mattermost", "Lee", "Alex Lee")];
        if (NameResolver.Suggest("Mattermost", "Lee", ["Lee Smith"], names) is not ["Alex Lee", "Lee Smith"] ||
            NameResolver.Suggest("Mattermost", "Aleks Lee", ["Alex Lee"], names) is not ["Alex Lee"] ||
            NameResolver.Suggest("app", "team chat", ["Mattermost"], names) is not ["Mattermost"] ||
            NameResolver.Suggest("app", "team chat", ["Another app"], names).Length != 0 ||
            NameResolver.Suggest("Mattermost", "team chat", [], names).Length != 0)
            throw new Exception("Spoken mappings must stay scoped and present ambiguous alternatives.");
        var editor = new Destination(1, 42, "Editor");
        var chat = new Destination(1, 43, "Mattermost");
        int reads = 0;
        using var started = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        bool current = true;
        using var index = new WindowContext(_ => current, target =>
        {
            Interlocked.Increment(ref reads);
            if (target == editor)
            {
                started.Set();
                if (!resume.Wait(TimeSpan.FromSeconds(5))) throw new Exception("Worker didn't resume.");
                return new(editor, [new("Old", "link")], []);
            }
            return new(chat, [new("Find channels", "button"), new("Find", "button"), new("Ada Example", "link")],
                ["Ada Example"]);
        });
        index.Observe(editor);
        await Task.Run(() => started.Wait(TimeSpan.FromSeconds(2)));
        if (!started.IsSet) throw new Exception("Context warming never started.");
        for (int repeat = 0; repeat < 8; repeat++) index.Observe(chat);
        resume.Set();
        var result = await index.GetAsync(chat, default);
        if (reads != 2 || index.Peek(editor) != null || result.Target != chat ||
            result.Find("find") is not ["Find"] || result.Find("channels") is not ["Find channels"] ||
            result.Find("the Ada link") is not ["Ada Example"] || result.Find("Ada button").Length != 0 ||
            result.Find("old").Length != 0 || result.VoiceHint != "Mattermost, Ada Example")
            throw new Exception("A stale window or duplicate refresh affected current results.");
        if (await index.GetAsync(chat, default) != result || reads != 2) throw new Exception("Context cache miss.");
        CheckSpeechTerms(result, names);
        if (result.Related("Where are the channels here?") is not ["Find channels"] ||
            result.Related("What's the weather today?").Length != 0)
            throw new Exception("Control suggestions must relate to the current question.");
        try
        {
            await index.GetAsync(editor, new CancellationToken(true));
            throw new Exception("Cancelled context query continued.");
        }
        catch (OperationCanceledException) { }
        current = false;
        if (index.Peek(chat) != null || (await index.GetAsync(chat, default)).Controls.Length != 0)
            throw new Exception("Returned controls for an inactive window.");
        current = true;
        if (index.Peek(chat) != null) throw new Exception("Old context survived a window switch.");

        if (!WindowContext.DirectMessage("https://example.org/team/messages/@ada_example")
            || WindowContext.DirectMessage("https://example.org/team/channels/ada")
            || WindowContext.DirectMessage("https://example.org/team/messages/@ada/more")
            || WindowContext.DirectMessage("https://example.org/team/?text=/messages/@ada")
            || WindowContext.DirectMessage("https://user@example.org/team/messages/@ada"))
            throw new Exception("Direct message links must point to a single user.");
        foreach (string invalid in new[] { "", "chat@example.org", "https://example.org", "A\nB", "A\u202eB", new string('a', 65) })
            if (WindowContext.SafeLabel(invalid)) throw new Exception("An unsafe label was accepted.");

        // WPF controls in a private, invisible fixture. No foreground or input changes.
        var field = new TextBox { Text = "Private draft" };
        AutomationProperties.SetName(field, "Search");
        var password = new PasswordBox();
        AutomationProperties.SetName(password, "Private password");
        var panel = new StackPanel();
        panel.Children.Add(new Button { Content = "Save" });
        panel.Children.Add(new Button { Content = "Offscreen", Visibility = Visibility.Collapsed });
        panel.Children.Add(field);
        panel.Children.Add(password);
        panel.Children.Add(new TextBlock { Text = "Private document" });
        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "Overview", IsSelected = true });
        tabs.Items.Add(new TabItem { Header = "Settings" });
        panel.Children.Add(tabs);
        var window = new Window { Content = panel, Width = 320, Height = 320, WindowStyle = WindowStyle.None,
            ShowActivated = false, ShowInTaskbar = false, AllowsTransparency = true, Opacity = 0 };
        try
        {
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var handle = new WindowInteropHelper(window).Handle;
            var sample = await Task.Run(() => WindowContext.ReadWindow(editor with { Window = handle }));
            if (sample.Controls.Any(item => item.Label.Contains("Private") || item.Label == "Offscreen") ||
                sample.Find("save") is not ["Save"] || sample.Find("search") is not ["Search"] ||
                sample.SelectedTab != "Overview" || !sample.Summary().Contains("Overview"))
                throw new Exception("Expected visible controls only, excluding field contents and documents.");
        }
        finally { window.Close(); }
    }
}
