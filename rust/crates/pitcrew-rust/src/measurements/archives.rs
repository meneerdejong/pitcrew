//! Read only the AIW/GCL members of the installed AMS2 layout. File and member bounds match Ams2TrackGeometryService.cs.
use pitcrew_services::game_server::paint_booth::{ams2_library::Ams2Library, host::PaintBoothHost};
use pitcrew_services::race::track_limits::ams2_track_geometry_service::{
    ArchiveError, ArchiveMembers, TrackArchives,
};
use sha2::{Digest, Sha256};
use std::fs::File;
use std::io::{self, Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};

pub(super) struct Archives;
fn folders() -> Vec<PathBuf> {
    if let Some(dir) = std::env::var_os("PITCREW_PAINTBOOTH_DIR").filter(|p| !p.is_empty()) {
        return vec![dir.into()];
    }
    let mut list = vec![];
    if let Ok(root) = crate::resources::data_root() {
        list.push(root.join("PaintBooth"));
    }
    let base = if cfg!(windows) {
        std::env::var_os("LOCALAPPDATA").map(PathBuf::from)
    } else {
        std::env::var_os("XDG_DATA_HOME")
            .map(PathBuf::from)
            .or_else(|| std::env::var_os("HOME").map(|h| PathBuf::from(h).join(".local/share")))
    };
    if let Some(base) = base {
        list.push(base.join("PitCrew").join("PaintBooth"));
    }
    list
}
fn keys_path() -> Option<PathBuf> {
    folders()
        .into_iter()
        .map(|d| d.join("keys.json"))
        .find(|p| p.is_file())
}
fn invalid() -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, "Invalid AMS2 geometry archive")
}
const MEMBER_LIMIT: usize = 128 * 1024 * 1024;
fn word(buf: &[u8], i: usize) -> u32 {
    u32::from_le_bytes(buf[i..i + 4].try_into().unwrap())
}
fn cipher(key: &[u8], buf: &mut [u8]) {
    let mut state: [u8; 256] = std::array::from_fn(|i| i as u8);
    let mut j = 0u8;
    for i in 0..256 {
        j = j.wrapping_add(state[i]).wrapping_add(key[i % key.len()]);
        state.swap(i, j as usize);
    }
    let (mut a, mut b) = (0u8, 0u8);
    for v in buf {
        a = a.wrapping_add(1);
        b = b.wrapping_add(state[a as usize]);
        state.swap(a as usize, b as usize);
        *v ^= state[state[a as usize].wrapping_add(state[b as usize]) as usize];
    }
}
fn key_bytes(raw: &[u8]) -> Vec<u8> {
    let mut key = raw[..raw.iter().position(|v| *v == 0).unwrap_or(raw.len())].to_vec();
    for (i, b) in key.iter_mut().enumerate() {
        *b ^= [0xac, 0xc7, 0x91][i % 3];
    }
    for pair in key.chunks_exact_mut(2) {
        pair.swap(0, 1);
    }
    key
}
fn hash(file: &mut File) -> io::Result<String> {
    file.rewind()?;
    let mut h = Sha256::new();
    io::copy(file, &mut h)?;
    Ok(format!("{:x}", h.finalize()))
}
struct Entry {
    offset: u64,
    compressed: usize,
    decoded: usize,
    kind: u8,
}
fn member(file: &mut File, key: &[u8], e: &Entry) -> io::Result<Vec<u8>> {
    file.seek(SeekFrom::Start(e.offset))?;
    let mut bytes = vec![0; e.compressed];
    file.read_exact(&mut bytes)?;
    cipher(key, &mut bytes);
    if e.kind == 0 {
        return Ok(bytes);
    }
    if e.kind != 1 {
        return Err(invalid());
    }
    fn inflate(source: impl Read, limit: usize) -> io::Result<Vec<u8>> {
        let mut v = vec![];
        source.take(limit as u64 + 1).read_to_end(&mut v)?;
        if v.len() > limit {
            return Err(invalid());
        }
        Ok(v)
    }
    let limit = e.decoded.min(MEMBER_LIMIT);
    let out = inflate(flate2::read::ZlibDecoder::new(bytes.as_slice()), limit)
        .or_else(|_| inflate(flate2::read::DeflateDecoder::new(bytes.as_slice()), limit))?;
    if out.len() != e.decoded {
        return Err(invalid());
    }
    Ok(out)
}
fn read(archive: &Path, keys: &Path) -> io::Result<ArchiveMembers> {
    let mut f = File::open(archive)?;
    let size = f.metadata()?.len();
    if !(0x130..=256 * 1024 * 1024).contains(&size) {
        return Err(invalid());
    }
    let mut head = [0; 0x130];
    f.read_exact(&mut head)?;
    let count = word(&head, 8) as usize;
    let toc_size = word(&head, 0x118) as usize;
    let ext = word(&head, 0x120) as usize;
    if &head[..4] != b" KAP"
        || !(1..=100_000).contains(&count)
        || !(count * 42..=64 * 1024 * 1024).contains(&toc_size)
        || 0x130 + toc_size as u64 > size
        || !(0x308..=64 * 1024 * 1024).contains(&ext)
    {
        return Err(invalid());
    }
    let mut toc = vec![0; toc_size];
    f.read_exact(&mut toc)?;
    let table = File::open(keys)?;
    if table.metadata()?.len() > 1024 * 1024 {
        return Err(invalid());
    }
    #[derive(serde::Deserialize)]
    struct Keys {
        keys: Vec<Vec<u8>>,
    }
    let keys: Keys = serde_json::from_reader(table).map_err(|_| invalid())?;
    let key = keys
        .keys
        .iter()
        .map(|k| key_bytes(k))
        .filter(|k| !k.is_empty())
        .find(|k| {
            let mut probe = [0; 16];
            probe.copy_from_slice(&toc[..16]);
            cipher(k, &mut probe);
            probe[14..16] == [0, 0]
        })
        .ok_or_else(invalid)?;
    let start_hash = hash(&mut f)?;
    cipher(&key, &mut toc);
    let (mut aiw, mut gcl) = (None, None);
    for row in toc.chunks_exact(42).take(count) {
        let ext = &row[38..42];
        let slot = if ext.eq_ignore_ascii_case(b"aiw\0") {
            &mut aiw
        } else if ext.eq_ignore_ascii_case(b"gcl\0") {
            &mut gcl
        } else {
            continue;
        };
        let e = Entry {
            offset: u64::from_le_bytes(row[8..16].try_into().unwrap()),
            compressed: word(row, 16) as usize,
            decoded: word(row, 20) as usize,
            kind: row[32],
        };
        if slot.is_some()
            || e.compressed > MEMBER_LIMIT
            || e.decoded > MEMBER_LIMIT
            || e.offset
                .checked_add(e.compressed as u64)
                .is_none_or(|end| end > size)
        {
            return Err(invalid());
        }
        *slot = Some(e);
    }
    let aiw = member(&mut f, &key, &aiw.ok_or_else(invalid)?)?;
    let gcl = member(&mut f, &key, &gcl.ok_or_else(invalid)?)?;
    if hash(&mut f)? != start_hash {
        return Err(invalid());
    }
    Ok(ArchiveMembers {
        aiw,
        gcl,
        archive_sha256: start_hash,
    })
}
impl TrackArchives for Archives {
    fn find_install(&self) -> Option<PathBuf> {
        folders().into_iter().find_map(|dir| {
            let host = PaintBoothHost::new(dir.to_string_lossy().into_owned());
            Ams2Library::new(host).find_ams2_dir().map(PathBuf::from)
        })
    }
    fn track_files(&self, install: &Path) -> Option<Vec<PathBuf>> {
        let root = install.join("Pakfiles/TRACKS");
        if !root.is_dir() {
            return None;
        }
        let mut dirs = vec![root];
        let mut files = Vec::new();
        while let Some(dir) = dirs.pop() {
            for entry in std::fs::read_dir(dir).ok()?.flatten() {
                let kind = entry.file_type().ok()?;
                let path = entry.path();
                if kind.is_dir() {
                    dirs.push(path);
                } else if kind.is_file()
                    && entry
                        .file_name()
                        .to_string_lossy()
                        .to_ascii_lowercase()
                        .ends_with("_physics.bff")
                {
                    files.push(path);
                }
            }
        }
        Some(files)
    }
    fn keys_ready(&self) -> bool {
        keys_path().is_some()
    }
    fn read(&self, archive: &Path) -> Result<ArchiveMembers, ArchiveError> {
        read(
            archive,
            &keys_path().ok_or_else(|| ArchiveError::PaintBooth("KEYS_MISSING".into()))?,
        )
        .map_err(|e| ArchiveError::InvalidData(e.to_string()))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn extracts_only_the_bounded_geometry_pair_with_an_owners_installed_key_table() {
        use std::io::Write;
        let temp = tempfile::tempdir().unwrap();
        let keyfile = temp.path().join("fixture.json");
        let archive = temp.path().join("Fixture_Physics.bff");
        let raw = [17, 22, 43, 78];
        std::fs::write(&keyfile, serde_json::json!({"keys":[raw]}).to_string()).unwrap();
        let key = key_bytes(&raw);
        let aiw = b"fixture AIW";
        let gcl = b"fixture GCL";
        let mut encoder = flate2::write::ZlibEncoder::new(vec![], flate2::Compression::fast());
        encoder.write_all(gcl).unwrap();
        let mut parts = [aiw.to_vec(), encoder.finish().unwrap()];
        let mut bytes = vec![0; 0x130];
        bytes[..4].copy_from_slice(b" KAP");
        bytes[8..12].copy_from_slice(&2u32.to_le_bytes());
        bytes[0x118..0x11c].copy_from_slice(&84u32.to_le_bytes());
        bytes[0x120..0x124].copy_from_slice(&0x308u32.to_le_bytes());
        let mut toc = vec![0; 84];
        let mut offset = 0x130u64 + 84;
        for (i, row) in toc.chunks_exact_mut(42).enumerate() {
            row[8..16].copy_from_slice(&offset.to_le_bytes());
            row[16..20].copy_from_slice(&(parts[i].len() as u32).to_le_bytes());
            row[20..24].copy_from_slice(&(aiw.len() as u32).to_le_bytes());
            row[32] = i as u8;
            row[38..42].copy_from_slice(if i == 0 { b"aiw\0" } else { b"gcl\0" });
            offset += parts[i].len() as u64;
            cipher(&key, &mut parts[i]);
        }
        cipher(&key, &mut toc);
        bytes.extend(toc);
        for part in parts {
            bytes.extend(part);
        }
        std::fs::write(&archive, &bytes).unwrap();
        let members = read(&archive, &keyfile).unwrap();
        assert_eq!(members.aiw, aiw);
        assert_eq!(members.gcl, gcl);
        assert_eq!(members.archive_sha256.len(), 64);
        bytes[8..12].copy_from_slice(&u32::MAX.to_le_bytes());
        std::fs::write(&archive, bytes).unwrap();
        assert!(read(&archive, &keyfile).is_err());
    }
}
