using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace Clicky;

internal static class NameMemoryChecks
{
    public static async Task RunAsync()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "windows", "Clicky", "Clicky.csproj")))
            root = root.Parent;
        if (root == null) throw new Exception("Run the name checks from a Clicky build directory.");
        string folder = Path.Combine(root.FullName, ".tmp", "rust", "names");
        string file = Path.Combine(folder, $"{Guid.NewGuid():N}.db");
        try
        {
            var memory = new NameMemory(file);
            await memory.LoadAsync();
            if (File.Exists(file) || memory.Entries.Length != 0) throw new Exception("Opened an unexpected database.");

            var contact = new NameMapping("Mattermost", "Alternate name", "Åsa Example");
            var application = new NameMapping("app", "Alternate name", "Sample Viewer");
            await Task.WhenAll(memory.SaveAsync(contact), memory.SaveAsync(application));
            var corrected = contact with { Alias = "ALTERNATE NAME", Name = "Åsa Jensen" };
            await memory.SaveAsync(corrected);
            await memory.RemoveAsync(contact);
            var reloaded = new NameMemory(file);
            await reloaded.LoadAsync();
            if (reloaded.Entries.Length != 2 || !reloaded.Entries.Contains(corrected) || !reloaded.Entries.Contains(application))
                throw new Exception("Corrections must survive restart and preserve scope.");
            var snapshot = reloaded.Entries;
            snapshot[0] = contact;
            if (reloaded.Entries.Contains(contact)) throw new Exception("A caller modified the in-memory index.");

            string database = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file));
            foreach (string secret in new[] { application.Alias, application.Name, corrected.Alias, corrected.Name, contact.Name })
                if (database.Contains(secret)) throw new Exception("Plaintext in name database.");
            await Reject(memory.SaveAsync(contact with { Scope = "unknown" }));
            await Reject(memory.SaveAsync(contact with { Name = "Example (Work)" }));
            var scoped = new NameMapping("Mattermost", "Jamie", "@jamie") { Workspace = "https://chat.example.org/team" };
            var second = scoped with { Name = "@jamie2", Workspace = "https://chat.example.org/other" };
            await memory.SaveAsync(scoped);
            await memory.SaveAsync(second);
            await memory.LoadAsync();
            if (!memory.ForWorkspace(scoped.Workspace).Contains(scoped) ||
                memory.ForWorkspace(scoped.Workspace).Contains(second) || memory.ForWorkspace(null).Contains(scoped))
                throw new Exception("The wrong workspace supplied a saved username.");
            var personal = new NameMapping("contact", corrected.Alias, "Øyvind Hansen");
            await memory.SaveAsync(personal);
            await memory.LoadAsync();
            var known = memory.ForWorkspace(null);
            if (!known.Contains(personal) || !known.Contains(corrected) || !known.Contains(application) ||
                Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file)).Contains(personal.Name))
                throw new Exception("A contact was not protected or replaced a scoped alias.");
            foreach (string process in new[] { "ms-teams", "Slack", "olk", "Gmail", "Mattermost", "Discord", "Battle.net", "Notepad" })
            {
                string? channel = MessagePolicy.Channel(process);
                string hints = SpeechTerms.Prompt(channel, null, [], known, "", "") ?? "";
                if (hints.Contains(personal.Name) != (process != "Notepad") ||
                    hints.Contains(corrected.Name) != (process == "Mattermost") || hints.Contains(personal.Alias))
                    throw new Exception("Contact spelling hints escaped their channel.");
            }
            await Reject(memory.SaveAsync(personal with { Workspace = scoped.Workspace }));
            await Reject(memory.SaveAsync(personal with { Name = "@jamie" }));
            await memory.RemoveAsync(personal);
            await memory.RemoveAsync(scoped);
            await memory.RemoveAsync(second);
            await Reject(memory.SaveAsync(scoped with { Workspace = "invalid" }));
            foreach (string invalid in new[] { " ", "name\nmessage", "https://example.org", @"C:\Sample.exe", new string('A', 81) })
                await Reject(memory.SaveAsync(contact with { Alias = invalid }));

            await memory.RemoveAsync(corrected);
            if (memory.Entries.Length != 1 || memory.Entries[0] != application) throw new Exception("Removed another scope.");

            // Fill the remaining slots with encrypted test records, without exposing plaintext to SQL.
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    WITH RECURSIVE slots(value) AS (
                        SELECT 1 UNION ALL SELECT value + 1 FROM slots WHERE value < 127
                    )
                    INSERT INTO names(payload) SELECT payload FROM names, slots;
                    """;
                command.ExecuteNonQuery();
                await Reject(memory.SaveAsync(contact));
                command.CommandText = "UPDATE names SET payload = X'00'";
                command.ExecuteNonQuery();
            }
            await Reject(memory.LoadAsync());
            if (memory.Entries.Length != 0) throw new Exception("An unreadable record left stale names cached.");
            await memory.ClearAsync();
            await reloaded.LoadAsync();
            if (reloaded.Entries.Length != 0) throw new Exception("Cleared mappings survived restart.");
            Console.WriteLine("Protected local name memory checks passed.");
        }
        finally { File.Delete(file); }
    }

    private static async Task Reject(Task operation)
    {
        try { await operation; }
        catch (InvalidOperationException) { return; }
        throw new Exception("Name memory accepted invalid data.");
    }
}
