using System;
using System.IO;

namespace Clicky;

internal static class ReplyPhonemeChecks
{
    internal static void Run(string verifiedDirectory)
    {
        string previous = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = verifiedDirectory;
            using var phonemes = new ReplyPhonemes(verifiedDirectory);
            const string phrase = "First: start; next, stop. Done? Yes!";
            string english = phonemes.Convert("en", phrase);
            if (english != "fˈɜːst: stˈɑːt; nˈɛkst, stˈɒp. dˈʌn? jˈɛs!")
                throw new Exception("The pinned English voice lost clause boundaries or punctuation.");
            if (phonemes.Convert("no", "Åpne nå, Åse. Er du klar?") != "ˈɔpna nˈoː, ˈoːsa. ˌɛːr dʉː klˈar?")
                throw new Exception("The pinned Norwegian voice lost UTF-8 characters or punctuation.");
            if (phonemes.Convert("en", phrase) != english)
                throw new Exception("The previous voice changed the next pronunciation.");

            foreach (string text in new[] { "<speak>Hello</speak>", "[[h@loU]]", "Hello\0world", "\u0001+20pTest",
                "Hidden\u202ecommand", new string('a', 241) })
                Reject("en", text);
            Reject("fr", "Bonjour");
            phonemes.Dispose();
            try { phonemes.Convert("en", "Done."); throw new Exception("A terminated voice remained active."); }
            catch (ObjectDisposedException) { }

            void Reject(string language, string text)
            {
                try { phonemes.Convert(language, text); }
                catch (InvalidDataException) { return; }
                throw new Exception("The phonemizer accepted unsupported input.");
            }
        }
        finally { Environment.CurrentDirectory = previous; }
    }
}
