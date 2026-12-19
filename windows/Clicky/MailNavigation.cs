using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

public partial class Companion
{
    private async Task RouteMailAsync(MailPlan plan, Destination before, CancellationToken token, string? request = null)
    {
        ClearConversation();
        lastWorkflow = null;
        pointed = null;
        if (plan.Views.Length == 0)
        {
            string reason = requestLanguage == "no" ? "Jeg kunne ikke bekrefte hele forespørselen. Ingen endringer." :
                "I couldn’t verify the whole mail or calendar request. Nothing was opened.";
            if (request == null || !OfferMailPlan(before, request, reason)) Note(reason);
            return;
        }
        long lookup = Stopwatch.GetTimestamp();
        var settings = preferences;
        var choices = MailTarget.Resolve(plan, settings, apps);
        if (refreshing != null && (choices.Length == 0 || choices is [{ Key: "OutlookWeb" }] && settings.MailDefault == ""))
        {
            await AwaitCatalogAsync(refreshing, token);
            choices = MailTarget.Resolve(plan, settings, apps);
        }
        timings.End(SessionTimings.Stage.Route, lookup);
        token.ThrowIfCancellationRequested();
        if (plan.Uncertain is string wording)
        {
            var started = Stopwatch.GetTimestamp();
            string app = choices is [{ Desktop: not null }] ? "Outlook" : "Glide";
            string? best = await CapabilityRanker.ChooseAsync(model, wording, app, ["mail", "calendar"], token);
            token.ThrowIfCancellationRequested();
            timings.End(SessionTimings.Stage.Rank, started);
            if (best == null)
            {
                pendingTarget = before;
                Review("Which view do you want?");
                Choice("Mail", () => Select("mail"));
                Choice("Calendar", () => Select("calendar"));
                Choice("Cancel", Cancel);
                return;
            }
            plan = plan.Bind(best);
        }
        if (choices.Length == 0)
        {
            pendingTarget = before;
            Review("Choose where to open mail and calendar.");
            if (settings.MailDefault == "")
            {
                Choice("Gmail and Google Calendar", () => Start(plan, new("Google")));
                Choice("Outlook on the web", () => Start(plan, new("OutlookWeb")));
            }
            MailOptions();
            return;
        }
        if (choices.Length == 1) await OpenMailAsync(plan, choices[0], before, settings, token);
        else ShowPage(0);

        void Select(string view) => Work("Checking apps…", ct => RouteMailAsync(plan.Bind(view), before, ct));
        void Start(MailPlan selected, MailTarget match) =>
            Work("Opening " + match.Name, ct => OpenMailAsync(selected, match, before, settings, ct));
        void ShowPage(int offset)
        {
            const int size = 5;
            pendingTarget = before;
            Review("Which account should I use?");
            foreach (var match in choices.Skip(offset).Take(size))
                Choice(match.Label, () => Start(plan, match));
            if (offset > 0) Choice("Previous", () => ShowPage(offset - size));
            if (offset + size < choices.Length) Choice("Next", () => ShowPage(offset + size));
            MailOptions();
        }
        void MailOptions()
        {
            Choice("Set default", () => { OpenSettings(); AppsTab.IsChecked = true; MailDestination.BringIntoView(); });
            Choice("Cancel", Cancel);
        }
    }

    private async Task OpenMailAsync(MailPlan plan, MailTarget handler, Destination before, Preferences settings,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (settings != preferences) throw new InvalidOperationException("Mail settings changed. Ask again.");
        if (handler.Desktop == null)
        {
            // Browser navigation is a launch, never a verified account or a verified calendar read.
            if (plan.Views.Length != 1)
            {
                Review("I can verify this sequence in new Outlook. In the browser, choose one view to open.");
                foreach (string view in plan.Views.Distinct())
                    Choice(MailPlan.Label(view), () => Work("Opening " + handler.Name,
                        ct => OpenMailAsync(new([view], plan.Provider), handler, before, settings, ct)));
                Choice("Cancel", Cancel);
                return;
            }
            await Executor.Shared.WebsiteAsync(handler.Url(plan.Views[0], DateTime.Today), token);
            token.ThrowIfCancellationRequested();
            Done($"Opening {handler.Name} · {MailPlan.Label(plan.Views[0])}");
            return;
        }

        if (!settings.Context)
        {
            Note("Enable active window recognition in General to verify Outlook navigation.");
            return;
        }
        var foreground = Desktop.Foreground();
        if (handle == 0 || !CanUseTranscript(before, destination, handle, foreground))
            throw new InvalidOperationException("The active window changed. Ask again.");
        var origin = foreground == handle ? new Destination(handle, Environment.ProcessId, "Glide") : before;
        var workflow = WorkflowPlan.Outlook(plan, handler.Desktop);
        await ExecutePlanAsync(workflow, "Outlook · " + string.Join(" → ", plan.Views.Select(MailPlan.Label)),
            origin, token, panelOrigin: foreground == handle);
    }

    // Starting new Outlook from Start while it is open adds a second main window. Bring the open one forward instead.
    private async Task<bool> TryOpenOutlookAsync(string name, Destination before, CancellationToken token)
    {
        if (!preferences.Context || WorkflowApp.NewOutlook(apps) is not { } outlook ||
            !string.Equals(outlook.Name, name, StringComparison.OrdinalIgnoreCase)) return false;
        var foreground = Desktop.Foreground();
        if (handle == 0 || !CanUseTranscript(before, destination, handle, foreground)) return false;
        var origin = foreground == handle ? new Destination(handle, Environment.ProcessId, "Glide") : before;
        await ExecutePlanAsync(new([new(StepKind.Open, "", outlook)]), "Outlook", origin, token, panelOrigin: foreground == handle);
        return true;
    }

    internal static string Summary(TodayAgenda.Snapshot? snapshot, bool no, bool tomorrow = false)
    {
        if (snapshot == null && tomorrow)
            return no ? "Kalenderen viser i dag. Jeg kunne ikke bekrefte hvor mange avtaler som vises i morgen." :
                "The calendar is open on today. I couldn’t verify tomorrow’s appointment count.";
        if (snapshot == null)
            return no ? "Dagens kalender er åpen. Jeg kunne ikke bekrefte hvor mange avtaler som vises." :
                "Today’s calendar is open. I couldn’t verify the appointment count.";
        var (entries, calendars) = snapshot;
        if (no) return $"{(tomorrow ? "I morgen" : "I dag")} ser jeg {entries} {(entries == 1 ? "tidsblokk" : "tidsblokker")} i {calendars} " +
            (calendars == 1 ? "synlig kalender." : "synlige kalendere. En avtale kan vises flere ganger.");
        return $"{(tomorrow ? "Tomorrow" : "Today")} I can see {entries} timed {(entries == 1 ? "entry" : "entries")} " +
            (calendars == 1 ? "in one calendar." : $"across {calendars} calendars. Entries may repeat across calendars.");
    }
}
