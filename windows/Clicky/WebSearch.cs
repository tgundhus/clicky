using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

// "Search for …" on a search site opens that site's own results page for the spoken words.
// Nothing is typed into the page, and only a fixed list of search sites is ever addressed.
internal static class WebSearch
{
    internal sealed record Request(string? Engine, string Query);

    private sealed record Engine(string Name, Regex Host, string DefaultHost, string Path);

    private static readonly Engine[] Engines =
    [
        new("google", new(@"^(?:www\.)?google\.(?:[a-z]{2,3}|com?\.[a-z]{2})$"), "www.google.com", "/search?q="),
        new("bing", new(@"^(?:www\.)?bing\.com$"), "www.bing.com", "/search?q="),
        new("duckduckgo", new(@"^(?:www\.)?duckduckgo\.com$"), "duckduckgo.com", "/?q="),
        new("youtube", new(@"^(?:www\.|m\.)?youtube\.com$"), "www.youtube.com", "/results?search_query="),
        new("wikipedia", new(@"^[a-z]{2,3}\.wikipedia\.org$"), "en.wikipedia.org", "/w/index.php?search=")
    ];

    private const string EngineName = @"(?<engine>google|bing|duckduckgo|duck duck go|youtube|wikipedia)";
    private static readonly Regex NamedEngineFirst = new(
        @"^(?:search|søk)(?: (?:on|in|with|på|i|med))? " + EngineName + @" (?:for|etter) (?<query>.+)$");
    private static readonly Regex NamedEngineLast = new(
        @"^(?:search|look|søk|find|finn|play|spill)(?: me)?(?: up)?(?: (?:for|etter))?(?: some| noe)? (?<query>.+) (?:on|in|with|på|i|med) " + EngineName + "$");
    private static readonly Regex GoogleVerb = new(@"^(?<engine>google) (?<query>.+)$");
    private static readonly Regex WholeWeb = new(
        @"^(?:search|søk)(?: (?:on|in|på|i))? (?:the web|the internet|online|nettet|internett) (?:for|etter) (?<query>.+)$");
    private static readonly Regex CurrentSite = new(@"^(?:search(?: for)?|look up|søk(?: etter)?) (?<query>.+)$");
    // Google's own products are apps or sites to open, not words to search for.
    private static readonly Regex GoogleProduct = new(
        @"^(?:chrome|maps|drive|docs|sheets|slides|calendar|mail|photos|translate|meet|earth|play|kalender)$");
    private static readonly Regex NotOneSearch = new(
        @"\b(?:then|after that|deretter|og så)\b|^(?:it|that|this|something|anything|the page|this page|det|den|noe|siden)$|" +
        @"(?:sk-|bearer )\S+|\S{48,}|[\u0000-\u001f<>\\]");

    internal static Request? Parse(string text)
    {
        if (text.Length is 0 or > 300) return null;
        string phrase = Commands.StripCourtesy(Commands.Normalize(text));
        foreach (var (pattern, wholeWeb) in new[] { (NamedEngineFirst, false), (WholeWeb, true), (NamedEngineLast, false),
            (GoogleVerb, false), (CurrentSite, false) })
        {
            var match = pattern.Match(phrase);
            if (!match.Success) continue;
            string query = match.Groups["query"].Value.Replace("\"", "").Replace("“", "").Replace("”", "").Trim();
            string? engine = wholeWeb ? "google" :
                match.Groups["engine"].Success ? match.Groups["engine"].Value.Replace(" ", "") : null;
            if (query.Length is 0 or > 200 || NotOneSearch.IsMatch(query) ||
                pattern == GoogleVerb && GoogleProduct.IsMatch(query)) return null;
            return new(engine, query);
        }
        return null;
    }

    // The address of the results page, on the named search site or on the search site already open in the browser.
    internal static string? Address(Request search, string? currentHost)
    {
        string host;
        Engine? engine;
        if (search.Engine != null)
        {
            engine = Engines.FirstOrDefault(known => known.Name == search.Engine);
            if (engine == null) return null;
            // Keep the regional site the user already has open, such as google.no.
            host = currentHost != null && engine.Host.IsMatch(currentHost.ToLowerInvariant()) ? currentHost.ToLowerInvariant() : engine.DefaultHost;
        }
        else
        {
            if (currentHost == null) return null;
            host = currentHost.ToLowerInvariant();
            engine = Engines.FirstOrDefault(known => known.Host.IsMatch(host));
            if (engine == null) return null;
        }
        return "https://" + host + engine.Path + Uri.EscapeDataString(search.Query);
    }
}

public partial class Companion
{
    private async Task<bool> TryWebSearchAsync(string text, Destination target, CancellationToken token)
    {
        if (WebSearch.Parse(text) is not { } search) return false;
        string? currentHost = null;
        if (preferences.Context && BrowserEvidence.IsBrowser(target))
        {
            try { currentHost = (await BrowserEvidence.ReadAsync(target, token)).Host; }
            catch (InvalidOperationException) { /* An unreadable page only matters when no search site was named. */ }
            token.ThrowIfCancellationRequested();
        }
        if (WebSearch.Address(search, currentHost) is not { } address) return false;
        await Executor.Shared.WebsiteAsync(address, token);
        token.ThrowIfCancellationRequested();
        Done((requestLanguage == "no" ? "Søker på " : "Searching ") + new Uri(address).Host);
        return true;
    }
}
