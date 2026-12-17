using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Clicky;

public partial class Companion
{
    private readonly RecentMemory recent = new();
    private readonly DispatcherTimer recentDelay = new() { Interval = TimeSpan.FromMilliseconds(650) };
    private CancellationTokenSource? recentRead;
    private Destination recentTarget;
    private RecentActivity? recentHint;
    private string? recentError;
    private bool recentDeferred;
    private bool Remembering => preferences.RememberRecent && preferences.Context;

    private void QueueRecent(Destination target)
    {
        recentDelay.Stop();
        recentDeferred = false;
        recentRead?.Cancel();
        recentHint = null;
        recentTarget = target;
        if (!disposed && Remembering && RecentActivity.Supports(target)) recentDelay.Start();
    }

    private async void RememberForeground(object? sender, EventArgs args)
    {
        recentDelay.Stop();
        if (disposed || !Remembering || recentTarget.Window != Desktop.Foreground()) return;
        if (busy) { recentDeferred = true; return; }
        using var read = new CancellationTokenSource();
        recentRead = read;
        try
        {
            var observation = await RecentActivity.ReadAsync(recentTarget, read.Token);
            if (observation == null || read.IsCancellationRequested || disposed || !Remembering ||
                recentTarget.Window != Desktop.Foreground()) return;
            if (busy) { recentDeferred = true; return; }
            recentHint = observation;
            await recent.RememberAsync(observation.App, observation.Scope, observation.Name);
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (InvalidOperationException error) { recentError = error.Message; }
        catch (Exception) { recentError = "I couldn’t read this window."; }
        finally { if (recentRead == read) recentRead = null; }
    }

    private async Task LoadRecentAsync()
    {
        try { await recent.LoadAsync(); }
        catch (InvalidOperationException error) { recentError = error.Message; }
        if (!disposed) ShowRecent();
    }

    private void ShowRecent()
    {
        RememberHistory.IsChecked = preferences.RememberRecent;
        RememberHistory.IsEnabled = preferences.Context || preferences.RememberRecent;
        ClearRecent.Visibility = preferences.RememberRecent || recentError != null ? Visibility.Visible : Visibility.Collapsed;
        ShowMemoryStatus();
    }

    private async void SetRecent(object sender, RoutedEventArgs args)
    {
        bool enabled = RememberHistory.IsChecked == true && preferences.Context;
        if (!Apply(preferences with { RememberRecent = enabled })) { ShowRecent(); return; }
        recentError = null;
        context.TrackActivity(enabled);
        if (enabled) await (recentLoad = LoadRecentAsync());
        else await ClearRecentAsync();
    }

    private async void ForgetRecent(object sender, RoutedEventArgs args) => await ClearRecentAsync();

    private async Task ClearRecentAsync()
    {
        QueueRecent(default);
        recentError = null;
        try { await recent.ClearAsync(); }
        catch (InvalidOperationException error) { recentError = error.Message; }
        if (!disposed) ShowRecent();
    }

    private string RecentSpellings(Destination target)
    {
        if (!Remembering || target != recentTarget || recentHint is not { } hint) return "";
        return string.Join(", ", recent.Find(hint.App, hint.Scope, "").Take(5).Select(item => item.Name)) + ", ";
    }

    internal static string[] MatchingSites(RecentMemory memory, string query) =>
        !Regex.IsMatch(query, @"^[a-z0-9][a-z0-9-]{1,48}$") ? [] :
        memory.Find("web", "", query).Select(item => item.Name)
            .Where(name => (name.StartsWith("www.") ? name[4..] : name).Split('.')[0] == query)
            .Take(5).ToArray();

    private async Task<bool> TryRecentSiteAsync(string name, CancellationToken token)
    {
        if (!Remembering) return false;
        await recentLoad.WaitAsync(token);
        if (!Remembering) return false;
        var hosts = MatchingSites(recent, name);
        if (hosts.Length == 0) return false;
        if (hosts.Length == 1) await OpenRecentSiteAsync(hosts[0], token);
        else OfferSites(hosts);
        return true;
    }

    private async Task OpenRecentSiteAsync(string host, CancellationToken token)
    {
        if (!Remembering || !recent.Find("web", "", host).Any(item => item.Name == host) ||
            !BrowserState.IsDomain(host)) throw new InvalidOperationException("That site is no longer saved.");
        await Executor.Shared.WebsiteAsync("https://" + host + "/", token);
        token.ThrowIfCancellationRequested();
        Done("Opening " + host);
    }

    private void OfferSites(string[] hosts)
    {
        Review("Recent sites");
        foreach (var host in hosts) Choice(host, () => Work("Opening site…", t => OpenRecentSiteAsync(host, t)));
        Choice("Cancel", Cancel);
    }

    private static readonly Regex DirectChat = new(
        @"^(?:(?:åpne|vis|gå til) (?:teams-)?chat(?:ten)? med (.+?) (?:i|på) teams|(?:open|show|go to) (?:the )?(?:chat|conversation) with (.+?) (?:in|on) teams)$");
    private static readonly Regex RecallPeople = new(
        @"^(?:hvem (?:snakket|pratet|chattet) jeg (?:sist )?med (?:på|i)|who did i (?:last )?(?:chat|talk) (?:to|with) (?:in|on)|recent contacts in|siste kontakter i) (teams|slack|mattermost)$");

    private async Task<bool> RecallAsync(string text, Destination target, CancellationToken token)
    {
        if (text.Length is < 6 or > 160) return false;
        string phrase = Commands.StripCourtesy(Commands.Normalize(text));
        if (await RecallAppsAsync(phrase, token)) return true;
        if (phrase is "open my last teams chat" or "open last teams chat" or "open my last chat in teams" or
            "go back to my last teams chat" or "åpne siste teams-chat" or "åpne siste chat i teams" or
            "åpne siste chat på teams" or "åpne siste samtale i teams" or "åpne siste samtale på teams")
        {
            if (!Remembering) { Note("Enable Remember people and sites under Settings → Apps."); return true; }
            await recentLoad.WaitAsync(token);
            if (!Remembering) return true;
            var current = target == recentTarget ? recentHint : null;
            var person = LastTeamsChat(recent, current);
            if (person == null)
            {
                Note(recent.Find("teams", null, "").Length == 0 ? "No recent Teams chats yet." :
                    "I couldn’t identify one Teams workspace. Ask for a chat by name.");
                return true;
            }
            var chat = await ReachTeamsAsync(person.Name, target, token, remembered: person);
            Done("Teams · " + chat.Recipient);
            return true;
        }
        var open = DirectChat.Match(phrase);
        if (open.Success)
        {
            string person = open.Groups[1].Success ? open.Groups[1].Value : open.Groups[2].Value;
            if (!MattermostRequest.ValidRecipient(person) || !preferences.Context)
            {
                teamsTrace.Add(preferences.Context ? TeamsStep.InvalidRequest : TeamsStep.ContextOff);
                Note(preferences.Context ? "Name one Teams contact." : "Turn on active window recognition in General.");
                return true;
            }
            var chat = await ReachTeamsAsync(person, target, token);
            Done("Teams · " + chat.Recipient);
            return true;
        }
        var people = RecallPeople.Match(phrase);
        bool latest = phrase is "åpne siste nettside" or "åpne forrige nettside" or "open last site" or "open my last site";
        bool sites = phrase is "vis siste nettsider" or "recent sites" or "show recent sites" or "vis ofte brukte nettsider";
        if (!people.Success && !latest && !sites) return false;
        if (!Remembering) { Note("Enable Remember people and sites under Settings → Apps."); return true; }
        await recentLoad.WaitAsync(token);
        if (!Remembering) return true;
        string app = people.Success ? people.Groups[1].Value : "web";
        var results = recent.Find(app, null, "");
        if (results.Length == 0) { Note("No recent matches yet."); return true; }
        if (latest) await OpenRecentSiteAsync(results.MaxBy(r => r.Seen)!.Name, token);
        else if (sites) OfferSites(results.Take(5).Select(r => r.Name).ToArray());
        else
        {
            var names = results.OrderByDescending(item => item.Seen).Select(item => item.Name).Distinct().Take(5);
            Note("Recently viewed chats\n" + string.Join("\n", names));
        }
        return true;
    }

    // A cache hit can suggest the prior destination, never prove it. OpenChatAsync
    // rechecks the named row and the saved workspace against the live Teams window.
    internal static RecentActivity? LastTeamsChat(RecentMemory memory, RecentActivity? current)
    {
        string? scope = current is { App: "teams" } ? current.Scope : null;
        var entries = memory.Find("teams", scope, "");
        if (entries.Length == 0 || entries.Any(item => item.Scope != entries[0].Scope)) return null;
        var last = entries.MaxBy(item => item.Seen)!;
        return new("teams", last.Scope, last.Name);
    }
}
