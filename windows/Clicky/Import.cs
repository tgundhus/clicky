using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Clicky;

public partial class Companion
{
    private CancellationTokenSource? accountScan;
    private string[] runningAssistants = [];
    private static readonly string[] AssistantApps = ["GrokBot", "Grok", "Dots", "Duet", "ChatGPT", "Claude", "Copilot"];
    private string assistantHint = "";
    private bool reviewingImport;

    internal static string[] RecognizeAssistants(IEnumerable<string> names)
    {
        var found = names.Select(name => name.Replace(" ", "").Replace("-", ""))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return AssistantApps.Where(found.Contains).ToArray();
    }

    private async Task DetectAssistantsAsync()
    {
        runningAssistants = await Task.Run(() =>
        {
            var running = new List<string>();
            foreach (var name in AssistantApps.Append("Grok Bot"))
            {
                try
                {
                    var processes = Process.GetProcessesByName(name);
                    if (processes.Length > 0) running.Add(name);
                    foreach (var process in processes) process.Dispose();
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            return running.ToArray();
        });
        if (!disposed) UpdateAssistants();
    }

    private void UpdateAssistants()
    {
        var assistants = RecognizeAssistants(apps.NamesInStart.Concat(Favorites.Select(f => f.Name)).Concat(runningAssistants));
        assistantHint = assistants.Length == 0 ? "your assistant" : string.Join(" or ", assistants.Take(2));
        Companions.Text = $"Ask {assistantHint} for your mailboxes and nicknames.";
        Companions.ToolTip = assistants.Length == 0 ? null : "Detected on this PC · " + string.Join(", ", assistants);
    }

    private void ResetImport()
    {
        MailOptions.Visibility = Visibility.Collapsed;
        MailOptionsButton.Content = "Mailbox options";
        accountScan?.Cancel();
        accountScan = null;
        FindAccounts.Content = "Find accounts";
        FindAccounts.IsEnabled = true;
        ReviewCached.IsEnabled = true;
        ImportText.Clear();
        Suggestions.Children.Clear();
        AppOverview.Visibility = Visibility.Visible;
        ImportPage.Visibility = Visibility.Collapsed;
        PromptPage.Visibility = Visibility.Visible;
        ReviewPage.Visibility = Visibility.Collapsed;
        reviewingImport = false;
    }

    private void CloseImport(object sender, RoutedEventArgs args)
    {
        Problem.Text = "";
        PageHost.ScrollToHome();
        if (reviewingImport)
        {
            reviewingImport = false;
            Suggestions.Children.Clear();
            StartImport(sender, args);
        }
        else ResetImport();
    }

    private async void FindMail(object sender, RoutedEventArgs args)
    {
        using var scan = accountScan = new CancellationTokenSource();
        FindAccounts.IsEnabled = false;
        ReviewCached.IsEnabled = false;
        FindAccounts.Content = "Looking…";
        Problem.Text = "";
        try
        {
            var profiles = Mailboxes.OutlookAsync(scan.Token, includeWindow: true);
            var browsers = Mailboxes.BrowsersAsync(scan.Token);
            await Task.WhenAll(profiles, browsers);
            if (disposed || scan.IsCancellationRequested) return;
            var outlook = await profiles;
            await RememberMailAsync(outlook);
            if (disposed || scan.IsCancellationRequested) return;
            var candidates = Unsaved(outlook.Concat(await browsers).DistinctBy(item => item.Address, StringComparer.OrdinalIgnoreCase).ToArray());
            PreviewMail(candidates, recent: false);
            int outlookCount = Unsaved(outlook).Length;
            if (outlookCount < candidates.Length)
            {
                ReviewHelp.Text = outlookCount > 0 ? "Outlook accounts appear first. Browser suggestions may be signed out." :
                    "Check the mail service before saving. Browser suggestions may be signed out.";
                Suggestions.Children.Insert(outlookCount, new TextBlock
                {
                    Text = "From browser profiles", Style = (Style)FindResource("FieldLabel"),
                    Margin = new Thickness(0, 10, 0, 4)
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (!scan.IsCancellationRequested) Problem.Text = "Couldn’t check accounts. Add an address here."; }
        finally
        {
            if (accountScan == scan)
            {
                accountScan = null;
                ReviewCached.IsEnabled = true;
                FindAccounts.IsEnabled = true;
                FindAccounts.Content = "Find accounts";
            }
        }
    }

    private void StartImport(object sender, RoutedEventArgs args)
    {
        accountScan?.Cancel();
        Problem.Text = "";
        UpdateAssistants();
        AppOverview.Visibility = ReviewPage.Visibility = Visibility.Collapsed;
        ImportPage.Visibility = PromptPage.Visibility = Visibility.Visible;
        ImportTitle.Text = "Import from an assistant";
        PromptHelp.Text = $"Paste this prompt into {assistantHint}. It contains no personal details. You choose what Glide saves.";
        PromptText.Text = Baseline.Prompt;
        PromptText.ScrollToHome();
        PageHost.ScrollToHome();
    }

    private void CopyPrompt(object sender, RoutedEventArgs args)
    {
        try
        {
            Clipboard.SetText(Baseline.Prompt);
            Problem.Text = $"Copied. Paste it into {assistantHint} and bring the reply back here.";
        }
        catch (System.Runtime.InteropServices.ExternalException) { Problem.Text = "Clipboard busy. Try copying again."; }
    }

    private void ReviewImport(object sender, RoutedEventArgs args)
    {
        try
        {
            var data = Baseline.Parse(ImportText.Text, apps.NamesInStart.ToArray(), Mail, nameMemory.Entries);
            if (data.Mail.Length + data.Names.Length == 0)
            {
                Problem.Text = "No new addresses, contacts or installed app matches.";
                return;
            }
            Preview(data, fromAssistant: true);
        }
        catch (InvalidOperationException error) { Problem.Text = error.Message; }
    }

    internal void Preview(Baseline data, bool fromAssistant)
    {
        reviewingImport = fromAssistant;
        Problem.Text = "";
        AppOverview.Visibility = PromptPage.Visibility = Visibility.Collapsed;
        ImportPage.Visibility = ReviewPage.Visibility = Visibility.Visible;
        ImportTitle.Text = fromAssistant ? "Review suggestions" : "Possible mailboxes";
        ReviewHelp.Text = fromAssistant ? "Select what to save on this PC." + (data.Skipped == 0 ? "" :
            $" Skipped {data.Skipped} duplicates or missing apps.") :
            "Choose shortcuts to save. Browser profiles can suggest addresses even when you’re signed out.";
        Suggestions.Children.Clear();
        foreach (var item in data.Mail)
        {
            var row = new DockPanel();
            var provider = new ComboBox { Width = 96, ItemsSource = new[] { "Gmail", "Outlook" }, SelectedItem = item.Provider,
                Margin = new Thickness(0, 0, 8, 0) };
            System.Windows.Automation.AutomationProperties.SetName(provider, $"Mail service for {item.Address}");
            row.Children.Add(provider);
            row.Children.Add(Label(item.Address));
            var toggle = Add(row, item);
            provider.SelectionChanged += (_, _) => toggle.Tag = item with { Provider = (string)provider.SelectedItem };
        }
        foreach (var item in data.Names)
            Add(Label($"{(item.Scope == "app" ? "App" : item.Scope)}   ·   {item.Alias}  →  {item.Name}"), item);
        CountSelected();
        PageHost.ScrollToHome();

        static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };

        CheckBox Add(UIElement content, object item)
        {
            var toggle = new CheckBox { Content = content, Tag = item, Margin = new Thickness(0, 3, 0, 3) };
            toggle.Click += (_, _) => CountSelected();
            Suggestions.Children.Add(toggle);
            return toggle;
        }
    }

    private void CountSelected()
    {
        int count = Suggestions.Children.OfType<CheckBox>().Count(item => item.IsChecked == true);
        AcceptSuggestions.IsEnabled = count > 0;
        AcceptSuggestions.Content = count == 0 ? "Save selected" : $"Save selected ({count})";
    }

    private async void AcceptImport(object sender, RoutedEventArgs args)
    {
        var items = Suggestions.Children.OfType<CheckBox>().Where(item => item.IsChecked == true).Select(item => item.Tag).ToArray();
        var names = items.OfType<NameMapping>().ToArray();
        var mail = items.OfType<MailShortcut>().ToArray();
        if (items.Length == 0) return;
        ImportPage.IsEnabled = false;
        try
        {
            if (names.Length > 0)
            {
                await nameMemory.AddNewAsync(names);
                nameError = null;
                ShowNames();
            }
            if (mail.Length > 0 && !SaveMail(mail))
            {
                if (names.Length > 0) Problem.Text = "Names saved. Windows couldn’t save the mailboxes.";
                return;
            }
            ResetImport();
            Problem.Text = items.Length == 1 ? "Saved on this PC." : $"Saved {items.Length} suggestions on this PC.";
            PageHost.ScrollToHome();
        }
        catch (InvalidOperationException error) { Problem.Text = error.Message; }
        finally { ImportPage.IsEnabled = true; }
    }
}
