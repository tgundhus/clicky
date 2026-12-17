using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;
using FilePath = System.IO.Path;

namespace Clicky;

internal readonly record struct ClientBinary(string Path, ulong Volume, Guid FileId, long Size, DateTime Modified);

// Keep this lease through Process.Start. Release immediately afterwards so the CLI can update itself.
internal sealed class ProviderExecutable : IDisposable
{
    private readonly List<SafeFileHandle> handles = [];
    internal string Path { get; }
    private ProviderExecutable(string path) => Path = path;

    internal ClientBinary Identity()
    {
        var file = handles[^1];
        // A replacement can preserve timestamps and length. Filesystems without a stable
        // file ID can still launch verified clients but must repeat the status checks.
        if (!GetFileInformationByHandleEx(file, 18, out FileIdInfo info, 24)) info.Id = Guid.NewGuid();
        return new(Path, info.Volume, info.Id, RandomAccess.GetLength(file), File.GetLastWriteTimeUtc(file));
    }

    public void Dispose()
    {
        for (int i = handles.Count - 1; i >= 0; i--) handles[i].Dispose();
        handles.Clear();
    }

    internal static ProviderExecutable? Find(string id, string? customPath = null)
    {
        string publisher = id switch
        {
            "codex" => "OpenAI OpCo, LLC",
            "claude" => "Anthropic, PBC",
            _ => throw new InvalidOperationException("Choose Codex or Claude Code.")
        };
        bool custom = !string.IsNullOrWhiteSpace(customPath);
        IEnumerable<string> candidates = custom ? [customPath!] : Candidates(id).Distinct(StringComparer.OrdinalIgnoreCase);
        bool untrusted = false;
        foreach (string path in candidates)
        {
            ProviderExecutable? lease = null;
            try
            {
                lease = Open(path);
                if (lease == null) continue;
                if (!lease.Verify(publisher))
                {
                    untrusted = true;
                    continue;
                }
                var verified = lease;
                lease = null;
                return verified;
            }
            catch (CryptographicException) { untrusted = true; }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // A missing or unusable PATH entry must not mask a valid installation.
            }
            finally { lease?.Dispose(); }
        }
        if (untrusted) throw new InvalidOperationException($"Couldn’t verify the signature from {publisher}. Reinstall {id}.");
        if (custom) throw new InvalidOperationException($"Choose the full path to a local {id} .exe file.");
        return null;
    }

    private static IEnumerable<string> Candidates(string id)
    {
        const Environment.SpecialFolderOption options = Environment.SpecialFolderOption.DoNotVerify;
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, options);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, options);
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles, options);
        string file = id + ".exe";
        if (id == "claude") yield return FilePath.Combine(home, @".local\bin", file);
        foreach (string root in new[] { FilePath.Combine(local, "Programs"), programs })
        {
            if (id == "codex")
            {
                yield return FilePath.Combine(root, @"OpenAI\Codex\bin", file);
                yield return FilePath.Combine(root, "Codex", file);
            }
            else
            {
                yield return FilePath.Combine(root, @"Anthropic\Claude Code", file);
                yield return FilePath.Combine(root, "Claude Code", file);
            }
        }
        if (id == "codex")
        {
            yield return FilePath.Combine(home, @".codex\packages\standalone\current\bin", file);
            yield return FilePath.Combine(home, @".local\bin", file);
        }
        yield return FilePath.Combine(local, @"Microsoft\WinGet\Links", file);
        yield return FilePath.Combine(programs, @"WinGet\Links", file);
        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.TrimEntries))
        {
            var directory = entry.Trim('"');
            if (FilePath.IsPathFullyQualified(directory)) yield return FilePath.Combine(directory, file);
        }
    }

    private static ProviderExecutable? Open(string path, int linksRemaining = 8)
    {
        if (path.Length is < 7 or > 32767 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            path[2] != '\\' || path.AsSpan(2).Contains(':') || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            new DriveInfo(path[..3]).DriveType != DriveType.Fixed || FilePath.GetFullPath(path) != path)
            return null;

        var lease = new ProviderExecutable(path);
        bool keep = false;
        try
        {
            // Open each component without following junctions. Deny rename of ancestors as well
            // as replacement of the file between WinVerifyTrust and CreateProcess.
            string current = path[..3];
            foreach (string part in path[3..].Split('\\'))
            {
                if (part.Length == 0 || part[^1] is ' ' or '.' || part.IndexOfAny(FilePath.GetInvalidFileNameChars()) >= 0)
                    return null;
                current = FilePath.Combine(current, part);
                bool file = current == path;
                const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
                var handle = CreateFileW(current, file ? 0x80000000u : 1u, file ? FileShare.Read : FileShare.ReadWrite,
                    0, FileMode.Open, openReparsePoint | (file ? 0 : backupSemantics), 0);
                lease.handles.Add(handle);
                if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, 9, out AttributeTag info, 8)) return null;
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    // Codex uses directory junctions and WinGet uses file symlinks. Resolve one
                    // hop at a time, then validate, lock and launch the local target itself.
                    if (linksRemaining == 0 || info.Tag is not (0xA000000C or 0xA0000003)) return null;
                    FileSystemInfo link = file ? new FileInfo(current) : new DirectoryInfo(current);
                    if (link.LinkTarget is not string target) return null;
                    var resolved = FilePath.IsPathRooted(target) ? target :
                        FilePath.GetFullPath(target, FilePath.GetDirectoryName(current)!);
                    return Open(resolved + path[current.Length..], linksRemaining - 1);
                }
                if (info.Attributes.HasFlag(FileAttributes.Directory) == file) return null;
            }
            keep = true;
            return lease;
        }
        finally { if (!keep) lease.Dispose(); }
    }

    internal static bool IsSignedBy(string path, string publisher)
    {
        using var file = Open(path, linksRemaining: 0);
        return file?.Verify(publisher) == true;
    }

    private bool Verify(string publisher)
    {
        var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
        var file = new TrustFile
        {
            Size = Marshal.SizeOf<TrustFile>(), Name = Path, File = handles[^1].DangerousGetHandle()
        };
        var trust = new TrustData
        {
            Size = Marshal.SizeOf<TrustData>(), UiChoice = 2, UnionChoice = 1, StateAction = 1,
            Flags = 0x1000 | 0x10, // WTD_CACHE_ONLY_URL_RETRIEVAL | WTD_REVOCATION_CHECK_NONE
            File = Marshal.AllocHGlobal(file.Size)
        };
        try
        {
            Marshal.StructureToPtr(file, trust.File, false);
            try
            {
                if (WinVerifyTrust(-1, ref action, ref trust) != 0 || trust.State == 0) return false;
                // Inspect the signer Windows actually trusted, never another embedded signature.
                var data = WTHelperProvDataFromStateData(trust.State);
                var signer = data == 0 ? 0 : WTHelperGetProvSignerFromChain(data, 0, false, 0);
                var leaf = signer == 0 ? 0 : WTHelperGetProvCertFromChain(signer, 0);
                if (leaf == 0) return false;
                // CRYPT_PROVIDER_CERT begins with DWORD cbStruct and aligned PCCERT_CONTEXT pCert.
                using var certificate = new X509Certificate2(Marshal.ReadIntPtr(leaf, IntPtr.Size));
                return certificate.SubjectName.EnumerateRelativeDistinguishedNames()
                    .Where(rdn => !rdn.HasMultipleElements && rdn.GetSingleElementType().Value == "2.5.4.3")
                    .Select(rdn => rdn.GetSingleElementValue()).SequenceEqual([publisher]);
            }
            finally
            {
                trust.StateAction = 2; // WTD_STATEACTION_CLOSE
                WinVerifyTrust(-1, ref action, ref trust);
                Marshal.DestroyStructure<TrustFile>(trust.File);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(trust.File);
            GC.KeepAlive(handles);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag { internal FileAttributes Attributes; internal uint Tag; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo { internal ulong Volume; internal Guid Id; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFile
    {
        internal int Size;
        internal string Name;
        internal nint File, Subject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        internal int Size;
        internal nint Policy, Client;
        internal int UiChoice, RevocationChecks, UnionChoice;
        internal nint File;
        internal int StateAction;
        internal nint State, Url;
        internal int Flags, UiContext;
        internal nint SignatureSettings;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, nint security,
        FileMode mode, uint flags, nint template);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int type, out AttributeTag info, int size);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int type, out FileIdInfo info, int size);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll")]
    private static extern int WinVerifyTrust(nint window, ref Guid action, ref TrustData data);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll")]
    private static extern nint WTHelperProvDataFromStateData(nint state);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll")]
    private static extern nint WTHelperGetProvSignerFromChain(nint data, int index, bool countersigner, int counterIndex);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("wintrust.dll")]
    private static extern nint WTHelperGetProvCertFromChain(nint signer, int index);
}
