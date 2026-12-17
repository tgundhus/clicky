using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal sealed record RecentItem(string App, string Scope, string Name, int Count, DateTimeOffset Seen);

// Suggestions only. Never persist a URL, window title, conversation body or executable target.
// The owner opts in before recording and must verify the destination again before acting.
internal sealed class RecentMemory
{
    private const int Limit = 128;
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan Visit = TimeSpan.FromMinutes(5);
    private static readonly byte[] Purpose = "Glide.RecentMemory.v1"u8.ToArray();
    private static readonly JsonSerializerOptions Schema = new()
    {
        MaxDepth = 3, RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly Regex Person = new(
        @"\A\p{L}[\p{L}\p{M}]*(?:[ '’\-]\p{L}[\p{L}\p{M}]*){0,6}\z");
    private static readonly Regex AppLabel = new(
        @"\A[\p{L}0-9][\p{L}\p{M}0-9]*(?:[ -][\p{L}0-9][\p{L}\p{M}0-9]*)*(?:\+{1,2}| \([\p{L}0-9]+\))?\z");
    private static readonly Regex PrivateApp = new(
        @"password|passord|passkey|credential|authenticator|bitwarden|keepass|lastpass|vault|secret|token|privat|" +
        @"incognito|inkognito|api[ -]?key|bearer|localhost|\botp\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Sensitive = new(
        @"(?:^|[ .-])(?:(?:password|passord|token|secret|api[ -]?key|bearer|otp|credential|localhost)(?:[ .-]|$)|sk-)" +
        @"|[a-z0-9]{24}|\d{6}|\b(?:\d{1,3}\.){3}\d{1,3}\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly string file;
    private readonly Func<DateTimeOffset> clock;
    private static readonly SemaphoreSlim Gate = new(1);
    private readonly Lock changes = new();
    private int generation;
    private volatile RecentItem[] snapshot = [];

    public RecentMemory() : this(Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "Clicky", "recent.bin")) { }

    internal RecentMemory(string path) : this(path, () => DateTimeOffset.UtcNow) { }
    internal RecentMemory(string path, Func<DateTimeOffset> clock) =>
        (file, this.clock) = (Path.GetFullPath(path), clock);

    private static bool Fresh(RecentItem item, DateTimeOffset now) => item.Seen <= now && now - item.Seen < Lifetime;

    internal static bool ValidAppName(string name) =>
        name is { Length: > 0 and <= 80 } && AppLabel.IsMatch(name) && name.Any(char.IsLetter) &&
        !Sensitive.IsMatch(name) && !PrivateApp.IsMatch(name) && !AppCatalog.RestrictedName(name);

    private static bool Valid(string app, string scope, string name)
    {
        if (app == "app") return scope == "" && ValidAppName(name);
        if (name is not { Length: > 0 and <= 253 } || Sensitive.IsMatch(name)) return false;
        if (app == "web")
            return scope == "" && BrowserState.IsDomain(name) &&
                name.Split('.')[^1] is not ("test" or "example" or "invalid" or "onion" or "corp" or "localdomain" or "intranet");
        return app is "teams" or "slack" or "mattermost" && scope is { Length: 64 } &&
            scope.All(char.IsAsciiHexDigit) && name.Length <= 80 && Person.IsMatch(name);
    }

    internal int Count
    {
        get
        {
            var now = clock();
            return snapshot.Count(item => Fresh(item, now));
        }
    }

    // Null scope is for cross-workspace suggestions only. Keep distinct people with identical names.
    internal RecentItem[] Find(string app, string? scope, string query)
    {
        if (query == null || query.Length > 253) return [];
        var now = clock();
        query = query.Trim();
        return snapshot.Where(item => item.App == app && Fresh(item, now) &&
                (scope == null || scope.Equals(item.Scope, StringComparison.OrdinalIgnoreCase)))
            .Select(item => (Item: item, Match: Match(item.Name)))
            .Where(hit => hit.Match >= 0).OrderBy(hit => hit.Match)
            .ThenByDescending(hit => (1 + Math.Log2(hit.Item.Count)) / (1 + (now - hit.Item.Seen).TotalDays / 7))
            .ThenByDescending(hit => hit.Item.Seen).Select(hit => hit.Item).ToArray();

        int Match(string name)
        {
            if (query.Length == 0 || name.Equals(query, StringComparison.OrdinalIgnoreCase)) return 0;
            if (name.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 1;
            return name.Contains((app == "web" ? "." : " ") + query, StringComparison.OrdinalIgnoreCase) ? 2 : -1;
        }
    }

    internal Task LoadAsync() => UpdateAsync(Volatile.Read(ref generation));

    internal Task RememberAsync(string app, string scope, string name)
    {
        int session = Volatile.Read(ref generation);
        if (name == null || scope == null || name.Length > 253 || scope.Length > 64) return Task.CompletedTask;
        if (app == "web") name = name.ToLowerInvariant();
        scope = scope.ToUpperInvariant();
        if (!Valid(app, scope, name)) return Task.CompletedTask;
        return UpdateAsync(session, new RecentItem(app, scope, name, 1, clock()));
    }

    internal Task ClearAsync()
    {
        lock (changes)
        {
            snapshot = [];
            return UpdateAsync(++generation, clear: true);
        }
    }

    private static bool Same(RecentItem left, RecentItem right) => left.App == right.App && left.Scope == right.Scope &&
        left.Name.Equals(right.Name, StringComparison.OrdinalIgnoreCase);

    private static bool Consecutive(RecentItem[] items, RecentItem observed) =>
        items.FirstOrDefault(item => item.App == observed.App) is { } latest && Same(latest, observed) &&
        latest.Seen <= observed.Seen && observed.Seen - latest.Seen < Visit;

    private async Task UpdateAsync(int session, RecentItem? observed = null, bool clear = false)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (session != Volatile.Read(ref generation)) return;
            // Check after queued writes. In A → B → A, B may still be saving when the second A arrives.
            if (observed != null && Consecutive(snapshot, observed)) return;
            var next = await Task.Run(() =>
            {
                if (clear)
                {
                    try { File.Delete(file); }
                    catch (DirectoryNotFoundException) { }
                    return Array.Empty<RecentItem>();
                }
                var before = Read();
                var now = clock();
                var items = before.Where(item => Fresh(item, now)).ToList();
                if (observed != null && Fresh(observed, now) && !Consecutive(before, observed))
                {
                    var current = items.FirstOrDefault(item => Same(item, observed));
                    if (current == null) items.Insert(0, observed);
                    else if (observed.Seen >= current.Seen)
                    {
                        int count = observed.Seen - current.Seen < Visit ? current.Count : Math.Min(10000, current.Count + 1);
                        items.Remove(current);
                        items.Insert(0, current with { Count = count, Seen = observed.Seen });
                    }
                }
                var after = items.OrderByDescending(item => item.Seen).Take(Limit).ToArray();
                if (!before.SequenceEqual(after)) Write(after);
                return after;
            }).ConfigureAwait(false);
            lock (changes)
                if (generation == session) snapshot = next;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or CryptographicException or JsonException or System.Security.SecurityException)
        {
            lock (changes)
                if (generation == session) snapshot = [];
            throw new InvalidOperationException(clear ? "Glide couldn’t clear recent activity. Check file access." :
                "Glide couldn’t read or update recent activity. Try clearing it.");
        }
        finally { Gate.Release(); }
    }

    private RecentItem[] Read()
    {
        FileStream input;
        try { input = File.OpenRead(file); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return []; }
        using var stream = input;
        if (stream.Length is <= 0 or > 131072) throw new InvalidDataException();
        var encrypted = new byte[(int)stream.Length];
        stream.ReadExactly(encrypted);
        var bytes = ProtectedData.Unprotect(encrypted, Purpose, DataProtectionScope.CurrentUser);
        try
        {
            var items = JsonSerializer.Deserialize<RecentItem[]>(bytes, Schema);
            if (items == null || items.Length > Limit || items.Any(i => i == null || i.Count is < 1 or > 10000 ||
                !Valid(i.App, i.Scope, i.Name))) throw new InvalidDataException();
            return items;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private void Write(RecentItem[] items)
    {
        if (items.Length == 0) { File.Delete(file); return; }
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(items, Schema);
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(bytes, Purpose, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string stage = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(stage, encrypted);
            File.Move(stage, file, overwrite: true);
        }
        finally { File.Delete(stage); }
    }
}
