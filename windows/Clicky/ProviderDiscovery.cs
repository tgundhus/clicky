using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal sealed record LocalServer(string Name, string Endpoint, string[] Models);

internal static class ProviderDiscovery
{
    // Validate the original spelling before Uri normalizes compact IPs, escaped paths or dot segments.
    private static readonly Regex LocalAddress = new(
        @"\A(?i:https?://(?:127\.0\.0\.1|\[::1\]|localhost))(?::[0-9]{1,5})?(?:/|/v1(?:/|/chat/completions)?)?\z",
        RegexOptions.CultureInvariant);

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        MaxResponseHeadersLength = 16,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    });

    public static Task<LocalServer[]> LocalAsync(CancellationToken token = default) => LocalAsync(Client, token);

    internal static async Task<LocalServer[]> LocalAsync(HttpClient client, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Never probe the LAN, send credentials, or use a server-supplied endpoint.
        var servers = await Task.WhenAll(
            ProbeAsync("Ollama", "http://127.0.0.1:11434/v1/"),
            ProbeAsync("LM Studio", "http://127.0.0.1:1234/v1/")).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return servers.OfType<LocalServer>().ToArray();

        async Task<LocalServer?> ProbeAsync(string name, string root)
        {
            try { return await ReadModelsAsync(client, name, root, 1000, token).ConfigureAwait(false); }
            catch (InvalidOperationException) { return null; } // Offline or not a model server.
        }
    }

    private static string? LocalRoot(string? input)
    {
        if (string.IsNullOrEmpty(input) || !LocalAddress.IsMatch(input) ||
            !Uri.TryCreate(input, UriKind.Absolute, out var address) || address.Port == 0)
            return null;
        return address.GetLeftPart(UriPartial.Authority) + "/v1/";
    }

    internal static bool IsLocalEndpoint(string? endpoint) =>
        LocalRoot(endpoint) is string root && endpoint == root + "chat/completions";

    internal static Task<LocalServer> CheckLocalAsync(string input, CancellationToken token) =>
        CheckLocalAsync(Client, input, token);

    internal static async Task<LocalServer> CheckLocalAsync(HttpClient client, string input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string root = LocalRoot(input) ??
            throw new InvalidOperationException("Use a localhost address such as http://127.0.0.1:8080/v1.");
        try { return await ReadModelsAsync(client, "Local server", root, 3500, token).ConfigureAwait(false); }
        catch (InvalidOperationException)
        {
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Couldn’t list models. Check that the server offers /v1/models without a token.");
        }
    }

    private static async Task<LocalServer> ReadModelsAsync(HttpClient client, string name, string root,
        int timeoutMilliseconds, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, root + "models");
        using var result = await ReadAsync(client, request, timeoutMilliseconds, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (result.RootElement.ValueKind != JsonValueKind.Object ||
            !result.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Invalid model list.");

        var models = data.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
            .Select(item => item.GetProperty("id").GetString()!)
            .Where(id => id.Length is > 0 and <= 128 &&
                id.All(character => char.IsAsciiLetterOrDigit(character) || "-_.:/@+".Contains(character)))
            .Distinct(StringComparer.Ordinal).Take(100).ToArray();
        return new LocalServer(name, root + "chat/completions", models);
    }

    public static Task<string[]> AuditAsync(string endpoint, string? gatewayToken, CancellationToken token = default) =>
        AuditAsync(Client, endpoint, gatewayToken, token);

    internal static async Task<string[]> AuditAsync(HttpClient client, string endpoint, string? gatewayToken,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Planner.IsWorker(endpoint))
            throw new InvalidOperationException("Use your Clicky gateway URL ending in /v1/chat/completions.");
        if (!Planner.IsGatewayToken(gatewayToken))
            throw new InvalidOperationException("Enter your gateway token to check the providers.");

        // Send the token only to the exact endpoint selected by the user. No vendor requests.
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gatewayToken);
        using var result = await ReadAsync(client, request, 3500, token).ConfigureAwait(false);
        var root = result.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.GetPropertyCount() != 1 ||
            !root.TryGetProperty("providers", out var providers) || providers.ValueKind != JsonValueKind.Array ||
            providers.GetArrayLength() > 3 ||
            providers.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String ||
                item.GetString() is not ("openai" or "gemini" or "openrouter")))
            throw new InvalidOperationException("Update your Clicky gateway to check the providers.");

        return providers.EnumerateArray().Select(item => item.GetString()!).Distinct().ToArray();
    }

    private static async Task<JsonDocument> ReadAsync(HttpClient client, HttpRequestMessage request,
        int timeoutMilliseconds, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeoutMilliseconds);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                deadline.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new InvalidOperationException("The gateway rejected the token.");
            if (response.StatusCode != HttpStatusCode.OK ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Check the gateway URL and make sure it supports provider discovery.");
            await response.Content.LoadIntoBufferAsync(65536, deadline.Token).ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false);
            return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("The gateway didn’t respond in time.");
        }
        catch (Exception error) when (error is JsonException or HttpRequestException or IOException)
        {
            throw new InvalidOperationException("Couldn’t read the gateway’s provider list.");
        }
    }
}
