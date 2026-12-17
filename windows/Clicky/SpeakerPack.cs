using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using NAudio.Wave;

namespace Clicky;

// Speaker numbers belong to one recording. This model never enrolls a voice.
internal sealed record SpeakerTurn(TimeSpan Start, TimeSpan End, int Speaker);

internal static class SpeakerPack
{
    private const string Release = "nemo-speech-0.3.1-windows-x86_64-cpu";
    private const string Model = "diar_streaming_sortformer_4spk-v2.q8_0.gguf";
    private const string Repository = "https://huggingface.co/nvidia/diar_streaming_sortformer_4spk-v2/";
    private const string Revision = "5240a64075176943f677d30fa2171c780229f341/";
    private const string Digest = "43E0E4D9066EF11EDE478F0A5D8225378F0C31D35FE729DBA8D5785277226B75";
    private const string Attribution = """
        NVIDIA Streaming Sortformer 4-speaker v2 (unmodified Q8_0 GGUF)
        https://huggingface.co/nvidia/diar_streaming_sortformer_4spk-v2/tree/5240a64075176943f677d30fa2171c780229f341
        Creative Commons Attribution 4.0 International
        https://creativecommons.org/licenses/by/4.0/
        See CC-BY-4.0.txt and NVIDIA-model-card.md.

        NVIDIA NeMo-Speech.cpp 0.3.1 for Windows x64 CPU
        https://github.com/NVIDIA/NeMo-Speech.cpp/releases/tag/v0.3.1
        See nemo-speech-LICENSE, nemo-speech-NOTICE and third-party notices.
        """;
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "Clicky", "models", "speakers", "sortformer-v2");
    private static readonly SemaphoreSlim Installation = new(1);
    private sealed record Download(string Name, string Url, int Size, string Digest);
    private static readonly Download[] Downloads =
    [
        new("runtime.zip", "https://github.com/NVIDIA/NeMo-Speech.cpp/releases/download/v0.3.1/" + Release + ".zip",
            8_704_456, "18B422ADC6866FCC0778C6505A5EA0BD5D4E10E4916CDE6B8687B63AC25AE3C8"),
        new("CC-BY-4.0.txt", "https://creativecommons.org/licenses/by/4.0/legalcode.txt",
            18_657, "9BA9550AD48438D0836DDAB3DA480B3B69FFA0AAC7B7878B5A0039E7AB429411"),
        new("NVIDIA-model-card.md", Repository + "raw/" + Revision + "README.md",
            27_294, "ECA3DC8D004A33EA8A48C781CEAE02454E87F69AE27B90146D0225D4408A5418"),
        new(Model, Repository + "resolve/" + Revision + Model,
            147_075_776, "0679CFEB1CE356D0DEA9470B31274F4BFC7EB927497D82005483770666DA998A")
    ];

    // Cheap settings probe only. Each inference holds a verified lease over the entire pack.
    private static volatile bool needsRepair;
    internal static bool NeedsRepair => needsRepair;
    internal static bool Installed => !needsRepair && File.Exists(Path.Combine(Folder, "nemo-speech.exe")) &&
        new FileInfo(Path.Combine(Folder, Model)) is { Exists: true, Length: 147_075_776 };

    private static InvalidDataException InvalidPack() => new("Repair Meeting Assistant in Settings → Downloads.");

    private static ReplyVoicePack.Lease Verify(string directory, CancellationToken token)
    {
        var lease = new ReplyVoicePack.Lease(InvalidPack);
        try
        {
            lease.OpenDirectoryPath(directory);
            lease.VerifyTree(directory, token, 36, 173_967_299, Digest);
            return lease;
        }
        catch
        {
            lease.Dispose();
            if (directory == Folder && !token.IsCancellationRequested) needsRepair = true;
            throw;
        }
    }

    internal static Task InstallAsync(IProgress<string> progress, CancellationToken token) => Task.Run(async () =>
    {
        await Installation.WaitAsync(token);
        try
        {
            using var client = new HttpClient(new HttpClientHandler { UseCookies = false, MaxAutomaticRedirections = 5 });
            await InstallIntoAsync(Folder, client, progress, token);
            needsRepair = false;
        }
        catch (HttpRequestException error)
        {
            token.ThrowIfCancellationRequested();
            throw new IOException("Couldn’t download Meeting Assistant. Check your connection.", error);
        }
        finally { Installation.Release(); }
    }, token);

    internal static async Task InstallIntoAsync(string directory, HttpClient client,
        IProgress<string> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string parent = Path.GetDirectoryName(directory)!;
        using var ancestors = new ReplyVoicePack.Lease(InvalidPack);
        ancestors.OpenDirectoryPath(parent, create: true);
        bool repair = Directory.Exists(directory);
        if (repair)
        {
            try
            {
                using var verified = Verify(directory, token);
                progress.Report("Already installed");
                return;
            }
            catch (InvalidDataException)
            {
                using var existing = new ReplyVoicePack.Lease(InvalidPack);
                existing.Open(directory, directory: true);
            }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        var stage = Directory.CreateDirectory(Path.Combine(parent, ".install-" + Guid.NewGuid().ToString("N")));
        bool published = false;
        try
        {
            using (var writing = new ReplyVoicePack.Lease(InvalidPack))
            {
                writing.Open(stage.FullName, directory: true);
                progress.Report("Downloading Meeting Assistant");
                foreach (var file in Downloads)
                    await DownloadAsync(client, stage.FullName, file, progress, timeout.Token);
                await using var notice = new FileStream(Path.Combine(stage.FullName, "ATTRIBUTION.txt"), FileMode.CreateNew);
                await notice.WriteAsync(Encoding.UTF8.GetBytes(Attribution.ReplaceLineEndings("\n")), timeout.Token);
            }
            progress.Report("Checking Meeting Assistant");
            using (Verify(stage.FullName, timeout.Token)) { }
            timeout.Token.ThrowIfCancellationRequested();
            string backup = directory + ".previous-" + Guid.NewGuid().ToString("N");
            if (repair) Directory.Move(directory, backup);
            try { Directory.Move(stage.FullName, directory); }
            catch
            {
                if (repair) Directory.Move(backup, directory);
                throw;
            }
            published = true;
            progress.Report("Installed");
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new IOException("Meeting Assistant download timed out.", error);
        }
        finally
        {
            if (!published)
            {
                stage.Refresh();
                if (stage.Exists && !stage.Attributes.HasFlag(FileAttributes.ReparsePoint)) stage.Delete(recursive: true);
            }
        }
    }

    private static async Task DownloadAsync(HttpClient client, string directory, Download file,
        IProgress<string> progress, CancellationToken token)
    {
        using var response = await client.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long size && size != file.Size) throw InvalidPack();
        await using var input = await response.Content.ReadAsStreamAsync(token);
        bool runtime = file == Downloads[0];
        await using var output = new FileStream(Path.Combine(directory, file.Name), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 131072, FileOptions.Asynchronous | (runtime ? FileOptions.DeleteOnClose : 0));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        byte[] buffer = new byte[131072];
        int previous = -1;
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(45));
            int count = await input.ReadAsync(buffer, idle.Token);
            if (count == 0) break;
            if (output.Position + count > file.Size) throw InvalidPack();
            hash.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), token);
            int percent = (int)(output.Position * 100 / file.Size);
            if (file.Name == Model && previous != percent) progress.Report($"Meeting Assistant · {percent}%");
            previous = percent;
        }
        if (output.Position != file.Size || Convert.ToHexString(hash.GetHashAndReset()) != file.Digest) throw InvalidPack();
        if (!runtime) return;

        // Unpack the verified archive on the same locked handle, into one flat folder.
        output.Position = 0;
        using var archive = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true);
        const string bin = Release + "/bin/", notices = Release + "/share/licenses/";
        foreach (var entry in archive.Entries)
        {
            string name;
            if (entry.FullName.StartsWith(bin, StringComparison.Ordinal)) name = entry.Name;
            else if (entry.FullName.StartsWith(notices, StringComparison.Ordinal))
                name = entry.FullName[notices.Length..].Replace('/', '-');
            else continue;
            if (name is "" or "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw InvalidPack();
            await entry.ExtractToFileAsync(Path.Combine(directory, name), overwrite: false, token);
        }
    }

    internal static Task<SpeakerTurn[]> AnalyzeAsync(string wavPath, CancellationToken token) =>
        AnalyzeAsync(Folder, wavPath, token);

    internal static Task<SpeakerTurn[]> AnalyzeAsync(string directory, string wavPath, CancellationToken token) =>
        Task.Run(async () =>
        {
            using var pack = Verify(directory, token);
            string input = Path.GetFullPath(wavPath);
            using var path = new ReplyVoicePack.Lease(InvalidPack);
            path.OpenDirectoryPath(Path.GetDirectoryName(input)!);
            path.Open(input, directory: false);
            using var wave = new WaveFileReader(input);
            if (wave.WaveFormat is not { SampleRate: 16000, Channels: 1, BitsPerSample: 16, Encoding: WaveFormatEncoding.Pcm } ||
                wave.Length % 2 != 0 || wave.Length > 8L * 3600 * 32000) throw new InvalidDataException("Unsupported meeting audio.");
            if (wave.Length == 0) return Array.Empty<SpeakerTurn>();
            var info = new ProcessStartInfo(Path.Combine(directory, "nemo-speech.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            info.Environment.Clear();
            info.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            info.Environment["PATH"] = Environment.SystemDirectory;
            // An absolute GGUF path bypasses model discovery/download. The V2 offline preset chunks long calls
            // while preserving speaker identity. The similarly named --offline only handles short clips.
            foreach (string arg in new[] { "diarize", input, "--model", Path.Combine(directory, Model), "--device", "cpu",
                "--preset", "offline", "--onset", "0.45", "--offset", "0.35", "--format", "rttm", "--recording-id", "call" })
                info.ArgumentList.Add(arg);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            // Allow slower CPUs several times the measured ~0.12 seconds per second of audio.
            timeout.CancelAfter(TimeSpan.FromSeconds(60 + wave.TotalTime.TotalSeconds / 2));
            timeout.Token.ThrowIfCancellationRequested();
            using var job = CreateJobObjectW(0, null);
            using var child = Process.Start(info) ?? throw new IOException("Couldn’t start speaker recognition.");
            try
            {
                // One CPU worker. Bound its memory and stop it even on an unexpected parent exit.
                const uint killOnClose = 0x2000, processMemory = 0x100;
                const int extendedLimitInformation = 9;
                // Reserve room for float samples and intermediate features even for long calls.
                var limits = new Limits { Flags = killOnClose | processMemory, ProcessMemory = Math.Max(4UL << 30, (1UL << 30) + 8 * (ulong)wave.Length) };
                if (job.IsInvalid || !SetInformationJobObject(job, extendedLimitInformation, in limits, (uint)Marshal.SizeOf<Limits>()) ||
                    (!AssignProcessToJobObject(job, child.Handle) && !child.HasExited))
                    throw new IOException("Couldn’t limit the speaker process.");
                var errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
                var turns = await ReadTurnsAsync(child.StandardOutput, wave.TotalTime, timeout.Token);
                await child.WaitForExitAsync(timeout.Token);
                await errors;
                if (child.ExitCode != 0) throw new IOException("Speaker recognition failed.");
                return turns;
            }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested)
            {
                throw new IOException("Speaker recognition timed out.", error);
            }
            finally
            {
                try { if (!child.HasExited) child.Kill(); }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }, token);

    internal static async Task<SpeakerTurn[]> ReadTurnsAsync(TextReader reader, TimeSpan duration, CancellationToken token)
    {
        var turns = new List<SpeakerTurn>();
        while (await reader.ReadLineAsync(token) is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (line.Length > 160 || turns.Count >= 150_000) throw new InvalidDataException();
            string[] words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words is not ["SPEAKER", "call", "1", var from, var length, "<NA>", "<NA>", var label, "<NA>", "<NA>"] ||
                label.Length != 9 || !label.StartsWith("speaker_", StringComparison.Ordinal) || label[8] is < '1' or > '4' ||
                !double.TryParse(from, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double start) ||
                !double.TryParse(length, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double seconds) ||
                !double.IsFinite(start + seconds) || start >= duration.TotalSeconds || seconds <= 0 ||
                start + seconds > duration.TotalSeconds + 0.5) throw new InvalidDataException("Invalid speaker timeline.");
            turns.Add(new SpeakerTurn(TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(Math.Min(duration.TotalSeconds,
                start + seconds)), label[8] - '0'));
        }
        turns.Sort((a, b) => a.Start.CompareTo(b.Start));
        return turns.ToArray();
    }

    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION, Windows x64.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct Limits
    {
        [FieldOffset(16)] internal uint Flags;
        [FieldOffset(112)] internal ulong ProcessMemory;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, in Limits limits, uint size);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, nint process);
}
