use crate::{Failure, launch};
use serde::Deserialize;
use std::fs::File;
use std::io::Read;
use std::path::Path;

// Require an existing approval matching every field of the reviewed shortcut.
// Ignore all unrelated preferences, including the Windows-protected gateway credential.
#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct Settings {
    favorites: Vec<Favorite>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
struct Favorite {
    name: String,
    path: String,
    fingerprint: String,
}

fn select(bytes: &[u8], name: &str, path: &str, fingerprint: &str) -> Result<Favorite, Failure> {
    let settings: Settings = serde_json::from_slice(bytes).map_err(|_| Failure::Changed)?;
    let mut matches = settings
        .favorites
        .into_iter()
        .filter(|app| app.name == name);
    let favorite = matches.next().ok_or(Failure::Changed)?;
    if matches.next().is_some()
        || favorite.path != path
        || favorite.fingerprint != fingerprint
        || Path::new(&favorite.path)
            .file_stem()
            .and_then(|stem| stem.to_str())
            != Some(name)
    {
        return Err(Failure::Changed);
    }
    Ok(favorite)
}

pub(crate) fn open(
    name: &str,
    reviewed_path: &str,
    fingerprint: &str,
    expires: u64,
) -> Result<(), Failure> {
    approved(name, reviewed_path, fingerprint)?;
    launch::executable(reviewed_path, Some(fingerprint), expires)
}

pub(crate) fn approved(name: &str, reviewed_path: &str, fingerprint: &str) -> Result<(), Failure> {
    if name.is_empty()
        || fingerprint.len() != 64
        || !fingerprint.bytes().all(|byte| byte.is_ascii_hexdigit())
    {
        return Err(Failure::Denied);
    }
    let local = std::env::var_os("LOCALAPPDATA").ok_or(Failure::Denied)?;
    let path = Path::new(&local).join(r"Clicky\glide.json");
    let mut bytes = Vec::new();
    File::open(path)
        .and_then(|file| file.take(512 * 1024 + 1).read_to_end(&mut bytes))
        .map_err(|_| Failure::Changed)?;
    if bytes.len() > 512 * 1024 {
        return Err(Failure::Denied);
    }
    select(&bytes, name, reviewed_path, fingerprint).map(|_| ())
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn a_favorite_must_still_be_unique_and_approved() {
        let hash = "0A".repeat(32);
        let path = r"C:\Apps\Example.exe";
        let app = json!({"Name":"Example", "Path":r"C:\Apps\Example.exe", "Fingerprint":hash});
        let valid = json!({"Favorites":[app], "Other":"ignored"}).to_string();
        assert!(select(valid.as_bytes(), "Example", path, &hash).is_ok());
        assert!(select(valid.as_bytes(), "Example", r"C:\Other\Example.exe", &hash).is_err());
        assert!(select(valid.as_bytes(), "Other", path, &hash).is_err());
        assert!(select(valid.as_bytes(), "Example", path, &"00".repeat(32)).is_err());
        let duplicate = json!({"Favorites":[app,app]}).to_string();
        assert!(select(duplicate.as_bytes(), "Example", path, &hash).is_err());
        let renamed = valid.replace("Example.exe", "Other.exe");
        assert!(select(renamed.as_bytes(), "Example", path, &hash).is_err());
    }
}
