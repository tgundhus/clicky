using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Clicky;

// Only confirmed aliases. Reuse requires a fresh match on the app, account and
// roster name. Neither speaker numbers nor audio are identity evidence here.
internal sealed class SpeakerMemory
{
    private sealed record Entry(string Account, string Roster, string Name, long Confirmed);
    private const int Limit = 128;
    private const long Lifetime = 90 * 24 * 60 * 60;
    private static readonly Lock Gate = new();
    private static readonly byte[] Purpose = "Glide.SpeakerMemory.v1"u8.ToArray();
    private static readonly JsonSerializerOptions Schema = new()
    {
        MaxDepth = 2, AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly string file;
    private readonly Func<DateTimeOffset> clock;

    internal static SpeakerMemory Local { get; } = new();

    internal SpeakerMemory(string? path = null, Func<DateTimeOffset>? clock = null)
    {
        file = Path.GetFullPath(path ?? Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "Clicky", "speaker-names.bin"));
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    internal bool HasFile => File.Exists(file);
    internal bool HasNames => Access().Length > 0;
    internal static bool ValidName(string name) => MeetingRoster.ValidName(name);

    private static string Digest(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToUpperInvariant())));

    private static bool Valid(string app, string identity, string rosterName) =>
        app is "Teams" or "Slack" or "Zoom" or "Webex" or "Discord" &&
        Mailboxes.IsAddress(identity) && ValidName(rosterName);

    internal string? Find(string app, string identity, string rosterName)
    {
        if (!Valid(app, identity, rosterName)) return null;
        string account = Digest($"{app}\0{identity}");
        string roster = Digest(rosterName);
        return Access().FirstOrDefault(entry => entry.Account == account && entry.Roster == roster)?.Name;
    }

    internal bool Remember(string app, string identity, string rosterName, string name)
    {
        if (!Valid(app, identity, rosterName) || !ValidName(name)) return false;
        return Access(new Entry(Digest($"{app}\0{identity}"), Digest(rosterName), name, clock().ToUnixTimeSeconds())).Length > 0;
    }

    internal bool Clear()
    {
        lock (Gate)
        {
            try { File.Delete(file); return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception error) when (Unavailable(error)) { return false; }
        }
    }

    private static bool Unavailable(Exception error) => error is IOException or UnauthorizedAccessException or
        InvalidDataException or CryptographicException or JsonException or System.Security.SecurityException;

    private Entry[] Access(Entry? confirmation = null)
    {
        lock (Gate)
        {
            try
            {
                long now = clock().ToUnixTimeSeconds();
                Entry[] saved = Read();
                var current = saved.Where(entry => entry.Confirmed <= now && entry.Confirmed > now - Lifetime &&
                    entry.Account != confirmation?.Account);
                if (confirmation != null) current = current.Prepend(confirmation);
                Entry[] next = current.Take(Limit).ToArray();
                if (confirmation != null || saved.Length != next.Length) Write(next);
                return next;
            }
            catch (Exception error) when (Unavailable(error)) { return []; }
        }
    }

    private Entry[] Read()
    {
        FileStream stream;
        try { stream = File.OpenRead(file); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return []; }
        using var input = stream;
        if (input.Length is <= 0 or > 131072) throw new InvalidDataException();
        byte[] encrypted = new byte[(int)input.Length];
        input.ReadExactly(encrypted);
        byte[] bytes = ProtectedData.Unprotect(encrypted, Purpose, DataProtectionScope.CurrentUser);
        try
        {
            static bool Hash(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);
            var entries = JsonSerializer.Deserialize<Entry[]>(bytes, Schema);
            if (entries == null || entries.Length > Limit || entries.Any(entry => entry == null ||
                !Hash(entry.Account) || !Hash(entry.Roster) || !ValidName(entry.Name)) ||
                entries.DistinctBy(entry => entry.Account).Count() != entries.Length) throw new InvalidDataException();
            return entries;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private void Write(Entry[] entries)
    {
        if (entries.Length == 0) { File.Delete(file); return; }
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(entries);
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
