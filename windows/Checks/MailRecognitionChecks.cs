using System;
using System.Linq;

namespace Clicky;

internal static class MailRecognitionChecks
{
    internal static void Run()
    {
        var work = new MailShortcut("Outlook", "Work@example.com");
        var alex = new MailShortcut("Gmail", "alex.smith+test@research.example.org");
        var other = new MailShortcut("Outlook", "alex@company.example");
        MailShortcut[] accounts = [work, alex, other, new("Outlook", "work@example.com"),
            new("Unknown", "someone@example.com"), new("Gmail", "not an address")];

        void Expect(string phrase, params MailShortcut[] expected)
        {
            var matches = MailRecognition.Parse(phrase)?.Match(accounts) ?? [];
            if (!matches.SequenceEqual(expected))
                throw new Exception($"Wrong mailbox choices for ‘{phrase}’.");
        }

        Expect("Open work at example dot com", work);
        Expect("Åpne work krøllalfa example punktum com", work);
        Expect("Open WORK@example.com.", work);
        Expect("Could you please check my work inbox?", work);
        Expect("Open my inbox", work, alex, other);
        Expect("Sjekk innboksen min", work, alex, other);
        Expect("Kan du vise innboksen min?", work, alex, other);
        Expect("Åpne innboksen for work", work);
        Expect("Switch to Outlook", work, other);
        Expect("Show my alex inbox", alex, other);
        Expect("Open Gmail for alex", alex);
        Expect("Show me my Alex Smith Gmail inbox", alex);
        Expect("Open my inbox for research dot example dot org", alex);
        Expect("Open alex dot smith plus test at research dot example dot org", alex);
        Expect("Open my company mailbox", other);

        static void Direct(string phrase, MailShortcut[] known, MailShortcut[] approved, bool expected)
        {
            var request = MailRecognition.Parse(phrase) ?? throw new Exception("Mailbox command missed.");
            if (request.Direct(request.Match(known), approved) != expected)
                throw new Exception($"Wrong inbox approval for ‘{phrase}’.");
        }
        Direct("Could you please check my work inbox?", accounts, [work], true);
        Direct("Open work at example dot com", accounts, [work], true);
        Direct("Sjekk innboksen for work", accounts, [work], true);
        Direct("Open work@example.com", accounts, [], false);
        Direct("Open my inbox", [work], [work], false);
        Direct("Open Outlook", [work], [work], false);
        Direct("Open my Alex inbox", accounts, [other], false);
        Direct("Open my work inbox", [work, new("Gmail", "work@other.org")], [work], false);
        Direct("Open my Alex inbox", [alex], [alex], false);
        Direct("Open my company mailbox", accounts, [other], false);
        Direct("Open my Gmail for alex.smith", accounts, [alex], false);
        Direct("Open alex.smith+test@research.example.org", accounts, [alex], true);
        Direct("Open my unknown inbox", accounts, [work], false);
        Direct("Open work@example.com", [work, new("Gmail", "work@example.com")], [work], false);
        if (MailRecognition.Parse("Open Outlook") is not { OutlookApp: true } ||
            MailRecognition.Parse("Check my Outlook inbox") is not { OutlookApp: false })
            throw new Exception("Opening the desktop app must remain distinct from an inbox request.");

        foreach (string phrase in new[] { "", "open work", "alex", "work at example", "alex@research.example.org",
            "Gmail for work@example.com", "send an email to work@example.com", "email work@example.com",
            "don't open my work inbox", "open my work inbox and send a message", "what is gmail",
            "check in with alex", "open example.com", "gmail for al", "work@example.com?subject=Hi",
            "unknown@example.com", "someone@example.com", "open outlook calendar", "work@example.com",
            "ikke åpne innboksen for work", "åpne innboksen for work og send en melding" })
            Expect(phrase);

        string hints = MailRecognition.Hints(accounts);
        if (hints != "Work, example, alex, smith, research, company" || hints.Contains('@'))
            throw new Exception("Speech hints must omit addresses, tags and duplicates.");
        var many = Enumerable.Range(0, 26).Select(index =>
            new MailShortcut("Outlook", $"account{(char)('a' + index)}@domain.example")).ToArray();
        if (MailRecognition.Hints(many).Length > 110 || MailRecognition.Hints([]) != "")
            throw new Exception("Mailbox hints must fit the local vocabulary budget.");
    }
}
