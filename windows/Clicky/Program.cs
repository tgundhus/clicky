using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Security.Cryptography;
using System.Text;
using Forms = System.Windows.Forms;

namespace Clicky;

internal static class Program
{
    internal static string? ClickyRoot
    {
        get
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "windows", "Clicky", "Clicky.csproj")))
                    return directory.FullName;
            return null;
        }
    }

    internal static string? VeyaRoot
    {
        get
        {
            string? root = Environment.GetEnvironmentVariable("VeyaRoot");
            if (!string.IsNullOrWhiteSpace(root)) return Path.GetFullPath(root);
            if (ClickyRoot == null) return null;
            foreach (string name in new[] { "Laya-Pro", "Veya" })
            {
                string path = Path.GetFullPath(Path.Combine(ClickyRoot, "..", name));
                if (File.Exists(Path.Combine(path, "veya-dotnet", "tools", "export_onnx.py"))) return path;
            }
            return null;
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--reply-engine"]) return ReplyEngine.Run();
        if (args is ["--install-reply-voices"])
        {
            // The same verified, per-user installation as Settings → Downloads.
            try
            {
                ReplyVoicePack.InstallAsync(new Progress<string>(), default).GetAwaiter().GetResult();
                ReplyVoicePack.VerifyAsync(ReplyVoicePack.DirectoryPath, default).GetAwaiter().GetResult();
                return 0;
            }
            catch (Exception) { return 15; }
        }
        if (args is ["--check-install"]) return InstallationCheck.Run();
        using var running = new Mutex(false, @"Local\Glide.Windows.Running");
        using var wake = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Clicky.Glide.Open", out bool first);
        if (!first)
        {
            wake.Set();
            return 0;
        }

        using var executor = Executor.Shared;
        _ = executor.WarmAsync();
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var panel = new Companion();
        using var icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        using var tray = new Forms.NotifyIcon { Icon = icon, Text = "Glide", Visible = true };
        using var pausedIcon = Dimmed(icon!);
        using var menu = new TrayMenu(icon, panel.Open, panel.TogglePause, panel.OpenSettings, application.Shutdown);
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (_, mouse) => { if (mouse.Button == Forms.MouseButtons.Left) panel.Open(); };
        var listener = ThreadPool.RegisterWaitForSingleObject(wake,
            (_, _) => application.Dispatcher.BeginInvoke(panel.Open), null, Timeout.Infinite, false);
        application.Exit += (_, _) =>
        {
            listener.Unregister(null);
            tray.Visible = false;
            panel.Dispose();
        };
        panel.Start();
        RefreshShortcuts();
        panel.ShortcutsChanged += RefreshShortcuts;
        return application.Run();

        void RefreshShortcuts()
        {
            // NotifyIcon.Text throws past 127 characters.
            tray.Text = panel.TrayHint.Length > 127 ? panel.TrayHint[..127] : panel.TrayHint;
            tray.Icon = panel.Paused ? pausedIcon : icon;
            menu.SetShortcut(panel.Paused ? null : panel.TrayShortcut);
            menu.SetPaused(panel.Paused, panel.PauseShortcut);
        }
    }

    // A faded tray icon is the standard Windows cue for a paused background app.
    private static System.Drawing.Icon Dimmed(System.Drawing.Icon source)
    {
        using var original = source.ToBitmap();
        using var faded = new System.Drawing.Bitmap(original.Width, original.Height);
        using (var graphics = System.Drawing.Graphics.FromImage(faded))
        using (var attributes = new System.Drawing.Imaging.ImageAttributes())
        {
            var matrix = new System.Drawing.Imaging.ColorMatrix(new[]
            {
                new[] { 0.3f, 0.3f, 0.3f, 0, 0 }, new[] { 0.59f, 0.59f, 0.59f, 0, 0 },
                new[] { 0.11f, 0.11f, 0.11f, 0, 0 }, new[] { 0f, 0, 0, 0.45f, 0 }, new[] { 0f, 0, 0, 0, 1 },
            });
            attributes.SetColorMatrix(matrix);
            graphics.DrawImage(original, new System.Drawing.Rectangle(0, 0, original.Width, original.Height),
                0, 0, original.Width, original.Height, System.Drawing.GraphicsUnit.Pixel, attributes);
        }
        IntPtr handle = faded.GetHicon();
        try { return (System.Drawing.Icon)System.Drawing.Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
}

internal sealed record Preferences(string Endpoint = "", string Model = "", bool Follow = true, bool Spoken = true,
    string TypeShortcut = "", string VoiceShortcut = "", string Provider = "", string EncryptedToken = "",
    MailShortcut[]? Mail = null, AppShortcut[]? Favorites = null, string? VoiceMode = null, bool Context = true,
    bool ReviewVoice = false, string Vocabulary = "", string Client = "",
    ClientOptions? Codex = null, ClientOptions? Claude = null, bool RememberAccounts = false,
    bool AutoDraft = true, string LocalEndpoint = "", string LocalModel = "", bool RememberRecent = false,
    bool RememberApps = false, bool AutoAsk = true, bool ShareWindow = true, bool RecentChat = true,
    string MailDefault = "", bool VoiceToggle = false, bool ShareScreen = false)
{
    internal ClientOptions OptionsFor(string id) => id switch
    {
        ClientProvider.Codex => Codex ?? new(), ClientProvider.Claude => Claude ?? new(),
        _ => throw new InvalidOperationException("Choose ChatGPT or Claude.")
    };

    internal bool ClientSelected => Client is ClientProvider.Codex or ClientProvider.Claude;
    internal bool GatewaySelected => Client == "" && Planner.IsConfigured(Endpoint, Model);
    internal bool ServerSelected => Client == "server" && ProviderDiscovery.IsLocalEndpoint(LocalEndpoint) &&
        Planner.IsConfigured(LocalEndpoint, LocalModel);
    internal bool HasProvider => ClientSelected || GatewaySelected || ServerSelected;

    // Keep gateway credentials out of requests to a separately selected local model.
    internal Preferences ForQuestion() => !ServerSelected ? this :
        this with { Client = "", Endpoint = LocalEndpoint, Model = LocalModel, Provider = "", EncryptedToken = "" };

    private static readonly string FileName = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Clicky", "glide.json");

    public static Preferences Read() => Read(FileName);

    internal static Preferences Read(string path)
    {
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length > 1024 * 1024) return Recovery();
            var saved = JsonSerializer.Deserialize<Preferences>(input,
                new JsonSerializerOptions { RespectNullableAnnotations = true, MaxDepth = 16 });
            if (saved?.Mail is { } mail && Array.Exists(mail, entry =>
                entry == null || entry.Provider is not ("Outlook" or "Gmail") || !Mailboxes.IsAddress(entry.Address)))
                return Recovery();
            if (saved != null && !MailDefaults.Valid(saved.MailDefault, saved.Mail ?? []))
                saved = saved with { MailDefault = "" };
            if (saved?.Favorites is { } apps && Array.Exists(apps, entry =>
                entry == null || string.IsNullOrWhiteSpace(entry.Name) || string.IsNullOrWhiteSpace(entry.Path) ||
                entry.Fingerprint.Length != 64)) return Recovery();
            if (saved != null && Planner.IsConfigured(saved.Endpoint, saved.Model)) return saved;
            return saved is null ? Recovery() : saved with { Endpoint = "", Model = "", Provider = "", EncryptedToken = "" };
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            // A clean profile can try Glide before opting in to storing discovered addresses.
            return new(RememberAccounts: false) { FirstLaunch = true };
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            return Recovery();
        }

        static Preferences Recovery() => new(Context: false, RememberAccounts: false, AutoDraft: false, ReviewVoice: true,
            AutoAsk: false, ShareWindow: false, RecentChat: false, ShareScreen: false);
    }

    [System.Text.Json.Serialization.JsonIgnore]
    internal bool FirstLaunch { get; init; }

    // Bind the gateway credential to the current Windows account and exact endpoint.
    public static string Protect(string token, string endpoint) =>
        token.Length == 0 ? "" : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(token),
            Encoding.UTF8.GetBytes(endpoint), DataProtectionScope.CurrentUser));

    public string? ReadToken()
    {
        if (string.IsNullOrEmpty(EncryptedToken)) return null;
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(EncryptedToken),
                Encoding.UTF8.GetBytes(Endpoint), DataProtectionScope.CurrentUser));
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            throw new InvalidOperationException("Enter the gateway token again in Settings.");
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
        File.WriteAllText(FileName + ".new", JsonSerializer.Serialize(this));
        File.Move(FileName + ".new", FileName, true);
    }
}

internal readonly record struct Destination(IntPtr Window, int ProcessId, string Name)
{
    public static Destination Capture(IntPtr panel, Destination previous)
    {
        IntPtr window = Desktop.Foreground();
        if (window == panel) return previous;
        GetWindowThreadProcessId(window, out int processId);
        if (window == IntPtr.Zero || processId == Environment.ProcessId || processId == 0) return default;
        try
        {
            using var process = Process.GetProcessById(processId);
            return new(window, processId, process.ProcessName);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return default;
        }
    }

    public async Task RestoreAsync(IntPtr panel, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IntPtr active = Desktop.Foreground();
        GetWindowThreadProcessId(Window, out int currentProcess);
        if (Window == IntPtr.Zero || currentProcess != ProcessId || (active != Window && active != panel))
            throw new InvalidOperationException("Switch to the original window and try again.");
        if (active == panel && !SetForegroundWindow(Window))
            throw new InvalidOperationException("Select the app first, then use the voice shortcut.");
        // A different UI thread can finish activating the window after the Win32 call returns.
        long deadline = Environment.TickCount64 + 200;
        while ((active = Desktop.Foreground()) != Window)
        {
            if ((active != panel && active != IntPtr.Zero) || Environment.TickCount64 >= deadline)
                throw new InvalidOperationException("The active window changed. Try again.");
            await Task.Delay(5, token);
        }
        token.ThrowIfCancellationRequested();
    }

    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);
}
