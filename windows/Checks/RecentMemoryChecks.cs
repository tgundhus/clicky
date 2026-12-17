using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Clicky;

internal static class RecentMemoryChecks
{
    internal static async Task RunAsync()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "windows", "Clicky", "Clicky.csproj")))
            root = root.Parent;
        if (root == null) throw new Exception("Run recent activity checks from a Clicky build directory.");
        string file = Path.Combine(root.FullName, ".tmp", "screen-plan", "memory", $"{Guid.NewGuid():N}.bin");
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        string first = new('A', 64), second = new('B', 64);
        var cache = new RecentMemory(file, () => now);
        try
        {
            await cache.LoadAsync();
            foreach (string input in new[] { "https://example.org", "example.org:443", "user@example.org", "example.org?key",
                "example.org/a", "localhost", "localhost.net", "service.internal", "dev.lan", "intranet", "printer.local",
                "127.0.0.1", "127.0.0.1.nip.io", "[::1]", "secret.example.com", "sk-value.example.org", "example.com\n" })
                await cache.RememberAsync("web", "", input);
            foreach (string input in new[] { "user@example.org", "Address <user>", "OTP Test", "1234", "Tom\nBrown", "@user",
                "Alice: Hello", "password", "user.name", "example.com", "Eve\u202eB", " Ana", "Ada " })
                await cache.RememberAsync("teams", first, input);
            foreach (string input in new[] { @"C:\Apps\Reader.exe", "Reader.exe", "Reader --debug", "cmd /c exit", "PowerShell",
                "Reader | Draft", "Draft - Reader", "Chat: Hello", "Reader\nTab", "Test\u202eApp", "https://example.org",
                "example.org", "user@example.org", "1Password", "API Key", "Acme Token", "OTP 123456", " Reader", "Reader ",
                "", string.Join(" ", Enumerable.Repeat("Sample", 12)) })
                await cache.RememberAsync("app", "", input);
            await cache.RememberAsync("app", first, "Reader");
            await cache.RememberAsync("web", first, "example.org");
            await cache.RememberAsync("slack", "", "Sam");
            await cache.RememberAsync("teams", new string('G', 64), "Sam");
            await cache.RememberAsync("mail", second, "Sam");
            if (cache.Count != 0 || File.Exists(file)) throw new Exception("Invalid data entered recent activity.");

            await Task.WhenAll(cache.RememberAsync("web", "", "News.Example.org"),
                cache.RememberAsync("teams", second, "Johan Hansen"),
                cache.RememberAsync("teams", first, "Johan Hansen"),
                cache.RememberAsync("slack", first, "Johan Hansen"),
                cache.RememberAsync("mattermost", second, "Åse O’Connor"), cache.LoadAsync());
            if (cache.Count != 5 || cache.Find("teams", first.ToLowerInvariant(), "han").Length != 1 ||
                cache.Find("teams", null, "joh").Length != 2 || cache.Find("teams", "", "").Length != 0 ||
                cache.Find("mattermost", first, "").Length != 0 || cache.Find("web", "", "example").Single().Name != "news.example.org")
                throw new Exception("Recent activity leaked across accounts or lost a concurrent update.");
            byte[] encrypted = await File.ReadAllBytesAsync(file);
            if (Companion.MatchingSites(cache, "news") is not ["news.example.org"] ||
                Companion.MatchingSites(cache, "example").Length != 0 || Companion.MatchingSites(cache, "new").Length != 0)
                throw new Exception("A webpage shortcut resolved to an unrelated host.");
            string raw = Encoding.UTF8.GetString(encrypted);
            if (raw.Contains("Johan") || raw.Contains("example.org") || raw.Contains(first))
                throw new Exception("Unprotected recent activity.");
            now = now.AddMinutes(4);
            await cache.RememberAsync("teams", first, "JOHAN HANSEN");
            byte[] repeated = await File.ReadAllBytesAsync(file);
            if (!encrypted.SequenceEqual(repeated) || cache.Find("teams", first, "").Single().Count != 1)
                throw new Exception("A duplicate observation rewrote the cache.");
            now = now.AddMinutes(1);
            await cache.RememberAsync("teams", first, "Johan Hansen");
            now = now.AddMinutes(1);
            await cache.RememberAsync("teams", first, "Johan Berg");
            var reloaded = new RecentMemory(file, () => now);
            await reloaded.LoadAsync();
            if (reloaded.Find("teams", first, "johan").First() is not { Name: "Johan Hansen", Count: 2 })
                throw new Exception("Visit ranking was lost across restart.");
            now = now.AddDays(10);
            await reloaded.RememberAsync("teams", first, "Johan Lund");
            if (reloaded.Find("teams", first, "Johan").First().Name != "Johan Lund" ||
                reloaded.Find("teams", first, "Johan Hansen").Single().Count != 2)
                throw new Exception("Old visits outranked recent or exact matches.");
            now = now.AddDays(30);
            if (reloaded.Count != 0 || reloaded.Find("teams", first, "Johan").Length != 0)
                throw new Exception("Expired suggestions were still visible in memory.");
            await reloaded.LoadAsync();
            if (File.Exists(file)) throw new Exception("An expired cache remained on disk.");

            await CheckReturnsAsync("web", "", "alpha.example.org", "", "beta.example.org");
            await CheckReturnsAsync("teams", first, "Anna Berg", first, "Johan Hansen");
            await CheckReturnsAsync("teams", first, "Anna Berg", second, "Anna Berg");
            await CheckReturnsAsync("app", "", "Notepad++", "", "Visual Studio Code");
            now = now.AddDays(30);
            await cache.LoadAsync();
            if (cache.Count != 0 || File.Exists(file)) throw new Exception("Expired returns remained on disk.");

            await Task.WhenAll(Enumerable.Range(0, 130).Select(i => cache.RememberAsync("web", "", $"site{i}.example.org")));
            await cache.RememberAsync("web", "", "latest.example.org");
            if (cache.Count != 128 || cache.Find("web", "", "latest").Length != 1)
                throw new Exception("The latest visit lost an eviction tie.");
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < 1000; i++) _ = cache.Find("web", "", "site");
            double elapsed = timer.Elapsed.TotalMilliseconds;
            await cache.RememberAsync("app", "", "Acme Reader");
            if (cache.Count != 128 || cache.Find("app", "", "Reader") is not [{ Name: "Acme Reader" }])
                throw new Exception("A new app did not replace an older entry.");
            var queued = Enumerable.Range(0, 6).Select(i => cache.RememberAsync("app", "", $"Example {i}")).ToArray();
            var clearing = cache.ClearAsync();
            if (cache.Count != 0) throw new Exception("Clear left stale suggestions visible.");
            await Task.WhenAll(queued.Append(clearing));
            if (cache.Count != 0 || File.Exists(file)) throw new Exception("A queued update restored cleared activity.");
            await cache.RememberAsync("web", "", "sample.example.org");
            var broken = await File.ReadAllBytesAsync(file);
            broken[^1] ^= 1;
            await File.WriteAllBytesAsync(file, broken);
            try { await cache.LoadAsync(); throw new Exception("Damaged cache accepted."); }
            catch (InvalidOperationException e) when (!e.Message.Contains(file)) { }
            if (cache.Count != 0) throw new Exception("Stale activity survived corruption.");
            await cache.ClearAsync();
            Console.WriteLine($"Recent activity checks passed. 128 entries, mean search {elapsed / 1000:F4} ms.");

            async Task CheckReturnsAsync(string app, string scope, string name, string otherScope, string otherName)
            {
                await cache.RememberAsync(app, scope, name);
                now = now.AddSeconds(10);
                var intervening = cache.RememberAsync(app, otherScope, otherName);
                now = now.AddSeconds(10);
                await Task.WhenAll(intervening, cache.RememberAsync(app, scope, name.ToUpperInvariant()));
                var restored = new RecentMemory(file, () => now);
                await restored.LoadAsync();
                var latest = restored.Find(app, null, "").MaxBy(item => item.Seen);
                if (latest == null || latest.Name != name || latest.Scope != scope || latest.Count != 1 || latest.Seen != now ||
                    restored.Find(app, otherScope, otherName).Single().Count != 1)
                    throw new Exception($"A return to a recent {app} lost its timestamp or inflated its visit count.");
                var saved = await File.ReadAllBytesAsync(file);
                if (Encoding.UTF8.GetString(saved).Contains(name)) throw new Exception("Unencrypted recent label.");
                now = now.AddSeconds(10);
                await restored.RememberAsync(app, scope, name);
                await new RecentMemory(file, () => now).RememberAsync(app, scope, name);
                var unchanged = await File.ReadAllBytesAsync(file);
                if (!saved.SequenceEqual(unchanged))
                    throw new Exception("A repeated observation after a return rewrote the cache.");
            }
        }
        finally { File.Delete(file); }
    }
}
