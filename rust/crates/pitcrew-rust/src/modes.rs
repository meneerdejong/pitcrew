//! Live HUD modes and their profile-local SQLite run ledgers.
mod feedback;
mod reader;
mod view;
use pitcrew_core::{
    destruction::{DestructionScorer, StuntEvent},
    drift::{DriftEvent, DriftScorer},
    models::{GameState, TelemetryData},
    rally::{
        RallyEvent, RallyEventKind, RallyFrame, RallyReference, RallyStageTracker, StageState,
    },
};
use pitcrew_services::{
    engine::CoachingEngine,
    phrases::L,
    storage::{
        dotnet::TICKS_PER_SECOND,
        drift::DriftRunRecord,
        modes::{DestructionRunRecord, RallyStageRecord},
        DateTime, LocalTelemetryStore,
    },
};
pub use reader::{ModeInput, ModeReader};
use std::{cell::RefCell, rc::Rc, sync::Arc};
pub use view::{ModeChoice, ModeSnapshot};

enum CoachEvent {
    Drift(DriftEvent, i32),
    Stunt(StuntEvent),
    Rally(RallyEvent),
}

pub struct ModeController {
    store: Arc<LocalTelemetryStore>,
    selected: ModeChoice,
    mode: ModeChoice,
    drift: DriftScorer,
    destruction: DestructionScorer,
    rally: RallyStageTracker,
    session: i32,
    game: String,
    track: String,
    car: String,
    started: DateTime,
    now: DateTime,
    tick: Option<DateTime>,
    rally_saved: bool,
    pub(crate) burst:Option<crate::broadcast::Burst>,
    messages: Vec<String>,
    feedback: feedback::Feedback,
    warned_old_link: bool,
    events: Rc<RefCell<Vec<CoachEvent>>>,
    last_input: ModeInput,
    // Preserve one external reference across a failed SQLite save and its retry.
    external_ref: String,
    refresh_reference: bool,
}

impl ModeController {
    pub fn new(store: Arc<LocalTelemetryStore>) -> Self {
        let events = Rc::new(RefCell::new(Vec::new()));
        let mut drift = DriftScorer::new();
        let queue = Rc::clone(&events);
        drift.set_event_handler(Some(Box::new(move |d, e| {
            queue
                .borrow_mut()
                .push(CoachEvent::Drift(e.clone(), d.stats().chains_banked))
        })));
        let mut destruction = DestructionScorer::new();
        let queue = Rc::clone(&events);
        destruction.set_event_handler(Some(Box::new(move |_, e| {
            queue.borrow_mut().push(CoachEvent::Stunt(e.clone()))
        })));
        let mut rally = RallyStageTracker::new();
        let queue = Rc::clone(&events);
        rally.set_event_handler(Some(Box::new(move |_, e| {
            queue.borrow_mut().push(CoachEvent::Rally(*e))
        })));
        Self {
            store,
            selected: ModeChoice::Auto,
            mode: ModeChoice::Race,
            drift,
            destruction,
            rally,
            session: 0,
            game: String::new(),
            track: String::new(),
            car: String::new(),
            started: DateTime::default(),
            now: DateTime::default(),
            tick: None,
            rally_saved: false,
            burst:None,
            messages: Vec::new(),
            feedback: Default::default(),
            warned_old_link: false,
            events,
            last_input: ModeInput::default(),
            external_ref: String::new(),
            refresh_reference: true,
        }
    }

    pub fn take_messages(&mut self) -> Vec<String> {
        std::mem::take(&mut self.messages)
    }

    pub fn apply(
        &mut self,
        choice: ModeChoice,
        input: &ModeInput,
        coach: &mut CoachingEngine,
    ) -> Result<(), String> {
        let mode = choice.effective(input.automatic);
        if self.mode != mode {
            self.finish(coach)?;
            self.mode = mode;
            self.feedback = Default::default();
        }
        self.selected = choice;
        coach.drift_mode = matches!(mode, ModeChoice::Drift | ModeChoice::Destruction);
        coach.destruction_mode = mode == ModeChoice::Destruction;
        coach.rally_mode = mode == ModeChoice::Rally;
        Ok(())
    }

    pub fn process(
        &mut self,
        game: &str,
        id: i32,
        frame: &TelemetryData,
        input: &ModeInput,
        score: bool,
        duplicate: bool,
        coach: &mut CoachingEngine,
    ) -> Result<(), String> {
        self.process_at(
            game,
            id,
            frame,
            input,
            score,
            duplicate,
            coach,
            DateTime::utc_now(),
        )
    }
    fn process_at(
        &mut self,
        game: &str,
        id: i32,
        frame: &TelemetryData,
        input: &ModeInput,
        score: bool,
        duplicate: bool,
        coach: &mut CoachingEngine,
        at: DateTime,
    ) -> Result<(), String> {
        if self.session != 0 && (id != self.session || game != self.game) {
            self.finish(coach)?;
        }
        if id <= 0
            || frame.game_state != GameState::IngamePlaying
            || frame.viewing_other_car
            || !score
        {
            if !duplicate
                || id <= 0
                || frame.game_state != GameState::IngamePlaying
                || frame.viewing_other_car
            {
                self.tick = None;
            }
            return Ok(());
        }
        if self.mode == ModeChoice::Race {
            return Ok(());
        }
        self.now = at;
        self.last_input = input.clone();
        let track = if frame.track_variation.is_empty() {
            frame.track_name.clone()
        } else {
            format!("{} {}", frame.track_name, frame.track_variation)
        };
        if self.session == 0 {
            self.session = id;
            self.feedback = Default::default();
            self.game = game.into();
            self.track = track.clone();
            self.car = frame.car_name.clone();
            self.started = at;
            self.tick = None;
            self.external_ref = pitcrew_services::storage::dotnet::new_guid_n();
            let threshold = if input.beamng { 300.0 } else { 500.0 };
            self.drift.reset();
            self.drift.collision_threshold = threshold;
            self.destruction.reset();
            self.rally.reset();
            self.rally.collision_threshold = threshold;
            self.rally_saved = false;
            self.refresh_reference = true;
        }
        let dt = self.tick.map_or(0.0, |t| seconds(t, at) as f32);
        match self.mode {
            ModeChoice::Drift if self.tick.is_some() => {
                self.drift
                    .update_telemetry(frame, dt, input.proximity, input.damage.as_ref())
            }
            ModeChoice::Destruction => {
                if input.beamng && (1..6).contains(&input.beamng_protocol) && !self.warned_old_link {
                    self.warned_old_link = true;
                    self.messages.push(L::get("ui.beamng.status_outdated"));
                }
                if let Some(stunt) = &input.stunt {
                    self.destruction.update(stunt);
                }
            }
            ModeChoice::Rally => {
                self.refresh_reference |= self.track != track;
                self.track = track;
                self.car.clone_from(&frame.car_name);
                self.update_rally(frame, input, dt, coach)?;
            }
            _ => {}
        }
        self.tick = Some(at);
        self.coach_events(coach);
        Ok(())
    }

    pub fn boundary(
        &mut self,
        f: &TelemetryData,
        i: &ModeInput,
        coach: &mut CoachingEngine,
    ) -> Result<(), String> {
        self.boundary_at(f, i, coach, DateTime::utc_now())
    }
    fn boundary_at(
        &mut self,
        f: &TelemetryData,
        i: &ModeInput,
        coach: &mut CoachingEngine,
        now: DateTime,
    ) -> Result<(), String> {
        if self.mode == ModeChoice::Rally
            && self.session > 0
            && !self.rally_saved
            && i.timed
            && !f.viewing_other_car
            && !matches!(
                f.game_state,
                GameState::IngamePlaying | GameState::FrontEndReplay | GameState::IngameReplay
            )
            && f.laps_completed >= 1
            && f.last_lap_time > 0.0
        {
            let dt = self.tick.map_or(0.0, |t| seconds(t, now) as f32);
            self.now = now;
            self.update_rally(f, i, dt, coach)?;
            self.tick = Some(now);
        }
        Ok(())
    }

    fn update_rally(
        &mut self,
        frame: &TelemetryData,
        input: &ModeInput,
        dt: f32,
        coach: &mut CoachingEngine,
    ) -> Result<(), String> {
        // The tracker can start a new stage in the same game session. Its start
        // does not clear a reference. Refresh it before the first timed split.
        if self.rally.phase() == StageState::Finished && !self.rally_saved {
            self.save_rally()?;
        }
        if self.refresh_reference {
            self.rally.reference = self
                .store
                .get_best_rally_stage(&self.game, &self.track)
                .map_err(|e| e.to_string())?
                .map(|record| RallyReference {
                    splits: record.splits,
                    finish_time: record.stage_time as f32,
                    length: record.stage_length as f32,
                });
            self.refresh_reference = false;
        }
        let (condition, area) = RallyStageTracker::condition_of(frame, input.damage.as_ref());
        let timed = |v| if input.timed { v } else { f32::NAN };
        self.rally.update(RallyFrame {
            dt,
            speed_kmh: frame.speed_kph(),
            stage_time: timed(frame.current_lap_time),
            stage_distance: timed(frame.lap_distance),
            stage_length: if frame.track_length > 0.0 {
                timed(frame.track_length)
            } else {
                f32::NAN
            },
            game_finished: input.timed && frame.laps_completed >= 1,
            finish_time: if frame.last_lap_time > 0.0 {
                timed(frame.last_lap_time)
            } else {
                f32::NAN
            },
            collision_magnitude: frame.last_collision_magnitude,
            condition,
            condition_area: area,
            recoveries: input.recoveries,
        });
        if self
            .events
            .borrow()
            .iter()
            .any(|e| matches!(e,CoachEvent::Rally(r) if r.kind==RallyEventKind::StageStarted))
        {
            self.started = self.now;
            self.rally_saved = false;
            self.external_ref = pitcrew_services::storage::dotnet::new_guid_n();
        }
        self.coach_events(coach);
        if self.rally.phase() == StageState::Finished && !self.rally_saved {
            self.save_rally()?;
        }
        Ok(())
    }

    fn coach_events(&mut self, coach: &mut CoachingEngine) {
        let now = std::time::Instant::now();
        for event in self.events.borrow_mut().drain(..) {
            match event {
                CoachEvent::Drift(e, chains) => {
                    self.feedback.drift(&e, now);
                    if let Some(b) = crate::broadcast::Burst::drift(&e) {
                        self.burst = Some(b);
                    }
                    coach.on_drift_event(&e, chains);
                }
                CoachEvent::Stunt(e) => {
                    self.feedback.stunt(&e, now);
                    self.burst = Some(crate::broadcast::Burst::stunt(&e));
                    coach.on_stunt_event(&e);
                }
                CoachEvent::Rally(e) => {
                    self.feedback.rally(&e, self.rally.condition(), self.rally.condition_area(), now);
                    coach.on_rally_event(&e, &self.rally, &self.last_input.pacenote);
                }
            }
        }
    }

    fn save_rally(&mut self) -> Result<(), String> {
        let s = self.rally.stats();
        self.store
            .save_rally_stage(&RallyStageRecord {
                external_ref: self.external_ref.clone(),
                session_id: self.session,
                game_name: self.game.clone(),
                track_name: self.track.clone(),
                car_name: self.car.clone(),
                stage_time: s.time.into(),
                distance: s.distance.into(),
                stage_length: s.length.into(),
                average_speed_kmh: s.average_speed_kmh.into(),
                top_speed_kmh: s.top_speed_kmh.into(),
                hits: s.hits,
                worst_condition: s.worst_condition as i32,
                game_timed: s.game_timed,
                splits: if s.complete {
                    s.splits.clone()
                } else {
                    Vec::new()
                },
                started_at_utc: self.started,
            })
            .map_err(|e| e.to_string())?;
        self.messages.push(feedback::stage_done(s));
        self.rally_saved = true;
        self.refresh_reference = true;
        Ok(())
    }

    pub fn finish(&mut self, coach: &mut CoachingEngine) -> Result<(), String> {
        if self.session <= 0 {
            return Ok(());
        }
        let duration = seconds(self.started, self.now);
        match self.mode {
            ModeChoice::Drift => {
                let s = self.drift.finish();
                if s.drift_seconds >= 1.0 && s.total_points >= 1.0 {
                    self.store
                        .save_drift_run(&DriftRunRecord {
                            external_ref: self.external_ref.clone(),
                            session_id: self.session,
                            game_name: self.game.clone(),
                            track_name: self.track.clone(),
                            car_name: self.car.clone(),
                            started_at_utc: self.started,
                            total_points: s.total_points.into(),
                            best_chain_points: s.best_chain_points.into(),
                            chains_banked: s.chains_banked,
                            chains_lost: s.chains_lost,
                            transitions: s.transitions,
                            spins: s.spins,
                            hits: s.hits,
                            drift_seconds: s.drift_seconds.into(),
                            duration_seconds: duration.max(s.drift_seconds.into()),
                            average_angle: s.average_angle_deg().into(),
                            max_angle: s.max_angle_deg.into(),
                            max_speed_kmh: s.max_speed_kmh.into(),
                            bonus_points: s.bonus_points.into(),
                            near_misses: s.near_misses,
                            full_360s: s.full_360s,
                            tandem_seconds: s.tandem_seconds.into(),
                            closest_wall: s.closest_wall.into(),
                            parts_lost: s.parts_lost,
                            crashes: s.crashes,
                            damage_points: s.damage_points.into(),
                        })
                        .map_err(|e| e.to_string())?;
                    self.messages.push(L::get_args("ui.drift.run_saved", &[
                        feedback::points(s.total_points).into(),
                        feedback::points(s.best_chain_points).into(),
                    ]));
                }
            }
            ModeChoice::Destruction => {
                let s = self.destruction.finish();
                if s.total_points() >= 1.0 {
                    let best = self
                        .store
                        .get_best_destruction_total(&self.track, &self.game)
                        .map_err(|e| e.to_string())?;
                    self.store
                        .save_destruction_run(&DestructionRunRecord {
                            external_ref: self.external_ref.clone(),
                            session_id: self.session,
                            game_name: self.game.clone(),
                            track_name: self.track.clone(),
                            car_name: self.car.clone(),
                            started_at_utc: self.started,
                            destruction_points: s.destruction_points.into(),
                            style_points: s.style_points.into(),
                            best_combo_points: s.best_combo_points.into(),
                            tricks: s.tricks,
                            jumps: s.jumps,
                            flips: s.backflips + s.frontflips,
                            rolls: s.barrel_rolls,
                            parts_lost: s.parts_lost,
                            crushes: s.crushes,
                            damage_dealt: s.damage_dealt.into(),
                            cars_wrecked: s.cars_wrecked,
                            rollovers: s.rollovers,
                            longest_air: s.longest_air_seconds.into(),
                            highest_air: s.highest_air_meters.into(),
                            max_destruction: s.max_destruction.into(),
                            duration_seconds: duration.max(s.seconds.into()),
                        })
                        .map_err(|e| e.to_string())?;
                    self.messages.push(L::get_args("ui.destruction.run_saved", &[
                        feedback::points(s.destruction_points).into(),
                        feedback::points(s.style_points).into(),
                        feedback::points(s.best_combo_points).into(),
                    ]));
                    let total = f64::from(s.destruction_points) + f64::from(s.style_points);
                    let record = feedback::record(total, best);
                    coach.on_destruction_run_finished(record.is_some(), s.cars_wrecked);
                    self.messages.extend(record);
                }
            }
            ModeChoice::Rally
                if self.rally.phase() == StageState::Finished && !self.rally_saved =>
            {
                self.save_rally()?;
            }
            _ => {}
        }
        self.coach_events(coach);
        self.session = 0;
        self.tick = None;
        Ok(())
    }
}
fn seconds(from: DateTime, to: DateTime) -> f64 {
    (to.ticks - from.ticks) as f64 / TICKS_PER_SECOND as f64
}

#[cfg(test)]
mod tests;
