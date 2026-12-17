using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Clicky;

internal static class BaselineChecks
{
    public static async Task RunAsync()
    {
        var saved = new NameMapping("Mattermost", "Alex", "Alex Example");
        var mailbox = new MailShortcut("Gmail", "somebody@example.org");
        static Baseline Preview(string json) => Baseline.Parse(json, ["Reader"], [], []);
        var empty = Preview("""{"mailboxes":[],"names":[]}""");
        if (empty.Mail.Length + empty.Names.Length + empty.Skipped != 0) throw new Exception("Empty baseline added data.");
        var preview = Baseline.Parse("""
            {
              "mailboxes": [
                {"provider":"Gmail","address":"Somebody@example.org"},
                {"provider":"Outlook","address":"other+tag@example.org"},
                {"provider":"Outlook","address":"OTHER+tag@example.org"}
              ],
              "names": [
                {"scope":"Mattermost","alias":"alex","name":"Different Person"},
                {"scope":"Mattermost","alias":"Ase","name":"Åse Nord"},
                {"scope":"app","alias":"Alex","name":"reader"},
                {"scope":"app","alias":"ALEX","name":"Reader"},
                {"scope":"app","alias":"Unknown","name":"Missing App"}
              ]
            }
            """, ["Reader"], [mailbox], [saved]);
        if (preview.Mail is not [{ Address: "other+tag@example.org" }] ||
            preview.Names is not [{ Name: "Åse Nord" }, { Name: "Reader" }] || preview.Skipped != 5)
            throw new Exception("Baseline did not preserve current mappings or resolve Start names.");

        foreach (string invalid in new[]
        {
            "", "null", "{}", new string('a', 32769),
            """{"mailboxes":[],"names":null}""",
            """{"mailboxes":null,"names":[]}""",
            """{"mailboxes":[null],"names":[]}""",
            """{"mailboxes":[],"names":[null]}""",
            """{"mailboxes":[],"names":[{"scope":"app","alias":"X","alias":"Y","name":"Reader"}]}""",
            """{"mailboxes":[],"names":[{"scope":"app","alias":"\ud800","name":"Reader"}]}""",
            """{"mailboxes":[],"names":[],"token":"sensitive"}""",
            """{"mailboxes":[],"names":[],"names":[]}""",
            """{"mailboxes":[],"names":[{"scope":"app","alias":"a","name":"C:\\reader.exe"}]}""",
            """{"mailboxes":[],"names":[{"scope":"app","alias":"a","name":"https://example.org"}]}""",
            """{"mailboxes":[],"names":[{"scope":"app","alias":"sk-sensitive","name":"Reader"}]}""",
            """{"mailboxes":[],"names":[{"scope":"app","alias":"a","name":"Reader","arguments":""}]}""",
            """{"mailboxes":[],"names":[{"scope":"chat","alias":"a","name":"Person"}]}""",
            """{"mailboxes":[],"names":[{"scope":"Mattermost","alias":"a","name":"One"},{"scope":"Mattermost","alias":"A","name":"Two"}]}""",
            """{"mailboxes":[{"provider":"Gmail","address":"test@example.org?send"}],"names":[]}""",
            """{"mailboxes":[{"provider":"Other","address":"test@example.org"}],"names":[]}""",
            """{"mailboxes":[{"provider":"Gmail","address":[["test@example.org"]]}],"names":[]}"""
        })
        {
            try { Preview(invalid); }
            catch (InvalidOperationException error) when (!error.Message.Contains("sensitive")) { continue; }
            throw new Exception("The importer accepted invalid metadata.");
        }

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "windows", "Clicky", "Clicky.csproj")))
            root = root.Parent;
        if (root == null) throw new Exception("Run the baseline checks from a Clicky build directory.");
        string file = Path.Combine(root.FullName, ".tmp", "connect", "baseline", $"{Guid.NewGuid():N}.db");
        try
        {
            var memory = new NameMemory(file);
            await memory.AddNewAsync([saved]);
            try
            {
                await memory.AddNewAsync([preview.Names[0], saved with { Alias = "alex", Name = "Other Person" }]);
                throw new Exception("An import overwrote an approved name.");
            }
            catch (InvalidOperationException) { }
            await memory.LoadAsync();
            if (memory.Entries.Single() != saved) throw new Exception("A conflicting import partially committed.");
            await memory.AddNewAsync(preview.Names);
            await memory.AddNewAsync(preview.Names);
            await memory.LoadAsync();
            if (memory.Entries.Length != 3 || !memory.Entries.Contains(saved) || preview.Names.Except(memory.Entries).Any())
                throw new Exception("Baseline additions must be repeatable and scoped.");
        }
        finally { File.Delete(file); }
        Console.WriteLine("Baseline preview and transactional import checks passed.");
    }
}
