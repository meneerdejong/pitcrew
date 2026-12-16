//! Port of `OfflineCoachingService.cs`: the coaches' reports on a session from the local database, for when the
//! server has none (not logged in, or a session not uploaded yet).
//!
//! 1. the session is measured from the local telemetry (`PostSessionAnalyzer`);
//! 2. it is written up per coach, in the app's language, with the coach's knowledge (`CoachReportFormatter`);
//! 3. with an AI provider set, the coach puts that into his own words; without one the write-up is the report.
//!
//! A report is made once per session, coach and language and kept for the run of the app (an AI call costs money).
//! Also local: the driver ratings of a session, once per session, and Carlo's setup advice and drawing of the car.
//!
//! The analyzer, the formatter, the AI chat with its tools, the rating calculator, the benchmark engine, the setup
//! advisor and the car picture are not ported yet: everything this service asks of them is the
//! [`OfflineCoachingBackend`] trait. The C# is asynchronous; here a call returns when it is done (call it off the UI
//! thread).

use super::dotnet::FmtArg;
use super::knowledge_base::KnowledgeBase;
use super::l::L;
use super::localization_service::LocalizationService;
use pitcrew_core::coaching::TrackGuides;
use std::collections::{HashMap, HashSet};
use std::path::Path;
use std::sync::{Arc, Mutex, MutexGuard, PoisonError};

/// What an AI reply with tools came to (`Ai.AiToolReply`, as far as this service looks at it).
#[derive(Debug, Clone, PartialEq, Default)]
pub struct ToolReply {
    pub text: String,
    pub failed: bool,
    /// Numbers in the reply the session's data does not back (`Unbacked.Count`).
    pub unbacked: usize,
    /// The points of Jack's plan for the next session in the reply's calls (`CoachTools.PlannedFocus(Calls).Count`).
    pub planned_focus: usize,
}

/// What the service needs of the parts of the app that are not ported yet. An error is the message of the C#
/// exception.
pub trait OfflineCoachingBackend {
    /// `SessionAnalysis`.
    type Analysis;
    /// `CommunitySetupBenchmark`.
    type CommunitySetup;
    /// `SetupAdviceResult`.
    type SetupAdvice;
    /// `CarSetupPicture`.
    type CarPicture;

    /// `PostSessionAnalyzer.AnalyzeSession`.
    fn analyze_session(&self, session_id: i64) -> Result<Self::Analysis, String>;
    fn has_data(&self, analysis: &Self::Analysis) -> bool;
    /// `analysis.ValidLaps.Count`.
    fn valid_laps(&self, analysis: &Self::Analysis) -> usize;
    fn track(&self, analysis: &Self::Analysis) -> String;
    fn car(&self, analysis: &Self::Analysis) -> String;
    /// `analysis.GameName ?? ""`.
    fn game_name(&self, analysis: &Self::Analysis) -> String;

    /// `CoachReportFormatter.FormatForPersona(persona, analysis).Summary`.
    fn format_for_persona(&self, persona: &str, analysis: &Self::Analysis, knowledge: &KnowledgeBase) -> Result<String, String>;

    /// `AiChatService.IsConfigured`.
    fn ai_configured(&self) -> bool;
    /// `AiChatService.Provider`.
    fn ai_provider(&self) -> String;
    /// `AiChatService.ChatAsync(persona, message, raceContext)`.
    fn chat(&self, persona: &str, message: &str, race_context: Option<&str>) -> Result<String, String>;
    /// The names of the tools the coach has for this session (`Tools?.For(persona, session)`); empty: none.
    fn tool_names(&self, persona: &str, session_id: i32) -> Vec<String>;
    /// `Ai.CoachTools.PlanInstruction`.
    fn plan_instruction(&self) -> String;
    /// `AiChatService.ChatWithToolsAsync` with the tools of [`tool_names`](Self::tool_names).
    fn chat_with_tools(&self, persona: &str, question: &str, session_id: i32) -> Result<ToolReply, String>;
    /// `ToolReplied`: every AI reply a report got.
    fn tool_replied(&self, _session_id: i64, _persona: &str, _reply: &ToolReply) {}
    /// `FocusPlanned`: the reply held Jack's plan for the next session, for the app to save.
    fn focus_planned(&self, _session_id: i64, _reply: &ToolReply) {}

    /// The sessions already in the rating history (`GetRatingHistory().Select(h => h.SessionId)`).
    fn rated_sessions(&self) -> Vec<i64>;
    fn session_safety_rating(&self, analysis: &Self::Analysis) -> Result<f32, String>;
    /// The XP of `CalculateSessionXp`.
    fn session_xp(&self, analysis: &Self::Analysis) -> Result<i32, String>;
    fn update_driver_ratings(&self, session_id: i64, analysis: &Self::Analysis, safety_rating: f32, xp: i32) -> Result<(), String>;
    /// `SELECT id FROM sessions WHERE id > $after ORDER BY id`.
    fn sessions_after(&self, after_session_id: i64) -> Vec<i64>;

    /// `LocalBenchmarkEngine.GetMergedBenchmarkAsync(track, car, game).CommunitySetup`.
    fn community_setup(&self, track: &str, car: &str, game: &str) -> Result<Option<Self::CommunitySetup>, String>;
    /// `LocalSetupAdvisor.Diagnose`.
    fn diagnose(&self, analysis: &Self::Analysis, community: Option<&Self::CommunitySetup>) -> Option<Self::SetupAdvice>;
    /// `CarSetupPicture.Build`; `None` when the picture has nothing in it (`!HasAnything`).
    fn car_picture(&self, analysis: &Self::Analysis, advice: Option<&Self::SetupAdvice>) -> Option<Self::CarPicture>;
}

/// Result of a coaching analysis for a single persona.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct CoachingResult {
    /// Coach persona name.
    pub persona: String,
    /// Source of the analysis: "local+{provider}", "local+{provider}+tools", "local_data_only", "none", "error".
    pub source: String,
    /// The coaching text (AI-generated or formatted data).
    pub text: String,
    /// Raw formatted data (available when using AI, for fallback display).
    pub raw_data: String,
}

struct Caches<A> {
    // per session and language: the analysis holds texts in the language it was made in
    analyses: HashMap<(i64, String), Arc<A>>,
    reports: HashMap<(i64, String, String), CoachingResult>,
}

pub struct OfflineCoachingService<B: OfflineCoachingBackend> {
    backend: B,
    knowledge_base: KnowledgeBase,
    caches: Mutex<Caches<B::Analysis>>,
    ratings_lock: Mutex<()>,
}

fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(PoisonError::into_inner)
}

fn current_language() -> String {
    LocalizationService::instance().read().unwrap_or_else(PoisonError::into_inner).current_language().to_owned()
}

impl<B: OfflineCoachingBackend> OfflineCoachingService<B> {
    /// `knowledge_base_dir`: the folder the app runs from (the C# default); `built_in_knowledge`: the knowledge the
    /// app ships.
    pub fn new(backend: B, knowledge_base_dir: &Path, built_in_knowledge: Option<&Path>) -> Self {
        let mut knowledge_base = KnowledgeBase::new();
        knowledge_base.initialize(knowledge_base_dir);
        if let Some(dir) = built_in_knowledge {
            knowledge_base.set_built_in_dir(dir);
        }
        knowledge_base.load_all();
        Self::with_knowledge(backend, knowledge_base)
    }

    pub fn with_knowledge(backend:B, knowledge_base:KnowledgeBase) -> Self {
        Self {
            backend,
            knowledge_base,
            caches: Mutex::new(Caches { analyses: HashMap::new(), reports: HashMap::new() }),
            ratings_lock: Mutex::new(()),
        }
    }

    pub fn backend(&self) -> &B {
        &self.backend
    }

    pub fn knowledge_base(&self) -> &KnowledgeBase {
        &self.knowledge_base
    }

    /// Knowledge topics loaded (0: the knowledge files were not found).
    pub fn knowledge_topics(&self) -> usize {
        self.knowledge_base.loaded_count()
    }

    /// The measured session, once per session (it reads the whole session's telemetry).
    fn analysis(&self, session_id: i64) -> Result<Arc<B::Analysis>, String> {
        let key = (session_id, current_language());
        if let Some(cached) = lock(&self.caches).analyses.get(&key) {
            return Ok(Arc::clone(cached));
        }
        let analysis = Arc::new(self.backend.analyze_session(session_id)?);
        lock(&self.caches).analyses.insert(key, Arc::clone(&analysis));
        Ok(analysis)
    }

    /// A coach's report on a session ("Jack", "Carlo", "Fred"). With `use_ai` and a provider set, in the coach's own
    /// words; else the written-up data.
    pub fn report(&self, session_id: i64, persona: &str, use_ai: bool) -> CoachingResult {
        let lang = current_language();
        let ai = use_ai && self.backend.ai_configured();
        let key = (session_id, persona.to_owned(), lang);
        if let Some(cached) = lock(&self.caches).reports.get(&key) {
            if cached.source != "local_data_only" || !ai {
                return cached.clone();
            }
        }

        let result = match self.make_report(session_id, persona, ai) {
            Ok((result, true)) => result,
            Ok((result, false)) => return result,
            Err(message) => {
                return CoachingResult {
                    persona: persona.to_owned(),
                    source: "error".to_owned(),
                    text: L::get_args("coaching.analysis_error", &[message.into()]),
                    raw_data: String::new(),
                }
            }
        };
        lock(&self.caches).reports.insert(key, result.clone());
        result
    }

    /// The report and whether it is kept.
    fn make_report(&self, session_id: i64, persona: &str, ai: bool) -> Result<(CoachingResult, bool), String> {
        let made = |source: String, text: String, raw_data: String| CoachingResult {
            persona: persona.to_owned(),
            source,
            text,
            raw_data,
        };
        let analysis = self.analysis(session_id)?;
        if !self.backend.has_data(&analysis) {
            return Ok((made("none".to_owned(), L::get("coaching.no_telemetry_data"), String::new()), false));
        }

        let summary = self.backend.format_for_persona(persona, &analysis, &self.knowledge_base)?;
        let prompt = || L::get_args("coaching.analyze_session_prompt", &[FmtArg::from(summary.as_str())]);
        let tools = if ai { self.backend.tool_names(persona, session_id as i32) } else { Vec::new() };
        if ai && !tools.is_empty() {
            // The coach starts from PitCrew's own write-up and looks deeper where it helps, on this session.
            // Jack ends his debrief with a plan for next time (plan_next_session)
            let mut question = prompt();
            if tools.iter().any(|t| t == "plan_next_session") {
                question.push_str("\n\n");
                question.push_str(&self.backend.plan_instruction());
            }
            let reply = self.backend.chat_with_tools(persona, &question, session_id as i32)?;
            self.backend.tool_replied(session_id, persona, &reply);
            let result =
                made(format!("local+{}+tools", self.backend.ai_provider()), reply.text.clone(), summary.clone());
            // Nothing left after the number guard: PitCrew's own write-up, which holds only measured numbers
            if reply.failed && reply.unbacked > 0 {
                return Ok((made("local_data_only".to_owned(), summary.clone(), summary), false));
            }
            // A provider that failed (no credit, offline) may work on the next try: not kept
            if reply.failed {
                return Ok((result, false));
            }
            if reply.planned_focus > 0 {
                self.backend.focus_planned(session_id, &reply);
            }
            Ok((result, true))
        } else if ai {
            // The data is in the message. The track guide is Jack's knowledge: only he gets it.
            let context = if persona.eq_ignore_ascii_case("jack") {
                TrackGuides::context_for(&self.backend.track(&analysis), "")
            } else {
                None
            };
            let text = self.backend.chat(persona, &prompt(), context.as_deref())?;
            Ok((made(format!("local+{}", self.backend.ai_provider()), text, summary), true))
        } else {
            Ok((made("local_data_only".to_owned(), summary.clone(), summary), true))
        }
    }

    /// Where the reports come from now, for a line under them.
    pub fn analysis_mode(&self) -> String {
        if self.backend.ai_configured() {
            L::get_args("coaching.mode_local", &[self.backend.ai_provider().into()])
        } else {
            L::get("coaching.mode_data_only")
        }
    }

    /// The session in the local driver ratings (safety rating and XP), once: a session already in the rating history
    /// is left alone. False when it was counted before or has no data.
    pub fn record_session_ratings(&self, session_id: i64) -> bool {
        // One at a time: the session that ends while the catch-up below runs must not be counted by both
        let _one = lock(&self.ratings_lock);
        let mut counted: HashSet<i64> = self.backend.rated_sessions().into_iter().collect();
        self.record(session_id, &mut counted)
    }

    fn record(&self, session_id: i64, counted: &mut HashSet<i64>) -> bool {
        if counted.contains(&session_id) {
            return false;
        }
        let done = (|| -> Result<bool, String> {
            let analysis = Arc::new(self.backend.analyze_session(session_id)?);
            lock(&self.caches).analyses.insert((session_id, current_language()), Arc::clone(&analysis));
            if !self.backend.has_data(&analysis) || self.backend.valid_laps(&analysis) == 0 {
                return Ok(false);
            }
            let safety_rating = self.backend.session_safety_rating(&analysis)?;
            let xp = self.backend.session_xp(&analysis)?;
            self.backend.update_driver_ratings(session_id, &analysis, safety_rating, xp)?;
            Ok(true)
        })();
        match done {
            Ok(true) => {
                counted.insert(session_id);
                true
            }
            _ => false,
        }
    }

    /// The sessions driven before the local ratings were kept, in the order driven, after `after_session_id`, the
    /// session being recorded left out. Returns how many were counted and the last session looked at, to start after
    /// it next time.
    pub fn catch_up_ratings(&self, after_session_id: i64, current_session_id: i64, cancelled: &dyn Fn() -> bool) -> (i32, i64) {
        let ids = self.backend.sessions_after(after_session_id);
        let mut counted = 0;
        let mut last = after_session_id;
        for id in ids {
            // the one being driven: not yet, nor after it
            if cancelled() || id == current_session_id {
                break;
            }
            {
                let _one = lock(&self.ratings_lock);
                let mut rated: HashSet<i64> = self.backend.rated_sessions().into_iter().collect();
                if self.record(id, &mut rated) {
                    counted += 1;
                }
            }
            last = id;
            // Analyses drop from the cache: hundreds of sessions are not kept in memory
            lock(&self.caches).analyses.retain(|key, _| key.0 != id);
        }
        (counted, last)
    }

    /// Carlo's setup advice for a session from the local data, measured against the community's setups for this
    /// track and car when there are any. An error: the session could not be measured.
    pub fn setup_advice(&self, session_id: i64) -> Result<Option<B::SetupAdvice>, String> {
        let analysis = self.analysis(session_id)?;
        if !self.backend.has_data(&analysis) {
            return Ok(None);
        }
        let (track, car) = (self.backend.track(&analysis), self.backend.car(&analysis));
        let community = if !track.is_empty() && !car.is_empty() {
            self.backend.community_setup(&track, &car, &self.backend.game_name(&analysis)).unwrap_or(None)
        } else {
            None
        };
        Ok(self.backend.diagnose(&analysis, community.as_ref()))
    }

    /// Carlo's drawing of the car for a session (`None` when the session holds no data or nothing to draw).
    pub fn car_picture(&self, session_id: i64) -> Result<Option<B::CarPicture>, String> {
        let analysis = self.analysis(session_id)?;
        if !self.backend.has_data(&analysis) {
            return Ok(None);
        }
        let advice = self.setup_advice(session_id)?;
        Ok(self.backend.car_picture(&analysis, advice.as_ref()))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::phrases::localization_service::test_guard;
    use std::cell::{Cell, RefCell};

    #[derive(Default)]
    struct Fake {
        ai: bool,
        tools: Vec<String>,
        reply: ToolReply,
        analysed: Cell<i32>,
        chats: RefCell<Vec<String>>,
        rated: RefCell<Vec<i64>>,
        planned: Cell<i32>,
    }

    impl OfflineCoachingBackend for Fake {
        type Analysis = i64;
        type CommunitySetup = ();
        type SetupAdvice = String;
        type CarPicture = String;

        fn analyze_session(&self, session_id: i64) -> Result<i64, String> {
            self.analysed.set(self.analysed.get() + 1);
            if session_id == 99 { Err("broken".to_owned()) } else { Ok(session_id) }
        }
        fn has_data(&self, a: &i64) -> bool {
            *a > 0
        }
        fn valid_laps(&self, a: &i64) -> usize {
            if *a == 5 { 0 } else { 3 }
        }
        fn track(&self, _: &i64) -> String {
            "Nowhere".to_owned()
        }
        fn car(&self, _: &i64) -> String {
            "Car".to_owned()
        }
        fn game_name(&self, _: &i64) -> String {
            String::new()
        }
        fn format_for_persona(&self, persona: &str, a: &i64, _: &KnowledgeBase) -> Result<String, String> {
            Ok(format!("{persona} on {a}"))
        }
        fn ai_configured(&self) -> bool {
            self.ai
        }
        fn ai_provider(&self) -> String {
            "prov".to_owned()
        }
        fn chat(&self, persona: &str, message: &str, _: Option<&str>) -> Result<String, String> {
            self.chats.borrow_mut().push(message.to_owned());
            Ok(format!("{persona} says"))
        }
        fn tool_names(&self, _: &str, _: i32) -> Vec<String> {
            self.tools.clone()
        }
        fn plan_instruction(&self) -> String {
            "PLAN".to_owned()
        }
        fn chat_with_tools(&self, _: &str, question: &str, _: i32) -> Result<ToolReply, String> {
            self.chats.borrow_mut().push(question.to_owned());
            Ok(self.reply.clone())
        }
        fn focus_planned(&self, _: i64, _: &ToolReply) {
            self.planned.set(self.planned.get() + 1);
        }
        fn rated_sessions(&self) -> Vec<i64> {
            self.rated.borrow().clone()
        }
        fn session_safety_rating(&self, _: &i64) -> Result<f32, String> {
            Ok(2.5)
        }
        fn session_xp(&self, _: &i64) -> Result<i32, String> {
            Ok(10)
        }
        fn update_driver_ratings(&self, session_id: i64, _: &i64, _: f32, _: i32) -> Result<(), String> {
            self.rated.borrow_mut().push(session_id);
            Ok(())
        }
        fn sessions_after(&self, after: i64) -> Vec<i64> {
            (after + 1..=8).collect()
        }
        fn community_setup(&self, _: &str, _: &str, _: &str) -> Result<Option<()>, String> {
            Err("offline".to_owned())
        }
        fn diagnose(&self, a: &i64, community: Option<&()>) -> Option<String> {
            Some(format!("advice {a} {}", community.is_some()))
        }
        fn car_picture(&self, _: &i64, advice: Option<&String>) -> Option<String> {
            advice.map(|a| format!("picture of {a}"))
        }
    }

    fn service(fake: Fake) -> OfflineCoachingService<Fake> {
        OfflineCoachingService::new(fake, Path::new("no-such-folder"), None)
    }

    #[test]
    fn a_report_without_ai_is_the_write_up_and_is_made_once() {
        let _guard = test_guard();
        let s = service(Fake::default());
        let first = s.report(3, "Jack", true);
        assert_eq!((first.source.as_str(), first.text.as_str(), first.raw_data.as_str()), ("local_data_only", "Jack on 3", "Jack on 3"));
        assert_eq!(s.report(3, "Jack", true), first);
        assert_eq!(s.report(3, "Carlo", false).text, "Carlo on 3");
        assert_eq!(s.backend().analysed.get(), 1);
        assert_eq!(s.report(0, "Jack", true).source, "none");
        let broken = s.report(99, "Jack", true);
        assert_eq!(broken.source, "error");
        assert_eq!(broken.text, L::get_args("coaching.analysis_error", &["broken".into()]));
        assert_eq!(s.analysis_mode(), L::get("coaching.mode_data_only"));
        assert_eq!(s.setup_advice(3).unwrap().as_deref(), Some("advice 3 false"));
        assert_eq!(s.car_picture(3).unwrap().as_deref(), Some("picture of advice 3 false"));
        assert_eq!(s.car_picture(0).unwrap(), None);
        assert_eq!(s.knowledge_topics(), 0);
    }

    #[test]
    fn with_a_provider_the_coach_words_it_and_a_failed_reply_is_not_kept() {
        let _guard = test_guard();
        let s = service(Fake { ai: true, ..Fake::default() });
        let report = s.report(3, "Jack", true);
        assert_eq!((report.source.as_str(), report.text.as_str(), report.raw_data.as_str()), ("local+prov", "Jack says", "Jack on 3"));
        assert_eq!(s.backend().chats.borrow()[0], L::get_args("coaching.analyze_session_prompt", &["Jack on 3".into()]));
        assert_eq!(s.analysis_mode(), L::get_args("coaching.mode_local", &["prov".into()]));
        // The write-up of a call without AI is replaced once AI is asked for
        assert_eq!(s.report(4, "Jack", false).source, "local_data_only");
        assert_eq!(s.report(4, "Jack", true).source, "local+prov");

        let tools = vec!["compare_laps".to_owned(), "plan_next_session".to_owned()];
        let good = ToolReply { text: "deep".to_owned(), failed: false, unbacked: 0, planned_focus: 2 };
        let s = service(Fake { ai: true, tools: tools.clone(), reply: good, ..Fake::default() });
        let report = s.report(3, "Jack", true);
        assert_eq!((report.source.as_str(), report.text.as_str()), ("local+prov+tools", "deep"));
        assert!(s.backend().chats.borrow()[0].ends_with("\n\nPLAN"));
        assert_eq!(s.backend().planned.get(), 1);
        s.report(3, "Jack", true);
        assert_eq!(s.backend().chats.borrow().len(), 1);

        let guarded = ToolReply { text: String::new(), failed: true, unbacked: 2, planned_focus: 0 };
        let s = service(Fake { ai: true, tools: tools.clone(), reply: guarded, ..Fake::default() });
        assert_eq!(s.report(3, "Jack", true).source, "local_data_only");
        s.report(3, "Jack", true);
        assert_eq!(s.backend().chats.borrow().len(), 2);

        let failed = ToolReply { text: "no credit".to_owned(), failed: true, unbacked: 0, planned_focus: 0 };
        let s = service(Fake { ai: true, tools, reply: failed, ..Fake::default() });
        assert_eq!(s.report(3, "Jack", true).source, "local+prov+tools");
        s.report(3, "Jack", true);
        assert_eq!(s.backend().chats.borrow().len(), 2);
    }

    #[test]
    fn a_session_counts_once_in_the_ratings() {
        let _guard = test_guard();
        let s = service(Fake::default());
        assert!(s.record_session_ratings(3));
        assert!(!s.record_session_ratings(3));
        assert!(!s.record_session_ratings(0) && !s.record_session_ratings(5) && !s.record_session_ratings(99));
        // 4, (5 has no laps), 6; 7 is being driven
        assert_eq!(s.catch_up_ratings(3, 7, &|| false), (2, 6));
        assert_eq!(*s.backend().rated.borrow(), [3, 4, 6]);
        assert_eq!(s.catch_up_ratings(0, 7, &|| true), (0, 0));
    }
}
