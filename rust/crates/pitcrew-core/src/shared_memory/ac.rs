//! Port of `SharedMemory/ACSharedMemoryReader.cs`.
//!
//! Reads telemetry data from Assetto Corsa shared memory. AC uses 3 separate memory-mapped files:
//!   - Local\acpmf_physics   (580 bytes, ~333Hz)
//!   - Local\acpmf_graphics  (288 bytes, ~60Hz)
//!   - Local\acpmf_static    (648 bytes, once at session start)
//!
//! All structs use Pack=4 alignment and UTF-16 (wchar_t) strings. Offsets verified against
//! mdjarv/assettocorsasharedmemory + Marshal.OffsetOf. Maps AC data to PitCrew's `TelemetryData` model for unified
//! coaching.
//!
//! [`AcFrameParser`] turns copies of the three pages into [`TelemetryData`] and runs anywhere;
//! [`AcSharedMemoryReader`] connects, copies and watches for a game that has gone.

use super::ac_pages::{wide_string, PageMaps, ACPMF_NAMES};
use super::bytes::{f32_at, f32s_at, i32_at};
use super::{
    ac_content_names, enum_cast, process_check, tyre_wear_scale, ConnectionChanged, ConnectionState, GameRunningCheck,
    InvalidFrame, MapError, TelemetryReader,
};
use crate::models::{drs_state, FlagColour, GameState, PitMode, RaceState, ReplayTelemetry, SessionState, TelemetryData};

/// AC string sizes (wchar_t = 2 bytes per char): char[33] → 66 bytes.
const AC_STRING_MAX: usize = 33;
/// char[15] → 30 bytes (smVersion, acVersion, trackConfig, time strings).
const AC_SHORT_STRING_MAX: usize = 15;

/// Where the fields the parser uses begin, as the C# reader's running offset reaches them (Pack=4: a wchar_t field
/// that ends on a half word is followed by 2 bytes of padding when an int or float comes next).
pub mod offsets {
    // SPageFilePhysics
    pub const P_PACKET_ID: usize = 0;
    pub const P_GAS: usize = 4;
    pub const P_BRAKE: usize = 8;
    pub const P_FUEL: usize = 12;
    pub const P_GEAR: usize = 16;
    pub const P_RPMS: usize = 20;
    pub const P_STEER_ANGLE: usize = 24;
    pub const P_SPEED_KMH: usize = 28;
    /// velocity[3]: in world axes (localVelocity, further on, is in the car's).
    pub const P_VELOCITY: usize = 32;
    pub const P_ACC_G: usize = 44;
    /// wheelLoad[4] (N; not filled in old versions, but still in memory).
    pub const P_WHEEL_LOAD: usize = 72;
    pub const P_WHEELS_PRESSURE: usize = 88;
    pub const P_WHEEL_ANGULAR_SPEED: usize = 104;
    pub const P_TYRE_WEAR: usize = 120;
    pub const P_TYRE_CORE_TEMPERATURE: usize = 152;
    pub const P_CAMBER_RAD: usize = 168;
    pub const P_SUSPENSION_TRAVEL: usize = 184;
    pub const P_DRS: usize = 200;
    pub const P_HEADING: usize = 208;
    pub const P_PITCH: usize = 212;
    pub const P_ROLL: usize = 216;
    /// carDamage[5] (front, rear, left, right, ???).
    pub const P_CAR_DAMAGE: usize = 224;
    /// numberOfTyresOut: tyres off the track surface (AC gives no surface per wheel).
    pub const P_TYRES_OUT: usize = 244;
    pub const P_PIT_LIMITER_ON: usize = 248;
    pub const P_ABS: usize = 252;
    /// rideHeight[2] (front, rear), in metres.
    pub const P_RIDE_HEIGHT: usize = 268;
    pub const P_TURBO_BOOST: usize = 276;
    /// since 1.6 (airDensity, before it, is not the air temperature).
    pub const P_AIR_TEMP: usize = 288;
    pub const P_ROAD_TEMP: usize = 292;
    /// localAngularVel[3] (rad/s, the car's own axes: [1] is the yaw rate).
    pub const P_LOCAL_ANGULAR_VELOCITY: usize = 296;
    pub const P_FINAL_FF: usize = 308;
    /// ersPowerLevel.
    pub const P_ERS_POWER_LEVEL: usize = 324;
    pub const P_BRAKE_TEMP: usize = 348;
    pub const P_CLUTCH: usize = 364;
    /// tyreTempI/M/O[4]: tread temperatures inner/middle/outer (°C), as AMS2's three zones.
    pub const P_TYRE_TEMP_I: usize = 368;
    pub const P_TYRE_TEMP_M: usize = 384;
    pub const P_TYRE_TEMP_O: usize = 400;
    /// since 1.11, after tyreContactPoint/Normal/Heading[4] (3 × 48 bytes).
    pub const P_BRAKE_BIAS: usize = 564;
    /// since 1.12: localVelocity[3], more accurate than velocity[] above.
    pub const P_LOCAL_VELOCITY: usize = 568;
    /// One past localVelocity: what every version of the page since 1.12 has.
    pub const P_END: usize = 580;
    /// since 1.14: P2PActivations, P2PStatus, currentMaxRpm, then mz[4] (the self-aligning torque per wheel, what
    /// the force feedback is made of), fx[4], fy[4], slipRatio[4], then slipAngle[4].
    pub const P_ALIGNING_TORQUE: usize = 592;
    pub const P_SLIP_ANGLE: usize = 656;

    // SPageFileGraphic
    pub const G_PACKET_ID: usize = 0;
    pub const G_STATUS: usize = 4;
    pub const G_SESSION: usize = 8;
    /// After currentTime, lastTime, bestTime and split: four wchar_t[15] display strings.
    pub const G_COMPLETED_LAPS: usize = 132;
    pub const G_POSITION: usize = 136;
    pub const G_I_CURRENT_TIME: usize = 140;
    pub const G_I_LAST_TIME: usize = 144;
    pub const G_I_BEST_TIME: usize = 148;
    pub const G_IS_IN_PIT: usize = 160;
    pub const G_CURRENT_SECTOR_INDEX: usize = 164;
    pub const G_LAST_SECTOR_TIME: usize = 168;
    /// numberOfLaps: the race's laps (Carlo had no race length in Assetto Corsa and never gave a fuel plan).
    pub const G_NUMBER_OF_LAPS: usize = 172;
    /// tyreCompound: wchar_t[33] = 66 bytes, then 2 bytes of padding (242 % 4 = 2 → 244).
    pub const G_TYRE_COMPOUND: usize = 176;
    pub const G_REPLAY_TIME_MULTIPLIER: usize = 244;
    pub const G_NORMALIZED_CAR_POSITION: usize = 248;
    pub const G_CAR_COORDINATES: usize = 252;
    /// flag: int (AC_FLAG_TYPE: 0 none, 1 blue, 2 yellow, 3 black, 4 white, 5 chequered, 6 penalty).
    pub const G_FLAG: usize = 268;
    /// One past the flag: the last field the parser reads. AC has no isValidLap in the graphics struct.
    pub const G_END: usize = 272;

    // SPageFileStatic
    pub const S_SM_VERSION: usize = 0;
    pub const S_AC_VERSION: usize = 30;
    pub const S_NUM_CARS: usize = 64;
    pub const S_CAR_MODEL: usize = 68;
    pub const S_TRACK: usize = 134;
    pub const S_PLAYER_NAME: usize = 200;
    pub const S_PLAYER_SURNAME: usize = 266;
    /// playerNick: wchar_t[33] = 66 bytes (next is int, 398 % 4 = 2 → +2 padding).
    pub const S_PLAYER_NICK: usize = 332;
    pub const S_SECTOR_COUNT: usize = 400;
    pub const S_MAX_RPM: usize = 412;
    /// maxFuel: float (tank capacity in litres).
    pub const S_MAX_FUEL: usize = 416;
    /// since 1.7.2: trackSPlineLength, float (track length in metres).
    pub const S_TRACK_SPLINE_LENGTH: usize = 520;
    /// trackConfiguration: wchar_t[15] = 30 bytes (next is float, 554 % 4 = 2 → +2 padding).
    pub const S_TRACK_CONFIGURATION: usize = 524;
    /// One past the track configuration: the last field the parser reads (the whole struct is 648 bytes).
    pub const S_END: usize = 554;
}

use offsets::*;

/// How many bytes of each page the reader copies: physics up to and including slipAngle[4] when the page has it.
pub const AC_PHYSICS_READ_SIZE: usize = P_SLIP_ANGLE + 16;
pub const AC_GRAPHICS_READ_SIZE: usize = G_END;
pub const AC_STATIC_READ_SIZE: usize = S_END;

// AC status constants
const AC_STATUS_OFF: i32 = 0;
const AC_STATUS_REPLAY: i32 = 1;
const AC_STATUS_LIVE: i32 = 2;
const AC_STATUS_PAUSE: i32 = 3;

// AC session type constants
const AC_SESSION_PRACTICE: i32 = 0;
const AC_SESSION_QUALIFY: i32 = 1;
const AC_SESSION_RACE: i32 = 2;
const AC_SESSION_HOTLAP: i32 = 3;
const AC_SESSION_TIME_ATTACK: i32 = 4;

fn map_ac_status(ac_status: i32) -> GameState {
    match ac_status {
        AC_STATUS_OFF => GameState::FrontEnd,
        AC_STATUS_REPLAY => GameState::IngameReplay,
        AC_STATUS_LIVE => GameState::IngamePlaying,
        AC_STATUS_PAUSE => GameState::IngamePaused,
        _ => GameState::Exited,
    }
}

fn map_ac_session_type(ac_session: i32) -> SessionState {
    match ac_session {
        AC_SESSION_PRACTICE => SessionState::Practice,
        AC_SESSION_QUALIFY => SessionState::Qualify,
        AC_SESSION_RACE => SessionState::Race,
        AC_SESSION_HOTLAP => SessionState::TimeAttack,
        AC_SESSION_TIME_ATTACK => SessionState::TimeAttack,
        // Drift (5), drag (6) and anything newer.
        _ => SessionState::Practice,
    }
}

struct AcPhysicsData {
    packet_id: i32,
    gas: f32,
    brake: f32,
    fuel: f32,
    gear: i32,
    rpms: i32,
    steer_angle: f32,
    speed_kmh: f32,
    local_velocity: [f32; 3],
    /// m/s in world axes.
    velocity: [f32; 3],
    /// rad/s, [1] the yaw rate.
    local_angular_velocity: [f32; 3],
    steering_force_raw: f32,
    acc_g: [f32; 3],
    wheels_pressure: [f32; 4],
    wheel_angular_speed: [f32; 4],
    tyre_wear: [f32; 4],
    tyre_core_temperature: [f32; 4],
    // tread surface: inner, middle, outer
    tyre_temp_i: [f32; 4],
    tyre_temp_m: [f32; 4],
    tyre_temp_o: [f32; 4],
    wheel_load: [f32; 4],
    camber_rad: [f32; 4],
    slip_angle: Option<[f32; 4]>,
    aligning_torque: Option<[f32; 4]>,
    suspension_travel: [f32; 4],
    drs_enabled: bool,
    heading: f32,
    pitch: f32,
    roll: f32,
    car_damage: [f32; 5],
    tyres_out: i32,
    pit_limiter_on: bool,
    abs: f32,
    ride_height: [f32; 4],
    air_temp: f32,
    road_temp: f32,
    ers_deployment_mode: i32,
    brake_temp: [f32; 4],
    clutch: f32,
    brake_bias: f32,
}

struct AcGraphicsData {
    packet_id: i32,
    status: i32,
    session: i32,
    completed_laps: i32,
    position: i32,
    i_current_time: i32,
    i_last_time: i32,
    i_best_time: i32,
    is_in_pit: bool,
    current_sector_index: i32,
    last_sector_time: i32,
    normalized_car_position: f32,
    car_coordinates: [f32; 3],
    flag: i32,
    number_of_laps: i32,
    replay_multiplier: f32,
}

fn read_physics(a: &[u8]) -> AcPhysicsData {
    // rideHeight[2] (front, rear), in metres: in cm like AMS2 and the database (the recorded AC sessions ran
    // 0.068..0.325, so every frame looked bottomed out to the cm checks: BottomingWatch, Carlo's stint data, the
    // offline report).
    let ride_height_front = f32_at(a, P_RIDE_HEIGHT) * 100.0;
    let ride_height_rear = f32_at(a, P_RIDE_HEIGHT + 4) * 100.0;
    AcPhysicsData {
        packet_id: i32_at(a, P_PACKET_ID),
        gas: f32_at(a, P_GAS),
        brake: f32_at(a, P_BRAKE),
        fuel: f32_at(a, P_FUEL),
        gear: i32_at(a, P_GEAR),
        rpms: i32_at(a, P_RPMS),
        steer_angle: f32_at(a, P_STEER_ANGLE),
        speed_kmh: f32_at(a, P_SPEED_KMH),
        velocity: f32s_at(a, P_VELOCITY),
        acc_g: f32s_at(a, P_ACC_G),
        wheel_load: f32s_at(a, P_WHEEL_LOAD),
        wheels_pressure: f32s_at(a, P_WHEELS_PRESSURE),
        wheel_angular_speed: f32s_at(a, P_WHEEL_ANGULAR_SPEED),
        tyre_wear: f32s_at(a, P_TYRE_WEAR),
        tyre_core_temperature: f32s_at(a, P_TYRE_CORE_TEMPERATURE),
        camber_rad: f32s_at(a, P_CAMBER_RAD),
        suspension_travel: f32s_at(a, P_SUSPENSION_TRAVEL),
        drs_enabled: f32_at(a, P_DRS) > 0.0,
        heading: f32_at(a, P_HEADING),
        pitch: f32_at(a, P_PITCH),
        roll: f32_at(a, P_ROLL),
        car_damage: f32s_at(a, P_CAR_DAMAGE),
        tyres_out: i32_at(a, P_TYRES_OUT),
        pit_limiter_on: i32_at(a, P_PIT_LIMITER_ON) > 0,
        abs: f32_at(a, P_ABS),
        ride_height: [ride_height_front, ride_height_front, ride_height_rear, ride_height_rear],
        air_temp: f32_at(a, P_AIR_TEMP),
        road_temp: f32_at(a, P_ROAD_TEMP),
        // Skipped until 10 November 2026, so Jack's over- and understeer and Carlo's countersteer count never saw the
        // car rotate in AC (BalanceDetector, StintData).
        local_angular_velocity: f32s_at(a, P_LOCAL_ANGULAR_VELOCITY),
        steering_force_raw: f32_at(a, P_FINAL_FF),
        ers_deployment_mode: i32_at(a, P_ERS_POWER_LEVEL),
        brake_temp: f32s_at(a, P_BRAKE_TEMP),
        clutch: f32_at(a, P_CLUTCH),
        tyre_temp_i: f32s_at(a, P_TYRE_TEMP_I),
        tyre_temp_m: f32s_at(a, P_TYRE_TEMP_M),
        tyre_temp_o: f32s_at(a, P_TYRE_TEMP_O),
        brake_bias: f32_at(a, P_BRAKE_BIAS),
        local_velocity: f32s_at(a, P_LOCAL_VELOCITY),
        slip_angle: (a.len() >= P_SLIP_ANGLE + 16).then(|| f32s_at(a, P_SLIP_ANGLE)),
        aligning_torque: (a.len() >= P_ALIGNING_TORQUE + 16).then(|| f32s_at(a, P_ALIGNING_TORQUE)),
    }
}

fn read_graphics(a: &[u8]) -> AcGraphicsData {
    AcGraphicsData {
        packet_id: i32_at(a, G_PACKET_ID),
        status: i32_at(a, G_STATUS),
        session: i32_at(a, G_SESSION),
        completed_laps: i32_at(a, G_COMPLETED_LAPS),
        position: i32_at(a, G_POSITION),
        i_current_time: i32_at(a, G_I_CURRENT_TIME),
        i_last_time: i32_at(a, G_I_LAST_TIME),
        i_best_time: i32_at(a, G_I_BEST_TIME),
        is_in_pit: i32_at(a, G_IS_IN_PIT) > 0,
        current_sector_index: i32_at(a, G_CURRENT_SECTOR_INDEX),
        last_sector_time: i32_at(a, G_LAST_SECTOR_TIME),
        number_of_laps: i32_at(a, G_NUMBER_OF_LAPS),
        replay_multiplier: f32_at(a, G_REPLAY_TIME_MULTIPLIER),
        normalized_car_position: f32_at(a, G_NORMALIZED_CAR_POSITION),
        car_coordinates: f32s_at(a, G_CAR_COORDINATES),
        flag: i32_at(a, G_FLAG),
    }
}

/// One tread zone of each tyre, the way AMS2 gives them: left and right as seen from the car (the HUD and Carlo's
/// camber and pressure checks read them that way). AC gives inner and outer, so on the left wheels (FL, RL) the left
/// zone is the outer one and on the right wheels the inner one. A version of AC without tread temperatures (zeros)
/// keeps the core temperature in every zone, as before. `left`: `None` is the middle.
fn tread_zone(p: &AcPhysicsData, left: Option<bool>) -> [f32; 4] {
    std::array::from_fn(|i| {
        let left_wheel = i == 0 || i == 2;
        let source = match left {
            None => &p.tyre_temp_m,
            Some(true) => {
                if left_wheel {
                    &p.tyre_temp_o
                } else {
                    &p.tyre_temp_i
                }
            }
            Some(false) => {
                if left_wheel {
                    &p.tyre_temp_i
                } else {
                    &p.tyre_temp_o
                }
            }
        };
        let tread = source[i];
        if tread > 1.0 {
            tread
        } else {
            p.tyre_core_temperature[i]
        }
    })
}

fn all_finite(values: &[f32]) -> bool {
    values.iter().all(|value| value.is_finite())
}

/// Copies of AC's three pages to [`TelemetryData`], with the static data kept between frames.
#[derive(Debug)]
pub struct AcFrameParser {
    // Cached static data (only read once per session)
    cached_car_name: String,
    cached_track_name: String,
    cached_player_name: String,
    cached_track_config: String,
    cached_num_cars: i32,
    cached_max_rpm: f32,
    cached_max_fuel: f32,
    cached_track_length: f32,
    track_length_retries: i32,
    cached_num_gears: i32,
    static_data_read: bool,
    last_car_coordinates: [f32; 3],
}

impl Default for AcFrameParser {
    fn default() -> Self {
        Self::new()
    }
}

impl AcFrameParser {
    pub fn new() -> Self {
        Self {
            cached_car_name: String::new(),
            cached_track_name: String::new(),
            cached_player_name: String::new(),
            cached_track_config: String::new(),
            cached_num_cars: 0,
            cached_max_rpm: 0.0,
            cached_max_fuel: 0.0,
            cached_track_length: 0.0,
            track_length_retries: 0,
            cached_num_gears: 6,
            static_data_read: false,
            last_car_coordinates: [0.0; 3],
        }
    }

    /// A new connection: the static page is read again, and the track length asked for again.
    pub fn connected(&mut self) {
        self.static_data_read = false;
        self.track_length_retries = 0;
    }

    /// The connection is gone: car and track are forgotten (the rest of the static data stays until it is read
    /// again, as in the C#).
    pub fn disconnected(&mut self) {
        self.static_data_read = false;
        self.cached_car_name.clear();
        self.cached_track_name.clear();
        self.cached_track_config.clear();
    }

    /// `physics`: at least [`offsets::P_END`] bytes (the grip channels of 1.14 are read when the copy holds them);
    /// `graphics`: at least [`offsets::G_END`]; `statics`: at least [`offsets::S_END`].
    pub fn parse(&mut self, physics: &[u8], graphics: &[u8], statics: &[u8]) -> Result<TelemetryData, InvalidFrame> {
        if physics.len() < P_END || graphics.len() < G_END || statics.len() < S_END {
            return Err(InvalidFrame("AC snapshot is shorter than the fields of the shared memory reference"));
        }
        // Loading a saved replay can change the static pages without destroying the named maps.
        if wide_string(statics, S_TRACK, AC_STRING_MAX) != self.cached_track_name
            || wide_string(statics, S_CAR_MODEL, AC_STRING_MAX) != self.cached_car_name
        {
            self.static_data_read = false;
        }
        // Read static data: retry until we get valid data.
        // AC fills static memory AFTER circuit is loaded, so it may be empty on first connect.
        // The track length can come a moment after the name: asked again for about 10 s (some mod tracks have none).
        if !self.static_data_read || self.cached_track_name.is_empty() || self.cached_max_rpm <= 0.0 || self.track_length_wanted() {
            self.read_static_data(statics);
            if !self.cached_track_name.is_empty() && self.cached_max_rpm > 0.0 {
                self.static_data_read = true;
            }
        }
        Ok(self.read_all_data(physics, graphics))
    }

    /// The last condition of the C# `if`, with its count: only reached (and counted) when the others are false.
    fn track_length_wanted(&mut self) -> bool {
        if self.cached_track_length > 0.0 {
            return false;
        }
        let retries = self.track_length_retries;
        self.track_length_retries = retries.saturating_add(1);
        retries < 600
    }

    /// Read static data (car name, track, etc.): only changes on session start.
    /// SPageFileStatic layout with Pack=4 alignment:
    /// - wchar_t[N] = N*2 bytes, NO trailing padding unless next field needs 4-byte align
    /// - Padding rule: if (current_offset % 4 != 0) AND next field is int/float → add 2 bytes
    fn read_static_data(&mut self, a: &[u8]) {
        // smVersion and acVersion (wchar_t[15] each) and numberOfSessions are not used.
        self.cached_num_cars = i32_at(a, S_NUM_CARS);
        self.cached_car_name = wide_string(a, S_CAR_MODEL, AC_STRING_MAX);
        self.cached_track_name = wide_string(a, S_TRACK, AC_STRING_MAX);
        // playerName: read since 11 November 2026: without it the commentator called the driver by his car ("The ACF
        // GT3 - McLaren 720S GT3 EVO 2023 is on the march"); the ACC reader takes the same two fields.
        let first_name = wide_string(a, S_PLAYER_NAME, AC_STRING_MAX);
        let surname = wide_string(a, S_PLAYER_SURNAME, AC_STRING_MAX);
        self.cached_player_name = format!("{first_name} {surname}").trim().to_owned();

        // maxRpm: int in AC docs, but some AC builds may use float.
        // Try int first, if out of range try float interpretation.
        let raw_max_rpm_int = i32_at(a, S_MAX_RPM);
        if raw_max_rpm_int > 0 && raw_max_rpm_int < 20000 {
            self.cached_max_rpm = raw_max_rpm_int as f32;
        } else {
            // Fallback: read same bytes as float (some AC versions/mods)
            let raw_max_rpm_float = f32_at(a, S_MAX_RPM);
            self.cached_max_rpm = if raw_max_rpm_float > 0.0 && raw_max_rpm_float < 20000.0 { raw_max_rpm_float } else { 0.0 };
        }
        self.cached_max_fuel = f32_at(a, S_MAX_FUEL);

        let spline_length = f32_at(a, S_TRACK_SPLINE_LENGTH);
        self.cached_track_length = if spline_length > 100.0 && spline_length < 100_000.0 { spline_length } else { 0.0 };
        self.cached_track_config = wide_string(a, S_TRACK_CONFIGURATION, AC_SHORT_STRING_MAX);

        self.cached_num_gears = 6; // Default, AC doesn't expose this in static struct
    }

    /// Read all AC shared memory regions and map to `TelemetryData`.
    fn read_all_data(&mut self, physics: &[u8], graphics: &[u8]) -> TelemetryData {
        let physics = read_physics(physics);
        let graphics = read_graphics(graphics);
        // Store car coordinates for TelemetryData
        self.last_car_coordinates = graphics.car_coordinates;
        let session = map_ac_session_type(graphics.session);
        let track_display = ac_content_names::track(&self.cached_track_name, &self.cached_track_config).unwrap_or_default();

        TelemetryData {
            sequence_number: (if graphics.status == AC_STATUS_REPLAY { graphics.packet_id } else { physics.packet_id }) as u32,
            replay: Some(ReplayTelemetry {
                active: if graphics.status == AC_STATUS_PAUSE { None } else { Some(graphics.status == AC_STATUS_REPLAY) },
                playback_speed: (graphics.replay_multiplier.is_finite() && (0.0..=64.0).contains(&graphics.replay_multiplier))
                    .then_some(graphics.replay_multiplier),
                focus_world_position: all_finite(&self.last_car_coordinates).then_some(self.last_car_coordinates),
                // AC shared memory does not identify the replay camera car. Its player physics cannot be joined to it.
                vehicle_telemetry_available: false,
                inputs_available: false,
                wheel_telemetry_available: false,
                ..Default::default()
            }),

            // Game state: map AC status to AMS2 enums
            game_state: map_ac_status(graphics.status),
            session_state: session,
            race_state: if matches!(graphics.status, AC_STATUS_LIVE | AC_STATUS_REPLAY) { RaceState::Racing } else { RaceState::NotStarted },

            // Track & car
            track_name: self.cached_track_name.clone(),
            track_variation: self.cached_track_config.clone(),
            car_name: self.cached_car_name.clone(),
            // The names AC shows (ui_car.json, ui_track.json), for what the coaches say; the folder names stay the keys
            car_display_name: ac_content_names::car(&self.cached_car_name).unwrap_or_default(),
            translated_track_name: track_display.clone(),
            translated_track_variation: track_display,
            car_class: String::new(), // AC doesn't provide class in shared memory

            // Position & lap
            position: graphics.position,
            num_participants: self.cached_num_cars,
            current_lap: graphics.completed_laps.wrapping_add(1),
            laps_completed: graphics.completed_laps,
            // Only for a race: what the field holds in practice is not known. A sane number of laps or nothing.
            laps_in_event: if session == SessionState::Race && graphics.number_of_laps > 0 && graphics.number_of_laps < 1000 {
                graphics.number_of_laps as u32
            } else {
                0
            },
            // Metres along the lap, like AMS2 and LMU. The 0..1 position with no track length made Jack's lap charts
            // blocky, left AC out of the distance driven and switched the corner coach off (28 September).
            lap_distance: if self.cached_track_length > 0.0 {
                graphics.normalized_car_position * self.cached_track_length
            } else {
                graphics.normalized_car_position
            },
            // Kunos' world is the mirror image of AMS2's: a lap of Monza (clockwise) turns +360 degrees here and -360
            // in RaceRoom at Zandvoort (also clockwise), measured from the recorded positions on 26 October 2026, as
            // ACC and EVO
            world_mirrored: true,
            track_length: self.cached_track_length,
            current_sector: graphics.current_sector_index,
            lap_invalidated: false, // AC doesn't expose isValidLap in shared memory
            player_name: self.cached_player_name.clone(),

            // Timing
            current_lap_time: graphics.i_current_time as f32 / 1000.0,
            last_lap_time: graphics.i_last_time as f32 / 1000.0,
            best_lap_time: graphics.i_best_time as f32 / 1000.0,
            personal_best_lap_time: graphics.i_best_time as f32 / 1000.0,
            sector1_time: graphics.last_sector_time as f32 / 1000.0,

            // Inputs
            throttle: physics.gas,
            brake: physics.brake,
            steering: physics.steer_angle,
            clutch: 1.0 - physics.clutch, // AC: 0=engaged, 1=disengaged → invert for PitCrew
            handbrake: 0.0,

            // Car state
            speed: physics.speed_kmh / 3.6, // Convert km/h to m/s for consistency
            rpm: physics.rpms as f32,
            max_rpm: self.cached_max_rpm,
            gear: physics.gear.wrapping_sub(1), // AC: 0=R, 1=N, 2+=forward → PitCrew: -1=R, 0=N, 1+=forward
            num_gears: self.cached_num_gears,
            abs_active: physics.abs > 0.0,

            // Fuel: AC fuel is absolute litres, convert to fraction for PitCrew
            fuel_level: if self.cached_max_fuel > 0.0 { physics.fuel / self.cached_max_fuel } else { physics.fuel },
            fuel_capacity: self.cached_max_fuel,
            brake_bias: physics.brake_bias,

            // Tyres (FL, FR, RL, RR)
            tyre_temp: physics.tyre_core_temperature,
            tyre_temp_left: tread_zone(&physics, Some(true)),
            tyre_temp_center: tread_zone(&physics, None),
            tyre_temp_right: tread_zone(&physics, Some(false)),
            tyre_wear: tyre_wear_scale::from_ac_grips(physics.tyre_wear), // AC gives the grip left (100 = new)
            tyre_pressure: physics.wheels_pressure,
            brake_temp: physics.brake_temp,
            brake_damage: [0.0; 4],
            suspension_damage: [0.0; 4], // AC: from damage struct
            suspension_travel: physics.suspension_travel,
            // Grip per wheel (26 October 2026, for Carlo's camber advice later): the GripChannels line in sync.log
            // says what AC fills
            tyre_slip_angle: physics.slip_angle,
            tyre_load: Some(physics.wheel_load),
            tyre_camber: Some(physics.camber_rad.map(|r| r * (180.0 / std::f32::consts::PI))),
            tyre_aligning_torque: physics.aligning_torque,
            ride_height: physics.ride_height,
            tyre_rps: physics.wheel_angular_speed,

            // Motion & physics
            // AMS2 axes: +x left, +y up, +z backwards, in m/s and m/s². AC's localVelocity[2] and accG[2] are
            // positive forward and accG is in G. Measured on the local AC sessions (Vallelunga, Magione, both
            // clockwise): the integral of accG[0]·9.81/v is −360° per lap, so accG[0] is positive to the left;
            // accG[2] follows the change in speed (r = 0.95); localVelocity[2] ≈ +speed. Same as the ACR reader.
            local_velocity: [physics.local_velocity[0], physics.local_velocity[1], -physics.local_velocity[2]],
            // The yaw rate is [1]; which way is positive the balance detector learns per game from normal cornering.
            angular_velocity: if all_finite(&physics.local_angular_velocity) { physics.local_angular_velocity } else { [0.0; 3] },
            steering_force_raw: physics.steering_force_raw,
            local_acceleration: [physics.acc_g[0] * 9.81, physics.acc_g[1] * 9.81, -physics.acc_g[2] * 9.81],
            world_position: self.last_car_coordinates,
            // The way the car travels over the ground, in the world's own axes: the spotter takes its heading from
            // it, and without it knows no left from right (it was never filled here, 11 November 2026).
            world_velocity: if all_finite(&physics.velocity) { physics.velocity } else { [0.0; 3] },
            orientation: [physics.heading, physics.pitch, physics.roll],

            // Temperatures
            ambient_temp: physics.air_temp,
            track_temp: physics.road_temp,

            // Damage
            aero_damage: physics.car_damage[4],
            engine_damage: 0.0, // Not directly available
            crash_state: 0,
            tyres_out: physics.tyres_out,
            // AC's penalty flag is the cut warning (slow down to clear it): the track limits flag. Its white flag is
            // left out: AC does not say whether it means a slow car or the last lap.
            highest_flag: match graphics.flag {
                1 => FlagColour::Blue,
                2 => FlagColour::Yellow,
                3 => FlagColour::Black,
                5 => FlagColour::Chequered,
                6 => FlagColour::BlackAndWhite,
                _ => FlagColour::None,
            },

            // Pit: use Graphics.IsInPit for better detection, PitLimiter as fallback
            pit_mode: if graphics.is_in_pit {
                PitMode::InPit
            } else if physics.pit_limiter_on {
                PitMode::DrivingIntoPits
            } else {
                PitMode::None
            },

            // DRS & ERS (AC supports these)
            drs_state: if physics.drs_enabled { drs_state::ACTIVE } else { 0 },
            ers_deployment_mode: enum_cast::ers_deployment_mode(physics.ers_deployment_mode),

            // Weather
            rain_density: 0.0, // Original AC doesn't have rain
            wind_speed: 0.0,

            // Participants: AC doesn't expose other cars via shared memory
            participants: Vec::new(),

            ..Default::default()
        }
    }
}

// Stale data detection
// ACC and AC Rally use the same map names with different graphics layouts. Never attach this AC parser to them.
const AC_PROCESS_NAMES: [&str; 2] = ["acs", "acs_x86"];
/// ~2 seconds at 20 Hz polling.
const STALE_FRAME_THRESHOLD: i32 = 40;

/// Reads Assetto Corsa from its three shared memory pages.
pub struct AcSharedMemoryReader {
    pages: PageMaps,
    connection: ConnectionState,
    parser: AcFrameParser,
    is_game_running: GameRunningCheck,
    last_packet_id: i32,
    stale_frame_count: i32,
}

impl Default for AcSharedMemoryReader {
    fn default() -> Self {
        Self::new()
    }
}

impl AcSharedMemoryReader {
    pub fn new() -> Self {
        Self::with_source(ACPMF_NAMES, Box::new(Self::is_game_process_running))
    }

    /// For tests: other map names and something else than the process check.
    pub(crate) fn with_source(map_names: [&str; 3], is_game_running: GameRunningCheck) -> Self {
        Self {
            pages: PageMaps::new(map_names),
            connection: ConnectionState::new(),
            parser: AcFrameParser::new(),
            is_game_running,
            last_packet_id: 0,
            stale_frame_count: 0,
        }
    }

    /// Check if the Assetto Corsa game process is running.
    pub fn is_game_process_running() -> bool {
        process_check::any_running(AC_PROCESS_NAMES)
    }

    /// The frame and the physics packet id it was read with.
    fn read_frame(&mut self) -> Result<(TelemetryData, i32), MapError> {
        let physics = self.pages.read_up_to(0, AC_PHYSICS_READ_SIZE)?;
        let graphics = self.pages.read_up_to(1, AC_GRAPHICS_READ_SIZE)?;
        let statics = self.pages.read_up_to(2, AC_STATIC_READ_SIZE)?;
        let data = self.parser.parse(&physics, &graphics, &statics).map_err(|invalid| MapError::Io(invalid.to_string()))?;
        Ok((data, i32_at(&physics, P_PACKET_ID))) // First field is packetId
    }
}

impl TelemetryReader for AcSharedMemoryReader {
    fn game_name(&self) -> &'static str {
        "Assetto Corsa"
    }

    fn is_connected(&self) -> bool {
        self.connection.is_connected()
    }

    fn set_connection_changed(&mut self, handler: Option<ConnectionChanged>) {
        self.connection.set_handler(handler);
    }

    fn try_connect(&mut self) -> bool {
        if self.connection.is_connected() {
            return true;
        }
        if !(self.is_game_running)() {
            return false;
        }
        match self.pages.open() {
            Ok(()) => {
                self.parser.connected();
                self.connection.set(true);
                true
            }
            Err(MapError::NotFound) => false,
            Err(_) => {
                self.disconnect();
                false
            }
        }
    }

    fn disconnect(&mut self) {
        self.pages.close();
        self.last_packet_id = 0;
        self.stale_frame_count = 0;
        self.parser.disconnected();
        self.connection.set(false);
    }

    fn read_telemetry(&mut self) -> Option<TelemetryData> {
        if !self.connection.is_connected() || !self.pages.is_open() {
            if !(self.is_game_running)() {
                return None;
            }
            if !self.try_connect() {
                return None;
            }
            self.last_packet_id = 0;
            self.stale_frame_count = 0;
        }

        let (data, packet_id) = match self.read_frame() {
            Ok(read) => read,
            Err(_) => {
                self.disconnect();
                return None;
            }
        };

        // Stale data detection using packetId from physics
        if packet_id == self.last_packet_id {
            self.stale_frame_count += 1;
            if self.stale_frame_count >= STALE_FRAME_THRESHOLD {
                if !(self.is_game_running)() {
                    // Game process gone + stale data: disconnecting
                    self.disconnect();
                    return None;
                }
                self.stale_frame_count = STALE_FRAME_THRESHOLD / 2;
            }
        } else {
            self.stale_frame_count = 0;
            self.last_packet_id = packet_id;
        }

        Some(data)
    }
}

impl Drop for AcSharedMemoryReader {
    fn drop(&mut self) {
        self.disconnect();
    }
}

#[cfg(test)]
mod tests {
    use super::super::ac_pages::test_page::Page;
    use super::*;
    use crate::models::ErsDeploymentMode;

    fn static_page(track: &str, car: &str) -> Page {
        let mut s = Page::new(648);
        s.wide(S_SM_VERSION, 15, "1.7").wide(S_AC_VERSION, 15, "1.16.4").i32(S_NUM_CARS, 12);
        s.wide(S_CAR_MODEL, 33, car).wide(S_TRACK, 33, track);
        s.wide(S_PLAYER_NAME, 33, "Andre").wide(S_PLAYER_SURNAME, 33, "de Jong").wide(S_PLAYER_NICK, 33, "dre");
        s.i32(S_SECTOR_COUNT, 3).i32(S_MAX_RPM, 8500).f32(S_MAX_FUEL, 60.0);
        s.f32(S_TRACK_SPLINE_LENGTH, 4085.0).wide(S_TRACK_CONFIGURATION, 15, "national");
        s
    }

    fn physics_page() -> Page {
        let mut p = Page::new(712);
        p.i32(P_PACKET_ID, 900).f32(P_GAS, 0.75).f32(P_BRAKE, 0.25).f32(P_FUEL, 30.0).i32(P_GEAR, 4).i32(P_RPMS, 7200);
        p.f32(P_STEER_ANGLE, -0.4).f32(P_SPEED_KMH, 180.0);
        p.f32s(P_VELOCITY, &[30.0, 0.5, 40.0]).f32s(P_ACC_G, &[1.0, 0.1, -0.5]);
        p.f32s(P_WHEEL_LOAD, &[3000.0, 3100.0, 3200.0, 3300.0]).f32s(P_WHEELS_PRESSURE, &[26.0, 26.1, 25.0, 25.1]);
        p.f32s(P_WHEEL_ANGULAR_SPEED, &[150.0, 151.0, 152.0, 153.0]).f32s(P_TYRE_WEAR, &[100.0, 97.0, 94.0, 0.0]);
        p.f32s(P_TYRE_CORE_TEMPERATURE, &[80.0, 81.0, 82.0, 83.0]);
        p.f32s(P_CAMBER_RAD, &[-std::f32::consts::PI / 60.0, 0.0, 0.0, 0.0]);
        p.f32s(P_SUSPENSION_TRAVEL, &[0.01, 0.02, 0.03, 0.04]);
        p.f32(P_DRS, 1.0).f32(P_HEADING, 1.5).f32(P_PITCH, 0.02).f32(P_ROLL, -0.03);
        p.f32s(P_CAR_DAMAGE, &[1.0, 2.0, 3.0, 4.0, 5.0]).i32(P_TYRES_OUT, 2).i32(P_PIT_LIMITER_ON, 0).f32(P_ABS, 0.5);
        p.f32s(P_RIDE_HEIGHT, &[0.068, 0.085]).f32(P_TURBO_BOOST, 0.9).f32(P_AIR_TEMP, 22.0).f32(P_ROAD_TEMP, 31.0);
        p.f32s(P_LOCAL_ANGULAR_VELOCITY, &[0.1, 0.4, -0.1]).i32(P_ERS_POWER_LEVEL, 4);
        p.f32(P_FINAL_FF, -1.25);
        p.f32s(P_BRAKE_TEMP, &[400.0, 410.0, 300.0, 310.0]).f32(P_CLUTCH, 0.25);
        p.f32s(P_TYRE_TEMP_I, &[90.0, 91.0, 92.0, 93.0]).f32s(P_TYRE_TEMP_M, &[85.0, 86.0, 87.0, 88.0]);
        p.f32s(P_TYRE_TEMP_O, &[78.0, 79.0, 0.5, 77.0]);
        p.f32(P_BRAKE_BIAS, 0.62).f32s(P_LOCAL_VELOCITY, &[0.3, 0.0, 50.0]);
        p.f32s(P_ALIGNING_TORQUE, &[10.0, 11.0, 12.0, 13.0]).f32s(P_SLIP_ANGLE, &[0.05, 0.06, 0.02, 0.03]);
        p
    }

    fn graphics_page(status: i32) -> Page {
        let mut g = Page::new(288);
        g.i32(G_PACKET_ID, 77).i32(G_STATUS, status).i32(G_SESSION, AC_SESSION_RACE);
        g.wide(12, 15, "1:02.345");
        g.i32(G_COMPLETED_LAPS, 3).i32(G_POSITION, 5).i32(G_I_CURRENT_TIME, 43500).i32(G_I_LAST_TIME, 95250).i32(G_I_BEST_TIME, 94000);
        g.i32(G_IS_IN_PIT, 0).i32(G_CURRENT_SECTOR_INDEX, 1).i32(G_LAST_SECTOR_TIME, 31000).i32(G_NUMBER_OF_LAPS, 10);
        g.wide(G_TYRE_COMPOUND, 33, "Medium (M)");
        g.f32(G_REPLAY_TIME_MULTIPLIER, 1.0).f32(G_NORMALIZED_CAR_POSITION, 0.5).f32s(G_CAR_COORDINATES, &[100.0, 12.0, -250.0]);
        g.i32(G_FLAG, 2);
        g
    }

    #[test]
    fn the_layout_adds_up_to_the_csharp_offsets() {
        // SPageFilePhysics, field by field as the C# skips and reads them.
        assert_eq!(P_SPEED_KMH + 4, P_VELOCITY);
        assert_eq!(P_VELOCITY + 12, P_ACC_G);
        assert_eq!(P_ACC_G + 12 + 16, P_WHEEL_LOAD); // wheelSlip[4] between
        assert_eq!(P_WHEEL_LOAD + 16, P_WHEELS_PRESSURE);
        assert_eq!(P_WHEELS_PRESSURE + 16, P_WHEEL_ANGULAR_SPEED);
        assert_eq!(P_WHEEL_ANGULAR_SPEED + 16, P_TYRE_WEAR);
        assert_eq!(P_TYRE_WEAR + 16 + 16, P_TYRE_CORE_TEMPERATURE); // tyreDirtyLevel[4] between
        assert_eq!(P_TYRE_CORE_TEMPERATURE + 16, P_CAMBER_RAD);
        assert_eq!(P_CAMBER_RAD + 16, P_SUSPENSION_TRAVEL);
        assert_eq!(P_SUSPENSION_TRAVEL + 16, P_DRS);
        assert_eq!(P_DRS + 4 + 4, P_HEADING); // tc between
        assert_eq!(P_ROLL + 4 + 4, P_CAR_DAMAGE); // cgHeight between
        assert_eq!(P_CAR_DAMAGE + 20, P_TYRES_OUT);
        assert_eq!(P_ABS + 4 + 3 * 4, P_RIDE_HEIGHT); // kersCharge, kersInput, autoShifterOn
        assert_eq!(P_RIDE_HEIGHT + 8, P_TURBO_BOOST);
        assert_eq!(P_TURBO_BOOST + 4 + 2 * 4, P_AIR_TEMP); // ballast, airDensity
        assert_eq!(P_ROAD_TEMP + 4, P_LOCAL_ANGULAR_VELOCITY);
        assert_eq!(P_LOCAL_ANGULAR_VELOCITY + 12 + 4 * 4, P_ERS_POWER_LEVEL); // finalFF, performanceMeter, engineBrake, ersRecoveryLevel
        assert_eq!(P_ERS_POWER_LEVEL + 4 + 5 * 4, P_BRAKE_TEMP); // ersHeatCharging .. drsEnabled
        assert_eq!(P_BRAKE_TEMP + 16, P_CLUTCH);
        assert_eq!(P_CLUTCH + 4, P_TYRE_TEMP_I);
        assert_eq!(P_TYRE_TEMP_O + 16 + 4 + 3 * 48, P_BRAKE_BIAS); // isAIControlled, three contact arrays
        assert_eq!(P_BRAKE_BIAS + 4, P_LOCAL_VELOCITY);
        assert_eq!(P_LOCAL_VELOCITY + 12, P_END);
        assert_eq!(P_END + 3 * 4, P_ALIGNING_TORQUE); // P2PActivations, P2PStatus, currentMaxRpm
        assert_eq!(P_ALIGNING_TORQUE + 4 * 16, P_SLIP_ANGLE); // mz, fx, fy, slipRatio
        assert_eq!((P_END, AC_PHYSICS_READ_SIZE), (580, 672));

        // SPageFileGraphic
        assert_eq!(G_SESSION + 4 + 4 * 30, G_COMPLETED_LAPS);
        assert_eq!(G_I_BEST_TIME + 4 + 2 * 4, G_IS_IN_PIT); // sessionTimeLeft, distanceTraveled
        assert_eq!(G_NUMBER_OF_LAPS + 4, G_TYRE_COMPOUND);
        assert_eq!(G_TYRE_COMPOUND + 66 + 2, G_REPLAY_TIME_MULTIPLIER);
        assert_eq!(G_CAR_COORDINATES + 12 + 4, G_FLAG); // penaltyTime between
        assert_eq!(G_FLAG + 4 + 4 * 4, 288); // idealLineOn, isInPitLane, surfaceGrip, mandatoryPitDone: the whole struct

        // SPageFileStatic
        assert_eq!(S_AC_VERSION + 30 + 4, S_NUM_CARS); // numberOfSessions between
        assert_eq!(S_NUM_CARS + 4, S_CAR_MODEL);
        assert_eq!(S_CAR_MODEL + 66, S_TRACK);
        assert_eq!(S_TRACK + 66, S_PLAYER_NAME);
        assert_eq!(S_PLAYER_NAME + 66, S_PLAYER_SURNAME);
        assert_eq!(S_PLAYER_SURNAME + 66, S_PLAYER_NICK);
        assert_eq!(S_PLAYER_NICK + 66 + 2, S_SECTOR_COUNT);
        assert_eq!(S_SECTOR_COUNT + 3 * 4, S_MAX_RPM); // maxTorque, maxPower
        assert_eq!(S_MAX_RPM + 4, S_MAX_FUEL);
        // suspensionMaxTravel[4], tyreRadius[4], eleven of 1.5, six of 1.7.1
        assert_eq!(S_MAX_FUEL + 4 + 32 + 11 * 4 + 6 * 4, S_TRACK_SPLINE_LENGTH);
        assert_eq!(S_TRACK_SPLINE_LENGTH + 4, S_TRACK_CONFIGURATION);
        // padding, ersMaxJ, isTimedRace, hasExtraLap, carSkin + padding, three ints: the whole struct
        assert_eq!(S_TRACK_CONFIGURATION + 30 + 2 + 3 * 4 + 66 + 2 + 3 * 4, 648);
    }

    #[test]
    fn every_field_lands_where_the_csharp_puts_it() {
        let (p, g, s) = (physics_page(), graphics_page(AC_STATUS_LIVE), static_page("pitcrew_test_ring", "pitcrew_test_gt3"));
        let data = AcFrameParser::new().parse(&p.0, &g.0, &s.0).unwrap();

        assert_eq!(data.sequence_number, 900);
        assert_eq!((data.game_state, data.session_state, data.race_state), (GameState::IngamePlaying, SessionState::Race, RaceState::Racing));
        let replay = data.replay.as_ref().unwrap();
        assert_eq!((replay.active, replay.playback_speed), (Some(false), Some(1.0)));
        assert_eq!(replay.focus_world_position, Some([100.0, 12.0, -250.0]));
        assert!(!replay.vehicle_telemetry_available && !replay.inputs_available && !replay.wheel_telemetry_available);

        assert_eq!((data.track_name.as_str(), data.track_variation.as_str()), ("pitcrew_test_ring", "national"));
        assert_eq!((data.car_name.as_str(), data.car_class.as_str(), data.player_name.as_str()), ("pitcrew_test_gt3", "", "Andre de Jong"));
        assert_eq!((data.position, data.num_participants, data.current_lap, data.laps_completed), (5, 12, 4, 3));
        assert_eq!((data.laps_in_event, data.track_length, data.lap_distance), (10, 4085.0, 2042.5));
        assert!(data.world_mirrored && !data.lap_invalidated);
        assert_eq!(data.current_sector, 1);
        assert_eq!((data.current_lap_time, data.last_lap_time, data.best_lap_time), (43.5, 95.25, 94.0));
        assert_eq!((data.personal_best_lap_time, data.sector1_time), (94.0, 31.0));

        assert_eq!((data.throttle, data.brake, data.steering, data.clutch, data.handbrake), (0.75, 0.25, -0.4, 0.75, 0.0));
        assert_eq!((data.speed, data.rpm, data.max_rpm, data.gear, data.num_gears), (50.0, 7200.0, 8500.0, 3, 6));
        assert!(data.abs_active);
        assert_eq!((data.fuel_level, data.fuel_capacity, data.brake_bias), (0.5, 60.0, 0.62));

        assert_eq!(data.tyre_temp, [80.0, 81.0, 82.0, 83.0]);
        // Left as seen from the car: outer on the left wheels, inner on the right; a zone that is not filled (RL
        // outer 0.5) keeps the core temperature.
        assert_eq!(data.tyre_temp_left, [78.0, 91.0, 82.0, 93.0]);
        assert_eq!(data.tyre_temp_center, [85.0, 86.0, 87.0, 88.0]);
        assert_eq!(data.tyre_temp_right, [90.0, 79.0, 92.0, 77.0]);
        assert_eq!(data.tyre_wear, [0.0, 0.5, 1.0, 0.0]);
        assert_eq!(data.tyre_pressure, [26.0, 26.1, 25.0, 25.1]);
        assert_eq!(data.brake_temp, [400.0, 410.0, 300.0, 310.0]);
        assert_eq!(data.suspension_travel, [0.01, 0.02, 0.03, 0.04]);
        assert_eq!(data.tyre_slip_angle, Some([0.05, 0.06, 0.02, 0.03]));
        assert_eq!(data.tyre_load, Some([3000.0, 3100.0, 3200.0, 3300.0]));
        assert!((data.tyre_camber.unwrap()[0] + 3.0).abs() < 1e-4);
        assert_eq!(data.tyre_aligning_torque, Some([10.0, 11.0, 12.0, 13.0]));
        // Metres to centimetres, front and rear per axle.
        assert_eq!(data.ride_height, [0.068 * 100.0, 0.068 * 100.0, 0.085 * 100.0, 0.085 * 100.0]);
        assert_eq!(data.tyre_rps, [150.0, 151.0, 152.0, 153.0]);

        // AMS2's axes: z backwards.
        assert_eq!(data.local_velocity, [0.3, 0.0, -50.0]);
        assert_eq!(data.angular_velocity, [0.1, 0.4, -0.1]);
        assert_eq!(data.steering_force_raw, -1.25);
        assert!(data.steering_force_output.is_nan());
        assert_eq!(data.local_acceleration, [9.81, 0.1 * 9.81, 0.5 * 9.81]);
        assert_eq!((data.world_position, data.world_velocity), ([100.0, 12.0, -250.0], [30.0, 0.5, 40.0]));
        assert_eq!(data.orientation, [1.5, 0.02, -0.03]);
        assert_eq!((data.ambient_temp, data.track_temp, data.aero_damage, data.tyres_out), (22.0, 31.0, 5.0, 2));
        assert_eq!((data.highest_flag, data.pit_mode), (FlagColour::Yellow, PitMode::None));
        assert_eq!((data.drs_state, data.ers_deployment_mode), (drs_state::ACTIVE, ErsDeploymentMode::Attack));
        assert!(data.participants.is_empty());
        // No game has these ids, so there is no display name.
        assert_eq!((data.car_display_name.as_str(), data.translated_track_name.as_str()), ("", ""));
    }

    #[test]
    fn status_session_flags_and_pit_follow_the_game() {
        let (mut p, s) = (physics_page(), static_page("pitcrew_test_ring", "pitcrew_test_gt3"));
        let mut parser = AcFrameParser::new();

        // A replay: the sequence is the graphics packet, and the replay is known as one.
        let mut g = graphics_page(AC_STATUS_REPLAY);
        g.f32(G_REPLAY_TIME_MULTIPLIER, 100.0).f32(G_CAR_COORDINATES, f32::NAN);
        let replay = parser.parse(&p.0, &g.0, &s.0).unwrap();
        assert_eq!((replay.sequence_number, replay.game_state, replay.race_state), (77, GameState::IngameReplay, RaceState::Racing));
        let evidence = replay.replay.unwrap();
        assert_eq!((evidence.active, evidence.playback_speed, evidence.focus_world_position), (Some(true), None, None));

        // Paused: whether it is a replay is not known.
        let mut g = graphics_page(AC_STATUS_PAUSE);
        g.i32(G_SESSION, 3).i32(G_FLAG, 6).i32(G_IS_IN_PIT, 1);
        let paused = parser.parse(&p.0, &g.0, &s.0).unwrap();
        assert_eq!((paused.game_state, paused.race_state, paused.session_state), (GameState::IngamePaused, RaceState::NotStarted, SessionState::TimeAttack));
        assert_eq!(paused.replay.unwrap().active, None);
        assert_eq!((paused.highest_flag, paused.pit_mode), (FlagColour::BlackAndWhite, PitMode::InPit));
        // Laps in the event only in a race.
        assert_eq!(paused.laps_in_event, 0);

        // The limiter without the pit box: on the way in. The white flag is left out. Drift is practice.
        let mut g = graphics_page(AC_STATUS_OFF);
        g.i32(G_SESSION, 5).i32(G_FLAG, 4);
        p.i32(P_PIT_LIMITER_ON, 1).f32(P_DRS, 0.0).i32(P_GEAR, 0).f32(P_ABS, 0.0);
        let menu = parser.parse(&p.0, &g.0, &s.0).unwrap();
        assert_eq!((menu.game_state, menu.session_state, menu.highest_flag), (GameState::FrontEnd, SessionState::Practice, FlagColour::None));
        assert_eq!((menu.pit_mode, menu.drs_state, menu.gear, menu.abs_active), (PitMode::DrivingIntoPits, 0, -1, false));
        assert_eq!(parser.parse(&p.0, &graphics_page(9).0, &s.0).unwrap().game_state, GameState::Exited);
    }

    #[test]
    fn an_old_physics_page_has_no_grip_channels_and_a_short_copy_is_refused() {
        let (p, g, s) = (physics_page(), graphics_page(AC_STATUS_LIVE), static_page("pitcrew_test_ring", "pitcrew_test_gt3"));
        let mut parser = AcFrameParser::new();
        let old = parser.parse(&p.0[..P_END], &g.0, &s.0).unwrap();
        assert_eq!((old.tyre_slip_angle, old.tyre_aligning_torque), (None, None));
        assert!(old.tyre_load.is_some());
        let between = parser.parse(&p.0[..P_ALIGNING_TORQUE + 16], &g.0, &s.0).unwrap();
        assert_eq!((between.tyre_slip_angle, between.tyre_aligning_torque), (None, Some([10.0, 11.0, 12.0, 13.0])));

        assert!(parser.parse(&p.0[..P_END - 1], &g.0, &s.0).is_err());
        assert!(parser.parse(&p.0, &g.0[..G_END - 1], &s.0).is_err());
        assert!(parser.parse(&p.0, &g.0, &s.0[..S_END - 1]).is_err());
    }

    #[test]
    fn static_data_waits_for_the_game_and_follows_a_new_car_or_track() {
        let (mut p, g) = (physics_page(), graphics_page(AC_STATUS_LIVE));
        let mut parser = AcFrameParser::new();

        // Before the circuit is loaded the static page is empty: fuel stays litres, the lap position a fraction.
        let empty = Page::new(648);
        let early = parser.parse(&p.0, &g.0, &empty.0).unwrap();
        assert_eq!((early.track_name.as_str(), early.max_rpm, early.fuel_level, early.lap_distance), ("", 0.0, 30.0, 0.5));

        // The rev limit as a float (some builds and mods), and no track length yet.
        let mut s = static_page("pitcrew_test_ring", "pitcrew_test_gt3");
        s.f32(S_MAX_RPM, 9000.0).f32(S_TRACK_SPLINE_LENGTH, 0.0);
        let loaded = parser.parse(&p.0, &g.0, &s.0).unwrap();
        assert_eq!((loaded.track_name.as_str(), loaded.max_rpm, loaded.track_length), ("pitcrew_test_ring", 9000.0, 0.0));

        // The length comes a moment after the name: it is still asked for.
        s.f32(S_TRACK_SPLINE_LENGTH, 4085.0);
        assert_eq!(parser.parse(&p.0, &g.0, &s.0).unwrap().track_length, 4085.0);

        // Once read, the static page is left alone: a changed tank is not seen...
        s.f32(S_MAX_FUEL, 100.0);
        assert_eq!(parser.parse(&p.0, &g.0, &s.0).unwrap().fuel_capacity, 60.0);
        // ...until the car or the track changes (a saved replay loaded over the same maps).
        s.wide(S_CAR_MODEL, 33, "pitcrew_other_car");
        let changed = parser.parse(&p.0, &g.0, &s.0).unwrap();
        assert_eq!((changed.car_name.as_str(), changed.fuel_capacity), ("pitcrew_other_car", 100.0));

        // Nonsense for the rev limit (as an int and as a float) is no rev limit, and a length outside 100 m..100 km
        // none either.
        s.i32(S_MAX_RPM, -5).f32(S_TRACK_SPLINE_LENGTH, 250_000.0).wide(S_TRACK, 33, "pitcrew_far");
        let odd = parser.parse(&p.0, &g.0, &s.0).unwrap();
        assert_eq!((odd.max_rpm, odd.track_length), (0.0, 0.0));

        // Numbers that are none do not reach the motion fields.
        p.f32(P_VELOCITY, f32::INFINITY).f32(P_LOCAL_ANGULAR_VELOCITY + 4, f32::NAN);
        let odd = parser.parse(&p.0, &g.0, &s.0).unwrap();
        assert_eq!((odd.world_velocity, odd.angular_velocity), ([0.0; 3], [0.0; 3]));
    }

    #[test]
    fn a_track_without_a_length_is_asked_for_six_hundred_times() {
        let (p, g) = (physics_page(), graphics_page(AC_STATUS_LIVE));
        let mut s = static_page("pitcrew_mod_track", "pitcrew_test_gt3");
        s.f32(S_TRACK_SPLINE_LENGTH, 0.0);
        let mut parser = AcFrameParser::new();
        // The first frame reads because nothing was read yet; the next 600 ask for the length.
        for _ in 0..601 {
            parser.parse(&p.0, &g.0, &s.0).unwrap();
        }
        s.f32(S_TRACK_SPLINE_LENGTH, 4085.0);
        assert_eq!(parser.parse(&p.0, &g.0, &s.0).unwrap().track_length, 0.0);
        // A new connection asks again.
        parser.connected();
        assert_eq!(parser.parse(&p.0, &g.0, &s.0).unwrap().track_length, 4085.0);
    }

    #[test]
    fn without_a_game_there_is_no_frame_and_no_connection() {
        let name = format!("PitCrewRustTest_{}_no_ac", std::process::id());
        let mut reader = AcSharedMemoryReader::with_source([&name, &name, &name], Box::new(|| false));
        assert_eq!(reader.game_name(), "Assetto Corsa");
        assert!(reader.read_telemetry().is_none());
        assert!(!reader.try_connect());
        // The process there but no maps yet.
        let mut reader = AcSharedMemoryReader::with_source([&name, &name, &name], Box::new(|| true));
        assert!(!reader.try_connect());
        assert!(reader.read_telemetry().is_none());
        assert!(!reader.is_connected());
    }

    #[cfg(windows)]
    #[test]
    fn reads_the_three_maps_and_lets_go_when_the_game_is_gone() {
        use crate::shared_memory::shared_memory_map::test_map::TestMap;
        use std::sync::atomic::{AtomicBool, Ordering};
        use std::sync::{Arc, Mutex};

        let made = [TestMap::create("ac_p", 712), TestMap::create("ac_g", 288), TestMap::create("ac_s", 648)];
        made[0].write(0, &physics_page().0);
        made[1].write(0, &graphics_page(AC_STATUS_LIVE).0);
        made[2].write(0, &static_page("pitcrew_test_ring", "pitcrew_test_gt3").0);

        let running = Arc::new(AtomicBool::new(true));
        let heard = Arc::new(Mutex::new(Vec::new()));
        let (is_running, sink) = (running.clone(), heard.clone());
        let mut reader = AcSharedMemoryReader::with_source(
            [&made[0].name, &made[1].name, &made[2].name],
            Box::new(move || is_running.load(Ordering::SeqCst)),
        );
        reader.set_connection_changed(Some(Box::new(move |connected| sink.lock().unwrap().push(connected))));

        let first = reader.read_telemetry().unwrap();
        assert!(reader.is_connected());
        assert_eq!((first.track_name.as_str(), first.speed, first.sequence_number), ("pitcrew_test_ring", 50.0, 900));
        assert!(first.tyre_slip_angle.is_some());

        // A frozen packet id with the game still there (a loading screen): frames keep coming.
        for _ in 0..3 * STALE_FRAME_THRESHOLD {
            assert!(reader.read_telemetry().is_some());
        }
        // The game gone: after at most the threshold of stale frames the reader lets go.
        running.store(false, Ordering::SeqCst);
        let mut frames = 0;
        while reader.read_telemetry().is_some() && frames < 2 * STALE_FRAME_THRESHOLD {
            frames += 1;
        }
        assert!(frames < STALE_FRAME_THRESHOLD, "{frames}");
        assert!(!reader.is_connected());
        assert_eq!(*heard.lock().unwrap(), [true, false]);
        assert!(reader.read_telemetry().is_none());
    }
}
