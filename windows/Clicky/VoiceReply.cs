using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using LocalSynthesizer = Windows.Media.SpeechSynthesis.SpeechSynthesizer;

namespace Clicky;

internal sealed class VoiceReply : IDisposable
{
    private readonly ReplyEngine engine = new();
    private readonly object gate = new();
    private CancellationTokenSource? current;
    private volatile bool disposed;
    internal bool Available => !disposed;
    internal bool NeuralReady { get; private set; }
    internal bool NeuralFailed { get; private set; }

    internal async Task<bool> WarmAsync(string language, CancellationToken token)
    {
        if (!ReplyVoicePack.Installed || disposed) return false;
        try
        {
            await Task.Run(() => engine.RenderAsync(language == "en" ? "en" : "no", "", token), token);
            NeuralReady = true;
            NeuralFailed = false;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { NeuralFailed = true; NeuralReady = false; }
        return NeuralReady;
    }

    // Split at punctuation first. A long unpunctuated answer must also remain bounded.
    internal static IEnumerable<string> Phrases(string text)
    {
        text = System.Text.RegularExpressions.Regex.Replace(text, @"[\p{Cc}\p{Cf}<>\[\]*_\x60]", " ");
        text = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        while (text.Length > 0)
        {
            int end = Math.Min(230, text.Length);
            for (int i = 0; i + 1 < text.Length && i < end; i++)
            {
                if (text[i + 1] == ' ' && (text[i] is '.' or '!' or '?' || i > 80 && text[i] is ',' or ';'))
                {
                    end = i + 1;
                    break;
                }
            }
            if (end == 230 && text.Length > end && text[end] != ' ')
            {
                int space = text.LastIndexOf(' ', end - 1);
                if (space > 0) end = space;
                else if (char.IsHighSurrogate(text[end - 1])) end--;
            }
            string part = text[..end];
            if (part.Any(char.IsLetterOrDigit)) yield return part;
            text = text[end..].TrimStart();
        }
    }

    internal static string? FirstSentence(string partial)
    {
        if (partial.TrimStart().StartsWith("ACTION:", StringComparison.OrdinalIgnoreCase)) return null;
        for (int i = 0; i + 1 < partial.Length && i < 230; i++)
            if (partial[i] is '.' or '!' or '?' && char.IsWhiteSpace(partial[i + 1]) &&
                partial[..i].Any(char.IsLetter))
                return partial[..(i + 1)];
        return null;
    }

    internal async Task SpeakAsync(string text, string language, CancellationToken token,
        Action firstAudio, Task<string>? remainder = null)
    {
        if (string.IsNullOrWhiteSpace(text) || token.IsCancellationRequested || disposed) return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        lock (gate)
        {
            if (disposed) return;
            current?.Cancel();
            current = stop;
        }
        try
        {
            await Task.Run(async () =>
            {
                var ct = stop.Token;
                Task playback = Task.CompletedTask;
                bool started = false;
                async Task QueueAsync(string part)
                {
                    foreach (string phrase in Phrases(part))
                    {
                        ct.ThrowIfCancellationRequested();
                        // Keep at most one synthesized phrase ahead of the listener.
                        var wave = await SynthesizeAsync(phrase, language, ct).ConfigureAwait(false);
                        if (wave == null) return;
                        try { await playback.ConfigureAwait(false); }
                        catch { wave.Dispose(); throw; }
                        playback = PlayAsync(wave, ct, started ? null : firstAudio);
                        started = true;
                    }
                }

                try
                {
                    await QueueAsync(text).ConfigureAwait(false);
                    if (remainder != null)
                        await QueueAsync(await remainder.WaitAsync(ct).ConfigureAwait(false)).ConfigureAwait(false);
                    await playback.ConfigureAwait(false);
                }
                catch
                {
                    stop.Cancel();
                    try { await playback.ConfigureAwait(false); } catch { }
                    throw;
                }
            }, stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { lock (gate) if (current == stop) current = null; }
    }

    private async Task<WaveStream?> SynthesizeAsync(string phrase, string language, CancellationToken ct)
    {
        if (language is "no" or "en" && !NeuralFailed && (NeuralReady || ReplyVoicePack.Installed))
        {
            try
            {
                byte[] pcm = await engine.RenderAsync(language, phrase, ct).ConfigureAwait(false);
                NeuralReady = true;
                return new RawSourceWaveStream(new MemoryStream(pcm, writable: false), new WaveFormat(22050, 16, 1));
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                NeuralReady = false;
                NeuralFailed = true;
            }
        }
        ct.ThrowIfCancellationRequested();
        // OneCore includes Norwegian voices that classic desktop SAPI cannot see.
        // Never pronounce a language through an unrelated installed voice.
        var voice = LocalSynthesizer.AllVoices.FirstOrDefault(v => Matches(v.Language, language));
        if (voice == null) return null;
        using var speaker = new LocalSynthesizer { Voice = voice };
        using var speech = await speaker.SynthesizeTextToStreamAsync(phrase).AsTask(ct).ConfigureAwait(false);
        using var source = speech.AsStreamForRead();
        var bytes = new MemoryStream();
        await source.CopyToAsync(bytes, ct).ConfigureAwait(false);
        bytes.Position = 0;
        return new WaveFileReader(bytes);
    }

    internal static bool Matches(string locale, string language)
    {
        var code = locale.Split('-')[0].ToLowerInvariant();
        return language == "no" ? code is "nb" or "nn" or "no" : code == language;
    }

    private static async Task PlayAsync(WaveStream source, CancellationToken ct, Action? firstAudio)
    {
        using var audio = source;
        ct.ThrowIfCancellationRequested();
        using var player = new WaveOut { BufferMilliseconds = 40, NumberOfBuffers = 3 };
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        player.PlaybackStopped += (_, args) =>
        {
            if (args.Exception == null) done.TrySetResult();
            else done.TrySetException(args.Exception);
        };
        player.Init(audio);
        ct.ThrowIfCancellationRequested();
        player.Play();
        firstAudio?.Invoke();
        try { await done.Task.WaitAsync(ct).ConfigureAwait(false); }
        finally { player.Stop(); }
    }

    public void Stop()
    {
        lock (gate) current?.Cancel();
    }

    public void Dispose()
    {
        disposed = true;
        Stop();
        engine.Dispose();
    }
}
