using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;

namespace Clicky;

// A process loopback stream includes the app's child processes. Never bind a browser,
// guess from a window title, or carry a call over to a replacement window.
internal sealed partial record MeetingTarget(nint Window, int ProcessId, long Started, string App)
{
    private string? LeaveButton { get; init; }

    internal static Task<MeetingTarget?> FindAsync(Destination preferred, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (BrowserEvidence.IsBrowser(preferred)) return Task.FromResult<MeetingTarget?>(null);
        return ReadAsync(preferred.Window, current => Unique(preferred, Candidates(current)), token);
    }

    internal async Task<bool> VerifyAsync(CancellationToken token) =>
        LeaveButton != null && await FindAsync(default, token).ConfigureAwait(false) == this;

    // During recording inspect only the chosen window. A minimized toolbar is offscreen,
    // but its original leave button and microphone must still belong to the same call.
    internal async Task<bool> StillInCallAsync(CancellationToken token) =>
        LeaveButton != null && await ReadAsync(Window, current => Inspect(current, allowMinimized: true), token, background: true)
            .ConfigureAwait(false) == this;

    internal static async Task<MeetingTarget?> ReadAsync(nint window, Func<CancellationToken, MeetingTarget?> inspect,
        CancellationToken token, bool background = false)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(1800);
        try
        {
            // An occupied UIA slot is not evidence that the call has ended.
            // Retry within the same deadline without allocating more workers.
            while (true)
            {
                try { return await Desktop.ReadAsync(window, inspect, limit.Token, background).ConfigureAwait(false); }
                catch (Desktop.ReadBusyException) { await Task.Delay(100, limit.Token).ConfigureAwait(false); }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or IOException or
            CryptographicException or NotSupportedException or UnauthorizedAccessException) { return null; }
    }

    internal static MeetingTarget? Unique(Destination preferred, IEnumerable<MeetingTarget> calls)
    {
        MeetingTarget? found = null;
        foreach (var call in calls)
        {
            if (found != null || call.LeaveButton == null) return null;
            found = call;
        }
        if (preferred.Name?.ToLowerInvariant() is "ms-teams" or "teams" or "zoom" or "slack" or "discord" or "webex" &&
            found?.ProcessId != preferred.ProcessId) return null;
        return found;
    }

    private static IEnumerable<MeetingTarget> Candidates(CancellationToken token)
    {
        var path = new StringBuilder(4096);
        int remaining = 12;
        foreach (var candidate in WorkflowApp.OpenWindows(token))
        {
            using var handle = OpenProcess(0x1000, false, candidate.ProcessId);
            int length = path.Capacity;
            if (handle.IsInvalid || !QueryFullProcessImageNameW(handle, 0, path, ref length)) continue;
            string image = path.ToString();
            string? app = Identify(Path.GetFileName(image), publisher => ProviderExecutable.IsSignedBy(image, publisher),
                () => PackageAppId(handle));
            if (app == null) continue;
            if (--remaining < 0) throw new InvalidOperationException("Too many meeting windows.");
            using var process = Process.GetProcessById(candidate.ProcessId);
            var target = new MeetingTarget(candidate.Window, candidate.ProcessId, process.StartTime.ToUniversalTime().Ticks, app);
            if (target.Inspect(token, allowMinimized: false) is { } call) yield return call;
        }
    }

    internal static string? Identify(string file, Func<string, bool> signed, Func<string?> packageAppId) =>
        file.ToLowerInvariant() switch
        {
            "ms-teams.exe" when packageAppId() == "MSTeams_8wekyb3d8bbwe!MSTeams" => "Teams",
            "teams.exe" when signed("Microsoft Corporation") => "Teams",
            "zoom.exe" when signed("Zoom Communications, Inc.") || signed("Zoom Video Communications, Inc.") => "Zoom",
            "slack.exe" when packageAppId() == "com.tinyspeck.slackdesktop_8yrtsj140pw4g!Slack" ||
                signed("Slack Technologies, LLC") || signed("Slack Technologies, Inc.") => "Slack",
            "discord.exe" when signed("Discord Inc.") || signed("Discord Inc") => "Discord",
            "webex.exe" when signed("Cisco Systems, Inc.") => "Webex",
            _ => null
        };

    private static string? PackageAppId(SafeProcessHandle process)
    {
        var id = new StringBuilder(256);
        int length = id.Capacity;
        return GetApplicationUserModelId(process, ref length, id) == 0 ? id.ToString() : null;
    }

    private MeetingTarget? Inspect(CancellationToken token, bool allowMinimized)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.GetProcessById(ProcessId);
        bool SameWindow() => !process.HasExited && IsWindowVisible(Window) && IsWindowEnabled(Window) &&
            (allowMinimized || !Desktop.Minimized(Window)) &&
            GetWindowThreadProcessId(Window, out int owner) != 0 && owner == ProcessId;
        if (!SameWindow() || process.StartTime.ToUniversalTime().Ticks != Started) return null;
        var root = AutomationElement.FromHandle(Window);
        if (root.Current.ProcessId != ProcessId) return null;

        var buttons = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.IsEnabledProperty, true),
            new PropertyCondition(AutomationElement.IsPasswordProperty, false));
        bool minimized = allowMinimized && Desktop.Minimized(Window);
        var area = root.Current.BoundingRectangle;
        if (!minimized)
            buttons = new AndCondition(buttons, new PropertyCondition(AutomationElement.IsOffscreenProperty, false));
        var cache = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.ProcessIdProperty);
        cache.Add(AutomationElement.RuntimeIdProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        using var scope = cache.Activate();
        var items = root.FindAll(TreeScope.Descendants, buttons);
        token.ThrowIfCancellationRequested();
        if (items.Count > 256) throw new InvalidOperationException("Too many call controls.");
        var match = Bind(Controls());
        return SameWindow() ? match : null;

        IEnumerable<(int Renderer, string Name, string Id)> Controls()
        {
            foreach (AutomationElement item in items)
            {
                token.ThrowIfCancellationRequested();
                var bounds = item.Cached.BoundingRectangle;
                if (!minimized && (!area.IntersectsWith(bounds) || bounds.Width <= 0 || bounds.Height <= 0)) continue;
                if (item.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty, true) is int[] { Length: > 0 and <= 64 } id)
                    yield return (item.Cached.ProcessId, item.Cached.Name, string.Join('.', id));
            }
        }
    }

    // Teams can expose its buttons through a child WebView renderer. Require both
    // controls in that same renderer. Only the opaque leave-control identity survives.
    internal MeetingTarget? Bind(IEnumerable<(int Renderer, string Name, string Id)> controls)
    {
        int mic = 0, leave = 0;
        string? button = null;
        foreach (var (renderer, name, id) in controls)
        {
            if (renderer <= 0 || name is not { Length: > 0 and <= 90 } || string.IsNullOrEmpty(id)) continue;
            string label = Regex.Replace(name.Trim().ToLowerInvariant(),
                @"(?:\s*\(|,?\s+)(?:(?:ctrl|alt|shift|skift)\s*\+\s*){1,3}(?:[\p{L}\d]|space|spacebar|mellomrom)\)?$", "").TrimEnd();
            switch (label)
            {
                case "leave" or "leave meeting" or "leave call" or "leave huddle" or "hang up" or "end call" or
                    "end meeting" or "disconnect" or "forlat" or "forlat møte" or "forlat møtet" or "forlat samtalen" or
                    "legg på" or "avslutt samtale" or "avslutt samtalen" or "avslutt møte" or "avslutt møtet" or "koble fra":
                case "end" when App == "Zoom":
                    if (leave != 0) throw new InvalidOperationException("More than one call control.");
                    (leave, button) = (renderer, id);
                    break;
                case "mute" or "unmute" or "mute mic" or "unmute mic" or "mute microphone" or "unmute microphone" or
                    "mute my audio" or "unmute my audio" or "demp" or "opphev demping" or "slå av lyden" or
                    "slå på lyden" or "slå av mikrofonen" or "slå på mikrofonen" or "demp mikrofonen" or
                    "slå av mikrofon" or "slå på mikrofon" or "demp mikrofon" or "opphev demping av mikrofon":
                    if (mic != 0) throw new InvalidOperationException("More than one microphone control.");
                    mic = renderer;
                    break;
            }
        }
        return leave != 0 && leave == mic ? this with { LeaveButton = $"{leave}/{button}" } : null;
    }

    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int pid);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder image, ref int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref int length, StringBuilder id);
}
