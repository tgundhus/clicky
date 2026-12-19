using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Controls;

namespace Clicky;

internal static class MailPlanChecks
{
    internal const string Request = "Open my email and check my calendar for today";

    internal static Task RunAsync()
    {
        const string package = "Microsoft.OutlookForWindows_8wekyb3d8bbwe";
        var outlook = new AppCatalog.Entry("Outlook", package + "!Microsoft.OutlookforWindows", package, "", "");
        var catalog = new AppCatalog([outlook]);
        var empty = new AppCatalog([outlook with { Package = "test", Id = "test!Outlook" }]);
        var automatic = new Preferences();
        int cases = 0;

        MailPlan Expect(string text, params string[] views)
        {
            var result = MailPlan.Parse(text);
            if (result == null || !result.Views.SequenceEqual(views) || result.Uncertain != null ||
                MailTarget.Resolve(result, automatic, catalog) is not [{ Desktop: not null }] ||
                QuestionScope.MayAskAutomatically(text, new Destination(12, 14, "msedge"), false))
                throw new Exception("Bad local mail plan for " + text);
            ++cases;
            return result;
        }

        var sample = Expect(Request, "mail", "today");
        Expect("Open my email. Go to calendar.", "mail", "calendar");
        Expect("Åpne e-posten min og sjekk kalenderen min for i dag", "mail", "today");
        Expect("Gå til kalenderen", "calendar");
        Expect("Vis dagens kalender", "today");
        Expect("Show today's calendar", "today");
        Expect("Go to calendar.", "calendar");
        Expect("Check calendar in Outlook", "calendar");
        Expect("Open Outlook and check my calendar for today", "mail", "today");
        Expect("Åpne e-post. Sjekk kalenderen min for i dag.", "mail", "today");
        Expect("Check my calendar for tomorrow", "tomorrow");
        Expect("Sjekk kalenderen min i morgen", "tomorrow");
        Expect("Gå til kalenderen i morgen", "tomorrow");
        Expect("Open my email and show tomorrow's calendar", "mail", "tomorrow");
        Expect("Check my meetings for tomorrow", "tomorrow");
        Expect("Show me my schedule today", "today");
        Expect("Open my email and check my appointments tomorrow", "mail", "tomorrow");
        foreach (string compound in new[] { "Open settings and click calendar", "Open Teams, then go to Calendar",
            "Go to Calendar in Teams", "Gå til kalenderen i Teams", "Åpne Teams og gå til kalenderen",
            "Open Outlook and check my calendar for today, then open Calculator",
            "Open my email and then launch Calculator", "Open my calendar, click Settings",
            "Open Teams, then check my calendar tomorrow", "Open my email and check my calendar for tomorrow, then open Calculator",
            "Show me Calendar on my screen", "Vis meg kalenderen på skjermen",
            "Open Notepad and type “remember to call and check my calendar”",
            "Open Teams and send a message to Alex: please check my calendar and open my email",
            "Åpne e-post og sjekk kalenderen min for i dag og åpne kalkulator" })
            if (MailPlan.Parse(compound) != null || !MailPlan.MentionsCapability(compound))
                throw new Exception("Mail took ownership of a general workflow: " + compound);
        foreach (string named in new[] { "Open my personal mail", "Check my personal mail", "Check my work inbox", "Åpne innboksen for work",
            "Open work@example.com", "Open my inbox for research dot example dot org" })
            if (MailPlan.Parse(named) != null || MailRecognition.Parse(named) is not { Key.Length: > 0 } ||
                QuestionScope.MayAskAutomatically(named, new(456, 789, "msedge"), false))
                throw new Exception("A requested account was replaced by the default.");
        foreach (string privateText in new[] { "Check my calendar in two days", "Sjekk kalenderen min i overmorgen",
            "Go to calendar in two days", "Check my mail tomorrow",
            "Open my calendar and invite a friend", "Check my personal agenda", "Check my personal emails",
            "Check my latest mail today", "Pull up my work inbox", "Check my correspondence tomorrow" })
            if (MailPlan.Parse(privateText) is not { Views.Length: 0 } ||
                QuestionScope.MayAskAutomatically(privateText, new(456, 789, "msedge"), false))
                throw new Exception("A private navigation request escaped local routing.");
        if (Companion.Summary(null, false).Contains("no meetings") ||
            !Companion.Summary(new(4, 3), false).Contains("4 timed entries") ||
            !Companion.Summary(new(1, 1), true).Contains("1 tidsblokk ") ||
            !Companion.Summary(new(2, 1), false, true).StartsWith("Tomorrow I can see 2 timed entries") ||
            Companion.Summary(null, false, true).Contains("Tomorrow I can see"))
            throw new Exception("Schedule wording lost visible calendar scope.");
        foreach (string first in new[] { "open my email", "show my e-mail", "go to the inbox", "check my mail" })
        foreach (string next in new[] { "check my calendar for today", "show today's calendar", "go to my calendar today" })
        foreach (string join in new[] { " and ", " then ", ", then ", " and then ", ". " })
        foreach (string start in new[] { "", "Please ", "Can you please " })
            Expect(start + first + join + next + "?", "mail", "today");
        foreach (string first in new[] { "åpne innboksen", "vis meg eposten min", "sjekk e-post" })
        foreach (string next in new[] { "sjekk kalenderen for i dag", "gå til kalenderen min i dag", "vis dagens kalender" })
        foreach (string join in new[] { " og ", " og så ", ", deretter " })
            Expect("Kan du " + first + join + next + "?", "mail", "today");
        foreach (string phrase in new[] { "Don't open my calendar", "Ikke åpne innboksen", "Go to calendar and delete my appointments",
            "What is my calendar?", "How do I open my email?", "Open email and send the message", "Open Google Calendar and check Outlook mail",
            "Open my inbox or calendar", "Open my work inbox", "Open my personal mail", "Open my email and then launch calc", "Go to calendar and not mail",
            "Open mail and", "Open Outlook", "Open my email\nand check my calendar", "Send a message to Morgan: open my email" })
            if (MailPlan.Parse(phrase) is { Views.Length: > 0 }) throw new Exception("Unsafe mail action " + phrase);
        if (MailPlan.Parse("Open my email and pull up my agenda")?.Bind("calendar").Views is not ["mail", "calendar"])
            throw new Exception("A ranked step lost an earlier request.");

        var google = new MailShortcut("Gmail", "alias+one@example.org");
        var office = new MailShortcut("Outlook", "alex@example.org");
        var multiple = automatic with { Mail = [google, office] };
        if (MailTarget.Resolve(sample, automatic, empty).Length != 0 ||
            MailTarget.Resolve(sample, multiple, catalog).Length != 2 ||
            MailTarget.Resolve(sample, multiple with { MailDefault = "Outlook" }, catalog) is not [{Desktop: not null}] ||
            MailTarget.Resolve(sample, multiple with { MailDefault = MailDefaults.Key(office) }, catalog)[0].Account != office ||
            MailTarget.Resolve(sample, multiple with { MailDefault = "invalid" }, catalog).Length != 0 ||
            MailTarget.Resolve(sample, automatic with { Mail = [google] }, catalog)[0].Account != google)
            throw new Exception("An ambiguous account, unapproved handler or stale default was used.");
        var explicitGoogle = MailPlan.Parse("Go to Google Calendar") ?? throw new Exception("Missing explicit provider.");
        var destination = MailTarget.Resolve(explicitGoogle, multiple with { MailDefault = "Outlook" }, catalog).Single();
        if (destination.Account != google || destination.Url("today", new(2026, 10, 1)) !=
            "https://calendar.google.com/calendar/r/day/2026/10/1?authuser=alias%2Bone%40example.org")
            throw new Exception("The explicit calendar provider was lost.");

        using var panel = new Companion(multiple with { Client = "codex", Spoken = false },
            new Shortcuts((_, _, _) => true, _ => { }, "", ""))
        {
            ShowActivated = false, ShowInTaskbar = false, Topmost = false, Opacity = 0, Left = -20000, Top = -20000,
            CaptureForCheck = (_, _) => throw new Exception("A local command attempted screen sharing.")
        };
        panel.Show();
        try
        {
            foreach (bool voice in new[] { false, true })
            {
                panel.RunQuestionFixture(Request, new Destination(555, 444, "msedge"), voice);
                if (!panel.Options.Children.OfType<Button>().Any(b => Equals(b.Content, "Set default")) ||
                    panel.Options.Children.OfType<Button>().Count(b => b.Content.ToString()!.Contains('@')) != 2)
                    throw new Exception("Glide routed a mail request to the wrong handler.");
            }
        }
        finally { panel.Close(); }

        double[] times = new double[1000];
        for (int i = 0; i < times.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            if (MailTarget.Resolve(MailPlan.Parse(Request)!, automatic, catalog) is not [{ Desktop: not null }])
                throw new Exception("Inconsistent destination.");
            times[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
        }
        Array.Sort(times);
        Console.WriteLine($"{cases} English/Norwegian mail and calendar cases passed. Warm local parse and bind median {times[499]:F1} / p95 {times[949]:F1} µs.");
        return Task.CompletedTask;
    }
}
