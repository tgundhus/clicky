using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Clicky;

// Never called from automatic discovery. Only the explicit window scan may change
// Outlook's state, and the Rust helper independently checks that window on both ends.
internal static class OutlookScan
{
    internal sealed record Result(MailShortcut[] Headings, bool Restored, bool Returned, Mailboxes.FolderPane Pane);

    private static int scanning;

    internal static Task<Result> RunAsync(CancellationToken token) => RunExclusiveAsync(ScanAsync, token);

    // Restore and return must remain on one uninterrupted Rust session. A different
    // command may cancel its own worker while Outlook is still being inspected.
    internal static Task<Result> RunExclusiveAsync(Func<Executor, CancellationToken, Task<Result>> scan, CancellationToken token) =>
        Task.Run(async () =>
        {
            if (Interlocked.Exchange(ref scanning, 1) != 0)
                throw new InvalidOperationException("An Outlook scan is still finishing. Try again shortly.");
            try
            {
                using var helper = new Executor(); // Started lazily, disposed off the UI thread.
                return await scan(helper, token);
            }
            finally { Volatile.Write(ref scanning, 0); }
        }, token);

    private static async Task<Result> ScanAsync(Executor helper, CancellationToken token)
    {
        var target = FindWindow();
        token.ThrowIfCancellationRequested();
        if (target.Window == IntPtr.Zero)
            throw new InvalidOperationException("Open Outlook first, or use Find accounts to check local profiles.");

        ulong? lease = null;
        bool returned = false;
        MailShortcut[] headings = [];
        var pane = new Mailboxes.FolderPane();
        try
        {
            if (IsIconic(target.Window))
            {
                // Finish the state change even on cancellation so we can return the window.
                lease = await helper.RestoreOutlookAsync(target);
                for (int i = 0; i < 40 && IsIconic(target.Window); i++) await Task.Delay(25);
                if (IsIconic(target.Window)) throw new InvalidOperationException("Outlook stayed minimized.");
                await Task.Delay(400, token);
            }
            long deadline = Environment.TickCount64 + 2000;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                long remaining = deadline - Environment.TickCount64;
                if (remaining <= 0) break;
                pane = new();
                headings = await Mailboxes.VisibleAsync(target, pane, token, TimeSpan.FromMilliseconds(remaining));
                if (headings.Length > 0 || lease == null || pane.Unavailable || attempt == 2 ||
                    deadline - Environment.TickCount64 <= 350) break;
                await Task.Delay(350, token);
            }
        }
        finally
        {
            if (lease.HasValue)
            {
                try
                {
                    await helper.ReturnOutlookAsync(target, lease.Value);
                    for (int i = 0; i < 30 && !IsIconic(target.Window); i++) await Task.Delay(25);
                    returned = IsIconic(target.Window);
                }
                catch (InvalidOperationException) { /* An active or changed window stays open. */ }
            }
        }
        return new(headings, lease.HasValue, returned, pane);
    }

    internal static Destination FindWindow()
    {
        Destination? found = null;
        foreach (string name in new[] { "olk", "OUTLOOK" })
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                foreach (var process in processes)
                {
                    Destination target;
                    try { target = new(process.MainWindowHandle, process.Id, name); }
                    catch (Exception error) when (error is Win32Exception or InvalidOperationException) { continue; }
                    using var verified = Verify(target);
                    if (verified == null) continue;
                    if (found != null) throw new InvalidOperationException("Keep one Outlook window open and try again.");
                    found = target;
                }
            }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        return found ?? default;
    }

    // Apply the same image and package checks as the Rust restore operation to read-only scans too.
    internal static bool KnownImage(string image, string? family, string programs, string programsX86)
    {
        if (family != null) return family == "Microsoft.OutlookForWindows_8wekyb3d8bbwe" &&
            Path.GetFileName(image).Equals("olk.exe", StringComparison.OrdinalIgnoreCase);
        return new[] { programs, programsX86 }.Any(root => Path.IsPathFullyQualified(root) &&
            (image.Equals(Path.Combine(root, @"Microsoft Office\root\Office16\OUTLOOK.EXE"), StringComparison.OrdinalIgnoreCase)
             || image.Equals(Path.Combine(root, @"Microsoft Office\Office16\OUTLOOK.EXE"), StringComparison.OrdinalIgnoreCase)));
    }

    internal static bool OwnsWindow(Destination target) =>
        target.Window != IntPtr.Zero && target.ProcessId > 0 && IsWindowVisible(target.Window) &&
        GetWindowThreadProcessId(target.Window, out int owner) != 0 && owner == target.ProcessId;

    internal static SafeProcessHandle? Verify(Destination target)
    {
        if (!OwnsWindow(target)) return null;
        var process = OpenProcess(0x1000, false, target.ProcessId); // PROCESS_QUERY_LIMITED_INFORMATION
        var image = new StringBuilder(1024);
        var family = new StringBuilder(128);
        int size = image.Capacity, capacity = family.Capacity;
        const int noPackage = 15700;
        if (!process.IsInvalid && QueryFullProcessImageNameW(process, 0, image, ref size))
        {
            int result = GetPackageFamilyName(process, ref capacity, family);
            if (result is 0 or noPackage && KnownImage(image.ToString(), result == 0 ? family.ToString() : null,
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)) && OwnsWindow(target))
                return process;
        }
        process.Dispose();
        return null;
    }

    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder image, ref int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackageFamilyName(SafeProcessHandle process, ref int capacity, StringBuilder family);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
}
