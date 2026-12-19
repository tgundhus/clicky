using System;
using System.Threading.Tasks;

namespace Clicky;

internal static class OutlookWindowChecks
{
    internal static async Task RunAsync()
    {
        const string family = "Microsoft.OutlookForWindows_8wekyb3d8bbwe";
        const string appId = family + "!Microsoft.OutlookforWindows";
        var catalog = new AppCatalog([new("Outlook", appId, family, "", "")]);
        var app = WorkflowApp.NewOutlook(catalog) ?? throw new Exception("Outlook app missing.");
        const string image = @"C:\WindowsApps\Outlook\olk.exe";
        if (!app.MatchesIdentity(image, family, appId, "Outlook Host") ||
            app.MatchesIdentity(image, family, appId, "Other") ||
            app.MatchesIdentity(@"C:\Other.exe", family, appId, "Outlook Host") ||
            app.MatchesIdentity(image, family, "wrong", "Outlook Host"))
            throw new Exception("An unrelated window matched Outlook.");
        var popup = new Destination(88, 10, "olk");
        var main = new Destination(99, 10, "olk");
        var foreground = popup;
        int activations = 0;
        async Task<Destination> Resolve(params Destination[] windows) =>
            await app.OpenAsync(foreground, () => foreground, _ => true,
                _ => throw new Exception("Unexpected launch."), default,
                _ => Task.FromResult(WorkflowApp.Frontmost(windows)),
                (target, _) => { activations++; foreground = target; return Task.CompletedTask; });
        if (await Resolve(main) != main || await Resolve(main) != main || activations != 1)
            throw new Exception("The active pop-out hid the main Outlook window.");
        var second = main with { Window = 100 };
        if (await Resolve(main, second) != main || activations != 1 ||
            await Resolve(second, main) != second || activations != 2)
            throw new Exception("With two main Outlook windows, the one in front was not used.");
    }
}
