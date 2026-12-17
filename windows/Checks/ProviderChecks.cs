using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Clicky;

internal static class ProviderChecks
{
    private const string Endpoint = "https://worker.example/v1/chat/completions";
    private static readonly string Token = Guid.NewGuid().ToString("N");

    public static async Task RunAsync()
    {
        CheckEditor();
        await CheckCustomAsync();
        var handler = new FakeDiscovery();
        using var client = new HttpClient(handler);
        var servers = await ProviderDiscovery.LocalAsync(client, default);
        if (handler.Calls != 2 || servers.Length != 2 || servers[0].Name != "Ollama" ||
            servers[0].Endpoint != "http://127.0.0.1:11434/v1/chat/completions" ||
            !servers[0].Models.SequenceEqual(["vendor/one:latest", "two-2.0@q4"]) ||
            servers[1].Name != "LM Studio" || servers[1].Models.Length != 0 ||
            servers[1].Endpoint != "http://127.0.0.1:1234/v1/chat/completions")
            throw new Exception("Unexpected local model list or endpoint.");

        handler.InvalidLocalReply = true;
        if (await ProviderDiscovery.LocalAsync(client, default) is not [{ Name: "LM Studio" }])
            throw new Exception("An invalid or offline server must not hide another model server.");

        int previous = handler.Calls;
        foreach (var endpoint in new[] { "", "http://worker.example/v1/chat/completions", Endpoint + "?key=value",
            Endpoint + "#fragment", "https://worker.example/v1/models", "https://worker.example/other/v1/chat/completions" })
            await RejectAsync(() => ProviderDiscovery.AuditAsync(client, endpoint, Token, default));
        string? originalToken = Environment.GetEnvironmentVariable("CLICKY_GATEWAY_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("CLICKY_GATEWAY_TOKEN", Token);
            foreach (string? secret in new[] { null, "", "short", Token + "\r\nInjected: yes" })
                await RejectAsync(() => ProviderDiscovery.AuditAsync(client, Endpoint, secret, default));
        }
        finally { Environment.SetEnvironmentVariable("CLICKY_GATEWAY_TOKEN", originalToken); }
        var cancelled = new CancellationToken(true);
        try
        {
            await ProviderDiscovery.LocalAsync(client, cancelled);
            throw new Exception("Cancelled discovery continued.");
        }
        catch (OperationCanceledException) { }
        if (handler.Calls != previous) throw new Exception("An unconfigured or cancelled request reached the network.");

        Task<string[]> Audit() => ProviderDiscovery.AuditAsync(client, Endpoint, Token, default);
        if ((await Audit()) is not ["openai", "openrouter", "gemini"])
            throw new Exception("Incorrect list of configured providers.");
        foreach (string invalid in new[]
        {
            """{"providers":["arbitrary"]}""", """{"providers":[42]}""", """{"providers":{},"token":"private"}""",
            """{"providers":["openai"],"endpoint":"https://other.example"}""", "not json",
            new string(' ', 65536) + """{"providers":[]}"""
        })
        {
            handler.Body = invalid;
            await RejectAsync(Audit);
        }
        handler.Body = """{"providers":[]}""";
        if ((await Audit()).Length != 0) throw new Exception("A gateway with no configured providers should be empty.");
        foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Redirect, HttpStatusCode.ServiceUnavailable })
        {
            handler.Status = status;
            await RejectAsync(Audit);
        }
        Console.WriteLine("Provider discovery checks passed using an in-memory transport.");
    }

    private static void CheckEditor()
    {
        // Construct only the settings controls. No provider scan, disk write, or real user credentials.
        static Companion Panel(Preferences preferences) => new(preferences, new Shortcuts((_, _, _) => true, _ => { }, "", ""));
        static void Open(Companion panel) => panel.MoreUse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static void Select(Companion panel, string provider) =>
            panel.Providers.SelectedItem = panel.Providers.Items.OfType<ComboBoxItem>().Single(item => Equals(item.Tag, provider));
        using var fresh = Panel(new Preferences());
        Open(fresh);
        foreach (string provider in new[] { "openai", "gemini", "openrouter", "" })
        {
            Select(fresh, provider);
            string expected = provider is "openai" or "gemini" ? "auto-fast" : "";
            if (fresh.ModelName.Text != expected || (provider != "" &&
                !System.Windows.Automation.AutomationProperties.GetHelpText(fresh.ModelName).Contains("auto-fast")))
                throw new Exception("Unexpected automatic gateway model or missing opt-in guidance.");
        }
        var saved = new Preferences(Endpoint, "demo", Provider: "openai", EncryptedToken: Preferences.Protect(Token, Endpoint));
        using var gateway = Panel(saved);
        Open(gateway);
        Select(gateway, "gemini");
        Select(gateway, "openai");
        if (gateway.ModelName.Text != "demo") throw new Exception("Provider selection replaced an explicit model ID.");
        if (gateway.Credential.Password != Token) throw new Exception("Missing credential in the gateway editor.");
        gateway.Endpoint.Text = "https://other.example/v1/chat/completions";
        if (gateway.Credential.Password != "") throw new Exception("A credential moved with an endpoint edit.");
        Open(gateway);
        gateway.CodexAdvanced.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (gateway.Credential.Password != "") throw new Exception("Credential remained in a hidden field.");
        using var stale = Panel(saved with { EncryptedToken = "invalid" });
        Open(stale);
        if (!stale.Problem.Text.Contains("token again") || stale.Credential.Password != "")
            throw new Exception("A credential recovery message was hidden.");

        const string local = "http://127.0.0.1:11434/v1/chat/completions";
        var server = new LocalServer("Ollama", local, ["small", "large"]);
        using var editor = Panel(new Preferences(local, "large"));
        Open(editor);
        editor.Credential.Password = Token;
        editor.UpdateLocalServers([server]);
        if (editor.Credential.Password != Token || editor.ModelName.Text != "large")
            throw new Exception("Discovery overwrote a gateway edit.");
        Open(editor);
        if (editor.Endpoint.Text != local || editor.ModelName.Text != "large")
            throw new Exception("Missing saved gateway selection.");
        using var chooser = Panel(new Preferences(Client: "server", LocalEndpoint: local, LocalModel: "large"));
        chooser.UpdateLocalServers([server]);
        chooser.ServerUse.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!Equals(chooser.InstalledModels.SelectedItem, "large")) throw new Exception("Missing saved local selection.");
        chooser.InstalledModels.SelectedItem = "small";
        chooser.UpdateLocalServers([server]);
        if (!Equals(chooser.InstalledModels.SelectedItem, "small")) throw new Exception("Discovery replaced a model selection.");
        chooser.UpdateLocalServers([server with { Models = ["large"] }]);
        if (chooser.InstalledModels.SelectedItem != null) throw new Exception("Discovery silently switched the model.");
        chooser.InstalledModels.SelectedItem = "large";
        chooser.UpdateLocalServers([]);
        if (chooser.ServerAddress.Text != "http://127.0.0.1:11434" || chooser.CustomServer.Visibility != Visibility.Visible)
            throw new Exception("Losing a local server discarded its configuration.");
    }

    private static async Task CheckCustomAsync()
    {
        var handler = new FakeDiscovery();
        using var client = new HttpClient(handler);
        foreach (string input in new[]
        {
            "", "localhost:9999", "ftp://localhost", "http://localhost:0", "http://localhost:65536",
            "http://127.1", "http://127.0.0.2", "http://[::ffff:127.0.0.1]", "http://2130706433",
            "http://localhost.", "https://localhost.example", "http://192.168.1.10", "https://example.org/v1",
            "http://user@localhost", "http://localhost@other.example", "http://@127.0.0.1", "http://localhost/v1?",
            "http://localhost/v1?token=private", "http://localhost/#private", "http://localhost/other/../v1",
            "http://localhost/v1/models", "http://localhost/%76%31", @"http://localhost/v1\chat\completions",
            "http://localhost/v1\n"
        })
        {
            if (ProviderDiscovery.IsLocalEndpoint(input)) throw new Exception("Unexpected local endpoint accepted.");
            await RejectAsync(() => ProviderDiscovery.CheckLocalAsync(client, input, default));
        }
        if (ProviderDiscovery.IsLocalEndpoint(null) || ProviderDiscovery.IsLocalEndpoint("http://localhost/v1") ||
            ProviderDiscovery.IsLocalEndpoint("http://localhost:80/v1/chat/completions") ||
            ProviderDiscovery.IsLocalEndpoint("https://other.example/v1/chat/completions"))
            throw new Exception("A persisted local endpoint was not in canonical loopback form.");
        try
        {
            await ProviderDiscovery.CheckLocalAsync(client, "http://localhost", new CancellationToken(true));
            throw new Exception("Cancelled explicit model discovery continued.");
        }
        catch (OperationCanceledException) { }
        if (handler.Calls != 0) throw new Exception("Invalid or cancelled discovery made a request.");

        handler.Body = """
            {"data":[{"id":"org/model:latest"},{"id":"org/model:latest"},{"id":"invalid\nid"},{"id":"q4+2"}],
             "endpoint":"https://other.example/v1/chat/completions"}
            """;
        foreach (string host in new[] { "http://127.0.0.1:8080", "https://[::1]:8443", "http://localhost" })
        {
            handler.CustomModelsUrl = host + "/v1/models";
            foreach (string suffix in new[] { "", "/", "/v1", "/v1/", "/v1/chat/completions" })
            {
                int before = handler.Calls;
                var server = await ProviderDiscovery.CheckLocalAsync(client, host + suffix, default);
                if (handler.Calls != before + 1 || !ProviderDiscovery.IsLocalEndpoint(server.Endpoint) ||
                    server.Endpoint != host + "/v1/chat/completions" ||
                    !server.Models.SequenceEqual(["org/model:latest", "q4+2"]))
                    throw new Exception("Custom discovery changed the endpoint or accepted unsafe model IDs.");
            }
        }
        Task<LocalServer> Check() => ProviderDiscovery.CheckLocalAsync(client, "http://LOCALHOST/v1", default);
        handler.Body = """{"data":[]}""";
        if ((await Check()).Models.Length != 0) throw new Exception("An empty server invented models.");
        foreach (string body in new[] { "not json", """{"data":"private"}""", new string(' ', 65537) + """{"data":[]}""" })
        {
            handler.Body = body;
            await RejectAsync(Check);
        }
        handler.Body = """{"data":[]}""";
        foreach (var status in new[] { HttpStatusCode.Redirect, HttpStatusCode.Unauthorized })
        {
            handler.Status = status;
            await RejectAsync(Check);
        }
    }

    private static async Task RejectAsync(Func<Task> operation)
    {
        try
        {
            await operation();
            throw new Exception("Expected provider discovery to reject the request or reply.");
        }
        catch (InvalidOperationException error)
        {
            if (error.Message.Contains(Token) || error.Message.Contains("private"))
                throw new Exception("Discovery error exposed a token or server response.");
        }
    }

    private sealed class FakeDiscovery : HttpMessageHandler
    {
        public int Calls;
        public bool InvalidLocalReply;
        public string? CustomModelsUrl;
        public string Body = """{"providers":["openai","openrouter","gemini"]}""";
        public HttpStatusCode Status = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            if (message.Method != HttpMethod.Get || message.Content != null)
                throw new Exception("Discovery must send no chat or other request body.");
            string? endpoint = message.RequestUri?.AbsoluteUri;
            string? expected = endpoint == Endpoint ? "Bearer " + Token : null;
            if (message.Headers.Authorization?.ToString() != expected)
                throw new Exception("Discovery credential sent to the wrong destination.");
            string body = endpoint switch
            {
                Endpoint => Body,
                _ when CustomModelsUrl != null && endpoint == CustomModelsUrl => Body,
                "http://127.0.0.1:11434/v1/models" when InvalidLocalReply => "not json",
                "http://127.0.0.1:11434/v1/models" =>
                    """
                    {"data":[{"id":"vendor/one:latest"},{"id":"vendor/one:latest"},{"id":"two-2.0@q4"},
                        {"id":"new\nline"},{"id":"two words"},{"id":42},null,{}],"endpoint":"https://other.example"}
                    """,
                "http://127.0.0.1:1234/v1/models" => """{"data":[]}""",
                _ => throw new Exception("Unexpected provider discovery endpoint.")
            };
            return Task.FromResult(new HttpResponseMessage(Status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
