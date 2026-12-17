using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class ReplyVoicePackChecks
{
    private sealed class Server : HttpMessageHandler
    {
        internal Func<HttpContent> Response = () => throw new Exception("Unexpected voice download.");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri?.Scheme != "https" || request.Method != HttpMethod.Get ||
                request.Content != null || request.Headers.Authorization != null)
                throw new Exception("Unexpected reply voice request.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = Response() });
        }
    }

    private sealed class CancelOnProgress(CancellationTokenSource stop) : IProgress<string>
    {
        public void Report(string value)
        {
            if (value.Contains('%')) stop.Cancel();
        }
    }

    private static async Task RejectAsync(Func<Task> action)
    {
        try { await action(); }
        catch (InvalidDataException) { return; }
        throw new Exception("Reply voices accepted modified or unexpected content.");
    }

    internal static async Task RunAsync()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "windows", "Clicky", "Clicky.csproj")))
            root = root.Parent;
        if (root == null) throw new Exception("Run reply voice checks from a Clicky build directory.");

        string folder = Path.Combine(root.FullName, ".tmp", "glide-voice", "pack", Guid.NewGuid().ToString("N"));
        string destination = Directory.CreateDirectory(Path.Combine(folder, "v1")).FullName;
        string existing = ReplyVoicePack.ModelPath(destination, "no");
        var server = new Server();
        using var client = new HttpClient(server);
        Task Install() => ReplyVoicePack.InstallIntoAsync(destination, client, new Progress<string>(), default);
        try
        {
            if (Path.GetFileName(existing) != "no_NO-talesyntese-medium.onnx" ||
                Path.GetFileName(ReplyVoicePack.ModelPath(destination, "en")) != "en_GB-alba-medium.onnx" ||
                Path.GetFileName(ReplyVoicePack.EnginePath(destination)) != "espeak-ng.dll")
                throw new Exception("Unexpected voice pack paths.");
            try
            {
                ReplyVoicePack.ModelPath(destination, "../other");
                throw new Exception("Accepted an unknown voice.");
            }
            catch (ArgumentOutOfRangeException) { }

            File.WriteAllText(existing, "previous copy");
            await RejectAsync(() => ReplyVoicePack.VerifyAsync(destination, default));
            server.Response = () => new ByteArrayContent([1, 2, 3]);
            await RejectAsync(Install);
            // An exact length alone must never authorize ZIP extraction.
            byte[] corrupt = new byte[22_477_236];
            server.Response = () => new ByteArrayContent(corrupt);
            await RejectAsync(Install);
            using var stop = new CancellationTokenSource();
            try
            {
                await ReplyVoicePack.InstallIntoAsync(destination, client, new CancelOnProgress(stop), stop.Token);
                throw new Exception("The voice installer ignored cancellation.");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            if (File.ReadAllText(existing) != "previous copy" || Directory.GetDirectories(folder).Length != 1 ||
                Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Length != 1)
                throw new Exception("An incomplete download altered the existing voices or left partial files.");

            // A test bundle enables full integrity checks offline. Never touch the user's installed voices.
            string bundled = Path.Combine(AppContext.BaseDirectory, "models", "replies", "v1");
            if (Directory.Exists(bundled)) await CheckCopyAsync(bundled, Path.Combine(folder, "copy"));
        }
        finally
        {
            var temporary = new DirectoryInfo(folder);
            if (temporary.Exists && temporary.LinkTarget == null) temporary.Delete(recursive: true);
        }
        Console.WriteLine("Offline reply voice integrity and installation checks passed.");
    }

    private static async Task CheckCopyAsync(string source, string copy)
    {
        using var bundle = await ReplyVoicePack.OpenVerifiedAsync(source, default);
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(copy, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        using var client = new HttpClient(new Server());
        await ReplyVoicePack.InstallIntoAsync(copy, client, new Progress<string>(), default);
        string engine = ReplyVoicePack.EnginePath(copy);
        using (var lease = await ReplyVoicePack.OpenVerifiedAsync(copy, default))
        {
            try
            {
                using var write = File.OpenWrite(engine);
                throw new Exception("The verified engine was left writable.");
            }
            catch (IOException error) when ((error.HResult & 0xffff) == 32) { }
        }

        Task Verify() => ReplyVoicePack.VerifyAsync(copy, default);
        string unexpected = Path.Combine(copy, "version.dll");
        File.WriteAllText(unexpected, "unexpected");
        File.SetAttributes(unexpected, FileAttributes.Hidden);
        await RejectAsync(Verify);
        File.Delete(unexpected);
        foreach (string file in new[] { engine, ReplyVoicePack.ModelPath(copy, "no") + ".json",
            ReplyVoicePack.ModelPath(copy, "en"), Path.Combine(copy, "espeak-ng-data", "phondata") })
        {
            using (var output = File.Open(file, FileMode.Open, FileAccess.ReadWrite))
            {
                int first = output.ReadByte();
                output.Position = 0;
                output.WriteByte((byte)(first ^ 1));
            }
            await RejectAsync(Verify);
            File.Copy(Path.Combine(source, Path.GetRelativePath(copy, file)), file, overwrite: true);
        }
        await Verify();
    }
}
