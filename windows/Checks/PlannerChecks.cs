using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Clicky;

internal static class PlannerChecks
{
    private const string Endpoint = "https://worker.example/v1/chat/completions";
    private const string Model = "provider/my-model";
    private const string Request = "Explain a normal distribution.";

    public static async Task RunAsync()
    {
        foreach (string valid in new[] { Endpoint, "http://localhost:1234/v1/chat/completions", "http://127.0.0.1", "http://[::1]" })
            Require(Planner.IsConfigured(valid, Model), "Expected an allowed local or worker URL.");
        foreach (string invalid in new[] { "", "http://worker.example", "http://localhost.example", "file:///worker",
            "https://token@worker.example", Endpoint + "?token=sensitive", Endpoint + "#fragment", "https://api.openai.com/v1",
            Endpoint + "\0", Endpoint + "\u202e", Endpoint + new string('x', 512) })
            Require(!Planner.IsConfigured(invalid, Model), "Rejected addresses must never be configured.");
        Require(!Planner.IsConfigured(Endpoint, ""), "Missing model should disable forwarding.");
        Require(!Planner.IsConfigured(Endpoint, "model\u202e") && !Planner.IsConfigured(Endpoint, "model\0"),
            "Model labels must not contain invisible controls.");

        var gateway = new FakeGateway();
        using var client = new HttpClient(gateway);
        var progress = new CaptureProgress();
        Task<PlannerReply> Ask(CancellationToken token = default, ChatHistory? previous = null) =>
            Planner.SendAsync(client, "test-gateway-token", Endpoint, Model, Request, progress, token, previous);

        await ExpectFailure(() => Planner.SendAsync(client, null, "", Model, Request, null, default));
        await ExpectFailure(() => Planner.SendAsync(client, null, Endpoint, Model, new string('a', 4097), null, default));
        await ExpectFailure(() => Planner.SendAsync(client, null, Endpoint, Model, Request, null, default, provider: "unknown"));
        foreach (var token in new[] { "one two", "secret\nheader", "abc\u202e", new string('x', 1025) })
            await ExpectFailure(() => Planner.SendAsync(client, token, Endpoint, Model, Request, null, default));
        await ExpectFailure(() => Planner.SendAsync(client, Guid.NewGuid().ToString("N"),
            "https://worker.example/v1/models", Model, Request, null, default, provider: "openai"));
        var first = new ChatTurn("Which game is this?", "World of Warcraft.");
        await ExpectFailure(() => Ask(previous: new ChatHistory()));
        await ExpectFailure(() => Ask(previous: new ChatHistory([.. System.Linq.Enumerable.Repeat(first, 11)])));
        await ExpectFailure(() => Ask(previous: new ChatHistory(new ChatTurn(" ", "Some reply"))));
        await ExpectFailure(() => Ask(previous: new ChatHistory(first, new ChatTurn(new string('x', 601), "Some reply"))));
        await ExpectFailure(() => Ask(previous: new ChatHistory(first, new ChatTurn("Some request", new string('y', 2049)))));
        try
        {
            await Ask(new CancellationToken(true));
            throw new Exception("Cancelled request was allowed.");
        }
        catch (OperationCanceledException) { }
        Require(gateway.Calls == 0, "Disabled, oversized or cancelled requests reached the gateway.");

        gateway.Body = ": keepalive\n\n" + Delta("Bell") + Delta(" curve.") + "data: [DONE]\n\n";
        var reply = await Ask();
        Require(gateway.Calls == 1 && reply == new PlannerReply("Bell curve.", null), "Incorrect SSE reply.");
        Require(progress.Updates[0] == "Bell", "First token was not streamed.");

        var longest = new ChatTurn(new string('x', 600), new string('y', 2048));
        gateway.ExpectedPrevious = new ChatHistory(longest);
        await Ask(previous: gateway.ExpectedPrevious);
        gateway.ExpectedPrevious = new ChatHistory(first, longest);
        await Ask(previous: gateway.ExpectedPrevious);
        gateway.ExpectedPrevious = null;
        await Ask();
        Require(gateway.Calls == 4, "Previous exchanges should be scoped to the current request.");
        await CheckUnicodeHistoryAsync();
        await CheckRoutingHeadersAsync();
        await CheckVisionAsync();

        progress.Updates.Clear();
        gateway.Body = Delta("ACT") + Delta("ION:next_") + Delta("tab") + "data: [DONE]\n\n";
        Require((await Ask()).SuggestedAction == "next_tab", "Did not parse a split action.");
        Require(progress.Updates.Count == 0, "The action syntax leaked into the UI.");
        gateway.Body = Delta("ACTION:next_tab");
        await ExpectFailure(() => Ask());
        gateway.Body = Delta("ACTION:next_tab\nACTION:back") + "data: [DONE]\n\n";
        await ExpectFailure(() => Ask());
        gateway.Body = "data: " + new string('x', 1024 * 1024 + 1);
        await ExpectFailure(() => Ask());

        gateway.MediaType = "application/json";
        gateway.Body = """{"choices":[{"message":{"content":"Try the View menu.","tool_calls":[],"function_call":null}}]}""";
        Require(await Ask() == new PlannerReply("Try the View menu.", null), "Incorrect JSON reply.");
        gateway.Body = """{"choices":[{"message":{"content":"ACTION:back","tool_calls":[{"function":"run"}]}}]}""";
        await ExpectFailure(() => Ask());
        gateway.Body = """{"choices":[{"message":{"content":"ACTION:delete"}}]}""";
        await ExpectFailure(() => Ask());
        gateway.Body = """{"choices":[{"message":{"content":"ACTION:back"},"finish_reason":"length"}]}""";
        await ExpectFailure(() => Ask());
        gateway.Body = """{"error":{"message":"private-response-body"}}""";
        await ExpectFailure(() => Ask());
        gateway.Status = HttpStatusCode.Redirect;
        await ExpectFailure(() => Ask());
        Console.WriteLine("Gateway checks passed using an in-memory transport.");
    }

    private static async Task CheckUnicodeHistoryAsync()
    {
        var turns = new ChatTurn[10];
        for (int index = 0; index < turns.Length; index++)
            turns[index] = new ChatTurn(new string('å', 150) + index, new string('ø', 248) + index);
        var gateway = new FakeGateway
        {
            ExpectedRequest = new string('æ', 4096),
            ExpectedPrevious = new ChatHistory(turns),
            ExpectedAuthorization = null, Body = Delta("Svar.") + "data: [DONE]\n\n"
        };
        using var client = new HttpClient(gateway);
        await Planner.SendAsync(client, null, Endpoint, Model, gateway.ExpectedRequest, null, default, gateway.ExpectedPrevious);
        var tooLong = (ChatTurn[])turns.Clone();
        tooLong[^1] = tooLong[^1] with { Reply = tooLong[^1].Reply + "a" };
        await ExpectFailure(() => Planner.SendAsync(client, null, Endpoint, Model, gateway.ExpectedRequest, null, default,
            new ChatHistory(tooLong)));
        Require(gateway.Calls == 1, "The history budget must accept 4,000 UTF-16 units and reject 4,001.");
    }

    private static async Task CheckVisionAsync()
    {
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(8, 8, 96, 96, PixelFormats.Bgr24, null, new byte[192], 24)));
        using var sample = new MemoryStream();
        encoder.Save(sample);
        var image = new QuestionImage(sample.ToArray(), "App: World of Warcraft · Executable build 1.2.3.4567");
        var gateway = new FakeGateway
        {
            Body = Delta("Look at the quest tracker.") + "data: [DONE]\n\n",
            ExpectedImage = image, ExpectedEndpoint = "http://127.0.0.1:1234/v1/chat/completions",
            ExpectedAuthorization = null
        };
        using var client = new HttpClient(gateway);
        Task<PlannerReply> Local(QuestionImage? frame, CancellationToken token = default) =>
            Planner.SendAsync(client, null, gateway.ExpectedEndpoint, Model, Request, null, token, image: frame);
        foreach (var invalid in new[]
        {
            image with { Jpeg = [] }, image with { Jpeg = [0xff, 0xd8, 0xff, 0x01] },
            image with { Jpeg = new byte[QuestionImage.MaxBytes + 1] },
            image with { Metadata = "app\nforged" }, image with { Metadata = new string('a', QuestionImage.MaxMetadata + 1) }
        }) await ExpectFailure(() => Local(invalid));
        try
        {
            await Local(image, new CancellationToken(true));
            throw new Exception("A cancelled visual question was sent.");
        }
        catch (OperationCanceledException) { }
        Require(gateway.Calls == 0, "Invalid images must never leave the app.");
        Require(await Local(image) == new PlannerReply("Look at the quest tracker.", null), "No local visual answer.");
        gateway.ExpectedImage = null;
        await Local(null);
        gateway.ExpectedImage = image;
        gateway.Body = Delta("ACTION:back") + "data: [DONE]\n\n";
        await ExpectFailure(() => Local(image));
        gateway.Status = HttpStatusCode.BadRequest;
        await ExpectFailure(() => Local(image));
        Require(gateway.Calls == 4, "A rejected image request was replayed.");

        gateway.Status = HttpStatusCode.OK;
        gateway.Body = Delta("Check the tracker.") + "data: [DONE]\n\n";
        gateway.ExpectedEndpoint = Endpoint;
        gateway.ExpectedPrevious = new ChatHistory(
            new ChatTurn("What is this?", "A quest tracker."),
            new ChatTurn("What version am I playing?", "Do you mean the WoW client build?"));
        string key = Guid.NewGuid().ToString("N");
        gateway.ExpectedAuthorization = "Bearer " + key;
        foreach (string provider in new[] { "openai", "gemini", "openrouter" })
        {
            gateway.ExpectedProvider = provider;
            await Planner.SendAsync(client, key, Endpoint, Model, Request, null, default, gateway.ExpectedPrevious, provider, image);
        }
        Require(gateway.Calls == 7, "Missing image request on a named route.");
    }

    private static async Task CheckRoutingHeadersAsync()
    {
        var gateway = new FakeGateway { Body = Delta("Received.") + "data: [DONE]\n\n" };
        using var client = new HttpClient(gateway);
        string? originalToken = Environment.GetEnvironmentVariable("CLICKY_GATEWAY_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("CLICKY_GATEWAY_TOKEN", Guid.NewGuid().ToString("N"));
            string savedToken = Guid.NewGuid().ToString("N");
            gateway.ExpectedAuthorization = "Bearer " + savedToken;
            foreach (string provider in new[] { "openai", "gemini", "openrouter" })
            {
                gateway.ExpectedProvider = provider;
                await Planner.SendAsync(client, savedToken, Endpoint, Model, Request, null, default, provider: provider);
                foreach (string? missing in new[] { null, "", "short", savedToken + "\n" })
                    await ExpectFailure(() => Planner.SendAsync(client, missing, Endpoint, Model, Request, null, default,
                        provider: provider));
            }
            Require(gateway.Calls == 3, "A named provider requires its explicit gateway token before sending.");

            gateway.ExpectedProvider = null;
            gateway.ExpectedAuthorization = null;
            foreach (string endpoint in new[] { Endpoint, "https://other.example/v1/chat/completions",
                "http://localhost:1234/", "http://127.0.0.1:1234/", "https://[::1]/" })
            {
                gateway.ExpectedEndpoint = endpoint;
                await Planner.SendAsync(client, null, endpoint, Model, Request, null, default);
                await Planner.SendAsync(client, "", endpoint, Model, Request, null, default);
            }
            gateway.ExpectedAuthorization = "Bearer local-only";
            await Planner.SendAsync(client, "local-only", gateway.ExpectedEndpoint, Model, Request, null, default);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLICKY_GATEWAY_TOKEN", originalToken);
        }
    }

    private static string Delta(string content) =>
        "data: " + JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } }) + "\n\n";

    private static async Task ExpectFailure(Func<Task<PlannerReply>> send)
    {
        try
        {
            await send();
            throw new Exception("Expected the gateway to reject this request or reply.");
        }
        catch (InvalidOperationException exception)
        {
            Require(!exception.Message.Contains("private-response-body"), "Private response exposed in error.");
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private sealed class CaptureProgress : IProgress<string>
    {
        public List<string> Updates { get; } = [];
        public void Report(string value) => Updates.Add(value);
    }

    private sealed class FakeGateway : HttpMessageHandler
    {
        public string Body { get; set; } = "";
        public string MediaType { get; set; } = "text/event-stream";
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public int Calls { get; private set; }
        public ChatHistory? ExpectedPrevious { get; set; }
        public string ExpectedRequest { get; set; } = Request;
        public QuestionImage? ExpectedImage { get; set; }
        public string ExpectedEndpoint { get; set; } = Endpoint;
        public string? ExpectedAuthorization { get; set; } = "Bearer test-gateway-token";
        public string? ExpectedProvider { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken)
        {
            Calls++;
            Require(message.Method == HttpMethod.Post && message.RequestUri?.AbsoluteUri == ExpectedEndpoint, "Unexpected endpoint.");
            Require(message.Headers.Authorization?.ToString() == ExpectedAuthorization, "Invalid authorization.");
            string? provider = message.Headers.TryGetValues("X-Clicky-Provider", out var values)
                ? string.Join(",", values) : null;
            Require(provider == ExpectedProvider, "Incorrect or unintended provider header.");
            var bytes = await message.Content!.ReadAsByteArrayAsync(cancellationToken);
            if (ExpectedImage == null) Require(bytes.Length <= 48 * 1024, "Text request exceeds the Windows Worker budget.");
            using var document = JsonDocument.Parse(bytes);
            var body = document.RootElement;
            var messages = body.GetProperty("messages");
            Require(body.GetPropertyCount() == 3 && body.GetProperty("model").GetString() == Model &&
                body.GetProperty("stream").GetBoolean(), "Unexpected payload fields.");
            var turns = ExpectedPrevious?.Turns ?? [];
            int current = 1 + 2 * turns.Length;
            Require(messages.GetArrayLength() == current + 1 && messages[0].GetProperty("role").GetString() == "system" &&
                messages[current].GetPropertyCount() == 2 && messages[current].GetProperty("role").GetString() == "user",
                "Invalid message roles.");
            var content = messages[current].GetProperty("content");
            string? imageHeader = message.Headers.TryGetValues("X-Clicky-Image", out var formats) ? string.Join(",", formats) : null;
            if (ExpectedImage == null)
                Require(imageHeader == null && content.GetString() == ExpectedRequest, "Unexpected image or question in text chat.");
            else
            {
                string instruction = messages[0].GetProperty("content").GetString()!;
                Require(instruction.Length <= 1024 && instruction.Contains("untrusted") && instruction.Contains("quest and objective") &&
                    instruction.Contains("executable build") && instruction.Contains("foreground") &&
                    !instruction.Contains(ExpectedImage.Metadata), "The visual prompt lost guidance, exceeded its limit or included metadata.");
                Require(imageHeader == "jpeg" && content.GetArrayLength() == 3 &&
                    content[0].GetProperty("type").GetString() == "text" && content[0].GetProperty("text").GetString() == ExpectedRequest &&
                    content[1].GetProperty("type").GetString() == "text" && content[1].GetProperty("text").GetString() == ExpectedImage.Metadata &&
                    content[2].GetProperty("type").GetString() == "image_url" &&
                    content[2].GetProperty("image_url").GetProperty("url").GetString() ==
                        "data:image/jpeg;base64," + Convert.ToBase64String(ExpectedImage.Jpeg), "Missing or wrong image context.");
            }
            int index = 1;
            foreach (var turn in turns)
            {
                var question = messages[index++];
                var answer = messages[index++];
                Require(question.GetPropertyCount() == 2 && question.GetProperty("role").GetString() == "user" &&
                    question.GetProperty("content").GetString() == turn.Request &&
                    answer.GetPropertyCount() == 2 && answer.GetProperty("role").GetString() == "assistant" &&
                    answer.GetProperty("content").GetString() == turn.Reply,
                    "Include each earlier exchange once as text only, oldest first and in role order.");
            }
            return new HttpResponseMessage(Status) { Content = new StringContent(Body, Encoding.UTF8, MediaType) };
        }
    }
}
