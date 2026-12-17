pub(crate) mod view;

use crate::{Failure, Target, check_deadline, now};
use windows::Win32::{
    Foundation::{APPMODEL_ERROR_NO_PACKAGE, ERROR_SUCCESS, FILETIME, HANDLE, HWND},
    Storage::Packaging::Appx::GetPackageFamilyName,
    System::{
        Com::CoTaskMemFree,
        Threading::{
            GetProcessTimes, OpenProcess, PROCESS_NAME_WIN32, PROCESS_QUERY_LIMITED_INFORMATION,
            QueryFullProcessImageNameW,
        },
    },
    UI::{
        Input::KeyboardAndMouse::IsWindowEnabled,
        Shell::{
            FOLDERID_ProgramFiles, FOLDERID_ProgramFilesX86, KF_FLAG_DEFAULT, SHGetKnownFolderPath,
        },
        WindowsAndMessaging::{
            GA_ROOTOWNER, GetAncestor, GetForegroundWindow, GetWindowInfo,
            GetWindowThreadProcessId, IsIconic, IsWindowVisible, SHOW_WINDOW_CMD,
            SW_SHOWMINNOACTIVE, SW_SHOWNOACTIVATE, ShowWindowAsync, WINDOWINFO, WS_ACTIVECAPTION,
            WS_CHILD, WS_EX_TOOLWINDOW,
        },
    },
};
use windows::core::{Owned, PWSTR};

const FAMILY: &str = "Microsoft.OutlookForWindows_8wekyb3d8bbwe";
const LEASE_MS: u64 = 30_000;

#[derive(Clone, Copy, PartialEq)]
struct Identity {
    window: isize,
    pid: u32,
    created: FILETIME,
    thread: u32,
    class: u16,
}

pub(crate) struct Lease {
    identity: Identity,
    expires: u64,
}

fn classic_image(path: &str, directory: &str) -> bool {
    [
        r"Microsoft Office\root\Office16",
        r"Microsoft Office\Office16",
    ]
    .iter()
    .any(|office| path.eq_ignore_ascii_case(&format!(r"{directory}\{office}\OUTLOOK.EXE")))
}

fn packaged_image(path: &str, family: &str) -> bool {
    family == FAMILY
        && path
            .rsplit_once('\\')
            .is_some_and(|(_, name)| name.eq_ignore_ascii_case("olk.exe"))
}

fn outlook_process(process: HANDLE) -> Result<FILETIME, Failure> {
    let mut created = FILETIME::default();
    let mut image = [0u16; 1024];
    let mut length = image.len() as u32;
    let mut family = [0u16; 128];
    let mut capacity = family.len() as u32;
    // SAFETY: Caller retains the query handle. All output buffers are sized in UTF-16 units.
    let package = unsafe {
        GetProcessTimes(
            process,
            &mut created,
            &mut FILETIME::default(),
            &mut FILETIME::default(),
            &mut FILETIME::default(),
        )
        .map_err(|_| Failure::Changed)?;
        QueryFullProcessImageNameW(
            process,
            PROCESS_NAME_WIN32,
            PWSTR(image.as_mut_ptr()),
            &mut length,
        )
        .map_err(|_| Failure::Denied)?;
        GetPackageFamilyName(process, &mut capacity, Some(PWSTR(family.as_mut_ptr())))
    };
    let image = String::from_utf16(&image[..length as usize]).map_err(|_| Failure::Denied)?;
    let verified = match package {
        ERROR_SUCCESS if capacity > 1 => {
            // The package family count includes the terminating NUL.
            let family = String::from_utf16(&family[..capacity as usize - 1])
                .map_err(|_| Failure::Denied)?;
            packaged_image(&image, &family)
        }
        APPMODEL_ERROR_NO_PACKAGE => [FOLDERID_ProgramFiles, FOLDERID_ProgramFilesX86]
            .iter()
            .any(|folder| {
                // SAFETY: Windows supplies a terminated, COM-allocated path. Copy and release once.
                unsafe {
                    let Ok(path) = SHGetKnownFolderPath(folder, KF_FLAG_DEFAULT, None) else {
                        return false;
                    };
                    if path.is_null() {
                        return false;
                    }
                    let directory = path.to_string();
                    CoTaskMemFree(Some(path.0.cast()));
                    directory.is_ok_and(|root| classic_image(&image, &root))
                }
            }),
        _ => false,
    };
    if !verified {
        return Err(Failure::Denied);
    }
    Ok(created)
}

fn owner(window: HWND) -> Result<(u32, u32), Failure> {
    let mut pid = 0;
    // SAFETY: Windows validates HWND and writes only the process ID.
    let thread = unsafe { GetWindowThreadProcessId(window, Some(&mut pid)) };
    if thread == 0 || pid == 0 {
        return Err(Failure::Changed);
    }
    Ok((pid, thread))
}

fn command(
    verified_pid: u32,
    foreground_pid: u32,
    foreground_owner_pid: u32,
    minimized: bool,
    returning: bool,
) -> Result<SHOW_WINDOW_CMD, Failure> {
    if verified_pid == foreground_pid || verified_pid == foreground_owner_pid {
        return Err(Failure::Changed);
    }
    match (returning, minimized) {
        (false, true) => Ok(SW_SHOWNOACTIVATE),
        (true, false) => Ok(SW_SHOWMINNOACTIVE),
        _ => Err(Failure::Changed),
    }
}

fn change_window(target: &Target, lease: Option<&Lease>) -> Result<Identity, Failure> {
    check_deadline(target.expires)?;
    let window = target.hwnd();
    if target.window == 0 || target.pid == 0 || owner(window)?.0 != target.pid {
        return Err(Failure::Changed);
    }
    // SAFETY: OpenProcess returns an owned non-inherited query handle, held until dispatch.
    let process = unsafe {
        Owned::new(
            OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, target.pid)
                .map_err(|_| Failure::Denied)?,
        )
    };
    let created = outlook_process(*process)?;
    let mut info = WINDOWINFO {
        cbSize: size_of::<WINDOWINFO>() as u32,
        ..Default::default()
    };
    // SAFETY: Windows validates opaque HWNDs. WINDOWINFO is writable and has its expected size.
    let valid = unsafe {
        GetWindowInfo(window, &mut info).is_ok()
            && GetAncestor(window, GA_ROOTOWNER) == window
            && !info.dwStyle.contains(WS_CHILD)
            && !info.dwExStyle.contains(WS_EX_TOOLWINDOW)
            && info.dwWindowStatus != WS_ACTIVECAPTION.0
            && IsWindowVisible(window).as_bool()
            && IsWindowEnabled(window).as_bool()
    };
    let (pid, thread) = owner(window)?;
    if !valid || pid != target.pid {
        return Err(Failure::Changed);
    }
    let identity = Identity {
        window: target.window,
        pid,
        created,
        thread,
        class: info.atomWindowType,
    };
    if let Some(lease) = lease {
        lease.check(identity, now())?;
    }
    check_deadline(target.expires)?;
    // Leave Outlook alone if the user activated it or one of its dialogs during the scan.
    // SAFETY: Only validated handles and the two fixed, non-activating states can reach this call.
    unsafe {
        let foreground = GetForegroundWindow();
        let show = command(
            pid,
            owner(foreground)?.0,
            owner(GetAncestor(foreground, GA_ROOTOWNER))?.0,
            IsIconic(window).as_bool(),
            lease.is_some(),
        )?;
        if owner(window)? != (pid, thread) || GetForegroundWindow() != foreground {
            return Err(Failure::Changed);
        }
        if !ShowWindowAsync(window, show).as_bool() {
            return Err(Failure::Failed);
        }
    }
    Ok(identity)
}

pub(crate) fn restore(target: &Target) -> Result<Lease, Failure> {
    let identity = change_window(target, None)?;
    Ok(Lease {
        identity,
        expires: now() + LEASE_MS,
    })
}

impl Lease {
    fn check(&self, current: Identity, time: u64) -> Result<(), Failure> {
        if time >= self.expires {
            return Err(Failure::Expired);
        }
        if current != self.identity {
            return Err(Failure::Changed);
        }
        Ok(())
    }

    pub(crate) fn minimize(self, target: &Target) -> Result<(), Failure> {
        if target.window != self.identity.window || target.pid != self.identity.pid {
            return Err(Failure::Changed);
        }
        change_window(target, Some(&self)).map(|_| ())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_outlook_in_its_package_or_office_directory() {
        assert!(packaged_image(r"C:\Apps\Outlook\olk.exe", FAMILY));
        assert!(!packaged_image(
            r"C:\Apps\Outlook\olk.exe",
            "Other_8wekyb3d8bbwe"
        ));
        assert!(!packaged_image(r"C:\Apps\Outlook\not-olk.exe", FAMILY));
        let root = r"C:\Program Files";
        assert!(classic_image(
            r"C:\Program Files\Microsoft Office\root\Office16\OUTLOOK.EXE",
            root
        ));
        for path in [
            r"C:\Users\AppData\OUTLOOK.EXE",
            r"C:\Program Files\Example\Microsoft Office\root\Office16\OUTLOOK.EXE",
            r"C:\Program Files\Microsoft Office\Office16\olk.exe",
        ] {
            assert!(!classic_image(path, root));
        }
    }

    #[test]
    fn only_background_windows_in_the_expected_state_can_change() {
        assert_eq!(command(7, 2, 2, true, false), Ok(SW_SHOWNOACTIVATE));
        assert_eq!(command(7, 2, 2, false, true), Ok(SW_SHOWMINNOACTIVE));
        assert_eq!(command(7, 7, 2, false, true), Err(Failure::Changed));
        assert_eq!(command(7, 2, 7, false, true), Err(Failure::Changed));
        assert_eq!(command(7, 2, 2, false, false), Err(Failure::Changed));
        assert_eq!(command(7, 2, 2, true, true), Err(Failure::Changed));
    }

    #[test]
    fn leases_expire_and_require_the_same_process_window_and_thread() {
        let identity = Identity {
            window: 7,
            pid: 10,
            thread: 2,
            class: 3,
            created: FILETIME::default(),
        };
        let lease = Lease {
            identity,
            expires: 500,
        };
        assert_eq!(lease.check(identity, 499), Ok(()));
        assert_eq!(lease.check(identity, 500), Err(Failure::Expired));
        for changed in [
            Identity {
                window: 8,
                ..identity
            },
            Identity {
                pid: 12,
                ..identity
            },
            Identity {
                thread: 3,
                ..identity
            },
            Identity {
                class: 4,
                ..identity
            },
            Identity {
                created: FILETIME {
                    dwLowDateTime: 1,
                    dwHighDateTime: 0,
                },
                ..identity
            },
        ] {
            assert_eq!(lease.check(changed, 499), Err(Failure::Changed));
        }
    }
}
