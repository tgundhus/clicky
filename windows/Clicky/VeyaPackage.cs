using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class VeyaPackage
{
    internal const string Name = "veya-english-int8.zip";
    internal const string UrlVariable = "CLICKY_VEYA_DOWNLOAD_URL";
    private const int MaxArchiveBytes = 605_000_000;

    // Pin the actual English INT8 files. ZIP compression varies across packaging hosts.
    private static readonly (string Name, int Bytes, string Digest)[] Files =
    [
        ("model.onnx", 4_156_055, "4E1C800655A07EED0A7C651297F240911530F8B24C1FC3DAD57F37F2A726D5B4"),
        ("model.onnx.data", 595_172_352, "627E84B68CA65A3108F63BAB52E0C8C0164E3DC275A68378FAA08992B1678A32"),
        ("tokenizer/tokenizer.json", 3_583_228, "6C8AAA9A542084F2457EAB775D4EEB51F92A70C0FD9DE28D5EDB0DDEC3C08D30"),
        ("rl_agent_config.json", 745, "AE287B56BBCF5F8C4F4541AE9DFD00C914C4C48B940B8398C3058AF37BA92BBD")
    ];

    internal static Uri? DownloadSource(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 ? uri : null;

    // Check the in-place installer payload before native ONNX code opens it.
    internal static void VerifyFolder(string directory)
    {
        foreach (var file in Files)
        {
            using var input = File.OpenRead(Path.Combine(directory, file.Name));
            if (input.Length != file.Bytes || Convert.ToHexString(SHA256.HashData(input)) != file.Digest)
                throw new InvalidDataException("The included Veya model changed. Run Glide Setup again.");
        }
    }

    internal static void VerifyArchive(ZipArchive zip)
    {
        if (zip.Entries.Count != Files.Length) throw InvalidPackage();
        foreach (var file in Files)
        {
            var entry = zip.GetEntry(file.Name);
            if (entry?.Length != file.Bytes) throw InvalidPackage();
            using var input = entry.Open();
            if (Convert.ToHexString(SHA256.HashData(input)) != file.Digest) throw InvalidPackage();
        }
    }

    internal static async Task DownloadAsync(Uri url, string stage, IProgress<string> progress, CancellationToken token)
    {
        progress.Report("Downloading Veya");
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            long? size = response.Content.Headers.ContentLength;
            if (size is > MaxArchiveBytes or 0)
                throw new InvalidDataException("Unexpected size for the Veya download.");
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
            await using var output = new FileStream(Path.Combine(stage, Name), FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 131072, FileOptions.Asynchronous);
            await CopyAsync(input, output, MaxArchiveBytes, null, "Downloading Veya", size, progress, timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("The Veya download timed out. Please retry.");
        }
    }

    internal static async Task ExtractAsync(Stream archive, string prepared, IProgress<string> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (archive.Length > MaxArchiveBytes) throw InvalidPackage();
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        if (zip.Entries.Count != Files.Length || Files.Any(file => zip.GetEntry(file.Name)?.Length != file.Bytes))
            throw InvalidPackage();

        // Never use an archive-supplied path or extract an extra entry.
        foreach (var file in Files)
        {
            string target = Path.Combine(prepared, file.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var input = zip.GetEntry(file.Name)!.Open();
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 131072, FileOptions.Asynchronous);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await CopyAsync(input, output, file.Bytes, hash, "Installing Veya", file.Bytes, progress, token);
            if (output.Position != file.Bytes || Convert.ToHexString(hash.GetHashAndReset()) != file.Digest)
                throw InvalidPackage();
        }
    }

    private static async Task CopyAsync(Stream input, Stream output, long limit, IncrementalHash? hash,
        string label, long? total, IProgress<string> progress, CancellationToken token)
    {
        byte[] buffer = new byte[131072];
        int last = 0;
        int received;
        while ((received = await input.ReadAsync(buffer, token)) > 0)
        {
            if (output.Position + received > limit) throw InvalidPackage();
            hash?.AppendData(buffer, 0, received);
            await output.WriteAsync(buffer.AsMemory(0, received), token);
            int mb = (int)(output.Position / 1_000_000);
            if (mb >= last + 5)
            {
                last = mb;
                progress.Report(total.HasValue ? $"{label} · {mb} of {total / 1_000_000} MB" : $"{label} · {mb} MB");
            }
        }
    }

    private static InvalidDataException InvalidPackage() =>
        new("Veya package failed verification. Get a fresh copy of " + Name + ".");
}
