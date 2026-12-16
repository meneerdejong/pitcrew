//! Port of `Models/TelemetryData.cs`: one frame of a game, in the units the C# model uses.

use super::*;

macro_rules! default_or {
    () => {
        Default::default()
    };
    ($e:expr) => {
        $e
    };
}

/// A plain struct whose `Default` is the C# initialiser: zero/empty unless a field says `= value`.
macro_rules! model {
    ($(#[$m:meta])* pub struct $name:ident { $( $(#[$fm:meta])* pub $f:ident : $t:ty $(= $d:expr)? ),* $(,)? }) => {
        $(#[$m])*
        pub struct $name { $( $(#[$fm])* pub $f: $t ),* }
        impl Default for $name {
            fn default() -> Self { Self { $( $f: default_or!($($d)?) ),* } }
        }
    };
}

model! {
/// Complete telemetry data model. Modelled on AMS2 shared memory v14; every other game's reader fills the same fields.
///
/// The C# `Timestamp` is not here: callers pass the time of a frame alongside it.
#[derive(Debug, Clone, PartialEq)]
pub struct TelemetryData {
    /// What the adapter can prove about playback and the focused car; `None` for legacy readers.
    pub replay: Option<ReplayTelemetry>,
    /// Optional game observations for surface/track-limit research and replay; unknown stays `None`.
    pub track_limits: Option<Box<TrackLimitTelemetry>>,
    /// `Some(false)` means the lap verdict is unavailable; `None` preserves older adapter semantics.
    pub lap_validity_known: Option<bool>,
    /// Previous-lap verdict only when joined to the current native lap counter.
    pub previous_lap_valid: Option<bool>,

    // Version (for debugging)
    pub version: u32,
    pub build_version: u32,
    pub sequence_number: u32,

    // Game state
    pub game_state: GameState,
    pub session_state: SessionState,
    pub race_state: RaceState,
    /// The camera is on another car than the player's (a replay, spectating online). The car state in the frame
    /// (speed, inputs, tyres) is then that car's, not the player's.
    pub viewing_other_car: bool,

    // Track & car
    pub track_name: String,
    pub track_variation: String,
    pub translated_track_name: String,
    pub translated_track_variation: String,
    pub car_name: String,
    /// The car's name as the game shows it, when `car_name` is an id (Assetto Corsa's ui_car.json); "" otherwise.
    pub car_display_name: String,
    pub car_class: String,
    pub track_length: f32,

    // Position & lap
    pub position: i32,
    pub num_participants: i32,
    pub current_lap: i32,
    pub laps_completed: i32,
    pub lap_distance: f32,
    pub current_sector: i32,
    pub lap_invalidated: bool,
    pub player_name: String,
    /// The online server of this session as a hash, for games that tell which server it is (LMU); `None` offline or
    /// when the game does not say. PitCrew users with the same id share a voice room.
    pub online_lobby_id: Option<String>,

    // Timing
    pub current_lap_time: f32,
    pub last_lap_time: f32,
    pub best_lap_time: f32,
    pub personal_best_lap_time: f32,
    pub world_best_lap_time: f32,
    pub sector1_time: f32,
    pub sector2_time: f32,
    pub sector3_time: f32,
    pub fastest_sector1: f32,
    pub fastest_sector2: f32,
    pub fastest_sector3: f32,
    pub personal_fastest_sector1: f32,
    pub personal_fastest_sector2: f32,
    pub personal_fastest_sector3: f32,
    pub world_fastest_sector1: f32,
    pub world_fastest_sector2: f32,
    pub world_fastest_sector3: f32,
    pub num_sectors: i32,
    pub split_time_ahead: f32,
    pub split_time_behind: f32,
    /// Delta at the last sector boundary against the best lap.
    pub split_time: f32,
    pub session_time_remaining: f32,

    // Inputs (unfiltered)
    pub throttle: f32,
    pub brake: f32,
    /// -1 to 1.
    pub steering: f32,
    pub clutch: f32,
    pub handbrake: f32,

    // Car state
    /// m/s.
    pub speed: f32,
    pub rpm: f32,
    pub max_rpm: f32,
    /// -1 = R, 0 = N, 1+ = gears.
    pub gear: i32,
    pub num_gears: i32,
    /// Bits of [`car_flags`].
    pub car_flags: u32,
    pub abs_active: bool,
    pub boost_amount: f32,
    pub boost_active: bool,
    pub odometer_km: f32,
    pub engine_torque: f32,
    /// rad/s.
    pub engine_speed: f32,
    pub turbo_boost_pressure: f32,
    pub brake_bias: f32,
    pub anti_lock_setting: i32,
    pub traction_control_setting: i32,

    // Fuel
    /// 0-1.
    pub fuel_level: f32,
    /// Litres.
    pub fuel_capacity: f32,
    pub fuel_pressure: f32,

    // Clutch
    /// Kelvin.
    pub clutch_temp: f32,
    pub clutch_wear: f32,
    pub clutch_overheated: bool,
    pub clutch_slipping: bool,

    // Tyres (FL, FR, RL, RR)
    pub tyre_temp: [f32; 4],
    pub tyre_temp_left: [f32; 4],
    pub tyre_temp_center: [f32; 4],
    pub tyre_temp_right: [f32; 4],
    pub tyre_wear: [f32; 4],
    pub tyre_pressure: [f32; 4],
    pub brake_temp: [f32; 4],
    pub brake_damage: [f32; 4],
    pub suspension_damage: [f32; 4],
    pub suspension_travel: [f32; 4],
    pub suspension_velocity: [f32; 4],
    pub ride_height: [f32; 4],
    pub tyre_rps: [f32; 4],
    pub tyre_y: [f32; 4],
    pub tyre_height_above_ground: [f32; 4],
    /// Kelvin.
    pub tyre_tread_temp: [f32; 4],
    /// Kelvin.
    pub tyre_layer_temp: [f32; 4],
    /// Kelvin.
    pub tyre_carcass_temp: [f32; 4],
    /// Kelvin.
    pub tyre_rim_temp: [f32; 4],
    /// Kelvin.
    pub tyre_internal_air_temp: [f32; 4],
    /// Bits of [`tyre_flags`].
    pub tyre_flags: [u32; 4],
    pub terrain: [u32; 4],
    pub tyre_compound: [String; 4],

    /// Wings: front, rear.
    pub wings: [f32; 2],

    // Motion & physics
    pub orientation: [f32; 3],
    pub local_velocity: [f32; 3],
    pub world_velocity: [f32; 3],
    pub angular_velocity: [f32; 3],
    pub local_acceleration: [f32; 3],
    pub world_acceleration: [f32; 3],
    pub extents_centre: [f32; 3],
    pub world_position: [f32; 3],
    pub wheel_local_position_y: [f32; 4],

    /// Per wheel (FL, FR, RL, RR), `None` when this game's reader does not read it: the slip angle (LMU in degrees from
    /// the contact patch; AC and ACC their own number), the vertical load on the tyre (N) and the dynamic camber
    /// (degrees). A game can fill a field it does not use with zeros (ACC load and camber).
    pub tyre_slip_angle: Option<[f32; 4]>,
    pub tyre_load: Option<[f32; 4]>,
    pub tyre_camber: Option<[f32; 4]>,

    /// What force feedback is made of: the self-aligning torque per wheel (Nm, the AC family's mz), `None` when not
    /// read. When the front tyres pass their peak the aligning torque falls away before the grip does.
    pub tyre_aligning_torque: Option<[f32; 4]>,
    /// The torque around the steering shaft (Nm, LMU), NaN when not read.
    pub steering_shaft_torque: f32 = f32::NAN,

    /// AMS2's tyre slip speed (m/s), grip and lateral stiffness per wheel: marked obsolete in its header, read only
    /// to see whether AMS2 still fills them. `None` elsewhere.
    pub tyre_slip_speed: Option<[f32; 4]>,
    pub tyre_grip: Option<[f32; 4]>,
    pub tyre_lateral_stiffness: Option<[f32; 4]>,

    /// The car's own temperature windows (°C) as the game gives them: cold, optimal and hot (RaceRoom, per car and
    /// tyre). `None` when the game gives none: Carlo then uses his own limits, which are a guess for the car.
    pub tyre_temp_window: Option<[f32; 3]>,
    pub brake_temp_window: Option<[f32; 3]>,

    /// The force feedback the game sends, as a share of the wheel's full force before it is clamped (RaceRoom):
    /// beyond 1 either way the wheel clips. NaN when the game does not give it.
    pub steering_force_output: f32 = f32::NAN,
    /// Native force-feedback signal with an unverified scale (AC family and LMU).
    pub steering_force_raw: f32 = f32::NAN,

    // Temperatures
    pub oil_temp: f32,
    pub oil_pressure: f32,
    pub water_temp: f32,
    pub water_pressure: f32,
    pub ambient_temp: f32,
    pub track_temp: f32,

    // Damage
    pub aero_damage: f32,
    pub engine_damage: f32,
    pub crash_state: u32,
    /// Tyres off the track surface, for a game that gives a count instead of a surface per wheel (AC); -1 unknown.
    pub tyres_out: i32 = -1,
    pub last_collision_index: i32,
    pub last_collision_magnitude: f32,
    /// Damage a game gives as one number for the whole car (RaceRoom): the suspension and the gearbox. 0..1.
    pub suspension_damage_overall: f32,
    pub gearbox_damage: f32,

    // Pit
    pub pit_mode: PitMode,
    pub pit_schedule: PitSchedule,
    pub enforced_pit_stop_lap: i32,
    /// The window of a mandatory stop (RaceRoom): where it stands, and its first and last lap, or minute in a timed
    /// race (`pit_window_in_minutes`); -1 when there is none. AMS2 gives one lap instead (`enforced_pit_stop_lap`).
    pub pit_window: PitWindowState,
    pub pit_window_start: i32 = -1,
    pub pit_window_end: i32 = -1,
    pub pit_window_in_minutes: bool,

    // Flags
    pub highest_flag: FlagColour,
    /// Le Mans Ultimate's local yellows as it gives them, for sync.log only; only on a frame where one of them
    /// changed, `None` otherwise and for the other games.
    pub lmu_flag_raw: Option<String>,
    pub flag_reason: FlagReason,
    pub yellow_flag_state: YellowFlagState,

    /// Race control as RaceRoom gives it (-1 where the game does not say): the track-limit warnings of this session,
    /// the incident points and the server's maximum, the places gained under a yellow that must be given back,
    /// whether the player caused the yellow, a penalty that is not served in the pits, and where the closest yellow
    /// is as a lap distance in metres.
    pub track_limit_warnings: i32 = -1,
    pub incident_points: i32 = -1,
    pub max_incident_points: i32 = -1,
    pub yellow_places_gained: i32,
    pub yellow_caused_by_player: bool,
    pub open_penalty: RacePenalty,
    /// Why the open penalty was given, in the game's own numbers per penalty kind; -1 not known.
    pub penalty_reason: i32 = -1,
    pub yellow_at_lap_distance: f32 = -1.0,

    /// The race start as RaceRoom gives it since API 3.6 (rolling and staggered starts); `None` elsewhere.
    pub start: Option<Box<StartProcedure>>,

    // DRS & ERS
    /// Bits of [`drs_state`].
    pub drs_state: u32,
    pub ers_deployment_mode: ErsDeploymentMode,
    pub ers_auto_mode: bool,
    /// Hybrid battery charge, 0 to 1; -1 when the game gives none (only Le Mans Ultimate does).
    pub battery_charge: f32 = -1.0,
    /// Hybrid motor (Le Mans Ultimate): 0 none, 1 off, 2 driving the car, 3 regenerating.
    pub electric_motor_state: i32,
    /// Brake migration (Le Mans Ultimate), as the garage shows it: 0 to 2.5; -1 when the car has none.
    pub brake_migration: f32 = -1.0,
    /// Hybrid motor map (Le Mans Ultimate), the level as the car shows it; -1 when the car has none.
    pub motor_map: i32 = -1,

    // Input state (raw joypad)
    pub joy_pad0: u32,
    pub d_pad: u32,

    // Weather
    pub rain_density: f32,
    pub snow_density: f32,
    pub wind_speed: f32,
    pub wind_direction_x: f32,
    pub wind_direction_y: f32,
    pub cloud_brightness: f32,

    // Session info
    pub session_duration: f32,
    pub session_additional_laps: i32,
    pub laps_in_event: u32,
    pub session_is_private: bool,
    pub launch_stage: LaunchStage,

    /// The other drivers, for the full grid.
    pub participants: Vec<ParticipantData>,
    /// The other cars where a game gives no more of them than where they are (Assetto Corsa EVO), with `participants`
    /// empty. Only the spotter's side calls use them.
    pub other_cars: Vec<CarPosition>,
    /// Seen from above, the game's world is the mirror image of AMS2's and LMU's (Assetto Corsa EVO). Whoever makes
    /// left and right out of world positions (the spotter) swaps them.
    pub world_mirrored: bool,
    /// The race's winner has taken the flag, for a game that says so without giving the field (Assetto Corsa EVO).
    pub leader_finished: bool,
}
}

impl TelemetryData {
    pub fn speed_kph(&self) -> f32 {
        self.speed * 3.6
    }
    pub fn tcs_active(&self) -> bool {
        self.car_flags & car_flags::TCS != 0
    }
    pub fn speed_limiter_active(&self) -> bool {
        self.car_flags & car_flags::SPEED_LIMITER != 0
    }
    pub fn engine_active(&self) -> bool {
        self.car_flags & car_flags::ENGINE_ACTIVE != 0
    }
    pub fn engine_warning(&self) -> bool {
        self.car_flags & car_flags::ENGINE_WARNING != 0
    }
    pub fn fuel_liters(&self) -> f32 {
        self.fuel_level * self.fuel_capacity
    }
    /// Is the player actively racing?
    pub fn is_racing(&self) -> bool {
        self.game_state == GameState::IngamePlaying
            && matches!(
                self.session_state,
                SessionState::Practice | SessionState::Qualify | SessionState::Race | SessionState::TimeAttack
            )
    }
    /// Lateral g (from local acceleration X).
    pub fn lateral_g(&self) -> f32 {
        self.local_acceleration[0] / 9.81
    }
    /// Longitudinal g (from local acceleration Z).
    pub fn longitudinal_g(&self) -> f32 {
        self.local_acceleration[2] / 9.81
    }
    /// One line for checking a reader by eye.
    pub fn debug_summary(&self) -> String {
        format!(
            "v{} | {:?} | {:?} | {} @ {} | P{}/{} Lap {} | {:.0} km/h | {:.0}/{:.0} RPM | Gear {}",
            self.version,
            self.game_state,
            self.session_state,
            self.car_name,
            self.track_name,
            self.position,
            self.num_participants,
            self.current_lap,
            self.speed_kph(),
            self.rpm,
            self.max_rpm,
            self.gear
        )
    }
}

/// Another car known only by where it is: an id that stays the same through the session, and its place in the world.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct CarPosition {
    pub id: String,
    pub x: f32,
    pub y: f32,
    pub z: f32,
}

/// Data for a single participant (opponent or player).
#[derive(Debug, Clone, PartialEq, Default)]
pub struct ParticipantData {
    /// Native vehicle/entry identity within this session, independent of a driver change; empty when unavailable.
    pub vehicle_id: String,
    pub is_active: bool,
    pub name: String,
    pub car_name: String,
    pub car_class: String,
    pub world_position: [f32; 3],
    pub current_lap_distance: f32,
    pub race_position: i32,
    pub laps_completed: i32,
    pub current_lap: i32,
    pub current_sector: i32,
    /// m/s.
    pub speed: f32,
    pub orientation: [f32; 3],
    pub race_state: RaceState,
    pub pit_mode: PitMode,
    pub fastest_lap_time: f32,
    pub last_lap_time: f32,
    pub current_sector1_time: f32,
    pub current_sector2_time: f32,
    pub current_sector3_time: f32,
    pub highest_flag: u32,
    pub highest_flag_reason: u32,
    pub nationality: u32,
    pub lap_invalidated: bool,
    pub pit_schedule: PitSchedule,
    pub fastest_sector1_time: f32,
    pub fastest_sector2_time: f32,
    pub fastest_sector3_time: f32,
}

impl ParticipantData {
    pub fn speed_kph(&self) -> f32 {
        self.speed * 3.6
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn defaults_follow_the_csharp_initialisers() {
        let t = TelemetryData::default();
        assert!(t.steering_shaft_torque.is_nan() && t.steering_force_output.is_nan());
        assert!(t.steering_force_raw.is_nan());
        assert_eq!((t.tyres_out, t.pit_window_start, t.pit_window_end), (-1, -1, -1));
        assert_eq!((t.track_limit_warnings, t.incident_points, t.max_incident_points, t.penalty_reason), (-1, -1, -1, -1));
        assert_eq!((t.yellow_at_lap_distance, t.battery_charge, t.brake_migration, t.motor_map), (-1.0, -1.0, -1.0, -1));
        assert_eq!(t.game_state, GameState::Exited);
        assert_eq!(t.yellow_flag_state, YellowFlagState::NoFlag);
        assert!(t.participants.is_empty() && t.tyre_slip_angle.is_none());
    }

    #[test]
    fn derived_values() {
        let t = TelemetryData {
            speed: 50.0,
            car_flags: car_flags::TCS | car_flags::ENGINE_ACTIVE,
            fuel_level: 0.5,
            fuel_capacity: 80.0,
            game_state: GameState::IngamePlaying,
            session_state: SessionState::Race,
            ..Default::default()
        };
        assert_eq!(t.speed_kph(), 180.0);
        assert!(t.tcs_active() && t.engine_active() && !t.speed_limiter_active());
        assert_eq!(t.fuel_liters(), 40.0);
        assert!(t.is_racing());
    }
}
