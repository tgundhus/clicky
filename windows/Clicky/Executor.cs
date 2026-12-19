using System;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Clicky;

// The panel sends one structured operation at a time. No command prompt, provider response,
// or arbitrary key or mouse sequence is part of this protocol.
internal sealed class Executor : IDisposable
{
    internal sealed class DeniedException() : InvalidOperationException("Glide doesn’t allow this action.");
    internal sealed class ForegroundException() : InvalidOperationException(
        "Windows didn’t let Glide switch windows. Bring the app to the front and try again.");
    internal sealed class NoteUnverifiedException() : InvalidOperationException(
        "I couldn’t verify the text. Check it before trying again.");
    internal sealed class RecipientException(bool duplicate) : InvalidOperationException(
        duplicate ? "More than one person matches." : "I couldn’t verify that person in Mattermost.");
    internal sealed record DraftPreview(ulong Sequence, string Workspace, string Handle);

    internal static readonly Executor Shared = new();
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly SemaphoreSlim gate = new(1);
    private readonly CancellationTokenSource stopping = new();
    private Process? worker;
    private ulong sequence;

    // A launch gets the same foreground permission as a switch. Without it Windows can open the new app
    // behind the others or minimized when the request was spoken and Glide received no key press.
    internal Task PingAsync(CancellationToken token) => SendAsync(new { ping = new { } }, token);
    // Pass Windows foreground permission only to the pinned helper while the user
    // is interacting with Glide. Windows can decline or revoke it on new input.
    internal async Task PrepareSwitchAsync(CancellationToken token)
    {
        await PingAsync(token).ConfigureAwait(false);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (worker is { HasExited: false }) AllowSetForegroundWindow(worker.Id);
        }
        finally { gate.Release(); }
    }
    internal Task WebsiteAsync(string address, CancellationToken token) => SendAsync(new { website = new { address } }, token, switches: true);
    internal Task BuiltinAsync(string name, CancellationToken token) => SendAsync(new { builtin = new { name } }, token, switches: true);
    internal Task InstalledAsync(AppCatalog.Entry entry, CancellationToken token) => SendAsync(new { installed = new { entry } }, token, switches: true);
    internal Task FavoriteAsync(AppShortcut favorite, CancellationToken token) => SendAsync(new { favorite }, token, switches: true);

    internal Task ActivateAsync(Destination before, Destination target, string name,
        AppCatalog.Entry? entry, AppShortcut? favorite, CancellationToken token)
    {
        object app = favorite != null ? new { favorite } :
            entry != null ? new { installed = entry } : new { builtin = name.ToLowerInvariant() };
        return ActivateAsync(before, target, app, token);
    }

    private async Task ActivateAsync(Destination before, Destination target, object app, CancellationToken token)
    {
        Task Switch() => SendAsync(new { activate = new { window = before.Window.ToInt64(), pid = before.ProcessId,
            destination = target.Window.ToInt64(), owner = target.ProcessId, app } }, token,
            foreground: before.ProcessId == Environment.ProcessId ? before.Window : IntPtr.Zero, switches: true);
        try { await Switch().ConfigureAwait(false); }
        catch (ForegroundException)
        {
            // Windows refuses now and then right after another window took the foreground. Nothing has moved,
            // so the same switch is asked for once more.
            await Task.Delay(250, token).ConfigureAwait(false);
            await Switch().ConfigureAwait(false);
        }
    }

    private static object BattleMessage(BattleMatch chat, string body) => new
    {
        window = chat.Target.Window.ToInt64(), pid = chat.Target.ProcessId, recipient = chat.DisplayName, body
    };

    internal Task CheckBattleAsync(BattleMatch chat, CancellationToken token) =>
        SendAsync(new { battle_check = BattleMessage(chat, "Check") }, token);

    internal async Task BattleAsync(Destination origin, BattleMatch chat, string body, bool send, CancellationToken token)
    {
        if (!MattermostRequest.IsPlainBody(body)) throw new DeniedException();
        if (origin != chat.Target)
            await ActivateAsync(origin, chat.Target, new { battle_chat = new { recipient = chat.DisplayName } }, token);
        var message = BattleMessage(chat, body);
        await SendAsync(new { battle_draft = message }, token);
        token.ThrowIfCancellationRequested();
        if (send) await SendAsync(new { battle_send = message }, token);
    }

    internal static bool ValidNotepadText(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 400) return false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsControl(c) || c is '\u061c' or '\u200b' or '\u200e' or '\u200f' or
                >= '\u2028' and <= '\u202e' or >= '\u2066' and <= '\u2069' or '\ufeff') return false;
            if (!char.IsSurrogate(c)) continue;
            if (!char.IsSurrogatePair(text, i)) return false;
            i++;
        }
        return true;
    }

    internal Task NotepadAsync(Destination target, string text, CancellationToken token) =>
        SendAsync(new { notepad = new { window = target.Window.ToInt64(), pid = target.ProcessId, text } }, token);

    internal Task WriteAsync(Destination target, string label, string text, CancellationToken token, bool append = false) =>
        SendAsync(new { write = new { window = target.Window.ToInt64(), pid = target.ProcessId, label, text, append } }, token);

    internal Task MinimizeAsync(Destination target, CancellationToken token) =>
        SendAsync(new { minimize = new { window = target.Window.ToInt64(), pid = target.ProcessId } }, token);

    internal Task CalculateAsync(Destination target, string keys, CancellationToken token) =>
        SendAsync(new { calculate = new { window = target.Window.ToInt64(), pid = target.ProcessId, keys } }, token);

    internal sealed class OccupiedChatException() : InvalidOperationException(
        "Teams already has a draft. I left it untouched.");

    internal Task CheckTeamsAsync(Destination target, TeamsChat chat, CancellationToken token) =>
        SendAsync(new { teams_check = new { window = target.Window.ToInt64(), pid = target.ProcessId,
            chat.Recipient, chat.Editor, chat.Scope } }, token);

    internal Task SelectTeamsAsync(Destination target, TeamsChat.Switch change, CancellationToken token) =>
        SendAsync(new { teams_select = new { window = target.Window.ToInt64(), pid = target.ProcessId,
            change.Recipient, change.Row, change.Scope } }, token);

    internal async Task TeamsAsync(Destination target, TeamsChat chat, string body, bool send, CancellationToken token)
    {
        if (chat.Occupied) throw new OccupiedChatException();
        if (!MattermostRequest.IsPlainBody(body)) throw new DeniedException();
        var message = new { window = target.Window.ToInt64(), pid = target.ProcessId,
            chat.Recipient, chat.Editor, chat.Scope, body };
        await SendAsync(new { teams_draft = message }, token);
        token.ThrowIfCancellationRequested();
        if (send) await SendAsync(new { teams_send = message }, token);
    }

    internal Task OutlookViewAsync(Destination target, string view, CancellationToken token, bool checkOnly = false)
    {
        if (view is not ("mail" or "calendar" or "today")) throw new DeniedException();
        var navigation = new { window = target.Window.ToInt64(), pid = target.ProcessId, view };
        return checkOnly ? SendAsync(new { outlook_check = navigation }, token) :
            SendAsync(new { outlook_navigate = navigation }, token);
    }

    internal Task<ulong> RestoreOutlookAsync(Destination target) =>
        SendAsync(new { outlook_restore = new { window = target.Window.ToInt64(), pid = target.ProcessId } }, default);

    internal Task ReturnOutlookAsync(Destination target, ulong restore) =>
        SendAsync(new { outlook_return = new { window = target.Window.ToInt64(), pid = target.ProcessId, restore } }, default);

    internal Task ShortcutAsync(Destination target, string action, CancellationToken token) =>
        SendAsync(new { shortcut = new { window = target.Window.ToInt64(), pid = target.ProcessId, action } }, token);

    private static int[] Pixels(Rect bounds)
    {
        static int Pixel(double value) => checked((int)Math.Round(value));
        return [Pixel(bounds.Left), Pixel(bounds.Top), Pixel(bounds.Right), Pixel(bounds.Bottom)];
    }

    internal Task NavigateAsync(Destination target, string operation, string label, string runtimeId,
        Rect bounds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (operation is not ("focus" or "select" or "expand" or "collapse" or "picker" or "people_focus") ||
            string.IsNullOrWhiteSpace(label) || label.Length > 128 || string.IsNullOrEmpty(runtimeId) ||
            runtimeId.Length > 767 || bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
            throw new DeniedException();
        return SendAsync(new { navigate = new { window = target.Window.ToInt64(), pid = target.ProcessId,
            operation, label, runtime_id = runtimeId, bounds = Pixels(bounds) } }, token);
    }

    internal Task<ulong> PreviewAsync(Destination target, string label, Rect bounds, CancellationToken token) =>
        SendAsync(new { preview = new { window = target.Window.ToInt64(), pid = target.ProcessId, label, bounds = Pixels(bounds) } }, token);

    internal Task ClickAsync(Destination target, ulong preview, CancellationToken token) =>
        SendAsync(new { click = new { window = target.Window.ToInt64(), pid = target.ProcessId, preview } }, token);

    internal async Task<DraftPreview> PrepareDraftAsync(Destination target, MattermostRequest draft, string? workspace,
        CancellationToken token)
    {
        string? identity = null;
        ulong sequence = await SendAsync(new { mattermost_prepare = new { window = target.Window.ToInt64(),
            pid = target.ProcessId, draft.Recipient, draft.Body, workspace } }, token, value => identity = value);
        return ParsePreview(sequence, identity);
    }

    internal static DraftPreview ParsePreview(ulong sequence, string? identity)
    {
        var parts = identity?.Split('\n');
        if (parts is not [var workspace, var person] || !person.StartsWith('@') ||
            workspace.Length > 325 || !WindowContext.DirectMessage(workspace + "/messages/" + person))
            throw new InvalidOperationException("I couldn’t verify the Mattermost destination.");
        return new(sequence, workspace, person);
    }

    internal Task PlaceDraftAsync(Destination target, DraftPreview draft, string body, CancellationToken token,
        bool forSend = false) =>
        SendAsync(new { mattermost_place = new { window = target.Window.ToInt64(), pid = target.ProcessId,
            preview = draft.Sequence, body, for_send = forSend } }, token);

    // Rust requires the one-use receipt from a verified placement marked for submission.
    internal Task SubmitDraftAsync(Destination target, DraftPreview draft, string body, CancellationToken token) =>
        SendAsync(new { mattermost_send = new { window = target.Window.ToInt64(), pid = target.ProcessId,
            preview = draft.Sequence, body } }, token);

    internal async Task WarmAsync()
    {
        try { await PingAsync(default).ConfigureAwait(false); }
        catch (Exception error) when (error is InvalidOperationException or OperationCanceledException)
        {
            // Reading, voice, and settings still work. A fresh user action can try starting again.
        }
    }

    private static Process Start()
    {
        string executable = Path.Combine(AppContext.BaseDirectory, "glide-executor.exe");
        // Pin the file until CreateProcess returns. A stale or replaced helper must never run.
        using var file = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var digest = typeof(Executor).Assembly.GetManifestResourceStream("Glide.ExecutorDigest")
            ?? throw new InvalidOperationException("Missing Glide engine verification data. Reinstall Glide.");
        using var reader = new StreamReader(digest);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(file)), reader.ReadToEnd().Trim(), StringComparison.Ordinal))
            throw new InvalidOperationException("The Glide engine doesn’t match this build. Reinstall Glide.");

        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Environment.SystemDirectory,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "WINDIR", "ProgramData", "ProgramFiles", "ProgramFiles(x86)",
            "ProgramW6432", "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432",
            "USERPROFILE", "USERNAME", "USERDOMAIN", "HOMEDRIVE", "HOMEPATH", "APPDATA", "TEMP", "TMP",
            "PUBLIC", "SystemDrive", "OS", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS" })
            if (Environment.GetEnvironmentVariable(name) is string value) start.Environment[name] = value;
        start.Environment["LOCALAPPDATA"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        start.Environment["PATH"] = Environment.SystemDirectory;
        return Process.Start(start) ?? throw new IOException();
    }

    private async Task<ulong> SendAsync(object action, CancellationToken token, Action<string>? identity = null,
        IntPtr foreground = default, bool switches = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, stopping.Token);
        timeout.CancelAfter(5000);
        ulong expires = GetTickCount64() + 5000;
        try
        {
            await gate.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                // Windows anonymous pipes perform blocking I/O. Never run it on the WPF thread.
                return await Task.Run(() => Exchange(action, expires, timeout.Token, identity, foreground, switches), timeout.Token).ConfigureAwait(false);
            }
            finally { gate.Release(); }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !stopping.IsCancellationRequested)
        {
            throw new InvalidOperationException("The action timed out. Check the app before trying again.");
        }
    }

    private ulong Exchange(object action, ulong expires, CancellationToken token, Action<string>? identity, IntPtr foreground,
        bool switches)
    {
        ulong seq = ++sequence;
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new { seq, expires, action }, Json);
        if (payload.Length > 8192) throw new InvalidOperationException("That action is too long.");
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        Span<byte> reply = stackalloc byte[9];
        try
        {
            token.ThrowIfCancellationRequested();
            if (worker is { HasExited: true }) CloseWorker();
            worker ??= Start();
            // Grant only this verified process, after indexing and immediately
            // before dispatch. Rust checks the origin and destination again.
            if (foreground != IntPtr.Zero && Desktop.Foreground() != foreground)
                throw new InvalidOperationException("The active window changed before switching apps.");
            if ((foreground != IntPtr.Zero || switches) && !AllowSetForegroundWindow(worker.Id))
            {
                // A spoken command reaches Glide without a key press or click, so Windows sees no input of Glide's
                // to pass on to the helper. An empty mouse event counts as input and does nothing else.
                var nothing = new EmptyInput();
                SendInput(1, ref nothing, Marshal.SizeOf<EmptyInput>());
                if (!AllowSetForegroundWindow(worker.Id) && foreground != IntPtr.Zero) throw new ForegroundException();
            }
            // A cancelled or broken exchange invalidates this session. Never replay an action
            // whose response was lost, even when a replacement process could be started.
            using var cancel = token.Register(static state => Terminate((Process)state!), worker);
            token.ThrowIfCancellationRequested();
            Stream input = worker.StandardInput.BaseStream;
            input.Write(header);
            input.Write(payload);
            input.Flush();
            var output = worker.StandardOutput.BaseStream;
            output.ReadExactly(reply);
            if (BinaryPrimitives.ReadUInt64LittleEndian(reply) != seq || reply[8] > 14) throw new IOException();
            if (identity != null && reply[8] == 0)
            {
                output.ReadExactly(header[..2]);
                int count = BinaryPrimitives.ReadUInt16LittleEndian(header);
                if (count is < 1 or > 400) throw new IOException();
                Span<byte> bytes = stackalloc byte[count];
                output.ReadExactly(bytes);
                identity(System.Text.Encoding.ASCII.GetString(bytes));
            }
            token.ThrowIfCancellationRequested();
        }
        catch (Exception error) when (error is IOException or Win32Exception or UnauthorizedAccessException
                                      or OperationCanceledException or InvalidOperationException)
        {
            CloseWorker();
            token.ThrowIfCancellationRequested();
            if (error is InvalidOperationException) throw;
            throw new InvalidOperationException("Glide’s action engine stopped. Check the app before trying again.", error);
        }

        if (reply[8] == 1) throw new DeniedException();
        if (reply[8] == 11) throw new NoteUnverifiedException();
        if (reply[8] == 12) throw new OccupiedChatException();
        if (reply[8] == 14) throw new ForegroundException();
        if (reply[8] is 6 or 9) throw new RecipientException(reply[8] == 9);
        if (reply[8] != 0)
            throw new InvalidOperationException(reply[8] switch
            {
                2 => "The app or control changed. Select it again or refresh the app list.",
                3 => "Release the keyboard shortcut and try again.",
                5 => "This request expired. Ask again for a fresh preview.",
                7 => "There’s already a draft in this chat. I left it untouched.",
                8 => "Check the chat. I couldn’t verify the result and won’t repeat the action.",
                10 => "There’s already text there. I left it untouched.",
                13 => "Check the Teams chat. I couldn’t verify the result and won’t repeat the action.",
                _ => "Windows couldn’t complete this action."
            });
        return seq;
    }

    private static void Terminate(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
    }

    private void CloseWorker()
    {
        if (worker == null) return;
        Terminate(worker);
        worker.Dispose();
        worker = null;
    }

    public void Dispose()
    {
        stopping.Cancel();
        gate.Wait();
        try { CloseWorker(); }
        finally { gate.Release(); }
    }

    [DllImport("kernel32.dll")] private static extern ulong GetTickCount64();
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);

    // An INPUT of type mouse with no movement, button or wheel.
    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct EmptyInput { public uint Type; }
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, ref EmptyInput input, int size);
}
