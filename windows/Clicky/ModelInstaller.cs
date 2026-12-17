using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class ModelInstaller
{
    private const string VoiceName = "vosk-model-small-en-us-0.15";
    private const string VoiceDigest = "30F26242C4EB449F948E42CB302DD7A686CB29A3423A8367F99FF41780942498";
    private static readonly string[] VoiceFiles =
        [@"am\final.mdl", @"conf\model.conf", @"graph\HCLr.fst", @"graph\Gr.fst", @"ivector\final.ie"];
    private static readonly string[] VeyaFiles =
        ["model.onnx", "model.onnx.data", @"tokenizer\tokenizer.json", "rl_agent_config.json"];
    private static readonly SemaphoreSlim Installation = new(1);
    private static readonly string Data = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Clicky");

    internal static string BundledVeya => Path.Combine(AppContext.BaseDirectory, "models", "veya", "english");
    internal static string VeyaDirectory => Environment.GetEnvironmentVariable("CLICKY_VEYA_MODEL") is { } custom
        && !string.IsNullOrWhiteSpace(custom) ? custom : Directory.Exists(BundledVeya) ? BundledVeya :
        Path.Combine(Data, "models", "veya", "english");

    public static bool VoiceInstalled => Complete(LocalVoice.ModelPath, VoiceFiles);
    public static bool VeyaInstalled => Complete(VeyaDirectory, VeyaFiles);
    public static bool CanInstallVeya => VeyaInstalled || FindVeyaSource().Kind != SourceKind.Missing;
    public static string VeyaInstallAction => FindVeyaSource().Kind is SourceKind.Download or SourceKind.Export
        ? "Download" : "Install";
    public static string VeyaInstallDescription => FindVeyaSource().Description;

    private enum SourceKind { Missing, Package, Directory, Download, Export }
    private sealed record VeyaSource(SourceKind Kind, string Description, string Path = "", Uri? Url = null);

    private static VeyaSource FindVeyaSource()
    {
        if (Environment.GetEnvironmentVariable("CLICKY_VEYA_MODEL") != null)
            return new(SourceKind.Missing, "Check CLICKY_VEYA_MODEL and restart Glide.");
        string package = Path.Combine(AppContext.BaseDirectory, VeyaPackage.Name);
        if (File.Exists(package))
            return new(SourceKind.Package, "Included with Glide. Uses 603 MB on this PC.", package);
        if (Directory.Exists(BundledVeya))
            return new(SourceKind.Missing, "The included model needs repair. Run Glide Setup again.");

        string? mirror = Environment.GetEnvironmentVariable(VeyaPackage.UrlVariable);
        if (!string.IsNullOrWhiteSpace(mirror))
            return VeyaPackage.DownloadSource(mirror) is { } url
                ? new(SourceKind.Download, $"Download from {url.Host}. Uses 603 MB on this PC.", Url: url)
                : new(SourceKind.Missing, $"Set {VeyaPackage.UrlVariable} to a direct HTTPS link.");

        if (Program.VeyaRoot is { } root)
        {
            string export = Path.Combine(root, "onnx", "english");
            if (Complete(export, VeyaFiles))
                return new(SourceKind.Directory, "Install the local Veya export.", export);
            if (File.Exists(Path.Combine(root, "veya-dotnet", "tools", "export_onnx.py")) &&
                File.Exists(Path.Combine(root, ".venv", "Scripts", "python.exe")) &&
                File.Exists(Path.Combine(AppContext.BaseDirectory, "setup-veya.ps1")))
                return new(SourceKind.Export, "Download 843 MB and convert with the local Veya exporter.", root);
        }
        return new(SourceKind.Missing, $"Place {VeyaPackage.Name} next to Glide.exe and reopen Settings.");
    }

    private static bool Complete(string directory, string[] files) =>
        files.All(relative => new FileInfo(Path.Combine(directory, relative)) is { Exists: true, Length: > 0 });

    public static Task InstallAsync(bool speech, IProgress<string> progress, CancellationToken token) =>
        Task.Run(async () =>
        {
            await Installation.WaitAsync(token);
            try
            {
                if (speech ? VoiceInstalled : VeyaInstalled)
                {
                    progress.Report("Already installed");
                    return;
                }
                string variable = speech ? "CLICKY_VOICE_MODEL" : "CLICKY_VEYA_MODEL";
                if (Environment.GetEnvironmentVariable(variable) != null)
                    throw new InvalidOperationException($"Check the model path set by {variable} and restart Glide.");

                await InstallIntoAsync(speech, speech ? LocalVoice.ModelPath : VeyaDirectory, progress, token);
            }
            finally { Installation.Release(); }
        }, token);

    internal static async Task InstallIntoAsync(bool speech, string destination, IProgress<string> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Directory.Exists(destination))
            throw new InvalidOperationException($"Incomplete model. Move {destination} aside and try again.");

        // Stage on the destination volume so publication is a single rename, even for portable builds.
        string temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination))!, ".tmp", "install");
        var stage = Directory.CreateDirectory(Path.Combine(temporary, Guid.NewGuid().ToString("N")));
        try
        {
            string prepared = speech
                ? await PrepareVoiceAsync(stage.FullName, progress, token)
                : await PrepareVeyaAsync(stage.FullName, progress, token);
            if (!Complete(prepared, speech ? VoiceFiles : VeyaFiles))
                throw new InvalidDataException("Some model files are missing. Please retry setup.");
            token.ThrowIfCancellationRequested();
            Directory.Move(prepared, destination);
            progress.Report("Installed");
        }
        finally
        {
            if (stage.Parent?.FullName == temporary && stage.LinkTarget == null && stage.Exists)
                stage.Delete(recursive: true);
        }
    }

    private static async Task<string> PrepareVoiceAsync(string stage, IProgress<string> progress, CancellationToken token)
    {
        string archive = Path.Combine(stage, VoiceName + ".zip");
        progress.Report("Downloading English voice");
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var response = await client.GetAsync($"https://alphacephei.com/vosk/models/{VoiceName}.zip",
            HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var output = new FileStream(archive, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 65536, FileOptions.Asynchronous);
        byte[] buffer = new byte[65536];
        int received;
        int lastMegabytes = 0;
        while ((received = await input.ReadAsync(buffer, token)) > 0)
        {
            if (output.Position + received > 50_000_000)
                throw new InvalidDataException("Unexpected size for the English voice model.");
            await output.WriteAsync(buffer.AsMemory(0, received), token);
            int megabytes = (int)(output.Position / 1_000_000);
            if (lastMegabytes != megabytes)
                progress.Report($"English voice · {megabytes} MB of 41 MB");
            lastMegabytes = megabytes;
        }
        progress.Report("Checking English voice");
        return await ExtractVoiceAsync(output, stage, token);
    }

    internal static async Task<string> ExtractVoiceAsync(Stream archive, string stage, CancellationToken token)
    {
        archive.Position = 0;
        byte[] digest = await SHA256.HashDataAsync(archive, token);
        if (Convert.ToHexString(digest) != VoiceDigest)
            throw new InvalidDataException("Voice download failed verification. Please try again.");
        archive.Position = 0;
        await ZipFile.ExtractToDirectoryAsync(archive, stage, token);
        return Path.Combine(stage, VoiceName);
    }

    private static async Task<string> PrepareVeyaAsync(string stage, IProgress<string> progress, CancellationToken token)
    {
        VeyaSource source = FindVeyaSource();
        string prepared = Path.Combine(stage, "Clicky", "models", "veya", "english");
        if (source.Kind == SourceKind.Missing) throw new InvalidOperationException(source.Description);
        if (source.Kind is SourceKind.Package or SourceKind.Download)
        {
            string package = source.Path;
            if (source.Url is { } url)
            {
                await VeyaPackage.DownloadAsync(url, stage, progress, token);
                package = Path.Combine(stage, VeyaPackage.Name);
            }
            progress.Report("Verifying Veya");
            await using var archive = File.OpenRead(package);
            try { await VeyaPackage.ExtractAsync(archive, prepared, progress, token); }
            catch (InvalidDataException error)
            {
                throw new InvalidDataException(source.Kind == SourceKind.Download
                    ? "Veya download failed verification. Please try again."
                    : $"Replace {VeyaPackage.Name} with a fresh copy from Glide.", error);
            }
            return prepared;
        }
        if (source.Kind == SourceKind.Directory)
        {
            progress.Report("Copying the local Veya model");
            foreach (string file in VeyaFiles)
            {
                string target = Path.Combine(prepared, file);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await using var input = File.OpenRead(Path.Combine(source.Path, file));
                await using var output = File.Create(target);
                await input.CopyToAsync(output, token);
            }
            return prepared;
        }

        string root = source.Path;
        string python = Path.Combine(root, ".venv", "Scripts", "python.exe");
        string script = Path.Combine(AppContext.BaseDirectory, "setup-veya.ps1");

        progress.Report("Preparing Veya · up to 843 MB");
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = stage,
            ArgumentList = { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", script,
                "-VeyaRoot", root, "-Python", python, "-TempRoot", stage }
        };
        // Only this process sees the staging path. Publish the finished model in one rename.
        start.Environment["LOCALAPPDATA"] = stage;
        start.Environment["PYTHONUNBUFFERED"] = "1";
        using var process = new Process { StartInfo = start };
        process.OutputDataReceived += (_, line) =>
        {
            if (line.Data?.Contains("exporting to ONNX") == true) progress.Report("Converting Veya locally");
            if (line.Data?.Contains("Optimizing the English") == true) progress.Report("Optimizing Veya for your CPU");
        };
        token.ThrowIfCancellationRequested();
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync();
            throw;
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Veya setup failed. Run windows\\setup-veya.ps1 to check the download and Python dependencies.");
        return prepared;
    }
}
