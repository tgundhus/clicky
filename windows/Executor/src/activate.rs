use crate::{Failure, Target, catalog, favorite, launch, require_unelevated};
use regex::Regex;
use serde::Deserialize;
use std::sync::LazyLock;
use windows::Win32::{
    Foundation::{ERROR_SUCCESS, HANDLE, HWND},
    Graphics::Dwm::{DWMWA_CLOAKED, DwmGetWindowAttribute},
    Storage::Packaging::Appx::{GetApplicationUserModelId, GetPackageFamilyName},
    System::Threading::{
        AttachThreadInput, GetCurrentThreadId, OpenProcess, PROCESS_NAME_WIN32, PROCESS_QUERY_LIMITED_INFORMATION,
        QueryFullProcessImageNameW,
    },
    UI::{
        Input::KeyboardAndMouse::{
            INPUT, INPUT_0, INPUT_KEYBOARD, IsWindowEnabled, KEYBD_EVENT_FLAGS, KEYBDINPUT, KEYEVENTF_KEYUP,
            SendInput, VIRTUAL_KEY,
        },
        WindowsAndMessaging::{
            FindWindowExW, GA_ROOTOWNER, GetAncestor, GetClassNameW, GetForegroundWindow, GetWindowInfo, MSG,
            PM_NOREMOVE, PeekMessageW,
            GetWindowThreadProcessId, IsIconic, IsWindowVisible, SW_MINIMIZE, SW_RESTORE, SetForegroundWindow,
            ShowWindowAsync, WINDOWINFO, WS_CHILD, WS_EX_TOOLWINDOW,
        },
    },
};
use windows::Win32::Foundation::PROPERTYKEY;
use windows::Win32::UI::Shell::PropertiesSystem::{
    IPropertyStore, SHGetPropertyStoreForWindow,
};
use windows::core::{BSTR, GUID, Owned, PCWSTR, PWSTR, w};

#[derive(Deserialize)]
#[serde(rename_all = "snake_case", deny_unknown_fields)]
pub(crate) enum App {
    BattleChat {
        recipient: String,
    },
    Builtin(String),
    Installed(catalog::Entry),
    Favorite {
        name: String,
        path: String,
        fingerprint: String,
    },
}

pub(crate) fn owner(window: HWND) -> Result<u32, Failure> {
    let mut pid = 0;
    // SAFETY: Windows checks the opaque handle and writes only the PID.
    if unsafe { GetWindowThreadProcessId(window, Some(&mut pid)) } == 0 || pid == 0 {
        return Err(Failure::Changed);
    }
    Ok(pid)
}

pub(crate) fn process(pid: u32) -> Result<Owned<HANDLE>, Failure> {
    // SAFETY: A successful OpenProcess returns one owned query-only handle.
    let handle = unsafe {
        Owned::new(
            OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid)
                .map_err(|_| Failure::Denied)?,
        )
    };
    require_unelevated(*handle).map_err(|_| Failure::Denied)?;
    Ok(handle)
}

pub(crate) fn image(process: HANDLE) -> Result<String, Failure> {
    let mut path = [0u16; 4096];
    let mut length = path.len() as u32;
    // SAFETY: Caller retains the process handle. Length is the buffer's UTF-16 capacity.
    unsafe {
        QueryFullProcessImageNameW(
            process,
            PROCESS_NAME_WIN32,
            PWSTR(path.as_mut_ptr()),
            &mut length,
        )
        .map_err(|_| Failure::Denied)?;
    }
    String::from_utf16(&path[..length as usize]).map_err(|_| Failure::Denied)
}

fn webview(image: &str) -> bool {
    static PATH: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"(?i)\A[a-z]:\\Program Files(?: \(x86\))?\\Microsoft\\EdgeWebView\\Application\\[0-9]+(?:\.[0-9]+){3}\\msedgewebview2\.exe\z").unwrap()
    });
    PATH.is_match(image)
}

pub(crate) fn webview_process(pid: u32) -> Result<Owned<HANDLE>, Failure> {
    let renderer = process(pid)?;
    if !webview(&image(*renderer)?) {
        return Err(Failure::Denied);
    }
    Ok(renderer)
}

pub(crate) fn package_id(process: HANDLE, application: bool) -> Result<String, Failure> {
    let mut id = [0u16; 256];
    let mut length = id.len() as u32;
    let buffer = Some(PWSTR(id.as_mut_ptr()));
    // SAFETY: The query handle lives through the call. Length includes the trailing NUL.
    let status = unsafe {
        if application {
            GetApplicationUserModelId(process, &mut length, buffer)
        } else {
            GetPackageFamilyName(process, &mut length, buffer)
        }
    };
    if status != ERROR_SUCCESS || length <= 1 {
        return Err(Failure::Denied);
    }
    String::from_utf16(&id[..length as usize - 1]).map_err(|_| Failure::Denied)
}

// A minimized window is eligible only as the destination of a switch, which restores it.
pub(crate) fn eligible(target: &Target, minimized: bool) -> Result<String, Failure> {
    let window = target.hwnd();
    let mut class = [0u16; 256];
    let mut cloaked = 0u32;
    let mut info = WINDOWINFO {
        cbSize: size_of::<WINDOWINFO>() as u32,
        ..Default::default()
    };
    // SAFETY: Only OS-validated window handles and correctly sized local output buffers.
    let len = unsafe {
        if target.window == 0
            || owner(window)? != target.pid
            || GetWindowInfo(window, &mut info).is_err()
            || GetAncestor(window, GA_ROOTOWNER) != window
            || info.dwStyle.contains(WS_CHILD)
            || info.dwExStyle.contains(WS_EX_TOOLWINDOW)
            || !IsWindowVisible(window).as_bool()
            || !IsWindowEnabled(window).as_bool()
            || (!minimized && IsIconic(window).as_bool())
            || DwmGetWindowAttribute(window, DWMWA_CLOAKED, (&raw mut cloaked).cast(), 4).is_err()
            || cloaked != 0
        {
            return Err(Failure::Changed);
        }
        GetClassNameW(window, &mut class)
    };
    if len <= 0 {
        return Err(Failure::Changed);
    }
    String::from_utf16(&class[..len as usize]).map_err(|_| Failure::Denied)
}

// The shell records which packaged app a system frame window shows. It stays readable while the window is minimized.
fn frame_app_id(window: HWND) -> Result<String, Failure> {
    const APP_ID: PROPERTYKEY = PROPERTYKEY {
        fmtid: GUID::from_u128(0x9F4C2855_9F79_4B39_A8D0_E1D42DE1D5F3),
        pid: 5,
    };
    // SAFETY: The store and the value are owned here and released when they go out of scope.
    unsafe {
        let store: IPropertyStore =
            SHGetPropertyStoreForWindow(window).map_err(|_| Failure::Changed)?;
        let value = store.GetValue(&APP_ID).map_err(|_| Failure::Changed)?;
        let text = BSTR::try_from(&value).map_err(|_| Failure::Changed)?;
        Ok(text.to_string())
    }
}

// Minimizing is the one thing done to a window that need not be in front. It is undone by opening the app again.
pub(crate) fn minimize(target: &Target) -> Result<(), Failure> {
    eligible(target, false)?;
    let _process = process(target.pid)?;
    // SAFETY: The handle is a visible top-level window that still belongs to the pinned process.
    if !unsafe { ShowWindowAsync(target.hwnd(), SW_MINIMIZE) }.as_bool() {
        return Err(Failure::Failed);
    }
    Ok(())
}

fn packaged_builtin(name: &str, path: &str, family: &str) -> bool {
    let file = path.rsplit('\\').next().unwrap_or_default();
    match name {
        "calculator" => {
            family == "Microsoft.WindowsCalculator_8wekyb3d8bbwe"
                && (file.eq_ignore_ascii_case("CalculatorApp.exe")
                    || file.eq_ignore_ascii_case("Calculator.exe"))
        }
        "notepad" => {
            family == "Microsoft.WindowsNotepad_8wekyb3d8bbwe"
                && file.eq_ignore_ascii_case("Notepad.exe")
        }
        _ => false,
    }
}

fn calculator_child(window: HWND) -> Result<Owned<HANDLE>, Failure> {
    let class = w!("Windows.UI.Core.CoreWindow");
    // SAFETY: Both searches are limited to direct children of the verified system frame.
    let child = unsafe {
        let child = FindWindowExW(Some(window), None, class, PCWSTR::null())
            .map_err(|_| Failure::Changed)?;
        if FindWindowExW(Some(window), Some(child), class, PCWSTR::null()).is_ok()
            || !IsWindowVisible(child).as_bool()
        {
            return Err(Failure::Changed);
        }
        child
    };
    let pid = owner(child)?;
    let proc = process(pid)?;
    if !packaged_builtin("calculator", &image(*proc)?, &package_id(*proc, false)?)
        || owner(child)? != pid
    {
        return Err(Failure::Denied);
    }
    Ok(proc)
}

pub(crate) fn focus(origin: &Target, target: &Target, app: App) -> Result<(), Failure> {
    origin.check()?;
    let _origin = process(origin.pid)?;
    let class = eligible(target, true)?;
    let destination = process(target.pid)?;
    let path = image(*destination)?;
    let mut _child = None;
    let mut _pin = None;
    let matches = match app {
        App::BattleChat { recipient } => {
            _pin = Some(crate::battle::preflight(target, &path, &recipient)?);
            true
        }
        App::Builtin(name) => {
            let expected = launch::builtin_path(&name)?;
            if name == "file explorer" {
                matches!(class.as_str(), "CabinetWClass" | "ExploreWClass")
                    && path.eq_ignore_ascii_case(&expected)
            } else if path.eq_ignore_ascii_case(&expected) {
                true
            } else if name == "calculator"
                && class == "ApplicationFrameWindow"
                && path.eq_ignore_ascii_case(
                    &expected.replace(r"\calc.exe", r"\ApplicationFrameHost.exe"),
                )
            {
                // Windows takes a minimized packaged app's content out of its frame. The frame still names the app.
                // SAFETY: The handle was just verified as a visible top-level window of the system frame host.
                if unsafe { IsIconic(target.hwnd()) }.as_bool() {
                    frame_app_id(target.hwnd())?
                        .starts_with("Microsoft.WindowsCalculator_8wekyb3d8bbwe!")
                } else {
                    _child = Some(calculator_child(target.hwnd())?);
                    true
                }
            } else {
                packaged_builtin(&name, &path, &package_id(*destination, false)?)
            }
        }
        // Teams and Outlook have fixed package identities. Verify the pinned
        // live process directly while the foreground grant is fresh.
        // Launches still require a freshly resolved Start entry.
        App::Installed(entry) if crate::teams::installed(&entry) => crate::teams::host_matches(
            &path,
            &package_id(*destination, false)?,
            &package_id(*destination, true)?,
        ),
        App::Installed(entry) if crate::outlook::view::installed(&entry) => {
            crate::outlook::view::host_matches(
                &path,
                &package_id(*destination, false)?,
                &package_id(*destination, true)?,
            )
        }
        App::Installed(entry) => {
            let current = catalog::resolve(&entry, target.expires)?;
            if current.package.is_empty() {
                if !path.eq_ignore_ascii_case(&current.target) {
                    return Err(Failure::Changed);
                }
                _pin = Some(launch::verified_image(
                    &current.target,
                    None,
                    target.expires,
                )?);
                true
            } else if class == "ApplicationFrameWindow"
                && path.eq_ignore_ascii_case(
                    &launch::builtin_path("calculator")?
                        .replace(r"\calc.exe", r"\ApplicationFrameHost.exe"),
                )
            {
                frame_app_id(target.hwnd())? == current.id
            } else {
                package_id(*destination, false)? == current.package
                    && package_id(*destination, true)? == current.id
            }
        }
        App::Favorite {
            name,
            path: expected,
            fingerprint,
        } => {
            if !path.eq_ignore_ascii_case(&expected) {
                return Err(Failure::Changed);
            }
            favorite::approved(&name, &expected, &fingerprint)?;
            _pin = Some(launch::verified_image(
                &expected,
                Some(&fingerprint),
                target.expires,
            )?);
            true
        }
    };
    if !matches || eligible(target, true)? != class {
        return Err(Failure::Changed);
    }
    origin.check()?;
    if origin.window == target.window {
        return Ok(());
    }
    // SAFETY: Both processes remain pinned and the foreground origin was just rechecked.
    // Respect the OS foreground lock. The client separately verifies the resulting HWND/PID.
    // SAFETY: The destination is the verified top-level window of the requested app.
    if unsafe { IsIconic(target.hwnd()) }.as_bool() {
        let _ = unsafe { ShowWindowAsync(target.hwnd(), SW_RESTORE) };
    }
    if !bring_forward(target.hwnd()) {
        return Err(Failure::ForegroundDenied);
    }
    Ok(())
}

// Windows sometimes refuses a switch even with the client's permission, for instance right after another
// app took the foreground. Sharing the input state of the window in front for one call is the documented
// way for a process to hand the foreground on, so one refused switch is tried again that way.
fn bring_forward(window: HWND) -> bool {
    // SAFETY: The destination was verified by the caller. Thread input is attached only for one
    // attempt and always detached again. The key sent has no meaning to any app.
    unsafe {
        let ours = GetCurrentThreadId();
        // A thread needs a message queue before its input can be attached.
        let mut message = MSG::default();
        let _ = PeekMessageW(&mut message, None, 0, 0, PM_NOREMOVE);
        for attempt in 0..5 {
            if SetForegroundWindow(window).as_bool() || GetForegroundWindow() == window {
                return true;
            }
            let theirs = GetWindowThreadProcessId(GetForegroundWindow(), None);
            if theirs != 0 && theirs != ours && AttachThreadInput(ours, theirs, true).as_bool() {
                let switched = SetForegroundWindow(window).as_bool();
                let _ = AttachThreadInput(ours, theirs, false);
                if switched {
                    return true;
                }
            }
            if attempt == 2 {
                // The last input then belongs to this process, which is what Windows asks for.
                let key = |flags| INPUT {
                    r#type: INPUT_KEYBOARD,
                    Anonymous: INPUT_0 {
                        ki: KEYBDINPUT {
                            wVk: VIRTUAL_KEY(0xE8),
                            dwFlags: flags,
                            ..Default::default()
                        },
                    },
                };
                SendInput(
                    &[key(KEYBD_EVENT_FLAGS(0)), key(KEYEVENTF_KEYUP)],
                    std::mem::size_of::<INPUT>() as i32,
                );
            }
            std::thread::sleep(std::time::Duration::from_millis(50));
        }
        GetForegroundWindow() == window
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_system_webview_installations() {
        assert!(webview(
            r"C:\Program Files (x86)\Microsoft\EdgeWebView\Application\158.0.4370.61\msedgewebview2.exe"
        ));
        assert!(!webview(r"C:\Temp\msedgewebview2.exe"));
    }

    #[test]
    fn package_and_executable_must_both_match() {
        let family = "Microsoft.WindowsCalculator_8wekyb3d8bbwe";
        assert!(packaged_builtin(
            "calculator",
            r"C:\Apps\CalculatorApp.exe",
            family
        ));
        assert!(!packaged_builtin(
            "calculator",
            r"C:\Apps\ApplicationFrameHost.exe",
            family
        ));
        assert!(!packaged_builtin(
            "calculator",
            r"C:\Apps\Calculator.exe",
            "Other"
        ));
        assert!(!packaged_builtin("notepad", r"C:\Apps\Notepad.exe", family));
    }
}
