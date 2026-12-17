using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace Clicky;

// Opt-in only. No profile reuse, browser automation protocol, simulated input or focus stealing.
// The independent oracle here is the nonce-bearing native title of a synthetic local page.
internal static class LiveBrowserChecks
{
    internal static async Task RunAsync(bool journey = false)
    {
        string edge = new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles }
            .Select(Environment.GetFolderPath).Where(Path.IsPathFullyQualified)
            .Select(root => Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe"))
            .FirstOrDefault(File.Exists) ?? throw new InvalidOperationException("Edge installation not found.");
        string id = Guid.NewGuid().ToString("N");
        string prefix = "Glide browser check " + id[..10] + " ";
        string folder = Directory.CreateDirectory(Path.Combine(Repository(), ".tmp", "adaptive", "browser", id)).FullName;
        var start = new ProcessStartInfo(edge) { UseShellExecute = false, WorkingDirectory = folder };
        foreach (string option in new[] { "--user-data-dir=" + Path.Combine(folder, "profile"), "--no-first-run",
            "--no-default-browser-check", "--disable-background-networking", "--disable-sync",
            "--disable-background-mode", "--new-window" })
            start.ArgumentList.Add(option);
        string[] labels = ["Glide meadow", "Glide orchard", "Glide river"];
        for (int i = 0; i < labels.Length; i++)
        {
            char page = (char)('A' + i);
            string path = Path.Combine(folder, page + ".html");
            File.WriteAllText(path, $"""
                <!doctype html><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src 'none'">
                <title>{prefix}{page}</title><h1>{prefix}{page}</h1><button>{labels[i]}</button>
                """);
            start.ArgumentList.Add(new Uri(path).AbsoluteUri);
        }

        Console.WriteLine($"Keep the new Edge window '{prefix}…' in front. Waiting for its own process.");
        using var launcher = Process.Start(start) ?? throw new InvalidOperationException("Unable to launch Edge.");
        Process? process = null;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        CancellationToken token = limit.Token;
        Destination target = default;
        BrowserState? initial = null;
        try
        {
            var wait = Stopwatch.StartNew();
            while (wait.Elapsed < TimeSpan.FromSeconds(45))
            {
                IntPtr window = Desktop.Foreground();
                if (Page(window) != -1)
                {
                    target = Destination.Capture(IntPtr.Zero, default);
                    if (target.Window == window && target.Name == "msedge")
                    {
                        // Edge may start a broker and hand the fresh profile to another browser PID.
                        var owner = Process.GetProcessById(target.ProcessId);
                        if (owner.StartTime >= launcher.StartTime &&
                            string.Equals(owner.MainModule?.FileName, edge, StringComparison.OrdinalIgnoreCase) &&
                            owner.MainWindowHandle == window && Page(window) >= 0)
                        {
                            process = owner;
                            break;
                        }
                        owner.Dispose();
                    }
                    target = default;
                }
                await Task.Delay(100, token);
            }
            if (target == default || process == null)
                throw new InvalidOperationException("No foreground test window owned by the launched PID. No commands sent.");

            wait.Restart();
            do
            {
                initial = await BrowserEvidence.ReadAsync(target, token);
                if (initial.CanVerify("next_tab") && initial.Tabs?.Length == 3 && Page(target.Window) == initial.Selected)
                    break;
                if (wait.Elapsed > TimeSpan.FromSeconds(5))
                    throw new InvalidOperationException($"Cannot verify three local tabs. Tabs={initial.Tabs?.Length}, " +
                        $"selected={initial.Selected}, page={Page(target.Window)}.");
                await Task.Delay(120, token);
            } while (true);

            // Eight explicit moves finish on C whichever page Edge activated at startup.
            int forward = initial.Selected switch { 0 => 8, 1 => 6, _ => 7 };
            await Run(string.Join(" then ", Enumerable.Range(0, 8)
                .Select(i => i < forward ? "next tab" : "previous tab")), 8, 2);
            await Run("Find the tab with Glide orchard", null, 1);
            await Run("Find the tab with Glide orchard", null, 1);
            await Run("Find the tab with Glide meadow then find the tab with Glide river", 2, 2);
            if (journey)
            {
                var surface = new WorkflowSurface();
                await LiveWorkflowChecks.PrepareAsync(surface, target);
                var plan = WorkflowPlan.Parse("If Glide missing is visible, switch to Calculator " +
                    "otherwise if Glide river is visible, find the tab with Glide orchard then wait for Glide orchard " +
                    "then find the tab with Glide meadow then wait for Glide meadow then switch to Calculator " +
                    "then describe this window", target, new AppCatalog(), new Preferences(), [])
                    ?? throw new InvalidOperationException("The guarded workflow was not recognized.");
                bool alternative = false;
                var clock = Stopwatch.StartNew();
                var receipt = await new WorkflowRunner(surface).RunAsync(plan, target, (step, _) =>
                {
                    if (step is 2 or 4 or 5 && Page(target.Window) != (step == 2 ? 1 : 0))
                        throw new InvalidOperationException("The selected page did not match the expected button.");
                }, token, _ => alternative = true);
                if (!alternative || receipt.Failure != null || receipt.Verified != 7 ||
                    string.IsNullOrWhiteSpace(receipt.Summary) || !plan.Alternative![5].App!.Matches(receipt.Target))
                    throw new InvalidOperationException($"Journey stopped at {receipt.Verified}/7. {receipt.Failure}");
                Console.WriteLine($"Guarded Edge to Calculator workflow verified 7/7 in {clock.ElapsedMilliseconds} ms.");
            }
        }
        catch
        {
            if (target != default && Page(target.Window) >= 0)
            {
                try { Console.WriteLine(await Desktop.ReadAsync(target.Window, t => Roles(target, t), token)); }
                catch (Exception error) { Console.WriteLine("Browser diagnostics unavailable: " + error.GetType().Name); }
            }
            throw;
        }
        finally
        {
            process?.Refresh();
            if (process == null || !process.HasExited && !(process.MainWindowHandle == target.Window &&
                Page(target.Window, foreground: false) >= 0 && process.CloseMainWindow()))
                Console.WriteLine($"Close the disposable '{prefix}…' window manually.");
            process?.Dispose();
            Executor.Shared.Dispose();
        }

        async Task Run(string text, int? expectedCount, int expectedPage)
        {
            var plan = WorkflowPlan.Parse(text, target, new AppCatalog(), new Preferences(), []) ??
                throw new InvalidOperationException("Test command was not recognized.");
            var clock = Stopwatch.StartNew();
            var result = await new WorkflowRunner(new WorkflowSurface()).RunAsync(plan, target, (step, _) =>
            {
                if (Page(target.Window) < 0) throw new InvalidOperationException("Lost the test window.");
                Console.WriteLine($"Browser step {step + 1} at {clock.ElapsedMilliseconds} ms.");
            }, token);
            Console.WriteLine($"Verified {result.Verified} in {clock.ElapsedMilliseconds} ms.");
            if (result.Failure != null || result.Target != target || result.Verified == 0 ||
                (expectedCount.HasValue && result.Verified != expectedCount))
                throw new InvalidOperationException(result.Failure ?? "Incorrect verified step count or target.");
            for (int i = 0; i < 20 && Page(target.Window) != expectedPage; i++) await Task.Delay(50, token);
            BrowserState after = await BrowserEvidence.ReadAsync(target, token);
            if (Page(target.Window) != expectedPage || after.Selected != expectedPage ||
                after.Tabs == null || !initial!.Tabs!.SequenceEqual(after.Tabs))
                throw new InvalidOperationException("Independent page, tab identity or selected tab check failed.");
        }

        int Page(IntPtr window, bool foreground = true)
        {
            if (window == IntPtr.Zero || foreground && window != Desktop.Foreground() ||
                GetWindowThreadProcessId(window, out int pid) == 0 ||
                process != null && (process.HasExited || pid != process.Id)) return -1;
            var title = new StringBuilder(512);
            GetWindowText(window, title, title.Capacity);
            string value = title.ToString();
            if (!value.StartsWith(prefix, StringComparison.Ordinal) || value.Length <= prefix.Length) return -1;
            return "ABC".IndexOf(value[prefix.Length]);
        }
    }

    private static string Repository()
    {
        foreach (string path in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
            for (var directory = new DirectoryInfo(path); directory != null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "windows", "Checks", "Checks.csproj")))
                    return directory.FullName;
        throw new InvalidOperationException("Run --live-browser from the Clicky checkout.");
    }

    // Counts only. No names, field values, addresses, control IDs, or document contents.
    private static string Roles(Destination target, CancellationToken token)
    {
        var name = new StringBuilder(64);
        GetClassName(target.Window, name, name.Capacity);
        var counts = new Dictionary<string, int>();
        var queue = new Queue<(AutomationElement Node, string Path)>();
        queue.Enqueue((AutomationElement.FromHandle(target.Window), ""));
        int budget = 400;
        var cache = new CacheRequest();
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.ProcessIdProperty);
        cache.Add(AutomationElement.IsPasswordProperty);
        cache.Add(AutomationElement.IsOffscreenProperty);
        cache.Add(AutomationElement.RuntimeIdProperty);
        cache.Add(SelectionItemPattern.IsSelectedProperty);
        while (budget > 0 && queue.TryDequeue(out var parent))
        {
            token.ThrowIfCancellationRequested();
            AutomationElementCollection children;
            using (cache.Activate()) children = parent.Node.FindAll(TreeScope.Children, Condition.TrueCondition);
            foreach (AutomationElement child in children)
            {
                if (--budget < 0) break;
                var info = child.Cached;
                var role = info.ControlType;
                string key = role.ProgrammaticName.Replace("ControlType.", "");
                string path = parent.Path + "/" + key;
                if (role == ControlType.TabItem)
                {
                    bool id = child.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty, true) is int[] { Length: > 0 };
                    var active = child.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty, true) as bool?;
                    key = $"{path} visible={!info.IsOffscreen} id={id} active={active?.ToString() ?? "?"}";
                }
                if (info.ProcessId != target.ProcessId) key += "(renderer)";
                counts[key] = counts.GetValueOrDefault(key) + 1;
                if (info.ProcessId == target.ProcessId && !info.IsPassword && role != ControlType.Document &&
                    role != ControlType.Edit && role != ControlType.Text && role != ControlType.Button &&
                    role != ControlType.TabItem) queue.Enqueue((child, path));
            }
        }
        return $"Browser class={name}, roles: " + string.Join(", ", counts.Select(pair => $"{pair.Key}={pair.Value}"));
    }

    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int length);
}
