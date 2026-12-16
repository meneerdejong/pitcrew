//! Profile-scoped coach reports and Jack's next-session plan.
use pitcrew_services::{
    ai::{AiChatService, AiToolReply, CoachTools},
    analysis::{
        car_setup_picture::CarSetupPicture,
        coach_report_formatter::CoachReportFormatter,
        local_benchmark_engine::{CommunitySetupBenchmark, LocalBenchmarkEngine},
        local_rating_calculator::LocalRatingCalculator,
        local_setup_advisor::{LocalSetupAdvisor, SetupAdviceResult},
        post_session_analyzer::{PostSessionAnalyzer, SessionAnalysis},
    },
    api::PitCrewApiClient,
    joins::{analysis_users::StoreAnalysis, texts::AppTexts},
    logging::AppLog,
    phrases::{
        knowledge_base::KnowledgeBase,
        offline_coaching_service::{OfflineCoachingBackend, OfflineCoachingService, ToolReply},
        L,
    },
    race::RaceDataSummarizer,
    storage::LocalTelemetryStore,
};
use std::{
    path::Path,
    rc::Rc,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc,
    },
};
pub struct Backend {
    store: Arc<LocalTelemetryStore>,
    ai: Arc<AiChatService>,
    api: Arc<PitCrewApiClient>,
    cancel: Arc<AtomicBool>,
    tools: CoachTools,
}
pub fn tools(store: &Arc<LocalTelemetryStore>) -> CoachTools {
    let analysis = Arc::new(StoreAnalysis::new(store.clone()));
    CoachTools::new(
        store.clone(),
        None,
        analysis.clone(),
        analysis,
        Arc::new(AppTexts),
        None,
    )
}
pub fn service(
    store: Arc<LocalTelemetryStore>,
    ai: Arc<AiChatService>,
    api: Arc<PitCrewApiClient>,
    cancel: Arc<AtomicBool>,
) -> OfflineCoachingService<Backend> {
    let tools = tools(&store);
    let mut knowledge = KnowledgeBase::new();
    if let Some(path) = std::env::current_exe()
        .ok()
        .as_deref()
        .and_then(Path::parent)
    {
        knowledge.initialize(path);
    }
    knowledge.load_with_bundled();
    OfflineCoachingService::with_knowledge(
        Backend {
            store,
            ai,
            api,
            cancel,
            tools,
        },
        knowledge,
    )
}
fn save_plan(store: &LocalTelemetryStore, reply: &AiToolReply, cancel: &AtomicBool) -> usize {
    if reply.failed || cancel.load(Ordering::Acquire) {
        return 0;
    }
    let plan = CoachTools::planned_focus(&reply.calls);
    if plan.is_empty() {
        return 0;
    }
    if let Some(reason) = store.save_coach_focus_plan(&plan) {
        AppLog::sync().append(&format!("FocusPlan: {reason}\n"));
        return 0;
    }
    plan.len()
}
pub fn direct(
    store: &Arc<LocalTelemetryStore>,
    ai: &AiChatService,
    track: Option<&str>,
    lang: &str,
    profile: Option<&str>,
    cancel: &AtomicBool,
) -> Result<String, String> {
    if store.total_records() == 0 {
        return Err(L::get("ui.ai.no_data_analyze"));
    }
    let tools = tools(store);
    let summary = RaceDataSummarizer::new(store.clone(), Rc::new(AppTexts));
    let (session, context) = match track {
        Some(track) => {
            let id = tools.latest_session_on(track)?;
            if id <= 0 {
                return Err(L::get("ui.ai.no_data_analyze"));
            }
            (id, summary.get_driver_summary_for_track(track))
        }
        None => (0, summary.get_driver_summary()),
    };
    let question = format!(
        "{}\n\n{}",
        L::get_args("chat.analyze_data_prompt", &[context.as_str().into()]),
        CoachTools::PLAN_INSTRUCTION
    );
    let reply = ai
        .chat_with_tools(
            "Jack",
            &question,
            &tools.tools_for("Jack", session),
            1024,
            Some(lang),
            profile,
            true,
            Some(cancel),
            true,
        )
        .map_err(|why| format!("{why:?}"))?;
    if reply.failed {
        return Err(reply.text);
    }
    save_plan(store, &reply, cancel);
    Ok(reply.text)
}
impl OfflineCoachingBackend for Backend {
    type Analysis = SessionAnalysis;
    type CommunitySetup = CommunitySetupBenchmark;
    type SetupAdvice = SetupAdviceResult;
    type CarPicture = CarSetupPicture;
    fn analyze_session(&self, id: i64) -> Result<SessionAnalysis, String> {
        PostSessionAnalyzer::new(&self.store, &AppTexts)
            .analyze_session(id)
            .map_err(|e| e.to_string())
    }
    fn has_data(&self, a: &SessionAnalysis) -> bool {
        a.has_data
    }
    fn valid_laps(&self, a: &SessionAnalysis) -> usize {
        a.valid_laps.len()
    }
    fn track(&self, a: &SessionAnalysis) -> String {
        a.track.clone()
    }
    fn car(&self, a: &SessionAnalysis) -> String {
        a.car.clone()
    }
    fn game_name(&self, a: &SessionAnalysis) -> String {
        a.game_name.clone()
    }
    fn format_for_persona(
        &self,
        p: &str,
        a: &SessionAnalysis,
        k: &KnowledgeBase,
    ) -> Result<String, String> {
        Ok(CoachReportFormatter::new(&AppTexts, Some(k))
            .format_for_persona(p, a)
            .summary)
    }
    fn ai_configured(&self) -> bool {
        self.ai.is_configured() && !self.cancel.load(Ordering::Acquire)
    }
    fn ai_provider(&self) -> String {
        self.ai.provider()
    }
    fn chat(&self, p: &str, m: &str, context: Option<&str>) -> Result<String, String> {
        Ok(self.ai.chat(p, m, context, Some(&L::lang())))
    }
    fn tool_names(&self, p: &str, id: i32) -> Vec<String> {
        self.tools
            .tools_for(p, id)
            .tools
            .into_iter()
            .map(|t| t.name)
            .collect()
    }
    fn plan_instruction(&self) -> String {
        CoachTools::PLAN_INSTRUCTION.to_owned()
    }
    fn chat_with_tools(&self, p: &str, q: &str, id: i32) -> Result<ToolReply, String> {
        let r = self
            .ai
            .chat_with_tools(
                p,
                q,
                &self.tools.tools_for(p, id),
                1024,
                Some(&L::lang()),
                None,
                true,
                Some(&self.cancel),
                false,
            )
            .map_err(|e| format!("{e:?}"))?;
        let planned = save_plan(&self.store, &r, &self.cancel);
        Ok(ToolReply {
            text: r.text,
            failed: r.failed,
            unbacked: r.unbacked.len(),
            planned_focus: planned,
        })
    }
    fn rated_sessions(&self) -> Vec<i64> {
        LocalRatingCalculator::new(&self.store, &AppTexts)
            .get_rating_history()
            .into_iter()
            .map(|h| h.session_id)
            .collect()
    }
    fn session_safety_rating(&self, a: &SessionAnalysis) -> Result<f32, String> {
        Ok(LocalRatingCalculator::new(&self.store, &AppTexts).calculate_session_safety_rating(a))
    }
    fn session_xp(&self, a: &SessionAnalysis) -> Result<i32, String> {
        LocalRatingCalculator::new(&self.store, &AppTexts)
            .calculate_session_xp(a)
            .map(|(xp, _)| xp)
            .map_err(|e| e.to_string())
    }
    fn update_driver_ratings(
        &self,
        id: i64,
        a: &SessionAnalysis,
        sr: f32,
        xp: i32,
    ) -> Result<(), String> {
        LocalRatingCalculator::new(&self.store, &AppTexts)
            .record_finished_session(id, a, sr, xp)
            .map_err(|e| e.to_string())
    }
    fn sessions_after(&self, id: i64) -> Vec<i64> {
        let mut records: Vec<_> = self
            .store
            .get_all_sessions()
            .unwrap_or_default()
            .into_iter()
            .map(|s| i64::from(s.id))
            .filter(|n| *n > id)
            .collect();
        records.sort_unstable();
        records
    }
    fn community_setup(
        &self,
        track: &str,
        car: &str,
        game: &str,
    ) -> Result<Option<CommunitySetupBenchmark>, String> {
        Ok(LocalBenchmarkEngine::new(&self.store, Some(&self.api))
            .get_merged_benchmark(track, car, game)
            .community_setup)
    }
    fn diagnose(
        &self,
        a: &SessionAnalysis,
        c: Option<&CommunitySetupBenchmark>,
    ) -> Option<SetupAdviceResult> {
        Some(LocalSetupAdvisor::new(&AppTexts).diagnose(a, c))
    }
    fn car_picture(
        &self,
        a: &SessionAnalysis,
        advice: Option<&SetupAdviceResult>,
    ) -> Option<CarSetupPicture> {
        let p = CarSetupPicture::build(a, advice);
        p.has_anything().then_some(p)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::profile_sync::test_server::TestServer;
    use pitcrew_services::{ai::AiToolCall, storage::telemetry_models::TelemetryRecord};
    use serde_json::json;
    fn record(db: &LocalTelemetryStore, track: &str) -> i32 {
        let id = db
            .start_session(
                track,
                "Fixture GT3",
                "Race",
                Some("GP"),
                Some("GT3"),
                1000.,
                Some("AMS2"),
                None,
                None,
                None,
                None,
            )
            .unwrap();
        db.save_telemetry(&TelemetryRecord::default()).unwrap();
        db.save_lap_time(1, 63., None, None, None, true).unwrap();
        db.end_session().unwrap();
        id
    }
    fn answer(server: &TestServer, line: &str) {
        server.push(
            200,
            &json!({"done":true,"message":{"role":"assistant","content":line}}).to_string(),
        );
    }
    #[test]
    fn selected_track_supplies_the_right_tool_session_and_finished_reports_are_cached() {
        let folder = tempfile::tempdir().unwrap();
        let db = Arc::new(LocalTelemetryStore::new());
        assert!(db.initialize(folder.path().to_str()));
        let id = record(&db, "Earlier Fixture");
        record(&db, "Latest Fixture");
        let server = TestServer::start();
        let ai = Arc::new(AiChatService::new());
        ai.configure("ollama", None, Some(&server.url()), Some("coach"), None);
        let cancel = Arc::new(AtomicBool::new(false));
        for (track, expected) in [
            (Some("Earlier Fixture"), "Earlier Fixture"),
            (None, "Latest Fixture"),
        ] {
            server.push(200,&json!({"done":true,"message":{"role":"assistant","content":"","tool_calls":[{"function":{"name":"session_overview","arguments":{}}}]}}).to_string());
            answer(&server, "Keep your braking smooth.");
            let profile = track.map(|_| "distinctive driving profile");
            let text = direct(&db, &ai, track, "en", profile, &cancel).unwrap();
            assert_eq!(text, "Keep your braking smooth.");
            let reqs = server.take();
            assert_eq!(reqs.len(), 2);
            let final_request: serde_json::Value = serde_json::from_slice(&reqs[1].body).unwrap();
            let system = &final_request["messages"][0];
            assert_eq!(system["role"], "system");
            assert_eq!(system.to_string().contains("distinctive driving profile"), profile.is_some());
            let from_tool = final_request["messages"]
                .as_array()
                .unwrap()
                .iter()
                .filter(|m| m["role"] == "tool")
                .last()
                .unwrap();
            assert!(from_tool.to_string().contains(expected), "{from_tool}");
        }
        let reports = service(db, ai, Arc::new(PitCrewApiClient::new()), cancel);
        assert!(reports.knowledge_topics() >= 4);
        let measured = reports.report(id.into(), "Carlo", false);
        assert_eq!(measured.source, "local_data_only");
        assert_eq!(server.take().len(), 0);
        answer(&server, "Keep the tyres working evenly.");
        let generated = reports.report(id.into(), "Carlo", true);
        assert_eq!(generated.source, "local+ollama+tools");
        assert_eq!(generated.text, "Keep the tyres working evenly.");
        assert_eq!(reports.report(id.into(), "Carlo", true), generated);
        assert_eq!(server.take().len(), 1);
    }
    #[test]
    fn only_a_successful_plan_enters_jacks_next_session_for_that_car() {
        let folder = tempfile::tempdir().unwrap();
        let db = LocalTelemetryStore::new();
        assert!(db.initialize(folder.path().to_str()));
        let first = record(&db, "Plan fixture");
        let mut reply=AiToolReply::new("Take care at the apex.".into(),vec![AiToolCall{name:"plan_next_session".into(),arguments:"{}".into(),result:json!({"planned":{"session_id":first,"corner":3,"aspect":"brake_point","why":"Ease off earlier."}}).to_string(),milliseconds:0,failed:false}],1,false);
        let cancel = AtomicBool::new(true);
        assert_eq!(save_plan(&db, &reply, &cancel), 0);
        cancel.store(false, Ordering::Release);
        reply.failed = true;
        assert_eq!(save_plan(&db, &reply, &cancel), 0);
        reply.failed = false;
        assert_eq!(save_plan(&db, &reply, &cancel), 1);
        let plan = db
            .get_coach_focus_plan("AMS2", "Plan fixture", "GP", "Fixture GT3", first + 1)
            .unwrap();
        assert_eq!(plan.points[0].corner, 3);
        assert_eq!(plan.points[0].aspect, "brake_point");
        assert_eq!(
            db.get_coach_focus_turn("AMS2", "Plan fixture", "GP", "Fixture GT3", first + 1),
            Some(3)
        );
        record(&db, "Plan fixture");
        assert_eq!(save_plan(&db, &reply, &cancel), 0);
    }
}
