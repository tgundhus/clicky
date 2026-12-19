using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

// A mail is put together over several spoken sentences: start it, say the text, say who it is for, confirm.
// Glide then opens the mail provider's own compose page with the recipient and text filled in.
// It never presses Send: a browser launch proves neither the account nor the delivery.
internal static class MailCompose
{
    internal sealed record Step(string Kind, string To = "", string Body = "")
    {
        internal string Describe() => Kind + (To.Length == 0 ? "" : " to " + To) + (Body.Length == 0 ? "" : " “" + Body + "”");
    }

    private const RegexOptions Loose = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string MailWord = @"(?:e-?mail|mail|e-?post|epost)";
    private static readonly Regex Start = new(
        @"^(?:(?:okay|ok|now|and|then|so|nå|og)[, ]+)?(?:(?:i (?:want|need|would like|have) to|i'd like to|i wanna|let's|let me|can you|could you|please|jeg vil|jeg må|kan du) )?" +
        @"(?:send|write|compose|draft|start|create|make|skriv|skrive|sende|lag|lage)(?: (?:a|an|en|et|ei))?(?: new| ny| nytt)? " + MailWord +
        @"(?: (?:to|til) (?<to>.+?))?(?:(?: saying| that says| som sier|:|,? and (?:write|say)|,? og skriv) (?<body>.+))?$", Loose);
    private static readonly Regex Recipient = new(
        @"^(?:and |og )?(?:send (?:it |this |that |the (?:e-?mail|mail) )?to|to|the recipient is|recipient is|recipient|address it to|it(?:'s| is) for|" +
        @"send (?:den |det )?til|til|mottaker(?:en)? er) (?<to>.+)$", Loose);
    // While a mail is being put together, "right" at the start is how dictation often hears "write".
    private static readonly Regex Body = new(
        @"^(?:and |og )?(?:write|right|say|type|put|the (?:message|text|body) (?:is|should be|should say|says)|it should say|skriv|si|teksten er)[,:]? (?<body>.+)$", Loose);
    private static readonly Regex Send = new(
        @"^(?:(?:yes|yeah|yep|ja)[, ]*)?(?:(?:i am|i'm|jeg er) (?:sure|sikker)[, ]*)?" +
        @"(?:(?:i want to |please |go ahead and |jeg vil )?(?:send|sende)(?: it| the (?:e-?mail|mail)| den)?(?: now| nå)?)?$", Loose);
    private static readonly Regex Cancel = new(
        @"^(?:cancel|never mind|forget it|discard(?: it| the (?:e-?mail|mail))?|don't send(?: it)?|avbryt|glem det|ikke send(?: den)?)$", Loose);

    // Whisper sometimes writes a whole sentence inside quotation marks.
    private static string Spoken(string text) => text.Trim().Trim('"', '“', '”').Trim().TrimEnd('.', '!', ' ');

    // "tgundhus at example dot com" is how an address is spoken. Anything that is not one address is refused.
    internal static string? Address(string spoken)
    {
        string address = Regex.Replace(" " + spoken.Trim().TrimEnd('.', '!', '?', ',') + " ", @" (?:at|alfakrøll|krøllalfa) ", "@", Loose);
        address = Regex.Replace(address, @" (?:dot|punktum) ", ".", Loose);
        address = Regex.Replace(address, @" (?:underscore|understrek) ", "_", Loose);
        address = Regex.Replace(address, @" (?:dash|hyphen|bindestrek) ", "-", Loose);
        address = address.Replace(" ", "").ToLowerInvariant();
        return Mailboxes.IsAddress(address) ? address : null;
    }

    private static string? Text(string spoken)
    {
        string body = spoken.Trim().Trim('"', '“', '”', '«', '»', '\'').Trim();
        return body.Length is > 0 and <= 1000 && !Regex.IsMatch(body, @"[\p{Cc}\p{Cf}  ]") ? body : null;
    }

    // A request to start a mail. A named person instead of an address stays with the shared message policy.
    internal static Step? Parse(string text)
    {
        if (text.Length is 0 or > 1200) return null;
        var match = Start.Match(Spoken(text).TrimEnd('?'));
        if (!match.Success) return null;
        string to = "";
        if (match.Groups["to"].Success && (to = Address(match.Groups["to"].Value) ?? "").Length == 0) return null;
        string body = "";
        if (match.Groups["body"].Success && (body = Text(match.Groups["body"].Value) ?? "").Length == 0) return null;
        return new("Start", to, body);
    }

    // The next sentence while a mail is being put together.
    internal static Step? Continue(string text)
    {
        if (text.Length is 0 or > 1200) return null;
        string spoken = Spoken(text);
        if (Cancel.IsMatch(spoken.TrimEnd('?'))) return new("Cancel");
        if (spoken.Length > 0 && Send.IsMatch(spoken.TrimEnd('?'))) return new("Send");
        if (Recipient.Match(spoken.TrimEnd('?')) is { Success: true } recipient && Address(recipient.Groups["to"].Value) is { } address)
            return new("Recipient", address);
        if (Body.Match(spoken) is { Success: true } body && Text(body.Groups["body"].Value) is { } words) return new("Body", Body: words);
        return null;
    }

    // The provider's own compose page. The helper refuses quotes and backslashes in an address, so they are not sent.
    internal static string ComposeAddress(string provider, string to, string body, string? account = null)
    {
        if (!Mailboxes.IsAddress(to) || Text(body) is not { } words) throw new InvalidOperationException("The mail needs one address and a text.");
        string text = Uri.EscapeDataString(words.Replace('"', '\'').Replace('“', '\'').Replace('”', '\'').Replace("\\", "/"));
        string recipient = Uri.EscapeDataString(to);
        return provider switch
        {
            "Gmail" => "https://mail.google.com/mail/?view=cm&fs=1&to=" + recipient + "&body=" + text +
                (account == null ? "" : "&authuser=" + Uri.EscapeDataString(account)),
            "OutlookPersonal" => "https://outlook.live.com/mail/0/deeplink/compose?to=" + recipient + "&body=" + text,
            "Outlook" => "https://outlook.office.com/mail/deeplink/compose?to=" + recipient + "&body=" + text,
            _ => throw new InvalidOperationException("Choose Gmail or Outlook for this mail.")
        };
    }

    // The user said yes to sending this mail. Press Send only on the compose page that was just opened,
    // in the browser window in front, and only once. A press is no proof of delivery.
    internal static async Task<bool> PressSendAsync(string composeAddress, CancellationToken token)
    {
        string host = new Uri(composeAddress).Host;
        long deadline = Environment.TickCount64 + 20000;
        while (Environment.TickCount64 < deadline)
        {
            await Task.Delay(700, token);
            var front = Destination.Capture(IntPtr.Zero, default);
            if (!BrowserEvidence.IsBrowser(front)) continue;
            ulong preview;
            try
            {
                if ((await BrowserEvidence.ReadAsync(front, token)).Host != host) continue;
                var (name, bounds) = await Desktop.LocateControlAsync(front.Window, "send", token);
                preview = await Executor.Shared.PreviewAsync(front, name, bounds, token);
            }
            catch (InvalidOperationException) when (!token.IsCancellationRequested) { continue; }
            await Executor.Shared.ClickAsync(front, preview, token);
            return true;
        }
        return false;
    }
}

public partial class Companion
{
    private MailCompose.Step? mailDraft;
    private long mailDraftTime;

    private async Task<bool> TryMailComposeAsync(string text, CancellationToken token)
    {
        if (mailDraft != null && Environment.TickCount64 - mailDraftTime > 180000) mailDraft = null;
        var step = mailDraft != null ? MailCompose.Continue(text) : null;
        step ??= MailCompose.Parse(text);
        if (step == null) return false;
        ClearConversation();
        bool norwegian = requestLanguage == "no";
        if (step.Kind == "Cancel")
        {
            mailDraft = null;
            Note(norwegian ? "E-posten ble forkastet. Ingenting ble sendt." : "Mail discarded. Nothing was sent.");
            return true;
        }
        var draft = mailDraft ?? new MailCompose.Step("Draft");
        if (step.To.Length > 0) draft = draft with { To = step.To };
        if (step.Body.Length > 0) draft = draft with { Body = step.Body };
        mailDraft = draft with { Kind = "Draft" };
        mailDraftTime = Environment.TickCount64;
        string summary = (norwegian ? "Ny e-post" : "New mail") +
            (draft.To.Length == 0 ? "" : (norwegian ? "\nTil: " : "\nTo: ") + draft.To) + (draft.Body.Length == 0 ? "" : "\n“" + draft.Body + "”");
        if (draft.To.Length == 0 || draft.Body.Length == 0)
        {
            Note(summary + "\n" + (draft.Body.Length == 0
                ? (norwegian ? "Si «skriv» og teksten." : "Say “write” and the text.")
                : (norwegian ? "Si «send til» og adressen." : "Say “send to” and the address.")));
            return true;
        }
        if (step.Kind != "Send")
        {
            Note(summary + "\n" + (norwegian ? "Si «ja, send» for å sende, eller «avbryt»." : "Say “yes, send” to send it, or “cancel”."));
            return true;
        }
        var choices = MailTarget.Resolve(new(["mail"], ""), preferences, apps);
        if (choices is [{ } only]) await OpenMailDraftAsync(MailProvider(only), draft, only.Account?.Address, token);
        else
        {
            Review(summary + "\n" + (norwegian ? "Hvor skal utkastet åpnes?" : "Where should I open the draft?"));
            Choice("Gmail", () => Work("Opening draft", current => OpenMailDraftAsync("Gmail", draft, null, current)));
            Choice("Outlook", () => Work("Opening draft", current => OpenMailDraftAsync("Outlook", draft, null, current)));
            Choice("Outlook.com", () => Work("Opening draft", current => OpenMailDraftAsync("OutlookPersonal", draft, null, current)));
            Choice(norwegian ? "Avbryt" : "Cancel", Cancel);
        }
        return true;

        static string MailProvider(MailTarget target) =>
            target.Key == "Google" || target.Account?.Provider == "Gmail" ? "Gmail" :
            target.Account != null && Mailboxes.InboxUrl(target.Account.Provider, target.Account.Address)
                .StartsWith("https://outlook.live.com/", StringComparison.Ordinal) ? "OutlookPersonal" : "Outlook";
    }

    private async Task OpenMailDraftAsync(string provider, MailCompose.Step draft, string? account, CancellationToken token)
    {
        string address = MailCompose.ComposeAddress(provider, draft.To, draft.Body, provider == "Gmail" ? account : null);
        await Executor.Shared.WebsiteAsync(address, token);
        token.ThrowIfCancellationRequested();
        mailDraft = null;
        Hide();
        if (preferences.Context && await MailCompose.PressSendAsync(address, token))
        {
            token.ThrowIfCancellationRequested();
            Done(requestLanguage == "no" ? $"Trykket Send for e-posten til {draft.To}" : $"Pressed Send for the mail to {draft.To}");
            return;
        }
        Note(requestLanguage == "no"
            ? $"Utkastet til {draft.To} er åpnet i nettleseren, men jeg fant ikke Send-knappen. Trykk Send der, eller si «trykk send»."
            : $"The draft to {draft.To} is open in your browser, but I couldn’t find its Send button. Press Send there, or say “click send”.");
    }
}
