using System;
using System.IO;
using System.Threading.Tasks;

namespace Clicky;

internal static class ExecutableChecks
{
    public static Task RunAsync() => Task.Run(Run);

    private static void Run()
    {
        static void Reject(string id, string? path)
        {
            try { using var executable = ProviderExecutable.Find(id, path); }
            catch (InvalidOperationException) { return; }
            throw new Exception($"Unsafe {id} executable choice accepted.");
        }

        Reject("other", null);
        foreach (string path in new[] { "codex.exe", @"C:codex.exe", @"\codex.exe", @"\\host\share\codex.exe",
                     @"\\?\C:\codex.exe", @"C:\codex.cmd", @"C:\codex.exe --help", @"C:\codex.exe:other.exe",
                     Path.Combine(Environment.SystemDirectory, "cmd.exe"), Environment.ProcessPath! })
            Reject("codex", path);

        foreach (string id in new[] { "codex", "claude" })
        {
            var expected = id == "codex"
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"Programs\OpenAI\Codex\bin\codex.exe")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @".local\bin\claude.exe");
            using var found = ProviderExecutable.Find(id);
            if (found == null)
            {
                if (File.Exists(expected)) throw new Exception($"Missed the installed {id} client.");
                continue;
            }
            using var chosen = ProviderExecutable.Find(id, found.Path);
            if (chosen?.Path != found.Path) throw new Exception($"Explicit {id} choice changed.");
            Reject(id == "codex" ? "claude" : "codex", found.Path);
            try
            {
                using var exclusive = File.OpenHandle(found.Path, FileMode.Open, FileAccess.Read, FileShare.None);
                throw new Exception($"The verified {id} file was not held open.");
            }
            catch (IOException error) when ((error.HResult & 0xffff) == 32) { } // ERROR_SHARING_VIOLATION
        }
    }
}
