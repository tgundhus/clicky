using System;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;

namespace Clicky;

public partial class Companion
{
    // A grant is deliberately in memory only, for the provider the user actually saw.
    private Preferences? screenGrant;
    private readonly ScreenRouteMemory screenRoutes = new();

    private static string PlannerName(Preferences user)
    {
        var p = user.ForQuestion();
        return p.ClientSelected ? ClientProvider.Name(p.Client) :
            p.GatewaySelected ? $"{p.Model} at {new Uri(p.Endpoint).Authority}" : "Choose a provider";
    }

    private void ChangeScreenGrant(object sender, RoutedEventArgs args)
    {
        screenRoutes.Clear();
        screenGrant = AutoPlan.IsChecked == true && preferences.Context && preferences.HasProvider ? preferences : null;
        UpdateScreenGrant();
    }

    private void UpdateScreenGrant()
    {
        AutoPlan.IsEnabled = preferences.HasProvider && preferences.Context;
        AutoPlan.IsChecked = screenGrant != null && screenGrant == preferences;
        AutomationProperties.SetHelpText(AutoPlan, !preferences.HasProvider ? "Choose a provider to plan unfamiliar tasks." :
            !preferences.Context ? "Enable active window recognition in General to plan tasks." :
            $"Let {PlannerName(preferences)} plan navigation without asking first. It receives the task and changing control labels, which can include private names. Press Esc to stop.");
    }

    internal static string? PlanRequest(string text)
    {
        var match = Regex.Match(text, @"^(?:plan:|plan on screen\b|planlegg:|planlegg på skjermen\b)\s*(\S.*)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    internal static bool TaskRequest(string text)
    {
        string normalized = Commands.StripCourtesy(Commands.Normalize(text));
        if (Regex.IsMatch(normalized, @"^expand on\b")) return false;
        return Regex.IsMatch(normalized, @"^(?:select|switch|put|focus|open|bring|show|move|locate|highlight|point|find|choose|jump|take me|go to|navigate|start|activate|expand|reveal|fold|collapse|hide|position|place|pick|reach|turn o(?:n|ff)|enable|disable|toggle|change|slå (?:på|av)|endre|velg|vis|åpne|finn|bytt|utvid|fokuser|gå til|sett markøren|flytt markøren|lukk|skjul)\b");
    }

    private static bool IsTeamsApp(string name) => name.ToLowerInvariant() is
        "ms-teams" or "msteams" or "teams" or "microsoft teams";

    internal static bool CanAutoPlan(Destination target, string text, bool modelReady) =>
        modelReady && ScreenPlanRunner.Eligible(text, target) && TaskRequest(text) && !IsTeamsApp(target.Name) &&
        !Regex.IsMatch(text, @"\b(?:teams|msteams|say|saying|tell|si|sier|melding|beskjed|message|dm|chat|direktemelding|e-?mail|e-post|reply|note|notat|copy|kopier)\b|[:;]",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Keep cached apps and aliases on this PC. A request for another app must
    // never be interpreted as a similarly named control in the current window.
    internal static bool OtherApp(string text, string current, string[] installed, NameMapping[] mappings)
    {
        bool Active(string name) => Same(name, current) || IsTeamsApp(current) && IsTeamsApp(name);
        var names = installed.Concat(["Teams", "Microsoft Teams", "ms-teams", "MSTeams"]).Where(n => !Active(n)).Concat(mappings
            .Where(m => m.Scope == "app" && !Active(m.Name)).Select(m => m.Alias));
        return names.Any(name => name.Length > 1 && ScreenPlanRunner.Named(text, name) &&
            Regex.IsMatch(text, @"\b(?:in|open|launch|switch to|i|åpne|bytt til) " + Regex.Escape(name) + @"\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
    }

    private bool NamesOtherApp(Destination target, string text) =>
        OtherApp(text, target.Name, [.. apps.NamesInStart, .. Favorites.Select(f => f.Name), "Mattermost",
            "Notepad", "Calculator", "File Explorer"], nameMemory.Entries);

    private async Task<bool> TryScreenTaskAsync(Destination target, string text, CancellationToken token, bool requested = false)
    {
        if (ChatIntent.IsPrivateRequest(text) || (!requested && !TaskRequest(text)) ||
            !preferences.Context || !ScreenPlanRunner.Eligible(text, target))
            return requested && OfferScreenTask(target, text, true);
        if (NamesOtherApp(target, text))
        {
            Note("This task names another app. Switch to that app first or use an app workflow.");
            return true;
        }
        // Keep one runner for the entire grant. It checks local options again
        // on each new screen and never replays steps when a later one is unfamiliar.
        if (screenGrant == preferences && CanAutoPlan(target, text, model.Ready))
        {
            await RunScreenTaskAsync(target, text, token);
            return true;
        }
        if (handle != IntPtr.Zero)
        {
            var related = context.Peek(target)?.Related(text) ?? [];
            var start = Stopwatch.GetTimestamp();
            await target.RestoreAsync(handle, token);
            var result = await NavigateScreenAsync(target, text, new ScreenSurface(), null,
                new(model.RankScreenAsync, related), null, SetStatus, token);
            token.ThrowIfCancellationRequested();
            if (result == null) return true;
            if (!result.NeedsProvider)
            {
                Request.Clear();
                pointed = null;
                FinishScreenTask(result, start);
                return true;
            }
        }
        return OfferScreenTask(target, text, requested);
    }

    private bool CanPlan(Destination target, string text) =>
        preferences.HasProvider && preferences.Context && !ChatIntent.IsPrivateRequest(text) &&
        ScreenPlanRunner.Eligible(text, target) && !NamesOtherApp(target, text);

    // Navigation has its own session grant. “Ask only” here always opens a text-only review.
    internal bool OfferScreenTask(Destination target, string text, bool requested = false)
    {
        if (!requested && (!TaskRequest(text) || !CanPlan(target, text))) return false;
        if (ChatIntent.IsPrivateRequest(text) || !ScreenPlanRunner.Eligible(text, target) || NamesOtherApp(target, text))
        {
            Note("I can plan navigation in an active app. Leave out sensitive details and actions like sending or deleting.");
            return true;
        }
        if (!preferences.Context)
        {
            Note("Enable active window recognition in General to plan this task.");
            return true;
        }
        if (!preferences.HasProvider)
        {
            pendingTarget = target;
            Review("Choose an AI provider to plan tasks on this screen.");
            Choice("Choose provider", OpenProviderSetup, true);
            Choice("Cancel", Cancel);
            return true;
        }
        var connection = preferences;
        long created = Environment.TickCount64;
        void Start() => Work("Reading controls…", async token =>
        {
            if (preferences != connection || Environment.TickCount64 - created > 60000)
                throw new InvalidOperationException("This task expired or the provider changed. Ask again.");
            await RunScreenTaskAsync(target, text, token);
        });
        if (screenGrant == connection && CanAutoPlan(target, text, model.Ready))
        {
            Start();
            return true;
        }
        pendingTarget = target;
        Review($"“{text}”\n\n{PlannerName(connection)} gets this task and updates to {target.Name} control names, roles and states, " +
            "including buttons, links and fields on a page. Labels may contain private names. No screenshots, page text or field values.");
        Choice("Plan & run", Start, true);
        Choice("Ask only", () => OfferGateway(target, text, [], chatOnly: true));
        Choice("Cancel", Cancel);
        return true;
    }

    internal async Task RunScreenTaskAsync(Destination target, string text, CancellationToken token,
        IScreenSurface? surface = null, Func<string, string, CancellationToken, Task<string>>? ask = null)
    {
        if (!CanPlan(target, text)) throw new InvalidOperationException("Check your provider and window recognition settings.");
        var connection = preferences;
        long start = Stopwatch.GetTimestamp();
        Request.Clear();
        pointed = null;
        lastWorkflow = null;
        if (surface == null) await target.RestoreAsync(handle, token);
        var result = await NavigateScreenAsync(target, text, surface ?? new ScreenSurface(content: true), ask ??
            ((instructions, payload, check) => ScreenTransport.AskAsync(connection, instructions, payload, check)),
            new(model.RankScreenAsync, context.Peek(target)?.Related(text) ?? []),
            screenGrant == connection && CanAutoPlan(target, text, model.Ready) ? screenRoutes : null,
            label => ShowStep(0, 1, label), token);
        token.ThrowIfCancellationRequested();
        if (result != null) FinishScreenTask(result, start);
    }

    private async Task<ScreenResult?> NavigateScreenAsync(Destination target, string text, IScreenSurface surface,
        Func<string, string, CancellationToken, Task<string>>? ask, LocalScreenChoice local,
        ScreenRouteMemory? memory, Action<string> progress, CancellationToken token)
    {
        using var control = new WorkflowControl(token);
        runningPlan = control;
        var runner = new ScreenPlanRunner(surface, ask, local: local, memory: memory,
            timings: timings, preview: PreviewStep, checkpoint: control.Checkpoint);
        ScreenResult? result = null;
        try { result = await runner.RunAsync(target, text, progress, control.Token); }
        catch (OperationCanceledException) when (control.Boundary != null && !token.IsCancellationRequested) { }
        finally
        {
            if (runningPlan == control) runningPlan = null;
            if (!token.IsCancellationRequested)
            {
                StepTrack.Visibility = Visibility.Collapsed;
                if (control.Requested) PausePlan(control, null, result is { Failure: null, NeedsProvider: false });
            }
        }
        return control.Requested ? null : result;
    }

    private void FinishScreenTask(ScreenResult result, long start)
    {
        context.Observe(default);
        string status = result.Verified > 1 ? $"{result.Verified} verified · {result.Summary}" : result.Summary;
        if (result.Failure is { } failure)
        {
            string stopped = status.Length > 0 ? $"{status}\n{failure}" : failure;
            lastWorkflow = (Environment.TickCount64, stopped);
            Note(stopped);
            return;
        }
        timings.End(SessionTimings.Stage.Workflow, start);
        lastWorkflow = (Environment.TickCount64, status);
        if (result.Point is { } point)
        {
            Hide();
            pointer.Point(point.Bounds, point.Label);
        }
        else Done(status);
    }
}
