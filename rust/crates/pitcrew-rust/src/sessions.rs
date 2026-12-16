//! Session selection, lap times and the offline reports from the same store as the recorder. The track-and-car bar under
//! the dashboard tabs chooses the session Jack, Carlo and Fred show (C# SelectDashboardSession); the Overview lists the
//! recent sessions and opens one on Jack's tab.
pub(crate) mod overview;
pub(crate) mod jack;
mod jack_zones;
pub(crate) mod selection;
pub(crate) mod style;
pub(crate) mod track_name;
mod debrief;
mod fred;
use eframe::egui;
use pitcrew_services::analysis::post_session_analyzer::PostSessionAnalyzer;
use pitcrew_services::analysis::car_setup_picture::CarSetupPicture;
use pitcrew_services::joins::texts::AppTexts;
use pitcrew_services::phrases::L;
use pitcrew_services::storage::telemetry_models::{SessionInfo, SyncLapTime};
use pitcrew_services::storage::{LocalTelemetryStore, StoreResult};
use std::sync::{mpsc, Arc};
use std::thread;

#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Page {
    Overview,
    Jack,
    Carlo,
    Fred,
}

struct Detail {
    duration_minutes: f32,
    crashes: Option<i32>,
    server_id: i32,
    picture: Option<CarSetupPicture>,
    speed: Option<f32>,
    off_track: Option<f32>,
    setup: pitcrew_services::analysis::local_setup_advisor::SetupAdviceResult,
    laps: Vec<SyncLapTime>,
}

fn details(store: &LocalTelemetryStore, id: i32) -> StoreResult<Detail> {
    let analysis = PostSessionAnalyzer::new(store, &AppTexts).analyze_session(i64::from(id))?;
    let setup = pitcrew_services::analysis::local_setup_advisor::LocalSetupAdvisor::new(&AppTexts).diagnose(&analysis, None);
    let picture = CarSetupPicture::build(&analysis, Some(&setup));
    Ok(Detail {
        duration_minutes: analysis.duration_minutes,
        crashes: analysis.safety_metrics.as_ref().map(|m| m.crash_count),
        picture: picture.has_anything().then_some(picture),
        server_id: store.get_server_session_id(id).unwrap_or_default(),
        speed: analysis
            .driving_metrics
            .as_ref()
            .map(|d| d.max_speed)
            .filter(|v| v.is_finite()),
        off_track: analysis
            .safety_metrics
            .as_ref()
            .filter(|d| d.surface_known)
            .map(|d| d.off_track_pct)
            .filter(|v| v.is_finite()),
        setup,
        laps: store.get_lap_times_for_session(id)?,
    })
}

pub struct Sessions {
    api: Arc<pitcrew_services::api::PitCrewApiClient>,
    debrief:debrief::Debrief,
    selection:selection::Selection,
    overview:overview::Overview,
    pub(crate) betting:crate::betting::Betting,
    fred_open: Option<fred::Pick>,
    confirm_delete: Option<i32>,
    pub deletion_status: Option<String>,
    jack: jack::Jack,
    store: Arc<LocalTelemetryStore>,
    list: Vec<SessionInfo>,
    selected: Option<i32>,
    // The selected local summary still needs telemetry from this server id.
    incomplete: Option<i32>,
    detail: Option<Detail>,
    pending: Option<mpsc::Receiver<(i32, String, StoreResult<Detail>)>>,
    error: Option<String>,
}
impl Sessions {
    pub fn new(store: Arc<LocalTelemetryStore>,ai:Arc<pitcrew_services::ai::AiChatService>,api:Arc<pitcrew_services::api::PitCrewApiClient>) -> Self {
        let mut sessions = Self {
            api: Arc::clone(&api),
            debrief:debrief::Debrief::new(store.clone(),ai,api),
            selection:Default::default(),
            overview:Default::default(),
            betting:Default::default(),
            fred_open: None,
            confirm_delete: None,
            deletion_status: None,
            jack: Default::default(),
            store,
            list: vec![],
            selected: None,
            incomplete: None,
            detail: None,
            pending: None,
            error: None,
        };
        sessions.refresh();
        sessions
    }

    pub fn refresh(&mut self) {
        self.jack = Default::default();
        let cloud = self
            .selected
            .is_none()
            .then(|| self.selection.latest_server_session())
            .flatten();
        self.selection.invalidate(&self.store);
        self.overview.refresh(&self.store);
        match self.store.get_all_sessions() {
            Ok(list) => {
                self.list = list;
                self.selection.laps = selection::lap_counts(&self.store);
                if let Some(id) = self.selection.validate(&self.list) {
                    self.selected = id;
                }
                // Importing the index can add several sessions with the same car.
                // Keep the one the driver opened, also after a partial download.
                self.selected = cloud
                    .and_then(|server| self.store.local_session_id_for_server(server))
                    .filter(|id| self.list.iter().any(|s| s.id == *id && self.selection.matches(s)))
                    .or_else(|| self.selected.filter(|id| self.list.iter().any(|s| s.id == *id)))
                    .or_else(|| self.list.iter().find(|s| self.selection.matches(s)).map(|s| s.id));
                self.check_download();
                self.detail = None;
                self.error = None;
            }
            Err(error) => self.error = Some(error.to_string()),
        }
    }

    fn check_download(&mut self) {
        self.incomplete = self
            .selected
            .and_then(|id| self.store.get_cloud_download_state(id).ok())
            .filter(|(server, managed, complete)| *server > 0 && *managed && !*complete)
            .map(|(server, _, _)| server);
    }

    fn recording(&self) -> Option<&SessionInfo> {
        let id = self.selected.filter(|_| self.incomplete.is_none())?;
        self.list.iter().find(|s| s.id == id)
    }

    pub fn selected_recording(&self) -> Option<(i32, usize)> {
        self.recording().map(|s| (s.id, s.record_count.max(0) as usize))
    }

    pub(crate) fn carlo_panels(
        &self,
        ui: &mut egui::Ui,
        draw: impl FnOnce(&mut egui::Ui, &str, &str, &CarSetupPicture),
    ) {
        let (Some(session), Some(detail)) = (self.recording(), &self.detail) else { return };
        if self.error.is_some() { return; }
        if let Some(picture) = &detail.picture {
            draw(ui, &session.game, &session.car, picture);
            ui.add_space(12.);
        }
        crate::engineering::session_advice(ui, &detail.setup);
    }

    /// The chart, report, replay and setup advice must not consume a partial download.
    fn awaiting_telemetry(&self, ui: &mut egui::Ui, account: &mut crate::account::Account) -> bool {
        let target = match self.selected {
            Some(_) => self.incomplete,
            None => self.selection.latest_server_session(),
        };
        let Some(server) = target else {
            return false;
        };
        account.open_dashboard_session(ui, &self.store, server);
        true
    }

    pub fn reload_text(&mut self) {
        self.detail = None;
        self.error = None;
    }

    fn select(&mut self, id: Option<i32>) {
        if self.selected != id {
            self.selected = id;
            self.check_download();
            self.detail = None;
            self.error = None;
            self.confirm_delete = None;
            self.deletion_status = None;
        }
    }

    // One analysis at a time even when the driver switches between sessions quickly.
    fn update(&mut self) {
        if let Some(rx) = &self.pending {
            match rx.try_recv() {
                Ok((id, lang, value)) => {
                    self.pending = None;
                    if Some(id) == self.selected && lang == L::lang() {
                        match value {
                            Ok(d) => self.detail = Some(d),
                            Err(e) => self.error = Some(e.to_string()),
                        }
                    }
                }
                Err(mpsc::TryRecvError::Disconnected) => {
                    self.pending = None;
                    self.error = Some(L::get("coach.report.no_data"));
                }
                Err(mpsc::TryRecvError::Empty) => (),
            }
        }
        if self.pending.is_some() || self.detail.is_some() || self.error.is_some() {
            return;
        }
        if let Some(id) = self.selected {
            let (tx, rx) = mpsc::sync_channel(1);
            let store = self.store.clone();
            let lang = L::lang();
            thread::spawn(move || {
                let _ = tx.send((id, lang, details(&store, id)));
            });
            self.pending = Some(rx);
        }
    }

    /// The C# DashSelectionBar under the dashboard tabs: track, car and "n sessions · m laps".
    pub fn selection_bar(&mut self, ui: &mut egui::Ui) {
        if let Some(id) = self.selection.update_tracks(ui.ctx(), &self.api, &self.list) {
            self.select(id);
        }
        if let Some(id) = self.selection.ui(ui, &self.list) {
            self.select(id);
        }
    }

    /// DASH TAB 0: welcome and ratings, the cards (first ride, experiment of the week), the stats, the rating chart and the
    /// recent sessions. Returns true when a session was opened, so the caller shows Jack's tab.
    pub fn overview_ui(&mut self, ui: &mut egui::Ui, account: &mut crate::account::Account, live: i32, cards: impl FnOnce(&mut egui::Ui)) -> bool {
        let can_delete = account.session_deletion_available();
        let action = self.overview.ui(
            ui,
            &account.api,
            &self.list,
            self.selection.summaries(),
            &self.selection.laps,
            live,
            self.confirm_delete,
            can_delete,
            self.deletion_status.as_deref(),
            cards,
        );
        match action {
            overview::Action::None => false,
            overview::Action::Open(id) => {
                if let Some(row) = self.list.iter().find(|s| s.id == id).cloned() {
                    let chosen = self.selection.open(&self.list, &row);
                    self.select(chosen);
                }
                true
            }
            overview::Action::OpenCloud(id) => {
                if self.selection.open_cloud(id) {
                    self.select(None);
                    return true;
                }
                false
            }
            overview::Action::AskDelete(id) => {
                self.confirm_delete = Some(id);
                self.deletion_status = None;
                false
            }
            overview::Action::CancelDelete => {
                self.confirm_delete = None;
                false
            }
            overview::Action::Delete(id) => {
                self.confirm_delete = None;
                account.request_session_deletion(id, self.store.clone());
                false
            }
        }
    }

    /// One selection for the three coaches. A choice here takes precedence over
    /// the default session with the most laps, just like opening it on Overview.
    fn session_picker(&mut self, ui: &mut egui::Ui) {
        use fred::Pick;
        let mut rows: Vec<_> = self
            .list
            .iter()
            .filter(|s| self.selection.matches(s))
            .map(|s| {
                (
                    Pick::Local(s.id),
                    s,
                    self.selection.laps.get(&s.id).copied().unwrap_or_default(),
                )
            })
            .chain(
                self.selection
                    .summaries()
                    .iter()
                    .filter(|r| self.selection.matches(&r.session))
                    .map(|r| (Pick::Cloud(r.session.id), &r.session, r.laps)),
            )
            .collect();
        rows.sort_by_key(|(_, s, _)| std::cmp::Reverse(s.started_at.ticks));
        let before = self
            .selected
            .map(Pick::Local)
            .or_else(|| self.selection.latest_server_session().map(Pick::Cloud));
        let mut current = before
            .filter(|id| rows.iter().any(|r| r.0 == *id))
            .or_else(|| rows.first().map(|r| r.0));
        let mut refresh = false;
        ui.horizontal_wrapped(|ui| {
            let label = |(pick, s, laps): &(Pick, &SessionInfo, i32)| {
                let icon = if matches!(pick, Pick::Cloud(_)) { "☁ " } else { "" };
                format!(
                    "{icon}{} · {} · {} · {} · {} {}",
                    s.started_at.to_seconds_text(),
                    s.game,
                    s.track,
                    s.car,
                    laps,
                    L::get("x.laps_2")
                )
            };
            if !rows.is_empty() {
                egui::ComboBox::from_id_salt("coach-session")
                    .width(ui.available_width().min(650.) * 0.8)
                    .selected_text(rows.iter().find(|r| Some(r.0) == current).map(label).unwrap_or_default())
                    .show_ui(ui, |ui| {
                        for row in &rows {
                            ui.selectable_value(&mut current, Some(row.0), label(row));
                        }
                    });
            }
            refresh = ui.button(L::get("x.refresh")).clicked();
        });
        if current != before {
            match current {
                Some(Pick::Local(id)) => self.select(Some(id)),
                Some(Pick::Cloud(id)) if self.selection.open_cloud(id) => self.select(None),
                _ => self.select(None),
            }
        }
        if refresh {
            self.refresh();
        }
    }

    /// DASH TAB 1: Jack's driving metrics for the session the track-and-car bar chose.
    pub fn jack_ui(
        &mut self,
        ui: &mut egui::Ui,
        account: &mut crate::account::Account,
        evidence: Option<&pitcrew_services::engine::jack_evidence::Card>,
    ) {
        self.session_picker(ui);
        if self.awaiting_telemetry(ui, account) {
            return;
        }
        self.update();
        let Self { jack, debrief, list, store, detail, selected, error, selection, .. } = self;
        let session = selected.and_then(|id| list.iter().find(|s| s.id == id));
        let no_track = selection.track.as_ref().map(selection::TrackItem::caption);
        egui::ScrollArea::vertical().id_salt("dash-jack").auto_shrink([false, false]).show(ui, |ui| {
            egui::Frame::new().inner_margin(15).show(ui, |ui| {
                ui.set_min_width(ui.available_width());
                let empty = Vec::new();
                let (laps, speed, off_track, ready) = match detail.as_ref() {
                    Some(d) => (&d.laps, d.speed, d.off_track, true),
                    None => (&empty, None, None, false),
                };
                jack::Page {
                    store,
                    account,
                    session,
                    sessions: list,
                    laps,
                    speed,
                    off_track,
                    ready,
                    error: error.as_deref(),
                    evidence,
                    track: selection.track.as_ref(),
                    car: selection.car.as_deref(),
                    cloud: if session.is_some() {
                        detail.as_ref().map(|d| d.server_id).filter(|id| *id > 0)
                    } else {
                        selection.latest_server_session()
                    },
                    no_session: L::get_args("ui.fred.no_sessions_track", &[no_track.unwrap_or_default().into()]),
                }
                .show(jack, ui, |ui| match session {
                    Some(s) => debrief.ui(ui, s.id, "Jack"),
                    None => {
                        style::wrapped(ui, style::text(L::get("x.select_a_session_to_receive_advice"), 11., false, style::white(0xD8)));
                    }
                });
            });
        });
    }

    pub fn ui(&mut self, ui: &mut egui::Ui, page: Page, account: &mut crate::account::Account, overview_card:impl FnOnce(&mut egui::Ui)) {
        match page {
            Page::Overview => {
                self.overview_ui(ui, account, 0, overview_card);
                return;
            }
            Page::Jack => {
                self.jack_ui(ui, account, None);
                return;
            }
            Page::Carlo => self.session_picker(ui),
            Page::Fred => {}
        }
        if self.awaiting_telemetry(ui, account) {
            return;
        }
        self.update();
        if let Some(row) = self.list.iter().find(|r| Some(r.id) == self.selected) {
            if self.confirm_delete == Some(row.id) {
                ui.label(L::get_args(
                    "ui.session_delete.confirm",
                    &[
                        row.track.as_str().into(),
                        row.car.as_str().into(),
                        row.started_at.to_seconds_text().into(),
                    ],
                ));
                ui.horizontal(|ui| {
                    if ui.button(L::get("x.cancel")).clicked() {
                        self.confirm_delete = None;
                    }
                    if ui
                        .add_enabled(
                            account.session_deletion_available(),
                            egui::Button::new(L::get("ui.session_delete.title")),
                        )
                        .clicked()
                    {
                        self.confirm_delete = None;
                        account.request_session_deletion(row.id, self.store.clone());
                    }
                });
            } else if ui
                .add_enabled(
                    account.session_deletion_available(),
                    egui::Button::new(L::get("ui.session_delete.title")),
                )
                .on_disabled_hover_text(L::get("ui.account.delete_session_active"))
                .clicked()
            {
                self.confirm_delete = Some(row.id);
                self.deletion_status = None;
            }
        }
        if let Some(message) = &self.deletion_status {
            ui.label(message);
        }
        if let Some(err) = &self.error {
            ui.colored_label(egui::Color32::LIGHT_RED, err);
            return;
        }
        if self.selected.is_none() {
            if let Some(track) = &self.selection.track {
                ui.label(L::get_args("ui.fred.no_sessions_track", &[track.caption().into()]));
            } else {
                ui.label(L::get("ui.profile.no_sessions"));
            }
            return;
        }
        let (Some(id), Some(_)) = (self.selected, &self.detail) else {
            ui.spinner();
            return;
        };
        // Both tabs already scroll. Keep the report, drawing and advice on the same page.
        ui.separator();
        match page {
            Page::Carlo => {
                use crate::engineering::style::{Card, title, TEAL};
                Card::new().bar(TEAL).show(ui, |ui| {
                    title(ui, L::get("x.summary"), TEAL, 8.);
                    self.debrief.ui(ui, id, "Carlo");
                });
            }
            Page::Fred | Page::Overview | Page::Jack => {}
        }
    }
}

#[cfg(test)]
mod page_tests {
    use super::*;
    use pitcrew_services::storage::telemetry_models::TelemetryRecord;

    fn texts(out: &egui::FullOutput) -> Vec<String> {
        out.shapes
            .iter()
            .filter_map(|s| match &s.shape {
                egui::epaint::Shape::Text(t) => Some(t.galley.text().to_owned()),
                _ => None,
            })
            .collect()
    }

    #[test]
    fn opening_any_coach_downloads_only_the_selected_summary_before_analysis_and_replay() {
        use crate::profile_sync::test_server::TestServer;
        use pitcrew_services::ai::AiChatService;
        use serde_json::json;
        use std::time::Duration;
        crate::resources::initialize_tool_language("en");
        for page in [Page::Jack, Page::Carlo, Page::Fred] {
            let dir = tempfile::tempdir().unwrap();
            let server = TestServer::start();
            let mut account = crate::account::Account::load(dir.path());
            account.api.set_base_url(&server.url());
            server.push(200, r#"{"user_id":42,"username":"driver","token":"test-only"}"#);
            assert!(account.api.login("driver", "test", None).success);
            server.take();
            account.poll();
            let store = crate::account::store_for(dir.path(), &account.api).unwrap();
            let summary = |id, day| {
                store
                    .refresh_cloud_session_metadata(&json!({
                        "id":id,"track_name":"Spa","car_name":"GT","game_name":"AMS2","session_type":"Race",
                        "started_at":format!("2020-03-{day:02}T10:00:00Z")
                    }))
                    .unwrap()
            };
            let chosen = summary(91, 1);
            let other = summary(95, 2);
            let ai = Arc::new(AiChatService::new());
            let mut sessions = Sessions::new(store.clone(), ai, account.api.clone());
            assert_eq!(sessions.selected, Some(other));
            if page == Page::Fred {
                // A cloud summary is visible in the list before the user opens a report.
                let ctx = egui::Context::default();
                let out = ctx.run(Default::default(), |ctx| {
                    egui::CentralPanel::default().show(ctx, |ui| {
                        assert!(!sessions.fred_index(ui));
                    });
                });
                assert!(texts(&out).contains(&L::get("x.fred_ed_your_reports")));
                assert!(server.take().is_empty());
                sessions.open_fred(fred::Pick::Local(chosen));
                assert!(sessions.keep_fred_selection());
            } else {
                sessions.select(Some(chosen));
            }
            assert_ne!(chosen, 91);
            assert!(sessions.selected_recording().is_none());
            assert_eq!(sessions.incomplete, Some(91));
            server.push(200,r#"{"telemetry":[{"timestamp":"2020-03-01T10:00:01Z","lap":1,"lap_distance":10}],"next_after_id":17,"has_more":false}"#);
            server.push(
                200,
                r#"{"laps":[{"lap_number":1,"lap_time":80,"valid":true,"timestamp":"2020-03-01T10:01:20Z"}]}"#,
            );
            let ctx = egui::Context::default();
            let output = ctx.run(Default::default(), |ctx| {
                egui::CentralPanel::default().show(ctx, |ui| {
                    sessions.ui(ui, page, &mut account, |_| {});
                });
            });
            assert!(texts(&output).iter().any(|t| t.contains(&L::get("ui.sync.open_session"))));
            assert!(sessions.pending.is_none());
            assert!(sessions.selected_recording().is_none());
            for _ in 0..250 {
                account.poll();
                if account.take_cloud_changes() {
                    sessions.refresh();
                    break;
                }
                std::thread::sleep(Duration::from_millis(10));
            }
            assert_eq!(sessions.selected_recording(), Some((chosen, 1)));
            assert_eq!(store.pending_cloud_sessions().unwrap()[0].local_id, other);
            assert_eq!(sessions.selection.laps[&chosen], 1);
            if page == Page::Fred {
                assert!(sessions.keep_fred_selection());
                sessions.select(Some(other));
                assert!(!sessions.keep_fred_selection());
            }
            let calls = server.take();
            assert_eq!(calls.len(), 2);
            assert!(calls
                .iter()
                .all(|c| c.method == "GET" && c.target.starts_with("/api/sync/session/91/")));
        }
    }

    #[test]
    fn overview_and_jack_pages_draw_the_windows_sections_for_a_recorded_session() {
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(LocalTelemetryStore::new());
        assert!(store.initialize(dir.path().to_str()));
        let id = store
            .start_session("SpaFrancorchamps", "GT3", "Practice", Some("GP"), None, 1000.0, Some("Automobilista 2"), None, None, None, None)
            .unwrap();
        for sample in 1..=40 {
            let d = sample as f32 * 25.0;
            store
                .save_telemetry(&TelemetryRecord {
                    lap: 1,
                    lap_distance: d,
                    world_position: Some(vec![d, 0.0, (d / 100.0).sin() * 40.0]),
                    speed: 25.0,
                    throttle: 0.6,
                    brake: 0.2,
                    gear: 3,
                    ..Default::default()
                })
                .unwrap();
        }
        store.save_lap_time(1, 40.0, Some(13.), Some(14.), Some(13.), true).unwrap();
        store.end_session().unwrap();
        let list = store.get_all_sessions().unwrap();
        let account = crate::account::Account::load(dir.path());
        let laps = store.get_lap_times_for_session(id).unwrap();

        let mut overview = overview::Overview::default();
        overview.refresh(&store);
        let counts = selection::lap_counts(&store);
        assert_eq!(counts.get(&id), Some(&1));
        let ctx = egui::Context::default();
        let out = ctx.run(Default::default(), |ctx| {
            egui::CentralPanel::default().show(ctx, |ui| {
                let action = overview.ui(ui, &account.api, &list, &[], &counts, 0, None, true, None, |_| {});
                assert!(matches!(action, overview::Action::None));
            });
        });
        let shown = texts(&out);
        for key in ["ui.dashboard.offline_title", "x.recent_sessions", "x.sessions", "ui.dashboard.local"] {
            assert!(shown.contains(&L::get(key)), "{key} missing from {shown:?}");
        }
        assert!(shown.iter().any(|t| t == "Spa Francorchamps (AMS2, GP)"), "{shown:?}");

        let mut jack = jack::Jack::default();
        let mut found = false;
        for _ in 0..200 {
            let out = ctx.run(Default::default(), |ctx| {
                egui::CentralPanel::default().show(ctx, |ui| {
                    egui::ScrollArea::vertical().show(ui, |ui| {
                        jack::Page {
                            store: &store,
                            account: &account,
                            session: list.first(),
                            sessions: &list,
                            laps: &laps,
                            speed: Some(90.),
                            off_track: None,
                            ready: true,
                            error: None,
                            evidence: None,
                            no_session: String::new(),
                            track: None,
                            car: None,
                            cloud: None,
                        }
                        .show(&mut jack, ui, |ui| {
                            ui.label("advice");
                        });
                    });
                });
            });
            let shown = texts(&out);
            if shown.contains(&L::get("x.telemetry_comparison")) {
                for key in ["x.jack_driving_metrics", "x.circuit_overview", "x.control", "ui.jack_evidence.title", "x.jack_s_advice", "x.sector_times", "ui.chart.label_gear"] {
                    assert!(shown.contains(&L::get(key)), "{key} missing from {shown:?}");
                }
                assert!(shown.iter().any(|t| t == "40.000"), "best lap missing: {shown:?}");
                found = true;
                break;
            }
            std::thread::sleep(std::time::Duration::from_millis(10));
        }
        assert!(found, "the circuit and telemetry chart never appeared");
    }
}
