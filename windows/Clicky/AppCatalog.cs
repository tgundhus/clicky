using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal sealed partial class AppCatalog
{
    internal sealed record Entry(string Name, string Id, string Package, string Target, string Arguments);

    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly string[] ChromiumShortcuts = ["msedge.exe", "chrome.exe", "brave.exe", "vivaldi.exe"];
    private static readonly Regex Restricted = new(
        @"uninstall|unins\d|remove|setup|installer|updater|repair|administrat|terminal|powershell|shell|prompt|" +
        @"script|regedit|taskmgr|task manager|windows tools|computer management|control panel|event viewer|" +
        @"device manager|task scheduler|registry editor|conemu|mintty|alacritty|wezterm|windows security|" +
        @"\b(admin|cmd|pwsh|bash|wsl|sudo|runas|python\w*|node|ruby|perl|reg|mmc|mshta|msiexec|rundll32|" +
        @"regsvr32|conhost|diskpart|shutdown|install|update|reset|cleanup|ubuntu|debian|wt|services|bcdedit|" +
        @"control|netsh|msconfig|schtasks|sc|csc|msbuild|dotnet|javaw?|wslhost|cmder|zsh|sh)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    // Publish search keys and reverse lookups together. Readers never see a partial refresh.
    private sealed record Snapshot(FrozenDictionary<string, Entry> ByName,
        FrozenDictionary<string, Entry> ByImage, FrozenDictionary<string, Entry> ByAppId,
        ImmutableArray<(string Name, string Compact)> Suggestions);
    private static readonly Snapshot Empty = Index([]);
    private volatile Snapshot index = Empty;

    public AppCatalog() { }
    internal AppCatalog(IEnumerable<Entry> sample) => index = Index(sample);
    public int Count => index.ByName.Count;
    internal IEnumerable<string> NamesInStart => index.ByName.Keys;
    internal Entry? Exact(string name) => index.ByName.GetValueOrDefault(name);
    internal Entry? Packaged(string id) => index.ByAppId.GetValueOrDefault(id);
    internal Entry? Image(string path) => index.ByImage.GetValueOrDefault(path);

    public Task RefreshAsync() => OnShellThread(() =>
    {
        dynamic items = StartItems();
        var found = new List<Entry>();
        int count = items.Count;
        for (int index = 0; index < count; index++)
        {
            try
            {
                object? item = items.Item(index);
                if (item != null) found.Add(Describe(item));
            }
            catch (COMException) { /* An app can disappear during a refresh. */ }
        }
        this.index = Index(found);
    });

    private static Snapshot Index(IEnumerable<Entry> installed)
    {
        var entries = Unique(installed, entry => entry.Name, Names).Where(Allowed).ToArray();
        return new(entries.ToFrozenDictionary(entry => entry.Name, Names),
            Unique(entries.Where(entry => entry.Package.Length == 0), entry => entry.Target, Names)
                .ToFrozenDictionary(entry => entry.Target, Names),
            Unique(entries.Where(entry => entry.Package.Length != 0), entry => entry.Id, StringComparer.Ordinal)
                .ToFrozenDictionary(entry => entry.Id, StringComparer.Ordinal),
            entries.OrderBy(entry => entry.Name.Length).ThenBy(entry => entry.Name, Names)
                .Select(entry => (entry.Name, entry.Name.Replace(" ", ""))).ToImmutableArray());

        static IEnumerable<Entry> Unique(IEnumerable<Entry> source, Func<Entry, string> key, StringComparer comparer) =>
            source.GroupBy(key, comparer).Where(group => group.Count() == 1).Select(group => group.Single());
    }

    internal static bool RestrictedName(string name) => Restricted.IsMatch(name);

    private static bool Allowed(Entry entry)
    {
        if (entry.Name.Length is 0 or > 100 || entry.Id.Length == 0 || entry.Name.Any(char.IsControl)
            || RestrictedName(entry.Name) || RestrictedName(entry.Id)
            || entry.Name.IndexOfAny(['\\', '/', ':', '"', '|', '&', ';', '<', '>']) >= 0)
            return false;

        if (entry.Package.Length != 0)
            return entry.Id.StartsWith(entry.Package + "!", StringComparison.Ordinal)
                && entry.Target.Length == 0 && entry.Arguments.Length == 0;

        if (!AllowedExecutable(entry.Target)) return false;
        // Only plain executable shortcuts. Chromium browsers record this one fixed launch-source flag.
        return entry.Arguments.Length == 0 ||
            (ChromiumShortcuts.Contains(Path.GetFileName(entry.Target), Names)
                && entry.Arguments == "--source-shortcut-location=start-menu");
    }

    internal static bool AllowedExecutable(string path)
    {
        if (path.Length < 8 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\'
            || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || path.IndexOf(':', 2) >= 0 || path.IndexOfAny(['"', '<', '>', '|', '*', '?', '/']) >= 0
            || path.Any(char.IsControl) || path.Contains(@"\..\") || path.Contains(@"\.\"))
            return false;
        string filename = Path.GetFileNameWithoutExtension(path);
        return filename.Length != 0 && !RestrictedName(filename)
            && new DriveInfo(path[..3]).DriveType == DriveType.Fixed;
    }

    public string[] Find(string name, string[]? recentApps = null)
    {
        string query = name.Trim();
        var catalog = index;
        if (catalog.ByName.TryGetValue(query, out Entry? exact)) return [exact.Name];
        if (query.Length is < 3 or > 100 || !char.IsLetterOrDigit(query[0])) return [];

        // Speech recognition sometimes splits a product name. These results are suggestions only.
        string compact = query.Replace(" ", "");
        string wordPrefix = " " + query;
        var matches = catalog.Suggestions.Where(candidate =>
                candidate.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ||
                candidate.Name.Contains(wordPrefix, StringComparison.OrdinalIgnoreCase) ||
                Names.Equals(compact, candidate.Compact))
            .Select(candidate => candidate.Name);
        return Rank(matches, recentApps).Take(6).ToArray();
    }

    // Rank only existing matches, before truncating. Stable sorting preserves the default order for ties.
    internal static IEnumerable<string> Rank(IEnumerable<string> matches, string[]? recentApps)
    {
        if (recentApps is not { Length: > 0 }) return matches;
        var priority = new Dictionary<string, int>(Names);
        foreach (string name in recentApps) priority.TryAdd(name, priority.Count);
        return matches.OrderBy(name => priority.GetValueOrDefault(name, int.MaxValue));
    }

    public Task LaunchAsync(string displayName) => LaunchAsync(displayName, CancellationToken.None);

    public Task LaunchAsync(string displayName, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!index.ByName.TryGetValue(displayName.Trim(), out Entry? expected))
            throw new InvalidOperationException("Choose one installed app by its exact name.");
        // The executor re-reads AppsFolder and checks the entire identity before activation.
        return Executor.Shared.InstalledAsync(expected, token);
    }

    // AppsFolder is Windows' merged Start catalog, including packaged apps and desktop shortcuts.
    private static dynamic StartItems()
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!)!;
        return shell.NameSpace("shell:AppsFolder").Items();
    }

    private static Entry Describe(object item)
    {
        dynamic application = item;
        string Property(string key) => application.ExtendedProperty(key) as string ?? "";
        return new Entry(DisplayName(item), (string)application.Path ?? "",
            Property("System.AppUserModel.PackageFamilyName"), Property("System.Link.TargetParsingPath"),
            Property("System.Link.Arguments"));
    }

    private static string DisplayName(object item) => (((dynamic)item).Name as string ?? "").Trim();

    // Shell automation expects an STA. Keep COM objects on the worker and publish only strings.
    private static Task OnShellThread(Action work)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { work(); finished.TrySetResult(); }
            catch (OperationCanceledException error) { finished.TrySetCanceled(error.CancellationToken); }
            catch (InvalidOperationException error) { finished.TrySetException(error); }
            catch (Exception error)
            {
                finished.TrySetException(new InvalidOperationException("Windows couldn't access the Start app list.", error));
            }
        }) { IsBackground = true, Name = "Glide Start apps" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return finished.Task;
    }
}
