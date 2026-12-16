//! Port of `SharedMemory/RaceRoom/RaceRoomFrameParser.cs`.
//!
//! RaceRoom API 3.6. Native sizes/offsets come from the official structures ([`layout`](super::layout), generated),
//! never hand-counted bytes.
//!
//! A later minor version is read too when the map describes the same layout (driver array offset and stride, checked
//! below): on 26 October 2026 the game wrote 3.6, not yet in the public headers, with the 3.5 offsets (2008, 328,
//! 43996 bytes), and refusing it on the number alone left RaceRoom without a single frame. 3.6 was published on
//! 27 October: it fills fields 3.5 kept as reserved (the start per driver and for the event) and adds the player's
//! start procedure at the end. A 3.5 game is still read, without those: its reserved bytes would say "group 0,
//! waiting".

use super::layout::{
    aid_settings, brake_temp, car_damage, driver_data, driver_info, drs, flags, player_data, shared,
    tire_temp_information, MAX_DRIVERS,
};
use super::RaceRoomNames;
use crate::models::{
    drs_state, FlagColour, GameState, ParticipantData, PitMode, PitSchedule, PitWindowState, RacePenalty, RaceState,
    ReplayTelemetry, SessionState, StartMode, StartOffence, StartPhase, StartProcedure, TelemetryData,
};
use crate::shared_memory::bytes::{c_string_utf8_lossy, f32_at, f64_at, i32_at};

pub const VERSION_MAJOR: i32 = 3;
pub const VERSION_MINOR: i32 = 6;
pub const OLDEST_MINOR: i32 = 5;
/// The size of the native `Shared` struct: how many bytes of the map the parser reads.
pub const SIZE: usize = shared::SIZE;
/// Where `NumCars` is; the driver array follows it.
pub const DRIVERS_OFFSET: usize = shared::NUM_CARS;
pub const DRIVER_SIZE: usize = driver_data::SIZE;

/// The length of the API's UTF-8 name fields.
const NAME_LENGTH: usize = 64;

/// A snapshot the parser refuses (the C# `InvalidDataException`), with the reason. The reader keeps its connection
/// and gives no frame for this tick.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct InvalidRaceRoomFrame(pub String);

impl std::fmt::Display for InvalidRaceRoomFrame {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for InvalidRaceRoomFrame {}

/// A copy of RaceRoom's shared memory to [`TelemetryData`].
pub struct RaceRoomFrameParser;

impl RaceRoomFrameParser {
    /// `bytes`: at least the first [`SIZE`] bytes of "$R3E". `names`: the game's car and class names, `None` when
    /// they are not loaded (cars then go by their number).
    pub fn parse(bytes: &[u8], names: Option<&RaceRoomNames>) -> Result<TelemetryData, InvalidRaceRoomFrame> {
        if bytes.len() < SIZE {
            return Err(InvalidRaceRoomFrame("RaceRoom snapshot is shorter than the verified API 3.6 layout.".to_owned()));
        }
        let i = |offset: usize| i32_at(bytes, offset);
        let f = |offset: usize| f32_at(bytes, offset);
        let text = |offset: usize| c_string_utf8_lossy(bytes, offset, NAME_LENGTH).trim().to_owned();

        let (major, minor) = (i(shared::VERSION_MAJOR), i(shared::VERSION_MINOR));
        if major != VERSION_MAJOR || minor < OLDEST_MINOR {
            return Err(InvalidRaceRoomFrame(format!(
                "RaceRoom shared-memory API {major}.{minor} differs from verified versions 3.5 and 3.6."
            )));
        }
        let (offset, stride) = (i(shared::ALL_DRIVERS_OFFSET), i(shared::DRIVER_DATA_SIZE));
        if offset != DRIVERS_OFFSET as i32 || stride != DRIVER_SIZE as i32 {
            return Err(InvalidRaceRoomFrame(format!(
                "RaceRoom {major}.{minor} driver offset/size {offset}/{stride} do not match the verified {DRIVERS_OFFSET}/{DRIVER_SIZE}."
            )));
        }
        let count = i(DRIVERS_OFFSET);
        if !(0..=MAX_DRIVERS as i32).contains(&count) {
            return Err(InvalidRaceRoomFrame("RaceRoom vehicle count outside the verified driver array.".to_owned()));
        }
        let count = count as usize;
        let no_names = RaceRoomNames::none();
        let names = names.unwrap_or(&no_names);

        let driver = |index: usize| shared::DRIVER_DATA + index * DRIVER_SIZE;
        let session_type = i(shared::SESSION_TYPE);
        let session_phase = i(shared::SESSION_PHASE);
        let control_type = i(shared::CONTROL_TYPE);
        let game_in_menus = i(shared::GAME_IN_MENUS);
        let game_paused = i(shared::GAME_PAUSED);

        let replay = i(shared::GAME_IN_REPLAY) == 1 || control_type == 3 && game_in_menus != 1 && count > 0;
        let session = match session_type {
            0 => SessionState::Practice,
            1 => SessionState::Qualify,
            2 if session_phase == 3 => SessionState::FormationLap,
            2 => SessionState::Race,
            3 => SessionState::Practice,
            _ => SessionState::Invalid,
        };
        let participants: Vec<ParticipantData> = (0..count)
            .map(driver)
            .filter(|&d| i(d + driver_data::PLACE) > 0 && !text(d + driver_data::DRIVER_INFO + driver_info::NAME).is_empty())
            .map(|d| {
                let info = d + driver_data::DRIVER_INFO;
                let slot_id = i(info + driver_info::SLOT_ID);
                let completed_laps = i(d + driver_data::COMPLETED_LAPS).max(0);
                let track_sector = i(d + driver_data::TRACK_SECTOR);
                ParticipantData {
                    is_active: true,
                    name: text(info + driver_info::NAME),
                    car_name: names.car(i(info + driver_info::MODEL_ID)),
                    car_class: names.class(i(info + driver_info::CLASS_ID)),
                    vehicle_id: if slot_id >= 0 { format!("RR:{slot_id}") } else { String::new() },
                    race_position: i(d + driver_data::PLACE),
                    laps_completed: completed_laps,
                    current_lap: completed_laps.wrapping_add(1),
                    current_lap_distance: known(f(d + driver_data::LAP_DISTANCE)),
                    speed: known(f(d + driver_data::CAR_SPEED)),
                    current_sector: if track_sector >= 0 { track_sector.wrapping_add(1) } else { 0 },
                    race_state: race(i(d + driver_data::FINISH_STATUS), session_phase),
                    pit_mode: if i(d + driver_data::IN_PITLANE) == 1 { PitMode::InPit } else { PitMode::None },
                    world_position: vector_f32(bytes, d + driver_data::POSITION),
                    lap_invalidated: i(d + driver_data::CURRENT_LAP_VALID) == 0,
                    // Sector fields in this API are cumulative; do not invent a lap time by summing them.
                    ..Default::default()
                }
            })
            .collect();
        let mut player_name = text(shared::PLAYER_NAME);
        if player_name.is_empty() {
            player_name = text(shared::VEHICLE_INFO + driver_info::NAME);
        }
        let v36 = minor >= 6;
        let own_slot_id = i(shared::VEHICLE_INFO + driver_info::SLOT_ID);
        let me = (0..count).map(driver).find(|&d| i(d + driver_data::DRIVER_INFO + driver_info::SLOT_ID) == own_slot_id);
        let penalty = me.map_or(-1, |d| i(d + driver_data::PENALTY_TYPE));
        let timed = matches!(i(shared::SESSION_LENGTH_FORMAT), 0 | 2);
        let live_car = !replay && control_type == 0;

        let player = shared::PLAYER;
        let completed_laps = i(shared::COMPLETED_LAPS).max(0);
        let track_sector = i(shared::TRACK_SECTOR);
        let current_lap_valid = i(shared::CURRENT_LAP_VALID);
        let prev_lap_valid = i(shared::PREV_LAP_VALID);
        let steer_input_raw = f(shared::STEER_INPUT_RAW);
        let (fuel_left, fuel_capacity) = (f(shared::FUEL_LEFT), f(shared::FUEL_CAPACITY));
        let brake_bias = f(shared::BRAKE_BIAS);
        let tyre_load = wheels(bytes, shared::TIRE_LOAD);
        let tyre_window = shared::TIRE_TEMP;
        let brake_window = shared::BRAKE_TEMP;
        let closest_yellow = f(shared::FLAGS + flags::CLOSEST_YELLOW_DISTANCE_INTO_TRACK);
        let pit_window_status = i(shared::PIT_WINDOW_STATUS);
        let (pit_window_start, pit_window_end) = (i(shared::PIT_WINDOW_START), i(shared::PIT_WINDOW_END));
        let max_incident_points = i(shared::MAX_INCIDENT_POINTS);
        let rear_compound = compound(i(shared::TIRE_TYPE_REAR), i(shared::TIRE_SUBTYPE_REAR));
        let steering_force_percentage = f64_at(bytes, player + player_data::STEERING_FORCE_PERCENTAGE);
        let rps_to_rpm = 60.0_f32 / (2.0 * std::f32::consts::PI);

        let data = TelemetryData {
            version: ((VERSION_MAJOR << 16) | minor) as u32,
            sequence_number: i(player + player_data::GAME_SIMULATION_TICKS).max(0) as u32,
            game_state: if replay {
                if game_paused == 1 {
                    GameState::IngamePaused
                } else {
                    GameState::IngameReplay
                }
            } else if game_in_menus == 1 || count == 0 {
                GameState::FrontEnd
            } else if game_paused == 1 {
                GameState::IngamePaused
            } else {
                GameState::IngamePlaying
            },
            session_state: session,
            race_state: race(i(shared::FINISH_STATUS), session_phase),
            viewing_other_car: control_type != 0,
            track_name: text(shared::TRACK_NAME),
            track_variation: text(shared::LAYOUT_NAME),
            track_length: known(f(shared::LAYOUT_LENGTH)),
            // No car name in the API, only the model id; without a name no session is recorded (RaceRoomNames).
            player_name,
            car_name: names.car(i(shared::VEHICLE_INFO + driver_info::MODEL_ID)),
            car_class: names.class(i(shared::VEHICLE_INFO + driver_info::CLASS_ID)),
            position: i(shared::POSITION).max(0),
            num_participants: participants.len() as i32,
            laps_completed: completed_laps,
            current_lap: completed_laps.wrapping_add(1),
            lap_distance: known(f(shared::LAP_DISTANCE)),
            current_sector: if track_sector >= 0 { track_sector.wrapping_add(1) } else { 0 },
            lap_invalidated: current_lap_valid == 0,
            lap_validity_known: Some(current_lap_valid >= 0),
            previous_lap_valid: (prev_lap_valid >= 0).then_some(prev_lap_valid == 1),
            current_lap_time: time(f(shared::LAP_TIME_CURRENT_SELF)),
            last_lap_time: time(f(shared::LAP_TIME_PREVIOUS_SELF)),
            best_lap_time: time(f(shared::LAP_TIME_BEST_SELF)),
            personal_best_lap_time: time(f(shared::LAP_TIME_BEST_SELF)),
            world_best_lap_time: time(f(shared::LAP_TIME_BEST_LEADER)),
            num_sectors: 3,
            split_time_ahead: time(f(shared::TIME_DELTA_FRONT)),
            split_time_behind: time(f(shared::TIME_DELTA_BEHIND)),
            laps_in_event: i(shared::NUMBER_OF_LAPS).max(0) as u32,
            session_duration: known(f(shared::SESSION_TIME_DURATION)),
            session_time_remaining: known(f(shared::SESSION_TIME_REMAINING)),
            speed: known(f(shared::CAR_SPEED)),
            rpm: known(f(shared::ENGINE_RPS)) * rps_to_rpm,
            max_rpm: known(f(shared::MAX_ENGINE_RPS)) * rps_to_rpm,
            gear: i(shared::GEAR).max(-1),
            num_gears: i(shared::NUM_GEARS).max(0),
            world_position: vector_f32(bytes, shared::CAR_CG_LOCATION),
            // Pitch, yaw, roll.
            orientation: vector_f32(bytes, shared::CAR_ORIENTATION),
            local_velocity: vector_f64(bytes, player + player_data::LOCAL_VELOCITY),
            local_acceleration: vector_f64(bytes, player + player_data::LOCAL_ACCELERATION),
            // The spotter's sense of left and right comes from the direction of travel (26 October 2026: no side
            // calls in RaceRoom while the field, the faster cars and the pit calls worked)
            world_velocity: vector_f64(bytes, player + player_data::VELOCITY),
            angular_velocity: vector_f64(bytes, player + player_data::LOCAL_ANGULAR_VELOCITY),
            throttle: input(f(shared::THROTTLE)),
            brake: input(f(shared::BRAKE)),
            clutch: input(f(shared::CLUTCH)),
            steering: if steer_input_raw.is_finite() && (-1.0..=1.0).contains(&steer_input_raw) { steer_input_raw } else { 0.0 },
            fuel_capacity: known(fuel_capacity),
            fuel_level: if fuel_capacity > 0.0 && fuel_left >= 0.0 { (fuel_left / fuel_capacity).clamp(0.0, 1.0) } else { 0.0 },
            oil_temp: known(f(shared::ENGINE_OIL_TEMP)),
            water_temp: known(f(shared::ENGINE_TEMP)),
            oil_pressure: known(f(shared::ENGINE_OIL_PRESSURE)),
            fuel_pressure: known(f(shared::FUEL_PRESSURE)),
            // Both APIs use rearward brake share. Keep the scale used elsewhere by the existing readers.
            brake_bias: if (0.0..=1.0).contains(&brake_bias) { brake_bias } else { 0.0 },
            abs_active: i(shared::AID_SETTINGS + aid_settings::ABS) == 5,
            anti_lock_setting: i(shared::ABS_SETTING).max(0),
            traction_control_setting: i(shared::TRACTION_CONTROL_SETTING).max(0),
            tyre_rps: wheels(bytes, shared::TIRE_RPS),
            tyre_pressure: wheels(bytes, shared::TIRE_PRESSURE),
            // Left, centre and right of each tread as the car sees it (the HUD's zones, Carlo's camber and pressure
            // checks)
            tyre_temp_left: tread(bytes, TREAD_LEFT),
            tyre_temp_center: tread(bytes, TREAD_CENTER),
            tyre_temp_right: tread(bytes, TREAD_RIGHT),
            tyre_temp: tread(bytes, TREAD_CENTER),
            tyre_wear: wheels(bytes, shared::TIRE_WEAR).map(|wear| if wear >= 0.0 { 1.0 - wear.clamp(0.0, 1.0) } else { 0.0 }),
            // Grip per wheel (26 October 2026): load in newtons (-1 = not given) and the camber of the player's car
            // in radians; RaceRoom gives no slip angle
            tyre_load: tyre_load.iter().any(|&load| load > 0.0).then_some(tyre_load),
            tyre_camber: Some(std::array::from_fn(|wheel| degrees(f64_at(bytes, player + player_data::CAMBER + wheel * 8)))),
            brake_temp: std::array::from_fn(|wheel| known(f(shared::BRAKE_TEMP + wheel * brake_temp::SIZE + brake_temp::CURRENT_TEMP))),
            pit_mode: if i(shared::IN_PITLANE) == 1 { PitMode::InPit } else { PitMode::None },
            highest_flag: flag(bytes, shared::FLAGS),
            // What the API gave that no coach used until 28 October 2026: the car's own temperature windows, race
            // control, the pit window, damage, the tyre, DRS and the force feedback
            tyre_temp_window: window(
                f(tyre_window + tire_temp_information::COLD_TEMP),
                f(tyre_window + tire_temp_information::OPTIMAL_TEMP),
                f(tyre_window + tire_temp_information::HOT_TEMP),
            ),
            brake_temp_window: window(
                f(brake_window + brake_temp::COLD_TEMP),
                f(brake_window + brake_temp::OPTIMAL_TEMP),
                f(brake_window + brake_temp::HOT_TEMP),
            ),
            track_limit_warnings: i(shared::CUT_TRACK_WARNINGS).max(-1),
            incident_points: i(shared::INCIDENT_POINTS).max(-1),
            max_incident_points: if max_incident_points > 0 { max_incident_points } else { -1 },
            yellow_places_gained: i(shared::FLAGS + flags::YELLOW_POSITIONS_GAINED).max(0),
            yellow_caused_by_player: i(shared::FLAGS + flags::YELLOW_CAUSED_IT) == 1,
            yellow_at_lap_distance: if closest_yellow.is_finite() && closest_yellow >= 0.0 { closest_yellow } else { -1.0 },
            // The penalty of the player's own car: the shared Penalties block is outdated for drive-through and
            // stop-and-go
            pit_schedule: match penalty {
                0 => PitSchedule::DriveThrough,
                1 => PitSchedule::StopGo,
                _ => PitSchedule::None,
            },
            penalty_reason: match me {
                Some(d) if penalty >= 0 => i(d + driver_data::PENALTY_REASON),
                _ => -1,
            },
            open_penalty: match penalty {
                3 => RacePenalty::Time,
                4 => RacePenalty::SlowDown,
                _ => RacePenalty::None,
            },
            pit_window: match pit_window_status {
                1 => PitWindowState::Closed,
                2 => PitWindowState::Open,
                3 => PitWindowState::Stopping,
                4 => PitWindowState::Done,
                _ => PitWindowState::None,
            },
            pit_window_start: if pit_window_status > 0 && pit_window_start > 0 { pit_window_start } else { -1 },
            pit_window_end: if pit_window_status > 0 && pit_window_end > 0 { pit_window_end } else { -1 },
            pit_window_in_minutes: timed,
            // Carlo's "mandatory stop next lap / this lap" (CarHealth) at the window's last lap, until the stop is
            // made
            enforced_pit_stop_lap: if !timed && matches!(pit_window_status, 1 | 2) && pit_window_end > 0 { pit_window_end } else { 0 },
            // 1 is a whole part, 0 a broken one (the aero "a bit arbitrary" by the header); PitCrew counts damage up
            // from 0
            aero_damage: damage(f(shared::CAR_DAMAGE + car_damage::AERODYNAMICS)),
            engine_damage: damage(f(shared::CAR_DAMAGE + car_damage::ENGINE)),
            gearbox_damage: damage(f(shared::CAR_DAMAGE + car_damage::TRANSMISSION)),
            suspension_damage_overall: damage(f(shared::CAR_DAMAGE + car_damage::SUSPENSION)),
            tyre_compound: match compound(i(shared::TIRE_TYPE_FRONT), i(shared::TIRE_SUBTYPE_FRONT)) {
                Some(front) => {
                    let rear = rear_compound.unwrap_or(front);
                    [front, front, rear, rear].map(str::to_owned)
                }
                None => Default::default(),
            },
            drs_state: (if i(shared::DRS + drs::EQUIPPED) == 1 { drs_state::INSTALLED } else { 0 })
                | (if i(shared::DRS + drs::AVAILABLE) == 1 { drs_state::AVAILABLE_NOW } else { 0 })
                | (if i(shared::DRS + drs::ENGAGED) == 1 { drs_state::ACTIVE } else { 0 }),
            // Since 3.6 the number the in-game FFB graph plots (before: an older measure, not trusted for clipping)
            steering_force_output: if v36 && live_car && steering_force_percentage.is_finite() {
                steering_force_percentage as f32
            } else {
                f32::NAN
            },
            start: (v36 && session_type == 2).then(|| Box::new(start_of(bytes, me, count))),
            // Weather is absent from this API. The zero-valued model defaults are not evidence of a dry track.
            replay: Some(ReplayTelemetry {
                active: Some(replay),
                // The high-detail Player block is explicitly the player's vehicle, while the viewed camera is not
                // given. Its simulation clock is not a documented replay cursor. Use coherent field motion instead.
                field_available: !participants.is_empty(),
                weather_available: false,
                race_clock_available: false,
                vehicle_telemetry_available: live_car,
                inputs_available: live_car,
                wheel_telemetry_available: live_car,
                ..Default::default()
            }),
            participants,
            ..Default::default()
        };
        Ok(data)
    }
}

/// Where the zones of a tread are in `TireTemperature<Single>`.
const TREAD_LEFT: usize = 0;
const TREAD_CENTER: usize = 4;
const TREAD_RIGHT: usize = 8;

/// Cold, optimal and hot (°C) when they are in that order; the HUD's colours for a car the game knows.
fn window(cold: f32, optimal: f32, hot: f32) -> Option<[f32; 3]> {
    (cold.is_finite() && hot.is_finite() && cold > 0.0 && optimal > cold && hot > optimal).then_some([cold, optimal, hot])
}

/// The API's 1 = whole, 0 = broken, -1 = not given, as PitCrew's damage 0..1.
fn damage(health: f32) -> f32 {
    if health.is_finite() && (0.0..=1.0).contains(&health) {
        1.0 - health
    } else {
        0.0
    }
}

/// The tyre by the API's type and subtype, named so TyreCompounds can tell soft from hard.
fn compound(tyre_type: i32, subtype: i32) -> Option<&'static str> {
    match subtype {
        2 => Some("Soft"),
        3 => Some("Medium"),
        4 => Some("Hard"),
        0 => Some("Primary"),
        1 => Some("Alternate"),
        _ => match tyre_type {
            0 => Some("Option"),
            1 => Some("Prime"),
            _ => None,
        },
    }
}

/// The player's race start (3.6); the car to follow by its driver's name. `me`: where the player's own driver entry
/// begins, when it is in the field.
fn start_of(bytes: &[u8], me: Option<usize>, count: usize) -> StartProcedure {
    let i = |offset: usize| i32_at(bytes, offset);
    let follow_slot_id = i(shared::FORMATION_FOLLOW_SLOT_ID);
    let mut follow = None;
    if follow_slot_id >= 0 {
        for index in 0..count {
            let info = shared::DRIVER_DATA + index * DRIVER_SIZE + driver_data::DRIVER_INFO;
            if i(info + driver_info::SLOT_ID) == follow_slot_id {
                follow = Some(c_string_utf8_lossy(bytes, info + driver_info::NAME, NAME_LENGTH).trim().to_owned());
                break;
            }
        }
    }
    let metres = |offset: usize| {
        let value = f32_at(bytes, offset);
        if value.is_finite() && value >= 0.0 {
            value
        } else {
            -1.0
        }
    };
    // -1 where the player is not in the field or the game gives none.
    let own = |field: usize| me.map_or(-1, |d| i(d + field)).max(-1);
    let start_group_count = i(shared::START_GROUP_COUNT);
    StartProcedure {
        mode: match i(shared::START_MODE) {
            0 => StartMode::Standing,
            1 => StartMode::Rolling,
            2 => StartMode::Formation,
            _ => StartMode::Unknown,
        },
        groups: if start_group_count > 0 { start_group_count } else { -1 },
        group: own(driver_data::START_GROUP),
        phase: match me.map(|d| i(d + driver_data::START_PHASE)) {
            Some(0) => StartPhase::Waiting,
            Some(1) => StartPhase::Corridor,
            Some(2) => StartPhase::Green,
            _ => StartPhase::Unknown,
        },
        formation_slot: own(driver_data::FORMATION_SLOT),
        formation_speed: metres(shared::FORMATION_SPEED_LIMIT),
        leader_minimum_speed: metres(shared::FORMATION_PACE_FLOOR),
        corridor_lap_distance: metres(shared::START_CORRIDOR_LAP_DISTANCE),
        keep_right: match i(shared::FORMATION_SIDE) {
            0 => Some(false),
            1 => Some(true),
            _ => None,
        },
        follow: follow.filter(|name| !name.is_empty()),
        pit_lane_wait: metres(shared::PITLANE_START_DELAY_REMAINING),
        offence: match i(shared::START_PENALTY_PENDING) {
            1 => StartOffence::JumpedStart,
            2 => StartOffence::WrongSide,
            _ => StartOffence::None,
        },
    }
}

fn known(value: f32) -> f32 {
    if value.is_finite() && value >= 0.0 {
        value
    } else {
        0.0
    }
}

fn finite(value: f32) -> f32 {
    if value.is_finite() {
        value
    } else {
        0.0
    }
}

fn time(value: f32) -> f32 {
    if value.is_finite() && value >= 0.0 {
        value
    } else {
        -1.0
    }
}

fn input(value: f32) -> f32 {
    if value.is_finite() && (0.0..=1.0).contains(&value) {
        value
    } else {
        0.0
    }
}

/// A `Vector3<Single>` (X, Y, Z) or `Orientation<Single>` (pitch, yaw, roll).
fn vector_f32(bytes: &[u8], offset: usize) -> [f32; 3] {
    std::array::from_fn(|axis| finite(f32_at(bytes, offset + axis * 4)))
}

/// A `Vector3<Double>`.
fn vector_f64(bytes: &[u8], offset: usize) -> [f32; 3] {
    std::array::from_fn(|axis| {
        let value = f64_at(bytes, offset + axis * 8);
        (if value.is_finite() { value } else { 0.0 }) as f32
    })
}

/// One zone of the four treads: `TireData<TireTempInformation>`, front left, front right, rear left, rear right.
fn tread(bytes: &[u8], zone: usize) -> [f32; 4] {
    std::array::from_fn(|wheel| {
        known(f32_at(
            bytes,
            shared::TIRE_TEMP + wheel * tire_temp_information::SIZE + tire_temp_information::CURRENT_TEMP + zone,
        ))
    })
}

/// A `TireData<Single>`: front left, front right, rear left, rear right.
fn wheels(bytes: &[u8], offset: usize) -> [f32; 4] {
    std::array::from_fn(|wheel| finite(f32_at(bytes, offset + wheel * 4)))
}

fn degrees(radians: f64) -> f32 {
    if radians.is_finite() {
        (radians * 180.0 / std::f64::consts::PI) as f32
    } else {
        0.0
    }
}

fn race(finish: i32, phase: i32) -> RaceState {
    match finish {
        1 => RaceState::Finished,
        2..=4 => RaceState::DNF,
        5 => RaceState::Disqualified,
        _ if phase < 5 => RaceState::NotStarted,
        _ => RaceState::Racing,
    }
}

fn flag(bytes: &[u8], at: usize) -> FlagColour {
    let on = |field: usize| i32_at(bytes, at + field) == 1;
    if on(flags::BLACK) {
        FlagColour::Black
    } else if on(flags::YELLOW) {
        FlagColour::Yellow
    } else if on(flags::BLUE) {
        FlagColour::Blue
    } else if on(flags::GREEN) {
        FlagColour::Green
    } else {
        FlagColour::None
    }
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use std::collections::HashMap;

    /// Writes a number at an offset of a frame.
    pub(crate) trait Put {
        fn put(self, frame: &mut [u8], offset: usize);
    }
    impl Put for i32 {
        fn put(self, frame: &mut [u8], offset: usize) {
            frame[offset..offset + 4].copy_from_slice(&self.to_le_bytes());
        }
    }
    impl Put for f32 {
        fn put(self, frame: &mut [u8], offset: usize) {
            frame[offset..offset + 4].copy_from_slice(&self.to_le_bytes());
        }
    }
    impl Put for f64 {
        fn put(self, frame: &mut [u8], offset: usize) {
            frame[offset..offset + 8].copy_from_slice(&self.to_le_bytes());
        }
    }
    impl Put for &str {
        fn put(self, frame: &mut [u8], offset: usize) {
            frame[offset..offset + self.len()].copy_from_slice(self.as_bytes());
        }
    }

    pub(crate) fn put(frame: &mut [u8], offset: usize, value: impl Put) {
        value.put(frame, offset);
    }

    fn driver(index: usize) -> usize {
        shared::DRIVER_DATA + index * DRIVER_SIZE
    }

    /// The frame of tools/native-replay-reader-test: a 3.5 replay of a race at Spa with two cars.
    pub(crate) fn frame() -> Vec<u8> {
        let mut b = vec![0u8; SIZE];
        put(&mut b, shared::VERSION_MAJOR, 3);
        put(&mut b, shared::VERSION_MINOR, 5);
        put(&mut b, shared::ALL_DRIVERS_OFFSET, DRIVERS_OFFSET as i32);
        put(&mut b, shared::DRIVER_DATA_SIZE, DRIVER_SIZE as i32);
        put(&mut b, shared::GAME_IN_REPLAY, 1);
        put(&mut b, shared::NUM_CARS, 2);
        put(&mut b, shared::SESSION_TYPE, 2);
        put(&mut b, shared::SESSION_PHASE, 5);
        put(&mut b, shared::TRACK_NAME, "Spa");
        put(&mut b, shared::LAYOUT_NAME, "Grand Prix");
        put(&mut b, shared::LAYOUT_LENGTH, 7004f32);
        put(&mut b, shared::CONTROL_TYPE, 0);
        for index in 0..2 {
            let d = driver(index);
            let info = d + driver_data::DRIVER_INFO;
            put(&mut b, info + driver_info::NAME, if index == 0 { "Jan de Vries" } else { "André Jansen" });
            put(&mut b, info + driver_info::CLASS_ID, if index == 0 { 100 } else { 200 });
            put(&mut b, info + driver_info::SLOT_ID, index as i32);
            put(&mut b, d + driver_data::PLACE, index as i32 + 1);
            put(&mut b, d + driver_data::COMPLETED_LAPS, 4);
            put(&mut b, d + driver_data::LAP_DISTANCE, 1500f32 - index as f32 * 300.0);
            put(&mut b, d + driver_data::CAR_SPEED, 45f32);
            put(&mut b, d + driver_data::FINISH_STATUS, if index == 0 { 0 } else { 2 });
            put(&mut b, d + driver_data::IN_PITLANE, index as i32);
        }
        b
    }

    /// The same race live on API 3.6, with a rolling start, race control, a pit window, damage and a slow-down.
    fn frame_36() -> Vec<u8> {
        let mut b = frame();
        put(&mut b, shared::VERSION_MINOR, 6);
        put(&mut b, shared::GAME_IN_REPLAY, 0);
        put(&mut b, shared::START_MODE, 1);
        put(&mut b, shared::START_GROUP_COUNT, 2);
        put(&mut b, shared::FORMATION_SPEED_LIMIT, 22.2f32);
        put(&mut b, shared::FORMATION_PACE_FLOOR, -1f32);
        put(&mut b, shared::START_CORRIDOR_LAP_DISTANCE, 6500f32);
        put(&mut b, shared::FORMATION_SIDE, 1);
        put(&mut b, shared::FORMATION_FOLLOW_SLOT_ID, 1);
        put(&mut b, shared::PITLANE_START_DELAY_REMAINING, -1f32);
        put(&mut b, shared::START_PENALTY_PENDING, 1);
        put(&mut b, driver(0) + driver_data::START_GROUP, 1);
        put(&mut b, driver(0) + driver_data::START_PHASE, 1);
        put(&mut b, driver(0) + driver_data::FORMATION_SLOT, 3);
        put(&mut b, driver(0) + driver_data::PENALTY_TYPE, 4);
        put(&mut b, driver(1) + driver_data::PENALTY_TYPE, -1);
        // The front left's window: TireData's first wheel, so the offset of the field in its struct
        put(&mut b, shared::TIRE_TEMP + tire_temp_information::COLD_TEMP, 60f32);
        put(&mut b, shared::TIRE_TEMP + tire_temp_information::OPTIMAL_TEMP, 85f32);
        put(&mut b, shared::TIRE_TEMP + tire_temp_information::HOT_TEMP, 110f32);
        put(&mut b, shared::BRAKE_TEMP + brake_temp::COLD_TEMP, 250f32);
        put(&mut b, shared::BRAKE_TEMP + brake_temp::OPTIMAL_TEMP, 550f32);
        put(&mut b, shared::BRAKE_TEMP + brake_temp::HOT_TEMP, 850f32);
        put(&mut b, shared::CUT_TRACK_WARNINGS, 2);
        put(&mut b, shared::INCIDENT_POINTS, 7);
        put(&mut b, shared::MAX_INCIDENT_POINTS, 20);
        put(&mut b, shared::FLAGS + flags::YELLOW_POSITIONS_GAINED, 1);
        put(&mut b, shared::FLAGS + flags::CLOSEST_YELLOW_DISTANCE_INTO_TRACK, 3000f32);
        put(&mut b, shared::PIT_WINDOW_STATUS, 2);
        put(&mut b, shared::PIT_WINDOW_START, 5);
        put(&mut b, shared::PIT_WINDOW_END, 12);
        put(&mut b, shared::SESSION_LENGTH_FORMAT, 1);
        put(&mut b, shared::CAR_DAMAGE + car_damage::ENGINE, 1f32);
        put(&mut b, shared::CAR_DAMAGE + car_damage::TRANSMISSION, 0.6f32);
        put(&mut b, shared::CAR_DAMAGE + car_damage::AERODYNAMICS, -1f32);
        put(&mut b, shared::CAR_DAMAGE + car_damage::SUSPENSION, 0.75f32);
        put(&mut b, shared::TIRE_TYPE_FRONT, 0);
        put(&mut b, shared::TIRE_SUBTYPE_FRONT, 2);
        put(&mut b, shared::TIRE_TYPE_REAR, 0);
        put(&mut b, shared::TIRE_SUBTYPE_REAR, 2);
        put(&mut b, shared::DRS + drs::EQUIPPED, 1);
        put(&mut b, shared::DRS + drs::AVAILABLE, 1);
        put(&mut b, shared::PLAYER + player_data::STEERING_FORCE_PERCENTAGE, 1.3f64);
        b
    }

    fn parse(bytes: &[u8]) -> TelemetryData {
        RaceRoomFrameParser::parse(bytes, None).unwrap()
    }

    fn rejected(bytes: &[u8]) -> String {
        RaceRoomFrameParser::parse(bytes, None).unwrap_err().0
    }

    #[test]
    fn the_layout_is_the_official_structure() {
        // The three numbers the C# comment gives for the game of 26 October 2026, and the 3.6 additions after them.
        assert_eq!((DRIVERS_OFFSET, DRIVER_SIZE, shared::FORMATION_SPEED_LIMIT), (2008, 328, 43996));
        assert_eq!(SIZE, 44024);
        assert_eq!(shared::DRIVER_DATA, DRIVERS_OFFSET + 4);
        assert_eq!(shared::DRIVER_DATA + MAX_DRIVERS * DRIVER_SIZE, shared::FORMATION_SPEED_LIMIT);
        assert_eq!(shared::START_PENALTY_PENDING + 4, SIZE);
        // A spread of fields, each the sum of what the C# declares before it.
        assert_eq!((shared::GAME_MODE, shared::PLAYER, player_data::SIZE), (16, 40, 560));
        assert_eq!((shared::TRACK_NAME, shared::LAYOUT_NAME, shared::TRACK_ID), (600, 664, 728));
        assert_eq!((shared::SESSION_TYPE, shared::SESSION_PHASE, shared::PIT_WINDOW_STATUS), (780, 796, 836));
        assert_eq!((shared::PIT_MENU_STATE, shared::PIT_STATE, shared::FLAGS, flags::SIZE), (856, 904, 932, 56));
        assert_eq!((shared::POSITION, shared::COMPLETED_LAPS, shared::LAP_TIME_BEST_SELF), (988, 1028, 1068));
        assert_eq!((shared::INCIDENT_POINTS, shared::VEHICLE_INFO, shared::PLAYER_NAME), (1172, 1196, 1324));
        assert_eq!((shared::CONTROL_TYPE, shared::CAR_SPEED, shared::GEAR), (1388, 1392, 1408));
        assert_eq!((shared::FUEL_LEFT, shared::THROTTLE, shared::STEER_INPUT_RAW), (1456, 1500, 1524));
        assert_eq!((shared::AID_SETTINGS, shared::DRS, shared::BRAKE_BIAS), (1536, 1556, 1596));
        assert_eq!((shared::TIRE_RPS, shared::TIRE_TEMP, shared::BRAKE_TEMP), (1632, 1744, 1856));
        assert_eq!((shared::TIRE_LOAD, shared::CAR_DAMAGE, car_damage::SIZE), (1968, 1984, 24));
        assert_eq!((player_data::VELOCITY, player_data::STEERING_FORCE_PERCENTAGE, player_data::CAMBER), (40, 288, 416));
        assert_eq!((driver_info::SLOT_ID, driver_info::SIZE), (92, 128));
        assert_eq!((driver_data::PLACE, driver_data::CAR_SPEED, driver_data::PENALTY_TYPE), (132, 252, 292));
        assert_eq!((driver_data::START_GROUP, driver_data::FORMATION_SLOT), (316, 324));
        assert_eq!((tire_temp_information::SIZE, brake_temp::SIZE), (24, 16));
    }

    #[test]
    fn a_replay_with_its_scoring_field() {
        let rr = parse(&frame());
        // RaceRoom without tyre load (-1/0) gives none, and never a slip angle or force feedback torque
        assert!(rr.tyre_load.is_none() && rr.tyre_slip_angle.is_none() && rr.tyre_aligning_torque.is_none());
        assert!(rr.steering_shaft_torque.is_nan());
        // RaceRoom's explicit replay flag opens a replay with its full scoring field
        assert_eq!(rr.game_state, GameState::IngameReplay);
        let replay = rr.replay.as_ref().unwrap();
        assert!(replay.active == Some(true) && replay.field_available);
        // Native UTF-8 names and track distance preserve identity
        assert_eq!((rr.track_name.as_str(), rr.track_variation.as_str(), rr.track_length), ("Spa", "Grand Prix", 7004.0));
        assert_eq!((rr.version, rr.session_state, rr.race_state), (0x0003_0005, SessionState::Race, RaceState::Racing));
        // Driver names, ranks, completed laps, distances and speeds remain coherent
        assert_eq!((rr.participants.len(), rr.num_participants), (2, 2));
        let second = &rr.participants[1];
        assert_eq!((second.name.as_str(), second.race_position, second.laps_completed, second.current_lap), ("André Jansen", 2, 4, 5));
        assert_eq!((second.current_lap_distance, second.speed, second.vehicle_id.as_str()), (1200.0, 45.0, "RR:1"));
        assert_eq!((second.car_class.as_str(), second.car_name.as_str()), ("R3E-200", "RaceRoom car 0"));
        // The explicit finish and pit states are preserved
        assert_eq!((second.race_state, second.pit_mode), (RaceState::DNF, PitMode::InPit));
        assert_eq!((rr.participants[0].race_state, rr.participants[0].pit_mode), (RaceState::Racing, PitMode::None));
        // RaceRoom does not claim camera physics, replay cursor, weather or absolute race-clock evidence
        assert!(!replay.vehicle_telemetry_available && !replay.inputs_available && !replay.wheel_telemetry_available);
        assert!(!replay.weather_available && !replay.race_clock_available && replay.position_seconds.is_none());
        // 3.5: no start procedure
        assert!(rr.start.is_none());
    }

    #[test]
    fn replay_live_and_menu_are_told_apart() {
        // A paused replay stays a replay even while replay controls report menus
        let mut b = frame();
        put(&mut b, shared::GAME_PAUSED, 1);
        put(&mut b, shared::GAME_IN_MENUS, 1);
        let rr = parse(&b);
        assert_eq!((rr.game_state, rr.replay.unwrap().active), (GameState::IngamePaused, Some(true)));

        // Replay control cannot be recorded as live driving
        let mut b = frame();
        put(&mut b, shared::GAME_IN_REPLAY, 0);
        put(&mut b, shared::CONTROL_TYPE, 3);
        let rr = parse(&b);
        assert!(rr.replay.unwrap().active == Some(true) && rr.viewing_other_car);
        // Stale replay control cannot hide the real menu after replay closes
        put(&mut b, shared::GAME_IN_MENUS, 1);
        let rr = parse(&b);
        assert_eq!((rr.game_state, rr.replay.unwrap().active), (GameState::FrontEnd, Some(false)));

        // Live player driving remains live
        let mut b = frame();
        put(&mut b, shared::GAME_IN_REPLAY, 0);
        let rr = parse(&b);
        let replay = rr.replay.unwrap();
        assert_eq!((rr.game_state, replay.active), (GameState::IngamePlaying, Some(false)));
        assert!(replay.inputs_available && replay.vehicle_telemetry_available && replay.wheel_telemetry_available);
        assert!(!rr.viewing_other_car);
        put(&mut b, shared::GAME_PAUSED, 1);
        assert_eq!(parse(&b).game_state, GameState::IngamePaused);
        // The real menu leaves replay/live driving
        put(&mut b, shared::GAME_IN_MENUS, 1);
        assert_eq!(parse(&b).game_state, GameState::FrontEnd);
        // No cars: the front end, and a replay control without cars is no replay
        let mut b = frame();
        put(&mut b, shared::GAME_IN_REPLAY, 0);
        put(&mut b, shared::CONTROL_TYPE, 3);
        put(&mut b, shared::NUM_CARS, 0);
        let rr = parse(&b);
        assert_eq!((rr.game_state, rr.replay.unwrap().field_available), (GameState::FrontEnd, false));
    }

    #[test]
    fn versions_and_layouts_that_differ_are_refused() {
        let mut b = frame();
        put(&mut b, shared::VERSION_MAJOR, 2);
        assert_eq!(rejected(&b), "RaceRoom shared-memory API 2.5 differs from verified versions 3.5 and 3.6.");
        // 3.6 (the game on 26 October 2026) with the 3.5 layout is read; so is a later minor with the same layout
        let mut b = frame();
        put(&mut b, shared::VERSION_MINOR, 6);
        assert_eq!(parse(&b).track_name, "Spa");
        put(&mut b, shared::VERSION_MINOR, 7);
        assert_eq!(parse(&b).version, 0x0003_0007);
        // A later version whose layout moved
        put(&mut b, shared::ALL_DRIVERS_OFFSET, DRIVERS_OFFSET as i32 + 8);
        assert_eq!(rejected(&b), "RaceRoom 3.7 driver offset/size 2016/328 do not match the verified 2008/328.");
        let mut b = frame();
        put(&mut b, shared::VERSION_MINOR, 4);
        assert!(rejected(&b).contains("API 3.4"));
        let mut b = frame();
        put(&mut b, shared::DRIVER_DATA_SIZE, DRIVER_SIZE as i32 - 4);
        assert!(rejected(&b).contains("2008/324"));
        for count in [129, -1] {
            let mut b = frame();
            put(&mut b, shared::NUM_CARS, count);
            assert_eq!(rejected(&b), "RaceRoom vehicle count outside the verified driver array.");
        }
        // A short native buffer before any offset is read
        assert_eq!(rejected(&vec![0u8; SIZE - 1]), "RaceRoom snapshot is shorter than the verified API 3.6 layout.");
        // The whole array is inside the layout
        let mut b = frame();
        put(&mut b, shared::NUM_CARS, 128);
        assert_eq!(parse(&b).participants.len(), 2);
    }

    #[test]
    fn numbers_that_are_not_numbers_do_not_reach_the_frame() {
        let mut b = frame();
        put(&mut b, shared::GAME_IN_REPLAY, 0);
        put(&mut b, shared::CAR_SPEED, f32::NAN);
        put(&mut b, shared::ENGINE_RPS, f32::INFINITY);
        put(&mut b, shared::THROTTLE, -1f32);
        put(&mut b, shared::BRAKE, 1.5f32);
        put(&mut b, shared::CLUTCH, 0.25f32);
        put(&mut b, shared::STEER_INPUT_RAW, -1.5f32);
        put(&mut b, shared::LAP_TIME_CURRENT_SELF, -1f32);
        put(&mut b, shared::LAP_TIME_BEST_SELF, 93.5f32);
        put(&mut b, shared::LAP_DISTANCE, -1f32);
        put(&mut b, shared::GEAR, -2);
        put(&mut b, shared::NUM_GEARS, -1);
        put(&mut b, shared::POSITION, -1);
        put(&mut b, shared::COMPLETED_LAPS, -1);
        put(&mut b, shared::TRACK_SECTOR, -1);
        put(&mut b, shared::CURRENT_LAP_VALID, -1);
        put(&mut b, shared::PREV_LAP_VALID, -1);
        put(&mut b, shared::PLAYER + player_data::GAME_SIMULATION_TICKS, -5);
        put(&mut b, shared::PLAYER + player_data::LOCAL_VELOCITY, f64::NAN);
        put(&mut b, shared::BRAKE_BIAS, -1f32);
        put(&mut b, shared::FUEL_LEFT, 30f32);
        put(&mut b, shared::FUEL_CAPACITY, 120f32);
        put(&mut b, shared::TIRE_WEAR, 0.75f32);
        put(&mut b, shared::TIRE_WEAR + 4, -1f32);
        put(&mut b, shared::CUT_TRACK_WARNINGS, -1);
        put(&mut b, shared::INCIDENT_POINTS, -1);
        let rr = parse(&b);
        assert_eq!((rr.speed, rr.rpm, rr.throttle, rr.brake, rr.clutch, rr.steering), (0.0, 0.0, 0.0, 0.0, 0.25, 0.0));
        assert_eq!((rr.current_lap_time, rr.best_lap_time, rr.personal_best_lap_time, rr.lap_distance), (-1.0, 93.5, 93.5, 0.0));
        assert_eq!((rr.gear, rr.num_gears, rr.position, rr.laps_completed, rr.current_lap, rr.current_sector), (-1, 0, 0, 0, 1, 0));
        assert_eq!((rr.lap_invalidated, rr.lap_validity_known, rr.previous_lap_valid), (false, Some(false), None));
        assert_eq!((rr.sequence_number, rr.local_velocity[0], rr.brake_bias, rr.fuel_level, rr.fuel_capacity), (0, 0.0, 0.0, 0.25, 120.0));
        assert_eq!(rr.tyre_wear, [0.25, 0.0, 1.0, 1.0]);
        assert_eq!((rr.track_limit_warnings, rr.incident_points, rr.max_incident_points), (-1, -1, -1));
        assert_eq!((rr.yellow_at_lap_distance, rr.pit_window_start, rr.pit_window_end), (0.0, -1, -1));

        // The lap verdicts when the game gives them
        put(&mut b, shared::CURRENT_LAP_VALID, 0);
        put(&mut b, shared::PREV_LAP_VALID, 1);
        put(&mut b, shared::TRACK_SECTOR, 1);
        put(&mut b, shared::ENGINE_RPS, 100.0 * std::f32::consts::PI);
        put(&mut b, shared::PLAYER + player_data::GAME_SIMULATION_TICKS, 4000);
        let rr = parse(&b);
        assert_eq!((rr.lap_invalidated, rr.lap_validity_known, rr.previous_lap_valid, rr.current_sector), (true, Some(true), Some(true), 2));
        assert!((rr.rpm - 3000.0).abs() < 0.01, "{}", rr.rpm);
        assert_eq!(rr.sequence_number, 4000);
    }

    #[test]
    fn grip_per_wheel_the_direction_of_travel_and_the_treads() {
        // TireLoad in N and the player's camber in degrees
        let mut b = frame();
        let camber = shared::PLAYER + player_data::CAMBER;
        put(&mut b, camber, -0.04f64);
        put(&mut b, camber + 24, -0.02f64);
        for wheel in 0..4 {
            put(&mut b, shared::TIRE_LOAD + wheel * 4, 3000f32 + wheel as f32);
        }
        let rr = parse(&b);
        assert_eq!(rr.tyre_load, Some([3000.0, 3001.0, 3002.0, 3003.0]));
        let degrees = rr.tyre_camber.unwrap();
        assert!((degrees[0] - (-0.04f64 * 180.0 / std::f64::consts::PI) as f32).abs() < 1e-3);
        assert!((degrees[3] - (-0.02f64 * 180.0 / std::f64::consts::PI) as f32).abs() < 1e-3);
        assert_eq!((degrees[1], degrees[2]), (0.0, 0.0));

        // The spotter needs the direction of travel and the HUD the tread zones (26 October 2026: no side calls and
        // no tyre temperatures in RaceRoom)
        let mut b = frame();
        put(&mut b, shared::GAME_IN_REPLAY, 0);
        let velocity = shared::PLAYER + player_data::VELOCITY;
        put(&mut b, velocity, 30.0f64);
        put(&mut b, velocity + 8, 0.5f64);
        put(&mut b, velocity + 16, -40.0f64);
        // Per wheel: Left, Center, Right, then three single values (24 bytes)
        let tread = shared::TIRE_TEMP;
        put(&mut b, tread, 81f32);
        put(&mut b, tread + 4, 84f32);
        put(&mut b, tread + 8, 87f32);
        put(&mut b, tread + 24, 90f32);
        put(&mut b, shared::BRAKE_TEMP + 3 * 16, 412f32);
        put(&mut b, shared::CAR_ORIENTATION, 0.1f32);
        put(&mut b, shared::CAR_ORIENTATION + 4, 0.2f32);
        put(&mut b, shared::CAR_ORIENTATION + 8, 0.3f32);
        let moving = parse(&b);
        assert_eq!(moving.world_velocity, [30.0, 0.5, -40.0]);
        assert_eq!((moving.tyre_temp_left[0], moving.tyre_temp_center[0], moving.tyre_temp_right[0]), (81.0, 84.0, 87.0));
        assert_eq!((moving.tyre_temp_left[1], moving.tyre_temp[0], moving.tyre_temp[1]), (90.0, 84.0, 0.0));
        assert_eq!(moving.brake_temp, [0.0, 0.0, 0.0, 412.0]);
        assert_eq!(moving.orientation, [0.1, 0.2, 0.3]);
    }

    #[test]
    fn api_36_start_race_control_pit_window_and_damage() {
        let mut b = frame_36();
        let r36 = parse(&b);
        // The start: rolling, the group and phase, the car to follow by name, the formation speed and a jumped start
        let start = r36.start.as_deref().unwrap();
        assert_eq!((start.mode, start.groups, start.group, start.phase), (StartMode::Rolling, 2, 1, StartPhase::Corridor));
        assert_eq!((start.formation_slot, start.keep_right, start.follow.as_deref()), (3, Some(true), Some("André Jansen")));
        assert_eq!(start.offence, StartOffence::JumpedStart);
        assert!((start.formation_speed - 22.2).abs() < 1e-4);
        assert_eq!((start.corridor_lap_distance, start.leader_minimum_speed, start.pit_lane_wait), (6500.0, -1.0, -1.0));
        // The car's own tyre and brake windows (cold, optimal, hot)
        assert_eq!((r36.tyre_temp_window, r36.brake_temp_window), (Some([60.0, 85.0, 110.0]), Some([250.0, 550.0, 850.0])));
        // Race control: track-limit warnings, incident points of the maximum, a place to give back, the yellow's
        // place, a slow-down
        assert_eq!((r36.track_limit_warnings, r36.incident_points, r36.max_incident_points), (2, 7, 20));
        assert_eq!((r36.yellow_places_gained, r36.yellow_caused_by_player, r36.yellow_at_lap_distance), (1, false, 3000.0));
        assert_eq!((r36.open_penalty, r36.pit_schedule, r36.penalty_reason), (RacePenalty::SlowDown, PitSchedule::None, 0));
        // The pit window by laps: open from 5 to 12, and lap 12 as the mandatory stop's last lap
        assert_eq!((r36.pit_window, r36.pit_window_start, r36.pit_window_end), (PitWindowState::Open, 5, 12));
        assert_eq!((r36.pit_window_in_minutes, r36.enforced_pit_stop_lap), (false, 12));
        // Damage: 1 = whole becomes 0, the gearbox and the suspension as one number
        assert!((r36.gearbox_damage - 0.4).abs() < 1e-4 && (r36.suspension_damage_overall - 0.25).abs() < 1e-4);
        assert_eq!((r36.aero_damage, r36.engine_damage), (0.0, 0.0));
        // The tyre, DRS and the force feedback output the FFB graph shows
        assert_eq!(r36.tyre_compound, ["Soft", "Soft", "Soft", "Soft"]);
        assert_eq!(r36.drs_state, drs_state::INSTALLED | drs_state::AVAILABLE_NOW);
        assert!((r36.steering_force_output - 1.3).abs() < 1e-4);

        // The player's own yellow, a drive-through as AMS2's pit schedule, a window in minutes is no mandatory lap
        put(&mut b, shared::FLAGS + flags::YELLOW_CAUSED_IT, 1);
        put(&mut b, driver(0) + driver_data::PENALTY_TYPE, 0);
        put(&mut b, driver(0) + driver_data::PENALTY_REASON, 2);
        put(&mut b, shared::SESSION_LENGTH_FORMAT, 0);
        let r36 = parse(&b);
        assert_eq!((r36.yellow_caused_by_player, r36.pit_schedule, r36.open_penalty), (true, PitSchedule::DriveThrough, RacePenalty::None));
        assert_eq!((r36.pit_window_in_minutes, r36.enforced_pit_stop_lap, r36.penalty_reason), (true, 0, 2));

        // 3.5: no start procedure (its bytes were reserved) and no FFB output, the rest as before
        put(&mut b, shared::VERSION_MINOR, 5);
        let r35 = parse(&b);
        assert!(r35.start.is_none() && r35.steering_force_output.is_nan());
        assert_eq!(r35.tyre_temp_window, Some([60.0, 85.0, 110.0]));
    }

    #[test]
    fn the_start_without_a_place_in_the_field_and_the_other_tyres() {
        let mut b = frame_36();
        // The player's slot is not in the driver array: no group, phase or slot, and no penalty of its own.
        put(&mut b, shared::VEHICLE_INFO + driver_info::SLOT_ID, 77);
        put(&mut b, shared::FORMATION_FOLLOW_SLOT_ID, -1);
        put(&mut b, shared::FORMATION_SIDE, -1);
        put(&mut b, shared::START_MODE, -1);
        put(&mut b, shared::START_GROUP_COUNT, -1);
        put(&mut b, shared::START_PENALTY_PENDING, 2);
        put(&mut b, shared::TIRE_SUBTYPE_FRONT, -1);
        put(&mut b, shared::TIRE_TYPE_FRONT, 1);
        put(&mut b, shared::TIRE_SUBTYPE_REAR, -1);
        put(&mut b, shared::TIRE_TYPE_REAR, -1);
        put(&mut b, shared::DRS + drs::ENGAGED, 1);
        put(&mut b, shared::FLAGS + flags::YELLOW, 1);
        put(&mut b, shared::FLAGS + flags::BLUE, 1);
        let rr = parse(&b);
        let start = rr.start.as_deref().unwrap();
        assert_eq!((start.mode, start.groups, start.group, start.phase), (StartMode::Unknown, -1, -1, StartPhase::Unknown));
        assert_eq!((start.formation_slot, start.keep_right, start.follow.as_deref()), (-1, None, None));
        assert_eq!(start.offence, StartOffence::WrongSide);
        assert_eq!((rr.open_penalty, rr.pit_schedule, rr.penalty_reason), (RacePenalty::None, PitSchedule::None, -1));
        assert_eq!(rr.tyre_compound, ["Prime", "Prime", "Prime", "Prime"]);
        assert_eq!(rr.drs_state, drs_state::INSTALLED | drs_state::AVAILABLE_NOW | drs_state::ACTIVE);
        assert_eq!(rr.highest_flag, FlagColour::Yellow);

        // No front tyre known: no compound at all; a formation lap; a qualifying session has no start.
        put(&mut b, shared::TIRE_TYPE_FRONT, -1);
        put(&mut b, shared::SESSION_PHASE, 3);
        put(&mut b, shared::FLAGS + flags::BLACK, 1);
        let rr = parse(&b);
        assert_eq!(rr.tyre_compound, ["", "", "", ""]);
        assert_eq!((rr.session_state, rr.race_state, rr.highest_flag), (SessionState::FormationLap, RaceState::NotStarted, FlagColour::Black));
        put(&mut b, shared::SESSION_TYPE, 1);
        let rr = parse(&b);
        assert!(rr.start.is_none());
        assert_eq!(rr.session_state, SessionState::Qualify);
        put(&mut b, shared::SESSION_TYPE, 3);
        assert_eq!(parse(&b).session_state, SessionState::Practice);
        put(&mut b, shared::SESSION_TYPE, -1);
        assert_eq!(parse(&b).session_state, SessionState::Invalid);
    }

    #[test]
    fn the_car_is_named_from_the_games_own_data_file() {
        // The API has no car name, and without one no session was ever recorded (26 October 2026: RaceRoom found,
        // coaches silent)
        let mut b = frame();
        put(&mut b, shared::GAME_IN_REPLAY, 0);
        put(&mut b, shared::VEHICLE_INFO + driver_info::MODEL_ID, 252);
        put(&mut b, shared::VEHICLE_INFO + driver_info::CLASS_ID, 255);
        let names = RaceRoomNames::new(
            HashMap::from([(252, "Aquila CR1 Sports GT".to_owned())]),
            HashMap::from([(255, "GTR 3".to_owned()), (100, "GT3".to_owned())]),
        );
        let named = RaceRoomFrameParser::parse(&b, Some(&names)).unwrap();
        assert_eq!((named.car_name.as_str(), named.car_class.as_str()), ("Aquila CR1 Sports GT", "GTR 3"));
        assert_eq!(named.participants[0].car_class, "GT3");
        // Without the data file the car still has a name, by its number, so a session can start
        assert_eq!(parse(&b).car_name, "RaceRoom car 252");
        // Without a car (the menus) there is no car name
        put(&mut b, shared::VEHICLE_INFO + driver_info::MODEL_ID, -1);
        assert_eq!(RaceRoomFrameParser::parse(&b, Some(&names)).unwrap().car_name, "");
    }

    #[test]
    fn the_player_name_and_the_field_filter() {
        let mut b = frame();
        put(&mut b, shared::VEHICLE_INFO + driver_info::NAME, "  Jan de Vries ");
        assert_eq!(parse(&b).player_name, "Jan de Vries");
        put(&mut b, shared::PLAYER_NAME, "Jan");
        assert_eq!(parse(&b).player_name, "Jan");
        // A car without a place or without a name is not in the field; a negative slot has no id.
        put(&mut b, shared::NUM_CARS, 4);
        put(&mut b, driver(2) + driver_data::PLACE, 3);
        put(&mut b, driver(3) + driver_data::DRIVER_INFO + driver_info::NAME, "No place");
        put(&mut b, driver(1) + driver_data::DRIVER_INFO + driver_info::SLOT_ID, -1);
        put(&mut b, driver(1) + driver_data::FINISH_STATUS, 5);
        put(&mut b, driver(1) + driver_data::CURRENT_LAP_VALID, 1);
        put(&mut b, driver(1) + driver_data::TRACK_SECTOR, 2);
        put(&mut b, driver(1) + driver_data::POSITION + 4, 12.5f32);
        let rr = parse(&b);
        assert_eq!(rr.participants.len(), 2);
        let second = &rr.participants[1];
        assert_eq!((second.vehicle_id.as_str(), second.race_state, second.lap_invalidated), ("", RaceState::Disqualified, false));
        assert_eq!((second.current_sector, second.world_position), (3, [0.0, 12.5, 0.0]));
        assert!(rr.participants[0].lap_invalidated);
    }
}
