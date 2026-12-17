using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Microsoft.Win32;

namespace Clicky;

internal static class Mailboxes
{
    // Accept plain mailbox addresses only. Display names, lists and URL syntax
    // don't belong in an account selector.
    private static readonly Regex Address = new(
        @"\A[A-Za-z0-9_+'-]+(?:\.[A-Za-z0-9_+'-]+)*@" +
        @"(?:[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z]{2,63}\z");

    internal static bool IsAddress(string address) =>
        address is { Length: <= 254 } && address.IndexOf('@') is > 0 and <= 64 && Address.IsMatch(address);

    // Browser profiles are checked only on an explicit request. Keep them separate so
    // they can be labeled in review and never enter automatic recognition.
    internal static Task<MailShortcut[]> BrowsersAsync(CancellationToken token) =>
        DiscoverAsync(token, TimeSpan.FromSeconds(2), BrowserProfiles);

    internal static Task<MailShortcut[]> OutlookAsync(CancellationToken token, bool includeWindow = false,
        Destination? target = null) =>
        includeWindow
            ? DiscoverAsync(token, TimeSpan.FromSeconds(2), OutlookProfiles.Read, ClassicOutlookProfiles,
                stop => ReadExclusive(stop, () => ReadPane(target ?? OutlookScan.FindWindow(), stop, new FolderPane())))
            : DiscoverAsync(token, TimeSpan.FromSeconds(2), OutlookProfiles.Read, ClassicOutlookProfiles);

    internal sealed class FolderPane
    {
        internal int Trees, Items;
        internal bool Unavailable = true;
    }

    internal static Task<MailShortcut[]> VisibleAsync(Destination target, FolderPane status, CancellationToken token,
        TimeSpan budget) => DiscoverAsync(token, budget,
            stop => ReadExclusive(stop, () => ReadPane(target, stop, status)));

    internal static async Task<MailShortcut[]> DiscoverAsync(CancellationToken token, TimeSpan budget,
        params Func<CancellationToken, IEnumerable<MailShortcut>>[] sources)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(budget);
        var stop = limit.Token;
        var tasks = sources.Select(source => Task.Run(() =>
        {
            var found = new List<MailShortcut>();
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var item in source(stop))
                {
                    if (stop.IsCancellationRequested || found.Count >= 128) break;
                    if (item.Provider is "Gmail" or "Outlook" && IsAddress(item.Address) && known.Add(item.Address))
                        found.Add(item);
                }
            }
            catch (Exception error) when (Unavailable(error) || error is ElementNotAvailableException
                or COMException or ArgumentException or InvalidOperationException or Win32Exception or OperationCanceledException
                or TimeoutException or InvalidCastException) { }
            return found;
        }, stop)).ToArray();

        // An unresponsive accessibility provider must not hold up the other results.
        try { await Task.WhenAll(tasks).WaitAsync(stop).ConfigureAwait(false); }
        catch (OperationCanceledException) { token.ThrowIfCancellationRequested(); }
        token.ThrowIfCancellationRequested();
        return tasks.Where(task => task.IsCompletedSuccessfully).SelectMany(task => task.Result)
            .DistinctBy(item => item.Address, StringComparer.OrdinalIgnoreCase)
            .OrderBy(item => item.Address, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool Unavailable(Exception error) =>
        error is UnauthorizedAccessException or SecurityException or IOException or JsonException or NotSupportedException;

    internal static MailShortcut Hint(string address, string provider) =>
        new(address[(address.LastIndexOf('@') + 1)..].ToLowerInvariant() switch
        {
            "gmail.com" or "googlemail.com" => "Gmail",
            "outlook.com" or "hotmail.com" or "live.com" or "msn.com" => "Outlook",
            _ => provider
        }, address);

    // Only read address fields on classic Outlook account records. No MAPI stores or message data.
    private static IEnumerable<MailShortcut> ClassicOutlookProfiles(CancellationToken token)
    {
        const string accountsKey = "9375CFF0413111d3B88A00104B2A6676";
        foreach (string version in new[] { "16.0", "15.0" })
        {
            using var root = Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Office\{version}\Outlook\Profiles");
            if (root == null) continue;
            foreach (string profile in root.GetSubKeyNames().Take(32))
            {
                token.ThrowIfCancellationRequested();
                using var accounts = root.OpenSubKey($@"{profile}\{accountsKey}");
                if (accounts == null) continue;
                foreach (string name in accounts.GetSubKeyNames().Take(64))
                {
                    token.ThrowIfCancellationRequested();
                    if (name.Length != 8 || !name.All(char.IsAsciiDigit)) continue;
                    using var account = accounts.OpenSubKey(name);
                    if (account == null) continue;
                    foreach (string field in new[] { "Email", "SMTP Address" })
                    {
                        object? value = account.GetValue(field, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                        if (AccountAddress(value) is not string address) continue;
                        yield return Hint(address, "Outlook");
                        break;
                    }
                }
            }
        }
    }

    internal static string? AccountAddress(object? value)
    {
        string? text = value switch
        {
            string address => address,
            byte[] bytes when bytes.Length <= 512 && bytes.Length % 2 == 0 =>
                Encoding.Unicode.GetString(bytes).TrimEnd('\0'),
            _ => null
        };
        return text != null && IsAddress(text) ? text : null;
    }

    private static int readingOutlook;

    // UI Automation can outlive WaitAsync. Keep this lease on the worker, across all scan paths.
    internal static MailShortcut[] ReadExclusive(CancellationToken token, Func<MailShortcut[]> read)
    {
        token.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref readingOutlook, 1) != 0) return [];
        try
        {
            var headings = read();
            token.ThrowIfCancellationRequested();
            return headings;
        }
        finally { Volatile.Write(ref readingOutlook, 0); }
    }

    private static MailShortcut[] ReadPane(Destination target, CancellationToken token, FolderPane status)
    {
        using var process = OutlookScan.Verify(target);
        if (process == null || IsIconic(target.Window)) return [];
        var window = AutomationElement.FromHandle(target.Window);
        if (window.Current.ProcessId != target.ProcessId) return [];
        var headings = Headings(window, token, status).Take(128).ToArray();
        token.ThrowIfCancellationRequested();
        if (!OutlookScan.OwnsWindow(target) || IsIconic(target.Window)) return [];
        status.Unavailable = false;
        return headings;
    }

    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);

    internal static string? HeadingAddress(string label)
    {
        if (label.Length > 350) return null;
        string clean = label.Replace("\u200e", "").Replace("\u200f", "").Trim();
        if (IsAddress(clean)) return clean;
        var match = Regex.Match(clean, @"\A(?:(?:account|mailbox|postboks|konto)\s*[-:–]?\s+)?(?<address>[^\s,()<>]+@[^\s,()<>]+)(?:[, ]+\(?[0-9]+(?: (?:unread(?: items?)?|uleste))?\)?)?\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        string address = match.Groups["address"].Value;
        return IsAddress(address) ? address : null;
    }

    internal static IEnumerable<MailShortcut> Headings(AutomationElement window, CancellationToken token, FolderPane? status = null)
    {
        // A visible tree in a message or add-in is not a folder pane. Unknown layouts fail closed.
        string[] labels = ["Folder pane", "Folder list", "Mail folders", "Folders", "Mappeliste", "Mapper", "Mapperute", "E-postmapper"];
        var paneNames = new OrCondition(labels.Select(label => new PropertyCondition(
            AutomationElement.NameProperty, label, PropertyConditionFlags.IgnoreCase)).ToArray());
        var treeRole = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Tree);
        var pane = new AndCondition(treeRole, paneNames, new PropertyCondition(AutomationElement.IsPasswordProperty, false));
        token.ThrowIfCancellationRequested();
        var tree = window.FindFirst(TreeScope.Descendants, pane);
        if (tree == null || !InFolderArea(tree, window, token)) yield break;
        if (status != null) status.Trees++;
        // Keep hidden items in the walk so that their children cannot be promoted to account rows.
        var headings = new TreeWalker(new OrCondition(treeRole,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem)));
        int remaining = 256;
        for (var heading = headings.GetFirstChild(tree); heading != null; heading = headings.GetNextSibling(heading))
        {
            token.ThrowIfCancellationRequested();
            if (remaining-- == 0) break;
            if (heading.Current.ControlType != ControlType.TreeItem || heading.Current.IsOffscreen || heading.Current.IsPassword) continue;
            if (status != null) status.Items++;
            if (HeadingAddress(heading.Current.Name) is string address) yield return Hint(address, "Outlook");
        }
    }

    private static bool InFolderArea(AutomationElement tree, AutomationElement window, CancellationToken token)
    {
        // New Outlook can host its whole interface in a WebView. Do not accept a tree in
        // a second, embedded document or a message row, even if its label matches.
        bool document = false;
        var current = tree;
        for (int depth = 0; depth < 32; depth++)
        {
            token.ThrowIfCancellationRequested();
            current = TreeWalker.RawViewWalker.GetParent(current);
            if (current == null) break;
            if (Automation.Compare(current, window)) return true;
            var role = current.Current.ControlType;
            if (role == ControlType.ListItem || role == ControlType.DataItem || role == ControlType.Edit ||
                role == ControlType.TreeItem || role == ControlType.Tree || role == ControlType.Table) break;
            if (role == ControlType.Document)
            {
                if (document) break;
                document = true;
            }
        }
        return false;
    }

    private static IEnumerable<MailShortcut> BrowserProfiles(CancellationToken token)
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local) || local.StartsWith(@"\\")) yield break;
        foreach (var (path, provider) in new[]
        {
            (@"Google\Chrome\User Data", "Gmail"), (@"BraveSoftware\Brave-Browser\User Data", "Gmail"),
            (@"Microsoft\Edge\User Data", "Outlook")
        })
        {
            string root = local;
            foreach (string component in path.Split('\\'))
            {
                root = Path.Combine(root, component);
                if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                {
                    root = "";
                    break;
                }
            }
            // Use fixed local paths only, never a path obtained from profile data.
            if (root.Length == 0) continue;
            foreach (string file in new[] { "Local State", @"Default\Preferences" }
                .Concat(Enumerable.Range(1, 32).Select(number => $@"Profile {number}\Preferences")))
            {
                token.ThrowIfCancellationRequested();
                string location = Path.Combine(root, file);
                string directory = Path.GetDirectoryName(location)!;
                MailShortcut[] hints;
                try
                {
                    if (!Directory.Exists(directory)
                        || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0
                        || !File.Exists(location) || (File.GetAttributes(location) & FileAttributes.ReparsePoint) != 0) continue;
                    using var input = File.Open(location, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    long length = input.Length;
                    if (length is 0 or > 4194304) continue;
                    byte[] data = new byte[(int)length];
                    try
                    {
                        input.ReadExactly(data);
                        hints = BrowserHints(data, file == "Local State", provider);
                    }
                    finally { Array.Clear(data); }
                }
                catch (Exception error) when (Unavailable(error)) { continue; }
                foreach (var hint in hints) yield return hint;
            }
        }
    }

    internal static bool ReadField(ref Utf8JsonReader reader, ReadOnlySpan<byte> property)
    {
        if (reader.TokenType != JsonTokenType.StartObject) return false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals(property)) return reader.Read();
            reader.Skip();
        }
        return false;
    }

    // Read only account fields. A profile with an unexpected schema must not mask other accounts.
    internal static MailShortcut[] BrowserHints(ReadOnlySpan<byte> data, bool state, string provider)
    {
        if (data.StartsWith("\uFEFF"u8)) data = data[3..];
        var reader = new Utf8JsonReader(data);
        if (!reader.Read()) return [];
        if (state)
        {
            if (!ReadField(ref reader, "profile"u8) || !ReadField(ref reader, "info_cache"u8)
                || reader.TokenType != JsonTokenType.StartObject) return [];
        }
        else if (!ReadField(ref reader, "account_info"u8) || reader.TokenType != JsonTokenType.StartArray) return [];

        var hints = new List<MailShortcut>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read() && reader.TokenType is not (JsonTokenType.EndObject or JsonTokenType.EndArray))
        {
            if (state && !reader.Read()) break; // Skip the profile key.
            var item = reader;
            if (ReadField(ref item, state ? "user_name"u8 : "email"u8) && item.TokenType == JsonTokenType.String
                && item.ValueSpan.Length <= 254 * 6)
            {
                string? address;
                try { address = item.GetString(); }
                catch (InvalidOperationException) { address = null; } // Invalid Unicode in this one profile.
                if (address != null && IsAddress(address) && seen.Add(address)) hints.Add(Hint(address, provider));
            }
            reader.Skip();
            if (hints.Count == 128) break;
        }
        while (reader.Read()) { } // Reject truncated or concurrently rewritten files.
        return hints.ToArray();
    }

    internal static string InboxUrl(string provider, string address)
    {
        if (!IsAddress(address)) throw new ArgumentException("Enter one email address.", nameof(address));

        // Account selection is a hint. The browser may still ask the user to sign in or switch.
        string domain = address[(address.IndexOf('@') + 1)..].ToLowerInvariant();
        string inbox = provider?.ToLowerInvariant() switch
        {
            "gmail" => "https://mail.google.com/mail/?authuser=",
            "outlook" when domain is "outlook.com" or "hotmail.com" or "live.com" or "msn.com" =>
                "https://outlook.live.com/mail/?login_hint=",
            "outlook" => "https://outlook.office.com/owa/?path=/mail&login_hint=",
            _ => throw new ArgumentException("Choose Gmail or Outlook.", nameof(provider))
        };
        return inbox + Uri.EscapeDataString(address);
    }
}
