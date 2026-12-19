using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

// "I want to read the newspaper" names no site. Glide opens the news site the user already visits,
// and otherwise offers a short list. The list of news sites is fixed, so no visited page is ever guessed to be news.
internal static class NewsRequest
{
    private static readonly Regex Request = new(
        @"^(?:(?:i (?:want|would like|need|wish) to|i'd like to|i wanna|let me|let's|time to|jeg vil|la meg|la oss) )?" +
        @"(?:read|see|check|open|show me|show|get|catch up on|look at|lese|les|se|sjekk|åpne|vis meg|vis) " +
        @"(?:the |some |today's |the latest |dagens |siste )?(?:news|newspaper|newspapers|paper|headlines|nyheter|nyhetene|avis|avisa|avisen|overskriftene)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly string[] NewsSites =
    [
        "vg.no", "nrk.no", "aftenposten.no", "dagbladet.no", "e24.no", "dn.no", "tv2.no", "nettavisen.no", "bt.no",
        "bbc.com", "bbc.co.uk", "reuters.com", "apnews.com", "theguardian.com", "nytimes.com", "cnn.com", "washingtonpost.com",
        "wsj.com", "ft.com", "bloomberg.com", "nbcnews.com", "foxnews.com", "aljazeera.com", "npr.org", "politico.com",
        "news.google.com", "news.ycombinator.com", "svt.se", "dr.dk", "dw.com", "lemonde.fr", "spiegel.de"
    ];

    internal static bool Matches(string text) =>
        text.Length <= 120 && Request.IsMatch(Commands.StripCourtesy(Commands.Normalize(text)));

    internal static bool IsNewsSite(string host)
    {
        string name = host.ToLowerInvariant();
        if (name.StartsWith("www.", StringComparison.Ordinal)) name = name[4..];
        return NewsSites.Contains(name);
    }

    // Visited sites arrive in the order the user's history ranks them. Keep that order.
    internal static string[] Known(string[] visitedHosts) => visitedHosts.Where(IsNewsSite).Distinct().Take(4).ToArray();

    internal static string[] Suggested(bool norwegian) =>
        norwegian ? ["vg.no", "nrk.no", "aftenposten.no"] : ["bbc.com", "reuters.com", "apnews.com"];
}

public partial class Companion
{
    private async Task<bool> TryNewsAsync(string text, CancellationToken token)
    {
        if (!NewsRequest.Matches(text)) return false;
        bool norwegian = requestLanguage == "no";
        string[] known = [];
        if (Remembering)
        {
            await recentLoad.WaitAsync(token);
            if (Remembering) known = NewsRequest.Known(recent.Find("web", null, "").Select(item => item.Name).ToArray());
        }
        // The first is the one the user visits most. Asking every time would break up a spoken session.
        if (known.Length > 0)
        {
            await OpenNewsAsync(known[0], token);
            return true;
        }
        string[] offered = NewsRequest.Suggested(norwegian);
        Review(Remembering ? (norwegian ? "Jeg vet ikke hvilken avis du leser ennå. Velg en." : "I don’t know your news site yet. Choose one.") :
            norwegian ? "Velg en avis. Slå på «Husk personer og nettsteder» så husker jeg valget." :
                "Choose a news site. Turn on “Remember people and sites” and I’ll open yours next time.");
        foreach (string host in offered) Choice(host, () => Work("Opening site…", current => OpenNewsAsync(host, current)));
        Choice(norwegian ? "Avbryt" : "Cancel", Cancel);
        return true;
    }

    private async Task OpenNewsAsync(string host, CancellationToken token)
    {
        if (!NewsRequest.IsNewsSite(host) || !BrowserState.IsDomain(host)) throw new InvalidOperationException("That is not a news site I know.");
        await Executor.Shared.WebsiteAsync("https://" + host + "/", token);
        token.ThrowIfCancellationRequested();
        Done((requestLanguage == "no" ? "Åpner " : "Opening ") + host);
    }
}
