using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class TextEntryChecks
{
    internal static void Run()
    {
        foreach (var (spoken, label, text) in new[]
        {
            ("Write hello world.", "", "hello world"),
            ("type cute cats in the search box", "search", "cute cats"),
            ("Paste thank you so much into the subject field.", "subject", "thank you so much"),
            ("Can you write see you at five in the text box?", "", "see you at five"),
            ("Write \"how are you?\" in the message body field", "message body", "how are you?"),
            ("Skriv hei på deg i søkefeltet", "søk", "hei på deg"),
            ("write I am in the box seat", "", "I am in the box seat")
        })
            if (TextEntry.Parse(spoken) is not { } entry || entry.Label != label || entry.Text != text)
                throw new Exception($"“{spoken}” was read as {TextEntry.Parse(spoken)}.");
        // Any named control may be pressed. A name that can have a consequence is reviewed first.
        foreach (string plain in new[] { "Sport", "Next", "View", "Downloads", "Innstillinger", "Play", "Insert", "Cancel", "More options" })
            if (Commands.AsksFirst(plain) || !Commands.DirectNavigation(new(Route.ConfirmClick, plain.ToLowerInvariant()), plain))
                throw new Exception($"“{plain}” should be pressed without a second question.");
        foreach (string consequence in new[] { "Send", "Delete", "Pay now", "Buy", "Sign out", "OK", "Yes", "Install", "Save", "Slett", "Kjøp nå", "Logg ut", "Submit order", "Close" })
            if (!Commands.AsksFirst(consequence) || Commands.DirectNavigation(new(Route.ConfirmClick, consequence), consequence))
                throw new Exception($"“{consequence}” must be reviewed before it is pressed.");
        if (!Desktop.Abbreviates("send", "Send (Ctrl-Enter)") || !Desktop.Abbreviates("search", "Search…") || !Desktop.Abbreviates("save as", "Save as...") ||
            Desktop.Abbreviates("send", "Send feedback") || Desktop.Abbreviates("search", "Searches") || Desktop.Abbreviates("send", "Send"))
            throw new Exception("A shortcut hint after a name must match, and a longer name must not.");
        foreach (string named in new[] { "Click Next", "press the Subscribe button", "Klikk på Innstillinger", "click delete", "tap Play" })
            if (!Commands.NamesControl(named)) throw new Exception($"“{named}” names one control.");
        foreach (string other in new[] { "click the password field", "show me my calendar", "click send and delete", "open Notepad", "click" })
            if (Commands.NamesControl(other)) throw new Exception($"“{other}” was taken as one named control.");
        foreach (string other in new[] { "Write to Kari", "Write an email", "Write that down", "write", "Type", "Open vg.no", "Paste" })
            if (TextEntry.Parse(other) != null) throw new Exception($"“{other}” was taken as text to write.");
        foreach (string press in new[] { "Click send", "Press the send button.", "Send it", "Send the mail now", "Trykk på send" })
            if (!TextEntry.AsksToPressSend(press)) throw new Exception($"“{press}” was not read as pressing Send.");
        foreach (string other in new[] { "Send", "Send Kari a message", "Send an email to a@example.com", "Click search", "Send it to Kari" })
            if (TextEntry.AsksToPressSend(other)) throw new Exception($"“{other}” was read as pressing Send.");
        Console.WriteLine("Spoken text entry and Send presses were read correctly; requests for something else were left alone.");
    }

    // Opt-in. A disposable Edge profile shows one local page shaped like a mail form. The page's own title is the
    // independent proof of what was written and that Send was pressed once. Nothing leaves this computer.
    internal static async Task LiveAsync(string? planner = null)
    {
        string edge = new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles }
            .Select(Environment.GetFolderPath).Where(Path.IsPathFullyQualified)
            .Select(root => Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe"))
            .FirstOrDefault(File.Exists) ?? throw new InvalidOperationException("Edge installation not found.");
        string id = Guid.NewGuid().ToString("N");
        string prefix = "Glide form check " + id[..10] + " ";
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "glide-form-" + id)).FullName;
        string page = Path.Combine(folder, "form.html");
        File.WriteAllText(page, $$"""
            <!doctype html><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline'">
            <title>{{prefix}}draft</title><h1>New mail</h1>
            <p><input id="to" aria-label="To"></p>
            <p><input id="subject" aria-label="Subject" autofocus></p>
            <p><input id="secret" type="password" aria-label="Password"></p>
            <div id="message" contenteditable="true" role="textbox" aria-label="Message body" style="border:1px solid;min-height:4em"></div>
            <p><button onclick="document.title='{{prefix}}sent ' + (++sent) + '|' + to.value + '|' + subject.value + '|' + message.innerText.trim()">Send</button></p>
            <p><a href="#" onclick="pressed('sport'); return false">Sport</a> <button onclick="pressed('subscribe')">Subscribe</button>
            <button onclick="pressed('archive')">Archive (Ctrl-E)</button> <span role="menuitem" tabindex="0" onclick="pressed('view')">View</span>
            <button onclick="pressed('innstillinger')">Innstillinger</button></p>
            <p><a href="#" onclick="more.hidden = false; return false">Preferences</a>
            <span id="more" hidden><button onclick="pressed('dark')">Dark mode</button> <button onclick="pressed('large')">Large text</button></span></p>
            <script>var sent = 0, names = []; function pressed(name) { names.push(name); document.title = '{{prefix}}pressed ' + names.join(','); }</script>
            """);
        var start = new ProcessStartInfo(edge) { UseShellExecute = false, WorkingDirectory = folder };
        foreach (string option in new[] { "--user-data-dir=" + Path.Combine(folder, "profile"), "--no-first-run",
            "--no-default-browser-check", "--disable-background-networking", "--disable-sync",
            "--disable-background-mode", "--new-window", new Uri(page).AbsoluteUri })
            start.ArgumentList.Add(option);
        Console.WriteLine($"Keep the new Edge window '{prefix}…' in front.");
        using var launcher = Process.Start(start) ?? throw new InvalidOperationException("Unable to launch Edge.");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        CancellationToken token = limit.Token;
        Destination target = default;
        try
        {
            var wait = Stopwatch.StartNew();
            while (wait.Elapsed < TimeSpan.FromSeconds(45))
            {
                if (Title(Desktop.Foreground()).StartsWith(prefix, StringComparison.Ordinal))
                {
                    target = Destination.Capture(IntPtr.Zero, default);
                    if (target.Window == Desktop.Foreground() && target.Name == "msedge") break;
                    target = default;
                }
                await Task.Delay(100, token);
            }
            if (target == default) throw new InvalidOperationException("The test window never came to the front. Nothing was written.");
            await Task.Delay(1500, token);

            // The focused field first, then two fields by name.
            await Executor.Shared.WriteAsync(target, "", "Glide test", token);
            await Executor.Shared.WriteAsync(target, "To", "test@example.com", token);
            await Executor.Shared.WriteAsync(target, "Message body", "how are you?", token);
            await Refused("a field that already has text", () => Executor.Shared.WriteAsync(target, "To", "other@example.com", token));
            await Refused("a password field", () => Executor.Shared.WriteAsync(target, "Password", "hunter", token));
            await Refused("a field that does not exist", () => Executor.Shared.WriteAsync(target, "Bcc", "x@example.com", token));
            await Refused("more than one line", () => Executor.Shared.WriteAsync(target, "Bcc", "one\ntwo", token));
            if (!Title(target.Window).StartsWith(prefix + "draft", StringComparison.Ordinal))
                throw new InvalidOperationException("Writing pressed Send.");

            var bounds = await Desktop.LocateAsync(target.Window, "send", token);
            ulong preview = await Executor.Shared.PreviewAsync(target, "send", bounds, token);
            await Executor.Shared.ClickAsync(target, preview, token);
            string expected = prefix + "sent 1|test@example.com|Glide test|how are you?";
            for (int attempt = 0; attempt < 40 && !Title(target.Window).StartsWith(expected, StringComparison.Ordinal); attempt++)
                await Task.Delay(50, token);
            if (!Title(target.Window).StartsWith(expected, StringComparison.Ordinal))
                throw new InvalidOperationException("The page did not receive the exact text and one Send press: " +
                    Title(target.Window)[Math.Min(prefix.Length, Title(target.Window).Length)..]);
            await Refused("a second press with the same approval", () => Executor.Shared.ClickAsync(target, preview, token));

            // Controls nobody taught Glide: each spoken sentence names one, and the page records every press.
            var commands = new Commands((_, _) => Task.FromResult<string?>(null));
            string record = "";
            foreach (var (spoken, name) in new[] { ("Click on the Sport link.", "sport"), ("Could you press the Subscribe button?", "subscribe"),
                ("I'd like you to click Archive.", "archive"), ("Click the View menu.", "view"), ("Klikk på Innstillinger.", "innstillinger") })
            {
                var clock = Stopwatch.StartNew();
                var decision = await commands.DecideAsync(Commands.SpokenRequest(Commands.NaturalRequest(spoken)), "msedge", token);
                if (decision.Route != Route.ConfirmClick) throw new InvalidOperationException($"“{spoken}” was not read as a click: {decision.Route}.");
                var (label, place) = await Desktop.LocateControlAsync(target.Window, decision.Detail, token);
                ulong press = await Executor.Shared.PreviewAsync(target, label, place, token);
                await Executor.Shared.ClickAsync(target, press, token);
                record += (record.Length == 0 ? "" : ",") + name;
                for (int attempt = 0; attempt < 40 && Title(target.Window) is var now && !now.StartsWith(prefix + "pressed " + record + " ", StringComparison.Ordinal) && !now.StartsWith(prefix + "pressed " + record + "-", StringComparison.Ordinal) && now != prefix + "pressed " + record; attempt++)
                    await Task.Delay(50, token);
                string shown = Title(target.Window);
                if (!shown.StartsWith(prefix + "pressed " + record, StringComparison.Ordinal) || shown.Length > (prefix + "pressed " + record).Length && char.IsLetter(shown[(prefix + "pressed " + record).Length]) || shown[(prefix + "pressed " + record).Length..].StartsWith(","))
                    throw new InvalidOperationException($"“{spoken}” did not press exactly {name}: {shown[Math.Min(prefix.Length, shown.Length)..]}");
                Console.WriteLine($"“{spoken}” · pressed “{label}” · {clock.ElapsedMilliseconds} ms");
            }
            foreach (string named in new[] { "Delete", "Send", "Sign out", "OK", "Kjøp nå", "Install update" })
                if (!Commands.AsksFirst(named) || Commands.DirectNavigation(new(Route.ConfirmClick, named), named))
                    throw new InvalidOperationException(named + " would be pressed without a review.");
            if (planner != null)
            {
                // A goal nobody named a control for, on a page: the provider goes through a link to a button behind it.
                var live = new Preferences(Client: planner, Context: true);
                var clock = Stopwatch.StartNew();
                var result = await new ScreenPlanRunner(new Narrated(new ScreenSurface(content: true)),
                    (instructions, payload, check) => ScreenTransport.AskAsync(live, instructions, payload, check))
                    .RunAsync(target, "Turn on dark mode on this page", _ => { }, token);
                string shown = Title(target.Window);
                Console.WriteLine($"Planned “Turn on dark mode on this page” · {result.Verified} presses · {result.Summary} · {clock.ElapsedMilliseconds} ms" +
                    (result.Failure == null ? "" : " · " + result.Failure));
                if (result.Failure != null || !shown.StartsWith(prefix + "pressed " + record + ",dark", StringComparison.Ordinal) ||
                    shown.Contains(",large", StringComparison.Ordinal) || shown.Contains("sent 2", StringComparison.Ordinal))
                    throw new InvalidOperationException("The page goal was not reached: " + shown[Math.Min(prefix.Length, shown.Length)..]);
            }
            Console.WriteLine("Live form: the focused field and two named fields were written, occupied and password fields were refused, and Send was pressed exactly once.");
        }
        finally
        {
            if (target != default && Title(target.Window).StartsWith(prefix, StringComparison.Ordinal)) PostMessage(target.Window, 0x0010, IntPtr.Zero, IntPtr.Zero);
            else Console.WriteLine($"Close the disposable '{prefix}…' window manually.");
            Executor.Shared.Dispose();
        }

        static async Task Refused(string what, Func<Task> write)
        {
            try { await write(); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("The helper accepted " + what + ".");
        }

        static string Title(IntPtr window)
        {
            var title = new StringBuilder(512);
            GetWindowText(window, title, title.Capacity);
            return title.ToString();
        }
    }

    // Opt-in, and only when the user asked for a real test mail: opens the provider's compose page in the default
    // browser with the address and text filled in, then presses its Send button the way the app does.
    internal static async Task LiveMailAsync(string provider, string to, string body)
    {
        string address = MailCompose.ComposeAddress(provider, to, body);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await Executor.Shared.WebsiteAsync(address, limit.Token);
            Console.WriteLine(await MailCompose.PressSendAsync(address, limit.Token)
                ? "Live mail: Send was pressed once on the compose page."
                : "Live mail: the draft opened, but no Send button was found on the compose page. Nothing was sent.");
        }
        finally { Executor.Shared.Dispose(); }
    }

    private sealed class Narrated(IScreenSurface inner) : IScreenSurface
    {
        public Destination Foreground() => inner.Foreground();
        public Task<ScreenNode[]> ReadAsync(Destination target, CancellationToken token) => inner.ReadAsync(target, token);
        public async Task NavigateAsync(Destination target, ScreenNode control, CancellationToken token)
        {
            try { await inner.NavigateAsync(target, control, token); }
            catch (Exception error) { Console.WriteLine($"Step failed: {control.Operation} {control.Role} “{control.Label}” · {error.GetType().Name}: {error.Message}"); throw; }
            Console.WriteLine($"Step: {control.Operation} {control.Role} “{control.Label}”");
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wide, IntPtr value);
}
