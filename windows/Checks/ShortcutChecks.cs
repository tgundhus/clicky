using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Input;

namespace Clicky;

internal static class ShortcutChecks
{
    public static Task RunAsync()
    {
        CheckVoiceModes();
        const ModifierKeys both = ModifierKeys.Control | ModifierKeys.Shift;
        if (Shortcuts.FromKey(Key.G, both) != "Ctrl + Shift + G" ||
            Shortcuts.FromKey(Key.D8, both) != "Ctrl + Shift + 8" ||
            Shortcuts.FromKey(Key.F8, ModifierKeys.Alt) != "Alt + F8" ||
            Shortcuts.FromKey(Key.Escape, both) != null ||
            Shortcuts.FromKey(Key.C, ModifierKeys.Control) != null ||
            Shortcuts.FromKey(Key.F4, ModifierKeys.Alt) != null ||
            Shortcuts.FromKey(Key.F12, both) != null ||
            Shortcuts.FromKey(Key.Space, ModifierKeys.Windows) != null)
            throw new Exception("Unexpected shortcut recorder output.");

        // Never register a shortcut on the user's actual desktop during tests.
        var active = new Dictionary<int, (uint Modifiers, uint Key)>();
        bool Reserve(int id, uint modifiers, uint key)
        {
            if ((modifiers & 0x4000) == 0) throw new Exception("Keyboard repeat is enabled.");
            var chord = (modifiers & 7u, key);
            if (chord == (6u, 0x20u) || chord == (3u, 0x20u) || active.ContainsValue(chord)) return false;
            active.Add(id, chord);
            return true;
        }
        void Release(int id)
        {
            if (!active.Remove(id)) throw new Exception("Released another registration.");
        }

        using (var keys = new Shortcuts(Reserve, Release, "", ""))
        {
            if (keys.TypeKey != "Ctrl + Space" || keys.TalkKey != "Ctrl + Shift + G")
                throw new Exception("Unavailable defaults did not fall back.");
            if (!keys.TryChange("Alt+F8", "alt+ctrl+v", out string error))
                throw new Exception(error);
            if (keys.TryChange("Ctrl + Shift + 9", "Ctrl + Shift + Space", out error,
                    (_, _) => throw new Exception("Saved an unavailable shortcut.")) ||
                error.Length == 0 || keys.TypeKey != "Alt + F8" || keys.TalkKey != "Ctrl + Alt + V" ||
                active.Count != 2 || !active.ContainsValue((1u, 0x77u)) || !active.ContainsValue((3u, 'V')))
                throw new Exception("Conflict did not preserve both original shortcuts.");
            if (keys.TryChange("ctrl+alt+v", "Ctrl + Alt + V", out _) ||
                keys.TryChange("Ctrl + Ctrl + V", "Alt + F8", out _) ||
                keys.TryChange("Ctrl + X", "Ctrl + Shift + G", out _) ||
                keys.TryChange("Alt + Unknown", "Alt + F8", out _) ||
                keys.TryChange("Ctrl + Shift + Space", "Alt + F8", out _))
                throw new Exception("Invalid, duplicate or unavailable chord accepted.");
            if (!keys.TryChange("Ctrl + Alt + V", "Alt + F8", out _) || !keys.TryChange("Ctrl + Shift + 8", "Alt + F8", out _))
                throw new Exception("Existing shortcut could not be reused.");
            int[] originals = [.. active.Keys];
            bool FailSave(string type, string talk)
            {
                if (active.Count != 4 || !Array.TrueForAll(originals, active.ContainsKey) ||
                    type != "Ctrl + Alt + V" || talk != "Alt + F9")
                    throw new Exception("Existing shortcuts released before saving the canonical replacements.");
                return false;
            }
            if (keys.TryChange("alt+ctrl+v", "Alt+F9", out error, FailSave) || error.Length == 0 ||
                keys.TryChange("Alt+F8", "Ctrl+Shift+8", out _, (_, _) => false) ||
                keys.TypeKey != "Ctrl + Shift + 8" || keys.TalkKey != "Alt + F8" ||
                active.Count != 2 || !Array.TrueForAll(originals, active.ContainsKey))
                throw new Exception("Failed save or swap changed an active shortcut.");
            keys.ListenForStop(true);
            keys.ListenForStop(true);
            if (active.Count != 3 || !active.ContainsValue((0u, 0x1Bu))) throw new Exception("No stop shortcut.");
        }

        using (var restored = new Shortcuts(Reserve, Release, "Ctrl + Shift + Space", "Ctrl + Space"))
        {
            if (restored.TypeKey != "Ctrl + Alt + G" || restored.TalkKey != "Ctrl + Space")
                throw new Exception("Fallback took priority over the requested voice shortcut.");
        }
        bool BlockTyping(int id, uint modifiers, uint key) => key != 0x20 && key != 'G' && Reserve(id, modifiers, key);
        using (var partial = new Shortcuts(BlockTyping, Release, "", "Alt+F8"))
        {
            if (partial.TypeKey != null || partial.TalkKey != "Alt + F8") throw new Exception("Expected unbound typing.");
            try
            {
                partial.TryChange("Alt+F9", "Ctrl+Alt+V", out _, (_, _) => throw new System.IO.IOException());
                throw new Exception("Save exception lost.");
            }
            catch (System.IO.IOException) { }
            if (partial.TryChange("Alt+F9", "Ctrl+Alt+V", out _, (_, _) => false) ||
                partial.TypeKey != null || partial.TalkKey != "Alt + F8" ||
                active.Count != 1 || !active.ContainsValue((1u, 0x77u)))
                throw new Exception("Failed save replaced a partially available shortcut pair.");
            int saves = 0;
            if (!partial.TryChange("Alt+F9", "Ctrl+Alt+V", out _, (_, _) => ++saves == 1) ||
                saves != 1 || active.Count != 2 || active.ContainsValue((1u, 0x77u)) ||
                partial.TypeKey != "Alt + F9" || partial.TalkKey != "Ctrl + Alt + V")
                throw new Exception("Successful retry did not replace the active shortcuts.");
        }
        CheckPause(Reserve, Release, active);
        if (active.Count != 0) throw new Exception("Leaked shortcut registrations.");
        return Task.CompletedTask;
    }

    private static void CheckPause(Func<int, uint, uint, bool> reserve, Action<int> release,
        Dictionary<int, (uint Modifiers, uint Key)> active)
    {
        const uint all = 1u | 2u | 4u;
        using var keys = new Shortcuts(reserve, release, "Alt + F8", "Ctrl + Alt + V");
        if (keys.ReservePause() != "Ctrl + Alt + Shift + G" || !active.ContainsValue((all, 'G')) || active.Count != 3)
            throw new Exception("Pause shortcut was not reserved.");
        if (keys.TryChange("Ctrl + Alt + Shift + G", "Alt + F9", out _))
            throw new Exception("Pause chord was reused for typing.");
        keys.ListenForStop(true);
        keys.Suspend();
        keys.Suspend();
        if (!keys.Suspended || active.Count != 1 || !active.ContainsValue((all, 'G')) ||
            keys.TypeKey != "Alt + F8" || keys.TalkKey != "Ctrl + Alt + V")
            throw new Exception("Pause must release type, talk and Escape but keep the resume chord and names.");
        if (keys.TryChange("Alt + F9", "Ctrl + Alt + B", out string error) || error.Length == 0)
            throw new Exception("Shortcuts changed while paused.");
        // Another app claims the talk chord while Glide is paused.
        active.Add(-1, (3u, 'V'));
        string[] lost = keys.Resume();
        active.Remove(-1);
        if (keys.Suspended || lost is not ["Ctrl + Alt + V"] || keys.TypeKey != "Alt + F8" || keys.TalkKey != null ||
            active.Count != 2 || keys.Resume().Length != 0)
            throw new Exception("Resume must restore free chords and report the claimed one.");
        keys.Suspend();
        // Dispose while paused must only release what is still registered.
    }

    private static void CheckVoiceModes()
    {
        const string chord = "Ctrl + Shift + G";
        var prior = JsonSerializer.Deserialize<Preferences>("""{"VoiceShortcut":"Ctrl + Shift + G"}""")!;
        if (prior.VoiceToggle || prior.VoiceShortcut != chord ||
            JsonSerializer.Deserialize<Preferences>(JsonSerializer.Serialize(prior with { VoiceToggle = true })) is not
                { VoiceShortcut: chord, VoiceToggle: true })
            throw new Exception("Voice mode migration or persistence failed.");
        using var keys = new Shortcuts((_, _, _) => true, _ => { }, "Ctrl + Space", chord);
        int starts = 0, finishes = 0;
        bool listening = false;
        bool Begin() { starts++; return listening = true; }
        void Finish() { finishes++; listening = false; }
        void Press(bool toggle) => keys.PressVoice(toggle, listening, false, Begin, Finish);
        Press(false);
        keys.CheckRelease(true, Finish);
        if (!listening || finishes != 0) throw new Exception("Holding the keys ended speech.");
        keys.CheckRelease(false, Finish);
        keys.CheckRelease(false, Finish);
        if (listening || finishes != 1 || starts != 1) throw new Exception("Release did not end speech once.");
        Press(true);
        keys.CheckRelease(false, Finish);
        if (!listening || starts != 2 || finishes != 1) throw new Exception("Toggle was cut short on key-up.");
        Press(true);
        keys.PressVoice(true, false, true, Begin, Finish);
        if (listening || finishes != 2 || starts != 2) throw new Exception("Extra capture while transcribing.");
        Press(false);
        keys.EndHold();
        listening = false;
        Press(true);
        keys.CheckRelease(false, Finish);
        if (!listening || finishes != 2 || starts != 4) throw new Exception("A stale key-up ended a fresh recording.");
        listening = false; // Timeout, Escape or microphone failure resets live state.
        Press(true);
        Press(true);
        if (starts != 5 || finishes != 3 || listening) throw new Exception("Toggle drifted after cancellation.");
        keys.PressVoice(false, false, false, () => false, Finish);
        keys.CheckRelease(false, Finish);
        if (finishes != 3) throw new Exception("An unavailable microphone armed the release timer.");
        Console.WriteLine("Ctrl + Shift + G hold, toggle, interruption and settings migration passed.");
    }
}
