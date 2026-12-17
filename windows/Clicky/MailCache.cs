using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal sealed class MailCache
{
    private sealed record Hint(string Provider, string Address, long SeenMinute);
    private const int Limit = 128;
    private const int Lifetime = 30 * 24 * 60;
    private static readonly byte[] Purpose = "Glide.MailCache.v1"u8.ToArray();
    private static readonly JsonSerializerOptions Schema = new()
    {
        MaxDepth = 2, AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly SemaphoreSlim Gate = new(1);
    private readonly string file;
    private readonly Func<DateTimeOffset> clock;
    private volatile Hint[] snapshot = [];

    public MailCache() : this(Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "Clicky", "mail-cache.bin"), () => DateTimeOffset.UtcNow) { }

    internal MailCache(string file, Func<DateTimeOffset> clock)
    {
        this.file = Path.GetFullPath(file);
        this.clock = clock;
    }

    // Repeated observations within one minute do not cause another disk write.
    private long Now => clock().ToUnixTimeSeconds() / 60;
    private static bool Fresh(Hint hint, long now) => hint.SeenMinute <= now && hint.SeenMinute > now - Lifetime;
    private static bool Valid(string provider, string address) =>
        provider is "Gmail" or "Outlook" && Mailboxes.IsAddress(address);

    internal MailShortcut[] Entries
    {
        get
        {
            long now = Now;
            return snapshot.Where(hint => Fresh(hint, now))
                .Select(hint => new MailShortcut(hint.Provider, hint.Address)).ToArray();
        }
    }

    internal Task LoadAsync() => UpdateAsync();
    internal Task RememberAsync(MailShortcut[] entries) => UpdateAsync((MailShortcut[])entries.Clone());
    internal Task ForgetAsync(string address) => UpdateAsync(forget: address);
    internal Task ClearAsync() => UpdateAsync(clear: true);

    private async Task UpdateAsync(MailShortcut[]? entries = null, string? forget = null, bool clear = false)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            snapshot = await Task.Run(() =>
            {
                if (clear)
                {
                    // File.Exists also returns false when the path is inaccessible.
                    // Only report success for a deleted or already absent cache.
                    try { File.Delete(file); }
                    catch (DirectoryNotFoundException) { }
                    return Array.Empty<Hint>();
                }
                long now = Now;
                Hint[] previous = Read();
                var known = new Dictionary<string, Hint>(StringComparer.OrdinalIgnoreCase);
                foreach (var hint in previous)
                    if (Fresh(hint, now)) known.TryAdd(hint.Address, hint);
                if (forget != null) known.Remove(forget);
                var observed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in entries ?? [])
                {
                    if (entry == null || !Valid(entry.Provider, entry.Address)) continue;
                    // Retain the original spelling when multiple windows expose the same account.
                    string address = known.TryGetValue(entry.Address, out var current) ? current.Address : entry.Address;
                    known[address] = new Hint(entry.Provider, address, now);
                    observed.Add(address);
                }
                // A minute-level timestamp can tie. Keep the latest scan ahead of
                // older entries, then use the same stable ordering on disk and reload.
                if (known.Count > Limit)
                {
                    var evicted = known.Values.Where(item => !observed.Contains(item.Address))
                        .OrderBy(item => item.SeenMinute).ThenByDescending(item => item.Address, StringComparer.OrdinalIgnoreCase)
                        .Take(known.Count - Limit).ToArray();
                    foreach (var item in evicted) known.Remove(item.Address);
                }
                var next = known.Values.OrderByDescending(hint => hint.SeenMinute)
                    .ThenBy(hint => hint.Address, StringComparer.OrdinalIgnoreCase).Take(Limit).ToArray();
                if (!next.SequenceEqual(previous)) Write(next);
                return next;
            }).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or CryptographicException or JsonException or System.Security.SecurityException)
        {
            snapshot = [];
            if (clear) throw new InvalidOperationException("Glide couldn’t clear the mailbox cache. Check file access and try again.");
            throw new InvalidOperationException("Glide couldn’t read or update saved mailbox hints. Try clearing the cache.");
        }
        finally { Gate.Release(); }
    }

    private Hint[] Read()
    {
        FileStream stream;
        try { stream = File.OpenRead(file); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return []; }
        using var input = stream;
        if (input.Length is <= 0 or > 131072) throw new InvalidDataException();
        byte[] encrypted = new byte[(int)input.Length];
        input.ReadExactly(encrypted);
        byte[] bytes = ProtectedData.Unprotect(encrypted, Purpose, DataProtectionScope.CurrentUser);
        var hints = JsonSerializer.Deserialize<Hint[]>(bytes, Schema);
        if (hints == null || hints.Length > Limit || hints.Any(hint => hint == null || !Valid(hint.Provider, hint.Address)))
            throw new InvalidDataException();
        return hints;
    }

    private void Write(Hint[] hints)
    {
        if (hints.Length == 0) { File.Delete(file); return; }
        byte[] encrypted = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(hints),
            Purpose, DataProtectionScope.CurrentUser);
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
