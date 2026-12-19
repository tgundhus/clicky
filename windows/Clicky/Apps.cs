using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Clicky;

internal sealed record MailShortcut(string Provider, string Address);

internal sealed record AppShortcut(string Name, string Path, string Fingerprint)
{
    internal static async Task<AppShortcut> FromFile(string path, CancellationToken token)
    {
        if (!AppCatalog.AllowedExecutable(path) || !File.Exists(path))
            throw new InvalidOperationException("Choose an installed application on a local drive.");
        await using var file = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(file, token);
        return new(System.IO.Path.GetFileNameWithoutExtension(path), path, Convert.ToHexString(hash));
    }
}

public partial class Companion
{
    private readonly AppCatalog apps = new();
    private Task? refreshing;
    private MailShortcut[] Mail => preferences.Mail ?? [];
    private AppShortcut[] Favorites => preferences.Favorites ?? [];
    private static readonly Regex OpenCommand = new(
        @"^(?:(?:can|could|would) you |(?:kan|kunne|vil) du )?(?:please |vennligst )?(?:open|launch|start|switch to|åpne|bytt til) (.+?)\??$");
    private static readonly Regex Handoff = new(
        @"^(?:ask|tell|hand off to) (duet|dots|grok ?bot)(?: to|:)? (.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private async void RefreshIndex(object sender, RoutedEventArgs args) => await RefreshAppsAsync();

    private async Task RefreshAppsAsync()
    {
        if (refreshing != null) return;
        RefreshApps.IsEnabled = false;
        refreshing = apps.RefreshAsync();
        try { await refreshing; }
        catch (InvalidOperationException error) { Problem.Text = error.Message; }
        finally
        {
            refreshing = null;
            RefreshApps.IsEnabled = true;
            ShowApps();
        }
    }

    private void ShowApps()
    {
        ShowRecent();
        AppCount.Text = refreshing != null ? "Checking installed apps…" : $"{apps.Count} apps found";
        UpdateAssistants();
        UpdateMailStatus();
        ShowMailDefaults();
        FavoritesList.Children.Clear();
        foreach (var favorite in Favorites)
            FavoritesList.Children.Add(ShortcutRow(favorite.Name, () =>
            {
                if (Apply(preferences with { Favorites = Favorites.Except([favorite]).ToArray() })) ShowApps();
            }));
        MailboxList.Children.Clear();
        foreach (var mailbox in Mail)
            MailboxList.Children.Add(ShortcutRow($"{mailbox.Provider}  {mailbox.Address}", () =>
            {
                if (Apply(MailDefaults.Remove(preferences, mailbox))) ShowApps();
            }));
    }

    private static DockPanel ShortcutRow(string text, Action remove)
    {
        var row = new DockPanel();
        var button = Option("Remove", remove);
        button.Margin = default;
        DockPanel.SetDock(button, Dock.Right);
        row.Children.Add(button);
        row.Children.Add(new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, ToolTip = text });
        return row;
    }

    private async void AddApp(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFileDialog { Filter = "Windows apps (*.exe)|*.exe", Title = "Choose a trusted app" };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            var favorite = await AppShortcut.FromFile(picker.FileName, CancellationToken.None);
            var updated = Favorites.Where(existing => !Same(existing.Name, favorite.Name)).Append(favorite).ToArray();
            if (Apply(preferences with { Favorites = updated })) ShowApps();
        }
        catch (Exception) { Problem.Text = "Choose a readable application on a local drive."; }
    }

    private void AddMailbox(object sender, RoutedEventArgs args)
    {
        string address = Address.Text.Trim();
        if (!Mailboxes.IsAddress(address)) { Problem.Text = "Enter a single email address."; return; }
        string provider = MailProvider.SelectedIndex == 0 ? "Gmail" : "Outlook";
        if (SaveMail([new MailShortcut(provider, address)])) Address.Clear();
    }

    private bool SaveMail(MailShortcut[] additions)
    {
        var updated = Mail.Concat(additions).DistinctBy(item => (item.Provider, item.Address.ToLowerInvariant())).ToArray();
        if (!Apply(preferences with { Mail = updated })) return false;
        Problem.Text = "Ask Glide to open Gmail or Outlook.";
        ShowApps();
        return true;
    }

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private async Task<bool> OfferMailAsync(MailRecognition.Request inbox, CancellationToken request)
    {
        var candidates = inbox.Match(inbox.OutlookApp ? Mail : KnownMail);
        if (candidates.Length == 0 && inbox.OutlookApp) return false;
        if (candidates.Length == 0 && inbox.LaunchApp && inbox.Provider == "gmail")
        {
            await Executor.Shared.WebsiteAsync("https://mail.google.com/", request);
            request.ThrowIfCancellationRequested();
            Done("Opening Gmail");
            return true;
        }
        if (inbox.Direct(candidates, Mail)) await OpenInboxAsync(candidates[0], request);
        else ShowPage(0);
        return true;

        void ShowPage(int index)
        {
            const int pageSize = 5;
            Review(candidates.Length == 0 ? "No matching inbox. Check your addresses in Settings." :
                candidates.Length > pageSize ? $"Choose an inbox · {index + 1}–{Math.Min(index + pageSize, candidates.Length)} of {candidates.Length}" :
                "Open an inbox in your browser");
            foreach (var item in candidates.Skip(index).Take(pageSize))
                Choice($"{item.Provider}  {item.Address}", () => Work("Opening inbox", token => OpenInboxAsync(item, token)));
            if (index > 0) Choice("Previous", () => ShowPage(index - pageSize));
            if (index + pageSize < candidates.Length) Choice("Next", () => ShowPage(index + pageSize));
            Choice("Mail settings", () => { OpenSettings(); AppsTab.IsChecked = true; });
            Choice("Cancel", Cancel);
        }

        async Task OpenInboxAsync(MailShortcut item, CancellationToken token)
        {
            await Executor.Shared.WebsiteAsync(Mailboxes.InboxUrl(item.Provider, item.Address), token);
            token.ThrowIfCancellationRequested();
            Done("Opening " + item.Provider);
        }
    }

    internal static (string[] Matches, bool Exact) ResolveApp(AppCatalog catalog, string name,
        NameMapping[] mappings, string[]? recentApps = null)
    {
        var alias = mappings.FirstOrDefault(item => item.Scope == "app" && Same(item.Alias, name));
        var direct = catalog.Exact(name);
        if (alias != null && catalog.Exact(alias.Name) is { } saved)
        {
            if (direct != null && !Same(direct.Name, saved.Name)) return ([direct.Name, saved.Name], false);
            return ([saved.Name], true);
        }
        if (direct != null) return ([direct.Name], true);
        var matches = catalog.Find(name, recentApps);
        if (matches.Length == 0)
            matches = AppCatalog.Rank(NameResolver.Suggest("app", name, catalog.NamesInStart, mappings), recentApps).ToArray();
        return (matches, false);
    }

    internal static async Task AwaitCatalogAsync(Task refresh, CancellationToken token, int timeoutMs = 1500)
    {
        try { await refresh.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), token); }
        catch (TimeoutException error)
        {
            throw new CatalogTimeoutException(error);
        }
    }

    private sealed class CatalogTimeoutException(Exception cause) :
        InvalidOperationException("Windows is still indexing apps. Try again in a moment.", cause);

    internal static async Task<string> IndexedAppNameAsync(AppCatalog catalog, string name, Task? refresh, CancellationToken token)
    {
        if (refresh != null)
        {
            try { await AwaitCatalogAsync(refresh, token); }
            catch (InvalidOperationException error) when (error is not CatalogTimeoutException) { /* Manually added apps remain available. */ }
        }
        token.ThrowIfCancellationRequested();
        // Only expand the shorthand once Start can rule out a separate exact "Teams" entry.
        if (Same(name, "teams") && catalog.Exact("Teams") == null &&
            catalog.Exact("Microsoft Teams") is { Package: "MSTeams_8wekyb3d8bbwe", Id: "MSTeams_8wekyb3d8bbwe!MSTeams" })
            return "Microsoft Teams";
        return name;
    }

    // A remembered choice beats the Windows default. Inferred kinds are only offered, never opened directly.
    private (string[] Matches, bool Exact) RoleApps(AppRoles.Role role, bool inferred)
    {
        if (!inferred && AppRoles.Direct(role, apps, nameMemory.Entries) is { } direct) return ([direct], true);
        string? preferred = AppRoles.DefaultApp(role, apps);
        string[] found = AppRoles.Installed(role, apps, preferred);
        if (found.Length == 0) return ([], false);
        if (!inferred && (preferred != null || found.Length == 1)) return ([found[0]], true);
        return (found, false);
    }

    private static bool Possessed(string name) => name.Split(' ', 2) is [var word, _] && word is "my" or "our" or "min" or "mitt" or "mine";

    internal async Task<bool> TryAppRequest(string text, CancellationToken token)
    {
        if (MailRecognition.Parse(text) is { } inbox && await OfferMailAsync(inbox, token)) return true;
        string phrase = Commands.Normalize(text);
        Match handoff = Handoff.Match(text.Trim());
        Match open = OpenCommand.Match(phrase);
        if (!open.Success && !handoff.Success) return false;
        string name = handoff.Success ? handoff.Groups[1].Value : open.Groups[1].Value;
        if (Same(name, "grok bot")) name = "GrokBot";
        if (!handoff.Success && name.Contains('@'))
        {
            Note("Use one email address or the name of an inbox.");
            return true;
        }
        if (name.Contains('.') || name.Contains(" dot ") || name.Contains("://") ||
            name.Contains(" then ") || name.Contains(" and ") || name.Contains(" og ") ||
            name.Contains(" så ") || name.Contains(" deretter ")) return false;
        var role = handoff.Success ? null : AppRoles.Named(name);
        // "open chat" in Teams means the visible control unless the user names their own app.
        if (role != null && !Possessed(name) && name is not ("calculator" or "file explorer" or "notepad") &&
            preferences.Context && context.Peek(destination)?.Find(name) is { Length: > 0 }) role = null;
        if (role?.Builtin is { } known) name = known;
        bool builtin = name is "calculator" or "file explorer" or "notepad";
        if (builtin) token.ThrowIfCancellationRequested();
        else name = await IndexedAppNameAsync(apps, name, refreshing, token);
        var favorite = Favorites.FirstOrDefault(item => Same(item.Name, name));
        (string[] matches, bool exact) = builtin ? ([name], true) :
            favorite != null ? ([favorite.Name], false) :
            handoff.Success ? (apps.Find(name, RecentApps), false) : ResolveApp(apps, name, nameMemory.Entries, RecentApps);
        bool inferred = false;
        bool fromRole = false;
        if (!builtin && favorite == null && !handoff.Success && !exact && role != null && RoleApps(role, false) is { Matches.Length: > 0 } named)
        {
            (matches, exact) = named;
            fromRole = true;
        }
        var target = destination;
        if (matches.Length == 0)
        {
            if (!handoff.Success && await TryRecentSiteAsync(name, token)) return true;
            if (!handoff.Success && preferences.Context && target.Window != IntPtr.Zero)
            {
                var visible = await context.GetAsync(target, token);
                token.ThrowIfCancellationRequested();
                string[] controls = visible.Find(name);
                if (controls.Length > 0)
                {
                    await ChooseControlAsync(target, Route.ConfirmClick, controls, token);
                    return true;
                }
            }
            if (!handoff.Success && role == null && !builtin && favorite == null)
            {
                var kind = await AppRoles.InferAsync(model, phrase, token);
                token.ThrowIfCancellationRequested();
                if (kind is { Builtin: null } && RoleApps(kind, true) is { Matches.Length: > 0 } inferredApps)
                {
                    (matches, exact) = inferredApps;
                    inferred = true;
                    role = kind;
                }
            }
            if (matches.Length == 0)
            {
                if (!handoff.Success && await TryScreenTaskAsync(target, text, token)) return true;
                if (!handoff.Success && await TryModelPlanAsync(target, text, token)) return true;
                Review(role != null ? $"I couldn’t find a {role.Label} app in the app index." : $"I couldn’t find “{name}” in the app index.");
                Choice("Manage apps", () => { OpenSettings(); AppsTab.IsChecked = true; });
                Choice("Cancel", Cancel);
                return true;
            }
        }
        string? control = !handoff.Success && preferences.Context
            ? context.Peek(target)?.Controls.FirstOrDefault(item => Same(item.Label, name))?.Label : null;
        if (exact && control == null)
        {
            await Launch(matches[0], token);
            return true;
        }
        bool remember = fromRole && !exact;
        Review(handoff.Success ? $"Copy this to the clipboard and open {name}?\n“{handoff.Groups[2].Value}”" :
            control != null ? "Open the app or use the control in this window?" :
            inferred && matches.Length == 1 ? $"Open {matches[0]} as your {role?.Label}?" :
            remember ? $"Which {role?.Label} should I open? I’ll remember it." :
            role != null ? $"Which {role.Label} should I open?" : "Which app should I open?");
        if (control != null)
        {
            pendingTarget = target;
            Choice($"“{control}” in {target.Name}", () => Work("Checking control",
                current => PointAt(target, new(Route.ConfirmClick, control), current)));
        }
        foreach (string match in matches)
            Choice(handoff.Success ? $"Copy and open {match}" : control == null ? match : $"Open {match}",
                () => Work("Opening app", current => remember ? RememberAndLaunch(match, role!.Aliases[0], current) : Launch(match, current)));
        if (!handoff.Success && !exact && matches.Length == 1 && !Same(name, matches[0]))
            OfferMapping("app", name, matches[0]);
        Choice("Cancel", Cancel);
        return true;

        async Task RememberAndLaunch(string match, string alias, CancellationToken current)
        {
            try
            {
                await nameMemory.SaveAsync(new NameMapping("app", alias, match));
                nameError = null;
            }
            catch (InvalidOperationException error) { nameError = error.Message; }
            await Launch(match, current);
        }

        async Task Launch(string match, CancellationToken current)
        {
            if (builtin) await Executor.Shared.BuiltinAsync(name, current);
            else if (favorite != null) await Executor.Shared.FavoriteAsync(favorite, current);
            else if (!handoff.Success && await TryOpenOutlookAsync(match, target, current)) return;
            else await apps.LaunchAsync(match, current);
            current.ThrowIfCancellationRequested();
            if (handoff.Success) Clipboard.SetText(handoff.Groups[2].Value);
            Done(handoff.Success ? "Paste with Ctrl + V" : "Opening " + match);
        }
    }
}
