//! Read a game's existing BFF with a key file explicitly selected by the driver.
mod cipher;
use super::super::game_files::{child, err, read_bounded, Result};
use flate2::read::{DeflateDecoder, ZlibDecoder};
use pitcrew_services::game_server::paint_booth::{ams2_library::Ams2Library, CarEntry};
use serde::Deserialize;
use std::{
    collections::BTreeMap,
    fs::{self, File},
    io::{Read, Seek, SeekFrom},
    path::{Path, PathBuf},
};

const HEADER: usize = 0x130;
const ENTRY: usize = 42;
const PREAMBLE: usize = 0x308;
const MAX_ENTRIES: usize = 100_000;
const TABLE_LIMIT: usize = 32 << 20;
const MEMBER_LIMIT: usize = 160 << 20;
const TEXTURE_LIMIT: usize = 100 << 20;
const INVALID: &str = "Invalid AMS2 archive";
#[derive(Deserialize)]
struct KeyTable {
    keys: Vec<Vec<u8>>,
}
fn keys(profile: &Path) -> Result<Vec<Vec<u8>>> {
    let selected = profile.join("ams2.keys-path.txt");
    let file = if selected.is_file() {
        let path = String::from_utf8(read_bounded(&selected, 16 << 10)?).map_err(err)?;
        let p = PathBuf::from(path.trim());
        if !p.is_absolute() {
            return Err("Select the AMS2 archive keys file".into());
        }
        p
    } else {
        profile.join("keys.json")
    };
    load_keys(&file)
}
fn load_keys(file: &Path) -> Result<Vec<Vec<u8>>> {
    let raw = read_bounded(file, 256 << 10)
        .map_err(|_| pitcrew_services::phrases::L::get("ui.paintbooth.ams2_key_file"))?;
    let table: KeyTable = serde_json::from_slice(&raw).map_err(|_| "Invalid AMS2 key file")?;
    if table.keys.is_empty() || table.keys.len() > 32 {
        return Err("Invalid AMS2 key file".into());
    }
    table
        .keys
        .iter()
        .map(|k| cipher::key(k).ok_or_else(|| "Invalid AMS2 key file".to_string()))
        .collect()
}
pub(in crate::paint) fn select_keys(profile: &Path, file: &Path) -> Result<()> {
    let path = file.canonicalize().map_err(err)?;
    load_keys(&path)?;
    super::super::game_files::atomic(
        &profile.join("ams2.keys-path.txt"),
        path.to_str().ok_or("Key path is not UTF-8")?.as_bytes(),
    )
}
pub(in crate::paint) fn check_keys(profile: &Path) -> Result<()> {
    keys(profile).map(drop)
}

fn u32_at(data: &[u8], i: usize) -> u32 {
    u32::from_le_bytes(data[i..i + 4].try_into().unwrap())
}
fn u64_at(data: &[u8], i: usize) -> u64 {
    u64::from_le_bytes(data[i..i + 8].try_into().unwrap())
}
struct Entry {
    pos: u64,
    compressed: usize,
    plain: usize,
    method: u8,
}
pub(super) struct Pak {
    file: File,
    key: Vec<u8>,
    entries: BTreeMap<String, Entry>,
    pub(super) sig: String,
}
impl Pak {
    fn read(file: &mut File, at: u64, n: usize) -> Result<Vec<u8>> {
        file.seek(SeekFrom::Start(at)).map_err(err)?;
        let mut data = vec![0; n];
        file.read_exact(&mut data).map_err(err)?;
        Ok(data)
    }
    fn from_file(path: &Path, keys: &[Vec<u8>]) -> Result<Self> {
        let mut file = File::open(path).map_err(err)?;
        let meta = file.metadata().map_err(err)?;
        let length = meta.len();
        let head = Self::read(&mut file, 0, HEADER)?;
        let count = u32_at(&head, 8) as usize;
        let toc_len = u32_at(&head, 0x118) as usize;
        let ext = u32_at(&head, 0x120) as usize;
        if &head[..4] != b" KAP"
            || !(1..=MAX_ENTRIES).contains(&count)
            || toc_len < count * ENTRY
            || toc_len > TABLE_LIMIT
            || !(PREAMBLE + count * 16..=TABLE_LIMIT).contains(&ext)
            || (HEADER + toc_len + ext) as u64 > length
        {
            return Err(INVALID.into());
        }
        let raw = Self::read(&mut file, HEADER as u64, toc_len)?;
        let key = keys
            .iter()
            .find(|k| {
                let mut sample = [0u8; ENTRY];
                sample.copy_from_slice(&raw[..ENTRY]);
                cipher::rc4(k, &mut sample);
                sample[14..16] == [0, 0]
                    && u64_at(&sample, 8)
                        .checked_add(u32_at(&sample, 16) as u64)
                        .is_some_and(|e| e <= length)
            })
            .ok_or("The selected keys do not match this AMS2 archive")?;
        let mut toc = raw;
        cipher::rc4(key, &mut toc);
        let at = (HEADER + toc_len + PREAMBLE) as u64;
        let name_size = (ext - PREAMBLE + 15) & !15;
        let available = (length - at).min(name_size as u64) as usize;
        let mut names = Self::read(&mut file, at, available)?;
        names.resize(name_size, 0);
        cipher::names(&mut names);
        let mut entries = BTreeMap::new();
        for i in 0..count {
            let j = i * ENTRY;
            let pos = u64_at(&toc, j + 8);
            let compressed = u32_at(&toc, j + 16) as usize;
            let plain = u32_at(&toc, j + 20) as usize;
            if pos
                .checked_add(compressed as u64)
                .is_none_or(|end| end > length)
            {
                return Err(INVALID.into());
            }
            let p = u64_at(&names, i * 16)
                .checked_sub(at)
                .and_then(|v| usize::try_from(v).ok())
                .ok_or(INVALID)?;
            let n = *names.get(p).ok_or(INVALID)? as usize;
            let name = names.get(p + 1..p + 1 + n).ok_or(INVALID)?;
            if n == 0 || name.iter().any(|b| *b < 32) {
                return Err(INVALID.into());
            }
            let name = name
                .iter()
                .map(|&v| {
                    if v == b'\\' {
                        '/'
                    } else {
                        char::from(v).to_ascii_lowercase()
                    }
                })
                .collect::<String>();
            entries.entry(name).or_insert(Entry {
                pos,
                compressed,
                plain,
                method: toc[j + 32],
            });
        }
        let timestamp = meta
            .modified()
            .ok()
            .and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok())
            .map_or(0, |t| t.as_nanos());
        Ok(Self {
            file,
            key: key.clone(),
            entries,
            sig: format!("rust-bff1:{}:{length}:{timestamp}", path.display()),
        })
    }
    pub(super) fn names(&self) -> impl Iterator<Item = &str> {
        self.entries.keys().map(String::as_str)
    }
    pub(super) fn get(&mut self, name: &str, limit: usize) -> Result<Vec<u8>> {
        let limit = limit.min(MEMBER_LIMIT);
        let e = self
            .entries
            .get(&name.to_ascii_lowercase())
            .ok_or("No such AMS2 archive member")?;
        if e.plain > limit || (e.method == 0 && e.compressed > limit) || e.compressed > MEMBER_LIMIT
        {
            return Err("AMS2 member exceeds byte limit".into());
        }
        let mut data = Self::read(&mut self.file, e.pos, e.compressed)?;
        cipher::rc4(&self.key, &mut data);
        match e.method {
            0 => Ok(data),
            1 => {
                let inflate = |reader: &mut dyn Read| -> std::io::Result<Vec<u8>> {
                    let mut out = Vec::new();
                    reader.take(limit as u64 + 1).read_to_end(&mut out)?;
                    Ok(out)
                };
                let output = inflate(&mut ZlibDecoder::new(data.as_slice()))
                    .or_else(|_| inflate(&mut DeflateDecoder::new(data.as_slice())))
                    .map_err(err)?;
                if output.len() > limit {
                    return Err("AMS2 member exceeds byte limit".into());
                }
                if output.len() != e.plain {
                    return Err(INVALID.into());
                }
                Ok(output)
            }
            _ => Err("Unsupported AMS2 member compression".into()),
        }
    }
}
fn main_file(root: &Path, car: &CarEntry) -> Result<(String, PathBuf)> {
    let (base, file) =
        Ams2Library::model_archive(root.to_str().ok_or("Game path is not UTF-8")?, &car.id)
            .map_err(err)?
            .ok_or("Missing AMS2 vehicle archive")?;
    Ok((
        base,
        child(root, &Path::new("Pakfiles/Vehicles").join(file))?,
    ))
}
fn related(root: &Path, parent: &str, name: &str) -> Result<Option<PathBuf>> {
    let dir = child(root, Path::new(parent))?;
    for f in fs::read_dir(dir).map_err(err)? {
        let f = f.map_err(err)?;
        if f.file_name().to_string_lossy().eq_ignore_ascii_case(name) {
            return child(root, &Path::new(parent).join(f.file_name())).map(Some);
        }
    }
    Ok(None)
}
pub(super) fn open(profile: &Path, root: &Path, car: &CarEntry) -> Result<Pak> {
    let (_, path) = main_file(root, car)?;
    Pak::from_file(&path, &keys(profile)?)
}
pub(super) fn texture(
    profile: &Path,
    root: &Path,
    car: &CarEntry,
    name: &str,
    livery_first: bool,
) -> Result<Vec<u8>> {
    let (base, main) = main_file(root, car)?;
    let keys = keys(profile)?;
    let livery = related(root, "Pakfiles/Vehicles", &format!("{base}_Livery.bff"))?;
    let common = related(root, "Pakfiles", "CommonVehicleTextures.bff")?;
    let name = name.replace('\\', "/").to_ascii_lowercase();
    let archives = if livery_first {
        [livery, Some(main), common]
    } else {
        [Some(main), livery, common]
    };
    for path in archives.into_iter().flatten() {
        let mut pak = Pak::from_file(&path, &keys)?;
        if pak.entries.contains_key(&name) {
            return pak.get(&name, TEXTURE_LIMIT);
        }
    }
    Err("Missing AMS2 livery texture".into())
}
pub(super) fn texture_size(
    profile: &Path,
    root: &Path,
    car: &CarEntry,
) -> Result<Option<(u32, u32)>> {
    let (base, _) = main_file(root, car)?;
    let Some(path) = related(root, "Pakfiles/Vehicles", &format!("{base}_livery.bff"))? else {
        return Ok(None);
    };
    let mut pak = Pak::from_file(&path, &keys(profile)?)?;
    let Some(name) = pak
        .entries
        .iter()
        .filter(|(k, _)| k.ends_with(".dds"))
        .max_by_key(|(_, e)| e.plain)
        .map(|(k, _)| k.clone())
    else {
        return Ok(None);
    };
    let b = pak.get(&name, TEXTURE_LIMIT)?;
    if b.len() < 128 || &b[..4] != b"DDS " {
        return Ok(None);
    }
    let (width, height) = (u32_at(&b, 16), u32_at(&b, 12));
    Ok(((1..=16384).contains(&width) && (1..=16384).contains(&height)).then_some((width, height)))
}

#[cfg(test)]
pub(in crate::paint) mod tests {
    use super::*;
    use flate2::{write::ZlibEncoder, Compression};
    use std::io::Write;
    // Construct the game's index independently, at the offsets used by its original reader.
    pub(in crate::paint) fn make_file(path: &Path, entries: &[(&str, Vec<u8>)], raw_key: &[u8]) {
        let key = cipher::key(raw_key).unwrap();
        let mut toc = vec![0; ENTRY * entries.len()];
        let table_base = HEADER + toc.len() + PREAMBLE;
        let mut names = vec![0u8; entries.len() * 16];
        for (i, (name, _)) in entries.iter().enumerate() {
            let offset = (table_base + names.len()) as u64;
            names[16 * i..16 * i + 8].copy_from_slice(&offset.to_le_bytes());
            names.push(name.len() as u8);
            names.extend(name.as_bytes());
        }
        names.resize(names.len().next_multiple_of(16), 0);
        cipher::encode_names(&mut names);
        let mut body = Vec::new();
        for (i, (_, original)) in entries.iter().enumerate() {
            let mut compressor = ZlibEncoder::new(Vec::new(), Compression::fast());
            compressor.write_all(original).unwrap();
            let mut blob = compressor.finish().unwrap();
            let j = i * ENTRY;
            let pos = (table_base + names.len() + body.len()) as u64;
            toc[j + 8..j + 16].copy_from_slice(&pos.to_le_bytes());
            toc[j + 16..j + 20].copy_from_slice(&(blob.len() as u32).to_le_bytes());
            toc[j + 20..j + 24].copy_from_slice(&(original.len() as u32).to_le_bytes());
            toc[j + 32] = 1;
            cipher::rc4(&key, &mut blob);
            body.extend(blob);
        }
        cipher::rc4(&key, &mut toc);
        let mut all = vec![0; HEADER];
        all[..4].copy_from_slice(b" KAP");
        all[8..12].copy_from_slice(&(entries.len() as u32).to_le_bytes());
        all[0x118..0x11c].copy_from_slice(&(toc.len() as u32).to_le_bytes());
        all[0x120..0x124].copy_from_slice(&((PREAMBLE + names.len()) as u32).to_le_bytes());
        all.extend(toc);
        all.resize(table_base, 0);
        all.extend(names);
        all.extend(body);
        fs::write(path, all).unwrap();
    }
    #[test]
    fn car_archive_reads_named_meb_rcf_and_livery_dds_with_the_selected_key_file() {
        let t = tempfile::tempdir().unwrap();
        let profile = t.path().join("profile");
        let install = t.path().join("game");
        let dir = install.join("Pakfiles/Vehicles");
        fs::create_dir_all(&dir).unwrap();
        fs::create_dir_all(&profile).unwrap();
        let car = CarEntry {
            id: "racer".into(),
            name: "Racer".into(),
            folder: "racer".into(),
            available: true,
        };
        let key = b"fixture";
        let mut dds = vec![0; 136];
        dds[..4].copy_from_slice(b"DDS ");
        dds[12..16].copy_from_slice(&64u32.to_le_bytes());
        dds[16..20].copy_from_slice(&128u32.to_le_bytes());
        let meb = include_bytes!(
            "../../../../pitcrew-services/src/game_server/paint_booth/testdata/triangle.meb"
        );
        make_file(&dir.join("Racer.BFF"),&[("parts/body_loda.meb",meb.to_vec()),("racer.rcf",br#"<root><BASELIVERY NAME="Gloss"/><REPLACE NAME="BODY" TEXTURE="body.dds"/></root>"#.to_vec())],key);
        make_file(
            &dir.join("Racer_Livery.BFF"),
            &[("body.dds", dds.clone())],
            key,
        );
        assert!(open(&profile, &install, &car).is_err());
        let key_file = t.path().join("provided.json");
        fs::write(
            &key_file,
            serde_json::to_vec(&serde_json::json!({"keys":[key]})).unwrap(),
        )
        .unwrap();
        fs::write(
            profile.join("ams2.keys-path.txt"),
            key_file.to_str().unwrap(),
        )
        .unwrap();
        let mut pak = open(&profile, &install, &car).unwrap();
        assert!(pak.get("parts/body_loda.meb", 4).is_err());
        assert_eq!(pak.get("PARTS/BODY_LODA.MEB", 4096).unwrap(), meb);
        let (path, info) = super::super::model(&profile, &install, &car).unwrap();
        assert_eq!(&fs::read(path).unwrap()[..4], b"glTF");
        assert_eq!(info["texW"], 128);
        assert_eq!(info["texH"], 64);
        assert_eq!(info["baseLiveries"][0], "Gloss");
        assert_eq!(
            super::super::texture(&profile, &install, &car, &info, "/tex/BODY").unwrap(),
            dds
        );
    }
}
