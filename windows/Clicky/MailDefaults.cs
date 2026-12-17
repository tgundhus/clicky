using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Controls;

namespace Clicky;

internal static class MailDefaults
{
    // Bind the preference to the saved provider and address, never to a list position or a cached hint.
    internal static string Key(MailShortcut item) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(item.Provider + "\0" + item.Address.ToLowerInvariant())));

    internal static MailShortcut? Resolve(string key, MailShortcut[] approved) =>
        key is { Length: 64 } ? approved.FirstOrDefault(item => item is { Provider: "Gmail" or "Outlook" } &&
            Mailboxes.IsAddress(item.Address) && Key(item) == key) : null;

    internal static bool Valid(string key, MailShortcut[] approved) =>
        key is "" or "Outlook" or "Google" or "OutlookWeb" || Resolve(key, approved) != null;

    internal static Preferences Remove(Preferences settings, MailShortcut item) => settings with
    {
        Mail = (settings.Mail ?? []).Except([item]).ToArray(),
        MailDefault = settings.MailDefault == Key(item) ? "" : settings.MailDefault
    };
}

public partial class Companion
{
    private void ShowMailDefaults()
    {
        // Restoring a selection during startup or an app refresh must never write settings.
        MailDestination.SelectionChanged -= ChangeMailDefault;
        MailDestination.Items.Clear();
        void Add(string key, string label) =>
            MailDestination.Items.Add(new ComboBoxItem { Tag = key, Content = label, ToolTip = label });
        Add("", "Automatic");
        Add("Outlook", "Outlook for Windows (new)");
        Add("Google", "Gmail and Google Calendar");
        Add("OutlookWeb", "Outlook on the web");
        foreach (var item in Mail)
            Add(MailDefaults.Key(item), $"{item.Provider}  {item.Address}");
        MailDestination.SelectedValue = preferences.MailDefault;
        MailDestination.SelectionChanged += ChangeMailDefault;
        ShowMailDestinationHint();
    }

    private void ChangeMailDefault(object sender, SelectionChangedEventArgs args)
    {
        if (MailDestination.SelectedValue is not string key || key == preferences.MailDefault) return;
        if (!MailDefaults.Valid(key, Mail) || !Apply(preferences with { MailDefault = key }))
            ShowMailDefaults();
        else ShowMailDestinationHint();
    }

    private void ShowMailDestinationHint() => MailDestinationHint.Text = preferences.MailDefault switch
    {
        "" when Mail.Length == 0 => "Glide uses new Outlook if installed. Save an inbox below to use it instead.",
        "" when Mail.Length == 1 => "Glide uses your saved inbox and its calendar.",
        "" => "Glide asks which account to open. Choose a default here to skip that step.",
        "Outlook" => "Uses the current account in new Outlook.",
        "Google" or "OutlookWeb" => "Uses the account signed in to your browser.",
        _ => "Opens this account in your browser. You may need to sign in."
    };
}
