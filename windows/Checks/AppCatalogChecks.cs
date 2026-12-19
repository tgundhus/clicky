using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class AppCatalogChecks
{
    public static async Task RunAsync()
    {
        foreach (string blocked in new[] { @"\\host\file.exe", @"C:\app.cmd", @"C:\temp\cmd.exe",
                     @"C:\app.exe:stream.exe", @"C:\dotnet.exe", @"C:\apps\unins000.exe", @"C:\app.exe /run.exe" })
            if (AppCatalog.AllowedExecutable(blocked)) throw new Exception("Unsafe application target accepted.");
        static AppCatalog.Entry DesktopApp(string name, string file, string arguments = "") =>
            new(name, "Synthetic." + file, "", @"C:\Apps\" + file, arguments);
        var sample = new List<AppCatalog.Entry>
        {
            DesktopApp("GrokBot", "grok.exe"),
            DesktopApp("GrokBot Preview", "grok-preview.exe"),
            DesktopApp("Acme Duet", "duet.exe"),
            new("Dots", "Example.Dots_publisher!App", "Example.Dots_publisher", "", ""),
            DesktopApp("Duplicate", "one.exe"), DesktopApp("DUPLICATE", "two.exe"),
            DesktopApp("Uninstall Duet", "remove.exe"),
            DesktopApp("Danger", "cmd.exe"),
            DesktopApp("Script", "a.cmd"),
            DesktopApp("Shortcut", "reader.exe", "--run command"),
            new("Terminal", "Microsoft.WindowsTerminal_abc!App", "Microsoft.WindowsTerminal_abc", "", ""),
            new("Remote", "Remote", "", @"\\server\share\app.exe", ""),
            new("Website", "Website", "", "https://example.com", "")
        };
        for (int index = 0; index < 8; index++)
            sample.Add(DesktopApp($"Example {index}", $"example{index}.exe"));
        var apps = new AppCatalog(sample);
        if (apps.Count != 12 || apps.Find("  GROKBOT ") is not ["GrokBot"] || apps.Find("grok bot") is not ["GrokBot"]
            || apps.Find("dots") is not ["Dots"] || apps.Find("Duet") is not ["Acme Duet"]
            || apps.Find("example").Length != 6 || apps.Find("duplicate").Length != 0)
            throw new Exception("The installed app lookup must return unique display names and prefer exact matches.");

        if (Companion.ResolveApp(apps, "Grok", [new("app", "grok", "Dots")]) is not (["Dots"], true)
            || Companion.ResolveApp(apps, "GrokBot", [new("app", "grokbot", "Dots")]) is not (["GrokBot", "Dots"], false)
            || Companion.ResolveApp(apps, "Grok", [new("app", "grok", "No longer installed")]).Exact
            || Companion.ResolveApp(apps, "Grok", [new("Mattermost", "grok", "Dots")]).Exact
            || Companion.ResolveApp(apps, "Grok Bot", []).Exact)
            throw new Exception("Approved aliases take priority over partial matches. Conflicts and fuzzy matches require review.");

        var chromium = new AppCatalog([
            DesktopApp("Brave", "brave.exe", "--source-shortcut-location=start-menu"),
            DesktopApp("Unknown", "unknown.exe", "--source-shortcut-location=start-menu"),
            DesktopApp("Brave Other", "brave.exe", "--new-window")]);
        if (chromium.Count != 1 || chromium.Exact("Brave") == null || chromium.Exact("Unknown") != null || chromium.Exact("Brave Other") != null)
            throw new Exception("Only Chromium start shortcuts with the fixed launch flag may be indexed.");

        foreach (string name in new[] { "Duet", "Grok Bot", "Duplicate", "Danger", "Terminal", "cmd /c exit", @"C:\file.exe" })
        {
            try { await apps.LaunchAsync(name); }
            catch (InvalidOperationException) { continue; }
            throw new Exception("A missing, restricted or partial name reached the launcher.");
        }
        try { await apps.LaunchAsync("Dots", new CancellationToken(true)); }
        catch (OperationCanceledException) { return; }
        throw new Exception("A cancelled launch reached the shell.");
    }
}
