using System;
using System.IO;
using System.Threading.Tasks;

namespace Clicky;

internal static class MemoryIntegrationChecks
{
    internal static async Task RunAsync()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "windows", "Clicky", "Clicky.csproj")))
            root = root.Parent;
        if (root == null) throw new Exception("Run memory checks from a Clicky build directory.");
        string path = Path.Combine(root.FullName, ".tmp", "glide-swarm", "memory", Guid.NewGuid().ToString("N"));
        var now = DateTimeOffset.UtcNow;
        var apps = new RecentMemory(path + ".apps", () => now);
        var chats = new RecentMemory(path + ".people", () => now);
        var catalog = new AppCatalog([
            new("Book Reader", "Example.Reader", "", @"C:\Apps\Reader.exe", ""),
            new("Word Writer", "Example.Writer", "", @"C:\Apps\Writer.exe", "")
        ]);
        try
        {
            if (new Preferences() is not { RememberApps: false, RememberRecent: false })
                throw new Exception("Activity memory needs separate opt-ins.");
            await apps.RememberAsync("app", "", "Book Reader");
            now = now.AddMinutes(6);
            await apps.RememberAsync("app", "", "Book Reader");
            now = now.AddMinutes(1);
            await apps.RememberAsync("app", "", "Word Writer");
            now = now.AddMinutes(1);
            await apps.RememberAsync("app", "", "Removed App");
            var reload = new RecentMemory(path + ".apps", () => now);
            await reload.LoadAsync();
            if (Companion.AppChoices(catalog, reload, true) is not [{ Name: "Word Writer" }, { Name: "Book Reader" }] ||
                Companion.AppChoices(catalog, reload, false) is not [{ Name: "Book Reader" }, { Name: "Word Writer" }])
                throw new Exception("App suggestions retained a removed app or ignored recency and frequency.");
            await File.WriteAllTextAsync(path + ".json", "{\"RememberRecent\":true}");
            if (Preferences.Read(path + ".json") is not { RememberRecent: true, RememberApps: false })
                throw new Exception("An older preference enabled a new type of observation.");

            var first = TeamsChat.Workspace("Chat | Johan Hansen | Org | work | Microsoft Teams")!;
            var second = TeamsChat.Workspace("Chat | Johan Hansen | Org | home | Microsoft Teams")!;
            var work = new RecentActivity("teams", first, "Johan Hansen");
            await chats.RememberAsync(work.App, first, work.Name);
            if (Companion.LastTeamsChat(chats, null) != work) throw new Exception("Lost the only workspace.");
            now = now.AddMinutes(1);
            await chats.RememberAsync("teams", second, "Johan Hansen");
            now = now.AddMinutes(1);
            await chats.RememberAsync("teams", second, "Sølvi Nord");
            if (Companion.LastTeamsChat(chats, null) != null ||
                Companion.LastTeamsChat(chats, work) != work ||
                Companion.LastTeamsChat(chats, work with { Scope = second })?.Name != "Sølvi Nord" ||
                Companion.LastTeamsChat(chats, work with { App = "slack" }) != null)
                throw new Exception("Recall crossed Teams accounts or used the wrong active app.");
            await apps.ClearAsync();
            if (apps.Count != 0 || chats.Count != 3) throw new Exception("Clearing apps affected another memory.");
            now = now.AddDays(30);
            if (Companion.LastTeamsChat(chats, work) != null) throw new Exception("An expired contact was suggested.");
        }
        finally
        {
            File.Delete(path + ".apps");
            File.Delete(path + ".people");
            File.Delete(path + ".json");
        }
        Console.WriteLine("App suggestions, opt-in migration, independent clearing and Teams account scoping passed.");
    }
}
