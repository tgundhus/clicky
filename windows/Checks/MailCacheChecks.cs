using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Clicky;

internal static class MailCacheChecks
{
    public static async Task RunAsync()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "windows", "Clicky", "Clicky.csproj")))
            root = root.Parent;
        if (root == null) throw new Exception("Run mailbox cache checks from a Clicky build directory.");
        string file = Path.Combine(root.FullName, ".tmp", "mailcache", $"{Guid.NewGuid():N}.bin");
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var gmail = new MailShortcut("Gmail", "test+alias@example.org");
        var outlook = new MailShortcut("Outlook", "user@example.org");
        var uppercase = gmail with { Address = gmail.Address.ToUpperInvariant() };
        var cache = new MailCache(file, () => now);
        try
        {
            await cache.LoadAsync();
            if (cache.Entries.Length != 0 || File.Exists(file)) throw new Exception("Empty cache created a file.");
            await cache.RememberAsync([gmail, uppercase, new("Other", "bad@example.org"),
                new("Gmail", "Display <bad@example.org>"), new("Outlook", "bad@example.org\n")]);
            if (cache.Entries.Single() != gmail) throw new Exception("Invalid or duplicate mailbox persisted.");
            byte[] original = await File.ReadAllBytesAsync(file);
            string raw = Encoding.UTF8.GetString(original);
            if (raw.Contains(gmail.Address) || raw.Contains(gmail.Provider)) throw new Exception("Plaintext mailbox hint.");
            now = now.AddSeconds(15);
            await cache.RememberAsync([uppercase]);
            byte[] repeated = await File.ReadAllBytesAsync(file);
            if (!original.SequenceEqual(repeated)) throw new Exception("Redundant cache rewrite.");
            await Task.WhenAll(cache.LoadAsync(), cache.RememberAsync([outlook]), cache.RememberAsync([gmail]));
            var snapshot = cache.Entries;
            snapshot[0] = outlook;
            if (cache.Entries.Length != 2 || !cache.Entries.Contains(gmail)) throw new Exception("Lost mailbox update.");

            now = now.AddDays(29);
            await cache.RememberAsync([gmail]);
            now = now.AddDays(1);
            if (cache.Entries.Single() != gmail) throw new Exception("Inactive mailbox did not expire after 30 days.");
            var reloaded = new MailCache(file, () => now);
            await reloaded.LoadAsync();
            if (reloaded.Entries.Single() != gmail) throw new Exception("Last seen time did not survive a restart.");
            await reloaded.ForgetAsync(uppercase.Address);
            if (File.Exists(file) || reloaded.Entries.Length != 0) throw new Exception("Mailbox was not forgotten.");

            await cache.RememberAsync(Enumerable.Range(0, 128).Select(index =>
                new MailShortcut("Outlook", $"sample{index}@example.org")).ToArray());
            var latest = new MailShortcut("Outlook", "zz-latest@example.org");
            await cache.RememberAsync([latest]);
            if (cache.Entries.Length != 128 || !cache.Entries.Contains(latest))
                throw new Exception("A new mailbox lost a same-minute eviction tie.");
            var saved = await File.ReadAllBytesAsync(file);
            await cache.RememberAsync([latest]);
            var refreshed = await File.ReadAllBytesAsync(file);
            if (!saved.SequenceEqual(refreshed)) throw new Exception("Full cache rewritten.");
            now = now.AddMinutes(1);
            await cache.RememberAsync([gmail]);
            if (cache.Entries.Length != 128 || cache.Entries[0] != gmail) throw new Exception("Incorrect cache eviction.");
            now = now.AddDays(30);
            await cache.LoadAsync();
            if (cache.Entries.Length != 0 || File.Exists(file)) throw new Exception("Expired data was not removed.");

            await cache.RememberAsync([gmail, outlook]);
            await cache.ForgetAsync(gmail.Address);
            if (cache.Entries.Single() != outlook) throw new Exception("Forget removed an unrelated address.");
            byte[] corrupted = await File.ReadAllBytesAsync(file);
            corrupted[^1] ^= 1;
            await File.WriteAllBytesAsync(file, corrupted);
            try
            {
                await cache.LoadAsync();
                throw new Exception("Damaged cache was accepted.");
            }
            catch (InvalidOperationException error) when (!error.Message.Contains(file)) { }
            if (cache.Entries.Length != 0) throw new Exception("Damaged cache exposed stale hints.");
            await cache.ClearAsync();
            if (File.Exists(file)) throw new Exception("Clear failed to remove the unreadable file.");
            Directory.CreateDirectory(file);
            try
            {
                foreach (Func<Task> operation in new Func<Task>[] { cache.LoadAsync, cache.ClearAsync })
                {
                    try
                    {
                        await operation();
                        throw new Exception("An inaccessible cache was treated as absent.");
                    }
                    catch (InvalidOperationException error) when (!error.Message.Contains(file))
                    {
                        if (operation == cache.ClearAsync && !error.Message.Contains("couldn’t clear"))
                            throw new Exception("Failed deletion should explicitly say the cache could not be cleared.");
                    }
                }
            }
            finally { Directory.Delete(file); }
            Console.WriteLine("Protected mailbox cache checks passed.");
        }
        finally { File.Delete(file); }
    }
}
