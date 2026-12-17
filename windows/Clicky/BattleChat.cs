using Accessibility;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Clicky;

internal sealed record BattleMatch(Destination Target, string DisplayName);

internal static class BattleChat
{
    private const string App = "Battle.net";
    private const string Caption = "Battle.net - Chats and Groups";
    private const string Renderer = "Chrome_RenderWidgetHostHWND";
    private static readonly SemaphoreSlim Reader = new(1, 1);

    internal static async Task<BattleMatch?> FindAsync(string recipient, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Person(recipient) || !Reader.Wait(0)) return null;
        // A hung accessibility server can outlive our wait. Keep the slot until it returns.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(1200);
        var stop = deadline.Token;
        try
        {
            return await Task.Run(() =>
            {
                try { return Unique(recipient, VisibleChats(stop)); }
                catch (Exception e) when (e is COMException or Win32Exception or InvalidOperationException or
                    UnauthorizedAccessException or ArgumentException or IOException or CryptographicException or
                    NotSupportedException or InvalidCastException) { return null; }
                finally { Reader.Release(); }
            }).WaitAsync(stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
    }

    private static bool Person(string name) => !name.StartsWith('@') && MattermostRequest.ValidRecipient(name);

    internal static BattleMatch? Unique(string recipient, IEnumerable<BattleMatch> candidates)
    {
        if (!Person(recipient)) return null;
        BattleMatch? selected = null;
        foreach (var match in candidates)
        {
            if (!Person(match.DisplayName)) return null;
            if (!match.DisplayName.Equals(recipient, StringComparison.OrdinalIgnoreCase) &&
                (recipient.Contains(' ') || !match.DisplayName.StartsWith(recipient + " ", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (selected != null || !match.DisplayName.Contains(' ')) return null;
            selected = match;
        }
        return selected;
    }

    private static IEnumerable<BattleMatch> VisibleChats(CancellationToken token)
    {
        nint window = 0;
        while ((window = FindWindowExW(0, window, "Chrome_WidgetWin_0", Caption)) != 0)
        {
            token.ThrowIfCancellationRequested();
            if (!IsWindowVisible(window) || !IsWindowEnabled(window) || Desktop.Minimized(window) ||
                DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) != 0 || cloaked != 0 ||
                GetWindowThreadProcessId(window, out int pid) == 0) continue;

            using var process = Process.GetProcessById(pid);
            if (process.MainModule?.FileName is not string path ||
                !Path.GetFileName(path).Equals(App + ".exe", StringComparison.OrdinalIgnoreCase) ||
                !ProviderExecutable.IsSignedBy(path, "Blizzard Entertainment, Inc.")) continue;

            token.ThrowIfCancellationRequested();
            nint renderer = FindWindowExW(window, 0, Renderer, null);
            if (renderer == 0 || !IsWindowVisible(renderer) || FindWindowExW(window, renderer, Renderer, null) != 0 ||
                GetWindowThreadProcessId(renderer, out int owner) == 0 || owner != pid) continue;

            string? name = ReadHeader(renderer);
            token.ThrowIfCancellationRequested();
            if (name == null || process.HasExited || GetWindowThreadProcessId(window, out owner) == 0 ||
                owner != pid || FindWindowExW(window, 0, Renderer, null) != renderer) continue;
            yield return new(new(window, pid, App), name);
        }
    }

    // This CEF window exposes only an empty pane through UI Automation. Use the direct
    // chat's MSAA controls. Never descend into the transcript (chat child 0) or read drafts.
    private static string? ReadHeader(nint renderer)
    {
        var iid = typeof(IAccessible).GUID;
        if (AccessibleObjectFromWindow(renderer, 0xfffffffc, ref iid, out var document) != 0 ||
            !HasRole(document, AccessibleRole.Document)) return null;

        var content = Child(document, 0, AccessibleRole.Application);
        var panel = Child(content, 0, AccessibleRole.Application);
        var person = Child(panel, 1, AccessibleRole.PushButton);
        if (person == null || !BoundTo(person, renderer) ||
            Child(panel, 2, AccessibleRole.Graphic) == null ||
            Child(panel, 3, AccessibleRole.StaticText) == null ||
            Child(panel, 4, AccessibleRole.PushButton)?.get_accName(0) != "Add People" ||
            Child(panel, 5, AccessibleRole.PushButton)?.get_accName(0) != "Open chat in a new window" ||
            Child(panel, 6, AccessibleRole.PushButton)?.get_accName(0) != "Join Voice Chat") return null;

        var chat = Child(panel, 7, AccessibleRole.Grouping);
        var footer = Child(chat, 1, AccessibleRole.Grouping);
        var composer = Child(footer, 0, AccessibleRole.Grouping);
        var editor = Child(composer, 0, AccessibleRole.Text);
        if (editor == null || !BoundTo(editor, renderer) ||
            (State(editor) & (AccessibleStates.Focusable | AccessibleStates.ReadOnly |
                AccessibleStates.Protected)) != AccessibleStates.Focusable) return null;
        return person.get_accName(0);
    }

    private static bool BoundTo(IAccessible control, nint renderer) =>
        WindowFromAccessibleObject(control, out nint owner) == 0 && owner == renderer;

    private static AccessibleStates State(IAccessible control) => (AccessibleStates)(int)control.get_accState(0);

    private static bool HasRole(IAccessible control, AccessibleRole role) =>
        (int)control.get_accRole(0) == (int)role &&
        (State(control) & (AccessibleStates.Unavailable | AccessibleStates.Invisible | AccessibleStates.Offscreen)) == 0;

    private static IAccessible? Child(IAccessible? parent, int index, AccessibleRole role)
    {
        object[] child = new object[1];
        return parent != null && AccessibleChildren(parent, index, 1, child, out int count) == 0 &&
            count == 1 && child[0] is IAccessible item && HasRole(item, role) ? item : null;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowExW(nint parent, nint after, string windowClass, string? title);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out int processId);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int key, out int value, int size);
    [DllImport("oleacc.dll")] private static extern int AccessibleObjectFromWindow(nint window, uint id,
        ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IAccessible control);
    [DllImport("oleacc.dll")] private static extern int AccessibleChildren(IAccessible parent, int start, int count,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] object[] children, out int found);
    [DllImport("oleacc.dll")] private static extern int WindowFromAccessibleObject(IAccessible control, out nint owner);
}
