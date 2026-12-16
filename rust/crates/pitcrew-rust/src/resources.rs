use flate2::read::GzDecoder;
use pitcrew_core::championship::DotNetRandom;
use pitcrew_services::phrases::{LocalizationService, ResponseManager};
use std::io::Read;
use std::path::{Path, PathBuf};
use std::sync::Arc;

macro_rules! built_in {
    ($name:literal) => {
        include_bytes!(concat!(env!("OUT_DIR"), "/", $name, ".gz")).as_slice()
    };
}

fn unpack(bytes: &[u8]) -> std::io::Result<String> {
    let mut text = String::new();
    GzDecoder::new(bytes).read_to_string(&mut text)?;
    Ok(text)
}

macro_rules! languages {
    ($(($code:literal, $name:literal)),+ $(,)?) => {
        pub const LANGUAGES: &[(&str, &str)] = &[$(($code, $name)),+];
        fn strings(code: &str) -> Option<String> {
            let original = unpack(match code {
                $($code => built_in!($code),)+
                _ => return None,
            }).ok()?;
            strings_for_desktop(code, &original)
        }
    }
}
languages![
    ("en", "English"),
    ("nl", "Nederlands"),
    ("de", "Deutsch"),
    ("fr", "Français"),
    ("es", "Español"),
    ("it", "Italiano"),
    ("pl", "Polski"),
    ("ko", "한국어"),
    ("ru", "Русский"),
    ("pt", "Português"),
    ("ja", "日本語"),
];

/// Rust-only desktop controls extend the shared dictionary for this application.
fn strings_for_desktop(code: &str, original: &str) -> Option<String> {
    use serde_json::{Map, Value};
    use std::sync::LazyLock;
    static DESKTOP: LazyLock<Value> = LazyLock::new(|| {
        serde_json::from_str(include_str!("ui_strings.json")).expect("desktop translations")
    });
    let mut strings: Map<String, Value> =
        serde_json::from_str(original.trim_start_matches('\u{feff}')).ok()?;
    strings.extend(DESKTOP.get(code)?.as_object()?.clone());
    serde_json::to_string(&strings).ok()
}

/// WPF captions often start with an emoji. Some system fonts have only color
/// bitmaps, which egui cannot draw. Keep the label when its decoration is missing.
pub fn caption(ui: &eframe::egui::Ui, text: impl Into<String>) -> String {
    let text = text.into();
    let Some((icon, label)) = text.split_once(' ') else { return text; };
    let icon = icon.trim_end_matches('\u{fe0f}');
    if label.is_empty() || icon.chars().count() != 1
        || !matches!(icon.chars().next(), Some('\u{2600}'..='\u{27ff}' | '\u{1f000}'..='\u{1faff}')) {
        return text;
    }
    if ui.fonts(|fonts| fonts.has_glyphs(&eframe::egui::FontId::proportional(11.), icon)) {
        format!("{icon} {label}")
    } else {
        label.to_owned()
    }
}

pub fn initialize_tool_language(language: &str) {
    LocalizationService::initialize_bundled(strings);
    LocalizationService::set_app_language(language);
}

pub fn initialize_text(root: &Path) -> Result<Arc<ResponseManager>, String> {
    LocalizationService::initialize_bundled(strings);
    let preferred = std::fs::read_to_string(root.join("language")).unwrap_or_default();
    let language = LANGUAGES
        .iter()
        .find(|(code, _)| *code == preferred.trim())
        .map_or("en", |(code, _)| *code);
    LocalizationService::set_app_language(language);
    let responses = ResponseManager::new(DotNetRandom::from_clock());
    let text = unpack(built_in!("responses")).map_err(|e| e.to_string())?;
    responses
        .load_built_in(&text)
        .map_err(|e| format!("{e:?}"))?;
    responses.set_language(language);
    crate::coach_management::updates::load(root, &responses);
    Ok(Arc::new(responses))
}

pub fn set_language(
    root: &Path,
    language: &str,
    responses: &ResponseManager,
) -> std::io::Result<()> {
    save_setting(root, "language", language)?;
    LocalizationService::set_app_language(language);
    responses.set_language(language);
    Ok(())
}

pub fn save_setting(root: &Path, key: &str, value: &str) -> std::io::Result<()> {
    use std::io::Write;
    let mut file = tempfile::NamedTempFile::new_in(root)?;
    file.write_all(value.as_bytes())?;
    file.persist(root.join(key))?;
    Ok(())
}

pub fn data_root() -> Result<PathBuf, String> {
    if cfg!(windows) {
        return std::env::var_os("LOCALAPPDATA")
            .map(PathBuf::from)
            .map(|dir| dir.join("PitCrew RUST"))
            .ok_or_else(|| "LOCALAPPDATA is missing".into());
    }
    std::env::var_os("XDG_DATA_HOME")
        .map(PathBuf::from)
        .filter(|dir| dir.is_absolute())
        .or_else(|| std::env::var_os("HOME").map(|dir| PathBuf::from(dir).join(".local/share")))
        .map(|dir| dir.join("pitcrew-rust"))
        .ok_or_else(|| "HOME is missing".into())
}
