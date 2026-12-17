using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

internal static class InstallerChecks
{
    private sealed class LocalProgress : IProgress<string>
    {
        public string? Status { get; private set; }

        public void Report(string value)
        {
            if (value != "Already installed")
                throw new Exception($"Unexpected download or conversion attempt: {value}");
            Status = value;
        }
    }

    private sealed class PackageProgress(CancellationTokenSource? stop = null) : IProgress<string>
    {
        public void Report(string value)
        {
            if (value.StartsWith("Installing Veya", StringComparison.Ordinal)) stop?.Cancel();
        }
    }

    public static async Task RunAsync()
    {
        foreach (bool speech in new[] { true, false })
        {
            var progress = new LocalProgress();
            try
            {
                await ModelInstaller.InstallAsync(speech, progress, new CancellationToken(true));
                throw new Exception("The installer ignored cancellation.");
            }
            catch (OperationCanceledException) { }

            if (speech ? ModelInstaller.VoiceInstalled : ModelInstaller.VeyaInstalled)
            {
                await ModelInstaller.InstallAsync(speech, progress, CancellationToken.None);
                if (progress.Status == null) throw new Exception("No installed model status.");
            }
        }

        using var corrupt = new MemoryStream([1, 2, 3]);
        try
        {
            await ModelInstaller.ExtractVoiceAsync(corrupt, "", CancellationToken.None);
            throw new Exception("Accepted a corrupt speech model.");
        }
        catch (InvalidDataException error) when (error.Message.Contains("verification")) { }

        foreach (string invalid in new[] { "file:///C:/veya.zip", "http://example.org/veya.zip",
            "https://user@example.org/veya.zip", "https://example.org/veya.zip#frag", "relative.zip" })
            if (VeyaPackage.DownloadSource(invalid) != null) throw new Exception("Unsafe model URL accepted.");
        if (VeyaPackage.DownloadSource("https://example.org/model.zip") == null)
            throw new Exception("HTTPS model URL rejected.");

        using var package = new MemoryStream();
        using (var zip = new ZipArchive(package, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntry("../model.onnx");
            zip.CreateEntry("model.onnx.data");
            zip.CreateEntry("rl_agent_config.json");
            zip.CreateEntry("tokenizer/tokenizer.json");
        }
        package.Position = 0;
        try
        {
            await VeyaPackage.ExtractAsync(package, "", new LocalProgress(), CancellationToken.None);
            throw new Exception("Accepted an unexpected Veya package layout.");
        }
        catch (InvalidDataException error) when (error.Message.Contains("verification")) { }
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, VeyaPackage.Name)) &&
            Environment.GetEnvironmentVariable("CLICKY_VEYA_MODEL") == null)
            await CheckPackagedModelAsync();
        Console.WriteLine("Offline model installer checks passed.");
    }

    // Run by placing the release ZIP beside Glide.Checks.exe. Never replace the user's model.
    private static async Task CheckPackagedModelAsync()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "windows", "Clicky", "Clicky.csproj")))
            root = root.Parent;
        if (root == null) throw new Exception("Run the package check from a Clicky build directory.");
        string folder = Path.Combine(root.FullName, ".tmp", "connect", "veya", Guid.NewGuid().ToString("N"));
        string target = Path.Combine(folder, "english");
        using var job = new CancellationTokenSource();
        try
        {
            try
            {
                await ModelInstaller.InstallIntoAsync(false, target, new PackageProgress(job), job.Token);
                throw new Exception("Veya ignored cancellation.");
            }
            catch (OperationCanceledException) when (job.IsCancellationRequested) { }
            if (Directory.Exists(target) || Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Length != 0)
                throw new Exception("Cancelled Veya installation left partial files.");

            await ModelInstaller.InstallIntoAsync(false, target, new PackageProgress(), CancellationToken.None);
            if (Directory.GetFiles(target, "*", SearchOption.AllDirectories).Length != 4)
                throw new Exception("Incorrect Veya package contents.");
            VeyaPackage.VerifyFolder(target);
            File.WriteAllText(Path.Combine(target, "rl_agent_config.json"), "fault injection");
            try { VeyaPackage.VerifyFolder(target); throw new Exception("Altered Veya payload accepted."); }
            catch (InvalidDataException) { }
        }
        finally
        {
            var temporary = new DirectoryInfo(folder);
            if (temporary.Exists && temporary.LinkTarget == null) temporary.Delete(recursive: true);
        }
    }
}
