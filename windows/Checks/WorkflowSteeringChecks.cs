using System;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class WorkflowSteeringChecks
{
    internal static async Task RunAsync()
    {
        const string family = "Microsoft.OutlookForWindows_8wekyb3d8bbwe";
        var catalog = new AppCatalog([new("Outlook", family + "!Microsoft.OutlookforWindows", family, "", "")]);
        var mail = WorkflowPlan.Outlook(MailPlan.Parse(MailPlanChecks.Request)!, WorkflowApp.NewOutlook(catalog)!);

        foreach (bool voice in new[] { true, false })
        {
            var surface = new WorkflowRunChecks.Surface();
            var control = new WorkflowControl(default);
            Task ready = control.Ready;
            surface.OnDispatch = op =>
            {
                if (op != "mail") return;
                control.Change(voice);
                if (control.Token.IsCancellationRequested || ready.IsCompleted)
                    throw new Exception("An issued action was interrupted before readback.");
            };
            using (control)
            {
                try
                {
                    await new WorkflowRunner(surface).RunAsync(mail, surface.Active, (_, _) => { },
                        control.Token, checkpoint: control.Checkpoint);
                    throw new Exception("Missing steering boundary.");
                }
                catch (OperationCanceledException) when (control.Token.IsCancellationRequested) { }
                if (control.Voice != voice || control.Boundary != 2 || surface.Sent is not ["Outlook", "mail"])
                    throw new Exception("An unrequested calendar step ran after interruption.");
                var rest = RemainingWork.From(mail, control.Boundary.Value, surface.Active, 100)!;
                if (rest.Mail?.Views is not ["today"] || !rest.Valid(surface.Active, 60099) ||
                    rest.Valid(default, 105) || rest.Valid(surface.Active, 60100))
                    throw new Exception("The paused plan lost its scope or replayed completed steps.");
                var change = rest.Mail with { Provider = RemainingWork.Provider("bruk gmail i stedet")! };
                if (MailTarget.Resolve(change, new(), catalog) is not [{ Key: "Google" }] ||
                    RemainingWork.Provider("use gmail instead and send") != null)
                    throw new Exception("A correction failed to bind a unique replacement.");
            }
            await ready.WaitAsync(TimeSpan.FromMilliseconds(300));
        }

        var fake = new WorkflowRunChecks.Surface();
        WorkflowPlan Plan(string request) => WorkflowPlan.Parse(request, fake.Active, catalog, new(), [])!;
        var apps = Plan("Open Notepad then open Calculator then open Notepad");
        var suffix = RemainingWork.From(apps, 1, fake.Active, 0)!;
        var skipped = await new WorkflowRunner(fake).RunAsync(new(suffix.Opens[1..]), fake.Active, (_, _) => { }, default);
        if (skipped.Verified != 1 || fake.Sent is not ["Notepad"] ||
            RemainingWork.From(Plan("Open Notepad then type “example”"), 1, fake.Active, 0) != null ||
            RemainingWork.From(mail with { Alternative = apps.Steps }, 2, fake.Active, 0) != null)
            throw new Exception("A correction skipped a dependency or resumed unsafe instructions.");
        Console.WriteLine("Voice and typing interruption, account redirection, guarded skip and expiry passed.");
    }
}
