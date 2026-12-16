//! The local desktop drive. SessionRecorder owns the live/replay and lap verdicts.
//! Its hooks feed the same session and lap boundaries to the delta, Jack, Carlo and Fred.

mod talk;
mod ai_laps;
mod history;
use std::{cell::RefCell, collections::VecDeque, rc::Rc, sync::Arc};

use pitcrew_core::{
    models::{SessionState, TelemetryData},
    timing::{DeltaMode, DeltaTimer},
};
use pitcrew_services::{
    analysis::CornerDetectionService,
    engine::{stand_ins::TtsService, CoachingEngine, EngineEvent, TextOnlySpeech},
    logging::AppLog,
    phrases::{CornerCoachPhrases, ResponseManager},
    race::{session_recorder::RecorderHooks, ParticipantTracker, SessionRecorder},
    storage::LocalTelemetryStore,
};

// Recorder hooks run synchronously inside frame(). Dispatch their transitions immediately
// afterwards, before processing this frame's distance or letting the coaches inspect it.
enum Transition {
    Start(Box<TelemetryData>),
    Lap {
        time: f32,
        best: f32,
        completed: i32,
        stored: i32,
        valid: bool,
        first: bool,
    },
    IncompleteLap(f32),
    Setup {
        bias: f32,
        pressures: [f32; 4],
        wings: [f32; 2],
        anti_lock: i32,
        traction: i32,
    },
    End(i32),
    Clear,
}

#[derive(Clone, Default)]
struct RecordingHooks(Rc<RefCell<Vec<Transition>>>);

impl RecorderHooks for RecordingHooks {
    fn log(&mut self, action: &str, detail: &str) {
        AppLog::sync().append(&format!("{action}: {detail}\n"));
    }
    fn session_starting(&mut self, _: &TelemetryData) {}
    fn session_started(&mut self, frame: &TelemetryData, _: i32) {
        self.0
            .borrow_mut()
            .push(Transition::Start(Box::new(frame.clone())));
    }
    fn lap_saved(&mut self, t: &TelemetryData, stored: i32, valid: bool, first: bool) {
        self.0.borrow_mut().push(Transition::Lap {
            time: t.last_lap_time,
            best: t.best_lap_time,
            completed: t.laps_completed,
            stored,
            valid,
            first,
        });
    }
    fn lap_count_changed_unsaved(&mut self, t: &TelemetryData) {
        self.0
            .borrow_mut()
            .push(Transition::IncompleteLap(t.last_lap_time));
    }
    fn setup_saved(&mut self, t: &TelemetryData) {
        self.0.borrow_mut().push(Transition::Setup {
            bias: t.brake_bias,
            pressures: t.tyre_pressure,
            wings: t.wings,
            anti_lock: t.anti_lock_setting,
            traction: t.traction_control_setting,
        });
    }
    fn session_closing(&mut self) {}
    fn session_ending(&mut self, id: i32) {
        self.0.borrow_mut().push(Transition::End(id));
    }
    fn session_ended(&mut self, _: i32, _: i32) {}
    fn session_cleared(&mut self) {
        self.0.borrow_mut().push(Transition::Clear);
    }
    fn telemetry_saved(&mut self, _: i32) {}
}

use crate::modes::{ModeChoice, ModeController, ModeInput, ModeSnapshot};

pub struct Drive<'a> {
    pub experiment:Option<crate::experiments::Link>,
    game: &'static str,
    ai_laps:Option<pitcrew_core::championship::AiLapLog>,
    store: &'a Arc<LocalTelemetryStore>,
    history:Option<history::History>,
    recorder: SessionRecorder,
    modes: ModeController,
    hooks: RecordingHooks,
    coach: CoachingEngine,
    speech: Arc<dyn TtsService>,
    cues: Arc<pitcrew_services::audio::CueOutput>,
    brake_sound: bool,
    last_brake_frame: Option<std::time::Instant>,
    cue_language: Option<String>,
    field: Rc<ParticipantTracker>,
    corners: CornerDetectionService<'a>,
    tracking_corners: bool,
    timer: DeltaTimer,
    hud_fuel: pitcrew_core::fuel_model::FuelModel,
    archive:crate::measurements::references::CoachReferences,
    references: crate::reference::References,
    pub reference_choice: crate::reference::Choice,
    recent: VecDeque<pitcrew_services::ai::CoachLine>,
    broadcast_lines:VecDeque<String>,
    mirror: crate::broadcast::Mirror,
    pub(crate) engineering:crate::engineering::Run,
}

impl<'a> Drive<'a> {
    pub fn new(
        game: &'static str,
        store: &'a Arc<LocalTelemetryStore>,
        responses: Arc<ResponseManager>,
    ) -> Self {
        Self::with_speech(game, store, responses, Arc::new(TextOnlySpeech))
    }

    pub fn with_speech<T: TtsService + 'static>(
        game: &'static str,
        store: &'a Arc<LocalTelemetryStore>,
        responses: Arc<ResponseManager>,
        speech: Arc<T>,
    ) -> Self {
        let field = Rc::new(ParticipantTracker::new());
        let cues = Arc::new(pitcrew_services::audio::CueOutput::new(speech.clone()));
        let mut coach = CoachingEngine::new(responses.clone(), speech.clone());
        coach.init_corner_coach(Arc::new(CornerCoachPhrases::new(responses)), cues.clone());
        coach.set_participant_tracker(field.clone());
        let hooks = RecordingHooks::default();
        Self {
            game,
            ai_laps:None,
            store,
            experiment:None,
            modes: ModeController::new(store.clone()),
            recorder: SessionRecorder::new(
                store.clone(),
                Box::new(move || game.into()),
                Box::new(hooks.clone()),
            ),
            hooks,
            coach,
            speech,
            cues,
            brake_sound: false,
            mirror: Default::default(),
            last_brake_frame: None,
            cue_language: None,
            field,
            corners: CornerDetectionService::new(store),
            tracking_corners: false,
            timer: DeltaTimer::new(),
            hud_fuel: Default::default(),
            archive:Default::default(),
            references: Default::default(),
            reference_choice: Default::default(),
            history:None,
            recent: VecDeque::new(),
            broadcast_lines:Default::default(),
            engineering:crate::engineering::Run::new(store),
        }
    }

    pub(crate) fn engine(&self) -> &CoachingEngine { &self.coach }
    pub(crate) fn jack_evidence(&self)->Option<Arc<pitcrew_services::engine::jack_evidence::Card>> {self.coach.jack_evidence()}
    pub(crate) fn first_ride_focus(&self)->(bool,usize) {self.jack_evidence().map_or((false,0),|e|(true,e.since))}
    pub(crate) fn engine_mut(&mut self) -> &mut CoachingEngine { &mut self.coach }
    pub fn configure_garage(&mut self, profile:&std::path::Path) {
        self.coach.carlo_overrides_path=profile.join("carlo_setup_overrides.json");
        self.coach.setup_screens=Some(Box::new(crate::garage::Watcher::new(profile)));
    }
    fn recording_transitions(&mut self) {
        for event in self.hooks.0.take() {
            match event {
                Transition::Start(frame) => {
                    self.ai_laps=ai_laps::start(self.game,self.session_id());
                    self.recent.clear();
                    self.archive.reset();
                    self.references.reset();
                    self.timer.reset(frame.track_length, false);
                    self.hud_fuel = Default::default();
                    if let Some(state)=&self.experiment{state.lock().unwrap_or_else(std::sync::PoisonError::into_inner).prepare(&mut self.coach);}
                    self.coach.on_session_start(&frame, self.game);
                    self.engineering.start(self.store,&mut self.coach,self.game,self.recorder.session_id(),&frame);
                    self.cue_language = self
                        .speech
                        .speech_available()
                        .then(|| self.speech.language());
                    let id=self.session_id();
                    self.history=Some(history::History::start(self.store,self.game,&frame,id,&mut self.coach));
                    self.field.start_session(
                        frame.track_length,
                        frame.session_state == SessionState::Race,
                    );
                    self.tracking_corners = match self.corners.start_session(
                        &frame.track_name,
                        &frame.track_variation,
                        frame.track_length,
                    ) {
                        Ok(()) => true,
                        Err(err) => {
                            AppLog::sync().append(&format!("Corner detection: {err}\n"));
                            false
                        }
                    };
                }
                Transition::Lap {
                    time,
                    best,
                    completed,
                    stored,
                    valid,
                    first,
                } => {
                    self.timer.lap_completed(time, valid, true);
                    if !first {
                        self.coach.on_lap_completed(time, best, completed, valid);
                        if self.tracking_corners {
                            if let Err(err) = self.corners.on_lap_completed(stored) {
                                AppLog::sync().append(&format!("Corner passes: {err}\n"));
                            }
                        }
                    }
                }
                Transition::IncompleteLap(time) => self.timer.lap_completed(time, false, false),
                Transition::Setup {
                    bias,
                    pressures,
                    wings,
                    anti_lock,
                    traction,
                } => {
                    self.coach.on_setup_received(
                        bias, &pressures, wings[0], wings[1], anti_lock, traction,
                    );
                }
                Transition::End(id) => {
                    self.ai_laps=None;
                    if let Err(e)=crate::sessions::overview::rated_finish(self.store,id){AppLog::sync().append(&format!("{e}\n"));}

                    let note = self.coach.memory_note();
                    self.store.save_coach_note(
                        id,
                        note.finish_rank,
                        note.grid_rank,
                        note.field_size,
                        note.class_name.as_deref(),
                        note.setup_step.as_deref(),
                    );
                }
                Transition::Clear => {
                    if let Some(state) = &self.experiment {
                        state.lock().unwrap_or_else(std::sync::PoisonError::into_inner).finish();
                        self.coach.set_experiment(None, false, false);
                    }
                    self.last_brake_frame = None;
                    self.cues.stop_brakes();
                    self.history=None;
                    self.engineering.end();
                    self.tracking_corners = false;
                    self.archive.reset();
                    self.references.reset();
                    self.timer.reset(0.0, false);
                    self.hud_fuel = Default::default();
                }
            }
        }
    }

    #[cfg(test)]
    pub fn tick(&mut self, frame: &TelemetryData) {
        self.tick_with_mode(frame, &ModeInput::default(), ModeChoice::Auto)
            .unwrap();
    }

    pub fn set_coaches(&mut self, settings: &crate::coach_controls::CoachControls) {
        settings.apply(&mut self.coach);
        self.brake_sound = settings.beeps();
        self.cues.set_brake_beep_volume(settings.beep_volume as f32 / 100.);
        if !self.brake_sound {
            self.cues.stop_brakes();
        }
    }

    pub fn preview_brake_beep(&self) {
        self.cues.preview_brake_beep();
    }

    pub fn brake_meter(&self) -> Option<pitcrew_core::coaching::BrakeMeterState> {
        // Keep the bar steady across duplicate samples, never frozen on a stalled feed.
        self.last_brake_frame.filter(|t| t.elapsed() < std::time::Duration::from_millis(500))?;
        self.coach.brake_meter_now()
    }

    fn brake_frame(&mut self, frame: &TelemetryData) {
        let quality = self.recorder.live_filter();
        if !quality.live() || quality.teleport() || frame.pit_mode != pitcrew_core::models::PitMode::None {
            self.last_brake_frame = None;
            if self.brake_sound {
                self.cues.stop_brakes();
            }
            return;
        }
        if quality.fresh() {
            self.last_brake_frame = Some(std::time::Instant::now());
        }
        if self.brake_sound {
            let counts = self.coach.take_brake_beeps();
            // The coach can schedule a count between two LMU distance samples.
            // Repeated samples alone must not keep a continuous tone alive.
            if quality.fresh() || !counts.is_empty() {
                self.cues.brake_frame(&counts, self.coach.brake_beep_interval());
            }
        }
    }

    pub fn fuel_model(&self) -> Option<&pitcrew_core::fuel_model::FuelModel> {
        (self.session_id() > 0 && !self.recorder.live_filter().not_player()).then_some(&self.hud_fuel)
    }

    pub fn fuel_litres(f: &TelemetryData) -> Option<f32> {
        let amount = f.fuel_liters();
        (f.fuel_capacity > 0. && f.fuel_level >= 0. && amount.is_finite()).then_some(amount)
    }

    pub fn recordable_frame(&self) -> bool {
        self.recorder.live_filter().recordable()
    }

    pub fn broadcast_view(&mut self, glow: bool) -> crate::broadcast::View {
        crate::broadcast::View::from_engine(
            &self.coach,
            &self.broadcast_lines,
            self.modes.burst.clone().filter(|b| b.visible()),
            self.mirror.update(&self.coach, glow && !self.recorder.live_filter().not_player()),
        )
    }
    pub fn take_mode_messages(&mut self) -> Vec<String> {
        self.modes.take_messages()
    }

    pub fn mode_snapshot(&self) -> ModeSnapshot {
        self.modes.snapshot()
    }

    pub fn tick_with_mode(
        &mut self,
        frame: &TelemetryData,
        input: &ModeInput,
        choice: ModeChoice,
    ) -> Result<(), String> {
        if self.session_id() > 0 {
            let language = self
                .speech
                .speech_available()
                .then(|| self.speech.language());
            if language != self.cue_language {
                if language.is_some() {
                    if let Some(coach) = self.coach.corner_coach() {
                        coach.output().prepare_cues();
                    }
                }
                self.cue_language = language;
            }
        }
        if let Some(state)=&self.experiment{state.lock().unwrap_or_else(std::sync::PoisonError::into_inner).cancel_if_left(&mut self.coach);}
        if self.session_id()>0{self.engineering.apply(&mut self.coach);}
        let watching = self.coach.update_replay_viewing(frame, self.game);
        self.recorder.classify(frame, watching);
        let mut mode_result;
        if watching {
            mode_result = self.modes.process(
                self.game,
                self.session_id(),
                frame,
                input,
                false,
                false,
                &mut self.coach,
            );
            self.recorder.hold_for_replay();
        } else {
            self.coach.update_spotter(frame);
            self.coach.watch_setup_screen(frame, self.game);
            mode_result = self.modes.apply(choice, input, &mut self.coach);
            if mode_result.is_ok() && !self.recorder.live_filter().not_player() {
                mode_result = self.modes.boundary(frame, input, &mut self.coach);
            }
            let player_frame = self.recorder.frame(frame);
            self.recording_transitions();
            if player_frame {
                if self.recorder.live_filter().fresh() {ai_laps::frame(&mut self.ai_laps,self.store,frame);}
                self.references.observe(
                    self.store,
                    &mut self.timer,
                    &self.reference_choice,
                    self.recorder.session_id(),
                    self.game,
                    frame,
                );
                self.archive.observe(&mut self.coach,self.reference_choice.api(),self.recorder.session_id(),self.game,frame);
                self.timer.set_track_length(frame.track_length);
                self.timer.frame(frame.lap_distance, frame.current_lap_time);
                if self.history.as_mut().is_some_and(|h|h.reload_for_weather(frame.rain_density>0.05,&mut self.coach)) {
                    self.history=Some(history::History::start(self.store,self.game,frame,self.session_id(),&mut self.coach));
                }
                if let Some(history)=self.history.as_mut(){history.poll(&mut self.coach,self.store,self.game,self.recorder.track_name(),self.recorder.track_variation());}
                self.field.update(frame, &mut self.coach.tracker_events());
                self.coach.analyze_telemetry(frame);
                self.recorder.end_if_in_menu(frame);
                self.recording_transitions();
            }
            if mode_result.is_ok() {
                let quality = self.recorder.live_filter();
                mode_result = self.modes.process(
                    self.game,
                    self.session_id(),
                    frame,
                    input,
                    quality.recordable(),
                    quality.live() && !quality.teleport() && !quality.fresh(),
                    &mut self.coach,
                );
            }
            if self.tracking_corners && self.recorder.live_filter().recordable() {
                self.corners.process_telemetry(frame);
            }
            self.recorder.capture_setup_if_due(frame);
            self.recording_transitions();
            self.recorder.save_telemetry_if_live(frame);
        }
        self.brake_frame(frame);
        self.collect_events();
        if self.session_id()>0 && self.recordable_frame(){
            // The HUD keeps measuring even when Carlo is switched off.
            if let Some(amount) = Self::fuel_litres(frame) {
                self.hud_fuel.update_in_pit_lane(
                    amount,
                    frame.laps_completed,
                    if frame.last_lap_time.is_finite() { frame.last_lap_time } else { 0. },
                    frame.pit_mode != pitcrew_core::models::PitMode::None,
                );
            }
            self.engineering.observe(self.store,&self.coach,frame);
        }
        mode_result
    }

    fn collect_events(&mut self) -> Option<(String, String)> {
        let mut reply = None;
        for event in self.coach.take_events() {
            match event {
                EngineEvent::Experiment(_)=>{if let Some(state)=&self.experiment{state.lock().unwrap_or_else(std::sync::PoisonError::into_inner).progress(&self.coach);}},
                EngineEvent::ExperimentDone(o)=>{if let Some(state)=&self.experiment{state.lock().unwrap_or_else(std::sync::PoisonError::into_inner).done(&self.coach,&o);}},
                EngineEvent::CoachFocus{turn,kind,rung} if self.session_id()>0=>{
                    self.store.save_coach_focus(self.game,self.recorder.track_name(),self.recorder.track_variation(),self.recorder.car_name(),self.session_id(),turn,&format!("{kind:?}"),rung as i32);
                }
                EngineEvent::CarloMeasurement(h)=>self.engineering.measured(self.store,&h),
                EngineEvent::CarloStrategy(s)=>self.engineering.strategy(s),
                EngineEvent::CarloSetupAdvice(a)=>self.engineering.advice(&a,&self.coach),
                EngineEvent::CoachMessage { persona, message } => {
                    if persona=="Fred"{crate::broadcast::remember(&mut self.broadcast_lines,&message);}
                    if self.recent.len() == 32 {
                        self.recent.pop_front();
                    }
                    let at=std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap_or_default().as_secs_f64();
                    self.recent.push_back(pitcrew_services::ai::CoachLine{at,coach:persona,text:message});reply=self.latest_message();
                }
                EngineEvent::SyncLog(line)
                | EngineEvent::Awareness(line)
                | EngineEvent::Spotter(line) => {
                    AppLog::sync().append(&format!("{line}\n"));
                }
                EngineEvent::CornerMapReady(map) if self.recorder.session_id() > 0 => {
                    self.store.save_coach_track_map(
                        self.game,
                        self.recorder.track_name(),
                        self.recorder.track_variation(),
                        &map,
                    );
                }
                _ => {}
            }
        }
        reply
    }

    pub fn latest_message(&self) -> Option<(String, String)> {
        self.recent.back().map(|l|(l.coach.clone(),l.text.clone()))
    }
    pub fn session_id(&self) -> i32 {
        self.recorder.session_id()
    }
    pub fn effective_delta_mode(&self) -> DeltaMode {
        self.timer.effective(self.reference_choice.mode())
    }
    pub fn delta(&self) -> Option<f32> {
        if self.recorder.live_filter().live() {
            self.timer.delta(self.references.selected())
        } else {
            None
        }
    }

    pub fn finish(&mut self) {
        if let Err(message) = self.modes.finish(&mut self.coach) {
            AppLog::sync().append(&format!("{message}\n"));
        }
        self.recorder.end_session();
        self.recording_transitions();
    }
}

impl Drop for Drive<'_> {
    fn drop(&mut self) {
        if self.session_id() > 0 {
            self.finish();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use pitcrew_core::{
        championship::DotNetRandom,
        models::{GameState, RaceState},
    };
    use std::cell::Cell;

    #[test]
    fn driving_saves_complete_laps_and_replays_leave_the_recording_alone() {
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(LocalTelemetryStore::new());
        assert!(
            store.initialize(dir.path().to_str()),
            "{:?}",
            store.last_init_error()
        );
        let responses = Arc::new(ResponseManager::new(DotNetRandom::new(1)));
        let mut drive = Drive::new("Automobilista 2", &store, responses);
        let now = Rc::new(Cell::new(0.0));
        let utc = now.clone();
        drive.recorder.utc_now = Box::new(move || utc.get());
        let wall = now.clone();
        drive.recorder.now = Box::new(move || wall.get());
        let mut frame = TelemetryData {
            game_state: GameState::IngamePlaying,
            session_state: SessionState::Race,
            player_name: "Player".into(),
            race_state: RaceState::Racing,
            track_name: "Test circuit".into(),
            track_variation: "GP".into(),
            car_name: "Test GT3".into(),
            car_class: "GT3".into(),
            track_length: 1000.0,
            speed: 25.0,
            fuel_level: 0.8,
            fuel_capacity: 90.0,
            ..Default::default()
        };
        // At 25 m/s a lap is forty seconds. The recorder sees game time and elapsed
        // real time advance together and can certify all three as laps driven live.
        for second in 0..=125 {
            now.set(10_000.0 + f64::from(second));
            frame.laps_completed = second / 40;
            frame.fuel_level = (72. - second as f32 * 0.05) / frame.fuel_capacity;
            frame.current_lap = frame.laps_completed + 1;
            frame.lap_distance = ((second % 40) * 25) as f32;
            frame.current_lap_time = (second % 40) as f32;
            frame.sequence_number += 1;
            if second >= 40 {
                frame.last_lap_time = 40.0;
                frame.best_lap_time = 40.0;
            }
            frame.participants = ["Player", "Opponent"].iter().enumerate().map(|(index,name)| {
                pitcrew_core::models::ParticipantData {
                    name: name.to_string(), is_active:true, car_class:"GT3".into(),
                    laps_completed:frame.laps_completed, race_position:index as i32+1, race_state:frame.race_state,
                    last_lap_time:if frame.laps_completed>0 { 40.0+0.01*frame.laps_completed as f32 } else {0.0},
                    ..Default::default()
                }
            }).collect();
            drive.tick(&frame);
        }
        let id = drive.session_id();
        assert!(id > 0);
        assert!(drive.delta().is_some_and(|d| d.abs() < 0.01));
        let fuel = drive.fuel_model().unwrap();
        assert!((fuel.laps_till_empty(20.) - 10.).abs() < 0.001);
        assert!((fuel.seconds_till_empty(20.) - 400.).abs() < 0.01);
        let count = drive.recorder.record_count;
        now.set(now.get() + 1.0);
        frame.current_lap_time += 1.0;
        frame.lap_distance += 25.0;
        frame.sequence_number += 1;
        drive.tick(&frame);
        assert_eq!(drive.recorder.record_count, count + 1);
        // Same frame again: all data is frozen.
        drive.tick(&frame);
        assert_eq!(drive.recorder.record_count, count + 1);

        frame.game_state = GameState::IngameReplay;
        frame.laps_completed = 30;
        for opponent in &mut frame.participants {
            opponent.laps_completed+=1;
            opponent.last_lap_time=80.0;
        }
        frame.sequence_number += 1;
        drive.tick(&frame);
        assert_eq!(drive.session_id(), id);
        assert!(drive.fuel_model().is_none());
        assert_eq!(drive.delta(), None);
        assert_eq!(drive.recorder.record_count, count + 1);
        drive.finish();
        drive.finish();
        assert_eq!(drive.session_id(), 0);
        assert!(drive.fuel_model().is_none());
        assert_eq!(drive.delta(), None);
        let sessions = store.get_unsynced_sessions().unwrap();
        assert_eq!(sessions.len(), 1);
        assert!(sessions[0].ended_at.is_some());
        assert_eq!(store.get_unsynced_lap_times(id).unwrap().len(), 3);
        let conn=store.create_read_connection().unwrap();
        let count_for = |sql:&str| conn.query_row(sql, [id], |row| row.get::<_, i32>(0)).unwrap();
        assert_eq!(count_for("SELECT count(*) FROM ai_laps WHERE session_id=?1"),6);
        assert_eq!(count_for("SELECT count(*) FROM ai_laps WHERE session_id=?1 AND driver_name='Opponent' AND is_player=0"),3);
        assert_eq!(count_for("SELECT count(*) FROM ai_duels WHERE session_id=?1 AND attacker='Opponent' AND defender='Player'"),2);
        assert_eq!(
            store.get_unsynced_telemetry(id, 500).unwrap().len(),
            (count + 1) as usize
        );

        // A replay arriving with no open session must not create one either.
        drive.tick(&frame);
        assert_eq!(drive.session_id(), 0);
        assert_eq!(store.get_unsynced_sessions().unwrap().len(), 1);
    }
}
