using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class AppEvidenceChecks
{
    internal static async Task RunAsync()
    {
        var app = new Destination(456, 88, "Chrome");
        string[] apps = ["Chrome", "Wow", "Battle.net", "unrelated", "secret.exe", "Wow"];
        if (AppEvidence.RelatedApps("Compare Chrome with World of Warcraft and Battle.net.", app, apps)
                != "Also open (names only): World of Warcraft, Battle.net." ||
            AppEvidence.RelatedApps("What is this?", app, apps) != "")
            throw new Exception("A visual question exposed an unrelated open app or lost the named app.");
        const string game = @"C:\Users\PRIVATE\World of Warcraft\_forever_\Wow.exe";
        const string expected = "World of Warcraft: Forever (Wow.exe), version 1.60.1.71427.";
        static string Describe(string path, string? version, string? productVersion = null, string name = "Wow",
            string product = "World of Warcraft", string company = "Blizzard Entertainment, Inc.") =>
            AppEvidence.Describe(name, path, version, productVersion, product, company);

        if (Describe(game, "1.60.1.71427", "Version 1.60.1.71427") != expected ||
            Describe(game.ToUpperInvariant(), null, "Version 1.60.1.71427") != expected ||
            Describe(game, "0.0.0.0", "v1.60.1.71427") != expected)
            throw new Exception("The reported WoW client build or exact edition was lost.");
        if (!Describe(game.Replace("_forever_", "_retail_"), "12.1.0.67812").Contains("Retail") ||
            !Describe(@"C:\World of Warcraft\_classic_era_\WowClassic.exe", "1.2.3", name: "WowClassic").Contains("Classic Era"))
            throw new Exception("The active client channel was confused with another edition.");
        foreach (string value in new[] { Describe(game, "1.2", company: "someone else"),
            Describe(game, "1.2", product: "unrelated"), Describe(game.Replace("World of Warcraft", "Other"), "1.2"),
            Describe(game.Replace("_forever_", "_forever_test_"), "1.2"), Describe(@"C:\Games\Wow.exe", "1.2") })
            if (value != "World of Warcraft (Wow.exe), version 1.2.")
                throw new Exception("An unverified channel or system path appeared in the game context.");
        if (Describe(game, "1.2.3", name: "WowClassic") != "" ||
            Describe(@"C:\PRIVATE\studio.exe", null, "v13.99.0", name: "studio") != "Executable version 13.99.0." ||
            AppEvidence.GameName("Wow.Exe.txt") != null || AppEvidence.GameName("wow-64") != "World of Warcraft" ||
            AppEvidence.GameName("WOWCLASSIC") != "World of Warcraft Classic")
            throw new Exception("App version metadata was not bound to its process name.");
        foreach (string invalid in new[] { "0.0.0.0", "", "v", "version", "1..2", "12.0\nInjected", "1.2.3\u0000",
            @"C:\private\1.2.3", "3.2-beta", "１２.３", "1.2.3.4.5", "1.1234567890", "1.2.3 (account)" })
            if (Describe(game, invalid, invalid) != "") throw new Exception("Free-form version data escaped.");

        if (await AppEvidence.ReadAsync(default, default) != "" ||
            AppEvidence.Inspect(new Destination(-1, 17, "Wow"), default) != "" ||
            AppEvidence.Inspect(new Destination(1, Environment.ProcessId, "Wow"), default) != "")
            throw new Exception("Missing or stale app windows yielded executable evidence.");
        try
        {
            await AppEvidence.ReadAsync(default, new CancellationToken(true));
            throw new Exception("App evidence ignored cancellation.");
        }
        catch (OperationCanceledException) { }
        Console.WriteLine("Windows version, WoW edition, process mismatch, data minimization and cancellation checks passed.");
    }

    // Opt-in only. No capture, focus changes, provider, executable path output or account data.
    internal static async Task CheckLiveGameAsync()
    {
        Destination? game = null;
        foreach (string name in new[] { "Wow", "WowClassic", "WowClassicEra" })
            foreach (var process in Process.GetProcessesByName(name))
                using (process)
                {
                    var window = process.MainWindowHandle;
                    if (window == 0 || process.HasExited) continue;
                    if (game != null) throw new Exception("More than one WoW client has a main window.");
                    game = new(window, process.Id, process.ProcessName);
                }
        if (game is not { } target) throw new Exception("No WoW window found.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var clock = Stopwatch.StartNew();
        string evidence = await Task.Run(() => AppEvidence.Inspect(target, timeout.Token)).WaitAsync(timeout.Token);
        if (evidence.Length == 0) throw new Exception("No verified version available for the running WoW client.");
        Console.WriteLine($"{evidence} Local version read {clock.Elapsed.TotalMilliseconds:F1} ms.");
    }
}
