//! The language packs: `phrases::LanguagePackManager` on the real store and the real server connection.
//!
//! The client gives "no answer" where the C# call throws (it writes the reason to its debug log), so the manager
//! never gets an error text from it: a failed download is "the server has none".

use std::cell::RefCell;
use std::path::Path;
use std::sync::atomic::AtomicBool;

use crate::api::PitCrewApiClient;
use crate::phrases::language_pack_manager::DownloadError;
use crate::phrases::{Json, LanguagePackApi, LanguagePackStore, PackEntry};
use crate::storage::telemetry_models::CoachingTranslation;
use crate::storage::LocalTelemetryStore;

impl From<&PackEntry> for CoachingTranslation {
    fn from(entry: &PackEntry) -> Self {
        CoachingTranslation {
            coach: entry.coach.clone(),
            trigger_type: entry.trigger_type.clone(),
            variant_index: entry.variant_index,
            text: entry.text.clone(),
            is_static: entry.is_static,
            has_audio: entry.has_audio,
            audio_filename: entry.audio_filename.clone(),
        }
    }
}

impl From<CoachingTranslation> for PackEntry {
    fn from(row: CoachingTranslation) -> Self {
        PackEntry {
            coach: row.coach,
            trigger_type: row.trigger_type,
            variant_index: row.variant_index,
            text: row.text,
            is_static: row.is_static,
            has_audio: row.has_audio,
            audio_filename: row.audio_filename,
        }
    }
}

impl LanguagePackStore for LocalTelemetryStore {
    fn get_language_pack_version(&self, lang: &str) -> i32 {
        LocalTelemetryStore::get_language_pack_version(self, lang).unwrap_or(0)
    }

    fn set_language_pack_version(&mut self, lang: &str, version: i32, audio_count: i32) {
        let _ = LocalTelemetryStore::set_language_pack_version(self, lang, version, audio_count);
    }

    fn save_translations(&mut self, lang: &str, translations: &[PackEntry]) {
        let rows: Vec<CoachingTranslation> = translations.iter().map(CoachingTranslation::from).collect();
        let _ = LocalTelemetryStore::save_translations(self, lang, &rows);
    }

    fn translation_count(&self, lang: &str) -> usize {
        LocalTelemetryStore::get_translations(self, lang).map_or(0, |rows| rows.len())
    }

    fn get_cached_language_packs(&self) -> Vec<(String, i32, i32)> {
        LocalTelemetryStore::get_cached_language_packs(self)
            .unwrap_or_default()
            .into_iter()
            .map(|(lang, version, _downloaded_at, audio_count)| (lang, version, audio_count))
            .collect()
    }

    fn delete_language_pack(&mut self, lang: &str) {
        let _ = LocalTelemetryStore::delete_language_pack(self, lang);
    }
}

/// The lines of a cached pack as the response manager loads them (`GetTranslations` into `LoadTranslations`).
pub fn cached_pack_entries(store: &LocalTelemetryStore, lang: &str) -> Vec<PackEntry> {
    store.get_translations(lang).unwrap_or_default().into_iter().map(PackEntry::from).collect()
}

/// The client's answer in the JSON type the phrases read.
fn to_phrases_json(value: Option<serde_json::Value>) -> Option<Json> {
    Json::parse(&value?.to_string()).ok()
}

impl LanguagePackApi for PitCrewApiClient {
    fn get_translations(&mut self, lang: &str) -> Result<Option<Json>, String> {
        Ok(to_phrases_json(PitCrewApiClient::get_translations(self, lang)))
    }

    fn download_audio_pack(
        &mut self, lang: &str, audio_dir: &Path, progress: &mut dyn FnMut(i32), cancelled: &dyn Fn() -> bool,
    ) -> Result<bool, DownloadError> {
        if cancelled() {
            return Err(DownloadError::Cancelled);
        }
        let flag = AtomicBool::new(false);
        let progress = RefCell::new(progress);
        let report = |percent: i32| (*progress.borrow_mut())(percent);
        let done = PitCrewApiClient::download_audio_pack(self, lang, audio_dir, Some(&report), Some(&flag));
        if cancelled() {
            return Err(DownloadError::Cancelled);
        }
        Ok(done)
    }

    fn get_language_pack_info(&mut self, lang: &str) -> Result<Option<Json>, String> {
        Ok(to_phrases_json(PitCrewApiClient::get_language_pack_info(self, lang)))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::api::test_server::TestServer;
    use crate::joins::testing::TempFolder;
    use crate::phrases::LanguagePackManager;

    #[test]
    fn a_pack_comes_from_the_real_client_into_the_real_store() {
        let folder = TempFolder::new("join-language-pack");
        let mut store = folder.store();
        let server = TestServer::start();
        let mut api = PitCrewApiClient::new();
        api.set_base_url(&server.url());
        let mut manager = LanguagePackManager::new();
        manager.initialize(&folder.0).unwrap();
        assert!(!manager.has_pack("nl", Some(&store)));

        // The translations, then no audio pack (404): the pack is kept with its lines and spoken by the voice
        server.push(
            200,
            r#"{"version":4,"translations":[
                {"coach":"Jack","trigger_type":"fuel_low","variant_index":0,"response_text":"Brandstof raakt op.","is_static":1,"has_audio":0,"audio_filename":null},
                {"coach":"Jack","trigger_type":"fuel_low","variant_index":1,"response_text":"Nog {0} ronden brandstof.","is_static":0}
            ]}"#,
        );
        server.push(404, r#"{"error":"no audio"}"#);
        let mut seen = Vec::new();
        let mut progress = |percent: i32, _status: &str| seen.push(percent);
        assert!(manager.download_pack("nl", &mut api, &mut store, Some(&mut progress), &|| false));
        let targets: Vec<String> = server.take().into_iter().map(|r| r.target).collect();
        assert_eq!(targets, ["/api/coaching/translations?lang=nl", "/api/coaching/audio-batch/nl"]);
        assert_eq!(seen.last(), Some(&100));

        assert_eq!(LanguagePackStore::get_language_pack_version(&store, "nl"), 4);
        assert_eq!(LanguagePackStore::translation_count(&store, "nl"), 2);
        assert_eq!(manager.get_cached_packs(&store), [("nl".to_string(), 4, 0)]);
        assert!(manager.has_pack("nl", Some(&store)));
        let entries = cached_pack_entries(&store, "nl");
        assert_eq!(entries.len(), 2);
        assert_eq!((entries[1].text.as_str(), entries[1].is_static, entries[1].variant_index), ("Nog {0} ronden brandstof.", false, 1));

        // The server has a newer one
        server.push(200, r#"{"version":5}"#);
        assert_eq!(manager.check_for_update("nl", &mut api, &store), (true, 5));
        server.take();

        // No answer from the server: nothing changes
        server.push(500, "down");
        assert!(!manager.download_pack("de", &mut api, &mut store, None, &|| false));
        assert_eq!(LanguagePackStore::get_language_pack_version(&store, "de"), 0);

        manager.delete_pack("nl", &mut store);
        assert_eq!(LanguagePackStore::get_language_pack_version(&store, "nl"), 0);
        assert_eq!(LanguagePackStore::translation_count(&store, "nl"), 0);
        store.dispose();
    }
}
