mod duck;
mod effects;
mod mirror;
mod fred_page;
mod drivers;
pub use drivers::Drivers;
pub use fred_page::FredTab;
pub(crate) use fred_page::dialogue;
pub use duck::Ducker;
pub use effects::Burst;
pub use mirror::{Glow, Mirror};

use eframe::egui;
use pitcrew_core::models::{GameState, ReplayTelemetry};
use pitcrew_services::{
    audio::Speech,
    engine::{CoachingEngine, EngineEvent, TextOnlySpeech},
    phrases::{ResponseManager, L},
    race::replay::recorded_session_reader::stream_session_frames,
    storage::LocalTelemetryStore,
};
use std::{
    collections::VecDeque,
    sync::{
        atomic::{AtomicBool, AtomicU8, Ordering},
        Arc, Mutex,
    },
    thread,
    time::{Duration, Instant},
};

#[derive(Default, Clone)]
pub struct View {
    pub broadcast: bool,
    pub manual: bool,
    pub watching: bool,
    pub playing: bool,
    pub lines: VecDeque<String>,
    pub glows: Vec<Glow>,
    pub burst: Option<Burst>,
}
impl View {
    pub fn from_engine(
        coach: &CoachingEngine,
        lines: &VecDeque<String>,
        burst: Option<Burst>,
        glows: Vec<Glow>,
    ) -> Self {
        Self {
            broadcast: coach.broadcast_mode(),
            manual: coach.replay_viewing_override(),
            watching: coach.replay_watching(),
            playing: coach.replay_coaches().is_some_and(|s| s.playing()),
            lines: lines.clone(),
            burst,
            glows,
        }
    }
    pub fn hud(&self, ui: &egui::Ui, rect: egui::Rect) {
        effects::paint(ui, rect, &self.glows, self.burst.as_ref());
    }
}
pub fn remember(lines: &mut VecDeque<String>, text: &str) {
    if lines.back().is_some_and(|s| s == text) {
        return;
    }
    if lines.len() == 12 {
        lines.pop_front();
    }
    lines.push_back(text.into());
}

#[derive(Default, Clone)]
struct Frame {
    measurement: Option<Arc<crate::measurements::Sample>>,
    number: usize,
    speed: f32,
    lap: i32,
    rpm: f32,
    gear: i32,
    track: String,
    car: String,
    lines: VecDeque<String>,
    error: Option<String>,
    finished: bool,
}
struct Player {
    speech: Option<Arc<Speech>>,
    state: Arc<Mutex<Frame>>,
    pause: Arc<AtomicBool>,
    end: Arc<AtomicBool>,
    speed: Arc<AtomicU8>,
    id: i32,
}
impl Drop for Player {
    fn drop(&mut self) {
        self.end.store(true, Ordering::Release);
        if !self.state.lock().unwrap().finished {
            if let Some(s) = &self.speech {
                pitcrew_services::engine::stand_ins::TtsService::stop(s.as_ref());
            }
        }
    }
}
impl Player {
    fn start(
        db: String,
        id: i32,
        responses: Arc<ResponseManager>,
        speech: Option<Arc<Speech>>,
        skip: usize,
    ) -> Self {
        let state = Arc::new(Mutex::new(Frame::default()));
        let view = state.clone();
        let pause = Arc::new(AtomicBool::new(false));
        let paused = pause.clone();
        let end = Arc::new(AtomicBool::new(false));
        let stop = end.clone();
        let speed = Arc::new(AtomicU8::new(1));
        let rate = speed.clone();
        let player_speech = speech.clone();
        thread::spawn(move || {
            // This player only receives a read-only database path. It owns neither a Drive nor a SessionRecorder.
            let mut coach = if let Some(s) = speech {
                CoachingEngine::new(responses, s)
            } else {
                CoachingEngine::new(responses, Arc::new(TextOnlySpeech))
            };
            coach.set_jack_enabled(false);
            coach.set_carlo_enabled(false);
            coach.set_fred_enabled(true);
            let mut number = 0usize;
            let mut initial = None;
            let load = stream_session_frames(&db, id, |game, mut t, at| {
                number += 1;
                if stop.load(Ordering::Acquire) {
                    return false;
                }
                let first = *initial.get_or_insert(at.ticks);
                if number <= skip {
                    return true;
                }
                let start = Instant::now();
                while paused.load(Ordering::Acquire) && !stop.load(Ordering::Acquire) {
                    thread::sleep(Duration::from_millis(25));
                }
                if stop.load(Ordering::Acquire) {
                    return false;
                }
                t.game_state = GameState::IngameReplay;
                t.replay = Some(ReplayTelemetry {
                    active: Some(true),
                    position_seconds: Some(((at.ticks - first).max(0) as f64) / 10_000_000.),
                    playback_speed: Some(1.),
                    timeline_id: format!("local-{id}"),
                    focus_id: "recorded-driver".into(),
                    vehicle_telemetry_available: true,
                    inputs_available: true,
                    wheel_telemetry_available: true,
                    focus_distance_meters: t
                        .lap_distance
                        .is_finite()
                        .then_some(f64::from(t.lap_distance)),
                    ..Default::default()
                });
                coach.update_replay_viewing(&t, game);
                {
                    let mut frame = view.lock().unwrap();
                    frame.measurement = Some(Arc::new(crate::measurements::Sample::from_frame(&t, game)));
                    frame.number = number;
                    frame.speed = t.speed * 3.6;
                    frame.rpm = t.rpm;
                    frame.gear = t.gear;
                    frame.lap = t.laps_completed + 1;
                    if frame.track != t.track_name {
                        frame.track.clone_from(&t.track_name)
                    }
                    if frame.car != t.car_name {
                        frame.car.clone_from(&t.car_name)
                    }
                    for e in coach.take_events() {
                        if let EngineEvent::CoachMessage { persona, message } = e {
                            if persona == "Fred" {
                                remember(&mut frame.lines, &message);
                            }
                        }
                    }
                }
                let interval =
                    Duration::from_secs_f64(0.05 / f64::from(rate.load(Ordering::Acquire).max(1)));
                thread::sleep(interval.saturating_sub(start.elapsed()));
                !stop.load(Ordering::Acquire)
            });
            if !stop.load(Ordering::Acquire) {
                if let Some(replay) = coach.replay_coaches_mut() {
                    replay.stop();
                }
            }
            let mut finished = view.lock().unwrap();
            finished.finished = true;
            if let Err(e) = load {
                finished.error = Some(e.to_string())
            }
        });
        Self {
            speech: player_speech,
            state,
            pause,
            end,
            speed,
            id,
        }
    }
}
/// Fred & Ed's page (DASH TAB 3): its sub-tab, the race report of the session picked, the real races, and the player
/// that lets Fred commentate a recorded session.
#[derive(Default)]
pub struct Panel {
    owner: std::sync::Weak<LocalTelemetryStore>,
    player: Option<Player>,
    pub tab: FredTab,
    reports: fred_page::Reports,
    races: fred_page::RealRaces,
}
impl Panel {
    pub fn measurement(&self) -> Option<Arc<crate::measurements::Sample>> {
        let frame = self.player.as_ref()?.state.lock().unwrap();
        if frame.finished { None } else { frame.measurement.clone() }
    }

    pub fn bind(&mut self, store: &Arc<LocalTelemetryStore>) {
        let owner = Arc::downgrade(store);
        if !self.owner.ptr_eq(&owner) {
            *self = Self { owner, ..Default::default() };
        }
    }

    pub fn close_report(&mut self) {
        self.stop();
        self.reports.clear();
    }

    pub fn stop(&mut self) {
        self.player = None;
    }
    /// The Reports / Real races header bar.
    pub fn sub_tabs(&mut self, ui: &mut egui::Ui) -> FredTab {
        let previous = self.tab;
        fred_page::sub_tabs(ui, &mut self.tab);
        if previous != self.tab {
            match self.tab {
                FredTab::Reports => self.races.cancel_pending(),
                FredTab::RealRaces => self.close_report(),
            }
        }
        self.tab
    }
    pub fn report(
        &mut self,
        ui: &mut egui::Ui,
        sessions: &mut crate::sessions::Sessions,
        api: &Arc<pitcrew_services::api::PitCrewApiClient>,
    ) {
        self.reports.ui(ui, sessions, api);
    }
    /// The Real races sub-tab.
    pub fn real_races(&mut self, ui: &mut egui::Ui, api: &Arc<pitcrew_services::api::PitCrewApiClient>) {
        self.races.ui(ui, api);
    }
    /// What Fred says now, live or over a recorded session the driver plays back (a PitCrew RUST addition: the C#
    /// tab has no player). In the commentary card's look (#10FFFFFF, rounded 8, the title in yellow).
    #[allow(clippy::too_many_arguments)]
    pub fn ui(
        &mut self,
        ui: &mut egui::Ui,
        view: &View,
        live: bool,
        selected: Option<(i32, usize)>,
        store: &Arc<LocalTelemetryStore>,
        responses: &Arc<ResponseManager>,
        speech: Option<&Arc<Speech>>,
    ) -> Option<bool> {
        use crate::engineering::style::{self, Card, GOLD};
        Card::new()
            .fill(style::white(0x10))
            .padding(12, 8)
            .show(ui, |ui| self.commentary(ui, view, live, selected, store, responses, speech, GOLD))
    }
    #[allow(clippy::too_many_arguments)]
    fn commentary(
        &mut self,
        ui: &mut egui::Ui,
        view: &View,
        live: bool,
        selected: Option<(i32, usize)>,
        store: &Arc<LocalTelemetryStore>,
        responses: &Arc<ResponseManager>,
        speech: Option<&Arc<Speech>>,
        gold: egui::Color32,
    ) -> Option<bool> {
        use crate::engineering::style;
        style::title(ui, L::get("x.fred_commentator"), gold, 6.);
        if view.broadcast {
            style::wrap(ui, L::get("ui.broadcast.still_on"), 11., style::white(0xC0));
        }
        let mut manual = view.manual;
        let change = ui
            .add_enabled(
                live,
                egui::Checkbox::new(
                    &mut manual,
                    style::text(L::get("ui.replay.viewing"), 11., style::white(0xC0)),
                ),
            )
            .on_hover_text(L::get("ui.replay.viewing_hint"))
            .changed()
            .then_some(manual);
        if view.watching {
            ui.label(style::text(if view.playing { "▶" } else { "⏸" }, 11., gold));
        }
        let feed = |ui: &mut egui::Ui, lines: &VecDeque<String>| {
            let text = lines.iter().rev().take(6).cloned().collect::<Vec<_>>().join("\n\n");
            fred_page::dialogue(ui, &text, true);
        };
        feed(ui, &view.lines);
        if let Some((id, count)) = selected {
            if self.player.as_ref().is_some_and(|p| p.id != id) {
                self.stop();
            }
            let mut restart = None;
            ui.horizontal_wrapped(|ui| {
                if ui
                    .add_enabled(
                        !live && count > 0,
                        egui::Button::new(L::get("x.play_pause")),
                    )
                    .clicked()
                {
                    if let Some(p) = &self.player {
                        if p.state.lock().unwrap().finished {
                            restart = Some(0)
                        } else {
                            p.pause.fetch_xor(true, Ordering::AcqRel);
                        }
                    } else {
                        restart = Some(0);
                    }
                }
                if let Some(p) = &self.player {
                    let n = p.state.lock().unwrap().number;
                    if ui
                        .button("↺")
                        .on_hover_text(L::get("ui.voicelab.previous"))
                        .clicked()
                    {
                        restart = Some(n.saturating_sub(200));
                    }
                    if ui
                        .button("↷")
                        .on_hover_text(L::get("ui.voicelab.skip"))
                        .clicked()
                    {
                        restart = Some((n + 200).min(count.saturating_sub(1)));
                    }
                    for rate in [1u8, 2, 4] {
                        if ui
                            .selectable_label(
                                p.speed.load(Ordering::Acquire) == rate,
                                format!("{rate}×"),
                            )
                            .clicked()
                        {
                            p.speed.store(rate, Ordering::Release)
                        }
                    }
                    if ui.button(L::get("ui.voicelab.stop")).clicked() {
                        self.stop();
                    }
                }
            });
            if let Some(skip) = restart {
                self.stop();
                self.player = Some(Player::start(
                    store.get_database_path(),
                    id,
                    responses.clone(),
                    speech.cloned(),
                    skip,
                ));
            }
            if let Some(p) = &self.player {
                let frame = p.state.lock().unwrap().clone();
                ui.add(
                    egui::ProgressBar::new((frame.number as f32 / count.max(1) as f32).min(1.))
                        .fill(style::alpha(style::RED, 0xC0))
                        .text(format!(
                            "{:.0} / {:.0} s",
                            frame.number as f64 / 20.,
                            count as f64 / 20.
                        )),
                );
                ui.label(style::text(
                    format!(
                        "{}  ·  {}  ·  {} {}  ·  {:.0} km/h  ·  {:.0} rpm",
                        frame.track,
                        frame.car,
                        L::get("x.lap"),
                        frame.lap,
                        frame.speed,
                        frame.rpm
                    ),
                    10.,
                    style::white(0x80),
                ));
                if let Some(error) = frame.error {
                    style::wrap(ui, error, 11., egui::Color32::LIGHT_RED);
                }
                feed(ui, &frame.lines);
                if !frame.finished {
                    ui.ctx().request_repaint_after(Duration::from_millis(100));
                }
            }
        }
        change
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use pitcrew_core::{
        championship::DotNetRandom,
        drift::{DriftEvent, DriftEventKind},
    };
    use pitcrew_services::storage::telemetry_models::TelemetryRecord;
    #[test]
    fn selected_recording_plays_real_frames_without_creating_a_second_session() {
        let d = tempfile::tempdir().unwrap();
        let store = LocalTelemetryStore::new();
        assert!(store.initialize(d.path().to_str()));
        let id = store
            .start_session(
                "Track",
                "Car",
                "Race",
                None,
                None,
                1000.,
                Some("Automobilista 2"),
                None,
                None,
                None,
                None,
            )
            .unwrap();
        use pitcrew_core::models::{TrackLimitTelemetry, TrackLimitTelemetryCodec};
        for n in 0..4 {
            store
                .save_telemetry(&TelemetryRecord {
                    speed: 20.,
                    lap_distance: (n * 40) as f32,
                    track_limits_json: TrackLimitTelemetryCodec::serialize(Some(&TrackLimitTelemetry {
                        source: "recorded-track".into(),
                        source_sequence: Some(n),
                        ..Default::default()
                    })),
                    gear: 3,
                    ..Default::default()
                })
                .unwrap();
        }
        store.end_session().unwrap();
        let before = store.get_unsynced_telemetry_count().unwrap();
        let n = store.get_all_sessions().unwrap().len();
        let response = Arc::new(ResponseManager::new(DotNetRandom::new(7)));
        let player = Player::start(store.get_database_path(), id, response, None, 1);
        let deadline = Instant::now() + Duration::from_secs(8);
        while !player.state.lock().unwrap().finished && Instant::now() < deadline {
            thread::sleep(Duration::from_millis(10));
        }
        let f = player.state.lock().unwrap();
        assert!(f.finished, "playback timeout");
        assert!(f.error.is_none(), "{:?}", f.error);
        assert_eq!(f.number, 4);
        assert_eq!(f.track, "Track");
        assert_eq!(f.gear, 3);
        let observation = f.measurement.as_ref().unwrap().observation().unwrap();
        assert_eq!(observation.source, "recorded-track");
        assert_eq!(observation.source_sequence, Some(3));
        assert_eq!(store.get_all_sessions().unwrap().len(), n);
        assert_eq!(store.get_unsynced_telemetry_count().unwrap(), before);
    }
    #[test]
    fn live_fred_feed_is_bounded_and_real_scoring_events_trigger_effects() {
        let mut lines = VecDeque::new();
        for n in 0..24 {
            remember(&mut lines, &format!("Line {n}"));
        }
        remember(&mut lines, "Line 23");
        assert_eq!(lines.len(), 12);
        assert_eq!(lines[0], "Line 12");
        let mut e = DriftEvent {
            kind: DriftEventKind::ChainBanked,
            points: 260.,
            multiplier: 1.,
            value: 1.,
            text: None,
        };
        assert!(Burst::drift(&e).unwrap().visible());
        e.kind = DriftEventKind::DriftStarted;
        assert!(Burst::drift(&e).is_none());
    }
}
