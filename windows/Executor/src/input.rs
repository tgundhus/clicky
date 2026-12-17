use crate::{Failure, Target};
use serde::Deserialize;
use std::{thread, time::Duration};
use windows::Win32::Foundation::{HANDLE, HWND, LPARAM, POINT, WPARAM};
use windows::Win32::System::Threading::{
    OpenProcess, PROCESS_NAME_WIN32, PROCESS_QUERY_LIMITED_INFORMATION, QueryFullProcessImageNameW,
};
use windows::Win32::UI::Input::KeyboardAndMouse::{
    GetAsyncKeyState, INPUT, INPUT_0, INPUT_KEYBOARD, KEYBD_EVENT_FLAGS, KEYBDINPUT,
    KEYEVENTF_EXTENDEDKEY, KEYEVENTF_KEYUP, SendInput, VIRTUAL_KEY, VK_ADD, VK_CONTROL, VK_F,
    VK_LEFT, VK_LWIN, VK_MENU, VK_R, VK_RIGHT, VK_RWIN, VK_SHIFT, VK_SUBTRACT, VK_T, VK_TAB,
};
use windows::Win32::UI::WindowsAndMessaging::{
    GA_ROOT, GUI_INMENUMODE, GUI_INMOVESIZE, GUI_POPUPMENUMODE, GUI_SYSTEMMENUMODE, GUITHREADINFO,
    GetAncestor, GetClassNameW, GetCursorPos, GetGUIThreadInfo, GetWindowThreadProcessId,
    PostMessageW, WM_MOUSEWHEEL, WindowFromPoint,
};
use windows::core::{Owned, PWSTR};

#[derive(Clone, Copy, Debug, Deserialize)]
#[serde(rename_all = "snake_case")]
pub(crate) enum Shortcut {
    ScrollUp,
    ScrollDown,
    NextTab,
    PreviousTab,
    ZoomIn,
    ZoomOut,
    Back,
    Forward,
    NewTab,
    Find,
    Reload,
}

enum Gesture {
    Wheel(i16),
    Keys(&'static [VIRTUAL_KEY]),
}

fn gesture(action: Shortcut) -> Gesture {
    match action {
        Shortcut::ScrollUp => Gesture::Wheel(360),
        Shortcut::ScrollDown => Gesture::Wheel(-360),
        Shortcut::NextTab => Gesture::Keys(&[VK_CONTROL, VK_TAB]),
        Shortcut::PreviousTab => Gesture::Keys(&[VK_CONTROL, VK_SHIFT, VK_TAB]),
        Shortcut::ZoomIn => Gesture::Keys(&[VK_CONTROL, VK_ADD]),
        Shortcut::ZoomOut => Gesture::Keys(&[VK_CONTROL, VK_SUBTRACT]),
        Shortcut::Back => Gesture::Keys(&[VK_MENU, VK_LEFT]),
        Shortcut::Forward => Gesture::Keys(&[VK_MENU, VK_RIGHT]),
        Shortcut::NewTab => Gesture::Keys(&[VK_CONTROL, VK_T]),
        Shortcut::Find => Gesture::Keys(&[VK_CONTROL, VK_F]),
        Shortcut::Reload => Gesture::Keys(&[VK_CONTROL, VK_R]),
    }
}

pub(crate) fn execute(target: &Target, action: Shortcut) -> Result<(), Failure> {
    target.check()?;
    // Let the user finish releasing push-to-talk. A held Ctrl can turn a scroll into zoom.
    for _ in 0..12 {
        if !modifier_held() {
            break;
        }
        thread::sleep(Duration::from_millis(10));
        target.check()?;
    }

    let keys = match gesture(action) {
        Gesture::Wheel(delta) => return scroll(target, delta),
        Gesture::Keys(keys) => keys,
    };

    let _browser = browser_process(target)?;
    let mut batch = [INPUT::default(); 6];
    let events = &mut batch[..keys.len() * 2];
    for (index, &key) in keys.iter().enumerate() {
        events[index] = key_event(key, false);
        events[events.len() - index - 1] = key_event(key, true);
    }

    focused_child(target)?;
    if modifier_held() || keys.iter().copied().any(held) {
        return Err(Failure::Busy);
    }
    target.check()?;
    let sent = send(events);
    if sent != events.len() {
        // A partial batch may leave our modifiers down. Release only keys we pressed.
        let pending = pending_releases(events, sent);
        if !pending.is_empty() {
            send(pending);
        }
        return Err(Failure::Failed);
    }
    Ok(())
}

fn held(key: VIRTUAL_KEY) -> bool {
    // SAFETY: The key is a compile-time Win32 virtual key. Only the current state bit is used.
    unsafe { GetAsyncKeyState(key.0.into()) < 0 }
}

fn modifier_held() -> bool {
    [VK_CONTROL, VK_SHIFT, VK_MENU, VK_LWIN, VK_RWIN]
        .into_iter()
        .any(held)
}

fn supported_browser(file: &str, class: &str) -> bool {
    match class {
        "MozillaWindowClass" => file.eq_ignore_ascii_case("firefox.exe"),
        "Chrome_WidgetWin_1" => [
            "chrome.exe",
            "msedge.exe",
            "brave.exe",
            "vivaldi.exe",
            "opera.exe",
        ]
        .iter()
        .any(|name| file.eq_ignore_ascii_case(name)),
        _ => false,
    }
}

fn browser_process(target: &Target) -> Result<Owned<HANDLE>, Failure> {
    // SAFETY: OpenProcess gives this worker ownership of one non-inheritable query handle.
    let process = unsafe {
        Owned::new(
            OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, target.pid)
                .map_err(|_| Failure::Denied)?,
        )
    };
    let mut path = [0u16; 1024];
    let mut length = path.len() as u32;
    let mut class = [0u16; 64];
    // SAFETY: The handle stays open. Both writable buffers and their lengths are supplied in UTF-16 units.
    let class_length = unsafe {
        QueryFullProcessImageNameW(
            *process,
            PROCESS_NAME_WIN32,
            PWSTR(path.as_mut_ptr()),
            &mut length,
        )
        .map_err(|_| Failure::Denied)?;
        GetClassNameW(target.hwnd(), &mut class)
    };
    let path = String::from_utf16(&path[..length as usize]).map_err(|_| Failure::Denied)?;
    let class = String::from_utf16(&class[..class_length as usize]).map_err(|_| Failure::Denied)?;
    let file = path.rsplit('\\').next().ok_or(Failure::Denied)?;
    if !supported_browser(file, &class) {
        return Err(Failure::Denied);
    }
    Ok(process)
}

fn check_recipient(target: &Target, recipient: HWND) -> Result<(), Failure> {
    let mut pid = 0;
    // SAFETY: Win32 validates the window handle and the process ID output is writable.
    let allowed = unsafe {
        !recipient.is_invalid()
            && GetAncestor(recipient, GA_ROOT) == target.hwnd()
            && GetWindowThreadProcessId(recipient, Some(&mut pid)) != 0
            && pid == target.pid
    };
    if !allowed {
        return Err(Failure::Changed);
    }
    Ok(())
}

pub(crate) fn focused_child(target: &Target) -> Result<HWND, Failure> {
    let mut focus = GUITHREADINFO {
        cbSize: size_of::<GUITHREADINFO>() as u32,
        ..Default::default()
    };
    // SAFETY: The sized struct is writable. A zero thread ID requests the foreground thread's state.
    unsafe { GetGUIThreadInfo(0, &mut focus) }.map_err(|_| Failure::Changed)?;
    let modal = GUI_INMENUMODE | GUI_INMOVESIZE | GUI_POPUPMENUMODE | GUI_SYSTEMMENUMODE;
    if focus.hwndActive != target.hwnd() || (focus.flags & modal).0 != 0 {
        return Err(Failure::Changed);
    }
    check_recipient(target, focus.hwndFocus)?;
    Ok(focus.hwndFocus)
}

fn key_event(key: VIRTUAL_KEY, released: bool) -> INPUT {
    let mut flags = KEYBD_EVENT_FLAGS::default();
    if matches!(key, VK_LEFT | VK_RIGHT) {
        flags |= KEYEVENTF_EXTENDEDKEY;
    }
    if released {
        flags |= KEYEVENTF_KEYUP;
    }
    INPUT {
        r#type: INPUT_KEYBOARD,
        Anonymous: INPUT_0 {
            ki: KEYBDINPUT {
                wVk: key,
                dwFlags: flags,
                ..Default::default()
            },
        },
    }
}

fn send(events: &[INPUT]) -> usize {
    // SAFETY: Every INPUT is a fully initialized keyboard event and the slice lives through SendInput.
    unsafe { SendInput(events, size_of::<INPUT>() as i32) as usize }
}

// Called only after the reviewed draft's receipt, editor and focus are rechecked.
pub(crate) fn submit_battle_draft(target: &Target) -> Result<(), Failure> {
    use windows::Win32::UI::Input::KeyboardAndMouse::VK_RETURN;
    if modifier_held() || held(VK_RETURN) {
        return Err(Failure::Busy);
    }
    let pair = [key_event(VK_RETURN, false), key_event(VK_RETURN, true)];
    target.check()?;
    match send(&pair) {
        2 => Ok(()),
        count => {
            if count == 1 {
                send(&pair[1..]);
            }
            Err(Failure::Compose)
        }
    }
}

fn pending_releases(events: &[INPUT], sent: usize) -> &[INPUT] {
    let sent = sent.min(events.len());
    &events[sent.max(events.len() - sent)..]
}

fn wheel_parameters(cursor: POINT, delta: i16) -> Result<(WPARAM, LPARAM), Failure> {
    let horizontal = i16::try_from(cursor.x).map_err(|_| Failure::Denied)?;
    let vertical = i16::try_from(cursor.y).map_err(|_| Failure::Denied)?;
    // WM_MOUSEWHEEL carries signed screen coordinates, including monitors left of the primary.
    let packed = ((vertical as i32) << 16) | i32::from(horizontal as u16);
    Ok((
        WPARAM((delta as u16 as usize) << 16),
        LPARAM(packed as isize),
    ))
}

fn scroll(target: &Target, delta: i16) -> Result<(), Failure> {
    if modifier_held() {
        return Err(Failure::Busy);
    }
    let mut cursor = POINT::default();
    // SAFETY: The cursor output is writable. WindowFromPoint accepts the resulting coordinates by value.
    let recipient = unsafe {
        GetCursorPos(&mut cursor).map_err(|_| Failure::Failed)?;
        WindowFromPoint(cursor)
    };
    check_recipient(target, recipient)?;
    let (wheel, coordinates) = wheel_parameters(cursor, delta)?;
    target.check()?;
    // SAFETY: The checked recipient gets a fixed wheel message with two packed integers, no pointers.
    unsafe { PostMessageW(Some(recipient), WM_MOUSEWHEEL, wheel, coordinates) }
        .map_err(|_| Failure::Failed)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn shortcut_names_select_only_fixed_gestures() {
        let expected: &[(&str, &[VIRTUAL_KEY])] = &[
            ("previous_tab", &[VK_CONTROL, VK_SHIFT, VK_TAB]),
            ("next_tab", &[VK_CONTROL, VK_TAB]),
            ("zoom_in", &[VK_CONTROL, VK_ADD]),
            ("zoom_out", &[VK_CONTROL, VK_SUBTRACT]),
            ("back", &[VK_MENU, VK_LEFT]),
            ("forward", &[VK_MENU, VK_RIGHT]),
            ("new_tab", &[VK_CONTROL, VK_T]),
            ("find", &[VK_CONTROL, VK_F]),
            ("reload", &[VK_CONTROL, VK_R]),
        ];
        for &(name, keys) in expected {
            let action = serde_json::from_value(name.into()).unwrap();
            assert!(matches!(gesture(action), Gesture::Keys(actual) if actual == keys));
        }
        for (name, delta) in [("scroll_up", 360), ("scroll_down", -360)] {
            let action = serde_json::from_value(name.into()).unwrap();
            assert!(matches!(gesture(action), Gesture::Wheel(actual) if actual == delta));
        }
    }

    #[test]
    fn rejects_arbitrary_commands_and_keys() {
        for action in ["close_tab", "CTRL+T", "next_tab ", "cmd", "scroll_left"] {
            assert!(serde_json::from_value::<Shortcut>(action.into()).is_err());
        }
        assert!(serde_json::from_str::<Shortcut>("[17,84]").is_err());
    }

    #[test]
    fn accepts_matching_browser_windows_only() {
        assert!(supported_browser("MSEdge.exe", "Chrome_WidgetWin_1"));
        assert!(supported_browser("firefox.exe", "MozillaWindowClass"));
        assert!(!supported_browser("firefox.exe", "Chrome_WidgetWin_1"));
        assert!(!supported_browser("chrome.exe", "#32770"));
        assert!(!supported_browser("notchrome.exe", "Chrome_WidgetWin_1"));
    }

    #[test]
    fn rejects_expired_or_missing_targets_before_reading_input() {
        let mut target = Target {
            window: 0,
            pid: 0,
            expires: 0,
        };
        for action in [Shortcut::NextTab, Shortcut::ScrollDown] {
            target.expires = 0;
            assert_eq!(execute(&target, action), Err(Failure::Expired));
            target.expires = crate::now() + 3_000;
            assert_eq!(execute(&target, action), Err(Failure::Changed));
        }
    }

    #[test]
    fn extended_keys_get_matching_releases() {
        for key in [VK_LEFT, VK_RIGHT, VK_CONTROL] {
            let expected = if key == VK_CONTROL {
                KEYBD_EVENT_FLAGS::default()
            } else {
                KEYEVENTF_EXTENDEDKEY
            };
            for released in [false, true] {
                let event = key_event(key, released);
                assert_eq!(event.r#type, INPUT_KEYBOARD);
                // SAFETY: key_event initializes the keyboard member of this union.
                let input = unsafe { event.Anonymous.ki };
                assert_eq!(input.wVk, key);
                assert_eq!(
                    input.dwFlags,
                    if released {
                        expected | KEYEVENTF_KEYUP
                    } else {
                        expected
                    }
                );
            }
        }
    }

    #[test]
    fn releases_only_outstanding_key_presses() {
        let batch = [INPUT::default(); 6];
        for (sent, remaining) in [0, 1, 2, 3, 2, 1, 0].into_iter().enumerate() {
            let pending = pending_releases(&batch, sent);
            assert_eq!(pending.len(), remaining);
            assert_eq!(pending.as_ptr(), batch[6 - remaining..].as_ptr());
        }
    }

    #[test]
    fn keeps_signed_wheel_values_and_rejects_wraparound() {
        let (wheel, coordinates) = wheel_parameters(POINT { x: -500, y: -42 }, -360).unwrap();
        assert_eq!((wheel.0 >> 16) as i16, -360);
        assert_eq!(coordinates.0 as i16, -500);
        assert_eq!((coordinates.0 >> 16) as i16, -42);
        assert!(wheel_parameters(POINT { x: 32768, y: 0 }, 360).is_err());
    }
}
