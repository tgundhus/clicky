using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

public partial class Companion
{
    private bool CanAskPlan(Destination target, string text) =>
        preferences.HasProvider && preferences.Context && awaitingDraft == null && QuestionScope.SafeQuestion(text) &&
        !WorkflowPlan.Guard.IsMatch(text) && (target.Window == IntPtr.Zero || ScreenPlanRunner.EligibleWindow(target)) &&
        (TaskRequest(text) || WorkflowPlan.IsActionClause(Commands.StripCourtesy(Commands.Normalize(text))) ||
            // With "Ask automatically" on, anything spoken that Glide does not understand is sorted by the provider:
            // a navigation plan to review, talk to ignore, or a question that goes on to be answered.
            // A plain question skips the sorting and is asked directly.
            spokenInput && preferences.AutoAsk && !System.Text.RegularExpressions.Regex.IsMatch(Commands.Normalize(text),
                @"^(?:what|why|who|whose|how|when|where|which|is|are|was|were|does|do|did|explain|tell me|hva|hvem|hvorfor|hvordan|når|hvor|hvilken|hvilket|forklar)\b"));

    private async Task<bool> TryModelPlanAsync(Destination target, string text, CancellationToken token)
    {
        if (!CanAskPlan(target, text)) return false;
        if (!preferences.AutoAsk)
        {
            pendingTarget = target;
            Review($"I don’t know how to do that yet. Ask {PlannerName(preferences)} for a plan? It receives your request and the active app name.");
            Choice("Ask for a plan", () => Work("Planning", async current =>
            {
                if (!await AskModelPlanAsync(target, text, current)) Note("No verifiable plan came back. Nothing ran.");
            }), true);
            Choice("Ask a question instead", () => OfferGateway(target, text, []));
            Choice("Cancel", Cancel);
            return true;
        }
        return await AskModelPlanAsync(target, text, token);
    }

    // A mail or calendar request Glide could not verify never leaves automatically, whatever "Ask automatically" says.
    private bool OfferMailPlan(Destination target, string text, string reason)
    {
        if (!preferences.HasProvider || !preferences.Context || awaitingDraft != null || !QuestionScope.SafeMailPlanRequest(text) ||
            WorkflowPlan.Guard.IsMatch(text) || target.Window != IntPtr.Zero && !ScreenPlanRunner.EligibleWindow(target)) return false;
        bool norwegian = requestLanguage == "no";
        pendingTarget = target;
        Review(norwegian
            ? $"{reason} Spørre {PlannerName(preferences)} om en plan? Den får forespørselen din og navnet på den aktive appen."
            : $"{reason} Ask {PlannerName(preferences)} for a plan? It receives your request and the active app name.");
        Choice(norwegian ? "Spør om en plan" : "Ask for a plan", () => Work("Planning", async current =>
        {
            if (!await AskModelPlanAsync(target, text, current, mail: true)) Note("No verifiable plan came back. Nothing ran.");
        }), true);
        Choice(norwegian ? "Avbryt" : "Cancel", Cancel);
        return true;
    }

    private async Task<bool> AskModelPlanAsync(Destination target, string text, CancellationToken token, bool mail = false)
    {
        SetStatus($"Planning with {PlannerName(preferences)}…");
        string reply;
        try
        {
            reply = await ScreenTransport.AskAsync(preferences, mail ? ModelPlan.MailInstructions : ModelPlan.Instructions,
                ModelPlan.Payload(text, QuestionScope.App(target)), token);
        }
        catch (Exception) when (!token.IsCancellationRequested) { return false; }
        token.ThrowIfCancellationRequested();
        if (!mail && ModelPlan.NotForGlide(reply))
        {
            Request.Clear();
            SetStatus();
            return true;
        }
        return await ShowModelPlanAsync(target, text, reply, token, chosen: false, mail);
    }

    private async Task<bool> ShowModelPlanAsync(Destination target, string text, string reply, CancellationToken token, bool chosen,
        bool mail = false)
    {
        var plan = ModelPlan.Compile(reply, target, apps, preferences, nameMemory.Entries, mail);
        if (plan == null)
        {
            if (mail || ModelPlan.Undecided(reply, apps, nameMemory.Entries) is not { } role) return false;
            pendingTarget = target;
            Review($"Which {role.Label} should I open? I’ll remember it.");
            foreach (string match in AppRoles.Installed(role, apps))
                Choice(match, () => Work("Planning", async current =>
                {
                    try
                    {
                        await nameMemory.SaveAsync(new NameMapping("app", role.Aliases[0], match));
                        nameError = null;
                    }
                    catch (InvalidOperationException error) { nameError = error.Message; Note(error.Message); return; }
                    if (!await ShowModelPlanAsync(target, text, reply, current, chosen: true)) Note("No verifiable plan came back. Nothing ran.");
                }));
            Choice("Cancel", Cancel);
            return true;
        }
        if (chosen && plan.Steps is [{ Kind: StepKind.Open }])
        {
            // The user just picked this app, and opening it is the whole plan.
            await ExecutePlanAsync(plan, text, target, token);
            return true;
        }
        pendingTarget = target;
        Review($"{PlannerName(preferences)} suggests these steps. Nothing has run.\n" +
            string.Join("\n", plan.Steps.Select((step, index) => $"{index + 1}. {step.Label}")));
        Choice("Run", () => Work("Running", current => ExecutePlanAsync(plan, text, target, current)), true);
        Choice("Cancel", Cancel);
        return true;
    }
}
