using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Clicky;

// eSpeak owns process-wide state. Only the single-threaded reply worker uses this class.
internal sealed class ReplyPhonemes : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Initialize(int output, int bufferLength, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int options);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetVoice([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint ReadClause(ref nint text, int textMode, int phonemeMode, out int terminator);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Terminate();

    private static readonly Regex UnsafeText = new(@"[\p{Cc}\p{Cf}<>]|\[\[|\]\]");
    private static readonly Regex LanguageFlag = new(@"\([^)]*\)");
    private readonly SetVoice setVoice;
    private readonly ReadClause readClause;
    private readonly Terminate terminate;
    private nint library;

    internal ReplyPhonemes(string directory)
    {
        // Use the verified working directory for data so non-ASCII user paths never cross the native file API.
        if (!Path.IsPathFullyQualified(directory) ||
            !Path.TrimEndingDirectorySeparator(directory).Equals(Environment.CurrentDirectory, StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(Path.Combine(directory, "espeak-ng-data"))) throw new InvalidDataException();
        library = NativeLibrary.Load(Path.Combine(directory, "espeak-ng.dll"),
            typeof(ReplyPhonemes).Assembly, DllImportSearchPath.System32);
        try
        {
            var initialize = Export<Initialize>("espeak_Initialize");
            setVoice = Export<SetVoice>("espeak_SetVoiceByName");
            readClause = Export<ReadClause>("espeak_TextToPhonemesWithTerminator");
            terminate = Export<Terminate>("espeak_Terminate");
            const int synchronous = 2, doNotExit = 0x8000;
            if (initialize(synchronous, 0, ".", doNotExit) <= 0) throw new InvalidDataException();
        }
        catch
        {
            NativeLibrary.Free(library);
            throw;
        }

        T Export<T>(string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));
    }

    internal string Convert(string language, string text)
    {
        ObjectDisposedException.ThrowIf(library == 0, this);
        if (text is not { Length: > 0 and <= 240 } || UnsafeText.IsMatch(text)) throw new InvalidDataException();
        string voice = language switch { "no" => "nb", "en" => "en-gb-x-rp", _ => throw new InvalidDataException() };
        if (setVoice(voice) != 0) throw new InvalidDataException();

        // Pass only the UTF-8 encoding flag. The native API advances the input pointer one clause at a time.
        const int utf8 = 1, ipa = 2;
        var result = new StringBuilder();
        nint buffer = Marshal.StringToCoTaskMemUTF8(text);
        try
        {
            nint cursor = buffer, end = buffer + Encoding.UTF8.GetByteCount(text);
            while (cursor != 0)
            {
                nint start = cursor;
                nint output = readClause(ref cursor, utf8, ipa, out int terminator);
                if (output == 0 || (cursor != 0 && (cursor <= start || cursor > end))) throw new InvalidDataException();
                string clause = LanguageFlag.Replace(Marshal.PtrToStringUTF8(output)!, "").Trim();
                if (clause.Length == 0) continue;
                if (result.Length != 0) result.Append(' ');
                result.Append(clause);
                // eSpeak packs clause kind, intonation and pause length into the low 20 bits.
                result.Append((terminator & 0xfffff) switch
                {
                    0x80028 => ".", 0x82028 => "?", 0x8302d => "!",
                    0x41014 => ",", 0x4001e => ":", 0x4101e => ";",
                    _ => ""
                });
            }
            return result.ToString();
        }
        finally { Marshal.ZeroFreeCoTaskMemUTF8(buffer); }
    }

    public void Dispose()
    {
        if (library == 0) return;
        try { terminate(); }
        finally
        {
            NativeLibrary.Free(library);
            library = 0;
        }
    }
}
