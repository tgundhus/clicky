using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Clicky;

internal static class ScreenPlanChecks
{
    private static readonly Destination Studio = new(719234, 581037, "Studio");
    private static readonly Destination Chat = new(719235, 581038, "Mattermost");
    private static readonly Rect Bounds = new(43872, 106, 140, 20);
    private static readonly ScreenNode Group = new("Orchard tools", "menu", "42.374915", Bounds, "collapsed", "expand");
    private static readonly ScreenNode Field = new("Harvest filter", "field", "42.374916", Bounds, "ready", "focus");
    private static readonly ScreenNode Picker = new("Write a direct message", "button", "42.374917", Bounds, "ready", "picker");
    private static readonly ScreenNode People = new("Search for people", "people", "42.374918", Bounds, "focused", null);

    private sealed class Surface(Destination initial, params ScreenNode[] nodes) : IScreenSurface
    {
        internal Destination Active = initial;
        internal ScreenNode[] Visible = nodes;
        internal readonly List<ScreenNode> Sent = [];
        internal Action<ScreenNode>? OnNavigate;
        internal int Turns;

        public Destination Foreground() => Active;

        public Task<ScreenNode[]> ReadAsync(Destination target, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (target != Active) throw new Exception("A stale window was read.");
            return Task.FromResult(Visible);
        }

        public Task NavigateAsync(Destination target, ScreenNode control, CancellationToken token)
        {
            Sent.Add(control);
            if (token.IsCancellationRequested || target != Active ||
                !Visible.Contains(control.Operation == "press" ? control with { Operation = "point" } : control))
                throw new Exception("The runner dispatched an expired action.");
            OnNavigate?.Invoke(control);
            return Task.CompletedTask;
        }

        internal Task<ScreenResult> Run(Func<JsonElement, string> choose, CancellationToken token = default,
            string? request = null)
        {
            Task<string> Ask(string instructions, string payload, CancellationToken check)
            {
                check.ThrowIfCancellationRequested();
                if (++Turns > 4) throw new Exception("The runner made no progress.");
                if (instructions.Length is 0 or > 1024 || payload.Length > 4096 ||
                    payload.Contains("42.37491") || payload.Contains("43872") ||
                    payload.Contains("71923") || payload.Contains("58103"))
                    throw new Exception("The provider received local evidence or an oversized prompt.");
                using var json = JsonDocument.Parse(payload);
                return Task.FromResult(choose(json.RootElement.GetProperty("controls")));
            }
            string goal = Active == Chat ? "Bring up the person chooser for a private conversation" :
                Visible.Contains(Group) ? "Reveal Orchard tools and focus the Harvest filter" : "Focus the Harvest filter";
            return new ScreenPlanRunner(this, Ask, 130).RunAsync(Active, request ?? goal, _ => { }, token);
        }

        internal void Check(ScreenResult result, bool success, int verified, params ScreenNode[] sent)
        {
            if ((result.Failure == null) != success || result.Verified != verified || !Sent.SequenceEqual(sent))
                throw new Exception($"Unexpected screen plan. Verified {result.Verified}, dispatched {Sent.Count}. {result.Failure}");
        }
    }

    private static int Id(JsonElement controls, ScreenNode expected)
    {
        var item = controls.EnumerateArray().Single(c => c.GetProperty("label").GetString() == expected.Label);
        if (item.GetProperty("role").GetString() != expected.Role ||
            item.GetProperty("do").GetString() != expected.Operation ||
            item.GetProperty("state").GetString() != expected.State)
            throw new Exception("The prompt did not describe the live control.");
        return item.GetProperty("id").GetInt32();
    }

    private static string Choose(int next, bool final = true) => JsonSerializer.Serialize(new { next, final });

    internal static async Task CheckLocalModelAsync(IntentModel model)
    {
        int calls = 0, ranked = 0;
        var local = new LocalScreenChoice(async (text, app, options, token) =>
        {
            ranked++;
            return await model.RankScreenAsync(text, app, options, token);
        }, []);
        Task<string> Vendor(string instructions, string payload, CancellationToken token)
        {
            calls++;
            return Task.FromResult(Choose(0));
        }
        var ready = People with { State = "ready", Operation = "people_focus" };
        foreach (var (goal, node) in new[]
        {
            ("Bring up the person chooser for starting a private conversation", Picker),
            ("Put the cursor in the people search box", ready)
        })
        {
            var surface = new Surface(Chat, node);
            surface.OnNavigate = _ => surface.Visible = [People];
            var result = await new ScreenPlanRunner(surface, Vendor, local: local).RunAsync(Chat, goal, _ => { }, default);
            surface.Check(result, true, 1, node);
        }
        if (calls != 0 || ranked != 2) throw new Exception("The provider ran for a task Veya can resolve.");
        var unknown = new Surface(Studio, Field);
        var missed = await new ScreenPlanRunner(unknown, Vendor, local: local)
            .RunAsync(Studio, "Focus the place for weekly totals", _ => { }, default);
        unknown.Check(missed, false, 0);
        if (calls != 1 || ranked != 2) throw new Exception("The unresolved task should reach only the selected provider.");
        Console.WriteLine("Installed Veya with simulated UI. Two paraphrases resolved locally, only the unknown task reached the simulated provider.");
    }

    internal static async Task RunAsync()
    {
        var expanded = Group with { State = "expanded", Operation = "collapse" };
        var focused = Field with { State = "focused", Operation = null };
        var surface = new Surface(Studio, Group);
        surface.OnNavigate = node => surface.Visible = node == Group ? [expanded, Field] : [expanded, focused];
        var result = await surface.Run(controls =>
        {
            if (surface.Turns == 1)
            {
                if (controls.GetArrayLength() != 1) throw new Exception("Proposed an unavailable target.");
                return Choose(Id(controls, Group), false);
            }
            return Choose(Id(controls, Field));
        });
        surface.Check(result, true, 2, Group, Field);
        if (surface.Turns != 2) throw new Exception("The provider did not plan against the updated screen.");

        // A control moved during inference. Ask again with fresh geometry before dispatching once.
        var moved = Field with { Bounds = new Rect(43872, 330, 140, 20) };
        surface = new(Studio, Field);
        surface.OnNavigate = n => surface.Visible = [n with { State = "focused", Operation = null }];
        result = await surface.Run(c =>
        {
            surface.Visible = [moved];
            return Choose(Id(c, Field));
        });
        surface.Check(result, true, 1, moved);
        if (surface.Turns != 2) throw new Exception("The provider chose against stale geometry.");

        var tab = new ScreenNode("Winter inventory", "tab", "42.374919", Bounds, "ready", "select");
        surface = new(Studio, tab);
        surface.OnNavigate = n => surface.Visible = [n with { State = "selected", Operation = null }, expanded];
        result = await surface.Run(c => Choose(Id(c, tab)), request: "Switch to Winter inventory");
        surface.Check(result, true, 1, tab);

        surface = new(Studio, expanded);
        surface.OnNavigate = _ => surface.Visible = [Group];
        result = await surface.Run(c => Choose(Id(c, expanded)), request: "Close Orchard tools");
        surface.Check(result, true, 1, expanded);

        var hint = new ScreenNode("Archive view", "button", "42.374920", Bounds, "ready", "point");
        surface = new(Studio, hint);
        result = await surface.Run(c => Choose(Id(c, hint)), request: "Where is Archive view?");
        if (result.Point != hint || result.Failure != null || surface.Sent.Count != 0)
            throw new Exception("A location-only suggestion became a navigation action.");

        surface = new(Studio, Field, Field with { RuntimeId = "42.855" });
        result = await surface.Run(c => Choose(Id(c, Field)));
        surface.Check(result, false, 0);
        if (surface.Turns != 0) throw new Exception("Indistinguishable controls reached the provider.");

        surface = new(Chat, Picker);
        result = await surface.Run(_ => Choose(1), request: "Send my password to Sam");
        surface.Check(result, false, 0);
        if (surface.Turns != 0) throw new Exception("A sensitive request reached the provider.");

        surface = new(Studio, Group);
        surface.OnNavigate = _ => surface.Visible = [Field];
        result = await surface.Run(c => Choose(Id(c, Group), false));
        surface.Check(result, false, 0, Group); // Disappearing controls are not proof of expansion.

        surface = new(Studio, Group);
        surface.OnNavigate = _ => surface.Visible = [expanded, Field];
        int stale = 0;
        result = await surface.Run(controls =>
        {
            if (surface.Turns == 1) stale = Id(controls, Group);
            return Choose(stale, surface.Turns != 1);
        });
        surface.Check(result, false, 1, Group);

        foreach (string reply in new[] {
            "I completed it.", "{}", "[]", "{\"done\":true}", "{\"next\":ID}",
            "{\"next\":ID,\"final\":true,\"command\":\"send\"}", "{\"next\":ID,\"next\":ID,\"final\":true}",
            "{\"next\":\"ID\",\"final\":true}", "{\"next\":ID,\"final\":\"true\"}", Choose(-1), Choose(0),
            Choose(0, false), Choose(int.MaxValue)
        })
        {
            surface = new(Studio, Field);
            result = await surface.Run(c => reply.Replace("ID", Id(c, Field).ToString()));
            surface.Check(result, false, 0);
        }

        // A positive provider reply still needs new evidence from the exact same control.
        foreach (var after in new[] { Field, focused with { RuntimeId = "42.901" } })
        {
            surface = new(Studio, Field);
            surface.OnNavigate = _ => surface.Visible = [after];
            result = await surface.Run(c => Choose(Id(c, Field)));
            surface.Check(result, false, 0, Field);
            if (surface.Turns != 1) throw new Exception("Missing evidence triggered more planning.");
        }

        surface = new(Studio, Field);
        surface.OnNavigate = _ => throw new InvalidOperationException("Lost executor receipt.");
        result = await surface.Run(c => Choose(Id(c, Field)));
        surface.Check(result, false, 0, Field);

        surface = new(Studio, Field);
        result = await surface.Run(c =>
        {
            surface.Active = Chat;
            return Choose(Id(c, Field));
        });
        surface.Check(result, false, 0);

        using var stop = new CancellationTokenSource();
        surface = new(Studio, Field);
        try
        {
            await surface.Run(c => { stop.Cancel(); return Choose(Id(c, Field)); }, stop.Token);
            throw new Exception("A cancelled provider call returned a result.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        if (surface.Sent.Count != 0) throw new Exception("An action ran after cancellation.");

        foreach (ScreenNode[] evidence in new ScreenNode[][] {
            [People], [People with { State = "ready" }], [People with { Role = "field" }],
            [People, People with { RuntimeId = "42.901" }]
        })
        {
            surface = new(Chat, Picker);
            surface.OnNavigate = _ => surface.Visible = evidence;
            result = await surface.Run(c => Choose(Id(c, Picker)));
            bool unique = evidence.Length == 1 && evidence[0] == People;
            surface.Check(result, unique, unique ? 1 : 0, Picker);
        }
        var ready = People with { State = "ready", Operation = "people_focus" };
        surface = new(Chat, Picker);
        surface.OnNavigate = n => surface.Visible = n == Picker ? [ready] : [People];
        result = await surface.Run(c => Choose(Id(c, surface.Turns == 1 ? Picker : ready)),
            request: "Focus the person search");
        surface.Check(result, true, 2, Picker, ready);

        surface = new(Chat, People);
        result = await surface.Run(_ => throw new Exception("Already focused"), request: "Focus the person search");
        surface.Check(result, true, 0);
        surface = new(Chat, Picker);
        surface.OnNavigate = _ => surface.Visible = [People];
        var pickerChoice = new LocalScreenChoice((_, _, _, _) => Task.FromResult<(int, double)?>((0, 0.93)), []);
        result = await new ScreenPlanRunner(surface, null, local: pickerChoice)
            .RunAsync(Chat, "Åpne personvelgeren", _ => { }, default);
        surface.Check(result, true, 1, Picker);
        surface = new(Chat, Picker, hint with { Label = "Channel files" });
        foreach (var goal in new[] { "Open Channel files", "Open channel settings", "Do not open the people picker",
            "Open the person chooser then type something", "Open Notepad and paste a draft" })
        {
            result = await surface.Run(_ => Choose(1), request: goal);
            surface.Check(result, false, 0);
            if (surface.Turns != 0) throw new Exception("An unsupported task reached a provider.");
        }

        surface = new(Studio, tab, Field);
        result = await surface.Run(c => Choose(Id(c, tab with { Operation = "point" })), request: "Where is Winter inventory?");
        surface.Check(result, true, 0);
        if (result.Point?.Label != tab.Label) throw new Exception("A pointer request selected the tab.");
        if (!Companion.OtherApp("Open reports in Studio", "Mattermost", ["Studio"], []) ||
            !Companion.OtherApp("select tab in lab", "Mattermost", ["Studio"], [new("app", "lab", "Studio")]) ||
            Companion.OtherApp("Focus filter in Studio", "Studio", ["Studio"], []))
            throw new Exception("Cached app scope leaked across windows.");

        int predictions = 0;
        var local = new LocalScreenChoice((part, app, choices, _) =>
        {
            predictions++;
            if (app != "Studio" || !choices[0].Contains("Harvest")) throw new Exception("Stale ranking context.");
            return Task.FromResult<(int, double)?>((0, 0.93));
        }, ["Harvest filter"]);
        surface = new(Studio, Field, tab);
        surface.OnNavigate = _ => surface.Visible = [focused, tab];
        var onlyLocal = new ScreenPlanRunner(surface, null, local: local);
        result = await onlyLocal.RunAsync(Studio, "Focus the harvest field", _ => { }, default);
        surface.Check(result, true, 1, Field);
        if (predictions != 1 || result.NeedsProvider) throw new Exception("A known screen request left the device.");
        surface = new(Studio, Field, tab);
        onlyLocal = new ScreenPlanRunner(surface, null, local: local);
        result = await onlyLocal.RunAsync(Studio, "Focus the Wharf field", _ => { }, default);
        if (!result.NeedsProvider || surface.Sent.Count > 0) throw new Exception("A score authorized the wrong control.");
        surface.OnNavigate = _ => surface.Visible = [focused, tab];
        result = await onlyLocal.RunAsync(Studio, "Focus the Harvest filter", _ => { }, default);
        surface.Check(result, true, 1, Field);
        if (predictions != 1) throw new Exception("Literal and unrelated controls should bypass model inference.");
        var second = Field with { Label = "Harvest code", RuntimeId = "42.900" };
        if (await local.ChooseAsync("focus harvest", "Studio", [Field, second], default) != null ||
            await local.ChooseAsync("focus harvest volume", "Studio", [Field], default) != null ||
            await local.ChooseAsync("expand harvest", "Studio", [Field], default) != null ||
            predictions != 1) throw new Exception("An ineligible shortlist triggered model inference.");
        await CheckLocalRoutingAsync(tab, focused);
        await CheckTabDestinationsAsync(tab);
        await CheckCompletionAsync(tab, expanded);
        await CheckStepTimingsAsync();
        await CheckInterruptionAsync();
        await CheckPressStepsAsync();
        Console.WriteLine("Verified local ranking, provider replanning, stale evidence rejection, cancellation and Mattermost picker proof.");
    }

    // A provider reaches a goal nobody named a control for by pressing one plain button after another.
    private static async Task CheckPressStepsAsync()
    {
        var options = new ScreenNode("Options", "button", "42.374930", Bounds, "ready", "point");
        var theme = new ScreenNode("Dark theme", "button", "42.374931", Bounds, "ready", "point");
        var delete = new ScreenNode("Delete", "button", "42.374932", Bounds, "ready", "point");
        var link = new ScreenNode("Appearance", "link", "42.374933", Bounds, "ready", "point");
        ScreenNode Press(ScreenNode node) => node with { Operation = "press" };

        var surface = new Surface(Studio, options, delete);
        surface.OnNavigate = node => surface.Visible = node.Label == "Options" ? [options, delete, link] : [options, delete, link, theme];
        var result = await surface.Run(controls =>
        {
            if (controls.EnumerateArray().Any(control => control.GetProperty("label").GetString() == "Delete"))
                throw new Exception("A consequential name was offered as a step.");
            return surface.Turns switch
            {
                1 => Choose(Id(controls, Press(options)), false),
                2 => Choose(Id(controls, Press(link)), false),
                _ => Choose(Id(controls, Press(theme)))
            };
        }, request: "Turn on the dark theme");
        surface.Check(result, true, 3, Press(options), Press(link), Press(theme));
        if (result.Summary != "Pressed Dark theme" || surface.Turns != 3)
            throw new Exception("Three presses were not planned one screen at a time.");

        // The same button is never pressed twice, and a provider that insists gets nothing more to choose.
        surface = new(Studio, options);
        result = await surface.Run(controls => Choose(Id(controls, Press(options)), false), request: "Turn on the dark theme");
        surface.Check(result, false, 1, Press(options));

        // A press that opens another window ends the task there: done when it was the last step, stopped otherwise.
        foreach (bool final in new[] { true, false })
        {
            surface = new(Studio, options);
            surface.OnNavigate = _ => surface.Active = Chat;
            result = await surface.Run(controls => Choose(Id(controls, Press(options)), final), request: "Turn on the dark theme");
            surface.Check(result, final, 1, Press(options));
        }

        // A control the helper cannot find again was not pressed. It is dropped and the provider picks another.
        var night = theme with { Label = "Night colours" };
        surface = new(Studio, options, night);
        surface.OnNavigate = node => { if (node.Label == "Options") throw new StepUnavailableException(); };
        result = await surface.Run(controls => surface.Turns == 1 ? Choose(Id(controls, Press(options)), false) :
            controls.GetArrayLength() == 1 ? Choose(Id(controls, Press(night))) : throw new Exception("An unavailable control was offered again."),
            request: "Turn on the dark theme");
        surface.Check(result, true, 1, Press(options), Press(night));
        if (ScreenPlanRunner.Relevance("turn on dark mode", "Dark mode") != 2 || ScreenPlanRunner.Relevance("turn on dark mode", "Sign up") != 0)
            throw new Exception("Controls that share words with the goal are not offered first.");

        // Asking where a button is still only points, and a consequential name is never a step.
        surface = new(Studio, options);
        result = await surface.Run(controls => Choose(Id(controls, options)), request: "Where is Options");
        if (result.Point != options || surface.Sent.Count != 0) throw new Exception("A question about a button pressed it.");
        if (ScreenPlanRunner.Pressable(delete) || !ScreenPlanRunner.Pressable(theme) ||
            ScreenPlanRunner.Pressable(theme with { Role = "field" }) || ScreenPlanRunner.Pressable(Group))
            throw new Exception("The wrong controls can be pressed as a step.");
        foreach (string request in new[] { "Turn on dark mode", "Enable the spell checker", "Slå på mørk modus", "Change the theme" })
            if (!Companion.TaskRequest(request) || !ScreenPlanRunner.IsSafeGoal(request))
                throw new Exception($"Not treated as a task in the window in front: {request}");
        foreach (string request in new[] { "Turn on the setting and delete my files", "Change my password" })
            if (ScreenPlanRunner.IsSafeGoal(request)) throw new Exception($"An unsafe goal can be planned: {request}");
    }

    private static async Task CheckInterruptionAsync()
    {
        foreach (string phase in new[] { "before provider", "waiting for provider", "preview", "after action" })
        {
            using var stop = new CancellationTokenSource();
            var surface = new Surface(Studio, Group);
            bool requested = false;
            int calls = 0, boundary = -1;
            Task Checkpoint(int verified, CancellationToken token)
            {
                if (!requested) return Task.CompletedTask;
                boundary = verified;
                stop.Cancel();
                return Task.FromCanceled(token);
            }
            async Task<string> Ask(string instructions, string payload, CancellationToken token)
            {
                calls++;
                if (phase == "waiting for provider")
                {
                    requested = true;
                    await Task.Delay(1000, token);
                }
                return Choose(1);
            }
            surface.OnNavigate = _ =>
            {
                requested = phase == "after action";
                surface.Visible = [Group with { State = "expanded", Operation = "collapse" }, Field];
            };
            var runner = new ScreenPlanRunner(surface, Ask, preview: _ => requested = phase == "preview",
                checkpoint: Checkpoint);
            try
            {
                await runner.RunAsync(Studio, "Reveal Orchard tools and focus the Harvest filter",
                    _ => requested = phase == "before provider", stop.Token);
                throw new Exception("A steering request was ignored.");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            if (calls != (phase == "before provider" ? 0 : 1) || surface.Sent.Count != (phase == "after action" ? 1 : 0) ||
                boundary != surface.Sent.Count)
                throw new Exception("Missed the safe interruption boundary " + phase + ".");
        }
    }

    private static async Task CheckStepTimingsAsync()
    {
        var timings = new SessionTimings();
        var surface = new Surface(Studio, Field);
        var local = new LocalScreenChoice((_, _, _, _) => throw new Exception("Literal focus must bypass inference."), []);
        int previews = 0;
        var runner = new ScreenPlanRunner(surface, null, 80, local, timings: timings, preview: bounds =>
        {
            if (bounds != Field.Bounds || surface.Sent.Count != previews++)
                throw new Exception("Expected the current target before dispatch.");
        });
        surface.OnNavigate = _ => surface.Visible = [Field with { State = "focused", Operation = null }];
        const string goal = "Focus the Harvest filter";
        surface.Check(await runner.RunAsync(Studio, goal, _ => { }, default), true, 1, Field);
        surface.Visible = [Field];
        surface.OnNavigate = null;
        surface.Check(await runner.RunAsync(Studio, goal, _ => { }, default), false, 0, Field, Field);
        var summary = timings.Describe();
        if (previews != 2 || !summary.Contains("Steps · 1 verified · 1 unverified") ||
            !summary.Contains("Perception (4)") || !summary.Contains("Decision (2)") ||
            !summary.Contains("Dispatch (2)") || !summary.Contains("Verification (2)") ||
            summary.Contains(Studio.Name) || summary.Contains(Field.Label) || summary.Contains(Field.RuntimeId))
            throw new Exception("Expected bounded phase timings including a verification timeout and no screen content.");

        // A popup can take focus between showing a preview and starting the action.
        runner = new ScreenPlanRunner(surface, null, local: local, timings: timings, preview: _ => surface.Active = Chat);
        surface.Check(await runner.RunAsync(Studio, goal, _ => { }, default), false, 0, Field, Field);
        if (!timings.Describe().Contains("Steps · 1 verified · 1 unverified"))
            throw new Exception("A stopped preview was counted as an attempted dispatch.");
        using (timings.Measure(SessionTimings.Stage.Decision)) timings.Clear();
        if (!timings.Describe().StartsWith("No timings"))
            throw new Exception("A pending measurement survived clearing this session.");
    }

    private static async Task CheckTabDestinationsAsync(ScreenNode tab)
    {
        int predictions = 0, calls = 0;
        var local = new LocalScreenChoice((_, _, _, _) =>
        {
            predictions++;
            return Task.FromResult<(int, double)?>((0, 1));
        }, []);
        Task<string> Ask(string instructions, string prompt, CancellationToken token)
        {
            calls++;
            return Task.FromResult(Choose(1));
        }
        foreach (var (goal, label) in new[] {
            ("Go to calendar.", "Calendar"), ("Take me to the Calendar tab", "Calendar"),
            ("Can you go to the Winter inventory tab?", tab.Label), ("Gå til kalenderen", "Kalenderen"),
            ("Kan du gå til fanen Kalender?", "Kalender")
        })
        {
            var destination = tab with { Label = label };
            var surface = new Surface(Studio, Field, destination);
            surface.OnNavigate = n => surface.Visible = [Field, n with { State = "selected", Operation = null }];
            var runner = new ScreenPlanRunner(surface, Ask, local: local);
            surface.Check(await runner.RunAsync(Studio, goal, _ => { }, default), true, 1, destination);
            surface.Sent.Clear();
            surface.Check(await runner.RunAsync(Studio, goal, _ => { }, default), true, 0);
        }
        var calendar = tab with { Label = "Calendar" };
        foreach (string goal in new[] { "Don't go to Calendar", "Ikke gå til Calendar", "Go to Calendar or Mail",
            "Go to Calendar then send a message", "Take me to the work Calendar", "Go to the Calendar field" })
        {
            var surface = new Surface(Studio, calendar);
            var result = await new ScreenPlanRunner(surface, Ask, local: local).RunAsync(Studio, goal, _ => { }, default);
            surface.Check(result, false, 0);
        }
        var ambiguous = new Surface(Studio, calendar, calendar with { RuntimeId = "42.834" });
        ambiguous.Check(await new ScreenPlanRunner(ambiguous, Ask, local: local)
            .RunAsync(Studio, "Go to Calendar", _ => { }, default), false, 0);

        // The workflow has already been bound to a new window. Only this literal
        // tab is in scope, even when a planner or local ranker is available.
        foreach (string name in new[] { "Calendar", "Focus", "People", "Highlight" })
        {
            var item = tab with { Label = name };
            var surface = new Surface(Studio, item);
            var runner = new ScreenPlanRunner(surface, Ask, local: local, exactTab: true);
            surface.OnNavigate = n => surface.Visible = [n with { State = "selected", Operation = null }];
            surface.Check(await runner.RunAsync(Studio, "Go to " + name, _ => { }, default), true, 1, item);
            surface.Sent.Clear();
            surface.Check(await runner.RunAsync(Studio, "Go to " + name, _ => { }, default), true, 0);
        }
        foreach (var (goal, surface) in new[] {
            ("Go to Calendar", new Surface(Studio, Field with { Label = "Calendar" })),
            ("Go to Calendar", new Surface(Studio, Group with { Label = "Calendar" })),
            ("Go to Calendar", new Surface(Studio, calendar with { Label = "My Calendar" })),
            ("Go to Calendar", new Surface(Studio, calendar, Field with { RuntimeId = calendar.RuntimeId })),
            ("Go to Calendar", ambiguous),
            ("Go to Calendar then select Calendar", new Surface(Studio, calendar)),
            ("Select Calendar", new Surface(Studio, calendar))
        })
        {
            var runner = new ScreenPlanRunner(surface, Ask, local: local, exactTab: true);
            var result = await runner.RunAsync(Studio, goal, _ => { }, default);
            surface.Check(result, false, 0);
            if (result.NeedsProvider) throw new Exception("Literal workflow navigation requested a provider.");
        }
        if (predictions != 0 || calls != 0) throw new Exception("A literal or ambiguous tab request reached a model.");
    }

    private static async Task CheckCompletionAsync(ScreenNode tab, ScreenNode expanded)
    {
        var selected = tab with { State = "selected", Operation = null };
        var local = new LocalScreenChoice((_, _, _, _) => Task.FromResult<(int, double)?>(null), []);
        foreach (var (goal, first, intermediate, last, completed) in new[] {
            ("Select Winter inventory", Group, expanded, tab, selected),
            ("Bytt til Winter inventory", Group, expanded, tab, selected),
            ("Expand Orchard tools", tab, selected, Group, expanded),
            ("Utvid Orchard tools", tab, selected, Group, expanded),
            ("Collapse Orchard tools", tab, selected, expanded, Group),
            ("Lukk Orchard tools", tab, selected, expanded, Group)
        })
        {
            var memory = new ScreenRouteMemory();
            // The provider marks the first step final even though the requested operation is still missing.
            // Partial runs must not teach that route. A verified route can reuse just the intermediate step.
            foreach (var (available, expectedCalls) in new[] { (false, 1), (false, 1), (true, 1), (true, 0) })
            {
                var surface = new Surface(Studio, first);
                surface.OnNavigate = node => surface.Visible = node == last ? [completed] :
                    available ? [intermediate, last] : [intermediate];
                Task<string> Ask(string instructions, string payload, CancellationToken token)
                {
                    surface.Turns++;
                    using var json = JsonDocument.Parse(payload);
                    return Task.FromResult(Choose(Id(json.RootElement.GetProperty("controls"), first)));
                }
                var result = await new ScreenPlanRunner(surface, Ask, local: local, memory: memory)
                    .RunAsync(Studio, goal, _ => { }, default);
                if (available) surface.Check(result, true, 2, first, last);
                else surface.Check(result, false, 1, first);
                if (surface.Turns != expectedCalls) throw new Exception("Cached an incomplete route or lost a verified step.");
            }
        }
        var already = new Surface(Studio, selected);
        var mismatch = await new ScreenPlanRunner(already, null, local: local)
            .RunAsync(Studio, "Expand the Winter inventory tab", _ => { }, default);
        already.Check(mismatch, false, 0);
    }

    private static async Task CheckLocalRoutingAsync(ScreenNode tab, ScreenNode focused)
    {
        var selected = tab with { State = "selected", Operation = null };
        var surface = new Surface(Studio, tab);
        surface.OnNavigate = node => surface.Visible = node == tab ? [selected, Field] : [selected, focused];
        int predictions = 0, provider = 0;
        var local = new LocalScreenChoice((_, _, _, _) =>
        {
            predictions++;
            return Task.FromResult<(int, double)?>((0, 0.94));
        }, []);
        Task<string> Ask(string instructions, string payload, CancellationToken token)
        {
            provider++;
            using var json = JsonDocument.Parse(payload);
            return Task.FromResult(Choose(json.RootElement.GetProperty("controls")[0].GetProperty("id").GetInt32()));
        }
        foreach (string request in new[] {
            "Select Winter inventory, then focus the Harvest filter",
            "Velg Winter inventory og fokuser på Harvest filter",
            "Velg Winter inventory så sett markøren i Harvest filter",
            "Velg Winter inventory og så flytt markøren til Harvest filter"
        })
        {
            surface.Sent.Clear();
            surface.Visible = [tab];
            var result = await new ScreenPlanRunner(surface, Ask, local: local).RunAsync(Studio, request, _ => { }, default);
            surface.Check(result, true, 2, tab, Field);
            if (provider != 0 || predictions != 0) throw new Exception("Exact clauses left the local matcher.");
        }

        surface.Sent.Clear();
        surface.Visible = [tab];
        const string mixed = "Select Winter inventory then put the cursor in the crop search box";
        var partial = await new ScreenPlanRunner(surface, null, local: local).RunAsync(Studio, mixed, _ => { }, default);
        surface.Check(partial, false, 1, tab);
        if (partial.NeedsProvider) throw new Exception("A partially completed action could be replayed.");

        surface.Sent.Clear();
        surface.Visible = [tab];
        var completed = await new ScreenPlanRunner(surface, Ask, local: local).RunAsync(Studio, mixed, _ => { }, default);
        surface.Check(completed, true, 2, tab, Field);
        if (provider != 1) throw new Exception("The provider should see only the unmatched screen.");

        var reports = tab with { Label = "Sales reports" };
        var sales = selected with { Label = "Sales", RuntimeId = "42.100" };
        var open = tab with { Label = "Open", RuntimeId = "42.101", Role = "button", Operation = "point" };
        surface = new Surface(Studio, sales, open, reports);
        surface.OnNavigate = _ => surface.Visible = [reports with { State = "selected", Operation = null }];
        foreach (var request in new[] { "Select Sales reports tab", "Open Sales reports" })
        {
            surface.Sent.Clear();
            surface.Visible = [sales, open, reports];
            var result = await new ScreenPlanRunner(surface, Ask, local: local).RunAsync(Studio, request, _ => { }, default);
            surface.Check(result, true, 1, reports);
            if (provider != 1) throw new Exception("A verb or shorter name masked the literal object.");
        }

        int beforeConflict = provider;
        foreach (var (goal, control) in new[] {
            ("Focus Departure city", Field with { Label = "Arrival city" }),
            ("Focus Departure city", Field with { Label = "City" }),
            ("Fokuser på Departure city", focused with { Label = "City" }),
            ("Select Sales reports tab", sales with { State = "ready", Operation = "select" }),
            ("Velg Sales reports", sales)
        })
        {
            surface = new Surface(Studio, control);
            var conflict = await new ScreenPlanRunner(surface, Ask, local: local).RunAsync(Studio, goal, _ => { }, default);
            surface.Check(conflict, false, 0);
            if (conflict.NeedsProvider || provider != beforeConflict || predictions != 0)
                throw new Exception("A conflicting label reached a model.");
        }

        surface = new Surface(Studio, Field);
        var location = await new ScreenPlanRunner(surface, Ask, local: local)
            .RunAsync(Studio, "Show me where the Harvest filter field is", _ => { }, default);
        surface.Check(location, true, 0);
        if (location.Point?.Label != Field.Label || provider != beforeConflict || predictions != 0)
            throw new Exception("A location request should point locally without navigating.");

        int beforeLoad = provider;
        surface = new Surface(Studio, Field with { Label = "Harvest filter settings" });
        var loading = new LocalScreenChoice((_, _, _, _) =>
        {
            surface.Visible = [Field];
            return Task.FromResult<(int, double)?>(null);
        }, []);
        surface.OnNavigate = _ => surface.Visible = [focused];
        var loaded = await new ScreenPlanRunner(surface, Ask, local: loading)
            .RunAsync(Studio, "Focus Harvest filter", _ => { }, default);
        surface.Check(loaded, true, 1, Field);
        if (provider != beforeLoad) throw new Exception("The app finished loading but stale labels left the device.");

        var teams = new Destination(71, 32, "ms-teams");
        if (!Companion.OtherApp("Åpne Teams", "Studio", ["Microsoft Teams"], []) ||
            Companion.OtherApp("Open Microsoft Teams", teams.Name, ["Microsoft Teams"], []) ||
            Companion.CanAutoPlan(teams, "Open the menu", true) ||
            Companion.CanAutoPlan(Studio, "Open the menu", false) ||
            !Companion.CanAutoPlan(Studio, "Open the menu", true))
            throw new Exception("Wrong automatic routing for Teams or a cold local model.");
        surface = new Surface(teams, Field);
        foreach (string goal in new[] {
            "Åpne Teams, send en melding til Johan - kommer du inn?",
            "Open Teams and message Johan - are you coming in?",
            "Open Teams then DM Johan", "Åpne Teams og gi Johan beskjed om møte",
            "Open Teams then tell Johan to come inside"
        })
        {
            if (Companion.CanAutoPlan(Studio, goal, true)) throw new Exception("A chat could share automatically.");
            var result = await surface.Run(_ => Choose(1), request: goal);
            surface.Check(result, false, 0);
            if (surface.Turns > 0) throw new Exception("A message escaped the local route.");
        }
    }
}
