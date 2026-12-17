using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class ScreenTransportChecks
{
    private const string SystemPrompt = "Choose one visible control ID and return JSON.";
    private const string Payload = """{"app":"Mattermost","controls":[{"id":1,"label":"Synthetic control"}]}""";
    private const string Plan = """{"next":1}""";

    internal static async Task RunAsync()
    {
        const string url = "https://screen.example/v1/chat/completions";
        string token = Guid.NewGuid().ToString("N");
        var saved = new Preferences(Endpoint: url, Model: "example", Provider: "openai",
            EncryptedToken: Preferences.Protect(token, url),
            Codex: new(Arguments: "--model example-codex"), Claude: new(Arguments: "--model example-claude"),
            LocalEndpoint: "http://127.0.0.1:8901/v1/chat/completions", LocalModel: "local-example");
        var gateway = new Gateway();
        using var http = new HttpClient(gateway);
        int clientCalls = 0;
        string? expectedClient = null;
        Task<string> Ask(Preferences selected, string prompt = SystemPrompt, string payload = Payload,
            CancellationToken ct = default) => ScreenTransport.SendAsync(selected, prompt, payload, ct, http,
            (id, options, instructions, text, cancel) =>
            {
                clientCalls++;
                if (id != expectedClient || options != saved.OptionsFor(id) || instructions != SystemPrompt ||
                    text != Payload || ct != cancel) throw new Exception("Plan sent to an unexpected client.");
                var (args, input) = ClientProvider.Prepare(id, options, text, null, instructions);
                if (args.Any(arg => arg.Contains("Synthetic control")) || !args.Contains("example-" + id) ||
                    (id == ClientProvider.Codex
                        ? input != SystemPrompt + "\n\n" + Payload || args[^1] != "-" || !args.Contains("read-only") ||
                            !args.Contains("shell_tool")
                        : input != Payload || args[Array.IndexOf(args, "--system-prompt") + 1] != SystemPrompt ||
                            args[Array.IndexOf(args, "--tools") + 1] != "" || !args.Contains("--safe-mode")))
                    throw new Exception("Planning changed client isolation or leaked screen data into arguments.");
                return Task.FromResult(new PlannerReply(Plan, null));
            });

        foreach (string id in new[] { ClientProvider.Codex, ClientProvider.Claude })
        {
            expectedClient = id;
            if (await Ask(saved with { Client = id }) != Plan) throw new Exception("Lost client plan.");
        }
        expectedClient = null;
        await Reject(Ask(saved with { Client = "off" }));
        await Reject(Ask(saved with { Client = "unknown" }));
        await Reject(Ask(saved with { Context = false }));
        await Reject(Ask(saved with { Provider = "unknown" }));
        await Reject(Ask(saved with { Client = "server", LocalEndpoint = url }));
        await Reject(Ask(saved with { EncryptedToken = "" }));
        await Reject(Ask(saved, prompt: new string('a', 1025)));
        await Reject(Ask(saved, payload: new string('b', 4097)));
        await Reject(Ask(saved, prompt: " "));
        await Reject(Ask(saved, payload: "x\0y"));
        try
        {
            await Ask(saved, ct: new CancellationToken(true));
            throw new Exception("Cancelled screen request sent.");
        }
        catch (OperationCanceledException) { }
        if (clientCalls != 2 || gateway.Calls != 0) throw new Exception("Planning fell back to another provider.");

        gateway.Expected = (url, saved.Model, saved.Provider, "Bearer " + token);
        gateway.Content = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = Plan } } } });
        if (await Ask(saved) != Plan) throw new Exception("Lost gateway plan.");
        var local = saved with { Client = "server", EncryptedToken = "invalid gateway token" };
        gateway.Expected = (saved.LocalEndpoint, saved.LocalModel, null, null);
        gateway.MediaType = "text/event-stream";
        gateway.Content = "data: {\"choices\":[{\"delta\":{\"content\":\"ACTION:next_tab\"}}]}\n\ndata: [DONE]\n\n";
        if (await Ask(local) != "ACTION:next_tab") throw new Exception("Plan was parsed as a chat shortcut.");
        gateway.Content = "data: {\"choices\":[{\"delta\":{\"content\":\"{}\"}}]}\n\n";
        await Reject(Ask(local.ForQuestion()));
        gateway.MediaType = "application/json";
        gateway.Content = """{"choices":[{"message":{"content":"{}","tool_calls":[{"function":"run"}]}}]}""";
        await Reject(Ask(local));
        if (gateway.Calls != 4 || clientCalls != 2) throw new Exception("A failed plan was sent twice.");
        Console.WriteLine("Screen planning transport passed with simulated clients, gateway and loopback model.");
    }

    private static async Task Reject(Task<string> request)
    {
        try { await request; }
        catch (InvalidOperationException) { return; }
        throw new Exception("Invalid screen request or incomplete response was accepted.");
    }

    private sealed class Gateway : HttpMessageHandler
    {
        internal (string Url, string Model, string? Provider, string? Authorization) Expected;
        internal string MediaType = "application/json";
        internal string Content = "";
        internal int Calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = body.RootElement;
            var messages = root.GetProperty("messages");
            string? provider = request.Headers.TryGetValues("X-Clicky-Provider", out var values) ? values.Single() : null;
            if (request.RequestUri?.AbsoluteUri != Expected.Url || root.GetProperty("model").GetString() != Expected.Model ||
                request.Headers.Authorization?.ToString() != Expected.Authorization || provider != Expected.Provider ||
                root.GetPropertyCount() != 3 || !root.GetProperty("stream").GetBoolean() || messages.GetArrayLength() != 2 ||
                messages[0].GetProperty("role").GetString() != "system" || messages[0].GetProperty("content").GetString() != SystemPrompt ||
                messages[1].GetProperty("role").GetString() != "user" || messages[1].GetProperty("content").GetString() != Payload)
                throw new Exception("Unexpected model, credentials or message content in planning request.");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Content, Encoding.UTF8, MediaType) };
        }
    }
}
