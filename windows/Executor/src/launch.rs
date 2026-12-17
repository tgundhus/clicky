use crate::{Failure, catalog, check_deadline};
use regex::Regex;
use sha2::{Digest, Sha256};
use std::fs::{File, OpenOptions};
use std::io::Read;
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::os::windows::io::AsRawHandle;
use std::sync::LazyLock;
use std::thread;
use windows::Win32::Foundation::{CloseHandle, HANDLE};
use windows::Win32::Storage::FileSystem::{
    FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT,
    FILE_NAME_NORMALIZED, FILE_SHARE_READ, GetDriveTypeW, GetFinalPathNameByHandleW,
};
use windows::Win32::System::Com::{
    COINIT_APARTMENTTHREADED, COINIT_DISABLE_OLE1DDE, CoInitializeEx, CoUninitialize,
};
use windows::Win32::System::SystemInformation::{GetSystemDirectoryW, GetSystemWindowsDirectoryW};
use windows::Win32::System::Threading::{
    CREATE_DEFAULT_ERROR_MODE, CreateProcessW, PROCESS_INFORMATION, STARTUPINFOW,
};
use windows::Win32::System::WindowsProgramming::DRIVE_FIXED;
use windows::Win32::UI::Shell::{
    SEE_MASK_FLAG_NO_UI, SEE_MASK_NOASYNC, SHELLEXECUTEINFOW, ShellExecuteExW,
};
use windows::Win32::UI::WindowsAndMessaging::SW_SHOWNORMAL;
use windows::core::{HSTRING, PCWSTR, PWSTR, w};

fn valid_website(address: &str) -> bool {
    // Only accept the ASCII representation emitted by System.Uri. Reject ambiguous
    // authority parsing and quoted or multiline arguments before consulting the shell.
    static HOST: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"\A(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\.)+[a-zA-Z]{2,63}\z")
            .unwrap()
    });
    let (rest, default_port) = if let Some(rest) = address.strip_prefix("https://") {
        (rest, ":443")
    } else if let Some(rest) = address.strip_prefix("http://") {
        (rest, ":80")
    } else {
        return false;
    };
    let authority = rest.split(['/', '?', '#']).next().unwrap_or_default();
    let host = authority.strip_suffix(default_port).unwrap_or(authority);
    if address.len() > 2048
        || host.len() > 253
        || !HOST.is_match(host)
        || host.to_ascii_lowercase().ends_with(".localhost")
        || !address.bytes().all(|byte| byte.is_ascii_graphic())
        || address.contains(['\\', '"', '<', '>', '@'])
    {
        return false;
    }
    rest.split('%').skip(1).all(|escape| {
        escape
            .get(..2)
            .and_then(|pair| u8::from_str_radix(pair, 16).ok())
            .is_some_and(|byte| !byte.is_ascii_control() && !matches!(byte, b'"' | b'\\'))
    })
}

pub(crate) fn website(address: &str, expires: u64) -> Result<(), Failure> {
    if !valid_website(address) {
        return Err(Failure::Denied);
    }
    check_deadline(expires)?;
    // UI Automation uses an MTA. Some browser handlers require their own STA.
    thread::scope(|scope| {
        thread::Builder::new()
            .spawn_scoped(scope, || {
                // SAFETY: This newly created thread exclusively owns the COM apartment.
                unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE) }
                    .ok()
                    .map_err(|_| Failure::Failed)?;
                let result = open_url(address, expires);
                // SAFETY: Paired with the successful initialization on this same thread.
                unsafe { CoUninitialize() };
                result
            })
            .map_err(|_| Failure::Failed)?
            .join()
            .unwrap_or(Err(Failure::Failed))
    })
}

fn open_url(address: &str, expires: u64) -> Result<(), Failure> {
    let url = HSTRING::from(address);
    let mut request = SHELLEXECUTEINFOW {
        cbSize: size_of::<SHELLEXECUTEINFOW>() as u32,
        fMask: SEE_MASK_NOASYNC | SEE_MASK_FLAG_NO_UI,
        lpVerb: w!("open"),
        lpFile: PCWSTR(url.as_ptr()),
        nShow: SW_SHOWNORMAL.0,
        ..Default::default()
    };
    check_deadline(expires)?;
    // SAFETY: The terminated URL and verb outlive this synchronous call. No parameters
    // or environment expansion are requested, and no process handle is returned.
    unsafe { ShellExecuteExW(&mut request) }.map_err(|_| Failure::Failed)
}

pub(crate) fn builtin_path(name: &str) -> Result<String, Failure> {
    let filename = match name {
        "calculator" => "calc.exe",
        "notepad" => "notepad.exe",
        "file explorer" => "explorer.exe",
        _ => return Err(Failure::Denied),
    };
    let mut directory = [0u16; 260];
    // SAFETY: Both functions receive the actual capacity of the writable buffer.
    let length = unsafe {
        if name == "file explorer" {
            GetSystemWindowsDirectoryW(Some(&mut directory))
        } else {
            GetSystemDirectoryW(Some(&mut directory))
        }
    } as usize;
    if length == 0 || length >= directory.len() {
        return Err(Failure::Failed);
    }
    let folder = String::from_utf16(&directory[..length]).map_err(|_| Failure::Failed)?;
    Ok(format!(r"{folder}\{filename}"))
}

pub(crate) fn builtin(name: &str, expires: u64) -> Result<(), Failure> {
    executable(&builtin_path(name)?, None, expires)
}

fn valid_path(path: &str) -> bool {
    static DEVICE: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"(?i)\A(?:con|aux|nul|prn|conin\$|conout\$|(?:com|lpt)[0-9¹²³]) *(?:\.|\z)")
            .unwrap()
    });
    if path.len() > 4096
        || !path.as_bytes().first().is_some_and(u8::is_ascii_alphabetic)
        || path.get(1..3) != Some(":\\")
        || path.chars().any(char::is_control)
        || path[3..].contains([':', '"', '<', '>', '|', '*', '?', '/'])
    {
        return false;
    }
    let mut parts = path[3..].split('\\');
    let filename = parts.next_back().unwrap_or_default();
    let Some((stem, extension)) = filename.rsplit_once('.') else {
        return false;
    };
    let valid_part = |part: &str| {
        !part.is_empty() && !part.ends_with('.') && part.trim() == part && !DEVICE.is_match(part)
    };
    extension.eq_ignore_ascii_case("exe")
        && valid_part(stem)
        && parts.all(valid_part)
        && !stem.to_ascii_lowercase().contains(".exe ")
        && !catalog::restricted(stem)
}

// Each directory stays open without delete sharing during hashing and process creation.
// Open one level at a time so a junction cannot redirect the next lookup to a network share.
pub(crate) struct PinnedApplication {
    _directories: Vec<File>,
    image: File,
}

fn pin(path: &str) -> Result<PinnedApplication, Failure> {
    if !valid_path(path) {
        return Err(Failure::Denied);
    }
    let root = HSTRING::from(&path[..3]);
    // SAFETY: The drive root is a terminated string valid for the duration of the call.
    if unsafe { GetDriveTypeW(&root) } != DRIVE_FIXED {
        return Err(Failure::Denied);
    }
    let mut directories = Vec::new();
    let mut options = OpenOptions::new();
    options
        .read(true)
        .share_mode(FILE_SHARE_READ.0)
        .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT.0 | FILE_FLAG_BACKUP_SEMANTICS.0);
    for (end, _) in path.match_indices('\\').skip(1) {
        let directory = options.open(&path[..end]).map_err(|_| Failure::Changed)?;
        let metadata = directory.metadata().map_err(|_| Failure::Changed)?;
        if !metadata.is_dir() || metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT.0 != 0 {
            return Err(Failure::Denied);
        }
        directories.push(directory);
    }

    let image = options.open(path).map_err(|_| Failure::Changed)?;
    let metadata = image.metadata().map_err(|_| Failure::Changed)?;
    if !metadata.is_file() || metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT.0 != 0 {
        return Err(Failure::Denied);
    }

    // Reject DOS aliases that could disguise a restricted executable or a substituted drive.
    let mut final_name = vec![0u16; path.len() + 5];
    // SAFETY: The borrowed handle belongs to the live File and the buffer is writable.
    let length = unsafe {
        GetFinalPathNameByHandleW(
            HANDLE(image.as_raw_handle()),
            &mut final_name,
            FILE_NAME_NORMALIZED,
        )
    } as usize;
    if length == 0 || length >= final_name.len() {
        return Err(Failure::Denied);
    }
    let canonical = String::from_utf16(&final_name[..length]).map_err(|_| Failure::Denied)?;
    if !canonical
        .strip_prefix(r"\\?\")
        .is_some_and(|actual| actual.eq_ignore_ascii_case(path))
    {
        return Err(Failure::Denied);
    }
    Ok(PinnedApplication {
        _directories: directories,
        image,
    })
}

fn verify(image: &mut File, fingerprint: &str, expires: u64) -> Result<(), Failure> {
    if fingerprint.len() != 64 || !fingerprint.bytes().all(|byte| byte.is_ascii_hexdigit()) {
        return Err(Failure::Denied);
    }
    let mut hash = Sha256::new();
    let mut buffer = [0u8; 65536];
    loop {
        check_deadline(expires)?;
        let count = image.read(&mut buffer).map_err(|_| Failure::Changed)?;
        if count == 0 {
            break;
        }
        hash.update(&buffer[..count]);
    }
    if format!("{:X}", hash.finalize()) != fingerprint {
        return Err(Failure::Changed);
    }
    Ok(())
}

pub(crate) fn verified_image(
    path: &str,
    fingerprint: Option<&str>,
    expires: u64,
) -> Result<PinnedApplication, Failure> {
    check_deadline(expires)?;
    let mut pinned = pin(path)?;
    if let Some(expected) = fingerprint {
        verify(&mut pinned.image, expected, expires)?;
    }
    Ok(pinned)
}

pub(crate) fn executable(
    path: &str,
    fingerprint: Option<&str>,
    expires: u64,
) -> Result<(), Failure> {
    let _pinned = verified_image(path, fingerprint, expires)?;
    let application = HSTRING::from(path);
    let mut command: Vec<u16> = format!("\"{path}\"\0").encode_utf16().collect();
    let startup = STARTUPINFOW {
        cb: size_of::<STARTUPINFOW>() as u32,
        ..Default::default()
    };
    let mut process = PROCESS_INFORMATION::default();
    check_deadline(expires)?;
    // SAFETY: The verified absolute application path and mutable, quoted argv[0] are
    // terminated and live through the call. No handles, including broker pipes, are inherited.
    unsafe {
        CreateProcessW(
            &application,
            Some(PWSTR(command.as_mut_ptr())),
            None,
            None,
            false,
            CREATE_DEFAULT_ERROR_MODE,
            None,
            PCWSTR::null(),
            &startup,
            &mut process,
        )
        .map_err(|_| Failure::Failed)?;
        // The two handles are owned only on success and the launched app runs independently.
        let _ = CloseHandle(process.hThread);
        let _ = CloseHandle(process.hProcess);
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn web_destinations_are_single_publicly_formatted_hosts() {
        for url in [
            "https://vg.no/",
            "http://example.org:80/SomePage",
            "https://example.org:443/",
            "https://mail.google.com/mail/?authuser=test%2Balias%40example.org",
            "https://outlook.office.com/owa/?path=/mail&login_hint=test%40example.org",
        ] {
            assert!(valid_website(url), "{url}");
        }
        for url in [
            "file:///C:/app.exe",
            "https:///vg.no",
            "javascript:alert(1)",
            "https://vg.no@bad.test",
            "https://localhost/",
            "https://a.localhost/",
            "https://127.0.0.1/",
            "http://[::1]/",
            "https://vg.no:80/",
            "https://vg.no:8080/",
            "https://vg.no:443:443/",
            "https://-bad.test/",
            "https://vg.no\\more",
            "https://a.test/\0",
            "https://a.test/%0d",
            "https://vg.no/%22",
            "https://vg.no/\" --other",
            "https://vg.no/%",
            "https://vg.no/\n",
        ] {
            assert!(!valid_website(url), "{url:?}");
        }
    }

    #[test]
    fn executable_policy_rejects_aliases_and_arguments() {
        assert!(valid_path(r"C:\Program Files (x86)\Browser\browser.EXE"));
        for path in [
            r"\\host\share\reader.exe",
            r"\\?\C:\reader.exe",
            r"C:reader.exe",
            r"C:\cmd.exe",
            r"C:\App\..\reader.exe",
            r"C:\Aux.txt\reader.exe",
            r"C:\Tools.\reader.exe",
            r"C:\\reader.exe",
            r"C:\reader.exe:hidden.exe",
            r"C:\reader.exe --other.exe",
            r"C:\reader.exe /other.exe",
            r"C:\reader.cmd",
            r"C:\COM1.exe",
            "C:\\app\0.exe",
        ] {
            assert!(!valid_path(path), "{path:?}");
        }
    }

    #[test]
    fn builtins_resolve_and_pin_without_launching() {
        for name in ["calculator", "notepad", "file explorer"] {
            let path = builtin_path(name).unwrap();
            // Some Windows editions omit optional accessories.
            if std::path::Path::new(&path).exists() {
                assert!(pin(&path).is_ok(), "{name}");
            }
        }
        assert!(builtin_path("explorer.exe").is_err());
    }

    #[test]
    fn hash_must_match_the_pinned_image_before_the_deadline() {
        let path = builtin_path("file explorer").unwrap();
        let mut pinned = pin(&path).unwrap();
        let hash = format!("{:X}", Sha256::digest(std::fs::read(path).unwrap()));
        assert_eq!(verify(&mut pinned.image, &hash, 0), Err(Failure::Expired));
        assert_eq!(
            verify(&mut pinned.image, &hash, crate::now() + 5000),
            Ok(())
        );
        use std::io::Seek;
        pinned.image.rewind().unwrap();
        assert_eq!(
            verify(&mut pinned.image, &"00".repeat(32), crate::now() + 5000),
            Err(Failure::Changed)
        );
    }
}
