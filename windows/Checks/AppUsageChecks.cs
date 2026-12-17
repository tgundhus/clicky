using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class AppUsageChecks
{
    internal static async Task RunAsync()
    {
        const string family = "Example.Writer_abc";
        const string id = family + "!Writer";
        const string writer = @"C:\Apps\Writer\editor.exe";
        const string reader = @"C:\Apps\Reader.exe";
        var sample = new List<AppCatalog.Entry>
        {
            new("Book Reader", "Example.Reader", "", reader, ""),
            new("Word Writer", id, family, "", ""),
            new("Shared", "Example.Shared", "", @"C:\Apps\Shared.exe", ""),
            new("Shared Copy", "Example.Copy", "", @"C:\Apps\SHARED.exe", ""),
            new("Twin", family + "!Twin", family, "", ""),
            new("Twin Copy", family + "!Twin", family, "", ""),
            new("Blocked", "Example.Blocked", "", @"C:\Apps\Blocked.exe", "--unsafe"),
            new("Canvas", "Example.Canvas", "", @"C:\Apps\Canvas.exe", ""),
            new("Canary", "Example.Canary", "", @"C:\Apps\Canary.exe", "")
        };
        for (int number = 0; number < 8; number++)
            sample.Add(new($"Studio {number}", $"Example.Studio{number}", "", $@"C:\Apps\Studio{number}.exe", ""));
        var apps = new AppCatalog(sample);
        sample.Clear();

        if (apps.MatchApp("reader", reader.ToLowerInvariant(), "", "") != "Book Reader" ||
            apps.MatchApp("editor", writer, family, id) != "Word Writer" ||
            apps.MatchApp("reader", @"C:\Unknown\Reader.exe", "", "") != null ||
            apps.MatchApp("editor", reader, "", "") != null ||
            apps.MatchApp("reader", reader, family, "") != null ||
            apps.MatchApp("editor", writer, family, family + "!Other") != null ||
            apps.MatchApp("editor", writer, "WrongFamily", id) != null ||
            apps.MatchApp("editor", writer, family, family + "!Twin") != null ||
            apps.MatchApp("shared", @"C:\Apps\Shared.exe", "", "") != null ||
            apps.MatchApp("blocked", @"C:\Apps\Blocked.exe", "", "") != null)
            throw new Exception("Only a unique indexed executable or verified package and application ID may supply a name.");

        string[] recent = ["Uninstalled", "Blocked", "STUDIO 7", "Studio 7", "Studio 4", "Canary"];
        if (apps.Find("studio") is not ["Studio 0", "Studio 1", "Studio 2", "Studio 3", "Studio 4", "Studio 5"] ||
            apps.Find("studio", recent) is not ["Studio 7", "Studio 4", "Studio 0", "Studio 1", "Studio 2", "Studio 3"] ||
            apps.Find("studio 0", recent) is not ["Studio 0"] ||
            apps.Find("uninstalled", recent).Length != 0 || apps.Find("blocked", recent).Length != 0)
            throw new Exception("Recent apps should only reorder matching suggestions before the six-result limit.");

        if (Companion.ResolveApp(apps, "studio 0", [], recent) is not (["Studio 0"], true) ||
            Companion.ResolveApp(apps, "studio", [], recent).Exact ||
            Companion.ResolveApp(apps, "studio7", [], recent) is not (["Studio 7"], false) ||
            Companion.ResolveApp(apps, "canvay", [], recent) is not (["Canary", "Canvas"], false) ||
            Companion.ResolveApp(apps, "studio", [new("app", "studio", "Canvas")], recent) is not (["Canvas"], true) ||
            Companion.ResolveApp(apps, "canvas", [new("app", "canvas", "Canary")], recent) is not (["Canvas", "Canary"], false))
            throw new Exception("Usage cannot override aliases, resolve conflicts or authorize partial or fuzzy matches.");

        var teams = new AppCatalog.Entry("Microsoft Teams", "MSTeams_8wekyb3d8bbwe!MSTeams", "MSTeams_8wekyb3d8bbwe", "", "");
        var refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookup = Companion.IndexedAppNameAsync(new([teams]), "teams", refresh.Task, default);
        if (lookup.IsCompleted) throw new Exception("Teams shorthand ran before the initial Start refresh finished.");
        refresh.SetResult();
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await Companion.AwaitCatalogAsync(stalled.Task, default, timeoutMs: 10);
            throw new Exception("An incomplete index authorized a lookup.");
        }
        catch (InvalidOperationException error) when (error.InnerException is TimeoutException) { }
        if (stalled.Task.IsCompleted) throw new Exception("A timeout interfered with the shared Start scan.");
        var conflict = new AppCatalog([teams, new("Teams", "Example.Teams", "", reader, "")]);
        var imitation = new AppCatalog([new("Microsoft Teams", teams.Id, "", reader, "")]);
        if (await lookup != "Microsoft Teams" ||
            await Companion.IndexedAppNameAsync(conflict, "teams", null, default) != "teams" ||
            await Companion.IndexedAppNameAsync(imitation, "teams", null, default) != "teams")
            throw new Exception("Only the verified Teams package can supply an unambiguous shorthand.");

        if (await apps.ObserveAppAsync(default, default) != null ||
            await apps.ObserveAppAsync(new(1, Environment.ProcessId, "reader"), default) != null)
            throw new Exception("Missing windows and Glide itself must never count as app visits.");
        try { await apps.ObserveAppAsync(new(1, 2, "reader"), new CancellationToken(true)); }
        catch (OperationCanceledException) { return; }
        throw new Exception("Cancelled app recognition was not stopped.");
    }
}
