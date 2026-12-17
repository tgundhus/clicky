using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

// A fresh two-message request per observation. The caller owns the static instructions
// and constructs the reviewed payload. No chat history, automatic fallback or tool calls.
internal static class ScreenTransport
{
    internal static Task<string> AskAsync(Preferences connection, string instructions, string payload,
        CancellationToken token) => SendAsync(connection, instructions, payload, token, null,
            (id, options, prompt, text, ct) => ClientProvider.AskAsync(id, options, text, null, ct, prompt));

    internal static async Task<string> SendAsync(Preferences connection, string instructions, string payload,
        CancellationToken token, HttpClient? gateway,
        Func<string, ClientOptions, string, string, CancellationToken, Task<PlannerReply>> askClient)
    {
        token.ThrowIfCancellationRequested();
        if (!connection.Context || !connection.HasProvider)
            throw new InvalidOperationException("Choose an AI provider and enable active window recognition in Settings.");
        if (string.IsNullOrWhiteSpace(instructions) || instructions.Length > 1024 || instructions.Contains('\0') ||
            string.IsNullOrWhiteSpace(payload) || payload.Length > 4096 || payload.Contains('\0'))
            throw new InvalidOperationException("I couldn’t prepare a short screen request.");

        var selected = connection.ForQuestion();
        var reply = selected.ClientSelected
            ? await askClient(selected.Client, selected.OptionsFor(selected.Client), instructions, payload, token).ConfigureAwait(false)
            : await Planner.PlanAsync(selected, instructions, payload, token, gateway).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (reply.SuggestedAction != null || string.IsNullOrWhiteSpace(reply.Text) || reply.Text.Length > 4096)
            throw new InvalidOperationException("The provider didn’t return a complete plan.");
        return reply.Text.Trim();
    }
}
