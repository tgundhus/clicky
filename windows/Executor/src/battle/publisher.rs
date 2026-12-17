use crate::{Failure, check_deadline, launch};
use windows::Win32::{
    Foundation::{HANDLE, HWND},
    Security::{
        Cryptography::{
            CERT_NAME_ATTR_TYPE, CertGetNameStringW, szOID_COMMON_NAME, szOID_ORGANIZATION_NAME,
        },
        WinTrust::{
            WINTRUST_ACTION_GENERIC_VERIFY_V2, WINTRUST_DATA, WINTRUST_DATA_0, WINTRUST_FILE_INFO,
            WTD_CACHE_ONLY_URL_RETRIEVAL, WTD_CHOICE_FILE, WTD_STATEACTION_CLOSE,
            WTD_STATEACTION_VERIFY, WTD_UI_NONE, WTHelperGetProvCertFromChain,
            WTHelperGetProvSignerFromChain, WTHelperProvDataFromStateData, WinVerifyTrust,
        },
    },
};
use windows::core::{HSTRING, PCWSTR};

// Only accept the primary signer of the signature Windows actually verified.
// A file may contain other certificates, including an unrelated timestamp signer.
unsafe fn verified_blizzard_signer(state: HANDLE) -> bool {
    const PUBLISHER: &str = "Blizzard Entertainment, Inc.";
    // SAFETY: The caller owns a successful, still-open WinVerifyTrust state. All
    // provider pointers are borrowed until CLOSE. Check each before following it.
    unsafe {
        let provider = WTHelperProvDataFromStateData(state);
        if provider.is_null() {
            return false;
        }
        let signer = WTHelperGetProvSignerFromChain(provider, 0, false, 0);
        if signer.is_null() {
            return false;
        }
        let Some(leaf) = WTHelperGetProvCertFromChain(signer, 0).as_ref() else {
            return false;
        };
        if leaf.pCert.is_null() || leaf.fSelfSigned.as_bool() || leaf.fTestCert.as_bool() {
            return false;
        }
        [szOID_COMMON_NAME, szOID_ORGANIZATION_NAME]
            .into_iter()
            .all(|oid| {
                let mut name = [0u16; 128];
                let length = CertGetNameStringW(
                    leaf.pCert,
                    CERT_NAME_ATTR_TYPE,
                    0,
                    Some(oid.as_ptr().cast()),
                    Some(&mut name),
                ) as usize;
                length > 1
                    && length < name.len()
                    && name[..length - 1]
                        .iter()
                        .copied()
                        .eq(PUBLISHER.encode_utf16())
            })
    }
}

pub(super) fn verify(path: &str, expires: u64) -> Result<launch::PinnedApplication, Failure> {
    // Keep the executable and every parent pinned against replacement through the action.
    let pinned = launch::verified_image(path, None, expires)?;
    let path = HSTRING::from(path);
    let mut file = WINTRUST_FILE_INFO {
        cbStruct: size_of::<WINTRUST_FILE_INFO>() as u32,
        pcwszFilePath: PCWSTR(path.as_ptr()),
        ..Default::default()
    };
    let mut data = WINTRUST_DATA {
        cbStruct: size_of::<WINTRUST_DATA>() as u32,
        dwUIChoice: WTD_UI_NONE,
        dwUnionChoice: WTD_CHOICE_FILE,
        Anonymous: WINTRUST_DATA_0 {
            pFile: &raw mut file,
        },
        dwStateAction: WTD_STATEACTION_VERIFY,
        dwProvFlags: WTD_CACHE_ONLY_URL_RETRIEVAL,
        ..Default::default()
    };
    let mut action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
    let no_ui = HWND(-1isize as *mut _);
    // SAFETY: File, terminated path and trust data outlive both calls. Pair every
    // VERIFY with CLOSE, including unsuccessful or publisher-mismatched checks.
    let trusted = unsafe {
        let status = WinVerifyTrust(no_ui, &raw mut action, (&raw mut data).cast());
        let accepted = status == 0
            && !data.hWVTStateData.is_invalid()
            && verified_blizzard_signer(data.hWVTStateData);
        data.dwStateAction = WTD_STATEACTION_CLOSE;
        WinVerifyTrust(no_ui, &raw mut action, (&raw mut data).cast());
        accepted
    };
    check_deadline(expires)?;
    trusted.then_some(pinned).ok_or(Failure::Denied)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rejects_unsigned_and_other_publishers() {
        let unsigned = std::env::current_exe().unwrap();
        let signed = launch::builtin_path("file explorer").unwrap();
        for path in [unsigned.to_str().unwrap(), signed.as_str()] {
            if !std::path::Path::new(path).exists() {
                continue;
            }
            assert!(matches!(
                verify(path, crate::now() + 5000),
                Err(Failure::Denied)
            ));
        }
    }
}
