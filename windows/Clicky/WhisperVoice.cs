using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace Clicky;

internal sealed class WhisperVoice : IDisposable
{
    private const string Revision = "5359861c739e955e79d9a303bcbc70fb988958b1";
    internal sealed record Model(string Name, string FileName, int Bytes, string Digest)
    {
        internal string Bundled { get; init; } = Path.Combine(AppContext.BaseDirectory, "models", FileName);
        internal string Downloaded { get; init; } = Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "Clicky", "models", FileName);
        internal int DownloadMB => (Bytes + 999999) / 1000000;
        internal bool Present => HasSize(Bundled) || HasSize(Downloaded);
        private bool HasSize(string path) => new FileInfo(path) is { Exists: true } file && file.Length == Bytes;

        // The installer owns its copy. Never move or repair it in place. A verified
        // per-user download still works if the bundled copy is missing or damaged.
        internal FileStream? OpenVerified(CancellationToken token, bool bundledOnly = false) =>
            Verify(Bundled, token) ?? (bundledOnly ? null : Verify(Downloaded, token));

        private FileStream? Verify(string path, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            FileStream? file = null;
            try
            {
                if (!HasSize(path)) return null;
                file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, FileOptions.SequentialScan);
                if (file.Length != Bytes) return null;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[131072];
                int count;
                while ((count = file.Read(buffer)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, count);
                }
                if (Convert.ToHexString(hash.GetHashAndReset()) != Digest) return null;
                var verified = file;
                file = null;
                return verified;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
            finally { file?.Dispose(); }
        }
    }

    private static readonly Model Small = new("Whisper Small", "ggml-small-q8_0.bin", 264464607,
        "49C8FB02B65E6049D5FA6C04F81F53B867B5EC9540406812C643F177317F779F");
    private static readonly Model Turbo = new("Whisper Large v3 Turbo", "ggml-large-v3-turbo-q8_0.bin", 874188075,
        "317EB69C11673C9DE1E1F0D459B253999804EC71AC4C23C17ECF5FBE24E259A1");

    internal static int DownloadSizeMB => Small.DownloadMB;
    internal static int TurboDownloadSizeMB => Turbo.DownloadMB;
    internal static bool Installed => Small.Present;
    internal static bool TurboInstalled => Turbo.Present;
    internal static Task<bool> VerifyBundledTurboAsync(CancellationToken token = default) => Task.Run(() =>
    {
        using var file = Turbo.OpenVerified(token, bundledOnly: true);
        return file != null;
    }, token);
    internal bool IsTurbo { get; }
    internal bool UsesCpu => !accelerated;
    internal WhisperProcessorBuilder CreateBuilder() => factory.CreateBuilder();

    private readonly WhisperFactory factory;
    private readonly bool accelerated;

    public WhisperVoice(bool turbo = false)
    {
        IsTurbo = turbo;
        Model model = turbo ? Turbo : Small;
        // Verify before native parsing. The same read handle prevents replacement during startup.
        if (!model.Present) throw new FileNotFoundException($"Download {model.Name} in Settings.");
        if (!Avx2.IsSupported || !Fma.IsSupported || (X86Base.CpuId(1, 0).Ecx & (1 << 29)) == 0)
            throw new PlatformNotSupportedException("Whisper requires AVX2, FMA and F16C. Try Vosk in Downloads.");
        using var file = model.OpenVerified(default)
            ?? throw new InvalidDataException("The Whisper model changed. Download it again in Settings.");
        bool cpuOnly = Environment.GetEnvironmentVariable("CLICKY_WHISPER_CPU_ONLY") == "1";
        RuntimeOptions.RuntimeLibraryOrder = cpuOnly ? [RuntimeLibrary.Cpu] : [RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu];
        try
        {
            factory = Load(file.Name, !cpuOnly);
            accelerated = !cpuOnly && RuntimeOptions.LoadedLibrary == RuntimeLibrary.Vulkan;
        }
        catch (Exception error) when (!cpuOnly && RuntimeOptions.LoadedLibrary == RuntimeLibrary.Vulkan &&
            error is WhisperModelLoadException or WhisperProcessingException or InvalidOperationException)
        {
            // The native library is fixed for this process. Its Vulkan build also
            // ships a CPU backend, selectable for a fresh model context.
            factory = Load(file.Name, false);
            accelerated = false;
        }
    }

    private static WhisperFactory Load(string path, bool useGpu)
    {
        var loaded = WhisperFactory.FromPath(path, new WhisperFactoryOptions
            { UseGpu = useGpu, UseFlashAttention = true, DelayInitialization = false });
        try
        {
            var builder = loaded.CreateBuilder();
            if (useGpu && RuntimeOptions.LoadedLibrary == RuntimeLibrary.Vulkan)
            {
                // Compile GPU shaders during background warmup, before the first real press.
                using var warmup = builder.WithLanguage("en").WithNoContext()
                    .WithTemperatureInc(0).WithThreads(4).Build();
                warmup.Process(new float[16000]);
            }
            return loaded;
        }
        catch
        {
            loaded.Dispose();
            throw;
        }
    }

    internal static Task InstallAsync(IProgress<string> progress, CancellationToken token, bool turbo = false) => Task.Run(async () =>
    {
        using var client = new HttpClient(new HttpClientHandler { UseCookies = false, MaxAutomaticRedirections = 5 });
        await InstallAsync(turbo ? Turbo : Small, client, progress, token);
    }, token);

    internal static async Task InstallAsync(Model model, HttpClient client, IProgress<string> progress,
        CancellationToken token)
    {
        using (var current = model.OpenVerified(token))
            if (current != null) return;
        if (File.Exists(model.Bundled) && Path.GetFullPath(model.Bundled).Equals(
                Path.GetFullPath(model.Downloaded), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Reinstall Glide to repair its bundled Whisper model.");
        // Stage on the same volume as the per-user destination for an atomic replacement.
        string folder = Path.GetDirectoryName(model.Downloaded)!;
        string stage = Directory.CreateDirectory(Path.Combine(folder, ".tmp", "install")).FullName;
        string temporary = Path.Combine(stage, Guid.NewGuid().ToString("N") + ".part");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(30));
        try
        {
            progress.Report($"Downloading {model.Name}");
            using var response = await client.GetAsync(
                $"https://huggingface.co/ggerganov/whisper.cpp/resolve/{Revision}/{model.FileName}",
                HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != model.Bytes)
                throw new InvalidDataException("Unexpected Whisper download size. Please try again.");
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 65536, FileOptions.Asynchronous))
                await CopyVerifiedAsync(model, input, output, progress, timeout.Token);

            timeout.Token.ThrowIfCancellationRequested();
            File.Move(temporary, model.Downloaded, overwrite: true);
            progress.Report("Installed");
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new IOException("The Whisper download timed out. Check your connection and try again.", error);
        }
        catch (Exception error) when (error is HttpRequestException or HttpIOException)
        {
            token.ThrowIfCancellationRequested();
            throw new IOException("Couldn’t download Whisper. Check your connection and try again.", error);
        }
        finally { File.Delete(temporary); }
    }

    internal static Task CopyVerifiedAsync(Stream input, Stream output, IProgress<string> progress,
        CancellationToken token, bool turbo = false) =>
        CopyVerifiedAsync(turbo ? Turbo : Small, input, output, progress, token);

    private static async Task CopyVerifiedAsync(Model model, Stream input, Stream output, IProgress<string> progress,
        CancellationToken token)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        int bytes = 0, lastPercent = -1;
        while (true)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(45));
            int count = await input.ReadAsync(buffer, idle.Token);
            if (count == 0) break;
            bytes += count;
            if (bytes > model.Bytes) throw new InvalidDataException("Unexpected Whisper download size.");
            hash.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), token);
            int percent = (int)((long)bytes * 100 / model.Bytes);
            if (percent != lastPercent) progress.Report($"{model.Name} · {percent}%");
            lastPercent = percent;
        }
        if (bytes != model.Bytes || Convert.ToHexString(hash.GetHashAndReset()) != model.Digest)
            throw new InvalidDataException("Whisper download failed verification. Please try again.");
    }

    internal static string? LanguageFor(string mode, string? detected = null) => mode switch
    {
        "no" or "turbo-no" => "no",
        "en" or "turbo-en" => "en",
        "auto" or "turbo-auto" when detected is { Length: 2 or 3 } && detected.All(char.IsAsciiLetter)
            => detected.ToLowerInvariant(),
        _ => null
    };

    internal async Task<(string Text, string? Language)> TranscribeAsync(ReadOnlyMemory<byte> audio, string mode, string hint,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        float[] samples = ConvertSpeech(audio.Span);
        if (samples.Length == 0) return ("", null);

        var builder = CreateBuilder().WithThreads(Math.Min(accelerated ? 4 : 8, Environment.ProcessorCount))
            .WithNoContext().WithTemperature(0).WithTemperatureInc(0).WithProbabilities();
        // CPU encoder steps cover 20 ms. Leave 0.5 s of margin and at least 5.12 s of
        // context for short commands. The GPU can use the full 30 s window cheaply.
        string? forcedLanguage = LanguageFor(mode);
        // Language detection needs the full encoder window. Cropping it can drop an entire sentence.
        if (!accelerated && forcedLanguage != null) builder.WithAudioContextSize(Math.Clamp((samples.Length + 15999) / 320, 256, 1500));
        if (forcedLanguage == null) builder.WithLanguageDetection();
        else builder.WithLanguage(forcedLanguage);

        // Optional spelling hints expire with this press. Avoid treating an echoed list as speech.
        string prefix = forcedLanguage == "no" ? "Ordliste. " : "Vocabulary. ";
        if (hint.Length is > 0 and <= 200 && hint.All(character =>
            char.IsLetterOrDigit(character) || character is ' ' or ',' or '-' or '.' or '\''))
            builder.WithPrompt(prefix + hint.TrimEnd('.') + ".");
        else hint = "";

        await using var processor = builder.Build();
        var text = new StringBuilder();
        string? language = null;
        await foreach (var segment in processor.ProcessAsync(samples, token))
        {
            // Reject the entire utterance on a weak segment. Dropping a word such as
            // “don't” from a longer request could reverse the meaning of a command.
            if (!(segment.NoSpeechProbability < 0.6f && segment.Probability >= 0.35f)) return ("", null);
            string phrase = segment.Text.Trim();
            if (phrase.StartsWith('[') || phrase.StartsWith('(') || phrase.StartsWith('♪') || phrase.StartsWith('♫'))
                return ("", null);
            if (phrase.Length == 0) continue;
            // Use the language already returned by the decoder. Mixed or missing metadata is inconclusive.
            string? segmentLanguage = LanguageFor(mode, segment.Language);
            if (text.Length == 0) language = segmentLanguage;
            else if (language != segmentLanguage) language = null;
            if (text.Length > 0) text.Append(' ');
            text.Append(phrase);
            if (text.Length > WorkflowPlan.MaxLength) return ("", null);
        }
        token.ThrowIfCancellationRequested();
        string result = text.ToString().Trim();
        // Language detection can produce loops even when token scores are high.
        if (Regex.IsMatch(result, @"(.{1,40})\1{5,}")) return ("", null);
        if (hint.Length > 0 && (result.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || string.Equals(result.TrimEnd('.'), hint.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)))
            return ("", null);
        return (result, language);
    }

    internal static float[] ConvertSpeech(ReadOnlySpan<byte> audio)
    {
        // Silent presses, isolated pops and constant static can produce plausible
        // words. Check for at least 100 ms of signal with varying frame energy.
        var pcm = MemoryMarshal.Cast<byte, short>(audio);
        const int frameSize = 320;
        int activeFrames = 0;
        long peakEnergy = 0, totalEnergy = 0;
        for (int offset = 0; offset + frameSize <= pcm.Length; offset += frameSize)
        {
            long energy = 0;
            foreach (short sample in pcm.Slice(offset, frameSize)) energy += sample * sample;
            if (energy <= 24 * 24 * frameSize) continue;
            activeFrames++;
            peakEnergy = Math.Max(peakEnergy, energy);
            totalEnergy += energy;
        }
        if (activeFrames < 5 || peakEnergy * activeFrames < totalEnergy * 2) return [];
        int peak = 1;
        foreach (short sample in pcm) peak = Math.Max(peak, Math.Abs((int)sample));
        float gain = Math.Clamp(8192f / peak, 1f, 16f);
        float[] samples = new float[pcm.Length];
        for (int index = 0; index < pcm.Length; index++) samples[index] = pcm[index] * (gain / 32768f);
        return samples;
    }

    public void Dispose() => factory.Dispose();
}
