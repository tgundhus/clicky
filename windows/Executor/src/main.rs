mod activate;
mod battle;
mod button;
mod calculator;
mod catalog;
mod favorite;
mod field;
mod input;
mod launch;
mod mattermost;
mod navigation;
mod notepad;
mod outlook;
mod protocol;
mod teams;

use std::io;
use windows::Win32::{
    Foundation::{
        CloseHandle, HANDLE, HANDLE_FLAG_INHERIT, HANDLE_FLAGS, HWND, SetHandleInformation,
    },
    Security::{GetTokenInformation, TOKEN_ELEVATION, TOKEN_QUERY, TokenElevation},
    Storage::FileSystem::{FILE_TYPE_PIPE, GetFileType},
    System::{
        Com::{COINIT_MULTITHREADED, CoInitializeEx, CoUninitialize},
        Console::{GetStdHandle, STD_ERROR_HANDLE, STD_INPUT_HANDLE, STD_OUTPUT_HANDLE},
        LibraryLoader::{LOAD_LIBRARY_SEARCH_SYSTEM32, SetDefaultDllDirectories},
        SystemInformation::GetTickCount64,
        Threading::{
            GetCurrentProcess, OpenProcessToken, ProcessExtensionPointDisablePolicy,
            SetProcessMitigationPolicy,
        },
    },
    UI::{
        HiDpi::{DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2, SetProcessDpiAwarenessContext},
        Input::KeyboardAndMouse::IsWindowEnabled,
        WindowsAndMessaging::{
            GetForegroundWindow, GetWindowThreadProcessId, IsIconic, IsWindowVisible,
        },
    },
};

#[derive(Debug, PartialEq, Eq)]
#[repr(u8)]
enum Failure {
    Denied = 1,
    Changed = 2,
    Busy = 3,
    Failed = 4,
    Expired = 5,
    NoContact = 6,
    DraftExists = 7,
    Compose = 8,
    Ambiguous = 9,
    NoteOccupied = 10,
    NoteUnverified = 11,
    TeamsOccupied = 12,
    TeamsUnverified = 13,
    ForegroundDenied = 14,
}

fn now() -> u64 {
    // SAFETY: GetTickCount64 has no preconditions. Both processes use the same uptime clock.
    unsafe { GetTickCount64() }
}

fn check_deadline(expires: u64) -> Result<(), Failure> {
    let remaining = expires.saturating_sub(now());
    if !(1..=5000).contains(&remaining) {
        return Err(Failure::Expired);
    }
    Ok(())
}

struct Target {
    window: isize,
    pid: u32,
    expires: u64,
}

impl Target {
    fn hwnd(&self) -> HWND {
        HWND(self.window as *mut _)
    }

    fn check(&self) -> Result<(), Failure> {
        check_deadline(self.expires)?;
        let window = self.hwnd();
        let mut owner = 0;
        // SAFETY: Windows validates opaque HWNDs. Only the local PID output is written.
        let valid = unsafe {
            self.window != 0
                && self.pid != 0
                && window == GetForegroundWindow()
                && GetWindowThreadProcessId(window, Some(&mut owner)) != 0
                && owner == self.pid
                && IsWindowVisible(window).as_bool()
                && IsWindowEnabled(window).as_bool()
                && !IsIconic(window).as_bool()
        };
        if valid { Ok(()) } else { Err(Failure::Changed) }
    }
}

fn initialize() -> windows::core::Result<()> {
    // SAFETY: Startup is single-threaded. The standard handles are borrowed from the OS.
    // The mitigation policy is a DWORD with only DisableExtensionPoints set.
    unsafe {
        for stream in [STD_INPUT_HANDLE, STD_OUTPUT_HANDLE, STD_ERROR_HANDLE] {
            let handle = GetStdHandle(stream)?;
            if GetFileType(handle) != FILE_TYPE_PIPE {
                return Err(windows::Win32::Foundation::E_ACCESSDENIED.into());
            }
            SetHandleInformation(handle, HANDLE_FLAG_INHERIT.0, HANDLE_FLAGS(0))?;
        }
        SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)?;
        let disable_extensions = 1u32;
        SetProcessMitigationPolicy(
            ProcessExtensionPointDisablePolicy,
            (&raw const disable_extensions).cast(),
            size_of::<u32>(),
        )?;

        require_unelevated(GetCurrentProcess())?;
        SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2)?;
        CoInitializeEx(None, COINIT_MULTITHREADED).ok()
    }
}

fn require_unelevated(process: HANDLE) -> windows::core::Result<()> {
    // SAFETY: The caller retains the process handle. Token is closed once after the query.
    unsafe {
        let mut token = HANDLE::default();
        OpenProcessToken(process, TOKEN_QUERY, &mut token)?;
        let mut elevation = TOKEN_ELEVATION::default();
        let mut returned = 0;
        let query = GetTokenInformation(
            token,
            TokenElevation,
            Some((&raw mut elevation).cast()),
            size_of::<TOKEN_ELEVATION>() as u32,
            &mut returned,
        );
        CloseHandle(token)?;
        query?;
        if returned as usize != size_of::<TOKEN_ELEVATION>() || elevation.TokenIsElevated != 0 {
            return Err(windows::Win32::Foundation::E_ACCESSDENIED.into());
        }
        Ok(())
    }
}

fn main() -> io::Result<()> {
    initialize().map_err(|_| io::ErrorKind::PermissionDenied)?;
    let result = protocol::serve(io::stdin().lock(), io::stdout().lock());
    // SAFETY: initialize succeeded on this thread, and the session's COM objects have dropped.
    unsafe { CoUninitialize() };
    result
}
