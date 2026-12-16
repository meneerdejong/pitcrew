//! A livery is published only after the complete payload and its prior files have been verified.
//! The last backup belongs to the selected driver. Undo refuses to overwrite subsequent edits.
use base64::{engine::general_purpose::STANDARD, Engine};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::{
    fs,
    io::{self, Read, Write},
    path::{Component, Path, PathBuf},
};
use tempfile::NamedTempFile;

pub type Result<T> = std::result::Result<T, String>;
pub fn err(e: impl ToString) -> String {
    e.to_string()
}
pub fn slug(s: &str, n: usize, lower: bool) -> bool {
    !s.is_empty()
        && s.len() <= n
        && s.bytes().all(|c| {
            c == b'_'
                || c.is_ascii_digit()
                || c.is_ascii_lowercase()
                || !lower && c.is_ascii_uppercase()
        })
}
pub fn leaf(s: &str) -> bool {
    s.len() <= 160
        && !s.is_empty()
        && s != "."
        && !s.contains("..")
        && !s.ends_with(['.', ' '])
        && s.bytes()
            .all(|c| c.is_ascii_alphanumeric() || b"_. -".contains(&c))
        && !matches!(
            s.split('.')
                .next()
                .unwrap_or("")
                .to_ascii_uppercase()
                .as_str(),
            "NUL"
                | "CON"
                | "PRN"
                | "AUX"
                | "COM1"
                | "COM2"
                | "COM3"
                | "COM4"
                | "COM5"
                | "COM6"
                | "COM7"
                | "COM8"
                | "COM9"
                | "LPT1"
                | "LPT2"
                | "LPT3"
                | "LPT4"
                | "LPT5"
                | "LPT6"
                | "LPT7"
                | "LPT8"
                | "LPT9"
        )
}
fn link(m: &fs::Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        if m.file_attributes() & 0x400 != 0 {
            return true;
        }
    }
    m.file_type().is_symlink()
}
pub fn child(root: &Path, rel: &Path) -> Result<PathBuf> {
    let mut path = root.to_path_buf();
    if rel.as_os_str().is_empty() {
        return Err("Expected a file name".into());
    }
    for c in rel.components() {
        let Component::Normal(name) = c else {
            return Err("Invalid game file path".into());
        };
        path.push(name);
        match fs::symlink_metadata(&path) {
            Ok(m) if link(&m) => return Err(format!("Link: {}", path.display())),
            Ok(_) => {}
            Err(e) if e.kind() == io::ErrorKind::NotFound => {}
            Err(e) => return Err(err(e)),
        }
    }
    Ok(path)
}
pub fn atomic(path: &Path, data: &[u8]) -> Result<()> {
    let parent = path.parent().ok_or("Missing directory")?;
    fs::create_dir_all(parent).map_err(err)?;
    let mut t = NamedTempFile::new_in(parent).map_err(err)?;
    t.write_all(data).map_err(err)?;
    t.as_file().sync_all().map_err(err)?;
    t.persist(path).map_err(err)?;
    Ok(())
}
pub fn read_bounded(p: &Path, max: usize) -> Result<Vec<u8>> {
    let f = fs::File::open(p).map_err(err)?;
    if f.metadata().map_err(err)?.len() > max as u64 {
        return Err("Game file too large".into());
    }
    let mut b = Vec::new();
    f.take(max as u64 + 1).read_to_end(&mut b).map_err(err)?;
    if b.len() > max {
        return Err("Game file too large".into());
    }
    Ok(b)
}
pub fn files(body: &Value, max: usize, extensions: &[&str]) -> Result<Vec<(String, Vec<u8>)>> {
    let list = body["files"]
        .as_array()
        .filter(|l| !l.is_empty() && l.len() <= max)
        .ok_or("Invalid livery file list")?;
    let mut result = Vec::<(String, Vec<u8>)>::new();
    for row in list {
        let name = row["name"]
            .as_str()
            .filter(|n| leaf(n) && n.len() <= 85)
            .ok_or("Invalid texture name")?;
        let ext = name
            .rsplit_once('.')
            .map(|(_, e)| e.to_lowercase())
            .unwrap_or_default();
        if !extensions.contains(&ext.as_str())
            || result.iter().any(|(n, _)| n.eq_ignore_ascii_case(name))
        {
            return Err("Invalid or duplicate texture name".into());
        }
        let b = STANDARD
            .decode(row["b64"].as_str().ok_or("Missing texture")?)
            .map_err(err)?;
        let valid = match ext.as_str() {
            "dds" => b.len() >= 128 && b.starts_with(b"DDS "),
            "png" => b.starts_with(b"\x89PNG\r\n\x1a\n"),
            "jpg" => b.starts_with(&[0xff, 0xd8, 0xff]),
            "tga" if b.len() >= 22 && b[2] == 2 && b[16] == 32 => {
                let w = u16::from_le_bytes([b[12], b[13]]) as usize;
                let h = u16::from_le_bytes([b[14], b[15]]) as usize;
                w > 0
                    && h > 0
                    && w.checked_mul(h)
                        .and_then(|v| v.checked_mul(4))
                        .is_some_and(|v| v <= b.len().saturating_sub(18 + usize::from(b[0])))
            }
            _ => false,
        };
        if !valid {
            return Err(format!("Invalid {name}"));
        }
        result.push((name.into(), b));
    }
    Ok(result)
}
pub type Changes = Vec<(PathBuf, Vec<u8>)>;

#[derive(Serialize, Deserialize)]
struct Entry {
    rel: PathBuf,
    prior: bool,
    installed: String,
}
#[derive(Serialize, Deserialize)]
struct Receipt {
    root: PathBuf,
    entries: Vec<Entry>,
    #[serde(default)]
    created_dirs: Vec<PathBuf>,
    #[serde(default)]
    previous: Option<String>,
}
fn remove_empty_dirs(receipt: &Receipt) -> Result<()> {
    for dir in receipt.created_dirs.iter().rev() {
        let path = child(&receipt.root, dir)?;
        match fs::remove_dir(path) {
            Ok(()) => {}
            Err(e)
                if matches!(
                    e.kind(),
                    io::ErrorKind::NotFound | io::ErrorKind::DirectoryNotEmpty
                ) => {}
            Err(e) => return Err(err(e)),
        }
    }
    Ok(())
}
fn restore_pointer(base: &Path, receipt: &Receipt) -> Result<()> {
    if let Some(id) = &receipt.previous {
        if !id.starts_with("livery-") || !leaf(id) {
            return Err("Invalid previous backup".into());
        }
        atomic(&base.join("last"), id.as_bytes())
    } else {
        fs::remove_file(base.join("last")).map_err(err)
    }
}
fn lock(folder: &Path) -> Result<fs::File> {
    let f = fs::OpenOptions::new()
        .create(true)
        .truncate(false)
        .read(true)
        .write(true)
        .open(child(folder, Path::new(".pitcrew-paint.lock"))?)
        .map_err(err)?;
    f.lock().map_err(err)?;
    Ok(f)
}
fn checksum(b: &[u8]) -> String {
    format!("{:x}", Sha256::digest(b))
}
fn restore_entry(receipt: &Receipt, folder: &Path, index: usize) -> Result<()> {
    let entry = &receipt.entries[index];
    let path = child(&receipt.root, &entry.rel)?;
    if entry.prior {
        atomic(
            &path,
            &read_bounded(&folder.join(index.to_string()), 384 << 20)?,
        )
    } else if path.exists() {
        fs::remove_file(path).map_err(err)
    } else {
        Ok(())
    }
}
pub fn apply(
    profile: &Path,
    anchor: &Path,
    prepare: impl FnOnce(&Path) -> Result<Changes>,
) -> Result<PathBuf> {
    let root = anchor.canonicalize().map_err(err)?;
    let _game = lock(&root)?;
    let base = profile.join("Backups");
    fs::create_dir_all(&base).map_err(err)?;
    let _profile = lock(&base)?;
    let changes = prepare(&root)?;
    if changes.is_empty() {
        return Err("No livery files".into());
    }
    let previous = match fs::read_to_string(base.join("last")) {
        Ok(id) => Some(id),
        Err(e) if e.kind() == io::ErrorKind::NotFound => None,
        Err(e) => return Err(err(e)),
    };
    let mut receipt = Receipt {
        root: root.clone(),
        entries: vec![],
        created_dirs: vec![],
        previous,
    };
    let temp = tempfile::Builder::new()
        .prefix("livery-")
        .tempdir_in(&base)
        .map_err(err)?;
    for (i, (rel, b)) in changes.iter().enumerate() {
        let dest = child(&root, rel)?;
        let prior = dest.exists();
        for folder in rel
            .ancestors()
            .skip(1)
            .take_while(|p| !p.as_os_str().is_empty())
        {
            if child(&root, folder)?.exists() {
                break;
            }
            if !receipt.created_dirs.iter().any(|d| d == folder) {
                receipt.created_dirs.push(folder.to_owned());
            }
        }
        if prior {
            let src = read_bounded(&dest, 384 << 20)?;
            atomic(&temp.path().join(i.to_string()), &src)?;
        }
        receipt.entries.push(Entry {
            rel: rel.clone(),
            prior,
            installed: checksum(b),
        });
    }
    receipt.created_dirs.sort_by_key(|p| p.components().count());
    atomic(
        &temp.path().join("receipt.json"),
        &serde_json::to_vec(&receipt).map_err(err)?,
    )?;
    let folder = temp.keep();
    // Persist the recovery pointer before changing a game file, including on an interrupted install.
    atomic(
        &base.join("last"),
        folder.file_name().unwrap().to_string_lossy().as_bytes(),
    )?;
    for (i, (rel, b)) in changes.iter().enumerate() {
        if let Err(e) = child(&root, rel).and_then(|p| atomic(&p, b)) {
            for before in (0..i).rev() {
                restore_entry(&receipt, &folder, before)?;
            }
            remove_empty_dirs(&receipt)?;
            restore_pointer(&base, &receipt)?;
            return Err(e);
        }
    }
    Ok(folder)
}
pub fn undo(profile: &Path) -> Result<()> {
    let base = profile.join("Backups");
    let id = fs::read_to_string(base.join("last")).map_err(err)?;
    if !id.starts_with("livery-") || !leaf(&id) {
        return Err("Invalid livery backup".into());
    }
    let folder = child(&base, Path::new(&id))?;
    let receipt: Receipt =
        serde_json::from_slice(&read_bounded(&folder.join("receipt.json"), 1 << 20)?)
            .map_err(err)?;
    let _game = lock(&receipt.root)?;
    let _profile = lock(&base)?;
    if fs::read_to_string(base.join("last")).map_err(err)? != id {
        return Err("The backup changed".into());
    }
    let mut restore = vec![];
    for (i, x) in receipt.entries.iter().enumerate() {
        let p = child(&receipt.root, &x.rel)?;
        if !p.exists() && !x.prior {
            continue;
        }
        let current = read_bounded(&p, 384 << 20)?;
        if checksum(&current) == x.installed {
            restore.push(i);
        } else if !x.prior || current != read_bounded(&folder.join(i.to_string()), 384 << 20)? {
            return Err(format!("The file changed: {}", p.display()));
        }
    }
    for i in restore.into_iter().rev() {
        restore_entry(&receipt, &folder, i)?;
    }
    remove_empty_dirs(&receipt)?;
    restore_pointer(&base, &receipt)
}
