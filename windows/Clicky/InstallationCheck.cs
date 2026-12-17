using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Clicky;

// Runs before single-instance registration. No real window, hotkeys, microphone, provider or account lookup.
internal static class InstallationCheck
{
    internal static int Run()
    {
        int stage = 10;
        try
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Startup += async (_, _) =>
            {
                try
                {
                    using var panel = new Companion(new Preferences(Context: false, RememberAccounts: false, Spoken: false),
                        new Shortcuts((_, _, _) => true, _ => { }, "", ""));
                    panel.Measure(new Size(476, 800));
                    if (panel.Request == null || panel.Settings == null) throw new InvalidDataException();

                    stage = 11;
                    using var executor = new Executor();
                    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                    await executor.PingAsync(deadline.Token);
                    stage = 12;
                    var commands = new Commands((_, _) => Task.FromResult<string?>(null));
                    var decision = await commands.DecideAsync("Bytt til neste fane", "chrome", deadline.Token);
                    if (decision.Route != Route.Local || decision.Detail != "next_tab") throw new InvalidDataException();
                    if (ScreenPlanRunner.Parse("""{"next":1,"final":true}""") != (1, true) ||
                        TeamsRequest.Parse("Åpne Teams, send en melding til Alex - Hei!", false) is not
                            { Recipient: "Alex", Body: "Hei!", Send: true }) throw new InvalidDataException();
                    var sequence = WorkflowPlan.Parse("Open Calculator, then open Notepad and type ‘Test’",
                        default, new AppCatalog(), new Preferences(), []);
                    if (sequence?.Steps is not [{ App.Name: "Calculator" }, { App.Name: "Notepad" },
                        { Kind: StepKind.Note, Value: "Test" }]) throw new InvalidDataException();
                    var adaptive = WorkflowPlan.Parse("Next tab then previous tab then next tab then previous tab " +
                        "then next tab then previous tab then find the tab with example.org",
                        new Destination(1, 1, "msedge"), new AppCatalog(), new Preferences(), []);
                    if (adaptive?.Steps is not { Length: 7 } || adaptive.Steps[^1].Kind != StepKind.SeekTab)
                        throw new InvalidDataException();

                    stage = 13;
                    if (File.Exists(Path.Combine(AppContext.BaseDirectory, VeyaPackage.Name)))
                    {
                        using var archive = ZipFile.OpenRead(Path.Combine(AppContext.BaseDirectory, VeyaPackage.Name));
                        VeyaPackage.VerifyArchive(archive);
                    }
                    else
                    {
                        if (!Directory.Exists(ModelInstaller.BundledVeya)) throw new InvalidDataException();
                        Environment.SetEnvironmentVariable("CLICKY_VEYA_MODEL", null, EnvironmentVariableTarget.Process);
                        using var engine = new IntentModel();
                        await engine.WarmAsync().WaitAsync(deadline.Token);
                        if (await engine.SuggestAsync("Can you scroll lower?", deadline.Token) != "scroll_down")
                            throw new InvalidDataException();

                        stage = 14;
                        if (!await WhisperVoice.VerifyBundledTurboAsync(deadline.Token)) throw new InvalidDataException();
                        using var decoder = new WhisperVoice(true);
                    }
                    stage = 0;
                }
                catch (Exception) { /* Return the failed stage without disclosing account or file details. */ }
                app.Shutdown(stage);
            };
            return app.Run();
        }
        catch (Exception) { return stage == 0 ? 10 : stage; }
    }
}
