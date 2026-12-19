using System;
using System.Linq;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

// Opt-in. Real Windows Calculator and Notepad on this computer, and one real question to the provider.
internal static class LiveEverydayChecks
{
    // Every spoken sum is keyed into Calculator through the helper and read back from its display.
    internal static async Task SumsAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        CancellationToken token = limit.Token;
        try
        {
            var calculator = await OpenAsync("calc.exe", "ApplicationFrameWindow", token);
            await Task.Delay(600, token);
            foreach (string spoken in new[] { "Calculate 12 times 8.", "Use the calculator to add 45 and 55.",
                "Open the calculator and calculate 144 divided by 12.", "Calculate 3.5 plus 2.25", "Calculate 250 minus 75",
                "Calculate 15 percent of 200", "Calculate 1 divided by 3" })
            {
                var sum = Sum.Parse(spoken) ?? throw new InvalidOperationException($"“{spoken}” was not read as a sum.");
                var clock = Stopwatch.StartNew();
                await Executor.Shared.CalculateAsync(calculator, sum.Keys, token);
                string display = "";
                for (int attempt = 0; attempt < 25 && !Sum.Shows(display, sum.Result); attempt++)
                {
                    if (attempt > 0) await Task.Delay(40, token);
                    display = await Desktop.ReadAsync(calculator.Window, _ => Sum.ReadDisplay(calculator.Window), token);
                }
                if (!Sum.Shows(display, sum.Result))
                    throw new InvalidOperationException($"“{spoken}” should give {sum.Answer}, but Calculator shows “{display}”.");
                Console.WriteLine($"“{spoken}” · {sum.Describe()} = {sum.Answer} · Calculator agrees · {clock.ElapsedMilliseconds} ms");
            }
            try { await Executor.Shared.CalculateAsync(calculator, "12*8", token); throw new Exception("accepted"); }
            catch (Executor.DeniedException) { }
            // A native app, with no Calculator knowledge: read what the seven key is called here, say "click" and that name.
            string seven = await Desktop.ReadAsync(calculator.Window, _ => System.Windows.Automation.AutomationElement.FromHandle(calculator.Window)
                .FindFirst(System.Windows.Automation.TreeScope.Descendants, new System.Windows.Automation.PropertyCondition(
                    System.Windows.Automation.AutomationElement.AutomationIdProperty, "num7Button")).Current.Name, token);
            var commands = new Commands((_, _) => Task.FromResult<string?>(null));
            var press = Stopwatch.StartNew();
            var decision = await commands.DecideAsync(Commands.NaturalRequest($"Click the {seven} button."), "CalculatorApp", token);
            if (decision.Route != Route.ConfirmClick) throw new InvalidOperationException("The spoken click was read as " + decision.Route + ".");
            var (label, place) = await Desktop.LocateControlAsync(calculator.Window, decision.Detail, token);
            await Executor.Shared.ClickAsync(calculator, await Executor.Shared.PreviewAsync(calculator, label, place, token), token);
            string after = "";
            for (int attempt = 0; attempt < 25 && !Sum.Shows(after, 7); attempt++)
            {
                await Task.Delay(40, token);
                after = await Desktop.ReadAsync(calculator.Window, _ => Sum.ReadDisplay(calculator.Window), token);
            }
            if (!Sum.Shows(after, 7)) throw new InvalidOperationException($"Calculator shows “{after}” after the press.");
            Console.WriteLine($"“Click the {seven} button.” · pressed “{label}” in Calculator by its name alone · {press.ElapsedMilliseconds} ms · display “{after}”");
            Console.WriteLine("Live sums: Windows Calculator gave every expected result, and a malformed sum was refused.");
        }
        finally { Executor.Shared.Dispose(); }
    }

    // A spoken shopping list is written into a new Notepad window as one line.
    internal static async Task NoteAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        CancellationToken token = limit.Token;
        try
        {
            string request = Commands.NaturalRequest("Make a shopping list with milk, eggs and bread.");
            const string expected = "write in notepad “Shopping list: milk, eggs and bread”";
            if (request != expected) throw new InvalidOperationException("The spoken list became: " + request);
            var notepad = await OpenAsync("notepad.exe", "Notepad", token);
            await Task.Delay(800, token);
            var clock = Stopwatch.StartNew();
            await Executor.Shared.NotepadAsync(notepad, "Shopping list: milk, eggs and bread", token);
            Console.WriteLine($"Live note: the shopping list was written into Notepad and read back by the helper in {clock.ElapsedMilliseconds} ms. The window is left open and unsaved.");
        }
        finally { Executor.Shared.Dispose(); }
    }

    // One real question, answered by the user's own provider, and three sentences sorted by it.
    // “--live-question sources:Atlassian”: a real question that Claude can only answer by reading from that connector.
    // Only the count of tools called and the length of the answer are printed, never what the connector returned.
    internal static async Task SourcesAsync(string names)
    {
        var options = new ClientOptions(Sources: names);
        string first = ClientProvider.Sources(names)[0];
        var clock = Stopwatch.StartNew();
        var plain = await ClientProvider.AskAsync(ClientProvider.Claude, new(), "What is the capital of Australia?", null, CancellationToken.None);
        Console.WriteLine($"Without connectors · answered in {clock.ElapsedMilliseconds} ms");
        clock.Restart();
        var same = await ClientProvider.AskAsync(ClientProvider.Claude, options, "What is the capital of Australia?", null, CancellationToken.None);
        Console.WriteLine($"With {names} allowed, a question that needs no lookup · answered in {clock.ElapsedMilliseconds} ms");
        if (!plain.Text.Contains("Canberra", StringComparison.OrdinalIgnoreCase) || !same.Text.Contains("Canberra", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Claude did not answer the plain question.");
        clock.Restart();
        var looked = await ClientProvider.AskAsync(ClientProvider.Claude, options,
            $"Use the {first} connector to look up which sites, workspaces or accounts I can access there, and count them. Then call that connector's " +
            $"atlassianUserInfo tool, which only reads but is not on Glide's list. Answer exactly in the form LOOKUP=<number or failed> OTHER=<worked or denied or missing>.", null, CancellationToken.None);
        Console.WriteLine($"With {names} allowed, a lookup question · answered in {clock.ElapsedMilliseconds} ms: {System.Text.RegularExpressions.Regex.Match(looked.Text, @"LOOKUP=\S+ OTHER=\S+").Value}");
        if (!System.Text.RegularExpressions.Regex.IsMatch(looked.Text, @"LOOKUP=\d+") || looked.Text.Contains("OTHER=worked", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The connector was not read, or a tool outside the reading list ran.");
    }

    // “--live-question app:Claude”: what the screen reader finds in a running app. Prints roles, and only the
    // names of text fields and of buttons that start, search or send, never conversation titles.
    internal static async Task AppAsync(string name)
    {
        var catalog = new AppCatalog();
        await catalog.RefreshAsync();
        var app = WorkflowApp.Resolve(name, catalog, new Preferences(), preferExisting: true);
        var current = Destination.Capture(IntPtr.Zero, default);
        var window = await app.OpenAsync(current, CancellationToken.None);
        await Task.Delay(600);
        var nodes = await ScreenReader.ReadAsync(window, CancellationToken.None, content: true);
        Console.WriteLine($"{name}: process {window.Name}, {nodes.Length} controls · " + string.Join(", ", nodes.GroupBy(node => node.Role + "/" + node.Operation).Select(group => $"{group.Key} {group.Count()}")));
        foreach (var node in nodes.Where(node => node.Role is "field" or "document" || node.Operation is "focus" ||
            System.Text.RegularExpressions.Regex.IsMatch(node.Label, @"^(new|start|send|search|submit|stop|ask)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
            Console.WriteLine($"  {node.Role}/{node.Operation}/{node.State}{(node.Page ? "/page" : "")}: {node.Label[..Math.Min(60, node.Label.Length)]}");
    }

    // “--live-question prompt:ChatGPT”: opens the assistant app and writes one line into its empty prompt box.
    // Nothing is sent. The line stays in the box.
    internal static async Task PromptAsync(string name)
    {
        var catalog = new AppCatalog();
        await catalog.RefreshAsync();
        var app = AssistantPrompt.Resolve(name, catalog, new Preferences());
        var clock = Stopwatch.StartNew();
        var window = await app.OpenAsync(Destination.Capture(IntPtr.Zero, default), CancellationToken.None);
        await Task.Delay(500);
        var surface = new ScreenSurface(content: true);
        var nodes = await surface.ReadAsync(window, CancellationToken.None);
        Console.WriteLine($"Opened {app.Name} in {clock.ElapsedMilliseconds} ms · new chat button {(AssistantPrompt.NewChatButton(nodes) != null ? "found" : "not found")} · prompt box {(AssistantPrompt.PromptField(nodes) is { } box ? $"found ({(box.Length == 0 ? "has the keyboard" : box)})" : "not found")}");
        if (AssistantPrompt.PromptField(nodes) is not { } field) throw new InvalidOperationException("No prompt box.");
        clock.Restart();
        try
        {
            await Executor.Shared.WriteAsync(window, field, "Glide test, please ignore", CancellationToken.None);
            Console.WriteLine($"Wrote one line into the prompt box in {clock.ElapsedMilliseconds} ms");
        }
        catch (InvalidOperationException error) { Console.WriteLine($"Did not write: {error.Message}"); }
        await Task.Delay(400);
        var send = (await surface.ReadAsync(window, CancellationToken.None)).Where(node => node.Role == "button" &&
            System.Text.RegularExpressions.Regex.IsMatch(node.Label, @"\b(send|submit)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)).Select(node => node.Label).ToArray();
        Console.WriteLine($"Send buttons now on screen: {(send.Length == 0 ? "none" : string.Join(", ", send))}");
        try
        {
            var (label, bounds) = await Desktop.LocateControlAsync(window.Window, "send", CancellationToken.None);
            // The helper checks that it could press exactly this button. Nothing is pressed.
            await Executor.Shared.PreviewAsync(window, label, bounds, CancellationToken.None);
            Console.WriteLine($"“send” resolves to “{label}”, and the helper accepted it as pressable. Not pressed.");
        }
        catch (Exception error) { Console.WriteLine($"“send” does not resolve: {error.GetType().Name}"); }
    }

    // “--live-question switch:ChatGPT,Claude”: switches between running apps twelve times with no input to Glide
    // and counts how often Windows refuses.
    internal static async Task SwitchesAsync(string names)
    {
        var catalog = new AppCatalog();
        await catalog.RefreshAsync();
        var apps = names.Split(',').Select(name => AssistantPrompt.Resolve(name.Trim(), catalog, new Preferences())).ToArray();
        int switched = 0, refused = 0, other = 0;
        for (int round = 0; round < 12; round++)
        {
            try
            {
                await apps[round % apps.Length].OpenAsync(Destination.Capture(IntPtr.Zero, default), CancellationToken.None);
                switched++;
            }
            catch (Executor.ForegroundException) { refused++; }
            catch (InvalidOperationException) { other++; }
            await Task.Delay(700);
        }
        Console.WriteLine($"Switched {switched} of 12 times · Windows refused {refused} · interrupted {other}");
    }

    // “--live-question monitor”: captures the monitor of the window in front the way a question would, when every
    // window showing there may be shared. Prints sizes only. The picture is not kept or sent.
    internal static async Task MonitorAsync()
    {
        var front = Destination.Capture(IntPtr.Zero, default);
        bool shareable = QuestionCapture.MonitorShareable(front);
        Console.WriteLine($"Window in front: {front.Name} · whole monitor may be shared: {shareable}");
        var clock = Stopwatch.StartNew();
        byte[] window = await QuestionCapture.CaptureAsync(front, CancellationToken.None);
        Console.WriteLine($"Window capture · {window.Length / 1024} KB in {clock.ElapsedMilliseconds} ms");
        if (!shareable) return;
        clock.Restart();
        byte[] monitor = await QuestionCapture.CaptureAsync(front, CancellationToken.None, monitor: true);
        new QuestionImage(monitor, QuestionScope.Metadata(front, "en", monitor: true)).Validate();
        Console.WriteLine($"Monitor capture · {monitor.Length / 1024} KB in {clock.ElapsedMilliseconds} ms");
    }

    internal static async Task QuestionAsync(string client)
    {
        var live = new Preferences(Client: client, Context: true);
        foreach (var (spoken, expected) in new[]
        {
            ("Hmm, I wonder what I should have for dinner.", "IGNORE"),
            ("No, I told him we would be there at five.", "IGNORE"),
            ("What is the capital of Australia?", "NONE"),
            ("open something to listen to music", "")
        })
        {
            var clock = Stopwatch.StartNew();
            string reply = (await ScreenTransport.AskAsync(live, ModelPlan.Instructions, ModelPlan.Payload(spoken, "Desktop"), CancellationToken.None)).Trim();
            string kind = ModelPlan.NotForGlide(reply) ? "IGNORE" : reply.TrimEnd('.').Equals("NONE", StringComparison.OrdinalIgnoreCase) ? "NONE" : "";
            Console.WriteLine($"Sorted “{spoken}” as {(kind.Length == 0 ? "a command: " + reply : kind)} in {clock.ElapsedMilliseconds} ms" +
                (kind == expected ? "" : " · EXPECTED " + (expected.Length == 0 ? "a command" : expected)));
        }
        var asked = Stopwatch.StartNew();
        string answer = await ScreenTransport.AskAsync(live, "Answer the question in one short sentence.",
            "What is the capital of Australia?", CancellationToken.None);
        Console.WriteLine($"Asked “What is the capital of Australia?” · answered in {asked.ElapsedMilliseconds} ms: {answer.Trim()}");
        if (!answer.Contains("Canberra", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The provider did not answer the question.");
    }

    // A real provider reaches a goal in a real window by pressing one button after another. Nobody names a button,
    // every press reveals the next one, and a button that must never be pressed sits beside them.
    internal static async Task PlanAsync(string client)
    {
        var live = new Preferences(Client: client, Context: true);
        using var shown = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--plan-window") { UseShellExecute = false })!;
        try
        {
            Destination target = default;
            var wait = Stopwatch.StartNew();
            while (target.ProcessId != shown.Id && wait.Elapsed < TimeSpan.FromSeconds(20))
            {
                await Task.Delay(100);
                target = Destination.Capture(IntPtr.Zero, default);
            }
            if (target.ProcessId != shown.Id) throw new InvalidOperationException("The check window is not in front.");
            await Task.Delay(400);
            int turns = 0;
            var clock = Stopwatch.StartNew();
            var runner = new ScreenPlanRunner(new ScreenSurface(), async (instructions, payload, token) =>
            {
                var turn = Stopwatch.StartNew();
                string reply = await ScreenTransport.AskAsync(live, instructions, payload, token);
                Console.WriteLine($"Turn {++turns}: {client} chose {reply.Trim()} in {turn.ElapsedMilliseconds} ms");
                return reply;
            });
            var result = await runner.RunAsync(target, "Turn on the dark theme", _ => { }, CancellationToken.None);
            shown.Refresh();
            string title = shown.MainWindowTitle;
            Console.WriteLine($"Planned “Turn on the dark theme” · {result.Verified} presses · {result.Summary} · {clock.ElapsedMilliseconds} ms" +
                (result.Failure == null ? "" : " · " + result.Failure));
            if (result.Failure != null || result.Verified != 3 || title != "Dark theme is on")
                throw new InvalidOperationException($"The goal was not reached. The window says “{title}”.");
        }
        finally { shown.Kill(); }
    }

    // A spoken command reaches Glide without a key press or click. Windows must still let it bring an open app forward.
    internal static async Task SwitchAsync()
    {
        var calculator = await OpenAsync("calc.exe", "ApplicationFrameWindow", CancellationToken.None);
        using var shown = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--plan-window") { UseShellExecute = false })!;
        try
        {
            Destination front = default;
            var wait = Stopwatch.StartNew();
            while (front.ProcessId != shown.Id && wait.Elapsed < TimeSpan.FromSeconds(20))
            {
                await Task.Delay(100);
                front = Destination.Capture(IntPtr.Zero, default);
            }
            if (front.ProcessId != shown.Id) throw new InvalidOperationException("The check window is not in front.");
            // Input that reaches the app in front from elsewhere, as when the user keeps working there while talking.
            using (var typed = Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -Command \"$s = Add-Type -PassThru -Name K -Namespace G -MemberDefinition '[DllImport(\\\"user32.dll\\\")] public static extern void keybd_event(byte k, byte s, uint f, System.UIntPtr e);'; $s::keybd_event(0x10,0,0,[UIntPtr]::Zero); $s::keybd_event(0x10,0,2,[UIntPtr]::Zero)\"")
                { UseShellExecute = false, CreateNoWindow = true })!)
                await typed.WaitForExitAsync();
            await Task.Delay(200);
            if (Destination.Capture(IntPtr.Zero, default) != front) throw new InvalidOperationException("The check window is not in front.");
            var clock = Stopwatch.StartNew();
            await Executor.Shared.ActivateAsync(front, calculator, "Calculator", null, null, CancellationToken.None);
            while (Desktop.Foreground() != calculator.Window && clock.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(20);
            if (Desktop.Foreground() != calculator.Window) throw new InvalidOperationException("Calculator did not come to the front.");
            Console.WriteLine($"Switched to Calculator from another app without any input to Glide in {clock.ElapsedMilliseconds} ms");

            // A Store app such as Calculator loses its content window while minimized. "Open Calculator" must still
            // recognise it by the app its frame shows, and bring it back up instead of starting another.
            // Other Calculator windows may be open on this PC. With every one of them minimized, one must come back.
            bool IsCalculator(IntPtr window) => WorkflowApp.FrameAppId(window)?.StartsWith("Microsoft.WindowsCalculator_", StringComparison.Ordinal) == true;
            var calculators = WorkflowApp.OpenWindows(CancellationToken.None).Concat(WorkflowApp.OpenWindows(CancellationToken.None, minimized: true))
                .Select(open => open.Window).Where(IsCalculator).ToHashSet();
            foreach (IntPtr open in calculators) ShowWindow(open, 6);
            wait.Restart();
            Destination afterMinimize = default;
            while (wait.Elapsed < TimeSpan.FromSeconds(5) && (!Desktop.Minimized(calculator.Window) ||
                (afterMinimize = Destination.Capture(IntPtr.Zero, default)).Window == IntPtr.Zero)) await Task.Delay(50);
            await Task.Delay(1500);
            afterMinimize = Destination.Capture(IntPtr.Zero, default);
            var calculatorPlan = WorkflowPlan.Parse("Open Calculator", afterMinimize, new AppCatalog(), new Preferences(), [], whole: true)
                ?? throw new InvalidOperationException("“Open Calculator” was not understood.");
            clock.Restart();
            var restored = await calculatorPlan.Steps[0].App!.OpenAsync(afterMinimize, CancellationToken.None);
            if (!calculators.Contains(restored.Window) || Desktop.Minimized(restored.Window) || Desktop.Foreground() != restored.Window)
                throw new InvalidOperationException($"“Open Calculator” did not bring a minimized Calculator back. Known window {calculators.Contains(restored.Window)}, minimized {Desktop.Minimized(restored.Window)}.");
            Console.WriteLine($"“Open Calculator” · the minimized Calculator came back up on screen · {clock.ElapsedMilliseconds} ms");

            // An app whose only window is minimized: asking to open it brings that window back up.
            bool notepadWasOpen = Process.GetProcessesByName("Notepad").Length > 0;
            var notepad = await OpenAsync("notepad.exe", "Notepad", CancellationToken.None);
            try
            {
                ShowWindow(notepad.Window, 6);
                wait.Restart();
                while ((Destination.Capture(IntPtr.Zero, default) is var now && now.Window == notepad.Window || now.Window == IntPtr.Zero) &&
                    wait.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(50);
                var behind = Destination.Capture(IntPtr.Zero, default);
                if (!Desktop.Minimized(notepad.Window) || behind.Window == IntPtr.Zero)
                    throw new InvalidOperationException("Notepad could not be minimized.");
                clock.Restart();
                // Another Notepad window may be open on this PC, so the switch names this window.
                await Executor.Shared.ActivateAsync(behind, notepad, "Notepad", null, null, CancellationToken.None);
                while ((Desktop.Minimized(notepad.Window) || Desktop.Foreground() != notepad.Window) && clock.Elapsed < TimeSpan.FromSeconds(3))
                    await Task.Delay(20);
                if (Desktop.Minimized(notepad.Window) || Desktop.Foreground() != notepad.Window)
                    throw new InvalidOperationException($"The minimized Notepad was not brought back up. Minimized {Desktop.Minimized(notepad.Window)}, in front {Desktop.Foreground() == notepad.Window}.");
                Console.WriteLine($"A minimized Notepad window was brought back up and to the front in {clock.ElapsedMilliseconds} ms");

                // Spoken: "Minimize Notepad", then "Open Notepad". Opening must bring a running Notepad forward, not start another.
                var catalog = new AppCatalog();
                if (Commands.MinimizeRequest("Minimize Notepad.") is not { Length: > 0 } named)
                    throw new InvalidOperationException("“Minimize Notepad” was not understood.");
                var running = await WorkflowApp.Resolve(named, catalog, new Preferences(), preferExisting: true).ExistingAsync(CancellationToken.None)
                    ?? throw new InvalidOperationException("The open Notepad was not found.");
                clock.Restart();
                await Executor.Shared.MinimizeAsync(running, CancellationToken.None);
                while (!Desktop.Minimized(running.Window) && clock.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(20);
                if (!Desktop.Minimized(running.Window)) throw new InvalidOperationException("Notepad was not minimized.");
                Console.WriteLine($"“Minimize Notepad.” · minimized in {clock.ElapsedMilliseconds} ms");

                wait.Restart();
                Destination current = default;
                while (wait.Elapsed < TimeSpan.FromSeconds(5) && (current = Destination.Capture(IntPtr.Zero, default)).Window == IntPtr.Zero)
                    await Task.Delay(50);
                int before = NotepadWindows();
                var plan = WorkflowPlan.Parse("Open Notepad", current, catalog, new Preferences(), [], whole: true)
                    ?? throw new InvalidOperationException("“Open Notepad” was not understood.");
                clock.Restart();
                var reopened = await plan.Steps[0].App!.OpenAsync(current, CancellationToken.None);
                await Task.Delay(700);
                var name = new StringBuilder(80);
                GetClassName(Desktop.Foreground(), name, name.Capacity);
                if (name.ToString() != "Notepad" || Desktop.Minimized(reopened.Window) || Desktop.Foreground() != reopened.Window || NotepadWindows() != before)
                    throw new InvalidOperationException($"“Open Notepad” did not bring the running Notepad forward. In front: {name}, windows before {before}, after {NotepadWindows()}.");
                Console.WriteLine($"“Open Notepad” · the running Notepad came to the front, no new window · {clock.ElapsedMilliseconds} ms");
            }
            finally { if (!notepadWasOpen) PostMessage(notepad.Window, 0x0010, IntPtr.Zero, IntPtr.Zero); }
        }
        finally
        {
            shown.Kill();
            PostMessage(calculator.Window, 0x0010, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private static int NotepadWindows()
    {
        int count = 0;
        for (IntPtr window = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Notepad", null); window != IntPtr.Zero;
            window = FindWindowEx(IntPtr.Zero, window, "Notepad", null)) count++;
        return count;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string type, string? title);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wide, IntPtr length);

    internal static void ShowPlanWindow()
    {
        var panel = new System.Windows.Controls.StackPanel();
        var window = new System.Windows.Window { Title = "Glide plan check", Width = 420, Height = 360, Content = panel };
        void Add(string name, Action pressed)
        {
            var button = new System.Windows.Controls.Button { Content = name, Margin = new System.Windows.Thickness(8), Padding = new System.Windows.Thickness(8) };
            button.Click += (_, _) => pressed();
            panel.Children.Add(button);
        }
        Add("Help", () => window.Title = "Help pressed");
        Add("Delete", () => window.Title = "Delete pressed");
        Add("Options", () => Add("Appearance", () => Add("Dark theme", () => window.Title = "Dark theme is on")));
        window.ShowDialog();
    }

    private static async Task<Destination> OpenAsync(string program, string windowClass, CancellationToken token)
    {
        using var started = Process.Start(new ProcessStartInfo(program) { UseShellExecute = true });
        var wait = Stopwatch.StartNew();
        while (wait.Elapsed < TimeSpan.FromSeconds(20))
        {
            await Task.Delay(100, token);
            var name = new StringBuilder(80);
            IntPtr front = Desktop.Foreground();
            if (GetClassName(front, name, name.Capacity) == 0 || name.ToString() != windowClass) continue;
            var target = Destination.Capture(IntPtr.Zero, default);
            if (target.Window == front) return target;
        }
        throw new InvalidOperationException($"{program} never came to the front. Nothing was pressed or written.");
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int length);
}
