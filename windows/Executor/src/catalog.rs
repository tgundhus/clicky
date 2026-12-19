use crate::{Failure, check_deadline};
use regex::Regex;
use serde::Deserialize;
use std::path::Path;
use std::sync::LazyLock;
use windows::Win32::Globalization::{CSTR_EQUAL, CompareStringOrdinal};
use windows::Win32::System::Com::{CLSCTX_INPROC_SERVER, CoCreateInstance, CoTaskMemFree};
use windows::Win32::System::Variant::{VT_BSTR, VT_EMPTY, VT_LPWSTR, VT_NULL};
use windows::Win32::UI::Shell::{
    AO_NOERRORUI, ApplicationActivationManager, BHID_EnumItems, FOLDERID_AppsFolder,
    IApplicationActivationManager, IEnumShellItems, IShellItem, IShellItem2, KF_FLAG_DEFAULT,
    PropertiesSystem::PSGetPropertyKeyFromName, SHGetKnownFolderItem, SIGDN,
    SIGDN_DESKTOPABSOLUTEPARSING, SIGDN_NORMALDISPLAY,
};
use windows::core::{BSTR, HSTRING, Interface, PCWSTR, w};

#[derive(Deserialize, PartialEq)]
#[serde(deny_unknown_fields)]
pub(crate) struct Entry {
    name: String,
    pub(crate) id: String,
    pub(crate) package: String,
    pub(crate) target: String,
    arguments: String,
}

// Mirror AppCatalog.cs here. The UI's filtered index is only a search aid.
const CHROMIUM_SHORTCUTS: [&str; 4] = ["msedge.exe", "chrome.exe", "brave.exe", "vivaldi.exe"];

pub(crate) fn restricted(name: &str) -> bool {
    static RESTRICTED: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(concat!(
            r"(?i)uninstall|unins\d|remove|setup|installer|updater|repair|administrat|terminal|powershell|shell|prompt|",
            r"script|regedit|taskmgr|task manager|windows tools|computer management|control panel|event viewer|",
            r"device manager|task scheduler|registry editor|conemu|mintty|alacritty|wezterm|windows security|",
            r"\b(admin|cmd|pwsh|bash|wsl|sudo|runas|python\w*|node|ruby|perl|reg|mmc|mshta|msiexec|rundll32|",
            r"regsvr32|conhost|diskpart|shutdown|install|update|reset|cleanup|ubuntu|debian|wt|services|bcdedit|",
            r"control|netsh|msconfig|schtasks|sc|csc|msbuild|dotnet|javaw?|wslhost|cmder|zsh|sh)\b"
        ))
        .expect("fixed application exclusion pattern")
    });
    RESTRICTED.is_match(name)
}

impl Entry {
    pub(crate) fn allowed(&self) -> bool {
        if self.name.is_empty()
            || self.name.encode_utf16().count() > 100
            || self.name.trim() != self.name
            || self
                .name
                .contains(['\\', '/', ':', '"', '|', '&', ';', '<', '>'])
            || self.id.is_empty()
            || self.name.contains(char::is_control)
            || self.id.contains(char::is_control)
            || restricted(&self.name)
            || restricted(&self.id)
        {
            return false;
        }
        if !self.package.is_empty() {
            let Some((family, application)) = self.id.split_once('!') else {
                return false;
            };
            let id_character = |byte: u8| byte.is_ascii_alphanumeric() || b"-.".contains(&byte);
            return family == self.package
                && !application.is_empty()
                && family
                    .bytes()
                    .all(|byte| byte == b'_' || id_character(byte))
                && application.bytes().all(id_character)
                && self.target.is_empty()
                && self.arguments.is_empty();
        }

        // launch::executable independently checks the drive, physical path and file handle.
        let target = Path::new(&self.target);
        target.is_absolute()
            && target
                .extension()
                .is_some_and(|extension| extension.eq_ignore_ascii_case("exe"))
            && target
                .file_stem()
                .and_then(|stem| stem.to_str())
                .is_some_and(|stem| !restricted(stem))
            && (self.arguments.is_empty()
                || (target.file_name().is_some_and(|name| {
                    CHROMIUM_SHORTCUTS
                        .iter()
                        .any(|known| name.eq_ignore_ascii_case(known))
                }) && self.arguments == "--source-shortcut-location=start-menu"))
    }

    fn read(item: &IShellItem) -> Result<Self, Failure> {
        let details: IShellItem2 = item.cast().map_err(|_| Failure::Changed)?;
        let property = |name: PCWSTR| -> Result<String, Failure> {
            let mut key = Default::default();
            // SAFETY: The only inputs are static, terminated property names below.
            unsafe { PSGetPropertyKeyFromName(name, &mut key) }.map_err(|_| Failure::Failed)?;
            // SAFETY: The property key and item are live on the same COM thread.
            let value = unsafe { details.GetProperty(&key) }.map_err(|_| Failure::Changed)?;
            match value.vt() {
                VT_EMPTY | VT_NULL => Ok(String::new()),
                VT_BSTR | VT_LPWSTR => {
                    let text = BSTR::try_from(&value).map_err(|_| Failure::Changed)?;
                    String::try_from(text).map_err(|_| Failure::Changed)
                }
                _ => Err(Failure::Changed),
            }
        };
        Ok(Self {
            name: display_name(item, SIGDN_NORMALDISPLAY)?.trim().to_owned(),
            id: display_name(item, SIGDN_DESKTOPABSOLUTEPARSING)?,
            package: property(w!("System.AppUserModel.PackageFamilyName"))?,
            target: property(w!("System.Link.TargetParsingPath"))?,
            arguments: property(w!("System.Link.Arguments"))?,
        })
    }
}

fn display_name(item: &IShellItem, format: SIGDN) -> Result<String, Failure> {
    // SAFETY: GetDisplayName returns an owned, NUL-terminated COM allocation. Copy
    // before releasing it exactly once, even when decoding the UTF-16 fails.
    unsafe {
        let name = item.GetDisplayName(format).map_err(|_| Failure::Changed)?;
        if name.is_null() {
            return Err(Failure::Changed);
        }
        let result = name.to_string();
        CoTaskMemFree(Some(name.0.cast()));
        result.map_err(|_| Failure::Changed)
    }
}

fn start_items() -> windows::core::Result<IEnumShellItems> {
    // SAFETY: Use the Windows AppsFolder namespace on the initialized COM thread.
    // Never parse a caller-controlled path, identifier, or URI as a shell item.
    unsafe {
        let root: IShellItem = SHGetKnownFolderItem(&FOLDERID_AppsFolder, KF_FLAG_DEFAULT, None)?;
        root.BindToHandler(None, &BHID_EnumItems)
    }
}

fn next_item(items: &IEnumShellItems) -> Result<Option<IShellItem>, Failure> {
    let mut item = None;
    // SAFETY: Exactly one writable slot is provided, so the count output is optional.
    unsafe { items.Next(std::slice::from_mut(&mut item), None) }.map_err(|_| Failure::Changed)?;
    Ok(item)
}

pub(crate) fn resolve(expected: &Entry, expires: u64) -> Result<Entry, Failure> {
    check_deadline(expires)?;
    if !expected.allowed() {
        return Err(Failure::Denied);
    }

    let items = start_items().map_err(|_| Failure::Failed)?;
    let wanted: Vec<u16> = expected.name.encode_utf16().collect();
    let mut selected = None;
    while let Some(item) = next_item(&items)? {
        check_deadline(expires)?;
        let name: Vec<u16> = display_name(&item, SIGDN_NORMALDISPLAY)?
            .trim()
            .encode_utf16()
            .collect();
        // SAFETY: Both UTF-16 slices live through the length-delimited comparison.
        let comparison = unsafe { CompareStringOrdinal(&wanted, &name, true) };
        if comparison.0 == 0 {
            return Err(Failure::Changed);
        }
        if comparison == CSTR_EQUAL {
            if selected.is_some() {
                return Err(Failure::Changed);
            }
            selected = Some(item);
        }
    }
    let current = Entry::read(&selected.ok_or(Failure::Changed)?)?;
    if &current != expected {
        return Err(Failure::Changed);
    }
    check_deadline(expires)?;
    Ok(current)
}

pub(crate) fn launch(entry: Entry, expires: u64) -> Result<(), Failure> {
    let current = resolve(&entry, expires)?;
    if current.package.is_empty() {
        // Even the one permitted Edge metadata flag is never passed as an argument.
        return crate::launch::executable(&current.target, None, expires);
    }

    let id = HSTRING::from(&current.id);
    // SAFETY: COM is initialized and the manager is only used on this thread.
    let manager: IApplicationActivationManager =
        unsafe { CoCreateInstance(&ApplicationActivationManager, None, CLSCTX_INPROC_SERVER) }
            .map_err(|_| Failure::Failed)?;
    check_deadline(expires)?;
    // SAFETY: The verified AppsFolder ID lives through the call and contains no NUL.
    // This activates a package with no argument, file, protocol or shell verb.
    unsafe { manager.ActivateApplication(&id, PCWSTR::null(), AO_NOERRORUI) }
        .map(|_| ())
        .map_err(|_| Failure::Failed)
}

#[cfg(test)]
mod tests {
    use super::*;
    use windows::Win32::System::Com::{COINIT_MULTITHREADED, CoInitializeEx, CoUninitialize};

    fn sample() -> Entry {
        Entry {
            name: "Example".into(),
            id: "Example.Reader".into(),
            package: String::new(),
            target: r"C:\Apps\Reader.exe".into(),
            arguments: String::new(),
        }
    }

    #[test]
    fn denies_unreviewed_arguments_and_restricted_targets() {
        let mut entry = sample();
        assert!(entry.allowed());
        for value in [
            "Installer",
            "PowerShell 7",
            "cmd",
            "Foo & Bar",
            "Example\0",
            "Task Manager",
        ] {
            let mut invalid = sample();
            invalid.name = value.into();
            assert!(!invalid.allowed());
        }
        for value in [
            "",
            "Example.Console\0",
            "Microsoft.WindowsTerminal_abc!App",
            "Example.wsl",
        ] {
            let mut invalid = sample();
            invalid.id = value.into();
            assert!(!invalid.allowed());
        }
        for target in [
            r"C:\Apps\pwsh.exe",
            r"C:\Apps\unins000.exe",
            r"C:\Apps\Test.cmd",
            "reader.exe",
        ] {
            let mut invalid = sample();
            invalid.target = target.into();
            assert!(!invalid.allowed());
        }
        entry.arguments = "--source-shortcut-location=start-menu".into();
        assert!(!entry.allowed());
        entry.target = r"C:\Apps\msedge.exe".into();
        assert!(entry.allowed());
        entry.target = r"C:\Apps\brave.exe".into();
        assert!(entry.allowed());
        entry.target = r"C:\Apps\notepad.exe".into();
        assert!(!entry.allowed());
        entry.target = r"C:\Apps\msedge.exe".into();
        entry.arguments.push_str(" https://example.com");
        assert!(!entry.allowed());
        assert!(matches!(resolve(&sample(), 0), Err(Failure::Expired)));
        assert!(matches!(
            resolve(&entry, crate::now() + 5000),
            Err(Failure::Denied)
        ));
    }

    #[test]
    fn package_must_match_exact_identity_and_have_no_secondary_target() {
        let mut entry = Entry {
            id: "Example.Reader_abc!App".into(),
            package: "Example.Reader_abc".into(),
            ..sample()
        };
        assert!(!entry.allowed());
        entry.target.clear();
        assert!(entry.allowed());
        for value in [
            "Other_abc!App",
            "Example.Reader_abc!",
            "Example.Reader_abc!App!Other",
            "Example.Reader_abc!App\0Other",
            "Example.Reader_abc!App /open",
        ] {
            entry.id = value.into();
            assert!(!entry.allowed());
        }
    }

    #[test]
    #[ignore = "Reads the current Windows Start catalog. Does not launch anything."]
    fn resolves_live_apps_without_launching() {
        // SAFETY: This worker thread initializes and releases its own COM apartment.
        unsafe { CoInitializeEx(None, COINIT_MULTITHREADED).ok().unwrap() };
        {
            let items = start_items().unwrap();
            let mut names = std::collections::HashMap::new();
            while let Some(item) = next_item(&items).unwrap() {
                let name = display_name(&item, SIGDN_NORMALDISPLAY).unwrap();
                names
                    .entry(name.trim().to_uppercase())
                    .and_modify(|existing| *existing = None)
                    .or_insert(Some(item));
            }
            let mut examples = [None, None];
            for item in names.into_values().flatten() {
                if let Ok(entry) = Entry::read(&item)
                    && entry.allowed()
                {
                    examples[usize::from(!entry.package.is_empty())].get_or_insert(entry);
                }
            }
            assert!(examples.iter().any(Option::is_some));
            for mut entry in examples.into_iter().flatten() {
                let started = std::time::Instant::now();
                assert!(resolve(&entry, crate::now() + 5000).is_ok());
                eprintln!("Verified Start entry in {:?}", started.elapsed());
                entry.id.push('x');
                assert!(matches!(
                    resolve(&entry, crate::now() + 5000),
                    Err(Failure::Changed)
                ));
            }
        }
        // SAFETY: All COM interfaces have dropped.
        unsafe { CoUninitialize() };
    }
}
