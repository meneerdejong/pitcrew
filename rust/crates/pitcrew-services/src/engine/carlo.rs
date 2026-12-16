//! Port of `CoachingEngine.Carlo.cs`: Carlo as race engineer (`RaceEngineer`): setup advice at the moment you can do
//! something with it, the fuel plan for the race, and the strategy during the race. Here he is hung on the telemetry
//! and the voice.
//!
//! Carlo also gets frames while the game is in the menu or the garage: there, when you go and change the setup, his
//! advice makes sense.
//!
//! His messages go through a queue of their own. A stop call may not wait for the ordinary 12 seconds between coaches,
//! but he never talks through Jack's count-down and a message that has waited too long lapses.
//!
//! The C# statics `CarloOverridesPath`, `CarloSetupScreensPath` and `SetupScreenPictures` are the engine's
//! `carlo_overrides_path` and the [`SetupScreenWatcher`](super::stand_ins::SetupScreenWatcher) it is given.

use std::sync::Arc;

use pitcrew_core::models::tyre_wear_scale;
use pitcrew_core::models::{GameState, PitMode, PitSchedule, RaceState, SessionState, TelemetryData, YellowFlagState};
use pitcrew_core::setup::{
    setup_capabilities, setup_capability_seed, setup_catalog, setup_file_reader, setup_overrides, Axle, CarSetupProfile, SetupAdvice,
    SetupCapabilityCar, SetupCapabilitySource, SetupCapabilityState, SetupOptionRow, SetupParam,
};
use pitcrew_core::strategy::{
    EngineerCar, EngineerHistory, EngineerMessage, EngineerOutput, EngineerSample, EngineerSession, EngineerValue, PitPhase, RaceEngineer,
    RacePlan, StrategySnapshot,
};
use pitcrew_core::coaching::SpeechTopics;

use crate::phrases::CarloPhrases;

use super::core::{lock, Core, EngineEvent, SharedCore, MIN_MESSAGE_INTERVAL};
use super::corner_coach::corner_name_in;
use super::CoachingEngine;

/// `IEngineerOutput` of the engine: where the race engineer talks to.
pub struct CarloOutput {
    core: SharedCore,
}

impl EngineerOutput for CarloOutput {
    fn say(&mut self, message: EngineerMessage) {
        lock(&self.core).enqueue_carlo(message);
    }

    /// `PublishCarloAdvice`: setup advice to the screen, also in the old form (a list of texts on Carlo's page).
    fn advice_ready(&mut self, advice: &SetupAdvice) {
        let phrases = {
            let mut core = lock(&self.core);
            core.emit(EngineEvent::CarloSetupAdvice(advice.clone()));
            core.carlo_phrases.clone()
        };
        let Some(phrases) = phrases.filter(|_| advice.changes.len() + advice.checks.len() > 0) else {
            return;
        };
        let lines: Vec<(String, String)> = advice
            .changes
            .iter()
            .map(|c| ("ce_change".to_string(), format!("{}. {}.", phrases.reason(c), phrases.describe(c))))
            .chain(advice.checks.iter().map(|c| ("ce_ok".to_string(), format!("✓ {}", phrases.check_text(c)))))
            .collect();
        lock(&self.core).emit(EngineEvent::PitSetupAdvice(lines));
    }

    fn strategy_ready(&mut self, snapshot: &StrategySnapshot) {
        lock(&self.core).emit(EngineEvent::CarloStrategy(snapshot.clone()));
    }

    /// Also in sync.log, which a bug report carries: what Carlo knew is the first question when his advice was off.
    fn log(&mut self, text: &str) {
        lock(&self.core).sync_log(format!("Carlo: {text}"));
    }
}

impl Core {
    /// `EnqueueCarlo`.
    pub(super) fn enqueue_carlo(&mut self, message: EngineerMessage) {
        if !self.carlo_enabled || self.engineer_silent || message.phrases.is_empty() {
            return;
        }
        // A newer call about the same replaces the old one ("box in lap 12" -> "box, box").
        if !message.topic.is_empty() && !message.topic.starts_with("setup") {
            self.carlo_queue.retain(|(queued, _)| queued.topic != message.topic);
        }
        let now = self.coach_now_f32();
        self.carlo_queue.push((message, now));
    }
}

/// `EngineerSessionFor`.
fn engineer_session_for(s: SessionState) -> EngineerSession {
    match s {
        SessionState::Practice | SessionState::Test => EngineerSession::Practice,
        SessionState::Qualify => EngineerSession::Qualify,
        SessionState::TimeAttack => EngineerSession::TimeTrial,
        SessionState::FormationLap => EngineerSession::Formation,
        SessionState::Race => EngineerSession::Race,
        _ => EngineerSession::Other,
    }
}

impl CoachingEngine {
    pub fn engineer(&self) -> Option<&RaceEngineer<CarloOutput>> {
        self.engineer.as_ref()
    }

    pub fn carlo_phrases(&self) -> Option<&Arc<CarloPhrases>> {
        self.carlo_phrases.as_ref()
    }

    /// One line of the setup options on Carlo's tab: saved for this car, in Carlo's picture of it from the next
    /// frame, and shared with the other drivers' knowledge of the car when the driver is signed in. Returns false
    /// when there is no car to save it for.
    pub fn set_setup_option(&mut self, row: &SetupOptionRow, available: bool, low: &str, high: &str) -> bool {
        let Some(car) = self.engineer.as_ref().and_then(|e| e.car()).filter(|car| !car.car.trim().is_empty()) else {
            return false;
        };
        setup_overrides::set_option(&self.carlo_overrides_path, &car.car, row.param, row.axle, available, low, high);
        self.setup_options_edited = true;
        if let Some(service) = self.setup_capabilities.as_ref().filter(|s| s.is_signed_in()) {
            if let Some(identity) = SetupCapabilityCar::from(&car.game, &car.car, &car.car_class) {
                let axles = setup_capabilities::axles(row.param);
                let wanted: Vec<Axle> = if row.axle == Axle::Both { axles.to_vec() } else { vec![row.axle] };
                for axle in wanted {
                    if axles.contains(&axle) {
                        let state = if available { SetupCapabilityState::Adjustable } else { SetupCapabilityState::Fixed };
                        service.set(&identity, row.param, axle, state);
                    }
                }
            }
        }
        true
    }

    pub(super) fn ensure_engineer(&mut self) {
        if self.engineer.is_some() {
            return;
        }
        let mut phrases = CarloPhrases::new(self.responses.clone());
        let map = self.map_share.clone();
        phrases.place_name = Some(Box::new(move |distance| {
            let map = map.lock().unwrap_or_else(std::sync::PoisonError::into_inner).clone();
            corner_name_in(map.as_ref(), distance)
        }));
        let phrases = Arc::new(phrases);
        self.core().carlo_phrases = Some(phrases.clone());
        self.carlo_phrases = Some(phrases);
        let mut engineer = RaceEngineer::new(CarloOutput { core: self.core.clone() });
        let core = self.core.clone();
        engineer.measurement_updated =
            Some(Box::new(move |history: &EngineerHistory| lock(&core).emit(EngineEvent::CarloMeasurement(history.clone()))));
        self.engineer = Some(engineer);
    }

    /// The player's race plan (or from the championship calendar).
    pub fn set_race_plan(&mut self, plan: &RacePlan) {
        self.ensure_engineer();
        if let Some(engineer) = self.engineer.as_mut() {
            engineer.set_plan(plan);
        }
    }

    /// What Carlo already knows from earlier this weekend or earlier sessions on this track.
    pub fn set_carlo_history(&mut self, history: Option<EngineerHistory>) {
        self.ensure_engineer();
        if let Some(engineer) = self.engineer.as_mut() {
            engineer.set_history(history);
        }
    }

    /// The current strategy as text, for the AI chat with Carlo.
    pub fn carlo_strategy_context(&self) -> String {
        self.engineer.as_ref().and_then(|e| e.latest_snapshot()).map(|s| s.summary_english.clone()).unwrap_or_default()
    }

    /// From `on_session_start`.
    pub(super) fn start_race_engineer(&mut self, t: &TelemetryData, game_name: &str) {
        self.ensure_engineer();
        self.jack_evidence=Default::default();
        self.setup_trial = Default::default();
        self.core().carlo_queue.clear();
        // A plan made by hand belongs to the race it was made for. The app drops it when the track or the game
        // changes; this is the same rule for a host that does not (and before the app's own plan arrives).
        let key = RacePlan::race_key(Some(game_name), Some(&t.track_name), Some(&t.track_variation));
        let profile = self.car_profile(game_name, t);
        let Some(engineer) = self.engineer.as_mut() else {
            return;
        };
        let (plan_here, plan_changed, plan_dropped) = engineer.plan().for_race(&key);
        if plan_changed {
            if plan_dropped {
                let line = format!(
                    "Carlo: the race plan was made for another race and is not used here ({})",
                    engineer.plan().describe()
                );
                lock(&self.core).awareness(line);
            }
            engineer.set_plan(&plan_here);
        }
        engineer.start_session(game_name, &t.track_name, &t.car_name, &t.car_class, engineer_session_for(t.session_state));
        engineer.set_car(profile);
    }

    /// What this car can adjust: from the game's setup file when there is one (LMU, AC), else from the class table.
    pub(super) fn car_profile(&self, game: &str, t: &TelemetryData) -> CarSetupProfile {
        let from_file = if setup_catalog::is_lmu(game) {
            setup_file_reader::read_lmu_current(&t.car_name, &t.car_class)
        } else if setup_catalog::is_ac(game) {
            setup_file_reader::read_ac(&t.car_name)
        } else {
            None
        };

        let mut profile = setup_catalog::for_car(
            game,
            &t.car_name,
            &t.car_class,
            from_file.as_ref(),
            t.anti_lock_setting > 0,
            t.traction_control_setting > 0,
            None,
        );
        let key = SetupCapabilityCar::from(game, &t.car_name, &t.car_class);
        if let Some(car) = &key {
            if let Some(service) = &self.setup_capabilities {
                service.apply(&mut profile, car, false);
            }
            if from_file.is_none() {
                setup_capabilities::apply(&mut profile, SetupCapabilitySource::Research, setup_capability_seed::for_car(car));
            }
        }
        setup_overrides::apply(&mut profile, &self.carlo_overrides_path);
        // AMS2 and RaceRoom: what their setup screen showed for this car, over the class table.
        if let (None, Some(screen_car), Some(screens)) = (&from_file, &key, &self.setup_screens) {
            if setup_catalog::is_ams2(game) || setup_catalog::is_race_room(game) {
                let allow_legacy = !setup_catalog::is_race_room(game)
                    || self.race_room_unique_car_name.as_ref().is_some_and(|unique| unique(&screen_car.car));
                if let Some(from_screen) = screens.memory().apply(&profile, game, &screen_car.car, &screen_car.car_class, allow_legacy) {
                    profile = from_screen;
                }
            }
        }
        if let (Some(own_car), Some(service)) = (&key, &self.setup_capabilities) {
            service.apply(&mut profile, own_car, true);
        }
        // The ticks on Carlo's tab last: what the driver sees in the garage is the car (SetupOptions).
        setup_overrides::apply_options(&mut profile, &self.carlo_overrides_path);
        profile
    }

    /// Every frame, also in the menu and the garage.
    pub(super) fn update_race_engineer(&mut self, t: &TelemetryData) {
        if self.engineer.is_none() || self.drift_mode {
            return;
        }
        if !matches!(t.game_state, GameState::IngamePlaying | GameState::IngamePaused | GameState::IngameInMenuTimeTicking) {
            return;
        }

        self.fill_engineer_sample(t);
        let (pit, in_car) = (self.engineer_sample.pit, self.engineer_sample.in_car);
        if let Some(engineer) = self.engineer.as_mut() {
            engineer.update(&self.engineer_sample);
        }
        self.update_setup_test(t);
        if let Some(engineer) = self.engineer.as_mut() {
            // The game passes ABS/TC on: then the car has it, also when the table doubted.
            if let Some(car) = engineer.car_mut() {
                if t.anti_lock_setting > 0 {
                    car.adjustable.insert(SetupParam::Abs);
                }
                if t.traction_control_setting > 0 {
                    car.adjustable.insert(SetupParam::TractionControl);
                }
            }
        }

        self.save_setup_limits_if_changed();
        self.flush_carlo_queue(matches!(pit, PitPhase::InBox | PitPhase::Garage) || !in_car);
    }

    /// AMS2 and RaceRoom: read the setup screen while it is open (not while driving), and when it taught something
    /// about this car, give Carlo the new picture of it. From every frame of the game (`SessionHost`), not from
    /// Carlo's tick: that one runs only for frames that count as driving, and the garage is not one.
    pub fn watch_setup_screen(&mut self, t: &TelemetryData, game_name: &str) {
        let game = game_name;
        // A tick or slider changed on Carlo's tab: his picture of the car again, on this frame.
        if self.setup_options_edited && self.engineer.is_some() && !t.car_name.trim().is_empty() {
            self.setup_options_edited = false;
            let profile = self.car_profile(game, t);
            if let Some(engineer) = self.engineer.as_mut() {
                engineer.set_car(profile);
            }
        }
        if let (Some(capabilities), Some(car)) = (&self.setup_capabilities, SetupCapabilityCar::from(game, &t.car_name, &t.car_class)) {
            capabilities.touch(&car);
            let revision = capabilities.revision();
            let active = self
                .engineer
                .as_ref()
                .and_then(|e| e.car())
                .and_then(|current| SetupCapabilityCar::from(&current.game, &current.car, &current.car_class));
            if revision != self.setup_capabilities_revision && active.is_some_and(|active| active.matches(&car)) {
                self.setup_capabilities_revision = revision;
                let profile = self.car_profile(game, t);
                if let Some(engineer) = self.engineer.as_mut() {
                    engineer.set_car(profile);
                }
            }
        }
        if !(setup_catalog::is_ams2(game) || setup_catalog::is_race_room(game)) {
            self.setup_screen_car = None;
            return;
        }
        // In the garage the game may not name the car yet; the last car it named is the one being set up.
        let game_key = if setup_catalog::is_race_room(game) { "RaceRoom" } else { "AMS2" };
        if self.setup_screen_car.as_ref().is_some_and(|c| c.game != game_key) {
            self.setup_screen_car = None;
        }
        if !t.car_name.trim().is_empty() {
            let next = SetupCapabilityCar::from(game, &t.car_name, &t.car_class);
            if next.is_some() || self.setup_screen_car.as_ref().map(|c| c.car.as_str()) != Some(t.car_name.as_str()) {
                self.setup_screen_car = next;
            }
        }
        let Some(screen_car) = self.setup_screen_car.clone() else {
            return;
        };
        let Some(watcher) = self.setup_screens.as_ref() else {
            return;
        };
        if watcher.tick(&screen_car, t.game_state == GameState::IngamePlaying && t.speed > 1.0) {
            self.setup_screen_learned = true;
        }
        if self.setup_screen_learned && self.engineer.is_some() && !t.car_name.trim().is_empty() {
            self.setup_screen_learned = false;
            let profile = self.car_profile(game, t);
            if let Some(engineer) = self.engineer.as_mut() {
                engineer.set_car(profile);
            }
        }
    }

    fn fill_engineer_sample(&mut self, t: &TelemetryData) {
        let now = self.core().coach_now_f32();
        let s: &mut EngineerSample = &mut self.engineer_sample;
        s.time = now;
        s.session = engineer_session_for(t.session_state);
        s.race_started = t.race_state == RaceState::Racing;
        s.in_car = t.game_state == GameState::IngamePlaying;
        s.laps_completed = t.laps_completed;
        s.lap_distance = t.lap_distance;
        s.track_length = t.track_length;
        s.last_lap_time = t.last_lap_time;
        s.lap_invalid = t.lap_invalidated;
        s.session_time_remaining = t.session_time_remaining;
        s.laps_in_event = t.laps_in_event.min(999) as i32;
        s.fuel_litres = t.fuel_liters();
        s.fuel_capacity = t.fuel_capacity;

        // Live AC comes in as a fraction already; an older AC recording (replayed) still has the grip left, 100 = new.
        for i in 0..4 {
            s.tyre_wear[i] = tyre_wear_scale::to_worn_fraction(t.tyre_wear[i]);
        }

        s.compound = if t.tyre_compound[2].is_empty() { t.tyre_compound[0].clone() } else { t.tyre_compound[2].clone() };
        s.pit = match t.pit_mode {
            PitMode::DrivingIntoPits => PitPhase::Entering,
            PitMode::InPit => PitPhase::InBox,
            PitMode::DrivingOutOfPits | PitMode::DrivingOutOfGarage => PitPhase::Exiting,
            PitMode::InGarage => PitPhase::Garage,
            _ => PitPhase::None,
        };
        s.penalty_pending = matches!(t.pit_schedule, PitSchedule::DriveThrough | PitSchedule::StopGo);
        s.rain = t.rain_density;
        s.speed = t.speed;
        s.throttle = t.throttle;
        s.brake = t.brake;
        s.steering = t.steering;
        s.yaw_rate = t.angular_velocity[1];
        s.lateral_velocity = t.local_velocity[0];
        s.longitudinal_velocity = t.local_velocity[2];
        s.lateral_accel = t.local_acceleration[0];
        s.longitudinal_accel = t.local_acceleration[2];
        s.tyre_slip_angle = t.tyre_slip_angle;
        s.tyre_load = t.tyre_load;
        s.tyre_camber = t.tyre_camber;
        s.tyre_rps = t.tyre_rps;
        s.tyre_temp = t.tyre_temp;
        s.tyre_temp_left = t.tyre_temp_left;
        s.tyre_temp_centre = t.tyre_temp_center;
        s.tyre_temp_right = t.tyre_temp_right;
        s.brake_temp = t.brake_temp;
        s.ride_height = t.ride_height;
        s.water_temp = t.water_temp;
        s.track_temp = t.track_temp;
        s.rpm = t.rpm;
        s.max_rpm = t.max_rpm;
        s.gear = t.gear;
        s.num_gears = t.num_gears;
        s.brake_bias = t.brake_bias;
        s.wing_front = t.wings[0];
        s.wing_rear = t.wings[1];
        s.tc = t.traction_control_setting;
        s.abs = t.anti_lock_setting;
        s.full_course_yellow = matches!(
            t.yellow_flag_state,
            YellowFlagState::Pending
                | YellowFlagState::PitsClosed
                | YellowFlagState::PitLeadLap
                | YellowFlagState::PitsOpen
                | YellowFlagState::PitsOpen2
        );
        s.pits_open = !matches!(t.yellow_flag_state, YellowFlagState::PitsClosed | YellowFlagState::Pending);
        s.position = t.position;

        s.cars.clear();
        for p in &t.participants {
            if !p.is_active || p.name.is_empty() {
                continue;
            }
            s.cars.push(EngineerCar {
                name: p.name.clone(),
                position: p.race_position,
                laps_completed: p.laps_completed,
                lap_distance: p.current_lap_distance,
                in_pit: p.pit_mode != PitMode::None,
                is_player: p.name == t.player_name,
                car_class: p.car_class.clone(),
            });
        }
    }

    // ── The queue ──

    /// `EngineerSilent`: the race engineer is not heard, for a replay that leaves Carlo's strategy to another replay
    /// of the same session. Carlo's warnings from the coaching rules are still said. Never set by the app.
    pub fn engineer_silent(&self) -> bool {
        self.core().engineer_silent
    }

    pub fn set_engineer_silent(&mut self, silent: bool) {
        self.core().engineer_silent = silent;
    }

    pub(super) fn enqueue_carlo(&mut self, message: EngineerMessage) {
        self.core().enqueue_carlo(message);
    }

    fn flush_carlo_queue(&mut self, stationary: bool) {
        self.sync();
        let next = {
            let mut core = self.core();
            if core.carlo_queue.is_empty() {
                return;
            }
            let now = core.coach_now_f32();
            core.carlo_queue.retain(|(message, at)| !(now - at > message.max_delay));
            // Asked to keep quiet for a lap (TalkBack): only the stop calls and a critical fuel level (priority 3).
            if core.is_quiet("Carlo") {
                core.carlo_queue.retain(|(message, _)| message.priority >= 3);
            }
            if core.carlo_queue.is_empty() {
                return;
            }
            // Jack counts down to a corner, or a car is alongside: then nobody talks through it.
            if core.cue_window_holds() || core.spotter_holding() {
                return;
            }
            // OrderByDescending(priority).ThenBy(at).First()
            let mut index = 0;
            for (i, (message, at)) in core.carlo_queue.iter().enumerate() {
                let (best, best_at) = &core.carlo_queue[index];
                if message.priority > best.priority || message.priority == best.priority && at < best_at {
                    index = i;
                }
            }
            let priority = core.carlo_queue[index].0.priority;
            let since = core.speech_now() - core.last_coach_message;
            let gap = if priority >= 3 {
                2.0
            } else if priority == 2 {
                5.0
            } else if stationary {
                6.0
            } else {
                MIN_MESSAGE_INTERVAL
            };
            if since < gap {
                return;
            }
            core.carlo_queue.remove(index).0
        };

        // The car ahead has boxed: the spotter may have called it already, then not again
        if let Some(pit) = next.phrases.iter().find(|p| p.key == "ce_rival_ahead_pitted") {
            if let Some(EngineerValue::DriverName(rival)) = pit.args.first() {
                if !self.core().claim_topic(&SpeechTopics::pit_in(rival), "Carlo", SpeechTopics::TOPIC_SECONDS) {
                    self.sync_log(format!("Carlo: ce_rival_ahead_pitted not said, {rival} already called"));
                    return;
                }
            }
        }
        let text = self.carlo_phrases.as_ref().map(|p| p.text(&next)).unwrap_or_default();
        if !text.is_empty() && self.speak(&text, "Carlo", &format!("carlo_{}", next.phrases[0].key)) {
            // the why in a calm moment, when the AI lines are on (CoachingEngine.CalmMoments)
            self.calm_strategy_call(&next, &text);
        }
    }
}
