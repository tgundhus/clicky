using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Clicky;

// A plan names effects, never UI labels to click or text to run. Resolve every clause before dispatch.
internal sealed record MailPlan(string[] Views, string Provider, string? Uncertain = null)
{
    private const string Verb = @"(?:open(?: up)?|launch|start|switch to|go to|take me to|bring me to|get me to|pull up|bring up|show(?: me)?|display|check|look at|let me see|åpne|opne|bytt til|gå til|ta meg til|hent opp|vis(?:e)?(?: meg)?|sjekk(?:e)?|se på)";
    private static readonly Regex Request = new(
        @"\A(?:" + Verb + @" )?(?:my |the |min )?(?:(?<app>google|outlook|gmail|microsoft outlook)[ -])?" +
        @"(?:(?<date>today['’]s|dagens|tomorrow['’]s|morgendagens) )?" +
        @"(?<what>mail(?:box)?|e[ -]?mail(?:s)?|inbox|gmail|outlook|e[ -]?post(?:en)?|mailen|innboks(?:en)?|postkass(?:a|en|e)|calendar|kalender(?:en)?)" +
        @"(?: min)?(?: (?:in|on|i|på) (?<app>outlook|google|gmail|microsoft outlook))?" +
        @"(?: (?:for )?(?<date>today|i dag|idag|tomorrow|i morgen|imorgen))?\z");
    private static readonly Regex Action = new(@"\A" + Verb + " ");
    private static readonly Regex Noun = new(
        @"\b(?:mail|mailbox|inbox|e[ -]?mails?|e[ -]?post(?:en)?|mailen|innboks(?:en)?|postkass(?:a|en|e)|" +
        @"calendar|kalender(?:en)?|correspondence|agenda|appointments|meetings|schedule)\b");
    private static readonly Regex Indirect = new(
        @"\A" + Verb + @" (?:my |the )?(?:daily |latest |upcoming |incoming )?" +
        @"(?:correspondence|mail|agenda|appointments|meetings|schedule)\z");
    // With a day, "check my meetings for tomorrow" can only mean the calendar. Only the undated words need ranking.
    private static readonly Regex DatedAgenda = new(
        @"\A" + Verb + @" (?:my |the )?(?:daily |latest |upcoming |incoming )?" +
        @"(?:agenda|appointments|meetings|schedule)(?: for)? (?<date>today|tomorrow)\z");
    // "Go to Calendar in Teams" binds a tab in that app. A relative date is never an app name.
    private static readonly Regex ScopedCalendar = new(
        @"\A(?:go to|switch to|show me|gå til|bytt til|vis meg) (?:the )?(?:calendar|kalender(?:en)?) (?:in|i) " +
        @"(?!morgen\b|går\b|overmorgen\b)(?!.*\b(?:days?|weeks?|months?|years?|hours?|dager?|uker?|måneder?|år|timer?)\b)[\p{L}][\p{L}\p{N} _-]{0,59}\z");
    private static readonly Regex ScreenLabel = new(
        @"\A(?:show me|vis meg) .+ (?:button|knappen|on (?:my |the )?screen|på skjermen)\z");

    internal static bool MentionsCapability(string text) => Noun.IsMatch(Commands.Normalize(text)) ||
        Regex.IsMatch(text, @"\b(?:gmail|outlook)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static MailPlan? Parse(string text)
    {
        if (text.Length is 0 or > 600 || text.Any(char.IsControl)) return null;
        string phrase = Commands.StripCourtesy(Commands.Normalize(text));
        if (!Action.IsMatch(phrase) || !Noun.IsMatch(phrase)) return null;
        string[] parts = WorkflowPlan.Separator.Split(phrase);
        var views = new List<string>();
        bool mixed = false;
        string provider = "";
        string? uncertain = null;
        foreach (string part in parts)
        {
            var match = Request.Match(part);
            if (!match.Success)
            {
                // A note or message can contain words that look like mail commands.
                if (WorkflowPlan.HasLiteralTail(part) || ScreenLabel.IsMatch(part)) return null;
                if (DatedAgenda.Match(part) is { Success: true } dated)
                {
                    views.Add(dated.Groups["date"].Value);
                    continue;
                }
                if (uncertain == null && Indirect.IsMatch(part))
                {
                    uncertain = part;
                    views.Add("unknown");
                    continue;
                }
                // Defer the entire mixed sequence to WorkflowPlan. Keep checking later clauses so
                // an unsupported private request still stops locally before any app or provider runs.
                if (ScopedCalendar.IsMatch(part) || parts.Length > 1 && WorkflowPlan.IsActionClause(part) &&
                    (!Action.IsMatch(part) || !Noun.IsMatch(part) || Commands.Website(part) is { Route: Route.Website }))
                {
                    mixed = true;
                    continue;
                }
                // A complete named inbox belongs to MailRecognition. Unrecognized qualifiers
                // cannot silently fall back to the default account or an automatic provider call.
                if (parts.Length == 1 && (Commands.Website(part) != null || MailRecognition.Parse(part) != null))
                    return null;
                return Action.IsMatch(part) && Noun.IsMatch(part) ||
                    parts.Length > 1 && parts.Any(p => Request.IsMatch(p) && Noun.IsMatch(p) || Indirect.IsMatch(p))
                    ? new([], "") : null;
            }
            string noun = match.Groups["what"].Value;
            bool mail = !noun.StartsWith("calendar", StringComparison.Ordinal) &&
                !noun.StartsWith("kalender", StringComparison.Ordinal);
            var apps = match.Groups["app"].Captures;
            if (apps.Count > 1 || match.Groups["date"].Captures.Count > 1) return new([], "");
            string app = apps.Count == 0 ? "" : apps[0].Value;
            if (noun is "gmail" or "outlook")
            {
                if (app != "") return new([], "");
                app = noun;
            }
            string source = app switch { "google" or "gmail" => "Google", "" => "", _ => "Outlook" };
            if (source.Length != 0 && provider.Length != 0 && source != provider) return new([], "");
            if (source.Length != 0) provider = source;
            string date = match.Groups["date"].Value;
            if (mail && date.Length != 0) return new([], "");
            bool tomorrow = date.StartsWith("tomorrow", StringComparison.Ordinal) || date is "morgendagens" or "i morgen" or "imorgen";
            views.Add(mail ? "mail" : date.Length == 0 ? "calendar" : tomorrow ? "tomorrow" : "today");
        }
        return mixed ? null : new(views.ToArray(), provider, uncertain);
    }

    internal MailPlan Bind(string view)
    {
        if (view is not ("mail" or "calendar") || Uncertain == null)
            throw new InvalidOperationException("Unknown mail or calendar action.");
        return new(Views.Select(step => step == "unknown" ? view : step).ToArray(), Provider);
    }

    internal static string Label(string view) => view switch
    {
        "mail" => "Mail", "calendar" => "Calendar", "today" => "Today", "tomorrow" => "Tomorrow", _ => throw new ArgumentException("Unknown view.")
    };
}

internal sealed record MailTarget(string Key, WorkflowApp? Desktop = null, MailShortcut? Account = null)
{
    internal string Name => Desktop != null ? "Outlook" : Account?.Provider ?? (Key == "Google" ? "Google" : "Outlook on the web");
    internal string Label => Account == null ? Name : $"{Name}  {Account.Address}";

    // Approved shortcuts only. Cached addresses and installed-app popularity are never account choices.
    internal static MailTarget[] Resolve(MailPlan plan, Preferences user, AppCatalog apps)
    {
        var desktop = WorkflowApp.NewOutlook(apps);
        var approved = user.Mail ?? [];
        var chosen = MailDefaults.Resolve(user.MailDefault, approved);
        bool Matches(MailShortcut item) => plan.Provider == "" ||
            item.Provider == (plan.Provider == "Google" ? "Gmail" : "Outlook");
        static MailTarget Saved(MailShortcut item) => new(MailDefaults.Key(item), Account: item);
        if (chosen != null && Matches(chosen)) return [Saved(chosen)];
        if (plan.Provider == "" || user.MailDefault == plan.Provider || plan.Provider == "Outlook" && user.MailDefault == "OutlookWeb")
        {
            if (user.MailDefault is "Google" or "OutlookWeb") return [new(user.MailDefault)];
            if (user.MailDefault == "Outlook") return desktop == null ? [] : [new("Outlook", desktop)];
            if (user.MailDefault != "" && chosen == null) return [];
        }
        var accounts = approved.Where(Matches).Select(Saved).ToArray();
        if (accounts.Length != 0) return accounts;
        if (plan.Provider == "Google") return [new("Google")];
        if (desktop != null) return [new("Outlook", desktop)];
        return plan.Provider == "Outlook" ? [new("OutlookWeb")] : [];
    }

    internal string Url(string view, DateTime date)
    {
        if (Desktop != null || view is not ("mail" or "calendar" or "today" or "tomorrow")) throw new InvalidOperationException();
        bool google = Key == "Google" || Account?.Provider == "Gmail";
        if (view == "mail") return Account != null ? Mailboxes.InboxUrl(Account.Provider, Account.Address) :
            google ? "https://mail.google.com/" : "https://outlook.office.com/mail/";
        string host = google ? "https://calendar.google.com/calendar/" :
            Account != null && Mailboxes.InboxUrl(Account.Provider, Account.Address).StartsWith("https://outlook.live.com/", StringComparison.Ordinal)
                ? "https://outlook.live.com/calendar/" : "https://outlook.office.com/calendar/";
        if (view == "tomorrow") date = date.AddDays(1);
        string path = view is "today" or "tomorrow" ? FormattableString.Invariant($"{(google ? "r/day" : "view/day")}/{date.Year}/{date.Month}/{date.Day}") : "";
        string hint = Account == null ? "" : (google ? "?authuser=" : "?login_hint=") + Uri.EscapeDataString(Account.Address);
        return host + path + hint;
    }
}
