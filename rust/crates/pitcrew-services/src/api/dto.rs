//! The data the client takes and gives (the DTO region of `PitCrewApiClient.cs`), and the rows the sync hands it.
//!
//! `SyncSession`, `SyncTelemetry` and `SyncLapTime` are declared in `LocalTelemetryStore.cs`, `CornerPassData` in
//! `CornerModels.cs` and `RaceUser`/`RaceDetectionResult` in `RaceDetectionService.cs`. Those files are ported
//! elsewhere; the types stand here until then, with the C#'s fields.

use serde::ser::{Serialize, SerializeMap, Serializer};

#[derive(Debug, Clone, Default, PartialEq)]
pub struct AccountDeleteResult {
    pub success: bool,
    /// False when the server blocked the account but still has to finish the wiping.
    pub completed: bool,
    pub wrong_password: bool,
    pub error: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq)]
pub struct DataExportResult {
    pub success: bool,
    pub sessions: i32,
    pub error: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq)]
pub struct RegisterResult {
    pub success: bool,
    pub user_id: i32,
    pub message: Option<String>,
    pub error: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq)]
pub struct LoginResult {
    pub success: bool,
    pub username: Option<String>,
    pub token: Option<String>,
    pub error: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq)]
pub struct SessionResult {
    pub success: bool,
    pub session_id: i32,
    pub error: Option<String>,
}

#[derive(Debug, Clone, Default, PartialEq)]
pub struct SyncResult {
    pub success: bool,
    pub server_session_id: i32,
    pub telemetry_synced: i32,
    pub lap_times_synced: i32,
    /// The local ids of the laps the server took; only these are marked synced (a failed one is sent again).
    pub synced_lap_ids: Vec<i32>,
    pub error: Option<String>,
}

/// The C# keeps the ratings as `decimal`; here they are `f64`.
#[derive(Debug, Clone, PartialEq)]
pub struct DriverRatings {
    pub safety_rating: f64,
    pub safety_class: String,
    pub total_xp: i32,
    pub xp_level: String,
    pub sessions_completed: i32,
    pub total_laps: i32,
    pub total_distance_km: f64,
    pub total_drive_time_hours: f64,
    pub tracks_driven: i32,
    pub cars_driven: i32,
}

impl Default for DriverRatings {
    fn default() -> Self {
        Self {
            safety_rating: 3.00,
            safety_class: "B".to_string(),
            total_xp: 0,
            xp_level: "Rookie".to_string(),
            sessions_completed: 0,
            total_laps: 0,
            total_distance_km: 0.0,
            total_drive_time_hours: 0.0,
            tracks_driven: 0,
            cars_driven: 0,
        }
    }
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct AnalysisRunResult {
    pub analyzed: i32,
    pub skipped: i32,
    pub errors: i32,
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct UpdateInfo {
    pub update_available: bool,
    pub client_version: String,
    pub latest_version: String,
    pub download_url: Option<String>,
    pub release_notes: Option<String>,
    pub mandatory: bool,
    pub filename: Option<String>,
    pub sha256: Option<String>,
}

// The rows of the local database the sync sends are the store's own types (`crate::storage`): one definition for
// the side that reads them from telemetry.db and the side that puts them on the wire.
//
// * `TelemetryUploadBatch`: a telemetry batch made ready once and kept with the rows it holds
//   (`LocalTelemetryStore.UploadBatches.cs`), so a retry sends the same body under the same key.
// * `CornerPassData` (`CornerModels.cs`): its `timestamp` is kept by the store and not sent.
pub use crate::storage::corner_models::CornerPassData;
pub use crate::storage::telemetry_models::{SyncLapTime, SyncSession, SyncTelemetry};
pub use crate::storage::upload_batches::TelemetryUploadBatch;

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct RaceUser {
    pub user_id: i32,
    pub ams_name: String,
    pub username: String,
}

#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct RaceDetectionResult {
    pub pit_crew_users: Vec<RaceUser>,
    pub race_channel_id: Option<i32>,
}

/// A STUN or TURN server for the voice chat (SIPSorcery's `RTCIceServer`, of which the client fills these three).
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct IceServer {
    pub urls: String,
    pub username: Option<String>,
    pub credential: Option<String>,
}

// The fields of a telemetry frame, once: the row the sync reads from the local database (`SyncTelemetry`), the frame
// as it goes to the server (`TelemetryPayload`, snake_case, a null left out) and the copy from one to the other
// (`MapToPayload`). `req`: a plain value in both. `opt`: a plain value in the row, nullable in the payload (a frame
// built by hand may leave it out). `nul`: nullable in both.
macro_rules! payload_type {
    (req $ty:ty) => { $ty };
    ($kind:ident $ty:ty) => { Option<$ty> };
}
macro_rules! to_payload {
    (opt $value:expr) => { Some($value) };
    ($kind:ident $value:expr) => { $value };
}
macro_rules! write_member {
    (req $map:ident $name:expr, $value:expr) => { $map.serialize_entry($name, $value)?; };
    ($kind:ident $map:ident $name:expr, $value:expr) => {
        if let Some(value) = $value {
            $map.serialize_entry($name, value)?;
        }
    };
}
macro_rules! telemetry_fields {
    ($( $kind:ident $name:ident : $ty:ty ),* $(,)?) => {
        /// A telemetry frame as the server takes it.
        #[derive(Debug, Clone, Default, PartialEq)]
        pub struct TelemetryPayload {
            pub session_id: i32,
            pub timestamp: Option<String>,
            $( pub $name: payload_type!($kind $ty), )*
        }

        impl TelemetryPayload {
            /// `MapToPayload`.
            pub fn from_row(session_id: i32, t: &SyncTelemetry) -> Self {
                Self {
                    session_id,
                    timestamp: Some(t.timestamp.clone()),
                    $( $name: to_payload!($kind t.$name), )*
                }
            }
        }

        impl Serialize for TelemetryPayload {
            fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
                let mut map = serializer.serialize_map(None)?;
                map.serialize_entry("session_id", &self.session_id)?;
                if let Some(timestamp) = &self.timestamp {
                    map.serialize_entry("timestamp", timestamp)?;
                }
                $( write_member!($kind map stringify!($name), &self.$name); )*
                map.end()
            }
        }
    };
}

telemetry_fields! {
    // Position & Lap
    req lap: i32, req lap_distance: f32, req current_sector: i32, req lap_invalidated: i32, req position: i32,
    // Tyres off the track (AC, ACC); left out where the game does not give it.
    nul tyres_out: i32,
    // Timing
    req lap_time: f32, opt sector1_time: f32, opt sector2_time: f32, opt sector3_time: f32,
    opt split_ahead: f32, opt split_behind: f32,
    // Inputs
    req throttle: f32, req brake: f32, req steering: f32, opt clutch: f32, opt handbrake: f32,
    // Car State
    req speed: f32, req rpm: f32, req gear: i32,
    opt boost_amount: f32, opt engine_torque: f32, opt turbo_boost: f32, opt brake_bias: f32,
    // Fuel
    req fuel_level: f32,
    // G-forces / Motion
    opt local_accel_x: f32, opt local_accel_y: f32, opt local_accel_z: f32,
    opt orientation_x: f32, opt orientation_y: f32, opt orientation_z: f32,
    opt world_pos_x: f32, opt world_pos_y: f32, opt world_pos_z: f32,
    opt angular_vel_x: f32, opt angular_vel_y: f32, opt angular_vel_z: f32,
    opt local_vel_x: f32, opt local_vel_y: f32, opt local_vel_z: f32,
    // Tyres (FL/FR/RL/RR)
    opt tyre_temp_fl: f32, opt tyre_temp_fr: f32, opt tyre_temp_rl: f32, opt tyre_temp_rr: f32,
    opt tyre_temp_left_fl: f32, opt tyre_temp_left_fr: f32, opt tyre_temp_left_rl: f32, opt tyre_temp_left_rr: f32,
    opt tyre_temp_center_fl: f32, opt tyre_temp_center_fr: f32, opt tyre_temp_center_rl: f32, opt tyre_temp_center_rr: f32,
    opt tyre_temp_right_fl: f32, opt tyre_temp_right_fr: f32, opt tyre_temp_right_rl: f32, opt tyre_temp_right_rr: f32,
    opt tyre_wear_fl: f32, opt tyre_wear_fr: f32, opt tyre_wear_rl: f32, opt tyre_wear_rr: f32,
    opt tyre_pressure_fl: f32, opt tyre_pressure_fr: f32, opt tyre_pressure_rl: f32, opt tyre_pressure_rr: f32,
    opt brake_temp_fl: f32, opt brake_temp_fr: f32, opt brake_temp_rl: f32, opt brake_temp_rr: f32,
    opt brake_damage_fl: f32, opt brake_damage_fr: f32, opt brake_damage_rl: f32, opt brake_damage_rr: f32,
    opt suspension_damage_fl: f32, opt suspension_damage_fr: f32, opt suspension_damage_rl: f32, opt suspension_damage_rr: f32,
    opt suspension_travel_fl: f32, opt suspension_travel_fr: f32, opt suspension_travel_rl: f32, opt suspension_travel_rr: f32,
    opt ride_height_fl: f32, opt ride_height_fr: f32, opt ride_height_rl: f32, opt ride_height_rr: f32,
    opt tyre_rps_fl: f32, opt tyre_rps_fr: f32, opt tyre_rps_rl: f32, opt tyre_rps_rr: f32,
    opt terrain_fl: i32, opt terrain_fr: i32, opt terrain_rl: i32, opt terrain_rr: i32,
    opt tyre_tread_temp_fl: f32, opt tyre_tread_temp_fr: f32, opt tyre_tread_temp_rl: f32, opt tyre_tread_temp_rr: f32,
    opt tyre_layer_temp_fl: f32, opt tyre_layer_temp_fr: f32, opt tyre_layer_temp_rl: f32, opt tyre_layer_temp_rr: f32,
    opt tyre_carcass_temp_fl: f32, opt tyre_carcass_temp_fr: f32, opt tyre_carcass_temp_rl: f32, opt tyre_carcass_temp_rr: f32,
    opt tyre_rim_temp_fl: f32, opt tyre_rim_temp_fr: f32, opt tyre_rim_temp_rl: f32, opt tyre_rim_temp_rr: f32,
    opt tyre_air_temp_fl: f32, opt tyre_air_temp_fr: f32, opt tyre_air_temp_rl: f32, opt tyre_air_temp_rr: f32,
    opt tyre_height_fl: f32, opt tyre_height_fr: f32, opt tyre_height_rl: f32, opt tyre_height_rr: f32,
    opt wheel_pos_y_fl: f32, opt wheel_pos_y_fr: f32, opt wheel_pos_y_rl: f32, opt wheel_pos_y_rr: f32,
    // Temperatures
    opt oil_temp: f32, opt water_temp: f32, opt ambient_temp: f32, opt track_temp: f32,
    // Damage
    opt aero_damage: f32, opt engine_damage: f32, opt crash_state: i32,
    // Clutch
    opt clutch_temp: f32, opt clutch_wear: f32,
    // Pit & Flags
    opt pit_mode: i32, opt pit_schedule: i32, opt flag_colour: i32, opt flag_reason: i32, opt yellow_flag_state: i32,
    // DRS/ERS
    opt drs_state: i32, opt ers_mode: i32,
    // Weather
    opt rain_density: f32, opt snow_density: f32, opt wind_speed: f32,
    // Wings
    opt wing_front: f32, opt wing_rear: f32,
    // Sector benchmarks
    opt world_fastest_s1: f32, opt world_fastest_s2: f32, opt world_fastest_s3: f32, opt num_sectors: i32,
}
