using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Clicky;

public partial class Companion
{
    private string? nameError;

    private async Task LoadNamesAsync()
    {
        try { await nameMemory.LoadAsync(); }
        catch (InvalidOperationException error) { nameError = error.Message; }
        if (!disposed) ShowNames();
    }

    private string SpellingHints() => SpellingHints(refresh: false) ?? "";

    private void RefreshSpellingHints()
    {
        if (SpellingHints(refresh: true) is string hints) voice.SetCurrentHint(hints);
    }

    private string? SpellingHints(bool refresh)
    {
        string? channel = preferences.Context ? MessagePolicy.Channel(destination.Name) : null;
        bool mattermost = channel == "Mattermost";
        var snapshot = mattermost ? context.Peek(destination) : null;
        return SpeechTerms.Prompt(channel, snapshot,
            apps.NamesInStart.Concat(Favorites.Select(app => app.Name)), nameMemory.ForWorkspace(snapshot?.Workspace),
            RecentSpellings(destination) + preferences.Vocabulary, mattermost ? "" : MailRecognition.Hints(KnownMail),
            refresh, mattermost ? null : RecentApps);
    }

    private void ShowNames()
    {
        var entries = nameMemory.Entries;
        NamesList.Children.Clear();
        NameStatus.Text = nameError ?? (entries.Length == 0 ?
            "Save an app nickname or a contact’s correct spelling." : "");
        NameStatus.Visibility = NameStatus.Text == "" ? Visibility.Collapsed : Visibility.Visible;
        foreach (var item in entries)
        {
            string scope = item.Workspace?[8..] ?? (item.Scope switch { "app" => "App", "contact" => "Contact", _ => item.Scope });
            NamesList.Children.Add(ShortcutRow($"{scope}   ·   {item.Alias}  →  {item.Name}", async () =>
            {
                try { await nameMemory.RemoveAsync(item); nameError = null; }
                catch (InvalidOperationException error) { nameError = error.Message; }
                ShowNames();
            }));
        }
    }

    private void ToggleNames(object sender, RoutedEventArgs args)
    {
        if (NameEditor.IsVisible) CloseNames();
        else
        {
            NameEditor.Visibility = Visibility.Visible;
            Heard.Focus();
            Correct.BringIntoView();
        }
    }

    private void CloseNames()
    {
        NameEditor.Visibility = Visibility.Collapsed;
        Heard.Clear();
        Correct.Clear();
    }

    private async void AddName(object sender, RoutedEventArgs args)
    {
        if (NameScope.SelectedItem is not ComboBoxItem { Tag: string scope }) return;
        var entry = new NameMapping(scope, Heard.Text.Trim(), Correct.Text.Trim());
        if (entry.Scope == "contact" && !SpeechTerms.Allowed(entry.Name))
        {
            Problem.Text = "Use a contact name up to 64 characters without an address or @handle.";
            return;
        }
        if (entry.Scope == "app" && !apps.NamesInStart.Any(name => Same(entry.Name, name)))
        {
            Problem.Text = "Use the app’s exact name in the Start menu.";
            return;
        }
        try
        {
            await nameMemory.SaveAsync(entry);
            nameError = null;
            Problem.Text = "";
            CloseNames();
            ShowNames();
        }
        catch (InvalidOperationException error) { Problem.Text = error.Message; }
    }

    private void OfferMapping(string scope, string heard, string name, string? workspace = null)
    {
        var entry = new NameMapping(scope, heard, name) { Workspace = workspace };
        if (nameMemory.Entries.Contains(entry) || heard.Length > 80) return;
        var token = active.Token;
        Button save = null!;
        save = Option($"Remember “{heard}”", async () =>
        {
            if (token.IsCancellationRequested) return;
            try
            {
                await nameMemory.SaveAsync(entry);
                nameError = null;
            }
            catch (InvalidOperationException error) { nameError = error.Message; }
            if (token.IsCancellationRequested) return;
            save.Content = nameError ?? "Saved on this PC";
            save.IsEnabled = nameError != null;
        });
        save.ToolTip = $"Remember “{heard}” as {name} on this PC" + (workspace == null ? "" : $" for {workspace[8..]}");
        Options.Children.Add(save);
    }
}
