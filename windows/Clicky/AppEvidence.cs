using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Clicky;

// Optional context for a single question. Never retain paths or forward free-form version resources.
internal static class AppEvidence
{
    private static readonly SemaphoreSlim Reader = new(1, 1);
    private static readonly Regex Number = new(@"\A(?:version +|v)?([0-9]{1,9}(?:\.[0-9]{1,9}){1,3})\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string? GameName(string? processName) => processName?.ToLowerInvariant() switch
    {
        "wow" or "wow64" or "wow-64" or "wow_64" or "wowretail" or "wowb" or "wowt" or "wowptr" or "wowbeta"
            => "World of Warcraft",
        "wowclassic" or "wowclassicb" or "wowclassict" => "World of Warcraft Classic",
        "wowclassicera" or "wowclassicerab" or "wowclassicerat" => "World of Warcraft Classic Era",
        _ => null
    };

    internal static async Task<string> ReadAsync(Destination target, CancellationToken token, nint panel = 0,
        string question = "")
    {
        token.ThrowIfCancellationRequested();
        if (!QuestionCapture.IsCurrent(target, panel) || !Reader.Wait(0)) return "";
        // A delayed file-system operation must not block the UI or stack up across requests.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(250);
        var stop = deadline.Token;
        try
        {
            string evidence = await Task.Run(() =>
            {
                try
                {
                    string version = Inspect(target, stop);
                    if (question.Length == 0) return version;
                    try { return (version + " " + RelatedApps(question, target, OpenApps(stop))).Trim(); }
                    catch (InvalidOperationException) { return version; }
                }
                finally { Reader.Release(); }
            }).WaitAsync(stop).ConfigureAwait(false);
            return !stop.IsCancellationRequested && QuestionCapture.IsCurrent(target, panel) ? evidence : "";
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return ""; }
    }

    // Window titles and paths never enter the list. Inspect only normal, visible desktop windows.
    internal static IEnumerable<string> OpenApps(CancellationToken token)
    {
        foreach (var window in WorkflowApp.OpenWindows(token).DistinctBy(w => w.ProcessId))
        {
            using var process = OpenProcess(0x1000, false, window.ProcessId);
            var path = new StringBuilder(4096);
            int size = path.Capacity;
            if (process.IsInvalid || !QueryFullProcessImageNameW(process, 0, path, ref size) ||
                GetWindowThreadProcessId(window.Window, out int pid) == 0 || pid != window.ProcessId) continue;
            string name = Path.GetFileNameWithoutExtension(path.ToString());
            if (name is "ShellExperienceHost" or "ApplicationFrameHost" or "TextInputHost" or "SearchHost") continue;
            yield return name;
        }
    }

    // Confirm only names the person actually mentioned. Never serialize the local inventory.
    internal static string RelatedApps(string text, Destination target, IEnumerable<string> names)
    {
        var words = Regex.Matches(text, @"[\p{L}\p{Nd}]+(?:[.-][\p{L}\p{Nd}]+)*")
            .Select(m => m.Value).Where(x => x.Length is >= 3 and <= 30).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (text.Contains("World of Warcraft", StringComparison.OrdinalIgnoreCase)) words.Add("WoW");
        var apps = names.Where(n => !n.Equals(target.Name, StringComparison.OrdinalIgnoreCase) && words.Contains(n))
            .Select(n => GameName(n) ?? n).Where(n => n != QuestionScope.App(target))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToArray();
        return apps.Length == 0 ? "" : "Also open (names only): " + string.Join(", ", apps) + ".";
    }

    // Separate from foreground checks for the explicit, read-only game diagnostic.
    internal static string Inspect(Destination target, CancellationToken token)
    {
        bool Bound() => GetWindowThreadProcessId(target.Window, out int pid) != 0 && pid == target.ProcessId;
        token.ThrowIfCancellationRequested();
        if (!ScreenPlanRunner.EligibleWindow(target) || target.ProcessId == Environment.ProcessId || !Bound()) return "";
        try
        {
            using var process = OpenProcess(0x1000, false, target.ProcessId); // PROCESS_QUERY_LIMITED_INFORMATION
            var buffer = new StringBuilder(4096);
            int size = buffer.Capacity;
            if (process.IsInvalid || !QueryFullProcessImageNameW(process, 0, buffer, ref size)) return "";
            string path = buffer.ToString();
            if (!Matches(target.Name, path) || !AppCatalog.AllowedExecutable(path)) return "";

            // Check each ancestor before descending. Avoid network targets and cloud placeholders.
            const FileAttributes recall = (FileAttributes)(0x00040000 | 0x00400000);
            string current = path[..3];
            foreach (string part in path[3..].Split('\\'))
            {
                token.ThrowIfCancellationRequested();
                current = Path.Combine(current, part);
                if ((File.GetAttributes(current) & (FileAttributes.ReparsePoint | FileAttributes.Offline | recall)) != 0)
                    return "";
            }
            token.ThrowIfCancellationRequested();
            var info = FileVersionInfo.GetVersionInfo(path);
            token.ThrowIfCancellationRequested();
            return Bound() ? Describe(target.Name, path, info.FileVersion, info.ProductVersion,
                info.ProductName, info.CompanyName) : "";
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or BadImageFormatException or System.Security.SecurityException)
        {
            return "";
        }
    }

    private static bool Matches(string name, string image) =>
        string.Equals(Path.GetFileName(image), name + ".exe", StringComparison.OrdinalIgnoreCase);

    // A build such as 71427 cannot fit one WORD in VS_FIXEDFILEINFO. Preserve the reported
    // dotted version instead of reconstructing it from those 16-bit fields.
    private static string? Version(string? value)
    {
        if (value is not { Length: > 0 and <= 64 }) return null;
        var match = Number.Match(value.Trim(' '));
        if (!match.Success) return null;
        string result = match.Groups[1].Value;
        return result.AsSpan().IndexOfAnyInRange('1', '9') >= 0 ? result : null;
    }

    internal static string Describe(string name, string path, string? fileVersion, string? productVersion,
        string? product, string? company)
    {
        if (!Matches(name, path)) return "";
        string? version = Version(fileVersion) ?? Version(productVersion);
        if (version == null) return "";
        string? game = GameName(name);
        if (game == null) return $"Executable version {version}.";
        // Wow.exe is common to several clients. Only recognized Blizzard installation channels
        // with matching product resources add an edition. Never guess from a version range.
        if (string.Equals(product, "World of Warcraft", StringComparison.OrdinalIgnoreCase) &&
            Regex.IsMatch(company ?? "", @"\ABlizzard Entertainment(?:,? Inc\.?)?\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            string? directory = Path.GetDirectoryName(path);
            if (string.Equals(Path.GetFileName(Path.GetDirectoryName(directory)), "World of Warcraft",
                StringComparison.OrdinalIgnoreCase))
            {
                game = (name.ToLowerInvariant(), Path.GetFileName(directory)?.ToLowerInvariant()) switch
                {
                    ("wow", "_forever_") => "World of Warcraft: Forever",
                    ("wow", "_retail_") => "World of Warcraft Retail",
                    ("wowclassic", "_classic_era_") => "World of Warcraft Classic Era",
                    _ => game
                };
            }
        }
        return $"{game} ({name}.exe), version {version}.";
    }

    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder image, ref int size);
}
