using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class BundledVoiceChecks
{
    private sealed class Server : HttpMessageHandler
    {
        public int Requests;
        public Func<HttpContent> Respond = () => throw new Exception("Offline speech attempted a download.");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = Respond() });
        }
    }

    private sealed class CancelDuringRead(CancellationTokenSource stop) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            stop.Cancel();
            token.ThrowIfCancellationRequested();
            throw new Exception("Whisper ignored cancellation during a read.");
        }
    }

    internal static async Task RunAsync()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "windows", "Clicky", "Clicky.csproj")))
            root = root.Parent;
        if (root == null) throw new Exception("Run speech checks from a Clicky build directory.");
        var folder = Directory.CreateDirectory(Path.Combine(root.FullName, ".tmp", "tester-voice", Guid.NewGuid().ToString("N")));
        byte[] good = "valid"u8.ToArray(), bad = "wrong"u8.ToArray();
        var model = new WhisperVoice.Model("Turbo", "test.bin", good.Length, Convert.ToHexString(SHA256.HashData(good)))
        {
            Bundled = Path.Combine(folder.FullName, "bundled.bin"),
            Downloaded = Path.Combine(folder.FullName, "downloaded.bin")
        };
        var server = new Server();
        using var client = new HttpClient(server);
        Task Install(CancellationToken token = default) =>
            WhisperVoice.InstallAsync(model, client, new Progress<string>(), token);
        try
        {
            File.WriteAllBytes(model.Bundled, good);
            if (!model.Present) throw new Exception("Installer model wasn’t detected.");
            await Install();
            if (File.Exists(model.Downloaded)) throw new Exception("Duplicated a bundled model.");
            File.WriteAllBytes(model.Downloaded, good);
            using (var both = model.OpenVerified(default))
                if (both?.Name != model.Bundled) throw new Exception("The installer model should take priority.");
            File.WriteAllBytes(model.Bundled, bad);
            try
            {
                await WhisperVoice.InstallAsync(model with { Downloaded = model.Bundled }, client, new Progress<string>(), default);
                throw new Exception("Repair attempted to replace the bundled file.");
            }
            catch (IOException error) when (error.Message.Contains("Reinstall Glide")) { }
            using (var bundle = model.OpenVerified(default, bundledOnly: true))
                if (bundle != null) throw new Exception("A local download masked installer corruption.");
            await Install();
            using (var fallback = model.OpenVerified(default))
                if (fallback?.Name != model.Downloaded || server.Requests != 0)
                    throw new Exception("A valid local model couldn’t recover offline.");

            File.WriteAllBytes(model.Downloaded, bad);
            server.Respond = () => new ByteArrayContent(bad);
            try { await Install(); throw new Exception("Accepted a bad download."); }
            catch (InvalidDataException) { }
            server.Respond = () => throw new HttpRequestException("Offline");
            try { await Install(); throw new Exception("Failed download appeared successful."); }
            catch (IOException error) when (error.InnerException is HttpRequestException) { }
            using var stop = new CancellationTokenSource();
            // Set the expected length so cancellation exercises the body read after headers.
            server.Respond = () =>
            {
                var stream = new CancelDuringRead(stop);
                stream.SetLength(good.Length);
                return new StreamContent(stream);
            };
            try { await Install(stop.Token); throw new Exception("A cancelled download was published."); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            if (!File.ReadAllBytes(model.Downloaded).AsSpan().SequenceEqual(bad) ||
                Directory.GetFiles(folder.FullName, "*.part", SearchOption.AllDirectories).Length != 0)
                throw new Exception("A failed installation changed a model or left a partial download.");
            server.Respond = () => new ByteArrayContent(good);
            await Install();
            if (!File.ReadAllBytes(model.Downloaded).AsSpan().SequenceEqual(good) ||
                !File.ReadAllBytes(model.Bundled).AsSpan().SequenceEqual(bad))
                throw new Exception("Repair must replace only the per-user copy.");
        }
        finally
        {
            File.Delete(model.Bundled);
            File.Delete(model.Downloaded);
            string temporary = Path.Combine(folder.FullName, ".tmp");
            if (Directory.Exists(Path.Combine(temporary, "install"))) Directory.Delete(Path.Combine(temporary, "install"));
            if (Directory.Exists(temporary)) Directory.Delete(temporary);
            folder.Delete();
        }
        Console.WriteLine("Offline bundled speech, fallback, cancellation and per-user repair passed.");
    }
}
