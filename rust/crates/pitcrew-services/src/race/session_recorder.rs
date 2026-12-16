//! Port of `SessionRecorder.cs`.
//!
//! The clocks give seconds (the wall's, since the Unix epoch, unless a run that is not in real time sets its own).
//! Where the C# lets an exception of the store fly (starting a session, saving a lap, the setup, ending), the error
//! is dropped here and the recording goes on; saving a frame handles it as the C# does.

use std::sync::Arc;

use pitcrew_core::models::{GameState, SessionState, TelemetryData, TrackLimitTelemetryCodec};
use pitcrew_core::recording::{LapNumbering, LapTracker, LiveFrameFilter};

use crate::commentary::text::fixed_f32;
use crate::race::clock::{self, Ticks, NEVER};
use crate::storage::telemetry_models::TelemetryRecord;
use crate::storage::{LocalTelemetryStore, StoreError};

/// What the app does at the recording's moments, in the order it did it (`SessionRecorder.IHooks`).
pub trait RecorderHooks {
    /// A line for sync.log.
    fn log(&mut self, action: &str, detail: &str);
    /// A session is about to start (before its row in the database).
    fn session_starting(&mut self, t: &TelemetryData);
    /// The session started; 0 when the database wasn't ready (the coaches start all the same).
    fn session_started(&mut self, t: &TelemetryData, session_id: i32);
    /// A complete lap driven live was saved. `first`: the start, or the lap out of the pits.
    fn lap_saved(&mut self, t: &TelemetryData, stored_lap: i32, valid: bool, first: bool);
    /// The lap count changed and no lap was saved: the app started mid-lap, a lap not complete or not driven live,
    /// a restart.
    fn lap_count_changed_unsaved(&mut self, t: &TelemetryData);
    /// An end is coming: first thing, also when no session was recorded (only tried).
    fn session_closing(&mut self);
    /// Before the session's row is closed.
    fn session_ending(&mut self, session_id: i32);
    /// The session's row is closed.
    fn session_ended(&mut self, session_id: i32, records: i32);
    /// No session any more: after an end, and when one had only been tried.
    fn session_cleared(&mut self);
    /// A frame was saved; `records`: frames saved in this session.
    fn telemetry_saved(&mut self, records: i32);
    /// The car's setup was saved with the session (the first frame on the move).
    fn setup_saved(&mut self, t: &TelemetryData);
}

/// The recording of a drive, frame by frame, without a screen: which frames are the player's live driving
/// (`LiveFrameFilter`), when a session starts, changes to the next of the event and ends, which laps count
/// (complete, driven live, the game's verdict seen during the lap, sectors, the stored numbering), and saving the
/// laps, the telemetry and the setup.
pub struct SessionRecorder {
    store: Arc<LocalTelemetryStore>,
    game_name: Box<dyn Fn() -> String>,
    hooks: Box<dyn RecorderHooks>,

    live_filter: LiveFrameFilter,
    lap_tracker: LapTracker,
    lap_numbers: LapNumbering,
    recording_state: String,
    /// In the order the reasons first came (a `Dictionary` that is only added to).
    skipped_frames: Vec<(String, i32)>,

    session_id: i32,
    session_start_attempted: bool,
    start_session_in_menu: bool,
    setup_captured: bool,
    session_kind: i32,
    /// Cached track length for lap validation.
    track_length: f32,
    /// Max lap distance reached in the current lap (for the completeness check).
    max_lap_distance: f32,
    last_lap: i32,
    session_kind_change_since: Ticks,
    telemetry_save_error_at: Ticks,

    /// The clocks, in seconds.
    pub utc_now: Box<dyn Fn() -> f64>,
    pub now: Box<dyn Fn() -> f64>,
    track_name: String,
    track_variation: String,
    car_name: String,
    session_type: String,
    /// Frames saved: in this session, or what the app shows before one starts.
    pub record_count: i32,
    /// A host can defer starting a new recording until a pending profile boundary has finished.
    pub can_start_session: Option<Box<dyn Fn() -> bool>>,
}

/// `ex.GetType().Name` for an error of the store, as far as it can be told.
fn exception_name(e: &StoreError) -> &'static str {
    match e {
        StoreError::Sqlite(_) => "SqliteException",
        _ => "InvalidOperationException",
    }
}

impl SessionRecorder {
    pub fn new(
        store: Arc<LocalTelemetryStore>,
        game_name: Box<dyn Fn() -> String>,
        hooks: Box<dyn RecorderHooks>,
    ) -> Self {
        SessionRecorder {
            store,
            game_name,
            hooks,
            live_filter: LiveFrameFilter::new(),
            lap_tracker: LapTracker::new(),
            lap_numbers: LapNumbering::new(),
            recording_state: String::new(),
            skipped_frames: Vec::new(),
            session_id: 0,
            session_start_attempted: false,
            start_session_in_menu: false,
            setup_captured: false,
            session_kind: 0,
            track_length: 0.0,
            max_lap_distance: 0.0,
            last_lap: 0,
            session_kind_change_since: NEVER,
            telemetry_save_error_at: NEVER,
            utc_now: Box::new(clock::wall_seconds),
            now: Box::new(clock::wall_seconds),
            track_name: String::new(),
            track_variation: String::new(),
            car_name: String::new(),
            session_type: String::new(),
            record_count: 0,
            can_start_session: None,
        }
    }

    /// The session being recorded (its row in the local database), 0 when none.
    pub fn session_id(&self) -> i32 {
        self.session_id
    }

    pub fn game_name(&self) -> String {
        (self.game_name)()
    }

    /// The driver's live lap is on hold while a separate replay observer watches the pictures.
    pub fn hold_for_replay(&mut self) {
        self.lap_tracker.hold();
    }

    pub fn track_name(&self) -> &str {
        &self.track_name
    }

    pub fn track_variation(&self) -> &str {
        &self.track_variation
    }

    pub fn car_name(&self) -> &str {
        &self.car_name
    }

    pub fn session_type(&self) -> &str {
        &self.session_type
    }

    /// The lap count of the last frame.
    pub fn last_lap(&self) -> i32 {
        self.last_lap
    }

    /// This tick's verdict on the frame: live, fresh, a jump, someone else's car.
    pub fn live_filter(&self) -> &LiveFrameFilter {
        &self.live_filter
    }

    /// Carry the event's pre-race menu across a deferred profile transition.
    pub fn next_session_may_start_in_menu(&self) -> bool {
        self.start_session_in_menu
    }

    pub fn set_next_session_may_start_in_menu(&mut self, value: bool) {
        self.start_session_in_menu = value;
    }

    /// Once per tick, before anything uses the frame.
    pub fn classify(&mut self, t: &TelemetryData, replay_viewing: bool) {
        self.live_filter.classify(t, (self.utc_now)(), replay_viewing);
        if self.session_id <= 0 {
            self.recording_state.clear();
            return;
        }

        let state = self.live_filter.reason(t);
        if state != "live" {
            match self.skipped_frames.iter_mut().find(|(k, _)| *k == state) {
                Some(entry) => entry.1 += 1,
                None => self.skipped_frames.push((state.clone(), 1)),
            }
        }

        // Repeated frames and single jumps come and go many times a lap; only the longer states are worth a line.
        let shown = if state == "repeated frame" || state == "car jumped" {
            "live".to_string()
        } else {
            state
        };
        if shown == self.recording_state {
            return;
        }
        if !self.recording_state.is_empty() {
            let detail = if shown == "live" {
                "live again".to_string()
            } else {
                format!("paused: {shown}")
            };
            self.hooks.log("Recording", &detail);
        }
        self.recording_state = shown;
    }

    /// The session and lap handling of a frame. False for a replay or another car on screen: then nothing more this
    /// tick.
    pub fn frame(&mut self, t: &TelemetryData) -> bool {
        // A replay or another car on screen is not the player's driving: it may not start a session, finish a lap
        // or reach the coaches. The lap counter is left alone, so the live laps go on where they were.
        if self.live_filter.not_player() {
            self.lap_tracker.hold(); // the real time of the live lap stands still meanwhile
            return false;
        }

        // A new game session inside the same event (practice, qualifying, race) is a new session for us too.
        self.watch_session_change(t);

        // Session start - more permissive detection: in-game with a valid track/car, even if not strictly "racing".
        // After a change from practice to race the menu before the start counts as well: that is where the fuel and
        // the pit strategy are set.
        let should_start_session = self.session_id == 0
            && !self.session_start_attempted
            && (t.game_state == GameState::IngamePlaying
                || self.start_session_in_menu
                    && matches!(
                        t.game_state,
                        GameState::IngameInMenuTimeTicking | GameState::IngamePaused
                    ))
            && !t.track_name.is_empty()
            && !t.car_name.is_empty();

        if should_start_session {
            if self.can_start_session.as_ref().is_some_and(|can| !can()) {
                return false;
            }
            self.session_start_attempted = true; // Prevent repeated attempts every tick
            self.start_session_in_menu = false;
            self.hooks.session_starting(t);

            // The formation lap belongs to the race (SessionKind).
            let session_type = if t.session_state == SessionState::FormationLap {
                "Race".to_string()
            } else {
                format!("{:?}", t.session_state)
            };

            // Start local session with game name and weather snapshot
            let game = (self.game_name)();
            self.session_id = self
                .store
                .start_session(
                    &t.track_name,
                    &t.car_name,
                    &session_type,
                    Some(&t.track_variation),
                    Some(&t.car_class),
                    t.track_length,
                    Some(&game),
                    Some(t.ambient_temp),
                    Some(t.track_temp),
                    Some(t.rain_density),
                    Some(t.wind_speed),
                )
                .unwrap_or(0);
            self.record_count = 0;
            self.setup_captured = false;

            if self.session_id > 0 {
                self.track_name = t.track_name.clone();
                self.track_variation = t.track_variation.clone();
                self.car_name = t.car_name.clone();
                self.session_type = session_type;
                self.session_kind = session_kind(t.session_state);
                self.track_length = t.track_length;
                self.max_lap_distance = 0.0;
                self.lap_tracker.reset();
                self.lap_numbers.reset();
            }

            self.hooks.session_started(t, self.session_id);
        }

        // The lap numbers stored for this recording: a restart or a return to the garage does not give a number a
        // second time
        if self.session_id > 0 && self.lap_numbers.frame(t.laps_completed) {
            let detail = format!(
                "{} -> {} in {}: stored laps go on from {}",
                self.last_lap,
                t.laps_completed,
                self.session_type,
                self.lap_numbers.stored(t.laps_completed)
            );
            self.hooks.log("LapCounterBack", &detail);
        }

        // Track max lap distance for completeness validation
        if t.lap_distance > self.max_lap_distance {
            self.max_lap_distance = t.lap_distance;
        }

        // Lap completed. The first lap (the start, or the lap out of the pits) is saved too.
        let mut lap_saved = false;
        if t.laps_completed > self.last_lap
            && (self.last_lap > 0 || t.laps_completed == 1)
            && t.last_lap_time > 0.0
        {
            // Validate lap completeness: reject partial laps (teleport to pits, etc.)
            // A complete lap must cover at least 90% of track length.
            let mut is_complete_lap = true;
            if self.track_length > 100.0 {
                let coverage = self.max_lap_distance / self.track_length;
                if coverage < 0.90 {
                    is_complete_lap = false;
                }
            }

            // Also reject unreasonably short laps (< 20 seconds = likely teleport)
            if t.last_lap_time < 20.0 {
                is_complete_lap = false;
            }

            // Driven live, in real time? (LapTracker)
            if is_complete_lap {
                if let Some(not_driven) = self.lap_tracker.not_driven(t) {
                    is_complete_lap = false;
                    let detail = format!(
                        "lap {}, {} s: {not_driven}",
                        t.laps_completed,
                        fixed_f32(t.last_lap_time, 3, 1)
                    );
                    self.hooks.log("LapRejected", &detail);
                }
            }

            self.max_lap_distance = 0.0; // Reset for next lap

            if is_complete_lap {
                // The game clears its invalid flag for the new lap on this very tick, so the verdict on the lap
                // that just ended is what was seen during it. AC explicitly supplies LapValidityKnown: only an
                // associated previous-lap verdict can certify its finish.
                let valid = self.lap_tracker.valid()
                    && t.previous_lap_valid.unwrap_or(
                        t.lap_validity_known.is_none() && self.lap_tracker.validity_known(),
                    );
                let sectors = self.lap_tracker.sectors(t);
                let stored = self.lap_numbers.stored(t.laps_completed);
                let _ = self.store.save_lap_time(
                    stored,
                    t.last_lap_time,
                    sectors.map(|s| s.0),
                    sectors.map(|s| s.1),
                    sectors.map(|s| s.2),
                    valid,
                );
                lap_saved = true;
                self.hooks.lap_saved(t, stored, valid, self.last_lap <= 0);
            }
            self.lap_tracker.lap_completed();
        }
        // Any other change of the lap count ends the delta's running lap too, as one it cannot compare with.
        if t.laps_completed != self.last_lap && !lap_saved {
            self.hooks.lap_count_changed_unsaved(t);
        }
        self.last_lap = t.laps_completed;
        self.lap_tracker.track(
            t,
            self.live_filter.fresh(),
            self.live_filter.teleport(),
            (self.utc_now)(),
        );
        true
    }

    /// Session end - when we exit to menu. Last in the tick's session handling.
    pub fn end_if_in_menu(&mut self, t: &TelemetryData) {
        let should_end_session = (self.session_id > 0 || self.session_start_attempted)
            && matches!(t.game_state, GameState::FrontEnd | GameState::Exited);

        if should_end_session {
            self.end_session();
            self.start_session_in_menu = false;
        }
    }

    /// The game went on to another session of the event (practice to race): close the recording, a new one follows.
    fn watch_session_change(&mut self, t: &TelemetryData) {
        if self.session_id <= 0
            || self.session_kind == 0
            || !matches!(
                t.game_state,
                GameState::IngamePlaying
                    | GameState::IngameInMenuTimeTicking
                    | GameState::IngamePaused
            )
        {
            self.session_kind_change_since = NEVER;
            return;
        }

        let kind = session_kind(t.session_state);
        if kind == 0 || kind == self.session_kind {
            self.session_kind_change_since = NEVER;
            return;
        }

        // Held for a moment: the first frames after a change repeat the last frame of the session before.
        let now = clock::ticks((self.now)());
        if self.session_kind_change_since == NEVER {
            self.session_kind_change_since = now;
            return;
        }
        if clock::seconds(now - self.session_kind_change_since) < 1.5 {
            return;
        }

        let detail = format!("{} -> {:?}", self.session_type, t.session_state);
        self.hooks.log("SessionChange", &detail);
        self.session_kind_change_since = NEVER;
        self.end_session();
        self.start_session_in_menu = true;
    }

    /// Closes the recording of the current session (local database, a last sync) and forgets it.
    pub fn end_session(&mut self) {
        self.hooks.session_closing();
        if self.session_id > 0 {
            self.log_recording_summary();
            self.hooks.session_ending(self.session_id);
            let _ = self.store.end_session();
            self.hooks.session_ended(self.session_id, self.record_count);
        }
        self.session_id = 0;
        self.track_name.clear();
        self.track_variation.clear();
        self.car_name.clear();
        self.session_type.clear();
        self.session_kind = 0;
        self.session_start_attempted = false; // Allow new session next time we enter a race
        self.hooks.session_cleared();
    }

    /// Another game was detected: its reader starts without a session. A session still open is closed first, as at
    /// the menu: a game that was shut down from the race never showed its menu, and the session stayed without
    /// ended_at.
    pub fn forget_session_for_new_game(&mut self) {
        if self.session_id > 0 {
            self.end_session();
        }
        self.session_id = 0;
        self.last_lap = 0;
        self.session_start_attempted = false;
        self.setup_captured = false;
    }

    /// Capture full car setup on first frame with speed > 5 m/s (avoids loading screen zeros).
    pub fn capture_setup_if_due(&mut self, t: &TelemetryData) {
        if !(!self.setup_captured && self.session_id > 0 && self.live_filter.live() && t.speed > 5.0)
        {
            return;
        }

        let _ = self.store.update_session_setup(
            self.session_id,
            t.brake_bias,
            t.tyre_pressure[0],
            t.tyre_pressure[1],
            t.tyre_pressure[2],
            t.tyre_pressure[3],
            t.anti_lock_setting,
            t.traction_control_setting,
            // Extended setup
            t.wings[0],
            t.wings[1],
            t.fuel_capacity,
            t.fuel_level,
            Some(&t.tyre_compound[0]),
            Some(&t.tyre_compound[1]),
            Some(&t.tyre_compound[2]),
            Some(&t.tyre_compound[3]),
            t.ride_height[0],
            t.ride_height[1],
            t.ride_height[2],
            t.ride_height[3],
            t.ers_deployment_mode as i32,
            t.max_rpm,
            t.num_gears,
        );

        self.hooks.setup_saved(t);
        self.setup_captured = true;
    }

    /// Only the player's live driving is recorded (LiveFrameFilter).
    pub fn save_telemetry_if_live(&mut self, t: &TelemetryData) {
        if self.session_id <= 0 || !self.live_filter.recordable() {
            return;
        }

        let record = TelemetryRecord {
            tyres_out: t.tyres_out,
            track_limits_json: TrackLimitTelemetryCodec::serialize(t.track_limits.as_deref()),
            // Position & Lap (the recording's number: after a restart it goes on, see LapNumbering)
            lap: self.lap_numbers.stored(t.laps_completed),
            lap_distance: t.lap_distance,
            current_sector: t.current_sector,
            lap_invalidated: t.lap_invalidated,
            position: t.position,

            // Timing
            lap_time: t.current_lap_time,
            sector1_time: t.sector1_time,
            sector2_time: t.sector2_time,
            sector3_time: t.sector3_time,
            split_ahead: t.split_time_ahead,
            split_behind: t.split_time_behind,

            // Inputs
            throttle: t.throttle,
            brake: t.brake,
            steering: t.steering,
            clutch: t.clutch,
            handbrake: t.handbrake,

            // Car State
            speed: t.speed,
            rpm: t.rpm,
            gear: t.gear,
            boost_amount: t.boost_amount,
            engine_torque: t.engine_torque,
            turbo_boost: t.turbo_boost_pressure,
            brake_bias: t.brake_bias,

            // Fuel
            fuel_level: t.fuel_level,

            // Motion / G-forces
            local_acceleration: Some(t.local_acceleration.to_vec()),
            orientation: Some(t.orientation.to_vec()),
            world_position: Some(t.world_position.to_vec()),
            angular_velocity: Some(t.angular_velocity.to_vec()),
            local_velocity: Some(t.local_velocity.to_vec()),

            // Tyres
            tyre_temp: Some(t.tyre_temp.to_vec()),
            tyre_temp_left: Some(t.tyre_temp_left.to_vec()),
            tyre_temp_center: Some(t.tyre_temp_center.to_vec()),
            tyre_temp_right: Some(t.tyre_temp_right.to_vec()),
            tyre_wear: Some(t.tyre_wear.to_vec()),
            tyre_pressure: Some(t.tyre_pressure.to_vec()),
            brake_temp: Some(t.brake_temp.to_vec()),
            brake_damage: Some(t.brake_damage.to_vec()),
            suspension_damage: Some(t.suspension_damage.to_vec()),
            suspension_travel: Some(t.suspension_travel.to_vec()),
            ride_height: Some(t.ride_height.to_vec()),
            tyre_rps: Some(t.tyre_rps.to_vec()),
            terrain: Some(t.terrain.to_vec()),
            tyre_tread_temp: Some(t.tyre_tread_temp.to_vec()),
            tyre_layer_temp: Some(t.tyre_layer_temp.to_vec()),
            tyre_carcass_temp: Some(t.tyre_carcass_temp.to_vec()),
            tyre_rim_temp: Some(t.tyre_rim_temp.to_vec()),
            tyre_air_temp: Some(t.tyre_internal_air_temp.to_vec()),
            tyre_height: Some(t.tyre_height_above_ground.to_vec()),
            wheel_pos_y: Some(t.wheel_local_position_y.to_vec()),
            tyre_slip_angle: t.tyre_slip_angle.map(|v| v.to_vec()),
            tyre_load: t.tyre_load.map(|v| v.to_vec()),
            tyre_camber: t.tyre_camber.map(|v| v.to_vec()),
            tyre_aligning_torque: t.tyre_aligning_torque.map(|v| v.to_vec()),
            steering_shaft_torque: t.steering_shaft_torque,
            steering_force_raw: t.steering_force_raw,

            // Temperatures
            oil_temp: t.oil_temp,
            water_temp: t.water_temp,
            ambient_temp: t.ambient_temp,
            track_temp: t.track_temp,

            // Damage
            aero_damage: t.aero_damage,
            engine_damage: t.engine_damage,
            crash_state: t.crash_state as i32,

            // Clutch
            clutch_temp: t.clutch_temp,
            clutch_wear: t.clutch_wear,

            // Pit & Flags
            pit_mode: t.pit_mode as i32,
            pit_schedule: t.pit_schedule as i32,
            flag_colour: t.highest_flag as i32,
            flag_reason: t.flag_reason as i32,
            yellow_flag_state: t.yellow_flag_state as i32,

            // DRS/ERS
            drs_state: t.drs_state as i32,
            ers_mode: t.ers_deployment_mode as i32,
            battery_charge: t.battery_charge,
            electric_motor_state: t.electric_motor_state,
            brake_migration: t.brake_migration,
            motor_map: t.motor_map,

            // Weather
            rain_density: t.rain_density,
            snow_density: t.snow_density,
            wind_speed: t.wind_speed,

            // Wings
            wing_front: t.wings[0],
            wing_rear: t.wings[1],

            // Sector benchmarks
            world_fastest_s1: t.world_fastest_sector1,
            world_fastest_s2: t.world_fastest_sector2,
            world_fastest_s3: t.world_fastest_sector3,
            num_sectors: t.num_sectors,
        };

        // Saved 20 times a second on this thread: a database fault (full disk, a damaged file) is logged once a
        // minute and the drive goes on.
        if let Err(e) = self.store.save_telemetry(&record) {
            let now = clock::ticks((self.utc_now)());
            if clock::seconds(now - self.telemetry_save_error_at) > 60.0 {
                self.telemetry_save_error_at = now;
                let detail = format!("{}: {}", exception_name(&e), e.message());
                self.hooks.log("TelemetryDbError", &detail);
            }
            return;
        }
        self.record_count += 1;
        self.hooks.telemetry_saved(self.record_count);
    }

    /// At the end of a session: what was left out and why, so a recording can be checked afterwards.
    fn log_recording_summary(&mut self) {
        if !self.skipped_frames.is_empty() {
            let mut skipped = self.skipped_frames.clone();
            skipped.sort_by(|a, b| b.1.cmp(&a.1));
            let detail: Vec<String> = skipped.iter().map(|(k, n)| format!("{n} {k}")).collect();
            self.hooks.log("RecordingSkipped", &detail.join(", "));
        }
        self.skipped_frames.clear();
        self.recording_state.clear();
    }
}

/// Practice, qualifying, race and time attack apart; the formation lap belongs to the race. 0: not a session.
fn session_kind(state: SessionState) -> i32 {
    match state {
        SessionState::Practice | SessionState::Test => 1,
        SessionState::Qualify => 2,
        SessionState::Race | SessionState::FormationLap => 3,
        SessionState::TimeAttack => 4,
        _ => 0,
    }
}
