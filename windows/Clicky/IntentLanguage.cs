using System;
using System.Text.RegularExpressions;

namespace Clicky;

// English checkpoint input only. Routing, provider review and live control checks use the original goal.
internal static class IntentLanguage
{
    private static readonly Regex MixedOrPrivate = new(
        @"\b(?:and|then|og|så|deretter|chat med|sende|skrive|slette|del|share|kjøp|last ned|last opp)\b|[\p{Cf}\p{Zl}\p{Zp},:;]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly (string Norwegian, string English)[] Actions =
    [
        ("fokuser på ", "Focus the "), ("fokuser ", "Focus the "),
        ("sett markøren i ", "Put the cursor in the "), ("flytt markøren til ", "Move the cursor to the "),
        ("bytt til ", "Switch to "), ("velg ", "Select "), ("åpne ", "Open "),
        ("utvid ", "Expand "), ("lukk ", "Collapse "), ("skjul ", "Hide "),
        ("pek på ", "Point to "), ("vis meg ", "Show me "), ("finn ", "Find "),
        ("søk etter ", "Search for "), ("søk i ", "Search in "), ("gå til ", "Go to ")
    ];

    internal static string? ForScreen(string text, string app)
    {
        if (!ScreenPlanRunner.IsSafeGoal(text) || text != text.Trim() || MixedOrPrivate.IsMatch(text)) return null;

        // Only translate whole, known UI concepts. Never substitute words inside a name or a search term.
        string phrase = text.ToLowerInvariant();
        if (app.Equals("Mattermost", StringComparison.OrdinalIgnoreCase))
        {
            switch (phrase)
            {
                case "åpne personvelger" or "åpne personvelgeren" or "open the person chooser":
                    return "Open the person chooser";
                case "åpne en ny direktemelding" or "åpne ny direktemelding" or "open a new direct message":
                    return "Open the person chooser for a new direct message";
                case "sett markøren i personsøk" or "flytt markøren til personsøk" or "put the cursor in the people search box":
                    return "Put the cursor in the people search box";
                case "fokuser på personsøk" or "fokuser personsøk" or "focus the people search box":
                    return "Focus the people search box";
            }
        }
        switch (phrase)
        {
            case "åpne chat" or "åpne chatten" or "open chat" or "open the chat":
                return "Open Chat.";
            case "søk i chat" or "søk i chatten" or "søk i chatter" or "search chats" or "search in chat":
                return "Search the chats";
            case "åpne kalenderen" or "open the calendar":
                return "Please open the calendar";
        }

        foreach (var (norwegian, english) in Actions)
        {
            if (!text.StartsWith(norwegian, StringComparison.OrdinalIgnoreCase)) continue;
            string request = english + text[norwegian.Length..];
            return request.Length <= 600 ? request : null;
        }
        // The parser normally lowercases clauses. Restore sentence case for other requests.
        return char.ToUpperInvariant(text[0]) + text[1..];
    }
}
