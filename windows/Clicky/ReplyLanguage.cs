using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Clicky;

internal static class ReplyLanguage
{
    // Quoted labels, examples and URLs are often in a different language from the question.
    private static readonly Regex Words = new(
        """«[^«»]*»|“[^“”]*”|‘[^‘’]*’|"[^"]*"|\B'[^']*'\B|`[^`]*`|""" +
        @"(?:https?://|\w+[.@]\w)\S*|windows hello\b|microsoft to do\b|(?<word>\w+)");

    // Prefer whole words over spelling cues. A contact called Åse or an app called Teams
    // says nothing about which language the user is speaking.
    private static readonly HashSet<string> Norwegian = new((
        "hva hvem hvor hvordan hvilken hvilket hvilke hvorfor når kva kven kor korleis kvifor forstår " +
        "jeg eg dere meg deg mitt ditt vil kunne skal blir dette ikke ikkje og eller til fra nå også " +
        "gjerne bare takk tusen hei heisann hjelp hjelpe hyggelig nei heter heiter klokken klokka datoen " +
        "kveld gjør gjøre gjere betyr svar svare svaret snakker snakke norsk engelsk forklare åpne opne " +
        "klart selvfølgelig sjølvsagt spørsmål ferdig åpnet finnes funnet skjermen " +
        "vennligst vær snill velg avbryt stopp tilbake tillbake frem fram neste forrige fane fanen " +
        "opp ned oppover nedover inn ut litt rull skroll oppdater siden søk vis skriv sjekk").Split(' '));

    private static readonly HashSet<string> English = new((
        "what who where how which why when whose can could would should will do does did have has " +
        "you your my me we this that these those the it is are not and or with from to " +
        "please thanks thank hello hi hey help welcome yes sure today means answer speak try use english " +
        "good morning evening ready absolutely question select show find search write check " +
        "stop cancel back forward next previous tab page up down out little reload refresh switch " +
        "done opened selected buttons visible").Split(' '));

    internal static string Resolve(string text, string? detected = null, string? fallback = null)
    {
        string? hint = LanguageCode(detected) ?? LanguageCode(fallback);
        int score = 0;
        foreach (Match match in Words.Matches(text.Trim().ToLowerInvariant()))
        {
            string word = match.Groups["word"].Value;
            // An instruction can introduce a label in the other language, e.g. “Åpne New Tab”.
            if (match.Index == 0)
            {
                if (word is "åpne" or "opne" or "bytt" or "pek" or "klikk" or "trykk" or "forklar") return "no";
                if (word is "open" or "launch" or "go" or "point" or "click" or "press" or "explain") return "en";
            }
            if (Norwegian.Contains(word)) score++;
            if (English.Contains(word)) score--;
            // Common words shared with other languages shouldn't override a third language from speech.
            if (hint is null or "no" or "en")
            {
                if (word is "hallo" or "ja" or "dag" or "morgen" or "kan" or "du" or "vi" or "min" or "din"
                    or "er" or "var" or "har" or "det" or "den" or "med" or "på" or "så") score++;
                if (word is "in" or "was" or "am") score--;
            }
        }
        if (score != 0) return score > 0 ? "no" : "en";
        return hint ?? "";
    }

    internal static string ForReply(string answer, string requestLanguage) =>
        Resolve(answer, fallback: requestLanguage);

    private static string? LanguageCode(string? language)
    {
        string code = language?.Trim().ToLowerInvariant() ?? "";
        if (code.StartsWith("turbo-", StringComparison.Ordinal)) code = code[6..];
        return code.Split('-', '_')[0] switch
        {
            "nb" or "nn" or "no" => "no",
            "en" or "fast" => "en",
            "und" => null,
            var tag when tag.Length is 2 or 3 && Regex.IsMatch(tag, "^[a-z]+$") => tag,
            _ => null
        };
    }
}
