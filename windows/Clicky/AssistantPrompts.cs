using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

// What kind of app a window belongs to, from its process name alone. Used to tell a provider what it is
// looking at and to decide which apps take a prompt.
internal static class AppKinds
{
    internal static string Of(string? process) => (process ?? "").ToLowerInvariant() switch
    {
        "claude" or "chatgpt" or "codex" or "copilot" or "gemini" => "assistant",
        "ms-teams" or "msteams" or "teams" or "slack" or "discord" or "mattermost" or "whatsapp" or "whatsapp.root" or
            "telegram" or "signal" or "messenger" => "chat",
        "outlook" or "olk" or "hxoutlook" or "thunderbird" => "mail",
        "chrome" or "msedge" or "brave" or "firefox" or "vivaldi" or "opera" => "browser",
        "winword" or "excel" or "powerpnt" or "onenote" or "notepad" => "document",
        "explorer" => "files",
        "" => "",
        _ => "app"
    };
}

// "Write fix the failing test in Claude", "send summarize my day to ChatGPT", "tell Codex to run the checks",
// "open the conversation release notes in Claude", "start a new chat in ChatGPT". The user's own words go into
// the assistant app's prompt box. Sending is the app's Send button, pressed after the usual confirmation.
internal static class AssistantPrompt
{
    internal sealed record Request(string App, string Conversation, bool New, string Text, bool Send);

    private const RegexOptions Loose = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string App = @"(?:the )?(?<app>claude|chat ?gpt|codex|copilot|gemini)(?: app|-appen)?";
    private const string Chat = @"(?:chat|conversation|session|thread|samtale[nr]?|økt(?:a|en)?|tråd(?:en)?)";
    private const string Where = @"(?:,? (?:in|i) (?:a |an |en |ei |et )?(?<new>new|ny|nytt) " + Chat +
        @"|,? (?:in|i) (?:the |my )?" + Chat + @" (?:named |called |about |kalt |som heter |om )?(?<conversation>.+?))?";
    private static readonly Regex Write = new(
        @"^(?:write|type|paste|skriv|lim inn) (?<text>.+?) (?:in|into|to|i|inn i|til) " + App + Where + "$", Loose);
    private static readonly Regex Send = new(
        @"^(?:send|post) (?<text>.+?) (?:to|til) " + App + Where + "$", Loose);
    private static readonly Regex Tell = new(
        @"^(?:tell|prompt|instruct|be|si til) " + App + @"(?: to| with| that| om å| at|:|,)? (?<text>.+)$", Loose);
    private static readonly Regex Open = new(
        @"^(?:open|find|go to|show|switch to|åpne|finn|gå til|vis) (?:the |my )?" + Chat +
        @" (?:named |called |about |kalt |som heter |om )?(?<conversation>.+?) (?:in|i) " + App + "$", Loose);
    private static readonly Regex Fresh = new(
        @"^(?:start|open|create|make|begin|lag|åpne) (?:a |an |en |ei |et )?(?<new>new|ny|nytt) " + Chat + @" (?:in|i|with|med) " + App + "$", Loose);
    internal static readonly Regex NewChat = new(
        @"^(?:start (?:a )?)?(?:new|ny|nytt) (?:chat|session|conversation|thread|samtale|økt)$", Loose);

    internal static Request? Parse(string text)
    {
        string spoken = text.Trim().TrimEnd('.', '!', ' ');
        if (spoken.Length is 0 or > 600) return null;
        foreach (var (pattern, send) in new[] { (Fresh, false), (Open, false), (Write, false), (Send, true), (Tell, true) })
        {
            if (pattern.Match(spoken) is not { Success: true } match) continue;
            string written = match.Groups["text"].Value.Trim().Trim('"', '“', '”', '«', '»').Trim();
            string conversation = match.Groups["conversation"].Value.Trim().Trim('"', '“', '”', '«', '»').Trim();
            if (pattern != Fresh && pattern != Open && (written.Length == 0 || !Executor.ValidNotepadText(written))) return null;
            string app = Regex.Replace(match.Groups["app"].Value, " ", "").ToLowerInvariant() switch
            {
                "claude" => "Claude", "chatgpt" => "ChatGPT", "codex" => "Codex", "copilot" => "Copilot", _ => "Gemini"
            };
            return new(app, conversation, match.Groups["new"].Success, written, send);
        }
        return null;
    }

    // Codex ships inside the ChatGPT app on Windows.
    internal static WorkflowApp Resolve(string name, AppCatalog apps, Preferences preferences)
    {
        try { return WorkflowApp.Resolve(name, apps, preferences, preferExisting: true); }
        catch (WorkflowApp.MissingAppException) when (name == "Codex")
        {
            return WorkflowApp.Resolve("ChatGPT", apps, preferences, preferExisting: true);
        }
    }

    // One conversation by the name the user gave: an exact name first, then the only one that starts with it,
    // then the only one that contains it.
    internal static ScreenNode? Named(ScreenNode[] nodes, string name)
    {
        var listed = nodes.Where(node => node.Role is "link" or "item" or "button" && node.State == "ready" &&
            !Commands.AsksFirst(node.Label)).ToArray();
        foreach (Func<string, bool> test in new Func<string, bool>[]
        {
            label => label.Equals(name, StringComparison.OrdinalIgnoreCase),
            label => label.StartsWith(name, StringComparison.OrdinalIgnoreCase),
            label => label.Contains(name, StringComparison.OrdinalIgnoreCase)
        })
        {
            var found = listed.Where(node => test(node.Label)).ToArray();
            if (found.Length == 1) return found[0];
            if (found.Length > 1) return null;
        }
        return null;
    }

    internal static ScreenNode? NewChatButton(ScreenNode[] nodes)
    {
        var found = nodes.Where(node => node.Role is "link" or "item" or "button" && node.State == "ready" &&
            NewChat.IsMatch(node.Label.Trim())).ToArray();
        return found.Length == 1 ? found[0] : null;
    }

    // The prompt box: the field that has the keyboard, or the only text field in the window.
    internal static string? PromptField(ScreenNode[] nodes)
    {
        var fields = nodes.Where(node => node.Role == "field").ToArray();
        if (fields.Any(field => field.State == "focused")) return "";
        return fields.Length == 1 && fields[0].Label.Length > 0 ? fields[0].Label : null;
    }
}

public partial class Companion
{
    private async Task<bool> TryAssistantPromptAsync(string text, Destination target, CancellationToken token)
    {
        if (AssistantPrompt.Parse(text) is not { } request) return false;
        ClearConversation();
        bool norwegian = requestLanguage == "no";
        var app = AssistantPrompt.Resolve(request.App, apps, preferences);
        Hide();
        var window = await app.OpenAsync(target, token);
        var surface = new ScreenSurface(content: true);
        if (request.New || request.Conversation.Length > 0)
        {
            var listed = await surface.ReadAsync(window, token);
            var choice = request.New ? AssistantPrompt.NewChatButton(listed) : AssistantPrompt.Named(listed, request.Conversation);
            if (choice == null)
            {
                // No control carries that name. The on-screen planner may still find the way with the provider's help.
                if (await TryScreenTaskAsync(window, request.New ? "Start a new chat" : $"Open the conversation named {request.Conversation}",
                    token, requested: true)) return true;
                Note(request.New
                    ? (norwegian ? $"Jeg ser ikke én knapp for ny samtale i {app.Name}." : $"I can’t see one new chat button in {app.Name}.")
                    : (norwegian ? $"Jeg ser ikke én samtale som heter «{request.Conversation}» i {app.Name}." :
                        $"I can’t see one conversation named “{request.Conversation}” in {app.Name}."));
                return true;
            }
            await surface.NavigateAsync(window, choice with { Operation = "press" }, token);
            await Task.Delay(450, token);
            window = surface.Foreground();
            if (!app.Matches(window)) throw new InvalidOperationException($"{app.Name} is no longer in front.");
        }
        if (request.Text.Length == 0)
        {
            Done(request.New ? (norwegian ? "Ny samtale" : "New chat") : (norwegian ? "Åpnet" : "Opened"));
            return true;
        }
        if (AssistantPrompt.PromptField(await surface.ReadAsync(window, token)) is not { } field)
        {
            Note(norwegian ? $"Jeg fant ikke skrivefeltet i {app.Name}." : $"I couldn’t find the prompt box in {app.Name}.");
            return true;
        }
        try { await Executor.Shared.WriteAsync(window, field, request.Text, token); }
        catch (Executor.DeniedException)
        {
            Note(norwegian ? "Jeg kan bare skrive én linje med vanlig tekst." : "I can only write one line of plain text.");
            return true;
        }
        token.ThrowIfCancellationRequested();
        if (!request.Send)
        {
            Done(norwegian ? "Skrevet" : "Written");
            return true;
        }
        // The Send button only appears once there is text. Pressing it is confirmed like any other Send.
        await Task.Delay(250, token);
        try { await PointAt(window, new(Route.ConfirmClick, "send"), token); }
        catch (Desktop.MissingControlException)
        {
            Note(norwegian ? $"Teksten står i {app.Name}, men jeg ser ikke én Send-knapp." :
                $"The text is in {app.Name}, but I can’t see one Send button.");
        }
        return true;
    }
}
