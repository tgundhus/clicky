using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Clicky;

public partial class Companion
{
    // Separate consent and storage. A profile that remembers people has not
    // opted into recording the other applications it uses.
    private readonly RecentMemory appUsage = new(Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "Clicky", "app-usage.bin"));
    private readonly DispatcherTimer appDelay = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private CancellationTokenSource? appRead;
    private Destination appTarget;
    private string? appUsageError;
    private Task appLoad = Task.CompletedTask, recentLoad = Task.CompletedTask;
    private bool RememberingApps => preferences.Context && preferences.RememberApps;
    private string[] RecentApps => RememberingApps
        ? appUsage.Find("app", "", "").Where(item => apps.Exact(item.Name) != null).Select(item => item.Name).ToArray()
        : [];

    private void StartMemory()
    {
        context.TrackActivity(Remembering);
        if (Remembering) recentLoad = LoadRecentAsync();
        QueueAppUsage(RememberingApps ? Destination.Capture(IntPtr.Zero, default) : default);
        if (RememberingApps) appLoad = LoadAppUsageAsync();
    }

    private void QueueAppUsage(Destination target)
    {
        appDelay.Stop();
        appRead?.Cancel();
        appTarget = RememberingApps ? target : default;
        if (!disposed && appTarget.Window != IntPtr.Zero) appDelay.Start();
    }

    private async void ObserveAppUsage(object? sender, EventArgs args)
    {
        appDelay.Stop();
        var target = appTarget;
        if (disposed || !RememberingApps || target.Window == IntPtr.Zero || Desktop.Foreground() != target.Window) return;
        using var read = new CancellationTokenSource();
        appRead = read;
        try
        {
            if (refreshing != null) await refreshing.WaitAsync(read.Token);
            var name = await apps.ObserveAppAsync(target, read.Token);
            if (name == null || read.IsCancellationRequested || disposed || !RememberingApps ||
                target != appTarget || target.Window != Desktop.Foreground() || apps.Exact(name) == null) return;
            await appUsage.RememberAsync("app", "", name);
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        catch (InvalidOperationException) { appUsageError = "I couldn’t update recent apps."; }
        finally { if (appRead == read) appRead = null; }
    }

    private void ShowMemoryStatus()
    {
        RememberAppUsage.IsChecked = preferences.RememberApps;
        RememberAppUsage.IsEnabled = preferences.Context || preferences.RememberApps;
        ClearAppUsage.Visibility = preferences.RememberApps || appUsageError != null ? Visibility.Visible : Visibility.Collapsed;
        if (appUsageError != null || recentError != null) { RecentNotice.Text = appUsageError ?? recentError; return; }
        if (!preferences.Context)
        {
            RecentNotice.Text = "Paused. Enable active window recognition in General to resume.";
            return;
        }
        string counts = RememberingApps && Remembering ? $"{appUsage.Count} apps · {recent.Count} names and sites\n" :
            RememberingApps ? $"{appUsage.Count} apps · Try “Recent apps”\n" : Remembering ? $"{recent.Count} names and sites\n" : "";
        RecentNotice.Text = counts + (RememberingApps || Remembering
            ? "Glide remembers the selected details from the active window even when hidden. Encrypted on this PC for 30 days."
            : "Off. Turn on a category to remember app names, chat names or domains while Glide runs in the background. Encrypted on this PC for 30 days.");
    }

    private async Task LoadAppUsageAsync()
    {
        try { await appUsage.LoadAsync(); }
        catch (InvalidOperationException error) { appUsageError = error.Message; }
        if (!disposed) ShowRecent();
    }

    private async void SetAppUsage(object sender, RoutedEventArgs args)
    {
        bool enabled = RememberAppUsage.IsChecked == true && preferences.Context;
        if (!Apply(preferences with { RememberApps = enabled })) { ShowRecent(); return; }
        appUsageError = null;
        if (enabled) await (appLoad = LoadAppUsageAsync());
        else await ClearAppUsageAsync();
    }

    private async void ForgetAppUsage(object sender, RoutedEventArgs args) => await ClearAppUsageAsync();

    private async Task ClearAppUsageAsync()
    {
        QueueAppUsage(default);
        appUsageError = null;
        try { await appUsage.ClearAsync(); }
        catch (InvalidOperationException error) { appUsageError = error.Message; }
        if (!disposed) ShowRecent();
    }

    internal static AppCatalog.Entry[] AppChoices(AppCatalog catalog, RecentMemory memory, bool latest)
    {
        var items = memory.Find("app", "", "");
        if (latest) items = items.OrderByDescending(item => item.Seen).ToArray();
        return items.Select(item => catalog.Exact(item.Name)).OfType<AppCatalog.Entry>().Take(5).ToArray();
    }

    private async Task<bool> RecallAppsAsync(string phrase, CancellationToken token)
    {
        bool latest = phrase is "recent apps" or "show recent apps" or "show my recent apps" or "siste apper" or
            "vis siste apper" or "nylige apper" or "vis nylige apper";
        if (!latest && phrase is not ("frequent apps" or "my usual apps" or "most used apps" or
            "show my most used apps" or "mest brukte apper" or "vis ofte brukte apper" or "hvilke apper bruker jeg mest")) return false;
        if (!RememberingApps) { Note("Enable Remember apps I use under Settings → Apps."); return true; }
        await appLoad.WaitAsync(token);
        if (refreshing != null) await AwaitCatalogAsync(refreshing, token);
        if (!RememberingApps) return true;
        var choices = AppChoices(apps, appUsage, latest);
        if (choices.Length == 0) { Note("No recent apps yet."); return true; }
        Review(latest ? "Recent apps" : "Frequently used apps");
        foreach (var entry in choices)
        {
            Choice(entry.Name, () => Work("Opening app…", async current =>
            {
                if (!RememberingApps || apps.Exact(entry.Name) != entry ||
                    !appUsage.Find("app", "", entry.Name).Any(item => Same(item.Name, entry.Name)))
                    throw new InvalidOperationException("The app list changed. Ask again.");
                await Executor.Shared.InstalledAsync(entry, current);
                current.ThrowIfCancellationRequested();
                Done("Opening " + entry.Name);
            }));
        }
        Choice("Cancel", Cancel);
        return true;
    }
}
