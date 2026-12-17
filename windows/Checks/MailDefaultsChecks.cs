using System;
using System.Text.Json;

namespace Clicky;

internal static class MailDefaultsChecks
{
    internal static void Run()
    {
        var work = new MailShortcut("Outlook", "Work+events@example.org");
        var other = work with { Provider = "Gmail" };
        string key = MailDefaults.Key(work);
        var settings = new Preferences(Mail: [work, other], MailDefault: key);
        if (key.Contains('@') || key == MailDefaults.Key(other) ||
            key != MailDefaults.Key(work with { Address = work.Address.ToLowerInvariant() }) ||
            MailDefaults.Resolve(key, [other, work]) != work || MailDefaults.Resolve(key, [other]) != null ||
            MailDefaults.Resolve(key, []) != null || MailDefaults.Resolve("Outlook", [work]) != null)
            throw new Exception("A destination must match a currently saved mailbox and provider.");
        if (JsonSerializer.Deserialize<Preferences>("{}")?.MailDefault != "" ||
            JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(settings))?.MailDefault != key)
            throw new Exception("Default destination migration or round trip failed.");
        foreach (string choice in new[] { "", "Google", "Outlook", "OutlookWeb" })
            if (!MailDefaults.Valid(choice, [])) throw new Exception("Missing built-in mail destination.");
        foreach (string invalid in new[] { work.Address, "https://example.org", "google", new string('F', 64) })
            if (MailDefaults.Valid(invalid, [work])) throw new Exception("Unapproved mail destination was accepted.");
        if (MailDefaults.Remove(settings, work) is not { MailDefault: "", Mail.Length: 1 } ||
            MailDefaults.Remove(settings, other).MailDefault != key ||
            MailDefaults.Remove(settings with { MailDefault = "Google" }, work).MailDefault != "Google")
            throw new Exception("Removing a saved mailbox changed the wrong default.");
    }
}
