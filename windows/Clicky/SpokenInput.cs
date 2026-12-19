using System;
using System.Text.RegularExpressions;

namespace Clicky;

// What kind of thing the user just said, decided locally before anything runs. The kind chooses what happens
// to it: an aside is dropped, "stop" ends the work, an answer goes to the question on screen, a correction
// replaces the command it corrects, a fragment waits for its other half, and the rest joins the queue.
internal enum SpokenKind { Aside, Stop, Answer, Correction, Fragment, Question, Dictation, Command }

internal static class SpokenInput
{
    private const RegexOptions Loose = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Yes = new(
        @"^(?:yes|yeah|yep|yes please|yes,? (?:do it|go ahead|send it|i am sure|i'm sure)|do it|go ahead|confirm|send it|ok(?:ay)?,? (?:do it|send it|go ahead)|" +
        @"ja|ja takk|ja,? (?:gjør det|send den|jeg er sikker)|gjør det|bekreft|send den)$", Loose);
    private static readonly Regex No = new(
        @"^(?:no|nope|no thanks|no,? (?:don't|do not|cancel)|don't|do not|cancel(?: that| it)?|never ?mind|nei|nei takk|ikke gjør det|avbryt)$", Loose);
    private static readonly Regex Corrected = new(
        @"^(?:no|nei|sorry|actually|wait|i mean|i meant|scratch that|make that|eller nei|unnskyld|jeg mente|jeg mener)(?:,| -|:)? " +
        @"(?:(?:no|nei|sorry|actually|i mean|i meant|jeg mente),? )?(?<rest>.{3,})$", Loose);
    private static readonly Regex Asks = new(
        @"^(?:what|who|whom|whose|where|when|why|how|which|is|are|was|were|does|do|did|has|have|should|" +
        @"hva|hvem|hvor|hvordan|hvorfor|når|hvilken|hvilket|hvilke|er|har|bør)\b", Loose);
    private static readonly Regex Dictates = new(@"^(?:write|type|dictate|paste|skriv|lim inn|dikter)\b", Loose);

    private static string Plain(string text) => text.Trim().TrimEnd('.', '!', '?', '…', ' ');

    // True for yes, false for no, null when it is neither. Only a whole short answer counts.
    internal static bool? Answer(string text)
    {
        string plain = Plain(text);
        if (plain.Length > 40) return null;
        return Yes.IsMatch(plain) ? true : No.IsMatch(plain) ? false : null;
    }

    // "No, open Outlook instead" → "open Outlook instead". Null when nothing is being corrected.
    internal static string? Correction(string text) =>
        Corrected.Match(Plain(text)) is { Success: true } match ? match.Groups["rest"].Value.Trim() : null;

    private const string Starter =
        @"(?:open|start|launch|run|close|quit|minimi[sz]e|maximi[sz]e|restore|switch|go|check|show|find|search|look|write|type|paste|click|press|" +
        @"send|tell|read|scroll|play|pause|stop|create|make|turn|enable|disable|select|choose|copy|save|what|who|where|when|why|how|which|" +
        @"åpne|lukk|minimer|maksimer|bytt|gå|sjekk|vis|finn|søk|skriv|lim|klikk|trykk|les|rull|spill|lag|velg|kopier|lagre|slå|" +
        @"hva|hvem|hvor|hvordan|hvorfor|når)\b";
    private static readonly Regex Boundary = new(
        @"(?:,? (?:and then|and also|and after that|then|and|og så|og deretter|og etterpå|deretter|og)|,|;|\.) +(?:(?:also|then|please|så|også) +)?(?=" + Starter + ")", Loose);
    private static readonly Regex Opening = new(
        @"^(?:(?:can|could|would|will) you |kan du |please |vennligst |first,? |først,? )*" + Starter, Loose);

    // "Minimize Notepad and open the calculator" is two commands in one breath. A boundary only counts where the
    // next words start a new command, so "search for cats and dogs" and "write salt and pepper" stay whole.
    internal static string[] Split(string text)
    {
        string spoken = text.Trim();
        if (spoken.Length is < 8 or > 400 || !Opening.IsMatch(spoken)) return [spoken];
        static int Words(string part) => part.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        var cuts = new System.Collections.Generic.List<(int End, int Next)>();
        int start = 0;
        foreach (Match boundary in Boundary.Matches(spoken))
        {
            if (Words(spoken[start..boundary.Index]) < 2) continue;
            cuts.Add((boundary.Index, boundary.Index + boundary.Length));
            start = boundary.Index + boundary.Length;
        }
        // A last piece of one word is not a command of its own.
        if (cuts.Count > 0 && Words(spoken[cuts[^1].Next..].TrimEnd('.', '!', '?', ' ')) < 2) cuts.RemoveAt(cuts.Count - 1);
        if (cuts.Count is 0 or > 5) return [spoken];
        var parts = new string[cuts.Count + 1];
        start = 0;
        for (int index = 0; index < cuts.Count; index++)
        {
            parts[index] = spoken[start..cuts[index].End].Trim();
            start = cuts[index].Next;
        }
        parts[^1] = spoken[start..].Trim();
        return parts;
    }

    internal static SpokenKind Classify(string text)
    {
        string plain = Plain(text);
        if (plain.Length == 0 || Commands.IsThinkingAloud(text)) return SpokenKind.Aside;
        if (Commands.CancelsWork(text)) return SpokenKind.Stop;
        if (Answer(text) != null) return SpokenKind.Answer;
        if (Commands.IsUnfinished(text)) return SpokenKind.Fragment;
        if (Correction(text) != null) return SpokenKind.Correction;
        if (Dictates.IsMatch(plain)) return SpokenKind.Dictation;
        if (text.TrimEnd().EndsWith('?') || Asks.IsMatch(plain)) return SpokenKind.Question;
        return SpokenKind.Command;
    }

    internal static string Name(SpokenKind kind) => kind switch
    {
        SpokenKind.Question => "question", SpokenKind.Dictation => "text", _ => "command"
    };
}
