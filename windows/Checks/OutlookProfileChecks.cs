using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Clicky;

internal static class OutlookProfileChecks
{
    internal static void Run()
    {
        static string Settings(string accounts) => JsonSerializer.Serialize(new
        {
            Identities = new { IdentityAliases = new[] { "ignored@example.org" } },
            AccountLocalBackup = new { Other = 42, Json = accounts }
        });
        static MailShortcut[] Scan(string text, CancellationToken token = default)
        {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(text));
            return OutlookProfiles.ReadSettings(input, token);
        }

        string settings = Settings("""
            {"accounts":[{"emailAddress":"Desk@example.org","userIdentity":"ignored@example.org"},
                         {"emailAddress":"desk@example.org"},{"emailAddress":"\uD800"},{"emailAddress":"a+work@gmail.com"},
                         {"emailAddress":"team@example.net"},{"accountDescription":"unused@example.org"},
                         {"emailAddress":"label <invalid@example.org>"},{"emailAddress":42},null],
             "emailAddress":"other@example.org"}
            """);
        MailShortcut[] expected = [new("Outlook", "Desk@example.org"), new("Gmail", "a+work@gmail.com"),
            new("Outlook", "team@example.net")];
        if (!Scan(settings).SequenceEqual(expected) || !Scan("\uFEFF" + settings).SequenceEqual(expected))
            throw new Exception("New Outlook must use only the distinct account email fields.");

        foreach (string invalid in new[] { "", "{}", "[]", settings[..^1], Settings("{"), Settings("null"),
                     Settings("""{"accounts":{}}"""), """{"AccountLocalBackup":{"Json":{}}}""",
                     """{"other":{"AccountLocalBackup":{"Json":"{}"}}}""", settings + new string(' ', 1024 * 1024) })
            if (Scan(invalid).Length != 0) throw new Exception("Invalid Outlook settings should produce no hints.");

        try
        {
            Scan(settings, new CancellationToken(true));
            throw new Exception("New Outlook discovery ignored cancellation.");
        }
        catch (OperationCanceledException) { }
    }
}
