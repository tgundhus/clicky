using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Clicky;

internal sealed partial class AppCatalog
{
    // Only the indexed display name leaves this read. No window text, shell enumeration or process history.
    internal Task<string?> ObserveAppAsync(Destination target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Count == 0 || target.Window == IntPtr.Zero || target.ProcessId <= 0 ||
            target.ProcessId == Environment.ProcessId || string.IsNullOrEmpty(target.Name))
            return Task.FromResult<string?>(null);

        return Task.Run(() =>
        {
            bool Active() => Desktop.Foreground() == target.Window && !Desktop.Minimized(target.Window) &&
                IsWindowVisible(target.Window) && GetWindowThreadProcessId(target.Window, out int owner) != 0 &&
                owner == target.ProcessId;
            if (!Active()) return null;
            using var process = OpenProcess(0x1000, false, target.ProcessId); // PROCESS_QUERY_LIMITED_INFORMATION
            var image = new StringBuilder(4096);
            int length = image.Capacity;
            if (process.IsInvalid || !QueryFullProcessImageNameW(process, 0, image, ref length)) return null;

            const int noPackage = 15700;
            var family = new StringBuilder(128);
            length = family.Capacity;
            int result = GetPackageFamilyName(process, ref length, family);
            string package = "", appId = "";
            if (result == 0)
            {
                var id = new StringBuilder(256);
                length = id.Capacity;
                if (GetApplicationUserModelId(process, ref length, id) != 0) return null;
                package = family.ToString();
                appId = id.ToString();
            }
            else if (result != noPackage) return null;

            token.ThrowIfCancellationRequested();
            return Active() ? MatchApp(target.Name, image.ToString(), package, appId) : null;
        }, token);
    }

    internal string? MatchApp(string processName, string image, string package, string appId)
    {
        if (!Path.IsPathFullyQualified(image) || !image.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            !Names.Equals(processName, Path.GetFileNameWithoutExtension(image))) return null;
        var catalog = index;
        if (package.Length == 0)
            return appId.Length == 0 ? catalog.ByImage.GetValueOrDefault(image)?.Name : null;
        return catalog.ByAppId.TryGetValue(appId, out var entry) && entry.Package == package ? entry.Name : null;
    }

    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder image, ref int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackageFamilyName(SafeProcessHandle process, ref int length, StringBuilder family);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref int length, StringBuilder id);
}
