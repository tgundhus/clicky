using System;
using System.Buffers.Binary;
using System.IO;

namespace Clicky;

internal static class ReplySynthesisChecks
{
    internal static void Run(string verifiedDirectory)
    {
        foreach (string language in new[] { "en", "no" })
        {
            using var voice = new ReplySynthesis(ReplyVoicePack.ModelPath(verifiedDirectory, language));
            // An ordinary vowel must keep its own ID. Unknown symbols get no extra padding.
            long[] pairs = [1, 0, 161, 0, 162, 0, 163, 0, 164, 0, 165, 0, 14, 0, 10, 0, 2];
            long[] nasal = [1, 0, 14, 0, 141, 0, 2];
            if (!voice.Encode("aɪaʊɔɪeɪoʊa.").AsSpan().SequenceEqual(pairs) ||
                !voice.Encode("ã☃").AsSpan().SequenceEqual(nasal))
                throw new Exception("Reply voice changed vowel IDs, padding or Unicode normalization.");

            foreach (string invalid in new[] { "", "☃!", new string('a', 513), new string('ã', 257) })
            {
                try { voice.Generate(invalid); }
                catch (InvalidDataException) { continue; }
                throw new Exception("The reply voice accepted invalid or oversized phonemes.");
            }

            string phrase = language == "no" ? "ˌɛːr dʉː klˈar?" : "həlˈəʊ wˈɜːld!";
            for (int i = 0; i < 2; i++)
            {
                var pcm = voice.Generate(phrase);
                if (pcm.Length is < 4410 or > 44100 * 10 || pcm.Length % 2 != 0 || pcm.AsSpan().StartsWith("RIFF"u8))
                    throw new Exception("The reply voice did not return raw 16-bit PCM.");
                int peak = 0;
                for (int j = 0; j < pcm.Length; j += 2)
                    peak = Math.Max(peak, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(j))));
                if (peak is < 32766 or > 32767) throw new Exception("The reply audio was silent or incorrectly scaled.");
            }
            voice.Dispose();
            try { voice.Generate(phrase); throw new Exception("Disposed voice remained active."); }
            catch (ObjectDisposedException) { }
        }
    }
}
