using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Clicky;

internal enum StepKind { Open, Site, Shortcut, Click, Point, Wait, Require, Describe, Buttons, Domain, Note, WriteCapture, Draft,
    SeekTab, SeekOrOpen, ScrollUntil, ScreenPoint, SearchApps, OutlookView, SelectTab }

internal sealed record WorkflowStep(StepKind Kind, string Value, WorkflowApp? App = null, MattermostRequest? Draft = null,
    string? Direction = null, WorkflowApp[]? Candidates = null)
{
    // Never echo a note, address path, contact, or chat message into the pointer or timing report.
    internal string Label => Kind switch
    {
        StepKind.Open => "Open " + App!.Name,
        StepKind.Site => "Open " + new Uri(Value).Host,
        StepKind.Shortcut => Commands.Labels[Value],
        StepKind.Click => "Click " + Value,
        StepKind.Point or StepKind.ScreenPoint => "Show " + Value,
        StepKind.SeekTab => "Find matching tab",
        StepKind.SeekOrOpen => "Find or open " + Value,
        StepKind.SearchApps => "Find in named apps",
        StepKind.OutlookView => "Outlook · " + MailPlan.Label(Value),
        StepKind.SelectTab => "Select " + Value,
        StepKind.ScrollUntil => "Find on this page",
        StepKind.Wait => "Find " + Value,
        StepKind.Require => "Check for " + Value,
        StepKind.Describe => "Check this window",
        StepKind.Buttons => "Read button names",
        StepKind.Domain => "Check website domain",
        StepKind.Note or StepKind.WriteCapture => "Write in Notepad",
        StepKind.Draft => "Verify message",
        _ => throw new InvalidOperationException()
    };
}

// Compile the entire request before touching another window. UI labels, captured data and draft bodies are never
// parsed as commands. A provider's proposal is compiled here like typed text, then restricted by ModelPlan and reviewed.
internal sealed record WorkflowPlan(WorkflowStep[] Steps, WorkflowStep[]? Alternative = null)
{
    internal const int MaxLength = 4096;
    private const RegexOptions Ignore = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    internal static readonly Regex Separator = new(
        @"(?:[,;.]?\s+\b(?:and then|then|and|after that|next(?=,)|og så|og deretter|deretter|så|og)\b[ ,]*" +
        @"|[.,;]\s+(?=(?:open|switch|show|point|zoom|click|type|launch|scroll|go|write|check|åpne|bytt|skriv|rull|klikk|gå|sjekk|vis)\b))", Ignore);
    private static readonly Regex Scoped = new(
        @"^(?:in|i) ([\p{L}\p{N} _-]{1,60}?)(?:,\s*|\s+(?=(?:type|show|point|click|find|write|go to|skriv|klikk|gå til)\b))(.+)$", Ignore);
    private static readonly Regex InApp = new(
        @"^((?:show me|point to|find|locate|click|scroll|go to|switch to|vis meg|pek på|finn|klikk på|rull|gå til|bytt til) .+?) (?:in|i) ([\p{L}\p{N} _-]{1,60})[.!?]*$", Ignore);
    private static readonly Regex Conditional = new(
        @"^(?:if (?:you (?:can )?see (?:the )?(?<label>[^,]{1,64}?)|(?:the )?(?<label>[^,]{1,64}?) is visible)|" +
        @"hvis (?:du ser (?<label>[^,]{1,64}?)|(?<label>[^,]{1,64}?) er synlig))(?:,\s*(?:then |så )?|\s+(?:then|så) )(.+)$", Ignore);
    private static readonly Regex AlternativeGuard = new(@",?\s+(?:otherwise|ellers)\s+(?=if |hvis )", Ignore);
    private static readonly Regex SeekOrOpen = new(@"^(?:find or open|finn eller åpne) (.+)$", Ignore);
    private static readonly Regex SeekTab = new(
        @"^(?:(?:find|go to|switch to|show me) (?:the |a )?(?:browser )?tab (?:with|showing|for|containing|that has)|(?:finn|gå til|bytt til) (?:fanen|en fane) med) (?:the )?(.+?)(?: button)?$", Ignore);
    private static readonly Regex ScrollUntil = new(
        @"^(?:scroll|rull)(?: (down|up|ned|opp))? (?:until|til) (?:(?:you (?:can )?see|du ser) )?(?:the )?(.+?)(?: button)?(?: is visible| appears| er synlig)?$", Ignore);
    private static readonly Regex ScreenPoint = new(
        @"^(?:show me where|show me|point to|find|locate|where is|vis meg|pek på|finn|hvor er|hvor finner jeg) (.+?)(?: is)? (?:on (?:my |the )?screen|på skjermen)\??$", Ignore);
    private static bool Adaptive(string text) => SeekTab.IsMatch(text) || SeekOrOpen.IsMatch(text) ||
        ScrollUntil.IsMatch(text) || ScreenPoint.IsMatch(text);
    private static readonly Regex DirectNote = new(@"^(?:type|write|skriv) (?:a note )?(?:in notepad|i notisblokk)\b", Ignore);
    private static readonly Regex NoteGoal = new(
        @"^(?:write|put|copy|save|list|note down|skriv|kopier)\s+(?:a list of |down )?(?:the |this |its |my )?" +
        @"(?<what>(?:current |active |website |site |page |current website |current page |current site )?domain(?: name)?|domenet|" +
        @"(?:visible |available |on-screen )?buttons?(?: on (?:my |the )?screen)?|synlige knapper) (?:to|into|in|i) (?:notepad|notisblokk)[.!?]*$", Ignore);
    private static readonly Regex NoteText = new(
        @"^(?:type|write|skriv)(?: (?:a note )?in notepad| i notisblokk)?(?: saying| that says| the text)?[ :,]+(.+)$", Ignore);
    private static readonly Regex Open = new(@"^(?:open|launch|start|switch to|åpne|bytt til) (.+)$", Ignore);
    private static readonly Regex SelectTab = new(@"^(?:go to|gå til|take me to) (?:the )?(.+)$", Ignore);
    private static readonly Regex MailApp = new(@"^(?:open|launch|start|switch to|åpne|bytt til) (?:microsoft )?(outlook|gmail)$", Ignore);
    private static readonly Regex Point = new(
        @"^(?<verb>point to|show me|where is|find|locate|highlight|wait for|check for|wait until you see|click on|click|press|tap|pek på|vis meg|finn|vent på|klikk på|trykk på) (?:the )?(.+?)(?: button| link)?$", Ignore);
    internal static readonly Regex Guard = new(
        @"\b(?:no|not|don['’]?t|never|stop|cancel|except|unless|instead|without|or|if|but|ignore|skip|delete|submit|password|passcode|api key|credit card|clipboard|token|secret|pay|buy|nor|ikke|aldri|stopp|avbryt|uten|unntatt|eller|hvis|men|slett|betal|passord)\b", Ignore);
    private static readonly Regex IsAction = new(
        @"^(?:open|launch|start|switch|go|visit|take me to|click|press|point|find|where is|show|locate|highlight|wait|check|next|previous|new tab|zoom|scroll|back|forward|describe|list|copy|put|note down|write|type|in|i|åpne|bytt|gå|besøk|klikk|trykk|pek|vis|finn|vent|neste|forrige|rull|skriv|kopier|sjekk)\b", Ignore);
    internal static bool IsActionClause(string part) => IsAction.IsMatch(part);
    internal static bool HasLiteralTail(string part) => AppSearch.Candidate(part) || NoteText.IsMatch(part) ||
        Regex.IsMatch(part, @"^(?:message|dm|tell|draft|compose|send|skriv en melding)\b", Ignore);
    private static readonly Regex DraftHead = new(
        @"^(?:(?:open|launch|start|switch to|in|åpne|bytt til|i) matter\s*most\b|(?:write|draft|send|compose|message|dm|tell|skriv|send)\b)", Ignore);

    internal static bool Candidate(string text)
    {
        string phrase = Commands.StripCourtesy(Commands.Normalize(text));
        if (Adaptive(phrase) || AppSearch.Candidate(phrase) || NoteGoal.IsMatch(phrase)) return true;
        if (Conditional.Match(phrase) is { Success: true } guard) return IsActionClause(guard.Groups[1].Value);
        if (!IsActionClause(phrase)) return false;
        // "I" can be a pronoun or a Norwegian app scope. Require an actual scoped instruction.
        if (phrase.StartsWith("i ") || phrase.StartsWith("in "))
            return Scoped.Match(phrase) is { Success: true } scope && IsActionClause(scope.Groups[2].Value);
        return Separator.IsMatch(phrase) || InApp.IsMatch(phrase) || DirectNote.IsMatch(phrase) ||
            phrase.StartsWith("switch to ") || phrase.StartsWith("bytt til ");
    }

    internal static WorkflowPlan Outlook(MailPlan plan, WorkflowApp desktop)
    {
        if (plan.Uncertain != null || plan.Provider is not ("" or "Outlook") || plan.Views.Length == 0 ||
            plan.Views.Any(view => view is not ("mail" or "calendar" or "today" or "tomorrow")))
            throw new InvalidOperationException("The full Outlook request couldn’t be verified.");
        return new([new(StepKind.Open, "", desktop),
            .. plan.Views.Select(view => new WorkflowStep(StepKind.OutlookView, view, desktop))]);
    }

    internal static WorkflowPlan? Parse(string text, Destination target, AppCatalog apps, Preferences settings, NameMapping[] names,
        bool whole = false)
    {
        if (text.Length > MaxLength) throw Invalid();
        if (!whole && !text.Contains(' ') && !text.Contains(';')) return null;
        string raw = Regex.Replace(text.Trim(), @"^(?:(?:please|vennligst),? )?(?:(?:can|could|would) you |(?:kan|kunne|vil) du )?(?:(?:please|vennligst),? )?", "", Ignore);
        var condition = Conditional.Match(raw);
        if (whole && condition.Success) throw Invalid();
        WorkflowStep[]? alternative = null;
        if (condition.Success)
        {
            raw = condition.Groups[1].Value;
            var split = AlternativeGuard.Match(raw);
            if (split.Success)
            {
                // A missing control is never positive evidence. Require another explicit, verifiable guard.
                string other = raw[(split.Index + split.Length)..];
                if (AlternativeGuard.IsMatch(other) || !Conditional.IsMatch(other) ||
                    Regex.IsMatch(raw, @"\b(?:write|type|message|tell|send|draft|skriv|dm|compose)\b", Ignore)) throw Invalid();
                alternative = Parse(other, target, apps, settings, names)?.Steps ?? throw Invalid();
                raw = raw[..split.Index];
            }
        }
        string command = Commands.StripCourtesy(Commands.Normalize(raw));
        if (condition.Success && !IsAction.IsMatch(command)) throw Invalid();
        if (!IsAction.IsMatch(command) && !ScreenPoint.IsMatch(command))
        {
            if (whole) throw Invalid();
            return null;
        }
        // Preserve complete requests to the dedicated draft parser, including dictated connectors.
        if (!condition.Success && DraftHead.IsMatch(raw) && MattermostRequest.Parse(raw, IsChat(target)) is { Recipient.Length: > 0 })
        {
            if (whole) throw Invalid();
            return null;
        }

        Match scope = Scoped.Match(raw);
        bool noteGoal = NoteGoal.IsMatch(raw);
        bool directNote = DirectNote.IsMatch(raw);
        bool switching = Regex.IsMatch(command, @"^(?:switch to|bytt til) ", Ignore);
        if (!whole && !condition.Success && !Separator.IsMatch(raw) && Commands.Website(raw) is { Route: Route.Website }) return null;
        if (!whole && switching && !condition.Success && !Adaptive(command) && !Separator.IsMatch(raw) &&
            (!settings.Context || Commands.BrowserShortcut(command) != null || MailRecognition.Parse(command) != null))
            return null;
        bool single = Adaptive(command) || AppSearch.Candidate(command) || switching;
        if (!whole && !scope.Success && !noteGoal && !directNote && !condition.Success && !single && !Separator.IsMatch(raw) && !InApp.IsMatch(raw)) return null;
        if (raw.Any(char.IsControl)) throw Invalid();
        var clauses = scope.Success ? new List<string> { "switch to " + scope.Groups[1].Value } : [];
        string rest = scope.Success ? scope.Groups[2].Value : raw;
        while (true)
        {
            // A text argument terminates the instruction. Do not interpret a second command inside it.
            if (HasLiteralTail(rest))
            {
                clauses.Add(rest);
                break;
            }
            var split = Separator.Match(rest);
            if (!split.Success) { clauses.Add(rest); break; }
            string first = rest[..split.Index].Trim();
            clauses.Add(first);
            rest = rest[(split.Index + split.Length)..].Trim();
            if (rest.Length == 0) throw Invalid();
            if (Open.IsMatch(first) && !IsAction.IsMatch(rest) &&
                split.Value.Trim().ToLowerInvariant() is "and" or "og" && !DraftHead.IsMatch(rest))
                rest = "open " + rest;
        }
        if (!whole && clauses.Count < 2 && !noteGoal && !directNote && !condition.Success && !single && !InApp.IsMatch(raw)) return null;
        var steps = new List<WorkflowStep>();
        if (condition.Success)
        {
            string label = condition.Groups["label"].Value.Trim();
            if (!WindowContext.SafeLabel(label) || Guard.IsMatch(label) || Separator.IsMatch(label)) throw Invalid();
            steps.Add(new(StepKind.Require, label));
        }
        bool browser = BrowserEvidence.IsBrowser(target), chat = IsChat(target);
        bool notepad = string.Equals(target.Name, "notepad", StringComparison.OrdinalIgnoreCase);
        WorkflowApp Resolve(string name, bool reuse)
        {
            var aliases = names.Where(n => n.Scope == "app" && n.Alias.Equals(name, StringComparison.OrdinalIgnoreCase))
                .Select(n => n.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (aliases.Length > 1 || aliases.Length == 1 && !aliases[0].Equals(name, StringComparison.OrdinalIgnoreCase) &&
                (apps.NamesInStart.Contains(name, StringComparer.OrdinalIgnoreCase) ||
                 name.ToLowerInvariant() is "calculator" or "notepad" or "file explorer" or "mattermost" or "edge" or "chrome" or "firefox"))
                throw Invalid();
            if (aliases.Length == 0 && apps.Exact(name) == null && AppRoles.Named(name) is { } role)
                name = role.Builtin ?? AppRoles.Direct(role, apps, names) ?? name;
            return WorkflowApp.Resolve(aliases.FirstOrDefault() ?? name, apps, settings, preferExisting: reuse);
        }
        void Launch(string name, bool reuse = false)
        {
            var app = Resolve(name, reuse);
            steps.Add(new(StepKind.Open, "", app));
            browser = app.IsBrowser;
            chat = app.Name.Equals("Mattermost", StringComparison.OrdinalIgnoreCase);
            notepad = app.Name.Equals("Notepad", StringComparison.OrdinalIgnoreCase);
        }

        void AddMail(MailPlan mail)
        {
            if (!settings.Context)
                throw new InvalidOperationException("Turn on active window recognition in General so I can verify each step.");
            if (mail.Views.Length == 0 || mail.Uncertain != null) throw Invalid();
            // Don’t fall back to a same-named Start shortcut or an unverified web account.
            var targets = MailTarget.Resolve(mail, settings, apps);
            if (targets is not [{ Desktop: { } desktop }])
                throw new InvalidOperationException("This sequence needs a single verified Outlook app. Check the mail default in Settings.");
            var bound = Outlook(mail, desktop);
            bool active = steps.LastOrDefault() is { Kind: StepKind.OutlookView } previous && previous.App == desktop;
            steps.AddRange(active ? bound.Steps[1..] : bound.Steps);
            browser = chat = notepad = false;
        }

        for (int i = 0; i < clauses.Count; ++i)
        {
            string clause = clauses[i].Trim();
            if (AppSearch.Parse(clause, name => Resolve(name, true), out string query) is { } candidates)
            {
                if (i != clauses.Count - 1) throw Invalid();
                steps.Add(new(StepKind.SearchApps, query, Candidates: candidates));
                continue;
            }
            // An explicitly opened app takes precedence for a bare tab name, e.g. "Teams, then go
            // to Calendar". A dated read or a personal inbox still needs the bound mail capability.
            string commandPart = Commands.StripCourtesy(Commands.Normalize(clause));
            if (MailApp.Match(commandPart) is { Success: true } source && i + 1 < clauses.Count &&
                MailPlan.Parse("open " + source.Groups[1].Value + " and " + clauses[i + 1]) is { Views.Length: > 0 } group)
            {
                AddMail(group);
                i++;
                continue;
            }
            bool tabInApp = steps.LastOrDefault()?.Kind is StepKind.Open or StepKind.SelectTab &&
                SelectTab.IsMatch(commandPart);
            if (MailPlan.Parse(clause) is { } mail &&
                !(tabInApp && mail.Provider == "" && mail.Views is ["calendar" or "mail"] &&
                  !Regex.IsMatch(commandPart, @"\b(?:my|min)\b")))
            {
                // "In Teams, check my calendar" cannot be answered by a different app.
                if (scope.Success && i == 1) throw Invalid();
                AddMail(mail);
                continue;
            }
            if (InApp.Match(clause) is { Success: true } goal && Commands.Website(clause) is not { Route: Route.Website } &&
                (!Adaptive(clause) || Adaptive(goal.Groups[1].Value)))
            {
                // The requested control belongs to a named app. Resolve it before looking for the control.
                if (Guard.IsMatch(goal.Groups[2].Value)) throw Invalid();
                Launch(goal.Groups[2].Value, true);
                clause = goal.Groups[1].Value;
            }
            string phrase = Commands.StripCourtesy(Commands.Normalize(clause)).TrimEnd('?');
            bool last = i == clauses.Count - 1;
            if (phrase == "") throw Invalid();
            if (NoteGoal.Match(clause) is { Success: true } capture)
            {
                bool domain = Regex.IsMatch(capture.Groups["what"].Value, "domain|domenet", Ignore);
                if (domain && !browser) throw new InvalidOperationException("Select a browser before asking for its domain.");
                steps.Add(new(domain ? StepKind.Domain : StepKind.Buttons, ""));
                Launch("Notepad");
                steps.Add(new(StepKind.WriteCapture, ""));
            }
            else if (last && chat && MattermostRequest.Parse(clause, true) is { Recipient.Length: > 0, Body.Length: > 0 } draft)
                steps.Add(new(StepKind.Draft, "", Draft: draft));
            else if (last && NoteText.Match(clause) is { Success: true } note)
            {
                if (DirectNote.Match(clause) is { Success: true } directive)
                {
                    if (note.Groups[1].Index < directive.Length) throw Invalid();
                    Launch("Notepad");
                }
                if (!notepad) throw Invalid();
                string body = note.Groups[1].Value.Trim();
                if (body.Length == 0) throw Invalid();
                char closing = body[0] switch { '“' => '”', '‘' => '’', '«' => '»', '"' => '"', '\'' => '\'', _ => '\0' };
                if (closing != '\0')
                {
                    int end = body.LastIndexOf(closing);
                    if (end <= 1 || body[(end + 1)..] is not ("" or "." or "!" or "?") ||
                        closing != '\'' && body[1..end].Contains(closing)) throw Invalid();
                    body = body[1..end];
                }
                else if (Separator.IsMatch(body) || body.Contains('"') || Guard.IsMatch(body))
                    throw new InvalidOperationException("Put the full Notepad text in quotes. Nothing ran.");
                if (!Executor.ValidNotepadText(body)) throw Invalid();
                steps.Add(new(StepKind.Note, body));
            }
            else if (SeekOrOpen.Match(phrase) is { Success: true } fallback)
            {
                string host = fallback.Groups[1].Value;
                if (!BrowserState.IsDomain(host) || Commands.Website("open " + host) is not { Route: Route.Website })
                    throw Invalid();
                steps.Add(new(StepKind.SeekOrOpen, host));
                browser = true;
                chat = notepad = false;
            }
            else if (SeekTab.Match(phrase) is { Success: true } tab)
            {
                string label = tab.Groups[1].Value.Trim();
                if (!browser || !BrowserState.IsDomain(label) && (!WindowContext.SafeLabel(label) || Guard.IsMatch(label)))
                    throw Invalid();
                steps.Add(new(StepKind.SeekTab, label));
            }
            else if (Commands.Website(clause) is { Route: Route.Website } site)
            {
                if (site.Detail.Length > 2048 || new Uri(site.Detail).Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
                    Regex.IsMatch(site.Detail, @"%(?:0[0-9a-f]|1[0-9a-f]|22|5c|7f)", Ignore)) throw Invalid();
                steps.Add(new(StepKind.Site, site.Detail));
                browser = true;
                chat = notepad = false;
            }
            else if (Guard.IsMatch(phrase) || phrase.IndexOfAny([';', '"', '“', '”', '«', '»']) >= 0) throw Invalid();
            else if (ScrollUntil.Match(phrase) is { Success: true } scroll)
            {
                string label = scroll.Groups[2].Value.Trim();
                if (!browser || !WindowContext.SafeLabel(label)) throw Invalid();
                steps.Add(new(StepKind.ScrollUntil, label,
                    Direction: scroll.Groups[1].Value is "up" or "opp" ? "scroll_up" : "scroll_down"));
            }
            else if (ScreenPoint.Match(phrase) is { Success: true } visual)
            {
                string label = visual.Groups[1].Value.Trim();
                if (!last || !WindowContext.SafeLabel(label)) throw Invalid();
                steps.Add(new(StepKind.ScreenPoint, label));
            }
            else if (Commands.BrowserShortcut(phrase) is string shortcut)
            {
                if (!browser || shortcut is "reload" or "find") throw Invalid();
                steps.Add(new(StepKind.Shortcut, shortcut));
            }
            else if (SelectTab.Match(phrase) is { Success: true } navigation)
            {
                string name = navigation.Groups[1].Value;
                if (browser || !ScreenReader.SafeName(name) || !ScreenPlanRunner.IsSafeGoal(phrase)) throw Invalid();
                steps.Add(new(StepKind.SelectTab, name));
            }
            else if (last && (Companion.AsksAboutWindow(phrase) || phrase is "describe it" or "what can i click" or "show buttons" or "list buttons"))
                steps.Add(new(StepKind.Describe, ""));
            else if (Open.Match(phrase) is { Success: true } open)
            {
                string name = open.Groups[1].Value;
                if (name.Contains('@') || name.Contains('.') || name.Contains('/') || name.Contains(':')) throw Invalid();
                Launch(name switch
                {
                    "kalkulatoren" or "kalkulator" => "Calculator", "notisblokk" => "Notepad",
                    "filutforsker" or "filutforskeren" => "File Explorer", "matter most" => "Mattermost", _ => name
                // Opening an app that is already running brings its window forward instead of starting a second one.
                }, true);
            }
            else if (Point.Match(phrase) is { Success: true } point)
            {
                string verb = point.Groups["verb"].Value;
                string label = point.Groups[1].Value.Trim();
                bool click = verb is "click" or "click on" or "press" or "tap" or "klikk på" or "trykk på";
                if (label.Length is 0 or > 80 || !WindowContext.SafeLabel(label) ||
                    click && !Commands.DirectNavigation(new(Route.ConfirmClick, label), label)) throw Invalid();
                if (click && !browser && label is "new tab" or "zoom in" or "zoom out") throw Invalid();
                var kind = click ? StepKind.Click : !last || verb is "wait for" or "check for" or "wait until you see" or "vent på"
                    ? StepKind.Wait : StepKind.Point;
                steps.Add(new(kind, label));
            }
            else throw Invalid();
        }
        if (steps.Count == 0) throw Invalid();
        if (!settings.Context)
            throw new InvalidOperationException("Turn on active window recognition in General so I can verify each step.");
        return new(steps.ToArray(), alternative);

        static bool IsChat(Destination app) => string.Equals(app.Name, "Mattermost", StringComparison.OrdinalIgnoreCase);
        static InvalidOperationException Invalid() => new("I can’t verify that sequence. Nothing ran. Try “Open Calculator, then open Notepad”.");
    }
}
