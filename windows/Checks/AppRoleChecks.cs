using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Clicky;

internal static class AppRoleChecks
{
    public static async Task RunAsync()
    {
        var aliases = AppRoles.All.SelectMany(role => role.Aliases).ToArray();
        if (AppRoles.All.Length != 18 || aliases.Distinct(StringComparer.OrdinalIgnoreCase).Count() != aliases.Length)
            throw new Exception("App roles must be eighteen distinct kinds with unique aliases.");
        if (AppRoles.Named("my browser") is not { Id: "browser" } || AppRoles.Named("the browser") is not { Id: "browser" }
            || AppRoles.Named("nettleseren") is not { Id: "browser" } || AppRoles.Named("Browser app") is not { Id: "browser" })
            throw new Exception("Browser phrases must resolve to the browser role.");
        if (AppRoles.Named("my files") is not { Id: "files", Builtin: "file explorer" })
            throw new Exception("Files must resolve to the built-in file explorer.");
        if (AppRoles.Named("chrome") != null || AppRoles.Named("browser stack") != null || AppRoles.Named("") != null)
            throw new Exception("Exact app names and near misses must not become roles.");

        var chrome = new AppCatalog.Entry("Google Chrome", "Synthetic.chrome.exe", "",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe", "");
        var firefox = new AppCatalog.Entry("Firefox", "Synthetic.firefox.exe", "", @"C:\Apps\firefox.exe", "");
        var dots = new AppCatalog.Entry("Dots", "Example.Dots_publisher!App", "Example.Dots_publisher", "", "");
        var apps = new AppCatalog([chrome, firefox, dots]);
        var browser = AppRoles.All.Single(role => role.Id == "browser");
        var mail = AppRoles.All.Single(role => role.Id == "mail");

        string? ProgId(string key) => key switch { "https" => "ChromeHTML", "mailto" => "DotsMail", _ => "Unknown.Thing" };
        (string? Executable, string? AppId) Handler(string id) => id switch
        {
            "ChromeHTML" => (chrome.Target, null),
            "DotsMail" => (null, dots.Id),
            _ => (null, null)
        };
        if (AppRoles.DefaultApp(browser, apps, ProgId, Handler) != "Google Chrome" || AppRoles.DefaultApp(mail, apps, ProgId, Handler) != "Dots")
            throw new Exception("A Windows default must map to its catalog display name.");
        if (AppRoles.DefaultApp(browser, apps, _ => "Unknown.Thing", Handler) != null)
            throw new Exception("An unknown ProgId must not map to an app.");
        if (AppRoles.DefaultApp(browser, apps, _ => @"Chrome\HTML", Handler) != null)
            throw new Exception("A ProgId with a path separator must be rejected.");
        if (AppRoles.DefaultApp(browser, apps, _ => "ChromeHTML", (_) => (@"C:\Missing\missing.exe", null)) != null)
            throw new Exception("An executable outside the catalog must not become a default.");

        if (AppRoles.Installed(browser, apps) is not ["Google Chrome", "Firefox"]
            || AppRoles.Installed(browser, apps, "Firefox") is not ["Firefox", "Google Chrome"]
            || AppRoles.Installed(browser, apps, "Google Chrome") is not ["Google Chrome", "Firefox"]
            || AppRoles.Installed(browser, apps, "Not Installed") is not ["Google Chrome", "Firefox"])
            throw new Exception("Installed alternatives must put the default first and include only catalog apps.");

        var localized = new AppCatalog([new AppCatalog.Entry("Mediespiller", "Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic",
            "Microsoft.ZuneMusic_8wekyb3d8bbwe", "", "")]);
        var music = AppRoles.All.Single(role => role.Id == "music");
        if (AppRoles.Installed(music, localized) is not ["Mediespiller"] || music.Extension is not null)
            throw new Exception("A packaged role app must show its local name and music must not claim .mp3.");

        if (Companion.ResolveApp(apps, "Google Chrome", []) is not (["Google Chrome"], true))
            throw new Exception("An exact app name must still resolve directly.");

        using var model = new IntentModel();
        if (await AppRoles.InferAsync(model, "browser", default) != null)
            throw new Exception("A cold role model must abstain without loading Veya.");
        if (!ModelInstaller.VeyaInstalled)
        {
            Console.WriteLine("Role model checks skipped. Install Veya first.");
            return;
        }
        await model.WarmAsync();
        var misses = new List<string>();
        foreach ((string phrase, string? expected) in new (string, string?)[] {
            ("open something to browse the web", "browser"), ("open a place to take notes", "notes"),
            ("open my pdf viewer", "pdf_reader"), ("open something to make slides", "presentations"),
            ("open the pod bay doors", null), ("open sesame", null), ("open steam", null),
            ("open task manager", null), ("open the door", null), ("open my game", null) })
        {
            var role = await AppRoles.InferAsync(model, phrase, default);
            if (role?.Id != expected) misses.Add($"\"{phrase}\" gave {role?.Id ?? "no role"}, expected {expected ?? "none"}");
        }
        if (misses.Count > 0) throw new Exception("Veya role misses: " + string.Join("; ", misses));
        Console.WriteLine("App roles resolved aliases, Windows defaults, local names and four Veya kinds with six abstentions.");
    }
}
