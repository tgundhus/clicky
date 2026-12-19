using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Microsoft.Win32.SafeHandles;

namespace Clicky;

// Bind the exact approved identity during preflight. A later index refresh must never redirect a step.
internal sealed record WorkflowApp
{
    internal sealed class MissingAppException() : InvalidOperationException(
        "I couldn’t find that exact app. Check its name in Start or add it in Settings.");
    internal string Name { get; }
    private readonly AppCatalog.Entry? entry;
    private readonly AppShortcut? favorite;
    private bool PreferExisting { get; init; }
    private bool OutlookNavigation { get; init; }
    private string Image => favorite?.Path ?? entry?.Target ?? "";
    internal bool IsBrowser => Path.GetFileName(Image).ToLowerInvariant() is
        "msedge.exe" or "chrome.exe" or "firefox.exe" or "brave.exe" or "opera.exe" or "vivaldi.exe";

    private WorkflowApp(string name, AppCatalog.Entry? entry = null, AppShortcut? favorite = null) =>
        (Name, this.entry, this.favorite) = (name, entry, favorite);

    private static bool Same(string first, string second) => string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    // Match the cached package identity, independent of localized labels and look-alike Start shortcuts.
    internal static WorkflowApp? NewOutlook(AppCatalog apps)
    {
        const string family = "Microsoft.OutlookForWindows_8wekyb3d8bbwe";
        var match = apps.Packaged(family + "!Microsoft.OutlookforWindows");
        return match == null ? null : new WorkflowApp(match.Name, match) { PreferExisting = true, OutlookNavigation = true };
    }

    internal static WorkflowApp Resolve(string name, AppCatalog apps, Preferences preferences, bool preferExisting = false)
    {
        var app = Bind(name, apps, preferences);
        // Starting new Outlook from Start while it is open adds a second main window. Reuse the open one.
        if (preferences.Context && app.favorite == null && NewOutlook(apps) is { } outlook && outlook.entry == app.entry)
            return outlook;
        return app with { PreferExisting = preferExisting };
    }

    private static WorkflowApp Bind(string name, AppCatalog apps, Preferences preferences)
    {
        string query = name.Trim().ToLowerInvariant();
        switch (query)
        {
            case "calculator" or "kalkulator" or "kalkulatoren": return new("Calculator");
            case "notepad" or "notisblokk": return new("Notepad");
            case "file explorer" or "filutforsker" or "filutforskeren": return new("File Explorer");
        }

        string alias = query switch
        {
            "edge" => "Microsoft Edge",
            "chrome" => "Google Chrome",
            "firefox" => "Mozilla Firefox",
            "grok bot" => "GrokBot",
            "teams" => "Microsoft Teams",
            _ => query
        };
        var direct = apps.Exact(query);
        var fallback = apps.Exact(alias);
        var candidates = (preferences.Favorites ?? []).Where(item => Same(item.Name, query) || Same(item.Name, alias)).ToArray();
        if ((direct != null && fallback != null && direct != fallback) || candidates.Length > 1)
            throw new InvalidOperationException("More than one app matches. Use its full name.");
        var entry = direct ?? fallback;
        var favorite = candidates.FirstOrDefault();
        if (favorite != null)
        {
            if (!AppCatalog.AllowedExecutable(favorite.Path) || Path.GetFileNameWithoutExtension(favorite.Path) != favorite.Name ||
                favorite.Fingerprint.Length != 64 || !favorite.Fingerprint.All(char.IsAsciiHexDigit))
                throw new InvalidOperationException("Check your saved app in Settings.");
            if (entry != null && !Same(entry.Target, favorite.Path))
                throw new InvalidOperationException("A saved app and a Start app have the same name.");
        }
        if (entry == null && favorite == null)
            throw new MissingAppException();
        var app = new WorkflowApp(entry?.Name ?? favorite!.Name, entry, favorite);
        string? expectedFile = query switch
        {
            "edge" or "microsoft edge" => "msedge.exe",
            "chrome" or "google chrome" => "chrome.exe",
            "firefox" or "mozilla firefox" => "firefox.exe",
            "mattermost" => "Mattermost.exe",
            _ => null
        };
        if (expectedFile != null && !Same(Path.GetFileName(app.Image), expectedFile))
            throw new InvalidOperationException("The app’s Start entry doesn’t match its expected executable.");
        return app;
    }

    internal Task<Destination> OpenAsync(Destination before, CancellationToken token) =>
        OpenAsync(before, () => Capture(before), Matches, LaunchAsync, token, ExistingAsync,
            (target, ct) => Executor.Shared.ActivateAsync(before, target, Name, entry, favorite, ct));

    private Task LaunchAsync(CancellationToken token) => favorite != null
        ? Executor.Shared.FavoriteAsync(favorite, token)
        : entry != null ? Executor.Shared.InstalledAsync(entry, token)
        : Executor.Shared.BuiltinAsync(Name.ToLowerInvariant(), token);

    internal async Task<Destination> OpenAsync(Destination before, Func<Destination> capture,
        Func<Destination, bool> matches, Func<CancellationToken, Task> launch, CancellationToken token,
        Func<CancellationToken, Task<Destination?>>? find = null, Func<Destination, CancellationToken, Task>? activate = null)
    {
        token.ThrowIfCancellationRequested();
        if (before.Window == IntPtr.Zero || before.ProcessId <= 0 || capture() != before)
            throw new InvalidOperationException("The active window changed before I could open the app.");
        // Favorites require a fresh fingerprint check in Rust, even if that image path is already active.
        if (!OutlookNavigation && favorite == null && matches(before) && capture() == before) return before;
        Destination? existing = null;
        if (PreferExisting && find != null && activate != null)
            existing = favorite != null && matches(before) ? before : await find(token);
        // An app whose only window is minimized is brought back up. Starting it again often changes nothing on screen.
        else if (find != null && activate != null && favorite == null && await find(token) is { } only &&
            Desktop.Minimized(only.Window))
            existing = only;
        bool Expected(Destination current) =>
            (existing is not { } selected || (selected.Window == current.Window && selected.ProcessId == current.ProcessId)) &&
            matches(current);
        if (OutlookNavigation && existing != null && Expected(before) && capture() == before) return before;
        // Explorer can take focus before its window is visible. Calculator can expose a
        // frame before its packaged child. Pin that HWND/PID and wait for full identity.
        Destination? loading = null;
        bool Loading(Destination current)
        {
            if (existing != null || current.ProcessId <= 0 ||
                !(Name == "Calculator" && Same(current.Name, "ApplicationFrameHost") ||
                  Name == "File Explorer" && Same(current.Name, "explorer"))) return false;
            loading ??= current;
            return loading == current;
        }
        token.ThrowIfCancellationRequested();
        if (capture() != before) throw new InvalidOperationException("The active window changed before launch.");

        // Start lookup and fingerprint verification can take time. Keep checking while the
        // helper is busy so a focus change can cancel a launch that has not happened yet.
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task dispatch = existing is { } selected ? activate!(selected, guard.Token) : launch(guard.Token);
        while (!dispatch.IsCompleted && !token.IsCancellationRequested)
        {
            await Task.WhenAny(dispatch, Task.Delay(30, token));
            if (dispatch.IsCompleted || token.IsCancellationRequested) break;
            var window = capture();
            if (window.Window == IntPtr.Zero || ((loading == null || window == loading) &&
                (window == before || Expected(window) || Loading(window)))) continue;
            guard.Cancel();
            try { await dispatch; }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            throw new InvalidOperationException($"Another window became active while opening {Name}.");
        }
        await dispatch;
        // Windows can open a slow-starting app behind the current window. When the app had no window before the
        // launch, wait longer for its first one and bring that window forward.
        bool raiseLaunched = PreferExisting && existing == null && find != null && activate != null;
        long deadline = Environment.TickCount64 + (raiseLaunched ? 15000 : 4000);
        long nextLookForLaunched = Environment.TickCount64 + 1500;
        while (Environment.TickCount64 < deadline)
        {
            token.ThrowIfCancellationRequested();
            Destination active = capture();
            if (raiseLaunched && active == before && Environment.TickCount64 >= nextLookForLaunched)
            {
                nextLookForLaunched = Environment.TickCount64 + 500;
                if (await find!(token) is { } launched && capture() == before)
                {
                    raiseLaunched = false;
                    existing = launched;
                    await activate!(launched, token);
                    continue;
                }
            }
            if (active.Window != IntPtr.Zero && loading != null && loading != active)
                throw new InvalidOperationException($"Another window became active while opening {Name}.");
            if (active.Window != IntPtr.Zero && active != before)
            {
                bool ready = Expected(active);
                if (!ready && Loading(active))
                {
                    await Task.Delay(30, token);
                    continue;
                }
                if (!ready || capture() != active)
                    throw new InvalidOperationException($"Another window became active while opening {Name}.");
                token.ThrowIfCancellationRequested();
                return active;
            }
            if (active == before && favorite != null && Expected(active) && capture() == active)
            {
                token.ThrowIfCancellationRequested();
                return active;
            }
            await Task.Delay(30, token);
        }
        throw new InvalidOperationException($"I couldn’t verify that {Name} became active.");
    }

    // Destination.Capture normally excludes our windows. During a direct
    // switch, admit only the exact initiating panel as the foreground origin.
    internal static bool IsPanelOrigin(Destination origin, IntPtr foreground) =>
        foreground != IntPtr.Zero && origin.Window == foreground && origin.ProcessId == Environment.ProcessId;

    private static Destination Capture(Destination origin)
    {
        IntPtr window = Desktop.Foreground();
        if (window == IntPtr.Zero) return default;
        if (IsPanelOrigin(origin, window)) return origin;
        var current = Destination.Capture(IntPtr.Zero, default);
        // An unreadable window must not be mistaken for the transient gap between two active apps.
        return current.Window == window ? current : new(window, 0, "");
    }

    internal static IEnumerable<Destination> OpenWindows(CancellationToken token, bool minimized = false)
    {
        var windows = new List<IntPtr>();
        if (!EnumWindows((window, _) => { windows.Add(window); return true; }, IntPtr.Zero))
            throw new InvalidOperationException("I couldn’t check the open windows.");
        foreach (var window in windows)
        {
            token.ThrowIfCancellationRequested();
            if (GetAncestor(window, 3) != window || !IsWindowVisible(window) || !IsWindowEnabled(window) ||
                Desktop.Minimized(window) != minimized || (GetWindowLongW(window, -20) & 0x80) != 0 ||
                DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) != 0 || cloaked != 0 ||
                GetWindowThreadProcessId(window, out int pid) == 0 || pid == Environment.ProcessId) continue;
            yield return new Destination(window, pid, "");
        }
    }

    internal async Task<Destination?> ExistingAsync(CancellationToken token)
    {
        // A window on screen comes first. An app that only has a minimized window is brought back up instead of started again.
        var candidates = await Task.Run(() => OpenWindows(token).Where(window => MatchesWindow(window))
            .Concat(OpenWindows(token, minimized: true).Where(window => MatchesWindow(window, minimized: true))).ToArray(), token);
        if (!OutlookNavigation || candidates.Length == 0) return Frontmost(candidates);
        return await Desktop.ReadAsync(candidates[0].Window, current =>
            Frontmost(candidates.Where(window => HasOutlookRail(window, current))), token);
    }

    // Outlook pop-outs share the main window's process, class and WebView shape.
    // Match only app chrome. Do not read window titles, email bodies or event text.
    private static bool HasOutlookRail(Destination target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        static IntPtr Child(IntPtr parent, string type)
        {
            if (parent == 0) return 0;
            IntPtr item = FindWindowExW(parent, 0, type, null);
            return item != 0 && IsWindowVisible(item) && FindWindowExW(parent, item, type, null) == 0 ? item : 0;
        }
        var widget = Child(target.Window, "Chrome_WidgetWin_0");
        var edge = Child(widget, "Chrome_WidgetWin_1");
        var render = Child(edge, "Chrome_RenderWidgetHostHWND");
        if (render == 0 || GetWindowThreadProcessId(widget, out int owner) == 0 || owner != target.ProcessId ||
            GetWindowThreadProcessId(edge, out int pid) == 0 || pid == owner ||
            GetWindowThreadProcessId(render, out int renderer) == 0 || renderer != pid) return false;

        AutomationElement? One(AutomationElement? parent, ControlType role, AutomationProperty? key = null, string? value = null)
        {
            token.ThrowIfCancellationRequested();
            if (parent == null) return null;
            Condition condition = new PropertyCondition(AutomationElement.ControlTypeProperty, role);
            if (key != null) condition = new AndCondition(condition, new PropertyCondition(key, value));
            var items = parent.FindAll(TreeScope.Children, condition);
            return items.Count == 1 && items[0].Current.ProcessId == pid ? items[0] : null;
        }
        var pane = One(AutomationElement.FromHandle(render), ControlType.Pane);
        var app = One(pane, ControlType.Group, AutomationElement.AutomationIdProperty, "app");
        var rail = One(app, ControlType.Group, AutomationElement.NameProperty, "left-rail-appbar");
        return rail != null && !rail.Current.IsOffscreen && GetWindowThreadProcessId(target.Window, out owner) != 0 &&
            owner == target.ProcessId;
    }

    // Windows lists open windows front to back. With several windows of one app, use the one in front,
    // which is the window the user last worked in.
    internal static Destination? Frontmost(IEnumerable<Destination> candidates)
    {
        foreach (var candidate in candidates)
            if (candidate.Window != IntPtr.Zero && candidate.ProcessId > 0) return candidate;
        return null;
    }

    internal bool Matches(Destination target) =>
        Desktop.Foreground() == target.Window && MatchesWindow(target) && Desktop.Foreground() == target.Window;

    private bool MatchesWindow(Destination target, bool allowFrame = true, bool minimized = false)
    {
        if (target.Window == IntPtr.Zero || target.ProcessId <= 0 ||
            Desktop.Minimized(target.Window) != minimized || !IsWindowVisible(target.Window) ||
            GetWindowThreadProcessId(target.Window, out int owner) == 0 || owner != target.ProcessId) return false;

        using var process = OpenProcess(0x1000, false, owner); // PROCESS_QUERY_LIMITED_INFORMATION
        var path = new StringBuilder(4096);
        var windowClass = new StringBuilder(256);
        int size = path.Capacity;
        if (process.IsInvalid || !QueryFullProcessImageNameW(process, 0, path, ref size) ||
            GetClassNameW(target.Window, windowClass, windowClass.Capacity) == 0) return false;
        string family = "", appId = "";
        if (Image.Length == 0 && Name != "File Explorer")
        {
            var id = new StringBuilder(256);
            int length = id.Capacity;
            if (GetPackageFamilyName(process, ref length, id) == 0) family = id.ToString();
            if (entry != null)
            {
                length = id.Capacity;
                if (GetApplicationUserModelId(process, ref length, id) == 0) appId = id.ToString();
            }
        }
        bool verified = MatchesIdentity(path.ToString(), family, appId, windowClass.ToString());
        // Windows takes a minimized packaged app's content out of its frame window. The frame still says which app it shows.
        if (!verified && allowFrame && minimized && windowClass.ToString() == "ApplicationFrameWindow" &&
            Same(path.ToString(), Path.Combine(Environment.SystemDirectory, "ApplicationFrameHost.exe")) &&
            FrameAppId(target.Window) is { } shown)
            verified = entry != null ? entry.Package.Length > 0 && shown == entry.Id :
                Name == "Calculator" && shown.StartsWith("Microsoft.WindowsCalculator_8wekyb3d8bbwe!", StringComparison.Ordinal);
        if (!verified && allowFrame && Name == "Calculator" && windowClass.ToString() == "ApplicationFrameWindow" &&
            Same(path.ToString(), Path.Combine(Environment.SystemDirectory, "ApplicationFrameHost.exe")))
        {
            const string core = "Windows.UI.Core.CoreWindow";
            IntPtr child = FindWindowExW(target.Window, IntPtr.Zero, core, null);
            verified = child != IntPtr.Zero && FindWindowExW(target.Window, child, core, null) == IntPtr.Zero &&
                GetWindowThreadProcessId(child, out int pid) != 0 && pid != owner &&
                MatchesWindow(new Destination(child, pid, ""), false);
        }
        return verified && GetWindowThreadProcessId(target.Window, out owner) != 0 && owner == target.ProcessId;
    }

    internal bool MatchesIdentity(string path, string family, string appId, string windowClass)
    {
        if (OutlookNavigation && (windowClass != "Outlook Host" || !Same(Path.GetFileName(path), "olk.exe"))) return false;
        if (Image.Length > 0) return Same(Image, path);
        if (entry != null) return family == entry.Package && appId == entry.Id;
        string file = Path.GetFileName(path);
        return Name switch
        {
            "File Explorer" => windowClass is "CabinetWClass" or "ExploreWClass" &&
                Same(path, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")),
            "Notepad" => Same(path, Path.Combine(Environment.SystemDirectory, "notepad.exe")) ||
                (Same(file, "Notepad.exe") && family == "Microsoft.WindowsNotepad_8wekyb3d8bbwe"),
            "Calculator" => Same(path, Path.Combine(Environment.SystemDirectory, "calc.exe")) ||
                ((Same(file, "CalculatorApp.exe") || Same(file, "Calculator.exe")) &&
                    family == "Microsoft.WindowsCalculator_8wekyb3d8bbwe"),
            _ => false
        };
    }

    internal static string? FrameAppId(IntPtr window)
    {
        var store = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(window, ref store, out IPropertyStore? properties) != 0 || properties == null) return null;
        var appId = new PropertyKey { Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };
        if (properties.GetValue(ref appId, out PropertyValue value) != 0) return null;
        try { return value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) : null; }
        finally { PropVariantClear(ref value); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey { public Guid Format; public uint Id; }
    [StructLayout(LayoutKind.Sequential)] private struct PropertyValue { public ushort Type; public ushort First, Second, Third; public IntPtr Pointer; public IntPtr Extra; }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropertyValue value);
    }
    [DllImport("shell32.dll")] private static extern int SHGetPropertyStoreForWindow(IntPtr window, ref Guid type,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? store);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropertyValue value);

    private delegate bool EnumWindow(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindow callback, IntPtr state);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, int flags);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int GetWindowLongW(IntPtr window, int index);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int key, out int value, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string windowClass, string? title);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(IntPtr window, StringBuilder name, int size);
    [DllImport("kernel32.dll")] private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder image, ref int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackageFamilyName(SafeProcessHandle process, ref int length, StringBuilder family);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref int length, StringBuilder id);
}
