using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Clicky;

internal static class AppSearchChecks
{
    internal static async Task RunAsync()
    {
        static WorkflowApp Resolve(string name) => WorkflowApp.Resolve(name, new AppCatalog([]), new Preferences(), true);
        const string request = "Find the History button across Calculator and Notepad";
        var apps = AppSearch.Parse(request, Resolve, out string label);
        if (label != "history" || apps is not [{ Name: "Calculator" }, { Name: "Notepad" }] ||
            AppSearch.Parse("Finn Søk på tvers av Filutforsker, Kalkulator og Notisblokk", Resolve, out string local) is not
                [{ Name: "File Explorer" }, { Name: "Calculator" }, { Name: "Notepad" }] || local != "søk" ||
            AppSearch.Parse("Find History in Calculator", Resolve, out _) != null)
            throw new Exception("The app search label, order or routing changed.");
        foreach (string invalid in new[] {
            "Find History across Calculator", "Find History across Calculator and Kalkulator",
            "Find Password across Notepad and Calculator", "Find Search across Calculator and Notepad then click Send",
            "Find Search across Notepad,,Calculator", "Find Search across Calculator, Notepad and MissingApp",
            "Find Search across Calculator or Notepad", "Find Search across Calculator and open Notepad"
        })
        {
            try { AppSearch.Parse(invalid, Resolve, out _); }
            catch (InvalidOperationException) { continue; }
            throw new Exception("A malformed app search escaped preflight.");
        }

        var desktop = new WorkflowRunChecks.Surface();
        var plan = WorkflowPlan.Parse("Find Search then " + request, desktop.Active, new AppCatalog([]), new Preferences(), []);
        if (plan?.Steps is not [{ Kind: StepKind.Wait }, { Kind: StepKind.SearchApps, Value: "history" }])
            throw new Exception("The workflow parser split the list of apps into separate commands.");
        var receipt = await new WorkflowRunner(desktop).RunAsync(plan, desktop.Active, (_, _) => { }, default);
        if (receipt.Failure != null || receipt.Verified != 2 || receipt.Target != desktop.Active ||
            receipt.Point != desktop.Located || !desktop.Sent.SequenceEqual(["Calculator"]))
            throw new Exception("The workflow runner did not return the matching app and bounds.");

        desktop = new();
        var visited = new List<Destination>();
        Task<(Destination Target, Rect Bounds)> Search(CancellationToken token = default) =>
            AppSearch.ReachAsync(apps, label, desktop, desktop.Active, visited.Add, _ => { }, token);
        var result = await Search();
        if (result.Target != desktop.Active || result.Bounds != desktop.Located ||
            !desktop.Sent.SequenceEqual(["Calculator"]) || !visited.SequenceEqual([desktop.Active]))
            throw new Exception("App search continued after the first match.");

        desktop = new();
        visited.Clear();
        int reads = 0;
        desktop.Find = name => name == label && desktop.Active.Name == "Notepad" && ++reads >= 2 ? desktop.Located : null;
        result = await Search();
        if (result.Target != desktop.Active || result.Bounds != desktop.Located ||
            !desktop.Sent.SequenceEqual(["Calculator", "Notepad"]) || !visited.Select(app => app.Name).SequenceEqual(desktop.Sent))
            throw new Exception("App search skipped a destination or repeated a launch.");

        foreach (bool ambiguous in new[] { false, true })
        {
            desktop = new();
            desktop.Find = _ =>
            {
                if (ambiguous) throw new InvalidOperationException("Ambiguous control.");
                desktop.Active = new Destination(100, 372, "Other");
                return desktop.Located;
            };
            try { await Search(); throw new Exception("App search accepted uncertain evidence."); }
            catch (InvalidOperationException) { }
            if (!desktop.Sent.SequenceEqual(["Calculator"])) throw new Exception("App search continued after lost evidence.");
        }

        desktop = new();
        using var stop = new CancellationTokenSource();
        desktop.Find = _ => { stop.Cancel(); return null; };
        try { await Search(stop.Token); throw new Exception("App search ignored cancellation."); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        if (!desktop.Sent.SequenceEqual(["Calculator"])) throw new Exception("App search switched after cancellation.");
    }
}
