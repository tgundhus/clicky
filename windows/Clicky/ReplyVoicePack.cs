using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Clicky;

internal static class ReplyVoicePack
{
    private const string Revision = "614fc090ceb399b07c52e6c9e4c8cc6523a44b9f";
    private const string Source = "https://huggingface.co/rhasspy/piper-voices/resolve/" + Revision;
    private const string Norwegian = "no_NO-talesyntese-medium.onnx";
    private const string English = "en_GB-alba-medium.onnx";
    private const string NorwegianSource = Source + "/no/no_NO/talesyntese/medium/";
    private const string EnglishSource = Source + "/en/en_GB/alba/medium/";
    private const string TreeDigest = "65AB98CBF967AE30096A5522153869F398C51FF211E03DDC23DCAAFD3B28A7AF";

    private sealed record Download(string Name, string Url, int Bytes, string Digest);
    private static readonly Download Runtime = new("piper.zip",
        "https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_windows_amd64.zip",
        22_477_236, "F3C58906402B24F3A96D92145F58ACBA6D86C9B5DB896D207F78DC80811EFCEA");
    private static readonly Download[] Files =
    [
        new(Norwegian, NorwegianSource + Norwegian, 63_221_984,
            "F5F33D4E2A67CBEF7CC5BAB6D4B773A815E6A5CB02438509EA9B7493696F539F"),
        new(Norwegian + ".json", NorwegianSource + Norwegian + ".json", 6_256,
            "373BCAB7364E99F8AB9D4FFC79DFB7599171000E62C010D4354A3268BD2D404C"),
        new("talesyntese-MODEL_CARD.txt", NorwegianSource + "MODEL_CARD", 453,
            "D728ECEA4943D315EE7E4CD5DE00F425A40B79C691E01F72062F4C9EBAAA8BB6"),
        new(English, EnglishSource + English, 63_221_984,
            "1F9DA809B6DA1EF4190BB5DD6CCE4F4AF803274539E9CF9E0693085150BAC3D7"),
        new(English + ".json", EnglishSource + English + ".json", 6_295,
            "ED4B1F015A8AAE5EB26D4BDEED7B712C660F5698A0DD954AA6DF9C8BE60B900B"),
        new("alba-MODEL_CARD.txt", EnglishSource + "MODEL_CARD", 501,
            "0190E1016A03C46C23F8E920F395A83FC82705ED1B49BA1DED185D7D8357DD6A"),
        new("eSpeak-NG-COPYING.txt",
            "https://raw.githubusercontent.com/rhasspy/espeak-ng/0f65aa301e0d6bae5e172cc74197d32a6182200f/COPYING",
            35_147, "8CEB4B9EE5ADEDDE47B31E975C1D90C73AD27B6B165A1DCD80C7C545EB65B903")
    ];

    private static readonly SemaphoreSlim Installation = new(1);
    private static readonly string Bundled = Path.Combine(AppContext.BaseDirectory, "models", "replies", "v1");
    internal static string DirectoryPath => Directory.Exists(Bundled) ? Bundled :
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Clicky", "models", "replies", "v1");

    internal static string EnginePath(string directory) => Path.Combine(directory, "espeak-ng.dll");
    internal static string ModelPath(string directory, string language) => Path.Combine(directory, language switch
    {
        "no" => Norwegian,
        "en" => English,
        _ => throw new ArgumentOutOfRangeException(nameof(language))
    });

    // Settings may check this on the UI thread. Only OpenVerifiedAsync authorizes playback.
    internal static bool Installed
    {
        get
        {
            string directory = DirectoryPath;
            return new FileInfo(EnginePath(directory)) is { Exists: true, Length: 380_928 } &&
                File.Exists(Path.Combine(directory, "espeak-ng-data", "phondata")) &&
                File.Exists(Path.Combine(directory, "NOTICE.txt")) &&
                Files.All(file => new FileInfo(Path.Combine(directory, file.Name)) is { Exists: true } info &&
                    info.Length == file.Bytes);
        }
    }

    internal static async Task VerifyAsync(string directory, CancellationToken token)
    {
        using var verified = await OpenVerifiedAsync(directory, token).ConfigureAwait(false);
    }

    internal static Task<IDisposable> OpenVerifiedAsync(string directory, CancellationToken token) =>
        Task.Run<IDisposable>(() =>
        {
            var lease = new Lease();
            try
            {
                lease.OpenDirectoryPath(directory);
                lease.VerifyTree(directory, token);
                return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }, token);

    // Keep the verified handles alive until the isolated speech process exits. Open directories
    // from the volume down so an ancestor cannot be swapped for a junction during verification.
    internal sealed class Lease(Func<InvalidDataException>? failure = null) : IDisposable
    {
        private readonly List<SafeFileHandle> handles = [];
        private InvalidDataException InvalidPack() => failure?.Invoke() ?? ReplyVoicePack.InvalidPack();

        internal void OpenDirectoryPath(string path, bool create = false)
        {
            if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
                path.AsSpan(2).Contains(':') || Path.GetFullPath(path) != path ||
                new DriveInfo(path[..3]).DriveType != DriveType.Fixed) throw InvalidPack();

            string current = path[..3];
            foreach (string part in path[3..].Split('\\'))
            {
                if (part.Length == 0 || part[^1] is ' ' or '.') throw InvalidPack();
                current = Path.Combine(current, part);
                if (create && !Directory.Exists(current)) Directory.CreateDirectory(current);
                Open(current, directory: true);
            }
        }

        internal SafeFileHandle Open(string path, bool directory)
        {
            const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
            var handle = CreateFileW(path, directory ? 1u : 0x80000000u,
                directory ? FileShare.ReadWrite : FileShare.Read, 0, FileMode.Open,
                openReparsePoint | (directory ? backupSemantics : 0), 0);
            handles.Add(handle);
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
                (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                info.Attributes.HasFlag(FileAttributes.Directory) != directory ||
                (!directory && info.Links != 1)) throw InvalidPack();
            return handle;
        }

        internal void VerifyTree(string directory, CancellationToken token,
            int entryCount = 401, int totalBytes = 144_867_245, string digestPin = TreeDigest)
        {
            long bytes = 0;
            var entries = new SortedDictionary<string, SafeFileHandle?>(StringComparer.Ordinal);
            void Collect(string folder, int depth)
            {
                if (depth > 3) throw InvalidPack();
                foreach (var item in new DirectoryInfo(folder).EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if (entries.Count >= entryCount || item.Name[^1] is ' ' or '.') throw InvalidPack();
                    string name = Path.GetRelativePath(directory, item.FullName).Replace('\\', '/');
                    var handle = Open(item.FullName, item is DirectoryInfo);
                    if (item is DirectoryInfo)
                    {
                        entries.Add(name, null);
                        Collect(item.FullName, depth + 1);
                    }
                    else
                    {
                        long length = RandomAccess.GetLength(handle);
                        if (length <= 0 || length > totalBytes - bytes) throw InvalidPack();
                        bytes += length;
                        entries.Add(name, handle);
                    }
                }
            }
            Collect(directory, 0);
            if (bytes != totalBytes || entries.Count != entryCount) throw InvalidPack();

            // Hash ordinal path + NUL + uppercase SHA-256 (or "/" for directories) + LF.
            // The pin covers even hidden entries and extra DLLs, independent of archive timestamps.
            using var tree = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var file = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[131072];
            foreach (var (name, handle) in entries)
            {
                string digest = "/";
                if (handle != null)
                {
                    long offset = 0;
                    int count;
                    while ((count = RandomAccess.Read(handle, buffer, offset)) != 0)
                    {
                        token.ThrowIfCancellationRequested();
                        file.AppendData(buffer, 0, count);
                        offset += count;
                    }
                    digest = Convert.ToHexString(file.GetHashAndReset());
                }
                tree.AppendData(Encoding.UTF8.GetBytes($"{name}\0{digest}\n"));
            }
            if (Convert.ToHexString(tree.GetHashAndReset()) != digestPin) throw InvalidPack();
            token.ThrowIfCancellationRequested();
        }

        public void Dispose()
        {
            for (int index = handles.Count - 1; index >= 0; index--) handles[index].Dispose();
            handles.Clear();
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct FileInformation
    {
        [FieldOffset(0)] internal FileAttributes Attributes;
        [FieldOffset(40)] internal uint Links;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, nint security,
        FileMode mode, uint flags, nint template);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);

    internal static Task InstallAsync(IProgress<string> progress, CancellationToken token) => Task.Run(async () =>
    {
        await Installation.WaitAsync(token);
        try
        {
            using var client = new HttpClient(new HttpClientHandler { UseCookies = false, MaxAutomaticRedirections = 5 });
            await InstallIntoAsync(DirectoryPath, client, progress, token);
        }
        finally { Installation.Release(); }
    }, token);

    internal static async Task InstallIntoAsync(string destination, HttpClient client,
        IProgress<string> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string parent = Path.GetDirectoryName(destination)!;
        using var ancestors = new Lease();
        ancestors.OpenDirectoryPath(parent, create: true);
        bool repair = Directory.Exists(destination);
        if (repair)
        {
            try
            {
                await VerifyAsync(destination, token);
                progress.Report("Already installed");
                return;
            }
            catch (InvalidDataException error)
            {
                if (destination == Bundled)
                    throw new IOException("Reinstall Glide to repair its bundled reply voices.", error);
                // The previous directory stays in place until the new copy verifies in full.
                using var existing = new Lease();
                existing.Open(destination, directory: true);
            }
        }
        if (destination == Bundled) throw new IOException("Reinstall Glide to repair its bundled reply voices.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        string stage = Path.Combine(parent, ".install-" + Guid.NewGuid().ToString("N"));
        var temporary = Directory.CreateDirectory(stage);
        bool published = false;
        try
        {
            progress.Report("Downloading reply voices");
            using (var writing = new Lease())
            {
                writing.Open(stage, directory: true);
                int received = 0;
                foreach (var file in Files.Prepend(Runtime))
                {
                    await DownloadAsync(client, stage, file, received, progress, timeout.Token);
                    received += file.Bytes;
                }
                await using var notice = new FileStream(Path.Combine(stage, "NOTICE.txt"), FileMode.CreateNew);
                await notice.WriteAsync(Encoding.UTF8.GetBytes(Notice.ReplaceLineEndings("\n")), timeout.Token);
            }

            progress.Report("Checking reply voices");
            await VerifyAsync(stage, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            string backup = destination + ".previous-" + Guid.NewGuid().ToString("N");
            if (repair) Directory.Move(destination, backup);
            try { Directory.Move(stage, destination); }
            catch
            {
                if (repair) Directory.Move(backup, destination);
                throw;
            }
            published = true;
            progress.Report("Installed");
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new IOException("The reply voice download timed out. Please try again.", error);
        }
        catch (Exception error) when (error is HttpRequestException or HttpIOException)
        {
            token.ThrowIfCancellationRequested();
            throw new IOException("Couldn’t download reply voices. Check your connection and try again.", error);
        }
        finally
        {
            if (!published)
            {
                temporary.Refresh();
                if (temporary.Exists && !temporary.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    temporary.Delete(recursive: true);
            }
        }
    }

    private static async Task DownloadAsync(HttpClient client, string stage, Download file, int received,
        IProgress<string> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var response = await client.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length != file.Bytes) throw InvalidPack();
        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var output = new FileStream(Path.Combine(stage, file.Name), FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 131072, FileOptions.Asynchronous | (file == Runtime ? FileOptions.DeleteOnClose : 0));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        byte[] buffer = new byte[131072];
        int total = Files.Sum(entry => entry.Bytes) + Runtime.Bytes;
        int previous = (int)(received * 100L / total);
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(45));
            int count = await input.ReadAsync(buffer, idle.Token);
            if (count == 0) break;
            if (output.Position + count > file.Bytes) throw InvalidPack();
            hash.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), token);
            int percent = (int)((received + output.Position) * 100 / total);
            if (percent != previous) progress.Report($"Reply voices · {percent}%");
            previous = percent;
        }
        if (output.Position != file.Bytes || Convert.ToHexString(hash.GetHashAndReset()) != file.Digest)
            throw InvalidPack();
        if (file != Runtime) return;

        // Read the pinned archive on the same locked handle. Only eSpeak and its data are needed.
        output.Position = 0;
        using var archive = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true);
        using var folders = new Lease();
        var created = new HashSet<string>(StringComparer.Ordinal) { stage };
        void CreateFolder(string path)
        {
            if (!created.Add(path)) return;
            CreateFolder(Path.GetDirectoryName(path)!);
            Directory.CreateDirectory(path);
            folders.Open(path, directory: true);
        }
        foreach (var entry in archive.Entries)
        {
            if (entry.Name.Length == 0 || (entry.FullName != "piper/espeak-ng.dll" &&
                !entry.FullName.StartsWith("piper/espeak-ng-data/", StringComparison.Ordinal))) continue;
            string path = Path.GetFullPath(entry.FullName["piper/".Length..], stage);
            if (!path.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw InvalidPack();
            CreateFolder(Path.GetDirectoryName(path)!);
            await entry.ExtractToFileAsync(path, overwrite: false, token);
        }
    }

    private static InvalidDataException InvalidPack() =>
        new("Reply voice verification failed. Download the voices again in Settings.");

    private const string Notice = """
        Glide local reply voices

        eSpeak NG library and pronunciation data (GPL-3.0-or-later)
        https://github.com/rhasspy/piper/releases/tag/2023.11.14-2
        https://github.com/rhasspy/espeak-ng/tree/0f65aa301e0d6bae5e172cc74197d32a6182200f
        See eSpeak-NG-COPYING.txt.

        Piper voice models and configurations (unmodified)
        https://huggingface.co/rhasspy/piper-voices/tree/614fc090ceb399b07c52e6c9e4c8cc6523a44b9f
        See talesyntese-MODEL_CARD.txt and alba-MODEL_CARD.txt.

        Norwegian Talesyntese
        National Library of Norway, NST text-to-speech corpus (CC0)
        https://www.nb.no/sprakbanken/en/resource-catalogue/oai-nb-no-sbr-15/
        Fine-tuned from rdh (CC0)
        https://github.com/r-dh/dutch-vl-tts

        English Alba
        Cassia Valentini-Botinhao and Junichi Yamagishi, University of Edinburgh (2019)
        Alba speech corpus (CC BY 4.0)
        https://doi.org/10.7488/ds/2506
        Fine-tuned from Hi-Fi Multi-Speaker English TTS Dataset, reader 92, Cori Samuel
        E. Bakhturina, V. Lavrukhin, B. Ginsburg and Y. Zhang, NVIDIA (2021, CC BY 4.0)
        https://www.openslr.org/109/
        https://creativecommons.org/licenses/by/4.0/
        """;
}
