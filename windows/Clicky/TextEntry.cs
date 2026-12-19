using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

// "Write hello there", "type cute cats in the search box": the user's own words, written into one text field
// of the window in front. The helper only writes into an empty field, never into a password field, and
// never submits. Pressing Send stays a separate, confirmed button press.
internal static class TextEntry
{
    internal sealed record Request(string Label, string Text, bool Append = false);

    private const RegexOptions Loose = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Write = new(
        @"^(?:(?:can|could|would|will) you |kan du )?(?:please |vennligst )?(?:(?<append>add|append|also write|also type|continue with|legg til|skriv også|fortsett med)|write|type|paste|skriv|lim inn) (?:in |inn )?(?<text>.+?)" +
        @"(?: (?:in|into|inn i|i) (?:(?:the|this|that|my) )?(?:(?<here>here|her|(?:text )?(?:field|box)|text ?box|tekstfeltet|feltet)|" +
        @"(?<field>[\p{L}][\p{L} -]{0,40}?) ?(?:field|box|text ?box|bar|input|-?feltet|-?boksen)))?$", Loose);
    // "Write to Kari", "write an email", "write that down" ask for something else.
    private static readonly Regex NotText = new(
        @"^(?:to|til|an?|en|et|ei|me|him|her|them|us|it|this|that|down|up|back|something|noe|notepad|notisblokk)\b", Loose);
    private static readonly Regex PressSend = new(
        @"^(?:(?:can|could|would|will) you |kan du )?(?:please |vennligst )?(?:(?:click|press|hit|tap|push|trykk|klikk)(?: on| på)? (?:the )?send(?: button|-?knappen)?|" +
        @"send (?:it|this|that|the (?:e-?mail|mail|message)|den|e-?posten|meldingen)(?: now| nå)?)$", Loose);

    internal static Request? Parse(string text)
    {
        string spoken = text.Trim().TrimEnd('.', '!', ' ');
        if (Regex.IsMatch(spoken, @"^(?:can|could|would|will|kan) ", Loose)) spoken = spoken.TrimEnd('?', ' ');
        if (spoken.Length is 0 or > 500 || Write.Match(spoken) is not { Success: true } match) return null;
        string written = match.Groups["text"].Value.Trim().Trim('"', '“', '”', '«', '»').Trim();
        if (written.Length == 0 || NotText.IsMatch(written) || !Executor.ValidNotepadText(written)) return null;
        string field = match.Groups["field"].Value.Trim();
        // "Add milk to the list" and "add a column" ask an app for something. Only "add … to the text" style requests are text.
        bool append = match.Groups["append"].Success;
        if (append && Regex.IsMatch(written, @"^(?:an?|the|en|et|ei|to|til|my|min|mitt)\b", Loose)) return null;
        return new(field.Equals("søke", StringComparison.OrdinalIgnoreCase) ? "søk" : field, written, append);
    }

    internal static bool AsksToPressSend(string text) => PressSend.IsMatch(text.Trim().TrimEnd('.', '!', ' '));
}

public partial class Companion
{
    private async Task<bool> TryWriteAsync(string text, Destination target, CancellationToken token)
    {
        // Notepad keeps its own verified writer.
        if (target.Window == IntPtr.Zero || target.Name == "Notepad" || TextEntry.Parse(text) is not { } entry) return false;
        ClearConversation();
        bool norwegian = requestLanguage == "no";
        await target.RestoreAsync(handle, token);
        Hide();
        try { await Executor.Shared.WriteAsync(target, entry.Label, entry.Text, token, entry.Append); }
        catch (Executor.DeniedException)
        {
            Note(norwegian ? "Jeg kan bare skrive én linje med vanlig tekst." : "I can only write one line of plain text.");
            return true;
        }
        catch (InvalidOperationException error) when (error is not Executor.NoteUnverifiedException && error.Message.StartsWith("The app or control", StringComparison.Ordinal))
        {
            Note(entry.Label.Length == 0
                ? (norwegian ? "Klikk i tekstfeltet først, og be meg skrive igjen." : "Click in the text box first, then ask me to write again.")
                : (norwegian ? $"Jeg fant ikke ett felt som heter «{entry.Label}»." : $"I couldn’t find one field named “{entry.Label}”."));
            return true;
        }
        token.ThrowIfCancellationRequested();
        Done(norwegian ? "Skrevet" : "Written");
        return true;
    }

    // Pressing Send is a button press like any other: point at it, ask, then press.
    private async Task<bool> TryPressSendAsync(string text, Destination target, CancellationToken token)
    {
        if (target.Window == IntPtr.Zero || !TextEntry.AsksToPressSend(text)) return false;
        ClearConversation();
        try { await PointAt(target, new(Route.ConfirmClick, "send"), token); }
        catch (Desktop.MissingControlException)
        {
            Note(requestLanguage == "no" ? "Jeg ser ikke én Send-knapp i dette vinduet." : "I can’t see one Send button in this window.");
        }
        return true;
    }
}
