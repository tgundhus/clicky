using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Clicky;

internal sealed class Shortcuts : IDisposable
{
    private const int StopId = 1;
    private const uint NoRepeat = 0x4000;
    // Three modifiers keep Pause clear of editing chords and of AltGr + letter on Nordic layouts.
    private const string PauseDefault = "Ctrl + Alt + Shift + G", PauseFallback = "Ctrl + Alt + Shift + P";
    private readonly Func<int, uint, uint, bool> register;
    private readonly Action<int> unregister;
    private readonly DispatcherTimer release = new() { Interval = TimeSpan.FromMilliseconds(12) };
    private readonly HwndSource? source;
    private readonly HwndSourceHook? hook;
    private int nextId = StopId + 1;
    private bool escapeRegistered, suspended;
    private Binding? typing, talking, pausing;

    private sealed record Binding(int Id, string Name, uint KeyCode, ModifierKeys Modifiers)
    {
        public bool Held() => GetAsyncKeyState((int)KeyCode) < 0 &&
            (!Modifiers.HasFlag(ModifierKeys.Control) || GetAsyncKeyState(0x11) < 0) &&
            (!Modifiers.HasFlag(ModifierKeys.Alt) || GetAsyncKeyState(0x12) < 0) &&
            (!Modifiers.HasFlag(ModifierKeys.Shift) || GetAsyncKeyState(0x10) < 0);
    }

    public string? TypeKey => typing?.Name;
    public string? TalkKey => talking?.Name;
    public string? PauseKey => pausing?.Name;
    public bool Suspended => suspended;

    // Windows consumes registered shortcuts before WPF's key recorder can see them.
    public Action<string>? Recording { get; set; }

    public Shortcuts(IntPtr handle, Action toggle, Action voiceKey, Action finish, Action stop, Action capture,
        Action pause, string type = "", string talk = "") : this(
            (id, modifiers, key) => RegisterHotKey(handle, id, modifiers, key),
            id => UnregisterHotKey(handle, id), type, talk)
    {
        source = HwndSource.FromHwnd(handle);
        hook = Receive;
        source.AddHook(hook);
        ReservePause();

        IntPtr Receive(IntPtr window, int message, IntPtr parameter, IntPtr data, ref bool handled)
        {
            if (message == 0x21) capture(); // WM_MOUSEACTIVATE precedes the focus change.
            if (message != 0x312) return IntPtr.Zero;
            int id = parameter.ToInt32();
            handled = true;
            if (id == pausing?.Id)
            {
                if (Recording == null) pause();
            }
            // A WM_HOTKEY queued just before Suspend must not wake a paused Glide.
            else if (suspended) { }
            else if (id == StopId && escapeRegistered) stop();
            else if (id == typing?.Id)
            {
                if (Recording is { } record) record(typing.Name);
                else toggle();
            }
            else if (id == talking?.Id)
            {
                if (Recording is { } record) record(talking.Name);
                else voiceKey();
            }
            return IntPtr.Zero;
        }

        release.Tick += (_, _) => CheckRelease(talking?.Held() == true, finish);
    }

    // WM_HOTKEY already suppresses repeats. The actual capture state also covers
    // microphone clicks, device failure, Escape and the recording time limit.
    internal void PressVoice(bool toggle, bool listening, bool finishing, Func<bool> start, Action finish)
    {
        if (release.IsEnabled || toggle && finishing) return;
        if (listening)
        {
            if (toggle) finish();
            return;
        }
        if (start() && !toggle) release.Start();
    }

    internal void CheckRelease(bool held, Action finish)
    {
        if (!release.IsEnabled || held) return;
        release.Stop();
        finish();
    }

    internal void EndHold() => release.Stop();

    internal Shortcuts(Func<int, uint, uint, bool> register, Action<int> unregister, string type, string talk)
    {
        this.register = register;
        this.unregister = unregister;
        // Reserve both preferences before a fallback can claim either.
        typing = Reserve(Parse(type));
        talking = Reserve(Parse(talk));
        typing ??= Reserve(Parse("Ctrl + Space")) ?? Reserve(Parse("Ctrl + Alt + G"));
        talking ??= Reserve(Parse("Ctrl + Shift + Space")) ?? Reserve(Parse("Ctrl + Alt + Space"))
            ?? Reserve(Parse("Ctrl + Shift + G"));
    }

    public static string? FromKey(Key key, ModifierKeys modifiers)
    {
        const ModifierKeys supported = ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift;
        if ((modifiers & ~supported) != 0 || modifiers is ModifierKeys.None or ModifierKeys.Shift)
            return null;
        bool single = modifiers is ModifierKeys.Control or ModifierKeys.Alt;
        if (key is >= Key.A and <= Key.Z or >= Key.D0 and <= Key.D9)
        {
            // Don't steal common editing combinations like Ctrl+C or Alt+F.
            if (single) return null;
        }
        else if (key is >= Key.F1 and <= Key.F11)
        {
            if (single && key == Key.F4) return null;
        }
        else if (key != Key.Space || modifiers == ModifierKeys.Alt) return null;

        string keyName = key is >= Key.D0 and <= Key.D9 ? key.ToString()[1..] : key.ToString();
        return (modifiers.HasFlag(ModifierKeys.Control) ? "Ctrl + " : "") +
               (modifiers.HasFlag(ModifierKeys.Alt) ? "Alt + " : "") +
               (modifiers.HasFlag(ModifierKeys.Shift) ? "Shift + " : "") + keyName;
    }

    private static Binding? Parse(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        string[] parts = input.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length is < 2 or > 4) return null;
        ModifierKeys modifiers = ModifierKeys.None;
        foreach (string part in parts[..^1])
        {
            ModifierKeys modifier = part.ToUpperInvariant() switch
            {
                "CTRL" => ModifierKeys.Control,
                "ALT" => ModifierKeys.Alt,
                "SHIFT" => ModifierKeys.Shift,
                _ => ModifierKeys.None
            };
            if (modifiers.HasFlag(modifier)) return null;
            modifiers |= modifier;
        }
        string keyName = parts[^1];
        if (keyName.Length == 1 && char.IsAsciiDigit(keyName[0])) keyName = "D" + keyName;
        if (!Enum.TryParse<Key>(keyName, true, out var key) ||
            !key.ToString().Equals(keyName, StringComparison.OrdinalIgnoreCase)) return null;
        string? name = FromKey(key, modifiers);
        return name == null ? null : new Binding(0, name, (uint)KeyInterop.VirtualKeyFromKey(key), modifiers);
    }

    // Kept registered while paused so the same chord resumes Glide.
    internal string? ReservePause() => (pausing ??= Reserve(Parse(PauseDefault)) ?? Reserve(Parse(PauseFallback)))?.Name;

    // Release the type and talk chords to other apps without forgetting them.
    internal void Suspend()
    {
        if (suspended) return;
        release.Stop();
        ListenForStop(false);
        if (typing != null) unregister(typing.Id);
        if (talking != null) unregister(talking.Id);
        suspended = true;
    }

    // Returns the chords another app claimed while Glide was paused.
    internal string[] Resume()
    {
        if (!suspended) return [];
        suspended = false;
        var lost = new List<string>();
        Binding? Restore(Binding? binding)
        {
            if (binding == null || register(binding.Id, (uint)binding.Modifiers | NoRepeat, binding.KeyCode)) return binding;
            lost.Add(binding.Name);
            return null;
        }
        typing = Restore(typing);
        talking = Restore(talking);
        return [.. lost];
    }

    private Binding? Reserve(Binding? binding)
    {
        if (binding == null || binding.Name == TypeKey || binding.Name == TalkKey || binding.Name == PauseKey) return null;
        // Distinct registration IDs prevent a queued WM_HOTKEY from firing a replacement shortcut.
        do
        {
            if (nextId > 0xBFFF) nextId = StopId + 1;
            binding = binding with { Id = nextId++ };
        } while (binding.Id == typing?.Id || binding.Id == talking?.Id || binding.Id == pausing?.Id);
        return register(binding.Id, (uint)binding.Modifiers | NoRepeat, binding.KeyCode) ? binding : null;
    }

    public bool TryChange(string type, string talk, out string error, Func<string, string, bool>? save = null)
    {
        error = "";
        if (suspended)
        {
            error = "Resume Glide first.";
            return false;
        }
        if (release.IsEnabled)
        {
            error = "Release the voice shortcut first.";
            return false;
        }
        var requestedType = Parse(type);
        var requestedTalk = Parse(talk);
        if (requestedType == null || requestedTalk == null || requestedType.Name == requestedTalk.Name)
        {
            error = "Choose two different shortcuts. Try Ctrl + Alt + V or Alt + F8.";
            return false;
        }

        // Keep the originals reserved through the disk write. A released key may
        // be claimed by another app before we can recover from a failed save.
        Binding? Acquire(Binding requested) => requested.Name == TypeKey ? typing :
            requested.Name == TalkKey ? talking : Reserve(requested);
        void ReleaseUnused(Binding? binding)
        {
            if (binding != null && binding != typing && binding != talking) unregister(binding.Id);
        }
        Binding? stagedType = null, stagedTalk = null;
        try
        {
            stagedType = Acquire(requestedType);
            stagedTalk = stagedType == null ? null : Acquire(requestedTalk);
            if (stagedType == null || stagedTalk == null)
            {
                error = $"{(stagedType == null ? requestedType.Name : requestedTalk.Name)} is unavailable. Choose another shortcut.";
                return false;
            }
            if (save != null && !save(stagedType.Name, stagedTalk.Name))
            {
                error = "Windows couldn’t save the changes. Your shortcuts are unchanged.";
                return false;
            }
            (typing, stagedType) = (stagedType, typing);
            (talking, stagedTalk) = (stagedTalk, talking);
            return true;
        }
        finally
        {
            // Release discarded candidates on failure or superseded keys on success.
            ReleaseUnused(stagedType);
            ReleaseUnused(stagedTalk);
        }
    }

    public void ListenForStop(bool active)
    {
        if (active && !escapeRegistered) escapeRegistered = register(StopId, NoRepeat, 0x1B);
        if (!active && escapeRegistered)
        {
            unregister(StopId);
            escapeRegistered = false;
        }
    }

    public void Dispose()
    {
        release.Stop();
        if (source is { IsDisposed: false } && hook != null) source.RemoveHook(hook);
        ListenForStop(false);
        if (!suspended && typing != null) unregister(typing.Id);
        if (!suspended && talking != null) unregister(talking.Id);
        if (pausing != null) unregister(pausing.Id);
        typing = talking = pausing = null;
    }

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr window, int id);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
}
