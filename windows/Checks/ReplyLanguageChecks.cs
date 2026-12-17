using System;
using System.Threading.Tasks;

namespace Clicky;

internal static class ReplyLanguageChecks
{
    internal static async Task RunAsync()
    {
        static void Expect(string expected, string text, string? detected = null, string? fallback = null)
        {
            string actual = ReplyLanguage.Resolve(text, detected, fallback);
            if (actual != expected) throw new Exception($"Expected '{expected}' for {text}, got '{actual}'.");
        }

        Expect("no", "HVA kan jeg gjøre her?", "en");
        Expect("no", "Korleis kan eg byte fane?", "en");
        Expect("no", "Gå tilbake.", "sv", "en");
        Expect("no", "Gå tillbake.", "sv", "en");
        Expect("sv", "Gå tillbaka.", "sv", "en");
        Expect("no", "Åpne New Tab", "en");
        Expect("no", "Hva betyr «How do I find the next page?»", "en");
        Expect("no", "Hei! Can you help? Eg treng hjelp med dette.");
        Expect("en", "Can you explain “hva kan jeg hjelpe deg med”?", "no");
        Expect("en", "What's the time in Brønnøysund?", "nb-NO");
        Expect("en", "Open Søk", "no");
        Expect("en", "Hei, can you help me with this?");
        Expect("", "Microsoft Teams");
        Expect("", "Windows Hello");
        Expect("", "Åse");
        Expect("", "https://example.com/how-to/open");
        Expect("", "OK", "auto", "turbo-auto");
        Expect("no", "OK", "NB-no", "en");
        Expect("no", "OK", fallback: "nn_NO");
        Expect("no", "Glide", "und", "turbo-no");
        Expect("en", "Glide", "en-GB", "no");
        Expect("en", "42", fallback: "fast");
        Expect("fr", "Bonjour !", "FR", "no");
        Expect("de", "Wie geht es dir am Morgen?", "de-DE", "en");

        // The provider may answer in another language, or with only a number or a name.
        if (ReplyLanguage.ForReply("Du kan velge “Open the next tab”.", "en") != "no" ||
            ReplyLanguage.ForReply("The button is called «Åpne en ny fane».", "no") != "en" ||
            ReplyLanguage.ForReply("Selvfølgelig!", "en") != "no" ||
            ReplyLanguage.ForReply("Good morning!", "no") != "en" ||
            ReplyLanguage.ForReply("42.", "no") != "no" ||
            ReplyLanguage.ForReply("Microsoft Teams", "fr") != "fr")
            throw new Exception("The voice didn't follow the spoken answer or its language fallback.");

        var commands = new Commands((_, _) => throw new Exception("Local answer reached prediction."));
        foreach (string text in new[] { "Hei, Glide!", "Hallo!", "God morgen.", "Hvordan går det?", "Hva heter du?",
            "Kven er du?", "Hvor mye er klokken?", "Kva er klokka?", "Hva er datoen i dag?", "Kva dag er det?",
            "Hvilken app er dette?", "Kan du hjelpe meg?", "Kva kan du gjere?", "Tusen takk!" })
        {
            var answer = await commands.DecideAsync(text, "msedge", default,
                (_, _) => throw new Exception("Local answer reached app discovery."));
            Expect("no", text, "en");
            if (answer.Route != Route.Answer || ReplyLanguage.ForReply(answer.Detail, "en") != "no")
                throw new Exception($"Missing Norwegian answer for {text}.");
        }
        if (Commands.ImmediateShortcut("Gå tillbake.", false) != "back" ||
            Commands.ImmediateShortcut("Ikke gå tillbake.", false) != null ||
            Commands.ImmediateShortcut("Gå tillbake.", true) != null)
            throw new Exception("Unexpected routing of the spoken Norwegian back shortcut.");
    }
}
