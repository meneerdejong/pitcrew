//! The app's texts for the modules that took them through a stand-in: the localization (`phrases::L` over the one
//! `LocalizationService`), the coach lines (`ResponseManager`), the research (`KnowledgeBase`) and the sync log.
//!
//! [`AppTexts`] is what the C# reaches through its statics (`L.Get`, `LocalizationService.Instance`, `AppLog.Sync`);
//! it holds nothing itself. [`CommentaryPhrases`] adds the response manager Fred's lines come from.

use std::sync::Arc;
use std::time::{SystemTime, UNIX_EPOCH};

use crate::ai::host::AiHost;
use crate::ai::text::local_seconds;
use crate::analysis::stand_ins::{KnowledgeSource, Texts};
use crate::analysis::text::TextArg;
use crate::api::ApiHost;
use crate::commentary::stand_ins::{PhraseBook, PhraseValue};
use crate::logging::AppLog;
use crate::phrases::dotnet::{f32_to_string, FmtArg};
use crate::phrases::{CornerCoachPhrases, KnowledgeBase, LocalizationService, ResponseManager, L};
use crate::race::stand_ins::Localizer;

/// The localization and the logs of the running app.
#[derive(Debug, Clone, Copy, Default)]
pub struct AppTexts;

impl AppTexts {
    /// The text of a key, or `None` when no language file has it (`L.Get` gives the key back then): the callers
    /// with English texts of their own built in use those.
    fn known(key: &str, text: String) -> Option<String> {
        (text != key).then_some(text)
    }

    /// `AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] {message}" + Environment.NewLine)`.
    fn sync_line(line: &str) {
        let now = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0.0, |d| d.as_secs_f64());
        let millis = (local_seconds(now) * 1000.0).floor().rem_euclid(86_400_000.0) as u64;
        let (h, m, s, ms) = (millis / 3_600_000, millis / 60_000 % 60, millis / 1000 % 60, millis % 1000);
        let end = if cfg!(windows) { "\r\n" } else { "\n" };
        AppLog::sync().append(&format!("[{h:02}:{m:02}:{s:02}.{ms:03}] {line}{end}"));
    }
}

fn text_args(args: &[&str]) -> Vec<FmtArg> {
    args.iter().map(|a| FmtArg::Str((*a).to_string())).collect()
}

// ── analysis ────────────────────────────────────────────────────────────────

impl Texts for AppTexts {
    fn get(&self, key: &str) -> String {
        L::get(key)
    }

    fn format(&self, key: &str, args: &[TextArg]) -> String {
        let args: Vec<FmtArg> = args
            .iter()
            .map(|a| match a {
                TextArg::Text(text) => FmtArg::Str(text.clone()),
                TextArg::Int(n) => FmtArg::Int(*n),
            })
            .collect();
        L::get_args(key, &args)
    }
}

impl KnowledgeSource for KnowledgeBase {
    fn multi_topic_context(&self, persona: &str, topics: &[String]) -> String {
        self.get_multi_topic_context(persona, topics.iter().map(String::as_str))
    }
}

// ── race ────────────────────────────────────────────────────────────────────

impl Localizer for AppTexts {
    fn get(&self, key: &str, args: &[String]) -> String {
        let args: Vec<FmtArg> = args.iter().map(|a| FmtArg::Str(a.clone())).collect();
        L::get_args(key, &args)
    }
}

// ── api ─────────────────────────────────────────────────────────────────────

impl ApiHost for AppTexts {
    fn text(&self, key: &str, args: &[&str]) -> Option<String> {
        Self::known(key, L::get(key)).map(|_| L::get_args(key, &text_args(args)))
    }

    fn language(&self) -> String {
        L::lang()
    }

    fn sync_log(&self, line: &str) {
        Self::sync_line(line);
    }
}

// ── ai ──────────────────────────────────────────────────────────────────────

impl AiHost for AppTexts {
    fn text(&self, key: &str) -> Option<String> {
        Self::known(key, L::get(key))
    }

    fn text_in(&self, lang: &str, key: &str) -> Option<String> {
        let service = LocalizationService::instance().read().unwrap_or_else(std::sync::PoisonError::into_inner);
        Self::known(key, service.get_in(lang, key))
    }

    fn language(&self) -> String {
        L::lang()
    }

    fn sync_log(&self, line: &str) {
        Self::sync_line(line);
    }
}

// ── commentary ──────────────────────────────────────────────────────────────

/// Fred's lines and words: `ResponseManager`, `L` and `CornerCoachPhrases` as the commentary asks for them.
#[derive(Clone)]
pub struct CommentaryPhrases {
    pub responses: Arc<ResponseManager>,
}

impl CommentaryPhrases {
    pub fn new(responses: Arc<ResponseManager>) -> Self {
        Self { responses }
    }
}

impl PhraseBook for CommentaryPhrases {
    fn current_language(&self) -> String {
        self.responses.current_language()
    }

    fn random_response(&self, persona: &str, trigger: &str) -> String {
        self.responses.get_random_response(persona, trigger)
    }

    fn forget_last_choice(&self) {
        self.responses.forget_last_choice();
    }

    fn text(&self, key: &str, args: &[PhraseValue]) -> String {
        let args: Vec<FmtArg> = args
            .iter()
            .map(|a| match a {
                PhraseValue::Text(text) => FmtArg::Str(text.clone()),
                PhraseValue::Int(n) => FmtArg::Int(i64::from(*n)),
            })
            .collect();
        L::get_args(key, &args)
    }

    fn agree(&self, text: &str) -> String {
        L::agree(text)
    }

    fn seconds_text(&self, seconds: f32) -> String {
        CornerCoachPhrases::seconds_text(seconds)
    }

    fn lap_time_text(&self, seconds: f32) -> String {
        CornerCoachPhrases::lap_time_text(seconds)
    }

    fn whole_number(&self, value: f32) -> String {
        f32_to_string(value, "0", L::culture()).unwrap_or_default()
    }
}

#[cfg(test)]
mod tests {
    use pitcrew_core::championship::DotNetRandom;

    use super::*;
    use crate::ai::host as ai_host;
    use crate::analysis::stand_ins::current_coach;
    use crate::analysis::text::args;
    use crate::api::host as api_host;
    use crate::phrases::localization_service::test_guard;
    use crate::phrases::tests::{knowledge_dir, responses_file};

    #[test]
    fn every_module_reads_the_same_language_files() {
        let _guard = test_guard();
        let texts = AppTexts;

        // English, then Dutch: the text of the app's own files, filled in by the phrases' string.Format
        assert_eq!(Texts::get(&texts, "ui.session_delete.done"), "Session deleted.");
        assert_eq!(Localizer::get(&texts, "race.session_type", &["Race".to_string()]), "  Session type: Race");
        assert_eq!(api_host::text(&texts, "ui.session_delete.server_failed", &["503"]), "The server could not delete the session (503). Nothing has been deleted; try again later.");
        assert_eq!(ai_host::text_with(&texts, "chat.unknown_persona", &["Max"]), "⚠ Unknown persona: Max");
        assert_eq!(AiHost::language(&texts), "en");

        LocalizationService::set_app_language("nl");
        assert_eq!(Texts::get(&texts, "ui.session_delete.done"), "Sessie verwijderd.");
        assert_eq!(Localizer::get(&texts, "race.session_type", &["Race".to_string()]), "  Sessie type: Race");
        assert_eq!(
            Texts::format(&texts, "setup.aero.consider_lower_rear_wing_detail", args!["287", 9]),
            "Je haalt 287 km/h met relatief hoge achtervleugel (9). Op circuits met lange rechte stukken kan een lagere vleugel topsnelheid geven."
        );
        assert_eq!(api_host::text(&texts, "ui.session_delete.done", &[]), "Sessie verwijderd.");
        assert_eq!(ai_host::text_with(&texts, "chat.unknown_persona", &["Max"]), "⚠ Onbekend personage: Max");
        assert_eq!(ApiHost::language(&texts), "nl");
        // Another language than the interface's, and a key no file has: the caller's own English, else the key
        assert_eq!(ai_host::text_in(&texts, "en", "chat.unknown_persona"), "⚠ Unknown persona: {0}");
        assert_eq!(AiHost::text(&texts, "no.such.key"), None);
        assert_eq!(ai_host::text(&texts, "no.such.key"), "no.such.key");
        assert_eq!(api_host::text(&texts, "no.such.key", &[]), "no.such.key");
        LocalizationService::set_app_language("en");
    }

    #[test]
    fn freds_lines_come_from_the_real_response_manager() {
        let _guard = test_guard();
        let responses = Arc::new(ResponseManager::from_file(&responses_file(), DotNetRandom::new(1)));
        let book = CommentaryPhrases::new(Arc::clone(&responses));
        assert_eq!(book.current_language(), responses.current_language());

        let line = book.random_response("Fred", "flag_red");
        assert!(!line.is_empty(), "the app's coaching_responses.json has Fred's red flag");
        book.forget_last_choice();
        assert_eq!(book.random_response("Fred", "no_such_trigger"), "");

        assert_eq!(book.seconds_text(1.4), CornerCoachPhrases::seconds_text(1.4));
        assert_eq!(book.lap_time_text(102.3), CornerCoachPhrases::lap_time_text(102.3));
        assert!(book.lap_time_text(102.3).contains("42"), "{}", book.lap_time_text(102.3));
        assert_eq!(book.whole_number(27.6), "28");
        assert_eq!(book.whole_number(1234.0), "1234");
        assert_eq!(book.text("race.session_type", &[PhraseValue::Int(3)]), "  Session type: 3");
        assert_eq!(book.agree("5 laps"), "5 laps");
    }

    #[test]
    fn the_research_comes_from_the_real_knowledge_base() {
        let _guard = test_guard();
        let mut kb = KnowledgeBase::new();
        kb.initialize(std::path::Path::new("no-such-folder"));
        kb.set_built_in_dir(&knowledge_dir());
        assert!(kb.load_all() > 0);
        let topic = kb.get_topic_names("jack").into_iter().next().or_else(|| kb.get_topic_names("Jack").into_iter().next());
        let persona = if kb.get_topic_names("jack").is_empty() { "Jack" } else { "jack" };
        let topic = topic.expect("Jack has research");
        let context = KnowledgeSource::multi_topic_context(&kb, persona, std::slice::from_ref(&topic));
        assert_eq!(context, kb.get_multi_topic_context(persona, [topic.as_str()]));
        assert!(!context.is_empty());
        assert_eq!(KnowledgeSource::multi_topic_context(&kb, persona, &["no such topic".to_string()]), "");

        // Max's lines are Jack's: the analysis asks the response manager itself
        assert_eq!(current_coach("Max"), ResponseManager::current_coach("Max"));
        assert_eq!((current_coach("Max"), current_coach("Ed"), current_coach("Carlo")), ("Jack", "Fred", "Carlo"));
    }
}
