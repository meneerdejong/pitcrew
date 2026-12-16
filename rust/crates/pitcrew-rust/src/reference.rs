//! Per-profile live delta references. Only the telemetry thread mutates its timer.
mod picker;
mod picker_data;
pub use picker::Picker;
use pitcrew_core::{
    models::TelemetryData,
    timing::{DeltaMode, DeltaTimer, LapTrace},
};
use pitcrew_services::{
    api::PitCrewApiClient,
    storage::{delta_reference::known_delta_circuit, LocalTelemetryStore},
};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    mpsc, Arc, Mutex,
};
use std::thread;

const MODES: [DeltaMode; 5] = [
    DeltaMode::SessionBest,
    DeltaMode::PersonalBest,
    DeltaMode::LastLap,
    DeltaMode::Optimal,
    DeltaMode::OtherPlayer,
];
fn parse_mode(v: Option<&str>) -> DeltaMode {
    let n = v.and_then(|s| s.parse::<i32>().ok());
    MODES
        .into_iter()
        .find(|m| Some(*m as i32) == n)
        .unwrap_or_default()
}
pub fn tag(m: DeltaMode) -> &'static str {
    match m {
        DeltaMode::SessionBest => "ui.delta.tag.session_best",
        DeltaMode::PersonalBest => "ui.delta.tag.personal_best",
        DeltaMode::LastLap => "ui.delta.tag.last_lap",
        DeltaMode::Optimal => "ui.delta.tag.optimal",
        DeltaMode::OtherPlayer => "ui.delta.tag.other_player",
    }
}
fn mode_key(m: DeltaMode) -> &'static str {
    match m {
        DeltaMode::SessionBest => "x.delta_mode_session_best",
        DeltaMode::PersonalBest => "x.delta_mode_personal_best",
        DeltaMode::LastLap => "x.delta_mode_last_lap",
        DeltaMode::Optimal => "x.delta_mode_optimal",
        DeltaMode::OtherPlayer => "x.delta_mode_other_player",
    }
}

#[derive(Clone, Debug, PartialEq)]
struct Rival {
    name: String,
    user: i32,
    session: i32,
    track: String,
    car: String,
    best: f32,
}
#[derive(Clone, Default)]
pub struct Choice {
    mode: DeltaMode,
    rival: Option<Rival>,
    preview: Option<Arc<LapTrace>>,
    api: Option<Arc<PitCrewApiClient>>,
}
impl Choice {
    pub fn api(&self)->Option<&Arc<PitCrewApiClient>> {self.api.as_ref()}
    pub fn mode(&self) -> DeltaMode {
        self.mode
    }
}
pub type Link = Arc<Mutex<Choice>>;
pub fn link(store: &LocalTelemetryStore) -> Link {
    let get = |key| {
        store
            .get_coach_setting(key)
            .ok()
            .flatten()
            .unwrap_or_default()
    };
    let rival = (|| {
        let user = get("ui_delta_player_user_id").parse::<i32>().ok()?;
        let session = get("ui_delta_player_session_id").parse::<i32>().ok()?;
        let best = get("ui_delta_player_best_lap").parse::<f32>().ok()?;
        (user > 0 && session > 0 && best.is_finite() && best > 0.).then(|| Rival {
            name: get("ui_delta_player_name"),
            track: get("ui_delta_player_track"),
            car: get("ui_delta_player_car"),
            user,
            session,
            best,
        })
    })();
    Arc::new(Mutex::new(Choice {
        mode: parse_mode(Some(&get("ui_delta_mode"))),
        rival,
        preview: None,
        api: None,
    }))
}
pub fn account(link: &Link, api: &Arc<PitCrewApiClient>) {
    let mut current = link
        .lock()
        .unwrap_or_else(std::sync::PoisonError::into_inner);
    current.api = api.is_logged_in().then(|| api.clone());
}
#[derive(Clone, Debug)]
struct Circuit {
    game: String,
    session: i32,
    track: String,
    layout: String,
    car: String,
    length: f32,
}
impl Circuit {
    fn same(&self, next: &Self) -> bool {
        self.session == next.session
            && self.track == next.track
            && self.layout == next.layout
            && self.car == next.car
            && self.game == next.game
            && (self.length - next.length).abs() <= self.length * 0.02
    }
}
struct Task {
    cancel: Arc<AtomicBool>,
    result: mpsc::Receiver<Part>,
    thread: thread::JoinHandle<()>,
}
enum Part {
    Personal(LapTrace),
    Other(Option<LapTrace>, f32),
}
fn parse_trace(json: &serde_json::Value, fallback: f32) -> Option<LapTrace> {
    let track = json
        .get("track_length")
        .and_then(|n| n.as_f64())
        .map(|v| v as f32)
        .filter(|n| n.is_finite() && *n > 0.)
        .unwrap_or(fallback);
    let time = json.get("lap_time")?.as_f64()? as f32;
    if !time.is_finite() || time <= 0. || !track.is_finite() || track <= 0. {
        return None;
    }
    let mut frames: Vec<(f32, f32)> = json
        .get("trace")?
        .as_array()?
        .iter()
        .filter_map(|row| Some((row.get(0)?.as_f64()? as f32, row.get(1)?.as_f64()? as f32)))
        .filter(|(d, t)| d.is_finite() && t.is_finite())
        .collect();
    if track > 100. && !frames.is_empty() && frames.iter().all(|(d, _)| *d <= 1.01) {
        for (d, _) in &mut frames {
            *d *= track;
        }
    }
    let trace = LapTrace::from_frames(frames, track, time)?;
    (!trace.irregular() && trace.end_distance() - trace.start_distance() >= track * 0.9)
        .then_some(trace)
}
#[derive(Default)]
pub struct References {
    circuit: Option<Circuit>,
    rival: Option<Rival>,
    user: Option<i32>,
    mode: DeltaMode,
    fetched: bool,
    job: Option<Task>,
}
impl References {
    pub fn reset(&mut self) {
        if let Some(task) = &self.job {
            task.cancel.store(true, Ordering::Release);
        }
        self.circuit = None;
        self.fetched = false;
    }
    pub fn selected(&self) -> DeltaMode {
        self.mode
    }
    pub fn observe(
        &mut self,
        store: &LocalTelemetryStore,
        timer: &mut DeltaTimer,
        choice: &Choice,
        session: i32,
        game: &str,
        f: &TelemetryData,
    ) {
        let who = choice.api.as_ref().and_then(|a| a.user_id());
        let next = Circuit {
            session,
            game: game.into(),
            track: f.track_name.clone(),
            layout: f.track_variation.clone(),
            car: f.car_name.clone(),
            length: f.track_length,
        };
        let known = session > 0
            && known_delta_circuit(
                Some(game),
                Some(&next.track),
                Some(&next.layout),
                Some(&next.car),
                next.length,
            );
        let same = self.circuit.as_ref().is_some_and(|c| c.same(&next));
        let changed = self.rival != choice.rival
            || self.user != who
            || (self.mode == DeltaMode::OtherPlayer) != (choice.mode == DeltaMode::OtherPlayer);
        if changed || (known && !same) {
            if let Some(job) = &self.job {
                job.cancel.store(true, Ordering::Release);
            }
            self.fetched = false;
            if known && !same {
                if self.circuit.is_some() {
                    timer.personal_best = None;
                }
                self.circuit = Some(next.clone());
            }
            timer.other_player = None;
            timer.other_player_lap_time = 0.;
        }
        self.rival = choice.rival.clone();
        self.user = who;
        self.mode = choice.mode;
        let here = self
            .rival
            .as_ref()
            .is_some_and(|r| r.track.is_empty() || r.track.eq_ignore_ascii_case(&next.track));
        if known && here && timer.other_player.is_none() {
            timer.other_player_lap_time = self.rival.as_ref().unwrap().best;
            if let Some(trace) = &choice.preview {
                if (trace.end_distance() - next.length).abs() <= next.length * 0.02 {
                    timer.other_player_lap_time = trace.lap_time();
                    timer.other_player = Some(trace.clone());
                }
            }
        }
        if let Some(job) = &self.job {
            // A completed worker can still have messages. Drain only after observing completion or a repeat tick.
            let finished = job.thread.is_finished();
            while let Ok(part) = job.result.try_recv() {
                if job.cancel.load(Ordering::Acquire) {
                    continue;
                }
                match part {
                    Part::Personal(trace)
                        if timer
                            .personal_best
                            .as_ref()
                            .is_none_or(|old| trace.lap_time() < old.lap_time()) =>
                    {
                        timer.personal_best = Some(Arc::new(trace));
                    }
                    Part::Other(trace, time) => {
                        timer.other_player = trace.map(Arc::new);
                        timer.other_player_lap_time = time;
                    }
                    _ => {}
                }
            }
            if finished {
                self.job.take();
            } else {
                return;
            }
        }
        if !known || self.fetched {
            return;
        }
        self.fetched = true;
        let (send, result) = mpsc::channel();
        let cancel = Arc::new(AtomicBool::new(false));
        let cancelled = cancel.clone();
        let db = store.get_database_path();
        let api = choice.api.clone();
        let load_other = choice.mode == DeltaMode::OtherPlayer && timer.other_player.is_none();
        let rival = self.rival.clone();
        let thread = thread::spawn(move || {
            let stale = || cancelled.load(Ordering::Acquire);
            if stale() {
                return;
            }
            if let Ok(read) = LocalTelemetryStore::open_for_reading(&db) {
                if let Ok(Some(best)) = read.get_personal_best_trace_for_layout(
                    &next.game,
                    &next.track,
                    Some(&next.layout),
                    &next.car,
                    next.length,
                    &stale,
                ) {
                    if !stale() {
                        let _ = send.send(Part::Personal(best));
                    }
                }
            }
            let Some(api) = api.filter(|api| api.is_logged_in() && api.user_id() == who) else {
                return;
            };
            if !load_other || stale() {
                return;
            }
            let part = if let Some(r) = rival {
                if !here {
                    return;
                }
                let Some(viewer) = api.capability_auth().filter(|v| Some(v.user) == who) else {
                    return;
                };
                let trace = api
                    .community_best_trace_as(r.user, r.session, &viewer)
                    .and_then(|json| parse_trace(&json, next.length));
                let time = trace.as_ref().map_or(r.best, LapTrace::lap_time);
                Part::Other(trace, time)
            } else {
                let t = api
                    .get_other_players_best_lap(&next.track, &next.car)
                    .filter(|v| v.is_finite() && *v > 0.)
                    .unwrap_or(0.);
                Part::Other(None, t)
            };
            if !stale() && api.is_logged_in() && api.user_id() == who {
                let _ = send.send(part);
            }
        });
        self.job = Some(Task {
            cancel,
            result,
            thread,
        });
    }
}
impl Drop for References {
    fn drop(&mut self) {
        self.reset();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::profile_sync::test_server::TestServer;
    use pitcrew_services::storage::telemetry_models::TelemetryRecord;
    fn store() -> (tempfile::TempDir, LocalTelemetryStore) {
        let dir = tempfile::tempdir().unwrap();
        let db = LocalTelemetryStore::new();
        assert!(db.initialize(dir.path().to_str()));
        (dir, db)
    }
    fn fixture() -> TelemetryData {
        TelemetryData {
            track_name: "Ring".into(),
            car_name: "GT".into(),
            track_variation: "GP".into(),
            track_length: 1000.,
            ..Default::default()
        }
    }
    fn wait(
        refs: &mut References,
        db: &LocalTelemetryStore,
        timer: &mut DeltaTimer,
        choice: &Choice,
        session: i32,
        f: &TelemetryData,
    ) {
        for _ in 0..400 {
            refs.observe(db, timer, choice, session, "AMS2", f);
            if refs.fetched && refs.job.is_none() {
                return;
            }
            std::thread::sleep(std::time::Duration::from_millis(5));
        }
        panic!("Delta reference did not finish");
    }
    fn save_lap(db: &LocalTelemetryStore) {
        db.start_session(
            "Ring",
            "GT",
            "Practice",
            Some("GP"),
            None,
            1000.,
            Some("AMS2"),
            None,
            None,
            None,
            None,
        )
        .unwrap();
        for n in 0..=100 {
            db.save_telemetry(&TelemetryRecord {
                lap: 1,
                lap_distance: n as f32 * 10.,
                lap_time: n as f32 * 0.25,
                ..Default::default()
            })
            .unwrap();
        }
        db.save_lap_time(1, 25., None, None, None, true).unwrap();
        db.end_session().unwrap();
    }
    #[test]
    fn loads_the_matching_saved_personal_lap_only_after_the_layout_is_known() {
        let (_dir, db) = store();
        save_lap(&db);
        let mut refs = References::default();
        let mut timer = DeltaTimer::new();
        let c = Choice::default();
        let mut f = fixture();
        f.track_variation.clear();
        refs.observe(&db, &mut timer, &c, 2, "AMS2", &f);
        assert!(refs.job.is_none() && timer.personal_best.is_none());
        f.track_variation = "GP".into();
        wait(&mut refs, &db, &mut timer, &c, 2, &f);
        assert_eq!(timer.personal_best.as_ref().unwrap().lap_time(), 25.);
        assert_eq!(
            timer.effective(DeltaMode::SessionBest),
            DeltaMode::PersonalBest
        );
        f.track_variation = "Club".into();
        wait(&mut refs, &db, &mut timer, &c, 3, &f);
        assert!(timer.personal_best.is_none());
    }
    #[test]
    fn normalizes_a_chosen_drivers_spline_trace_and_keeps_a_rival_off_another_track() {
        let (_dir, db) = store();
        let server = TestServer::start();
        let api = Arc::new(PitCrewApiClient::new());
        api.set_base_url(&server.url());
        server.push(
            200,
            r#"{"user_id":42,"username":"test","token":"test-only"}"#,
        );
        assert!(api.login("test", "test", None).success);
        server.take();
        let rival = Rival {
            name: "Lee".into(),
            user: 18,
            session: 105,
            track: "ring".into(),
            car: "GT".into(),
            best: 26.,
        };
        let c = Choice {
            mode: DeltaMode::OtherPlayer,
            rival: Some(rival),
            preview: None,
            api: Some(api),
        };
        let points: Vec<_> = (0..=100)
            .map(|i| (i as f32 / 100., i as f32 * 0.24))
            .collect();
        server.push(
            200,
            &serde_json::json!({"lap_time":24,"track_length":1000,"trace":points}).to_string(),
        );
        let mut refs = References::default();
        let mut timer = DeltaTimer::new();
        let mut f = fixture();
        wait(&mut refs, &db, &mut timer, &c, 4, &f);
        assert_eq!(timer.other_player.as_ref().unwrap().lap_time(), 24.);
        assert_eq!(timer.other_player_lap_time, 24.);
        assert_eq!(
            server.take()[0].target,
            "/api/community/profile/18/session/105/lap-trace?lap=best"
        );
        f.track_name = "Silverstone".into();
        wait(&mut refs, &db, &mut timer, &c, 5, &f);
        assert!(timer.other_player.is_none());
        assert_eq!(timer.other_player_lap_time, 0.);
        assert!(server.take().is_empty());
    }
    #[test]
    fn rival_time_estimate_and_legacy_settings_survive_reopening_the_profile() {
        let (_dir, db) = store();
        db.save_coach_settings_atomically(
            &[
                ("ui_delta_mode", "1"),
                ("ui_delta_player_user_id", "8"),
                ("ui_delta_player_session_id", "20"),
                ("ui_delta_player_name", "Sam"),
                ("ui_delta_player_track", "Ring"),
                ("ui_delta_player_car", "GT"),
                ("ui_delta_player_best_lap", "32.1250"),
            ],
            true,
        )
        .unwrap();
        let choice = link(&db).lock().unwrap().clone();
        assert_eq!(choice.mode(), DeltaMode::OtherPlayer);
        let mut refs = References::default();
        let mut timer = DeltaTimer::new();
        let f = fixture();
        wait(&mut refs, &db, &mut timer, &choice, 3, &f);
        assert!(timer.other_player.is_none());
        assert_eq!(timer.other_player_lap_time, 32.125);
        assert_eq!(timer.effective(choice.mode()), DeltaMode::OtherPlayer);
        for mode in MODES {
            assert_eq!(parse_mode(Some(&(mode as i32).to_string())), mode);
        }
    }
    #[test]
    fn completed_reads_of_a_cancelled_session_cannot_replace_the_new_reference() {
        let (_dir, db) = store();
        let f = fixture();
        let c = Choice::default();
        let mut timer = DeltaTimer::new();
        let trace = LapTrace::from_frames(
            (0..=100).map(|n| (n as f32 * 10., n as f32 * 0.3)),
            1000.,
            30.,
        )
        .unwrap();
        let (send, result) = mpsc::channel();
        send.send(Part::Personal(trace)).unwrap();
        drop(send);
        let mut refs = References::default();
        let flag = Arc::new(AtomicBool::new(false));
        refs.job = Some(Task {
            cancel: flag.clone(),
            result,
            thread: thread::spawn(|| {}),
        });
        refs.reset();
        assert!(flag.load(Ordering::Acquire));
        wait(&mut refs, &db, &mut timer, &c, 9, &f);
        assert!(timer.personal_best.is_none());
    }
}
