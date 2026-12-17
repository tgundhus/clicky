using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Clicky;

// A separate process owns the native phonemizer and neural voices. No command line
// text, shell, microphone, playback device, temporary audio or provider connection.
internal sealed class ReplyEngine : IDisposable
{
    private const int MaxBytes = 4 * 240, MaxAudio = 22050 * 2 * 45;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly SemaphoreSlim single = new(1);
    private readonly CancellationTokenSource shutdown = new();
    private Process? child;

    internal static int Run()
    {
        try
        {
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            string directory = ReplyVoicePack.DirectoryPath;
            using var lease = ReplyVoicePack.OpenVerifiedAsync(directory, default).GetAwaiter().GetResult();
            Environment.CurrentDirectory = directory;
            using var pronunciation = new ReplyPhonemes(directory);
            var voices = new Dictionary<string, ReplySynthesis>();
            try
            {
                Span<byte> header = stackalloc byte[4];
                while (true)
                {
                    int code = input.ReadByte();
                    if (code < 0) return 0;
                    string language = code switch { 1 => "no", 2 => "en", _ => throw new InvalidDataException() };
                    input.ReadExactly(header);
                    int size = BinaryPrimitives.ReadInt32LittleEndian(header);
                    if (size is < 0 or > MaxBytes) return 2;
                    byte[] data = new byte[size];
                    input.ReadExactly(data);
                    string text = Utf8.GetString(data);
                    if (text.Length > 240) return 2;
                    if (!voices.TryGetValue(language, out var model))
                        voices[language] = model = new(ReplyVoicePack.ModelPath(directory, language));
                    // An empty request only warms the selected voice.
                    byte[] audio = text.Length == 0 ? [] : model.Generate(pronunciation.Convert(language, text));
                    if (audio.Length > MaxAudio || (audio.Length & 1) != 0) return 2;
                    BinaryPrimitives.WriteInt32LittleEndian(header, audio.Length);
                    output.Write(header);
                    output.Write(audio);
                    output.Flush();
                }
            }
            finally { foreach (var voice in voices.Values) voice.Dispose(); }
        }
        catch (Exception) { return 1; }
    }

    private static Process Start()
    {
        var info = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException(), "--reply-engine")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        // Avoid forwarding credentials and third party startup hooks to the voice process.
        info.Environment.Clear();
        foreach (string key in new[] { "SystemRoot", "WINDIR", "USERPROFILE", "LOCALAPPDATA", "TEMP", "TMP" })
            if (Environment.GetEnvironmentVariable(key) is { } value) info.Environment[key] = value;
        info.Environment["PATH"] = Environment.SystemDirectory;
        var process = Process.Start(info) ?? throw new InvalidOperationException();
        _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        return process;
    }

    internal async Task<byte[]> RenderAsync(string language, string text, CancellationToken token)
    {
        if (text.Length > 240 || language is not ("no" or "en")) throw new ArgumentException("Unsupported voice input.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, token);
        await single.WaitAsync(stop.Token).ConfigureAwait(false);
        try
        {
            stop.Token.ThrowIfCancellationRequested();
            if (child is { HasExited: true }) Close();
            var worker = child ??= Start();
            stop.CancelAfter(TimeSpan.FromSeconds(12));
            using var registration = stop.Token.Register(() => Kill(worker));
            byte[] packet = new byte[5 + Utf8.GetByteCount(text)];
            packet[0] = language == "no" ? (byte)1 : (byte)2;
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(1), packet.Length - 5);
            Utf8.GetBytes(text, packet.AsSpan(5));
            var writer = worker.StandardInput.BaseStream;
            await writer.WriteAsync(packet, stop.Token).ConfigureAwait(false);
            await writer.FlushAsync(stop.Token).ConfigureAwait(false);
            var reader = worker.StandardOutput.BaseStream;
            byte[] header = new byte[4];
            await reader.ReadExactlyAsync(header, stop.Token).ConfigureAwait(false);
            int size = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (size is < 0 or > MaxAudio || (size & 1) != 0 || (size == 0) != (text.Length == 0))
                throw new InvalidDataException();
            var audio = new byte[size];
            await reader.ReadExactlyAsync(audio, stop.Token).ConfigureAwait(false);
            return audio;
        }
        catch
        {
            Close();
            token.ThrowIfCancellationRequested();
            throw;
        }
        finally { single.Release(); }
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private void Close()
    {
        if (child == null) return;
        Kill(child);
        child.Dispose();
        child = null;
    }

    public void Dispose()
    {
        shutdown.Cancel();
        if (!single.Wait(0)) return;
        try { Close(); }
        finally { single.Release(); }
    }
}
