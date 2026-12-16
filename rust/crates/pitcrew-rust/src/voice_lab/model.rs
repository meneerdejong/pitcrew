use super::dataset::{atomic, language};
use pitcrew_services::audio::{self, LocalVoice, Speech, SUPERTONIC_NAMES};
use serde_json::Value;
use std::{
    fs,
    io::{self, Read, Seek, SeekFrom, Write},
    path::{Path, PathBuf},
};
fn error() -> io::Error {
    io::Error::other("Piper / ONNX")
}
fn bytes_field(field: u8, bytes: &[u8], out: &mut Vec<u8>) {
    out.push(field << 3 | 2);
    let mut n = bytes.len();
    while n >= 128 {
        out.push(n as u8 | 128);
        n >>= 7;
    }
    out.push(n as u8);
    out.extend(bytes);
}
fn meta(id: &str, c: &Value) -> io::Result<(Vec<u8>, String)> {
    let voice = c["lang_code"]
        .as_str()
        .or(c["espeak"]["voice"].as_str())
        .filter(|s| !s.is_empty())
        .ok_or_else(error)?;
    let rate = c["audio"]["sample_rate"]
        .as_u64()
        .filter(|n| (8000..=192000).contains(n))
        .ok_or_else(error)?;
    if c["phoneme_type"].as_str().is_some_and(|s| s != "espeak") {
        return Err(error());
    }
    let mut tokens = String::new();
    for (symbol, v) in c["phoneme_id_map"].as_object().ok_or_else(error)? {
        if symbol == "\n" {
            continue;
        }
        if symbol.chars().count() != 1 || symbol.contains('\r') {
            return Err(error());
        }
        let num = v
            .as_u64()
            .or_else(|| v.get(0)?.as_u64())
            .ok_or_else(error)?;
        tokens.push_str(&format!("{symbol} {num}\n"));
    }
    if tokens.is_empty() {
        return Err(error());
    }
    let lang = match language(id.get(..2).unwrap_or("en")).0 {
        "nl" => "Dutch",
        "de" => "German",
        "fr" => "French",
        "es" => "Spanish",
        "it" => "Italian",
        "pl" => "Polish",
        "ko" => "Korean",
        "ru" => "Russian",
        "pt" => "Portuguese",
        _ => "English",
    };
    let speakers = c["num_speakers"].as_u64().unwrap_or(1).to_string();
    let rate = if rate == 22500 { 22050 } else { rate }.to_string();
    let mut metadata = Vec::new();
    for (k, v) in [
        ("model_type", "vits"),
        ("comment", "piper"),
        ("language", lang),
        ("voice", if voice == "pt-PT" { "pt" } else { voice }),
        ("version", "1"),
        ("has_espeak", "1"),
        ("has_g2pw", "0"),
        ("n_speakers", &speakers),
        ("sample_rate", &rate),
        ("converted_by", "PitCrew"),
    ] {
        let mut entry = Vec::new();
        bytes_field(1, k.as_bytes(), &mut entry);
        bytes_field(2, v.as_bytes(), &mut entry);
        bytes_field(14, &entry, &mut metadata);
    }
    Ok((metadata, tokens))
}
pub fn validate_config(id: &str, bytes: &[u8]) -> io::Result<()> {
    meta(id, &serde_json::from_slice(bytes)?)?;
    Ok(())
}
/// Install a converted copy. Preserve the pristine Piper model for independent sharing/export.
pub fn install(src: &Path, dir: &Path) -> io::Result<PathBuf> {
    let id = src.file_stem().and_then(|s| s.to_str()).ok_or_else(error)?;
    if !id
        .bytes()
        .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'_' | b'-'))
    {
        return Err(error());
    }
    let mut input = fs::File::open(src)?;
    let len = input.metadata()?.len();
    if !(16..=130 * 1024 * 1024).contains(&len) {
        return Err(error());
    }
    let mut head = [0; 2];
    input.read_exact(&mut head)?;
    if head[0] != 8 || !(1..=64).contains(&head[1]) {
        return Err(error());
    }
    let n = 2048.min(len as usize);
    let mut tail = vec![0; n];
    input.seek(SeekFrom::End(-(n as i64)))?;
    input.read_exact(&mut tail)?;
    let conf = fs::read(src.with_extension("onnx.json"))?;
    let (extra, tokens) = meta(id, &serde_json::from_slice(&conf)?)?;
    fs::create_dir_all(dir)?;
    let mut tmp = tempfile::NamedTempFile::new_in(dir)?;
    input.rewind()?;
    io::copy(&mut input, &mut tmp)?;
    if !tail.windows(12).any(|s| s == b"converted_by") {
        tmp.write_all(&extra)?;
    }
    tmp.as_file().sync_all()?;
    let path = dir.join(format!("{id}.onnx"));
    atomic(&path.with_extension("tokens.txt"), tokens.as_bytes())?;
    atomic(&path.with_extension("onnx.json"), &conf)?;
    tmp.persist(&path).map_err(|e| e.error)?;
    Ok(path)
}
fn settings_file(root: &Path, lang: &str) -> io::Result<PathBuf> {
    // Voice Lab training supports fewer languages than speech. Never map Japanese onto English.
    if !crate::resources::LANGUAGES
        .iter()
        .any(|entry| entry.0 == lang)
    {
        return Err(error());
    }
    Ok(root.join(format!("voice-choices-{lang}.json")))
}

fn speaker(tag: &str) -> Option<usize> {
    let name = tag.strip_prefix("supertonic:")?;
    SUPERTONIC_NAMES.iter().position(|&s| s == name)
}

fn valid_tag(tag: &str) -> bool {
    speaker(tag).is_some()
        || tag.strip_suffix(".onnx").is_some_and(|s| {
            !s.is_empty()
                && s.bytes()
                    .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'_' | b'-' | b'.'))
        })
}

pub fn saved(root: &Path, lang: &str) -> [Option<String>; 3] {
    let names: [Option<String>; 3] = settings_file(root, lang)
        .and_then(fs::read)
        .ok()
        .and_then(|b| serde_json::from_slice(&b).ok())
        .unwrap_or_default();
    names.map(|s| s.filter(|name| valid_tag(name)))
}

pub fn folders(root: &Path) -> Vec<PathBuf> {
    std::iter::once(root.join("Voices"))
        .chain(audio::user_voices())
        .chain(audio::find_voices())
        .collect()
}

fn selections(root: &Path, profile: &Path, lang: &str) -> [Option<LocalVoice>; 3] {
    let folders = folders(root);
    saved(profile, lang).map(|name| {
        let name = name?;
        if let Some(id) = speaker(&name) {
            return Some(LocalVoice::Supertonic(id));
        }
        let path = folders
            .iter()
            .map(|dir| dir.join(&name))
            .find(|p| audio::converted_piper(p))
            .unwrap_or_else(|| folders[0].join(name));
        Some(LocalVoice::Piper(path))
    })
}

pub fn apply(speech: &Speech, root: &Path, profile: &Path, lang: &str) {
    speech.set_local_voices(&selections(root, profile, lang));
}

#[cfg(test)]
pub fn choices(root: &Path, lang: &str) -> [Option<PathBuf>; 3] {
    selections(root, root, lang).map(|voice| match voice {
        Some(LocalVoice::Piper(path)) => Some(path),
        _ => None,
    })
}

pub fn save(root: &Path, lang: &str, index: usize, tag: Option<String>) -> io::Result<()> {
    let path = settings_file(root, lang)?;
    if index >= 3 || tag.as_deref().is_some_and(|s| !valid_tag(s)) {
        return Err(error());
    }
    let mut names = saved(root, lang);
    names[index] = tag;
    atomic(&path, &serde_json::to_vec(&names)?)
}

pub fn assign(root: &Path, lang: &str, index: usize, path: Option<&Path>) -> io::Result<()> {
    let name = path
        .map(|p| p.file_name().and_then(|s| s.to_str()).ok_or_else(error))
        .transpose()?;
    save(root, lang, index, name.map(str::to_owned))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn voice_choices_keep_other_coaches_and_japanese_independent() {
        let d = tempfile::tempdir().unwrap();
        let root = d.path();
        save(root, "ja", 0, Some("supertonic:F3".into())).unwrap();
        assign(root, "ja", 2, Some(Path::new("local.onnx"))).unwrap();
        assert_eq!(
            selections(root, root, "ja"),
            [
                Some(LocalVoice::Supertonic(2)),
                None,
                Some(LocalVoice::Piper(root.join("Voices/local.onnx")))
            ]
        );
        assert_eq!(saved(root, "en"), [None, None, None]);
        let user = crate::desktop::profile_root(root, Some(93));
        save(&user, "ja", 1, Some("supertonic:M1".into())).unwrap();
        assert_eq!(
            selections(root, &user, "ja"),
            [None, Some(LocalVoice::Supertonic(5)), None]
        );
        assert!(save(root, "ja", 0, Some("supertonic:M6".into())).is_err());
        assert!(save(root, "ja", 0, Some("../x.onnx".into())).is_err());
        assert!(save(root, "../", 0, None).is_err());
        assert_eq!(saved(root, "ja")[0].as_deref(), Some("supertonic:F3"));
    }
    #[test]
    fn piper_projection_keeps_original_and_writes_sherpa_tokens_once() {
        let d = tempfile::tempdir().unwrap();
        let source = d.path().join("nl_NL-pitcrew_test-medium.onnx");
        let bytes = b"\x08\x08test fixture bytes";
        fs::write(&source, bytes).unwrap();
        let conf = serde_json::json!({"audio":{"sample_rate":22500},"espeak":{"voice":"nl"},"phoneme_id_map":{"a":[1],"\n":[2]}});
        fs::write(source.with_extension("onnx.json"), conf.to_string()).unwrap();
        let path = install(&source, &d.path().join("Voices")).unwrap();
        assert_eq!(fs::read(&source).unwrap(), bytes);
        let converted = fs::read(&path).unwrap();
        assert!(converted.windows(12).any(|s| s == b"converted_by"));
        assert!(converted.windows(5).any(|s| s == b"22050"));
        assert_eq!(
            fs::read_to_string(path.with_extension("tokens.txt")).unwrap(),
            "a 1\n"
        );
        let again = install(&path, &d.path().join("again")).unwrap();
        assert_eq!(fs::read(again).unwrap(), converted);
        assign(d.path(), "nl", 2, Some(&path)).unwrap();
        assert_eq!(choices(d.path(), "nl"), [None, None, Some(path)]);
        assign(d.path(), "nl", 2, None).unwrap();
        assert_eq!(choices(d.path(), "nl"), [None, None, None]);
    }
    /// Run with PITCREW_LAB_PIPER set to a developer-owned Piper fixture. Renders to memory only.
    #[test]
    #[ignore = "requires local Piper, espeak and Supertonic models"]
    fn installed_piper_really_synthesizes_without_an_audio_device() {
        use pitcrew_services::{audio::Speech, phrases::CoachSpeech};
        let fixture = PathBuf::from(std::env::var_os("PITCREW_LAB_PIPER").unwrap());
        let d = tempfile::tempdir().unwrap();
        let src = d.path().join("nl_NL-pitcrew_own-medium.onnx");
        fs::copy(&fixture, &src).unwrap();
        fs::copy(
            fixture.with_extension("onnx.json"),
            src.with_extension("onnx.json"),
        )
        .unwrap();
        let path = install(&src, &d.path().join("Voices")).unwrap();
        // Windows keeps downloaded models and the bundled runtime in separate directories.
        let runtime = std::env::var_os("PITCREW_TEST_VOICES")
            .map(PathBuf::from)
            .unwrap_or_else(|| fixture.parent().unwrap().to_owned());
        let speech = Speech::open(&runtime, "nl").unwrap();
        let profile = crate::desktop::profile_root(d.path(), Some(8));
        assign(&profile, "nl", 1, Some(&path)).unwrap();
        save(&profile, "nl", 0, Some("supertonic:F4".into())).unwrap();
        apply(&speech, d.path(), &profile, "nl");
        assert_eq!(
            speech.local_voice_tag("Jack", "nl").as_deref(),
            Some("supertonic:F4")
        );
        assert_eq!(
            speech.local_voice_tag("Carlo", "nl").as_deref(),
            path.file_name().unwrap().to_str()
        );
        assert_eq!(speech.local_voice_tag("Carlo", "de"), None);
        let raw = speech
            .render_wav("De banden zijn op temperatuur.", "Carlo")
            .unwrap();
        let mut wav = hound::WavReader::new(std::io::Cursor::new(raw)).unwrap();
        assert!(wav.duration() > 10000);
        assert!(wav
            .samples::<i16>()
            .flatten()
            .any(|n| n.unsigned_abs() > 96));
    }
}
