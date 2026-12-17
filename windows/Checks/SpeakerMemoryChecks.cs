using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Clicky;

internal static class SpeakerMemoryChecks
{
    internal static void Run()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "windows", "Clicky", "Clicky.csproj")))
            root = root.Parent;
        if (root == null) throw new Exception("Run speaker memory checks from a Clicky build directory.");
        var folder = Directory.CreateDirectory(Path.Combine(root.FullName, ".tmp", "speaker-names", "memory",
            Guid.NewGuid().ToString("N")));
        string file = Path.Combine(folder.FullName, "names.bin");
        var now = DateTimeOffset.UnixEpoch.AddYears(56);
        var cache = new SpeakerMemory(file, () => now);
        const string email = "person@example.org", roster = "Test Person", alias = "Kari Hansen";
        try
        {
            if (cache.HasNames || cache.Find("Teams", email, roster) != null || cache.HasFile)
                throw new Exception("Reading an empty speaker cache created an identity.");
            if (cache.Remember("Other", email, roster, alias) ||
                cache.Remember("Teams", roster, roster, alias) ||
                cache.Remember("Teams", "Person <person@example.org>", roster, alias) ||
                cache.Remember("Teams", email, "", alias) ||
                cache.Remember("Teams", email, roster, "Name\u202e") ||
                cache.Remember("Teams", email, roster, "Name\n") ||
                cache.Remember("Teams", email, roster, new string('x', 81)) || cache.HasFile)
                throw new Exception("An unscoped or malformed speaker alias was stored.");

            if (!cache.Remember("Teams", email, roster, alias)) throw new Exception("Speaker confirmation failed.");
            var reopened = new SpeakerMemory(file, () => now);
            if (!reopened.HasNames || reopened.Find("Teams", email.ToUpperInvariant(), "TEST PERSON") != alias ||
                reopened.Find("Slack", email, roster) != null || reopened.Find("Teams", email, "New Person") != null ||
                reopened.Find("Teams", "other@example.org", roster) != null)
                throw new Exception("An alias escaped its app, account or visible roster name.");
            byte[] saved = File.ReadAllBytes(file);
            string raw = Encoding.UTF8.GetString(saved);
            if (raw.Contains(email) || raw.Contains(roster) || raw.Contains(alias))
                throw new Exception("A speaker hint was stored in plaintext.");

            now = now.AddDays(89);
            if (cache.Find("Teams", email, roster) != alias || !File.ReadAllBytes(file).SequenceEqual(saved) ||
                !cache.Remember("Slack", email, roster, "Sølvi")) throw new Exception("A lookup refreshed a speaker hint.");
            now = now.AddDays(1);
            if (cache.Find("Teams", email, roster) != null || cache.Find("Slack", email, roster) != "Sølvi")
                throw new Exception("Confirmation expiry crossed app boundaries.");
            if (!cache.Remember("Slack", email, "Other Person", "Lars") ||
                cache.Find("Slack", email, roster) != null || cache.Find("Slack", email, "Other Person") != "Lars")
                throw new Exception("An updated account retained its prior speaker label.");
            now = now.AddDays(-1);
            if (cache.HasNames || cache.HasFile) throw new Exception("A future confirmation was retained.");

            for (int i = 0; i <= 128; i++)
                if (!cache.Remember("Teams", $"test{i}@example.org", roster, alias)) throw new Exception("Speaker save failed.");
            if (cache.Find("Teams", "test0@example.org", roster) != null ||
                cache.Find("Teams", "test1@example.org", roster) != alias ||
                cache.Find("Teams", "test128@example.org", roster) != alias || folder.GetFiles().Length != 1)
                throw new Exception("Speaker memory exceeded its limit or left staging files.");

            Parallel.Invoke(() => cache.Remember("Teams", email, roster, "Anne"),
                () => reopened.Remember("Zoom", email, roster, "Rune"));
            if (cache.Find("Teams", email, roster) != "Anne" || reopened.Find("Zoom", email, roster) != "Rune")
                throw new Exception("Concurrent speaker confirmations overwrote one another.");

            saved[^1] ^= 1;
            File.WriteAllBytes(file, saved);
            if (cache.HasNames || cache.Find("Teams", email, roster) != null ||
                cache.Remember("Teams", email, roster, alias) || !cache.HasFile || !cache.Clear() || cache.HasFile)
                throw new Exception("Damaged speaker memory was accepted, overwritten or could not be cleared.");
            File.WriteAllBytes(file, new byte[131073]);
            if (cache.HasNames || !cache.Clear() || !cache.Clear() || folder.GetFiles().Length > 0)
                throw new Exception("Invalid or already-cleared speaker memory could not be discarded safely.");
        }
        finally { folder.Delete(true); }
    }
}
