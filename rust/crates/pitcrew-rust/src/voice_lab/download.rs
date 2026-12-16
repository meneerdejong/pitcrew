//! Fetch only models in the same catalogue as VoiceManagerService.
//! Validate the small sidecar first. Stage the pair outside the visible
//! library and publish the model last, without replacing an imported voice.
use super::model;
use std::{
    fs,
    io::{self, Read, Write},
    path::Path,
    sync::{
        atomic::{AtomicBool, AtomicU8, Ordering},
        Arc,
    },
    time::Duration,
};
use tempfile::TempPath;

pub struct Entry {
    pub tag: &'static str,
    pub name: &'static str,
    pub family: &'static str,
    pub url: &'static str,
    pub bytes: u64,
}
pub const CATALOGUE: &[Entry] = include!(concat!(env!("OUT_DIR"), "/piper.rs"));
const BASE: &str = "https://huggingface.co/rhasspy/piper-voices/resolve/main";
const LIMIT: u64 = 130 * 1024 * 1024;

#[derive(Clone, Default)]
pub struct Progress {
    pub cancelled: Arc<AtomicBool>,
    pub percent: Arc<AtomicU8>,
}
impl Progress {
    fn check(&self) -> io::Result<()> {
        if self.cancelled.load(Ordering::Acquire) {
            return Err(io::ErrorKind::Interrupted.into());
        }
        Ok(())
    }
}

pub fn fetch(dir: &Path, entry: &Entry, progress: &Progress) -> io::Result<()> {
    if std::env::var_os("PITCREW_OFFLINE").is_some() {
        return Err(io::ErrorKind::NotConnected.into());
    }
    let client = reqwest::blocking::Client::builder()
        .https_only(true)
        .connect_timeout(Duration::from_secs(12))
        .timeout(Duration::from_secs(600))
        .build()
        .map_err(io::Error::other)?;
    stage(dir, entry, progress, |suffix| {
        let response = client
            .get(format!("{BASE}/{}{suffix}", entry.url))
            .send()
            .and_then(|r| r.error_for_status())
            .map_err(io::Error::other)?;
        let len = response.content_length();
        Ok((response, len))
    })
}

fn stage<R: Read>(
    dir: &Path,
    entry: &Entry,
    progress: &Progress,
    mut get: impl FnMut(&str) -> io::Result<(R, Option<u64>)>,
) -> io::Result<()> {
    progress.check()?;
    fs::create_dir_all(dir)?;
    let target = dir.join(entry.tag);
    let extensions = ["tokens.txt", "onnx.json", "onnx"];
    for ext in extensions {
        if target.with_extension(ext).try_exists()? {
            return Err(io::ErrorKind::AlreadyExists.into());
        }
    }
    let tmp = tempfile::tempdir_in(dir)?;
    let source = tmp.path().join(entry.tag);
    let (config, _) = get(".json")?;
    let mut json = Vec::new();
    const MAX_JSON: u64 = 1024 * 1024;
    config.take(MAX_JSON + 1).read_to_end(&mut json)?;
    if json.len() > MAX_JSON as usize {
        return Err(io::ErrorKind::InvalidData.into());
    }
    model::validate_config(entry.tag, &json)?;
    fs::write(source.with_extension("onnx.json"), json)?;
    progress.check()?;
    let (mut reader, length) = get("")?;
    let total = length.unwrap_or(entry.bytes);
    if !(16..=LIMIT).contains(&total) {
        return Err(io::ErrorKind::InvalidData.into());
    }
    let mut file = fs::File::create(&source)?;
    let mut buf = [0; 65536];
    let mut count = 0u64;
    loop {
        progress.check()?;
        let n = reader.read(&mut buf)?;
        if n == 0 {
            break;
        }
        count += n as u64;
        if count > LIMIT {
            return Err(io::ErrorKind::InvalidData.into());
        }
        file.write_all(&buf[..n])?;
        progress
            .percent
            .store((count * 100 / total).min(99) as u8, Ordering::Release);
    }
    drop(file);
    // Size estimates in the catalogue are rounded. A small error document
    // or an interrupted stream must never become an installed voice.
    if length.is_some_and(|len| count != len) || count < entry.bytes / 2 {
        return Err(io::ErrorKind::UnexpectedEof.into());
    }
    progress.check()?;
    let model = model::install(&source, &tmp.path().join("converted"))?;
    progress.check()?;
    let mut published = Vec::new();
    for ext in extensions {
        let dest = target.with_extension(ext);
        let result = TempPath::try_from_path(model.with_extension(ext))?.persist_noclobber(&dest);
        if let Err(e) = result {
            for path in published {
                let _ = fs::remove_file(path);
            }
            return Err(e.error);
        }
        published.push(dest);
    }
    progress.percent.store(100, Ordering::Release);
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    const MODEL: &[u8] = b"\x08\x08test fixture bytes";
    const CONFIG: &[u8] =
        br#"{"audio":{"sample_rate":22050},"espeak":{"voice":"nl"},"phoneme_id_map":{"a":[1]}}"#;
    fn fixture() -> Entry {
        Entry {
            tag: "nl_NL-test-medium.onnx",
            name: "test",
            family: "nl",
            url: "",
            bytes: MODEL.len() as u64,
        }
    }

    #[test]
    fn catalogue_matches_language_and_locale_including_regional_voices() {
        let tags: std::collections::BTreeSet<_> = CATALOGUE.iter().map(|e| e.tag).collect();
        assert_eq!(tags.len(), CATALOGUE.len());
        assert_eq!(CATALOGUE.iter().filter(|e| e.family == "nl").count(), 10);
        let v = CATALOGUE
            .iter()
            .find(|e| e.tag == "nl_BE-rdh-medium.onnx")
            .unwrap();
        assert_eq!(v.url, "nl/nl_BE/rdh/medium/nl_BE-rdh-medium.onnx");
        assert!(!tags.contains("it_IT-serena-medium.onnx"));
        assert!(!CATALOGUE.iter().any(|e| e.family == "ja"));
    }

    #[test]
    fn install_converts_the_pair_and_never_overwrites_a_local_voice() {
        let dir = tempfile::tempdir().unwrap();
        let p = Progress::default();
        let run = || {
            stage(dir.path(), &fixture(), &p, |ext| {
                let bytes = if ext == ".json" { CONFIG } else { MODEL };
                Ok((bytes, Some(bytes.len() as u64)))
            })
        };
        run().unwrap();
        assert!(pitcrew_services::audio::converted_piper(
            &dir.path().join(fixture().tag)
        ));
        assert_eq!(p.percent.load(Ordering::Acquire), 100);
        assert_eq!(run().unwrap_err().kind(), io::ErrorKind::AlreadyExists);
        assert_eq!(dir.path().read_dir().unwrap().count(), 3);
    }

    #[test]
    fn incompatible_config_short_read_and_cancel_leave_library_untouched() {
        let dir = tempfile::tempdir().unwrap();
        let p = Progress::default();
        let err = stage(dir.path(), &fixture(), &p, |ext| {
            assert_eq!(ext, ".json");
            Ok((b"{}".as_slice(), None))
        });
        assert!(err.is_err());
        let err = stage(dir.path(), &fixture(), &p, |ext| {
            Ok((if ext.is_empty() { MODEL } else { CONFIG }, Some(100)))
        });
        assert_eq!(err.unwrap_err().kind(), io::ErrorKind::UnexpectedEof);
        let err = stage(dir.path(), &fixture(), &p, |ext| {
            assert_eq!(ext, ".json");
            p.cancelled.store(true, Ordering::Release);
            Ok((CONFIG, None))
        });
        assert_eq!(err.unwrap_err().kind(), io::ErrorKind::Interrupted);
        assert_eq!(dir.path().read_dir().unwrap().count(), 0);
    }
}
