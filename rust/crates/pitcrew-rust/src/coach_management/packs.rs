use super::data::Result;
use pitcrew_services::{
    api::PitCrewApiClient,
    joins::language_packs::cached_pack_entries,
    phrases::{
        language_pack_manager::DownloadError, Json, LanguagePackApi, LanguagePackManager,
        LanguagePackStore, PackEntry, ResponseManager,
    },
    storage::{dotnet::new_guid_n, LocalTelemetryStore},
};
use std::{
    cell::RefCell,
    fs,
    path::{Path, PathBuf},
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc, Mutex,
    },
};
pub type Active = Arc<Mutex<LanguagePackManager>>;
fn generation(store: &LocalTelemetryStore, lang: &str) -> Option<String> {
    store
        .get_coach_setting(&format!("ui_coach_pack_directory_{lang}"))
        .ok()
        .flatten()
        .filter(|v| v.len() == 32 && v.bytes().all(|b| b.is_ascii_hexdigit()))
}
fn root(profile: &Path, store: &LocalTelemetryStore, lang: &str) -> PathBuf {
    generation(store, lang)
        .map(|id| profile.join("CoachPacks").join(id))
        .unwrap_or_else(|| profile.to_owned())
}
pub fn active(profile: &Path, store: &LocalTelemetryStore, r: &ResponseManager) -> Active {
    let a = Arc::new(Mutex::new(LanguagePackManager::new()));
    refresh(&a, profile, store, r);
    a
}
pub fn refresh(active: &Active, profile: &Path, store: &LocalTelemetryStore, r: &ResponseManager) {
    let lang = r.current_language();
    let mut pack = LanguagePackManager::new();
    if pack.initialize(&root(profile, store, &lang)).is_ok() {
        pack.set_language(&lang);
    }
    r.load_translations(&lang, &cached_pack_entries(store, &lang));
    *active
        .lock()
        .unwrap_or_else(std::sync::PoisonError::into_inner) = pack;
}
pub fn recording(
    profile: &Path,
    store: &LocalTelemetryStore,
    lang: &str,
    coach: &str,
    trigger: &str,
    text: &str,
) -> Option<PathBuf> {
    let entries = cached_pack_entries(store, lang);
    let p = entries.iter().find(|p| {
        p.coach == coach
            && p.trigger_type == trigger
            && p.is_static
            && p.has_audio
            && p.text == text
    })?;
    let mut pack = LanguagePackManager::new();
    pack.initialize(&root(profile, store, lang)).ok()?;
    pack.set_language(lang);
    pack.get_audio_path(coach, trigger, p.variant_index)
        .map(Path::to_owned)
}

#[derive(Default)]
struct Staged {
    entries: Vec<PackEntry>,
    version: i32,
    audio: i32,
}
impl LanguagePackStore for Staged {
    fn get_language_pack_version(&self, _: &str) -> i32 {
        self.version
    }
    fn set_language_pack_version(&mut self, _: &str, v: i32, a: i32) {
        self.version = v;
        self.audio = a
    }
    fn save_translations(&mut self, _: &str, e: &[PackEntry]) {
        self.entries = e.to_vec()
    }
    fn translation_count(&self, _: &str) -> usize {
        self.entries.len()
    }
    fn get_cached_language_packs(&self) -> Vec<(String, i32, i32)> {
        vec![]
    }
    fn delete_language_pack(&mut self, _: &str) {}
}
struct Download<'a> {
    api: &'a PitCrewApiClient,
    cancel: &'a AtomicBool,
}
impl LanguagePackApi for Download<'_> {
    fn get_translations(&mut self, lang: &str) -> Result<Option<Json>> {
        Ok(self
            .api
            .get_translations(lang)
            .and_then(|v| Json::parse(&v.to_string()).ok()))
    }
    fn get_language_pack_info(&mut self, lang: &str) -> Result<Option<Json>> {
        Ok(self
            .api
            .get_language_pack_info(lang)
            .and_then(|v| Json::parse(&v.to_string()).ok()))
    }
    fn download_audio_pack(
        &mut self,
        lang: &str,
        dir: &Path,
        progress: &mut dyn FnMut(i32),
        _: &dyn Fn() -> bool,
    ) -> std::result::Result<bool, DownloadError> {
        let progress = RefCell::new(progress);
        let done = self.api.download_audio_pack(
            lang,
            dir,
            Some(&|p| (*progress.borrow_mut())(p)),
            Some(self.cancel),
        );
        if self.cancel.load(Ordering::Acquire) {
            Err(DownloadError::Cancelled)
        } else {
            Ok(done)
        }
    }
}
pub fn install(
    profile: &Path,
    store: &LocalTelemetryStore,
    lang: &str,
    api: &PitCrewApiClient,
    cancel: &AtomicBool,
    progress: &mut dyn FnMut(i32, &str),
) -> Result<bool> {
    if !crate::resources::LANGUAGES
        .iter()
        .any(|(code, _)| *code == lang)
        || cancel.load(Ordering::Acquire)
    {
        return Ok(false);
    }
    let base = profile.join("CoachPacks");
    fs::create_dir_all(&base).map_err(|e| e.to_string())?;
    let staging = tempfile::tempdir_in(&base).map_err(|e| e.to_string())?;
    let mut manager = LanguagePackManager::new();
    manager
        .initialize(staging.path())
        .map_err(|e| e.to_string())?;
    let mut pack = Staged::default();
    let mut source = Download { api, cancel };
    if !manager.download_pack(lang, &mut source, &mut pack, Some(progress), &|| {
        cancel.load(Ordering::Acquire)
    }) || pack.version <= 0
        || pack.entries.is_empty()
        || cancel.load(Ordering::Acquire)
    {
        return Ok(false);
    }
    let id = new_guid_n();
    let target = base.join(&id);
    let old = generation(store, lang);
    fs::rename(staging.path(), &target).map_err(|e| e.to_string())?;
    let entries = pack.entries.iter().map(Into::into).collect::<Vec<_>>();
    if let Err(e) = store.install_coach_pack(lang, pack.version, pack.audio, &entries, &id) {
        let _ = fs::remove_dir_all(&target);
        return Err(e.to_string());
    }
    if let Some(old) = old {
        let _ = fs::remove_dir_all(base.join(old));
    }
    Ok(true)
}
pub fn delete(profile: &Path, store: &LocalTelemetryStore, lang: &str) -> Result<()> {
    if !crate::resources::LANGUAGES
        .iter()
        .any(|(code, _)| *code == lang)
    {
        return Err(lang.into());
    }
    let old = generation(store, lang);
    store
        .install_coach_pack(lang, 0, 0, &[], "")
        .map_err(|e| e.to_string())?;
    let path = old
        .map(|id| profile.join("CoachPacks").join(id))
        .unwrap_or_else(|| profile.join("LanguagePacks").join(lang));
    if path.exists() {
        fs::remove_dir_all(path).map_err(|e| e.to_string())?;
    }
    Ok(())
}
