//! Not from the C#: where the modules of this crate meet.
//!
//! The modules were ported side by side, each with small traits for what it needed of the others. Now that both
//! sides exist, the real types implement those traits here, in one place, so no module has to know another's
//! insides. Each file has a test that runs the two real sides together.
//!
//! | The user and its trait | The real thing | Where |
//! |---|---|---|
//! | `api`: `CornerPassStore`, `CornerCoachStore`, `SessionDeletionStore` | `storage::LocalTelemetryStore` | [`storage_api`] |
//! | `api`: `LogRedactor` (the bug report) | `logging::LogRedactor` | [`storage_api`] |
//! | `storage`: `SessionDeletionApi`, `CloudSessionApi` | `api::PitCrewApiClient` | [`storage_api`] |
//! | `phrases`: `LanguagePackStore`, `LanguagePackApi` | `storage::LocalTelemetryStore`, `api::PitCrewApiClient` | [`language_packs`] |
//! | `analysis`: `Texts`, `KnowledgeSource`; `race`: `Localizer`; `api`: `ApiHost`; `ai`: `AiHost` (texts, language, sync log) | `phrases::L`, `LocalizationService`, `KnowledgeBase`, `logging::AppLog` | [`texts`] ([`texts::AppTexts`]) |
//! | `commentary`: `PhraseBook` | `phrases::ResponseManager`, `L`, `CornerCoachPhrases` | [`texts`] ([`texts::CommentaryPhrases`]) |
//! | `analysis::stand_ins::current_coach` | `phrases::ResponseManager::current_coach` (called directly) | `analysis` |
//! | `ai`: `SessionAnalyzer`, `SetupAdvisor` (and their cut-down results), `FieldCar` | `analysis::PostSessionAnalyzer`, `LocalSetupAdvisor`, the tracker's `Driver` | [`analysis_users`] ([`analysis_users::StoreAnalysis`]) |
//! | `race`: `CornerAnalysis`, `CornerFinding`, `TrackCorner` (the chat context) | `analysis::CornerAnalysisEngine`, `storage::corner_models::TrackLayout` | [`analysis_users`] |
//! | `ai`: its own copy of `SessionCorners.Measure` and `CombinedMost` | `analysis::SessionCorners` (called directly) | `ai::coach_tools` |
//!
//! The rows the sync sends (`SyncSession`, `SyncTelemetry`, `SyncLapTime`, `TelemetryUploadBatch`,
//! `CornerPassData`) need no bridge: `api::dto` re-exports the store's own types.

pub mod analysis_users;
pub mod language_packs;
pub mod storage_api;
pub mod texts;

#[cfg(test)]
pub(crate) mod testing {
    use std::path::PathBuf;
    use std::sync::Once;

    use crate::storage::dotnet::new_guid_n;
    use crate::storage::LocalTelemetryStore;

    /// A folder of its own for a test, gone when the test is. The first one also sends the app log to a temp
    /// folder, never to the player's log folder.
    pub struct TempFolder(pub PathBuf);

    impl TempFolder {
        pub fn new(what: &str) -> TempFolder {
            static LOGS: Once = Once::new();
            LOGS.call_once(|| {
                if std::env::var_os(crate::logging::app_log::FOLDER_VARIABLE).is_none() {
                    let logs = std::env::temp_dir().join(format!("pitcrew-rust-test-logs-{}", new_guid_n()));
                    std::env::set_var(crate::logging::app_log::FOLDER_VARIABLE, logs);
                }
            });
            let path = std::env::temp_dir().join(format!("pitcrew-rust-{what}-{}", new_guid_n()));
            std::fs::create_dir_all(&path).unwrap();
            TempFolder(path)
        }

        /// A store with its database in this folder.
        pub fn store(&self) -> LocalTelemetryStore {
            let store = LocalTelemetryStore::new();
            assert!(store.initialize(Some(&self.0.to_string_lossy())), "{:?}", store.last_init_error());
            store
        }
    }

    impl Drop for TempFolder {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }
}
