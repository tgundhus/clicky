using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using System.Text.Json;
using System.Threading;

namespace Clicky;

// New Outlook stores a local account list in its settings. The schema can change,
// so treat it as an optional source of suggestions, never a sign-in check.
internal static class OutlookProfiles
{
    private const int MaxBytes = 1024 * 1024;

    internal static IEnumerable<MailShortcut> Read(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.DoNotVerify);
            if (!Path.IsPathFullyQualified(local) || !char.IsAsciiLetter(local[0])) return [];
            string root = Path.GetPathRoot(local)!;
            if (new DriveInfo(root).DriveType != DriveType.Fixed) return [];

            string path = Path.Combine(local, "Microsoft", "Olk", "UserSettings.json");
            string current = root;
            foreach (string part in path[root.Length..].Split(Path.DirectorySeparatorChar))
            {
                token.ThrowIfCancellationRequested();
                current = Path.Combine(current, part);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return [];
            }

            using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            return ReadSettings(file, token);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException
            or ArgumentException or NotSupportedException) { return []; }
    }

    internal static MailShortcut[] ReadSettings(Stream file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long length = file.Length;
        if (length is <= 0 or > MaxBytes) return [];
        byte[] settings = new byte[(int)length];
        try
        {
            file.ReadExactly(settings);
            token.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> data = settings;
            if (data.StartsWith("\uFEFF"u8)) data = data[3..];
            var reader = new Utf8JsonReader(data);
            if (!reader.Read() || !Mailboxes.ReadField(ref reader, "AccountLocalBackup"u8)
                || !Mailboxes.ReadField(ref reader, "Json"u8)
                || reader.TokenType != JsonTokenType.String) return [];

            // Json is an escaped string. Decode into a clearable buffer instead of retaining
            // account configuration in an immutable string. Ignore aliases and identity caches.
            byte[] accounts = new byte[reader.ValueSpan.Length];
            try
            {
                int count = reader.CopyString(accounts);
                while (reader.Read()) { } // Reject a truncated or concurrently rewritten file.
                using var payload = JsonDocument.Parse(accounts.AsMemory(0, count));
                var root = payload.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("accounts", out var list)
                    || list.ValueKind != JsonValueKind.Array) return [];

                var found = new List<MailShortcut>();
                var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in list.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("emailAddress", out var value)
                        || value.ValueKind != JsonValueKind.String) continue;
                    string address;
                    try { address = value.GetString()!; }
                    catch (InvalidOperationException) { continue; } // Invalid Unicode in this one account.
                    if (Mailboxes.IsAddress(address) && known.Add(address)) found.Add(Mailboxes.Hint(address, "Outlook"));
                    if (found.Count == 128) break;
                }
                return found.ToArray();
            }
            finally { Array.Clear(accounts); }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or IOException) { return []; }
        finally { Array.Clear(settings); }
    }
}
