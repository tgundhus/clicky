use crate::{Failure, Target, input, launch, now};
use windows::Win32::{
    Foundation::{APPMODEL_ERROR_NO_PACKAGE, ERROR_SUCCESS, HWND, LPARAM, WPARAM},
    Storage::Packaging::Appx::{
        GetPackageFamilyName, GetPackageFullName, GetPackagePathByFullName,
    },
    System::Threading::{
        OpenProcess, PROCESS_NAME_WIN32, PROCESS_QUERY_LIMITED_INFORMATION,
        QueryFullProcessImageNameW,
    },
    UI::{
        Controls::{EM_GETSEL, EM_REPLACESEL},
        Input::KeyboardAndMouse::IsWindowEnabled,
        WindowsAndMessaging::{
            ES_MULTILINE, ES_PASSWORD, ES_READONLY, EnumChildWindows, GWL_STYLE, GetClassNameW,
            GetWindowLongW, IsWindowUnicode, IsWindowVisible, SMTO_ABORTIFHUNG, SMTO_BLOCK,
            SMTO_ERRORONEXIT, SendMessageTimeoutW, WM_GETTEXT, WM_GETTEXTLENGTH,
        },
    },
};
use windows::core::{BOOL, Owned, PCWSTR, PWSTR};

const FAMILY: &str = "Microsoft.WindowsNotepad_8wekyb3d8bbwe";

fn valid(text: &str) -> bool {
    !text.trim().is_empty()
        && text.encode_utf16().count() <= 400
        && !text.chars().any(|ch| {
            ch.is_control()
                || matches!(ch, '\u{061c}' | '\u{200b}' | '\u{200e}' | '\u{200f}' | '\u{2028}'..='\u{202e}'
                    | '\u{2066}'..='\u{2069}' | '\u{feff}')
        })
}

fn installed_image(path: &str, family: &str, root: &str) -> bool {
    family == FAMILY
        && !root.is_empty()
        && [r"Notepad\Notepad.exe", "Notepad.exe"]
            .iter()
            .any(|suffix| path.eq_ignore_ascii_case(&format!(r"{root}\{suffix}")))
}

fn verify_image(process: windows::Win32::Foundation::HANDLE) -> Result<(), Failure> {
    let mut image = [0u16; 1024];
    let mut length = image.len() as u32;
    let mut family = [0u16; 128];
    let mut capacity = family.len() as u32;
    // SAFETY: The caller pins the process. All lengths are in writable UTF-16 units.
    let package = unsafe {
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
    let valid = match package {
        APPMODEL_ERROR_NO_PACKAGE => image.eq_ignore_ascii_case(&launch::builtin_path("notepad")?),
        ERROR_SUCCESS if capacity > 1 => {
            let family = String::from_utf16(&family[..capacity as usize - 1])
                .map_err(|_| Failure::Denied)?;
            let mut name = [0u16; 256];
            let mut count = name.len() as u32;
            let mut root = [0u16; 1024];
            let mut size = root.len() as u32;
            // SAFETY: Successful GetPackageFullName provides a terminated name and
            // the reported path capacity includes the terminating NUL.
            unsafe {
                if GetPackageFullName(process, &mut count, Some(PWSTR(name.as_mut_ptr())))
                    != ERROR_SUCCESS
                    || GetPackagePathByFullName(
                        PCWSTR(name.as_ptr()),
                        &mut size,
                        Some(PWSTR(root.as_mut_ptr())),
                    ) != ERROR_SUCCESS
                    || size < 2
                {
                    return Err(Failure::Denied);
                }
            }
            let root =
                String::from_utf16(&root[..size as usize - 1]).map_err(|_| Failure::Denied)?;
            installed_image(&image, &family, &root)
        }
        _ => false,
    };
    if valid { Ok(()) } else { Err(Failure::Denied) }
}

fn class(window: HWND) -> String {
    let mut value = [0u16; 64];
    // SAFETY: Windows validates the handle. The binding passes the buffer capacity.
    let count = unsafe { GetClassNameW(window, &mut value) };
    String::from_utf16_lossy(&value[..count as usize])
}

fn is_editor(class: &str, style: i32) -> bool {
    (class.eq_ignore_ascii_case("Edit") || class.eq_ignore_ascii_case("RichEditD2DPT"))
        && style & ES_MULTILINE != 0
        && style & (ES_PASSWORD | ES_READONLY) == 0
}

fn eligible(window: HWND) -> bool {
    // SAFETY: These Win32 window queries validate opaque HWNDs and return value types.
    unsafe {
        IsWindowVisible(window).as_bool()
            && IsWindowEnabled(window).as_bool()
            && IsWindowUnicode(window).as_bool()
            && is_editor(&class(window), GetWindowLongW(window, GWL_STYLE))
    }
}

struct Search {
    remaining: u16,
    found: Option<HWND>,
    ambiguous: bool,
}

unsafe extern "system" fn child(window: HWND, data: LPARAM) -> BOOL {
    // SAFETY: The synchronous enumeration passes its caller's exclusive local state.
    let search = unsafe { &mut *(data.0 as *mut Search) };
    if search.remaining == 0 || (eligible(window) && search.found.replace(window).is_some()) {
        search.ambiguous = true;
        return BOOL(0);
    }
    search.remaining -= 1;
    BOOL(1)
}

fn editor(target: &Target, wait_until: u64) -> Result<HWND, Failure> {
    // A cold launch can foreground the frame just before it creates the editor.
    // Wait only for a missing editor, never for focus to move or existing text to clear.
    loop {
        match inspect_editor(target)? {
            Some(window) => return Ok(window),
            None if now() < wait_until => std::thread::sleep(std::time::Duration::from_millis(25)),
            None => return Err(Failure::Changed),
        }
    }
}

fn inspect_editor(target: &Target) -> Result<Option<HWND>, Failure> {
    target.check()?;
    if !class(target.hwnd()).eq_ignore_ascii_case("Notepad") {
        return Err(Failure::Denied);
    }
    let mut search = Search {
        remaining: 512,
        found: None,
        ambiguous: false,
    };
    // SAFETY: EnumChildWindows invokes child synchronously and cannot outlive search.
    let complete = unsafe {
        EnumChildWindows(
            Some(target.hwnd()),
            Some(child),
            LPARAM((&raw mut search) as isize),
        )
    };
    if !complete.as_bool() || search.ambiguous {
        return Err(Failure::Changed);
    }
    if let Some(window) = search.found
        && input::focused_child(target)? != window
    {
        return Err(Failure::Changed);
    }
    Ok(search.found)
}

// Only these system-marshalled edit messages can cross the process boundary.
// Never select existing text, replace a document, inject keys, save, or retry.
enum Operation<'a> {
    Length,
    Selection,
    Insert(&'a [u16]),
    Read(&'a mut [u16]),
}

fn send(target: &Target, window: HWND, operation: Operation<'_>) -> Result<usize, Failure> {
    if !eligible(window) || input::focused_child(target)? != window {
        return Err(Failure::Changed);
    }
    target.check()?;
    let timeout = target.expires.saturating_sub(now()).min(300) as u32;
    if timeout == 0 {
        return Err(Failure::Expired);
    }
    let (message, w, l) = match operation {
        Operation::Length => (WM_GETTEXTLENGTH, 0, 0),
        Operation::Selection => (EM_GETSEL, 0, 0),
        Operation::Insert(note) => (EM_REPLACESEL, 1, note.as_ptr() as isize),
        Operation::Read(buffer) => (WM_GETTEXT, buffer.len(), buffer.as_mut_ptr() as isize),
    };
    let mut result = 0;
    // SAFETY: All messages are below WM_USER. The target belongs to a different
    // process so Windows marshals the terminated text or sized output buffer.
    // No cross-process pointer is dereferenced by the helper.
    let sent = unsafe {
        SendMessageTimeoutW(
            window,
            message,
            WPARAM(w),
            LPARAM(l),
            SMTO_ABORTIFHUNG | SMTO_BLOCK | SMTO_ERRORONEXIT,
            timeout,
            Some(&mut result),
        )
    };
    if sent.0 == 0 {
        Err(Failure::Failed)
    } else {
        Ok(result)
    }
}

fn insert(
    text: &str,
    mut dispatch: impl FnMut(Operation<'_>) -> Result<usize, Failure>,
) -> Result<(), Failure> {
    let note: Vec<u16> = text.encode_utf16().chain([0]).collect();
    if dispatch(Operation::Length)? != 0 || dispatch(Operation::Selection)? != 0 {
        return Err(Failure::NoteOccupied);
    }
    // A timeout or mismatch from here on can mean that the edit already happened.
    dispatch(Operation::Insert(&note)).map_err(|_| Failure::NoteUnverified)?;
    let expected = note.len() - 1;
    let mut buffer = [0u16; 402]; // one extra code unit reveals a trailing character
    let read = dispatch(Operation::Read(&mut buffer)).map_err(|_| Failure::NoteUnverified)?;
    if read != expected || buffer[..expected] != note[..expected] {
        return Err(Failure::NoteUnverified);
    }
    Ok(())
}

pub(crate) fn write(target: &Target, text: &str) -> Result<(), Failure> {
    if !valid(text) {
        return Err(Failure::Denied);
    }
    target.check()?;
    // SAFETY: The owned non-inheritable process handle pins the PID during verification.
    let process = unsafe {
        Owned::new(
            OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, target.pid)
                .map_err(|_| Failure::Denied)?,
        )
    };
    verify_image(*process)?;
    let window = editor(target, now() + 800)?;
    insert(text, |op| send(target, window, op))?;
    if editor(target, 0) != Ok(window) {
        return Err(Failure::NoteUnverified);
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn plain_one_line_text_only() {
        assert!(valid("Hei 👋"));
        assert!(valid(&"👋".repeat(200)));
        for bad in [
            "",
            "   ",
            "\u{202e}abc",
            "a\nb",
            "\0",
            "\u{061c}x",
            "a\tb",
            &"👋".repeat(201),
        ] {
            assert!(!valid(bad));
        }
    }

    #[test]
    fn only_system_editor_and_installed_package() {
        assert!(is_editor("Edit", ES_MULTILINE));
        assert!(is_editor("RichEditD2DPT", ES_MULTILINE));
        assert!(!is_editor("Edit", 0));
        assert!(!is_editor("Edit", ES_MULTILINE | ES_READONLY));
        assert!(!is_editor("Edit", ES_MULTILINE | ES_PASSWORD));
        assert!(!is_editor("TextBox", ES_MULTILINE));
        let path = r"C:\WindowsApps\Sample\Notepad\Notepad.exe";
        let root = r"C:\WindowsApps\Sample";
        assert!(installed_image(path, FAMILY, root));
        assert!(!installed_image(path, "OtherFamily", root));
        assert!(!installed_image(r"C:\User\Notepad.exe", FAMILY, root));
        assert!(!installed_image(
            r"C:\WindowsApps\SampleX\Notepad\Notepad.exe",
            FAMILY,
            root
        ));
    }

    #[test]
    fn declines_existing_text_or_a_changed_selection() {
        for length in [0, 1] {
            let result = insert("Hello", |op| match op {
                Operation::Length => Ok(length),
                Operation::Selection => Ok(1),
                _ => panic!("unexpected edit"),
            });
            assert_eq!(result, Err(Failure::NoteOccupied));
        }
    }

    #[test]
    fn exactly_one_insertion_even_if_the_receipt_is_lost() {
        for content in [None, Some("He"), Some("Hej"), Some("Hei!"), Some("Hei")] {
            let mut writes = 0;
            let result = insert("Hei", |op| match op {
                Operation::Length | Operation::Selection => Ok(0),
                Operation::Insert(note) => {
                    assert_eq!(note, [72, 101, 105, 0]);
                    writes += 1;
                    if content.is_none() {
                        return Err(Failure::Failed);
                    }
                    Ok(0)
                }
                Operation::Read(buffer) => {
                    let text = content.unwrap();
                    for (dest, unit) in buffer.iter_mut().zip(text.encode_utf16()) {
                        *dest = unit;
                    }
                    Ok(text.len())
                }
            });
            assert_eq!(writes, 1);
            if content == Some("Hei") {
                assert_eq!(result, Ok(()));
            } else {
                assert_eq!(result, Err(Failure::NoteUnverified));
            }
        }
    }
}
