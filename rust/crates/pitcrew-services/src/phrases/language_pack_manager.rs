//! Port of `LanguagePackManager.cs`: manages coaching language packs: download, caching, and audio file lookup. A
//! language pack holds translated coaching text templates and pre-recorded audio files.
//!
//! The local database (`LocalTelemetryStore`) and the server (`PitCrewApiClient`) are not ported yet: what this
//! manager asks of them are the traits [`LanguagePackStore`] and [`LanguagePackApi`]. The C# download is
//! asynchronous; here it returns when it is done.

use super::dotnet::FmtArg;
use super::json::Json;
use super::l::L;
use super::response_manager::PackEntry;
use std::collections::HashMap;
use std::path::{Path, PathBuf};

/// The language-pack tables of the local database (`LocalTelemetryStore`).
pub trait LanguagePackStore {
    /// 0: no pack of this language.
    fn get_language_pack_version(&self, lang: &str) -> i32;
    fn set_language_pack_version(&mut self, lang: &str, version: i32, audio_count: i32);
    fn save_translations(&mut self, lang: &str, translations: &[PackEntry]);
    /// `GetTranslations(lang).Count`.
    fn translation_count(&self, lang: &str) -> usize;
    /// Language, version, audio files.
    fn get_cached_language_packs(&self) -> Vec<(String, i32, i32)>;
    fn delete_language_pack(&mut self, lang: &str);
}

/// The language-pack calls of the server (`PitCrewApiClient`). An error is the message of the C# exception.
pub trait LanguagePackApi {
    /// `GetTranslationsAsync`: `None` when the server has none.
    fn get_translations(&mut self, lang: &str) -> Result<Option<Json>, String>;
    /// `DownloadAudioPackAsync`: unpacks the audio into `audio_dir`, reports percent done; false: no audio pack.
    /// `Err(Cancelled)` when `cancelled` said so.
    fn download_audio_pack(
        &mut self,
        lang: &str,
        audio_dir: &Path,
        progress: &mut dyn FnMut(i32),
        cancelled: &dyn Fn() -> bool,
    ) -> Result<bool, DownloadError>;
    /// `GetLanguagePackInfoAsync`.
    fn get_language_pack_info(&mut self, lang: &str) -> Result<Option<Json>, String>;
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum DownloadError {
    /// `OperationCanceledException`.
    Cancelled,
    Failed(String),
}

#[derive(Default)]
pub struct LanguagePackManager {
    base_path: PathBuf,
    current_lang: String,
    /// "Jack_fuel_low_0" -> full path
    audio_index: HashMap<String, PathBuf>,
    /// `OnDiagnostic`.
    pub on_diagnostic: Option<Box<dyn Fn(&str) + Send + Sync>>,
}

impl LanguagePackManager {
    pub fn new() -> Self {
        Self { current_lang: "en".to_owned(), ..Self::default() }
    }

    /// The currently active language pack code (e.g. "en", "nl").
    pub fn current_language(&self) -> &str {
        &self.current_lang
    }

    /// Initialize with the user data folder path. Language packs are stored under `LanguagePacks/{lang}/audio/`.
    pub fn initialize(&mut self, user_data_path: &Path) -> std::io::Result<()> {
        self.base_path = user_data_path.join("LanguagePacks");
        std::fs::create_dir_all(&self.base_path)
    }

    /// Set the active language for audio lookups.
    pub fn set_language(&mut self, lang: &str) {
        self.current_lang = lang.to_owned();
        self.build_audio_index(lang);
    }

    /// Does a language pack exist locally: audio files on disk, or translation metadata in the database (a pack that
    /// was downloaded without audio)?
    pub fn has_pack(&self, lang: &str, store: Option<&dyn LanguagePackStore>) -> bool {
        if !wav_files(&self.base_path.join(lang).join("audio")).is_empty() {
            return true;
        }
        store.is_some_and(|s| s.get_language_pack_version(lang) > 0)
    }

    /// The audio file of a coaching response; `None` if no pre-recorded audio exists.
    pub fn get_audio_path(&self, coach: &str, trigger_type: &str, variant_index: i32) -> Option<&Path> {
        let key = format!("{coach}_{trigger_type}_{variant_index}");
        self.audio_index.get(&key).filter(|path| path.is_file()).map(PathBuf::as_path)
    }

    fn diagnostic(&self, text: &str) {
        if let Some(listener) = &self.on_diagnostic {
            listener(text);
        }
    }

    /// Build the audio file index for a language by scanning the audio directory.
    fn build_audio_index(&mut self, lang: &str) {
        self.audio_index.clear();
        let audio_dir = self.base_path.join(lang).join("audio");
        if !audio_dir.is_dir() {
            return;
        }
        for file in wav_files(&audio_dir) {
            if let Some(name) = file.file_stem().and_then(|n| n.to_str()) {
                self.audio_index.insert(name.to_owned(), file.clone());
            }
        }
        self.diagnostic(&format!("LanguagePack: built audio index for {lang}, {} files", self.audio_index.len()));
    }

    /// Download a language pack from the server (translations + audio ZIP).
    pub fn download_pack(
        &mut self,
        lang: &str,
        api: &mut dyn LanguagePackApi,
        store: &mut dyn LanguagePackStore,
        mut progress: Option<&mut dyn FnMut(i32, &str)>,
        cancelled: &dyn Fn() -> bool,
    ) -> bool {
        match self.download(lang, api, store, &mut progress, cancelled) {
            Ok(done) => done,
            Err(DownloadError::Cancelled) => {
                self.diagnostic(&format!("LanguagePack: download cancelled for {lang}"));
                false
            }
            Err(DownloadError::Failed(message)) => {
                self.diagnostic(&format!("LanguagePack: download error for {lang}: {message}"));
                false
            }
        }
    }

    fn download(
        &mut self,
        lang: &str,
        api: &mut dyn LanguagePackApi,
        store: &mut dyn LanguagePackStore,
        progress: &mut Option<&mut dyn FnMut(i32, &str)>,
        cancelled: &dyn Fn() -> bool,
    ) -> Result<bool, DownloadError> {
        let mut report = |percent: i32, status: String| {
            if let Some(p) = progress.as_mut() {
                p(percent, &status);
            }
        };
        let failed = |what: &str| DownloadError::Failed(what.to_owned());
        report(5, L::get_args("langpack.fetching_translations", &[lang.into()]));

        // Step 1: the translations
        let Some(json) = api.get_translations(lang).map_err(DownloadError::Failed)? else {
            self.diagnostic(&format!("LanguagePack: failed to download translations for {lang}"));
            return Ok(false);
        };

        let mut translations: Vec<PackEntry> = Vec::new();
        let mut server_version = 1;
        if let Some(version) = json.get("version") {
            server_version = version.as_i32().ok_or_else(|| failed("version is not a whole number"))?;
        }
        if let Some(list) = json.get("translations") {
            let Json::Array(items) = list else {
                return Err(failed("translations is not a list"));
            };
            for t in items {
                let text = |name: &str| -> Result<String, DownloadError> {
                    match t.get(name) {
                        Some(Json::String(s)) => Ok(s.clone()),
                        Some(Json::Null) => Ok(String::new()),
                        _ => Err(failed("a translation misses a text")),
                    }
                };
                let flag = |name: &str| -> Result<bool, DownloadError> {
                    match t.get(name) {
                        None => Ok(false),
                        Some(v) => v.as_i32().map(|n| n == 1).ok_or_else(|| failed("a flag is not a whole number")),
                    }
                };
                translations.push(PackEntry {
                    coach: text("coach")?,
                    trigger_type: text("trigger_type")?,
                    variant_index: t
                        .get("variant_index")
                        .and_then(Json::as_i32)
                        .ok_or_else(|| failed("a translation misses its variant"))?,
                    text: text("response_text")?,
                    is_static: flag("is_static")?,
                    has_audio: flag("has_audio")?,
                    audio_filename: t.get("audio_filename").and_then(Json::as_str).map(str::to_owned),
                });
            }
        }

        if cancelled() {
            return Err(DownloadError::Cancelled);
        }
        report(20, L::get_args("langpack.translations_saved", &[translations.len().into()]));

        // Step 2: the translations into the local database
        store.save_translations(lang, &translations);

        // Step 3: the audio
        let audio_dir = self.base_path.join(lang).join("audio");
        std::fs::create_dir_all(&audio_dir).map_err(|e| DownloadError::Failed(e.to_string()))?;

        report(30, L::get("langpack.downloading_audio"));
        let downloaded = api.download_audio_pack(
            lang,
            &audio_dir,
            &mut |p| report(30 + (f64::from(p) * 0.6) as i32, L::get_args("langpack.downloading_audio_pct", &[p.into()])),
            cancelled,
        )?;

        let mut audio_count = 0;
        if downloaded {
            audio_count = wav_files(&audio_dir).len() as i32;
            self.diagnostic(&format!("LanguagePack: downloaded {audio_count} audio files for {lang}"));
        } else {
            self.diagnostic(&format!("LanguagePack: no audio pack available for {lang}, using TTS fallback"));
        }

        // Step 4: the local metadata
        store.set_language_pack_version(lang, server_version, audio_count);

        // Step 5: the audio index
        self.build_audio_index(lang);

        let ready: [FmtArg; 3] = [lang.into(), translations.len().into(), audio_count.into()];
        if let Some(p) = progress.as_mut() {
            p(100, &L::get_args("langpack.pack_ready", &ready));
        }
        Ok(true)
    }

    /// Load a cached language pack from local storage (no network needed).
    pub fn load_cached_pack(&mut self, lang: &str, store: &dyn LanguagePackStore) -> bool {
        let version = store.get_language_pack_version(lang);
        if version == 0 {
            return false;
        }
        let translations = store.translation_count(lang);
        if translations == 0 {
            return false;
        }
        self.current_lang = lang.to_owned();
        self.build_audio_index(lang);
        self.diagnostic(&format!(
            "LanguagePack: loaded cached {lang} pack v{version}, {translations} translations, {} audio",
            self.audio_index.len()
        ));
        true
    }

    /// Is a language pack update available on the server? (available, server version)
    pub fn check_for_update(&self, lang: &str, api: &mut dyn LanguagePackApi, store: &dyn LanguagePackStore) -> (bool, i32) {
        let Ok(Some(info)) = api.get_language_pack_info(lang) else {
            return (false, 0);
        };
        let mut server_version = 1;
        if let Some(version) = info.get("version") {
            match version.as_i32() {
                Some(v) => server_version = v,
                None => return (false, 0),
            }
        }
        (server_version > store.get_language_pack_version(lang), server_version)
    }

    /// The locally cached language packs: language, version, audio files.
    pub fn get_cached_packs(&self, store: &dyn LanguagePackStore) -> Vec<(String, i32, i32)> {
        store.get_cached_language_packs()
    }

    /// Delete a cached language pack (files + database entries).
    pub fn delete_pack(&mut self, lang: &str, store: &mut dyn LanguagePackStore) {
        store.delete_language_pack(lang);
        let lang_dir = self.base_path.join(lang);
        if lang_dir.is_dir() {
            // cleanup errors are ignored
            let _ = std::fs::remove_dir_all(&lang_dir);
        }
        if self.current_lang == lang {
            self.current_lang = "en".to_owned();
            self.audio_index.clear();
        }
        self.diagnostic(&format!("LanguagePack: deleted pack for {lang}"));
    }
}

/// `Directory.GetFiles(dir, "*.wav")`: empty when the folder is not there. The name's case matters where the file
/// system's does.
fn wav_files(dir: &Path) -> Vec<PathBuf> {
    let Ok(entries) = std::fs::read_dir(dir) else {
        return Vec::new();
    };
    let mut files: Vec<PathBuf> = entries
        .filter_map(Result::ok)
        .map(|e| e.path())
        .filter(|p| p.is_file())
        .filter(|p| {
            p.extension().and_then(|e| e.to_str()).is_some_and(|e| if cfg!(windows) { e.eq_ignore_ascii_case("wav") } else { e == "wav" })
        })
        .collect();
    files.sort();
    files
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::phrases::localization_service::test_guard;

    #[derive(Default)]
    struct Store {
        versions: HashMap<String, (i32, i32)>,
        saved: HashMap<String, usize>,
    }

    impl LanguagePackStore for Store {
        fn get_language_pack_version(&self, lang: &str) -> i32 {
            self.versions.get(lang).map_or(0, |v| v.0)
        }
        fn set_language_pack_version(&mut self, lang: &str, version: i32, audio_count: i32) {
            self.versions.insert(lang.to_owned(), (version, audio_count));
        }
        fn save_translations(&mut self, lang: &str, translations: &[PackEntry]) {
            self.saved.insert(lang.to_owned(), translations.len());
        }
        fn translation_count(&self, lang: &str) -> usize {
            self.saved.get(lang).copied().unwrap_or(0)
        }
        fn get_cached_language_packs(&self) -> Vec<(String, i32, i32)> {
            self.versions.iter().map(|(l, v)| (l.clone(), v.0, v.1)).collect()
        }
        fn delete_language_pack(&mut self, lang: &str) {
            self.versions.remove(lang);
            self.saved.remove(lang);
        }
    }

    struct Api {
        translations: Option<&'static str>,
        audio: bool,
    }

    impl LanguagePackApi for Api {
        fn get_translations(&mut self, _: &str) -> Result<Option<Json>, String> {
            Ok(self.translations.map(|t| Json::parse(t).unwrap()))
        }
        fn download_audio_pack(
            &mut self,
            _: &str,
            audio_dir: &Path,
            progress: &mut dyn FnMut(i32),
            cancelled: &dyn Fn() -> bool,
        ) -> Result<bool, DownloadError> {
            if cancelled() {
                return Err(DownloadError::Cancelled);
            }
            if self.audio {
                std::fs::write(audio_dir.join("Jack_fuel_low_0.wav"), b"RIFF").unwrap();
                std::fs::write(audio_dir.join("notes.txt"), b"x").unwrap();
                progress(50);
            }
            Ok(self.audio)
        }
        fn get_language_pack_info(&mut self, _: &str) -> Result<Option<Json>, String> {
            Ok(Some(Json::parse(r#"{"version": 4}"#).unwrap()))
        }
    }

    const PACK: &str = r#"{"version": 3, "translations": [
        {"coach": "Jack", "trigger_type": "fuel_low", "variant_index": 0, "response_text": "Brandstof!", "is_static": 1,
         "has_audio": 1, "audio_filename": "Jack_fuel_low_0.wav"},
        {"coach": "Carlo", "trigger_type": "box", "variant_index": 1, "response_text": "Box {0}"}]}"#;

    fn temp_dir(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("pitcrew-langpack-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        dir
    }

    #[test]
    fn a_pack_is_downloaded_indexed_found_again_and_deleted() {
        let _guard = test_guard();
        let dir = temp_dir("full");
        let mut manager = LanguagePackManager::new();
        manager.initialize(&dir).unwrap();
        let mut store = Store::default();
        assert!(!manager.has_pack("nl", Some(&store)));

        let mut seen: Vec<(i32, String)> = Vec::new();
        let mut progress = |percent: i32, status: &str| seen.push((percent, status.to_owned()));
        let mut api = Api { translations: Some(PACK), audio: true };
        assert!(manager.download_pack("nl", &mut api, &mut store, Some(&mut progress), &|| false));
        assert_eq!(seen.iter().map(|s| s.0).collect::<Vec<_>>(), [5, 20, 30, 60, 100]);
        assert_eq!(seen[1].1, L::get_args("langpack.translations_saved", &[2.into()]));
        assert_eq!(seen[4].1, L::get_args("langpack.pack_ready", &["nl".into(), 2.into(), 1.into()]));
        assert_eq!(store.versions["nl"], (3, 1));
        assert!(manager.has_pack("nl", None));
        assert!(manager.get_audio_path("Jack", "fuel_low", 0).is_some());
        assert!(manager.get_audio_path("Jack", "fuel_low", 1).is_none());
        assert_eq!(manager.check_for_update("nl", &mut api, &store), (true, 4));
        assert_eq!(manager.get_cached_packs(&store), [("nl".to_owned(), 3, 1)]);

        let mut again = LanguagePackManager::new();
        again.initialize(&dir).unwrap();
        assert!(again.load_cached_pack("nl", &store) && again.current_language() == "nl");
        assert!(!again.load_cached_pack("de", &store));
        again.delete_pack("nl", &mut store);
        assert!(again.current_language() == "en" && !again.has_pack("nl", Some(&store)));
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_pack_without_audio_or_a_cancelled_one() {
        let _guard = test_guard();
        let dir = temp_dir("plain");
        let mut manager = LanguagePackManager::new();
        manager.initialize(&dir).unwrap();
        let mut store = Store::default();
        assert!(!manager.download_pack("de", &mut Api { translations: None, audio: false }, &mut store, None, &|| false));
        assert!(!manager.download_pack("de", &mut Api { translations: Some(PACK), audio: true }, &mut store, None, &|| true));
        assert!(store.versions.is_empty());
        assert!(!manager.download_pack("de", &mut Api { translations: Some(r#"{"translations": [{}]}"#), audio: false }, &mut store, None, &|| false));
        assert!(manager.download_pack("de", &mut Api { translations: Some(PACK), audio: false }, &mut store, None, &|| false));
        assert_eq!(store.versions["de"], (3, 0));
        assert!(manager.has_pack("de", Some(&store)) && !manager.has_pack("de", None));
        let _ = std::fs::remove_dir_all(&dir);
    }
}
