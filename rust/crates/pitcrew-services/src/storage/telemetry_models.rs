//! Port of the "Data Models" region of `LocalTelemetryStore.cs`: the record the store saves per frame and what its
//! read and sync methods give back.

use super::dotnet::{DateTime, SdsRow, StoreResult};
use rusqlite::Row;

/// Complete telemetry record for database storage.
/// Maps all relevant shared memory fields to the SQLite schema.
#[derive(Debug, Clone, PartialEq)]
pub struct TelemetryRecord {
    pub tyres_out: i32,
    pub track_limits_json: Option<String>,

    // Position & Lap
    pub lap: i32,
    pub lap_distance: f32,
    pub current_sector: i32,
    pub lap_invalidated: bool,
    pub position: i32,

    // Timing
    pub lap_time: f32,
    pub sector1_time: f32,
    pub sector2_time: f32,
    pub sector3_time: f32,
    pub split_ahead: f32,
    pub split_behind: f32,

    // Inputs
    pub throttle: f32,
    pub brake: f32,
    pub steering: f32,
    pub clutch: f32,
    pub handbrake: f32,

    // Car State
    pub speed: f32,
    pub rpm: f32,
    pub gear: i32,
    pub boost_amount: f32,
    pub engine_torque: f32,
    pub turbo_boost: f32,
    pub brake_bias: f32,

    // Fuel
    pub fuel_level: f32,

    // Motion / G-forces
    pub local_acceleration: Option<Vec<f32>>,
    pub orientation: Option<Vec<f32>>,
    pub world_position: Option<Vec<f32>>,
    pub angular_velocity: Option<Vec<f32>>,
    pub local_velocity: Option<Vec<f32>>,

    // Tyres (FL, FR, RL, RR)
    pub tyre_temp: Option<Vec<f32>>,
    pub tyre_temp_left: Option<Vec<f32>>,
    pub tyre_temp_center: Option<Vec<f32>>,
    pub tyre_temp_right: Option<Vec<f32>>,
    pub tyre_wear: Option<Vec<f32>>,
    pub tyre_pressure: Option<Vec<f32>>,
    pub brake_temp: Option<Vec<f32>>,
    pub brake_damage: Option<Vec<f32>>,
    pub suspension_damage: Option<Vec<f32>>,
    pub suspension_travel: Option<Vec<f32>>,
    pub ride_height: Option<Vec<f32>>,
    pub tyre_rps: Option<Vec<f32>>,
    pub terrain: Option<Vec<u32>>,
    pub tyre_tread_temp: Option<Vec<f32>>,
    pub tyre_layer_temp: Option<Vec<f32>>,
    pub tyre_carcass_temp: Option<Vec<f32>>,
    pub tyre_rim_temp: Option<Vec<f32>>,
    pub tyre_air_temp: Option<Vec<f32>>,
    pub tyre_height: Option<Vec<f32>>,
    pub wheel_pos_y: Option<Vec<f32>>,
    pub tyre_slip_angle: Option<Vec<f32>>,
    pub tyre_load: Option<Vec<f32>>,
    pub tyre_camber: Option<Vec<f32>>,
    pub tyre_aligning_torque: Option<Vec<f32>>,
    pub steering_shaft_torque: f32,
    pub steering_force_raw: f32,

    // Temperatures
    pub oil_temp: f32,
    pub water_temp: f32,
    pub ambient_temp: f32,
    pub track_temp: f32,

    // Damage
    pub aero_damage: f32,
    pub engine_damage: f32,
    pub crash_state: i32,

    // Clutch
    pub clutch_temp: f32,
    pub clutch_wear: f32,

    // Pit & Flags
    pub pit_mode: i32,
    pub pit_schedule: i32,
    pub flag_colour: i32,
    pub flag_reason: i32,
    pub yellow_flag_state: i32,

    // DRS/ERS
    pub drs_state: i32,
    pub ers_mode: i32,
    /// Hybrid battery 0 to 1, -1 when the game gives none (stored as NULL).
    pub battery_charge: f32,
    pub electric_motor_state: i32,
    /// Brake migration 0 to 2.5, -1 when none (stored as NULL).
    pub brake_migration: f32,
    /// Hybrid motor map level, -1 when none (stored as NULL).
    pub motor_map: i32,

    // Weather
    pub rain_density: f32,
    pub snow_density: f32,
    pub wind_speed: f32,

    // Wings
    pub wing_front: f32,
    pub wing_rear: f32,

    // Sector benchmarks
    pub world_fastest_s1: f32,
    pub world_fastest_s2: f32,
    pub world_fastest_s3: f32,
    pub num_sectors: i32,
}

impl Default for TelemetryRecord {
    fn default() -> Self {
        TelemetryRecord {
            tyres_out: -1,
            track_limits_json: None,
            lap: 0,
            lap_distance: 0.0,
            current_sector: 0,
            lap_invalidated: false,
            position: 0,
            lap_time: 0.0,
            sector1_time: 0.0,
            sector2_time: 0.0,
            sector3_time: 0.0,
            split_ahead: 0.0,
            split_behind: 0.0,
            throttle: 0.0,
            brake: 0.0,
            steering: 0.0,
            clutch: 0.0,
            handbrake: 0.0,
            speed: 0.0,
            rpm: 0.0,
            gear: 0,
            boost_amount: 0.0,
            engine_torque: 0.0,
            turbo_boost: 0.0,
            brake_bias: 0.0,
            fuel_level: 0.0,
            local_acceleration: None,
            orientation: None,
            world_position: None,
            angular_velocity: None,
            local_velocity: None,
            tyre_temp: None,
            tyre_temp_left: None,
            tyre_temp_center: None,
            tyre_temp_right: None,
            tyre_wear: None,
            tyre_pressure: None,
            brake_temp: None,
            brake_damage: None,
            suspension_damage: None,
            suspension_travel: None,
            ride_height: None,
            tyre_rps: None,
            terrain: None,
            tyre_tread_temp: None,
            tyre_layer_temp: None,
            tyre_carcass_temp: None,
            tyre_rim_temp: None,
            tyre_air_temp: None,
            tyre_height: None,
            wheel_pos_y: None,
            tyre_slip_angle: None,
            tyre_load: None,
            tyre_camber: None,
            tyre_aligning_torque: None,
            steering_shaft_torque: f32::NAN,
            steering_force_raw: f32::NAN,
            oil_temp: 0.0,
            water_temp: 0.0,
            ambient_temp: 0.0,
            track_temp: 0.0,
            aero_damage: 0.0,
            engine_damage: 0.0,
            crash_state: 0,
            clutch_temp: 0.0,
            clutch_wear: 0.0,
            pit_mode: 0,
            pit_schedule: 0,
            flag_colour: 0,
            flag_reason: 0,
            yellow_flag_state: 0,
            drs_state: 0,
            ers_mode: 0,
            battery_charge: -1.0,
            electric_motor_state: 0,
            brake_migration: -1.0,
            motor_map: -1,
            rain_density: 0.0,
            snow_density: 0.0,
            wind_speed: 0.0,
            wing_front: 0.0,
            wing_rear: 0.0,
            world_fastest_s1: 0.0,
            world_fastest_s2: 0.0,
            world_fastest_s3: 0.0,
            num_sectors: 0,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct SessionInfo {
    pub id: i32,
    pub game: String,
    pub track: String,
    pub track_variation: String,
    pub car: String,
    pub session_type: String,
    /// `DateTime.MinValue` when the text in the database is no date.
    pub started_at: DateTime,
    pub ended_at: Option<DateTime>,
    pub synced: bool,
    pub record_count: i32,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct SyncStats {
    pub unsynced_sessions: i32,
    pub unsynced_telemetry: i32,
    pub unsynced_lap_times: i32,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct SyncSession {
    pub client_session_id: String,
    pub local_id: i32,
    pub track: String,
    pub car: String,
    pub session_type: String,
    pub started_at: String,
    pub ended_at: Option<String>,

    // Extended metadata
    pub track_variation: Option<String>,
    pub car_class: Option<String>,
    pub track_length: f32,
    pub game_name: Option<String>,

    // Setup (basic)
    pub setup_brake_bias: f32,
    pub setup_tyre_pressure_fl: f32,
    pub setup_tyre_pressure_fr: f32,
    pub setup_tyre_pressure_rl: f32,
    pub setup_tyre_pressure_rr: f32,
    pub setup_anti_lock: i32,
    pub setup_traction_control: i32,

    // Setup (extended: aero, fuel, compounds, ride height, electronics)
    pub setup_wing_front: f32,
    pub setup_wing_rear: f32,
    pub setup_fuel_capacity: f32,
    pub setup_fuel_start: f32,
    pub setup_tyre_compound_fl: Option<String>,
    pub setup_tyre_compound_fr: Option<String>,
    pub setup_tyre_compound_rl: Option<String>,
    pub setup_tyre_compound_rr: Option<String>,
    pub setup_ride_height_fl: f32,
    pub setup_ride_height_fr: f32,
    pub setup_ride_height_rl: f32,
    pub setup_ride_height_rr: f32,
    pub setup_ers_mode: i32,
    pub setup_max_rpm: f32,
    pub setup_num_gears: i32,

    // Weather (initial snapshot)
    pub weather_ambient_temp: f32,
    pub weather_track_temp: f32,
    pub weather_rain_density: f32,
    pub weather_wind_speed: f32,

    // Weather (summary)
    pub weather_avg_rain: f32,
    pub weather_max_rain: f32,
    pub weather_avg_ambient_temp: f32,
    pub weather_min_ambient_temp: f32,
    pub weather_max_ambient_temp: f32,
    pub weather_avg_track_temp: f32,
    pub weather_avg_wind_speed: f32,
}

/// A stored number, 0 when there is none or it is not finite. SQLite keeps an infinity the game or a sum gave, and
/// JSON has no way to write it: the serializer throws, the batch fails, and it fails again at every sync, so that
/// session's telemetry never reaches the server. (17 Oct 2026: one player's 39 sessions arrived with their laps and
/// without a single frame; the cause on that PC is not known, this is one way it happens.)
pub(crate) fn get_float(row: &Row, ordinal: usize) -> StoreResult<f32> {
    if row.is_null(ordinal)? {
        return Ok(0.0);
    }
    let value = row.float(ordinal)?;
    Ok(if value.is_finite() { value } else { 0.0 })
}

pub(crate) fn get_int(row: &Row, ordinal: usize) -> StoreResult<i32> {
    if row.is_null(ordinal)? {
        Ok(0)
    } else {
        row.int32(ordinal)
    }
}

/// The frame as the sync sends it. One list gives the struct and the reader of `GetUnsyncedTelemetry`: the fields
/// in the order the C# class declares them, each with its place in that method's SELECT.
macro_rules! sync_telemetry {
    (@type f) => { f32 };
    (@type i) => { i32 };
    (@get f $row:ident $at:expr) => { get_float($row, $at)? };
    (@get i $row:ident $at:expr) => { get_int($row, $at)? };
    (@show f $value:expr) => { Ok($value) };
    (@show i $value:expr) => { Err($value) };
    ($( $(#[$meta:meta])* $name:ident : $kind:tt @ $at:expr ),* $(,)?) => {
        #[derive(Debug, Clone, PartialEq, Default)]
        pub struct SyncTelemetry {
            pub local_id: i32,
            pub timestamp: String,
            /// AC and ACC's numberOfTyresOut (0..4); `None` where the game does not give it. The server's off-track
            /// measure.
            pub tyres_out: Option<i32>,
            $( $(#[$meta])* pub $name: sync_telemetry!(@type $kind), )*
        }

        #[cfg(test)]
        impl SyncTelemetry {
            /// Every channel by name, a float as `Ok` and an integer as `Err` (for the parity tests).
            pub(crate) fn each_channel(&self, each: &mut dyn FnMut(&'static str, Result<f32, i32>)) {
                $( each(stringify!($name), sync_telemetry!(@show $kind self.$name)); )*
            }
        }

        /// One row of the SELECT of `GetUnsyncedTelemetry` (id, timestamp, 144 channels, tyres_out).
        pub(crate) fn read_sync_telemetry(row: &Row) -> StoreResult<SyncTelemetry> {
            Ok(SyncTelemetry {
                local_id: row.int32(0)?,
                timestamp: row.string(1)?,
                tyres_out: if row.is_null(SYNC_TELEMETRY_TYRES_OUT)? { None } else { Some(row.int32(SYNC_TELEMETRY_TYRES_OUT)?) },
                $( $name: sync_telemetry!(@get $kind row $at), )*
            })
        }
    };
}

/// The place of `tyres_out`, the last column of the SELECT.
const SYNC_TELEMETRY_TYRES_OUT: usize = 146;

sync_telemetry! {
    // Position & Lap
    lap: i @ 2, lap_distance: f @ 3, current_sector: i @ 4, lap_invalidated: i @ 5, position: i @ 6,
    // Timing
    lap_time: f @ 7, sector1_time: f @ 8, sector2_time: f @ 9, sector3_time: f @ 10, split_ahead: f @ 11,
    split_behind: f @ 12,
    // Inputs
    throttle: f @ 13, brake: f @ 14, steering: f @ 15, clutch: f @ 16, handbrake: f @ 17,
    // Car State
    speed: f @ 18, rpm: f @ 19, gear: i @ 20, boost_amount: f @ 21, engine_torque: f @ 22, turbo_boost: f @ 23,
    brake_bias: f @ 24,
    // Fuel
    fuel_level: f @ 25,
    // G-forces / Motion
    local_accel_x: f @ 26, local_accel_y: f @ 27, local_accel_z: f @ 28,
    orientation_x: f @ 29, orientation_y: f @ 30, orientation_z: f @ 31,
    world_pos_x: f @ 32, world_pos_y: f @ 33, world_pos_z: f @ 34,
    angular_vel_x: f @ 35, angular_vel_y: f @ 36, angular_vel_z: f @ 37,
    local_vel_x: f @ 38, local_vel_y: f @ 39, local_vel_z: f @ 40,
    // Tyres (FL/FR/RL/RR)
    tyre_temp_fl: f @ 41, tyre_temp_fr: f @ 42, tyre_temp_rl: f @ 43, tyre_temp_rr: f @ 44,
    tyre_temp_left_fl: f @ 45, tyre_temp_left_fr: f @ 46, tyre_temp_left_rl: f @ 47, tyre_temp_left_rr: f @ 48,
    tyre_temp_center_fl: f @ 49, tyre_temp_center_fr: f @ 50, tyre_temp_center_rl: f @ 51, tyre_temp_center_rr: f @ 52,
    tyre_temp_right_fl: f @ 53, tyre_temp_right_fr: f @ 54, tyre_temp_right_rl: f @ 55, tyre_temp_right_rr: f @ 56,
    tyre_wear_fl: f @ 57, tyre_wear_fr: f @ 58, tyre_wear_rl: f @ 59, tyre_wear_rr: f @ 60,
    tyre_pressure_fl: f @ 61, tyre_pressure_fr: f @ 62, tyre_pressure_rl: f @ 63, tyre_pressure_rr: f @ 64,
    brake_temp_fl: f @ 65, brake_temp_fr: f @ 66, brake_temp_rl: f @ 67, brake_temp_rr: f @ 68,
    brake_damage_fl: f @ 69, brake_damage_fr: f @ 70, brake_damage_rl: f @ 71, brake_damage_rr: f @ 72,
    suspension_damage_fl: f @ 73, suspension_damage_fr: f @ 74, suspension_damage_rl: f @ 75,
    suspension_damage_rr: f @ 76,
    suspension_travel_fl: f @ 77, suspension_travel_fr: f @ 78, suspension_travel_rl: f @ 79,
    suspension_travel_rr: f @ 80,
    ride_height_fl: f @ 81, ride_height_fr: f @ 82, ride_height_rl: f @ 83, ride_height_rr: f @ 84,
    tyre_rps_fl: f @ 85, tyre_rps_fr: f @ 86, tyre_rps_rl: f @ 87, tyre_rps_rr: f @ 88,
    terrain_fl: i @ 89, terrain_fr: i @ 90, terrain_rl: i @ 91, terrain_rr: i @ 92,
    tyre_tread_temp_fl: f @ 93, tyre_tread_temp_fr: f @ 94, tyre_tread_temp_rl: f @ 95, tyre_tread_temp_rr: f @ 96,
    tyre_layer_temp_fl: f @ 97, tyre_layer_temp_fr: f @ 98, tyre_layer_temp_rl: f @ 99, tyre_layer_temp_rr: f @ 100,
    tyre_carcass_temp_fl: f @ 101, tyre_carcass_temp_fr: f @ 102, tyre_carcass_temp_rl: f @ 103,
    tyre_carcass_temp_rr: f @ 104,
    tyre_rim_temp_fl: f @ 105, tyre_rim_temp_fr: f @ 106, tyre_rim_temp_rl: f @ 107, tyre_rim_temp_rr: f @ 108,
    tyre_air_temp_fl: f @ 109, tyre_air_temp_fr: f @ 110, tyre_air_temp_rl: f @ 111, tyre_air_temp_rr: f @ 112,
    tyre_height_fl: f @ 113, tyre_height_fr: f @ 114, tyre_height_rl: f @ 115, tyre_height_rr: f @ 116,
    wheel_pos_y_fl: f @ 117, wheel_pos_y_fr: f @ 118, wheel_pos_y_rl: f @ 119, wheel_pos_y_rr: f @ 120,
    // Temperatures
    oil_temp: f @ 121, water_temp: f @ 122, ambient_temp: f @ 123, track_temp: f @ 124,
    // Damage
    aero_damage: f @ 125, engine_damage: f @ 126, crash_state: i @ 127,
    // Clutch
    clutch_temp: f @ 128, clutch_wear: f @ 129,
    // Pit & Flags
    pit_mode: i @ 130, pit_schedule: i @ 131, flag_colour: i @ 132, flag_reason: i @ 133, yellow_flag_state: i @ 134,
    // DRS/ERS
    drs_state: i @ 135, ers_mode: i @ 136,
    // Weather
    rain_density: f @ 137, snow_density: f @ 138, wind_speed: f @ 139,
    // Wings
    wing_front: f @ 140, wing_rear: f @ 141,
    // Sector benchmarks
    world_fastest_s1: f @ 142, world_fastest_s2: f @ 143, world_fastest_s3: f @ 144, num_sectors: i @ 145,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct SyncLapTime {
    pub local_id: i32,
    pub lap_number: i32,
    pub lap_time: f32,
    pub sector1: Option<f32>,
    pub sector2: Option<f32>,
    pub sector3: Option<f32>,
    pub valid: bool,
    pub timestamp: String,
}

/// Telemetry position point for local lap rendering.
/// Maps to CircuitTopViewRenderer.LapPoint in the App project.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct LocalLapPositionPoint {
    pub x: f64,
    pub z: f64,
    pub dist: f64,
    pub speed: f64,
    pub throttle: f64,
    pub brake: f64,
    pub steering: f64,
    pub gear: i32,
    pub clutch: f64,
    /// Tyre temps: [4 corners][3 zones: left/center/right]. FL=0, FR=1, RL=2, RR=3.
    pub tyre_temps: Option<[[f64; 3]; 4]>,
    /// Brake temps: [FL, FR, RL, RR].
    pub brake_temps: Option<[f64; 4]>,
}

/// Lap info for the all-track lap selector (any car, any session on a track).
#[derive(Debug, Clone, PartialEq, Default)]
pub struct TrackLapInfo {
    pub session_id: i32,
    pub lap_number: i32,
    pub lap_time: f32,
    pub car: String,
    pub session_type: String,
    pub session_date: String,
    pub game_name: String,
    pub player_name: String,
    /// The server's id of this session when it was uploaded, else 0 (GetAllLapsForTrack).
    pub server_session_id: i32,
    /// A lap from this PC's own database (the Jack tab loads it locally, tag "local:session:lap").
    pub local: bool,
}

/// One line of a language pack (the tuple of `SaveTranslations` and `GetTranslations`).
#[derive(Debug, Clone, PartialEq, Default)]
pub struct CoachingTranslation {
    pub coach: String,
    pub trigger_type: String,
    pub variant_index: i32,
    pub text: String,
    pub is_static: bool,
    pub has_audio: bool,
    pub audio_filename: Option<String>,
}
