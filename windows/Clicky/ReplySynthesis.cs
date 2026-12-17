using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;

namespace Clicky;

// The reply process owns one warm session per verified, single-speaker voice.
internal sealed class ReplySynthesis : IDisposable
{
    private const int MaxIpa = 512;
    private readonly InferenceSession session;
    private readonly Dictionary<string, long> symbols = new(StringComparer.Ordinal);
    private readonly float[] scales;
    private bool disposed;

    internal ReplySynthesis(string absoluteOnnxModelPath)
    {
        if (!Path.IsPathFullyQualified(absoluteOnnxModelPath)) throw new ArgumentException("Expected an absolute voice path.");
        using var file = File.OpenRead(absoluteOnnxModelPath + ".json");
        using var config = JsonDocument.Parse(file);
        var voice = config.RootElement;
        if (!Version.TryParse(voice.GetProperty("piper_version").GetString(), out var version) || version < new Version(1, 5) ||
            voice.GetProperty("audio").GetProperty("sample_rate").GetInt32() != 22050 ||
            voice.GetProperty("num_speakers").GetInt32() != 1 || voice.GetProperty("phoneme_type").GetString() != "espeak")
            throw new InvalidDataException("Unsupported reply voice.");

        var inference = voice.GetProperty("inference");
        scales = [
            inference.GetProperty("noise_scale").GetSingle(),
            inference.GetProperty("length_scale").GetSingle(),
            inference.GetProperty("noise_w").GetSingle()
        ];
        int count = voice.GetProperty("num_symbols").GetInt32();
        foreach (var entry in voice.GetProperty("phoneme_id_map").EnumerateObject())
        {
            // Both pinned voices use one ID per symbol, including their five vowel pairs.
            if (entry.Name.Length is < 1 or > 2 || entry.Value.GetArrayLength() != 1)
                throw new InvalidDataException("Unsupported voice symbol.");
            long id = entry.Value[0].GetInt64();
            if (id < 0 || id >= count) throw new InvalidDataException("Invalid voice symbol.");
            symbols.Add(entry.Name, id);
        }

        using var options = new SessionOptions { IntraOpNumThreads = Math.Min(Environment.ProcessorCount, 4) };
        options.AddSessionConfigEntry("session.force_spinning_stop", "1");
        session = new InferenceSession(absoluteOnnxModelPath, options);
    }

    internal byte[] Generate(string ipa)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        long[] ids = Encode(ipa);
        using var input = OrtValue.CreateTensorValueFromMemory(ids, [1, ids.Length]);
        using var lengths = OrtValue.CreateTensorValueFromMemory(new long[] { ids.Length }, [1]);
        using var parameters = OrtValue.CreateTensorValueFromMemory(scales, [3]);
        using var run = new RunOptions();
        using var output = session.Run(run, ["input", "input_lengths", "scales"], [input, lengths, parameters], ["output"]);
        return Pcm(output[0].GetTensorDataAsSpan<float>());
    }

    internal long[] Encode(string ipa)
    {
        if (string.IsNullOrWhiteSpace(ipa) || ipa.Length > MaxIpa) throw new InvalidDataException("Invalid voice input.");
        var text = ipa.Normalize(NormalizationForm.FormD).AsSpan();
        if (text.Length > MaxIpa) throw new InvalidDataException("Voice input too long.");

        long pad = symbols["_"];
        var ids = new List<long>(text.Length * 2 + 3) { symbols["^"], pad };
        var lookup = symbols.GetAlternateLookup<ReadOnlySpan<char>>();
        bool hasSpeech = false;
        while (!text.IsEmpty)
        {
            // Match diphthongs before individual vowels. Piper skips unmapped IPA marks
            // without inserting padding, so an unknown accent cannot lengthen the phrase.
            char first = text[0];
            int width = 1;
            if (text.Length >= 2 && lookup.TryGetValue(text[..2], out long id)) width = 2;
            else if (first is '^' or '$' or '_' || !lookup.TryGetValue(text[..1], out id))
            {
                text = text[1..];
                continue;
            }
            hasSpeech |= char.IsLetterOrDigit(first);
            ids.Add(id);
            ids.Add(pad);
            text = text[width..];
        }
        if (!hasSpeech) throw new InvalidDataException("No voiced phonemes.");
        ids.Add(symbols["$"]);
        return ids.ToArray();
    }

    private static byte[] Pcm(ReadOnlySpan<float> samples)
    {
        if (samples.Length is 0 or > 22050 * 45) throw new InvalidDataException("Invalid voice duration.");
        float peak = 0;
        foreach (float sample in samples) peak = Math.Max(peak, Math.Abs(sample));
        if (!float.IsFinite(peak) || peak < 1e-8f) throw new InvalidDataException("Invalid voice samples.");

        byte[] pcm = new byte[samples.Length * 2];
        float gain = short.MaxValue / peak;
        for (int i = 0; i < samples.Length; i++)
        {
            float sample = Math.Clamp(samples[i] * gain, -short.MaxValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)sample);
        }
        return pcm;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        session.Dispose();
    }
}
