using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Clicky;

public partial class Companion
{
    private readonly MailCache mailCache = new();
    private CancellationTokenSource? mailRefresh;
    private string? cacheWarning;
    private long lastOutlookFocus;
    private int cacheRevision;
    private MailShortcut[] CachedMail => preferences.RememberAccounts
        ? mailCache.Entries.Select(item => Mailboxes.Hint(item.Address, item.Provider)).ToArray() : [];
    private MailShortcut[] RecentMail => Unsaved(CachedMail);
    private MailShortcut[] KnownMail => [.. Mail, .. RecentMail];

    private MailShortcut[] Unsaved(MailShortcut[] entries) =>
        entries.Where(entry => !Mail.Any(saved => Same(saved.Address, entry.Address))).ToArray();

    private void StopMailRefresh()
    {
        cacheRevision++;
        mailRefresh?.Cancel();
        mailRefresh = null;
    }

    private async Task LoadMailAsync()
    {
        if (!preferences.RememberAccounts) return;
        int revision = cacheRevision;
        try { await mailCache.LoadAsync(); cacheWarning = null; }
        catch (InvalidOperationException e) { cacheWarning = e.Message; }
        if (disposed || revision != cacheRevision) return;
        UpdateMailStatus();
        await RefreshOutlookAsync();
    }

    private void OnOutlookFocused()
    {
        if (disposed || !preferences.Context || !preferences.RememberAccounts ||
            Environment.TickCount64 - lastOutlookFocus < 10000) return;
        lastOutlookFocus = Environment.TickCount64;
        _ = RefreshOutlookAsync(includeWindow: true, focused: Destination.Capture(IntPtr.Zero, default));
    }

    private async Task RefreshOutlookAsync(bool includeWindow = false, Destination? focused = null)
    {
        if (disposed || !preferences.RememberAccounts || mailRefresh != null) return;
        using var refresh = mailRefresh = new CancellationTokenSource();
        try
        {
            if (includeWindow) await Task.Delay(300, refresh.Token);
            includeWindow = includeWindow && preferences.Context &&
                (focused == null || Desktop.Foreground() == focused.Value.Window);
            var found = await Mailboxes.OutlookAsync(refresh.Token, includeWindow, focused ?? destination);
            if (includeWindow && (!preferences.Context ||
                (focused != null && Desktop.Foreground() != focused.Value.Window))) return;
            if (!refresh.IsCancellationRequested) await RememberMailAsync(found);
        }
        catch (OperationCanceledException) { }
        finally { if (mailRefresh == refresh) mailRefresh = null; }
    }

    private async Task RememberMailAsync(MailShortcut[] items)
    {
        if (!preferences.RememberAccounts || items.Length == 0 || disposed) return;
        try { await mailCache.RememberAsync(items); cacheWarning = null; }
        catch (InvalidOperationException e) { cacheWarning = e.Message; }
        if (!disposed) UpdateMailStatus();
    }

    private void UpdateMailStatus()
    {
        RememberMail.IsChecked = preferences.RememberAccounts;
        int count = RecentMail.Length;
        ReviewCached.Content = $"Review {count}";
        ReviewCached.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // A failed deletion can leave a file behind while remembering is off.
        // Let users retry without opting back into account discovery.
        ClearMail.IsEnabled = !preferences.RememberAccounts || CachedMail.Length > 0 || cacheWarning != null;
        MailHint.Text = cacheWarning ?? (count > 0
            ? "Recent addresses help Glide recognize inbox names."
            : "Check Outlook and browser profiles on this PC.");
    }

    private void ToggleMailOptions(object sender, RoutedEventArgs args)
    {
        bool open = MailOptions.Visibility == Visibility.Visible;
        MailOptions.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        MailOptionsButton.Content = open ? "Mailbox options" : "Hide options";
        if (!open) MailOptions.BringIntoView();
    }

    private async void SetRememberMail(object sender, RoutedEventArgs args)
    {
        if (!Apply(preferences with { RememberAccounts = RememberMail.IsChecked == true }))
        {
            UpdateMailStatus();
            return;
        }
        if (preferences.RememberAccounts) await LoadMailAsync();
        else await ClearCacheAsync();
    }

    private async void ClearMailCache(object sender, RoutedEventArgs args) => await ClearCacheAsync();

    private async Task ClearCacheAsync()
    {
        StopMailRefresh();
        accountScan?.Cancel();
        try
        {
            await mailCache.ClearAsync();
            cacheWarning = null;
            Problem.Text = "Mailbox cache cleared. Saved shortcuts are unchanged.";
        }
        catch (InvalidOperationException e)
        {
            Problem.Text = "";
            cacheWarning = e.Message;
        }
        UpdateMailStatus();
    }

    private void ReviewRecent(object sender, RoutedEventArgs args) => PreviewMail(RecentMail, recent: true);

    private void PreviewMail(MailShortcut[] entries, bool recent)
    {
        if (entries.Length == 0)
        {
            Problem.Text = "No new addresses. Use Find accounts to scan again.";
            return;
        }
        Preview(new Baseline(entries, [], 0), fromAssistant: false);
        if (recent) ReviewHelp.Text = "These addresses were seen in the last 30 days. Select the ones to keep as shortcuts.";
    }

    internal static bool IsAccountRequest(string phrase) => Regex.IsMatch(phrase,
        @"\A(?:(?:can|could|would) you )?(?:please )?(?:(?:find|list|show(?: me)?|check|refresh|scan|detect) (?:all )?(?:my )?(?:connected )?(?:outlook |email |mail )?(?:accounts|mailboxes)|(?:what|which) (?:outlook |email |mail )?(?:accounts|mailboxes) (?:do i have|are connected))\z") ||
        Regex.IsMatch(phrase, @"\A(?:(?:kan|kunne|vil) du )?(?:vennligst )?" +
            @"(?:(?:finn(?:e)?|vis(?:e)?(?: meg)?|sjekk(?:e)?) (?:alle )?(?:mine )?(?:outlook[ -]|e-?post[ -]?)?(?:kontoer|kontoene|postkasser|postkassene)(?: mine)?" +
            @"|hvilke (?:outlook[ -]|e-?post[ -]?)?(?:kontoer|postkasser) (?:har jeg|er tilkoblet))\z");

    private async Task ShowOutlookAccountsAsync(CancellationToken token, bool scanWindow)
    {
        int revision = cacheRevision;
        SetStatus(scanWindow ? "Checking the Outlook window…" : "Checking Outlook…");
        var scan = scanWindow ? await OutlookScan.RunAsync(token) : null;
        var profiles = await Mailboxes.OutlookAsync(token);
        var found = profiles.Concat(scan?.Headings ?? []).DistinctBy(item => item.Address, StringComparer.OrdinalIgnoreCase).ToArray();
        token.ThrowIfCancellationRequested();
        if (revision == cacheRevision) await RememberMailAsync(found);
        token.ThrowIfCancellationRequested();

        var all = found.Concat(CachedMail).DistinctBy(item => item.Address, StringComparer.OrdinalIgnoreCase).ToArray();
        var available = Unsaved(all);
        string result = found.Length switch
        {
            0 => "No current Outlook addresses found.",
            1 => "Found one Outlook address.",
            _ => $"Found {found.Length} Outlook addresses."
        };
        if (scan != null)
        {
            result += scan.Headings.Length > 0 ? $" {profiles.Length} in profiles, {scan.Headings.Length} in the folder pane."
                : scan.Pane.Unavailable ? " The folder pane was busy or unavailable."
                : scan.Pane.Trees == 0 ? " Outlook didn’t expose its folder list."
                : scan.Pane.Items == 0 ? " The folder pane had no visible account rows."
                : $" None of the {scan.Pane.Items} folder headings showed an address.";
            if (scan.Restored) result += scan.Returned ? " Outlook is minimized again." : " Outlook stayed open.";
        }
        if (all.Length > found.Length) result += $" {all.Length - found.Length} more in the local cache.";
        if (cacheWarning != null) result += " " + cacheWarning;
        Review(result);
        if (available.Length > 0) Choice($"Review {available.Length}", () =>
        {
            OpenSettings();
            AppsTab.IsChecked = true;
            PreviewMail(available, recent: false);
        }, true);
        if (!scanWindow)
            Choice("Scan Outlook window", () => Work("Checking Outlook", current => ShowOutlookAccountsAsync(current, true)));
        Choice("Mail settings", () => { OpenSettings(); AppsTab.IsChecked = true; });
        Choice("Done", Cancel);
    }

    private void ScanOutlookWindow(object sender, RoutedEventArgs args) =>
        Work("Checking Outlook", token => ShowOutlookAccountsAsync(token, true));
}
