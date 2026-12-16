//! Coach phrases, response templates and language packs.
//!
//! | C# (`PitCrew.Services/`)               | Rust (`phrases/`)             |
//! |----------------------------------------|-------------------------------|
//! | `Localization/LocalizationService.cs`  | `localization_service.rs`     |
//! | `Localization/L.cs`                    | `l.rs`                        |
//! | `ResponseManager.cs`                   | `response_manager.rs`         |
//! | `CoachTriggerGroups.cs`                | `coach_trigger_groups.rs`     |
//! | `SpeechText.cs`                        | `speech_text.rs`              |
//! | `CornerCoachPhrases.cs`                | `corner_coach_phrases.rs`     |
//! | `CornerCoachVoice.cs`                  | `corner_coach_voice.rs`       |
//! | `CarloPhrases.cs`                      | `carlo_phrases.rs`            |
//! | `CoachAdviceBuilder.cs`                | `coach_advice_builder.rs`     |
//! | `KnowledgeBase.cs`                     | `knowledge_base.rs`           |
//! | `LanguagePackManager.cs`               | `language_pack_manager.rs`    |
//! | `OfflineCoachingService.cs`            | `offline_coaching_service.rs` |
//! | .NET's `string.Format`, number formats | `dotnet.rs`                   |
//! | `System.Text.Json`'s `JsonDocument`    | `json.rs`                     |
//!
//! The data these read is not copied and not built in. The C# has it as resources inside `PitCrew.Services.dll`; the
//! Rust app ships it as files next to the program and passes the folders in:
//!
//! - `PitCrew.Services/Localization/Strings/{lang}.json` (11 languages): [`LocalizationService::initialize`];
//! - `PitCrew.Services/Resources/coaching_responses.json`: [`ResponseManager::from_file`];
//! - `PitCrew.Services/Resources/knowledge/{persona}_knowledge.json`: [`KnowledgeBase::set_built_in_dir`].

pub mod carlo_phrases;
pub mod coach_advice_builder;
pub mod coach_trigger_groups;
pub mod corner_coach_phrases;
pub mod corner_coach_voice;
pub mod dotnet;
pub mod json;
pub mod knowledge_base;
pub mod l;
pub mod language_pack_manager;
pub mod localization_service;
pub mod offline_coaching_service;
pub mod response_manager;
pub mod speech_text;

#[cfg(test)]
pub(crate) mod tests;

pub use carlo_phrases::CarloPhrases;
pub use corner_coach_phrases::CornerCoachPhrases;
pub use corner_coach_voice::{Background, CoachSpeech, CornerCoachVoice, CueClip, CuePlayback};
pub use json::{Dict, Json};
pub use knowledge_base::KnowledgeBase;
pub use l::L;
pub use language_pack_manager::{LanguagePackApi, LanguagePackManager, LanguagePackStore};
pub use localization_service::LocalizationService;
pub use offline_coaching_service::{CoachingResult, OfflineCoachingBackend, OfflineCoachingService};
pub use response_manager::{CoachResponseMeta, CoachTextRow, PackEntry, ResponseManager};
