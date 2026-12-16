//! A frame as text, for the golden files: `testdata/generator/Codec.cs` on the Rust side. The fields the code under
//! test reads, as changes against the frame before (tab-separated key=value; floats as their bits in hex, "~" for
//! null).
//!
//! The engine's generator (`engine/testdata/generator/Codec.cs`) writes three things more, read here too:
//! `world_velocity` and `last_collision_magnitude` after the race generator's fields, and a participant's world
//! position as a thirteenth part, only when it is not 0,0,0 (so the race generator's files read and write as before).

use std::collections::HashMap;

use pitcrew_core::models::{
    CarPosition, ErsDeploymentMode, FlagColour, FlagReason, GameState, ParticipantData, PitSchedule, ReplayTelemetry,
    TelemetryData, TrackLimitTelemetryCodec, YellowFlagState,
};

use super::tape::{f32_of, f64_of, hex};

fn hex64(v: f64) -> String {
    format!("{:016x}", v.to_bits())
}

fn bit(b: bool) -> String {
    if b { "1" } else { "0" }.to_string()
}

fn floats<const N: usize>(text: &str) -> [f32; N] {
    let mut out = [0.0; N];
    for (i, part) in text.split(',').enumerate().take(N) {
        out[i] = f32_of(part);
    }
    out
}

fn join(values: &[f32]) -> String {
    values.iter().map(|v| hex(*v)).collect::<Vec<_>>().join(",")
}

pub fn game_state(n: i64) -> GameState {
    match n {
        1 => GameState::FrontEnd,
        2 => GameState::IngamePlaying,
        3 => GameState::IngamePaused,
        4 => GameState::IngameInMenuTimeTicking,
        5 => GameState::IngameRestarting,
        6 => GameState::IngameReplay,
        7 => GameState::FrontEndReplay,
        _ => GameState::Exited,
    }
}

fn pit_schedule(n: i64) -> PitSchedule {
    match n {
        1 => PitSchedule::PlayerRequested,
        2 => PitSchedule::EngineerRequested,
        3 => PitSchedule::DamageRequested,
        4 => PitSchedule::Mandatory,
        5 => PitSchedule::DriveThrough,
        6 => PitSchedule::StopGo,
        7 => PitSchedule::PitspotOccupied,
        _ => PitSchedule::None,
    }
}

fn flag_colour(n: i64) -> FlagColour {
    match n {
        1 => FlagColour::Green,
        2 => FlagColour::Blue,
        3 => FlagColour::WhiteSlowCar,
        4 => FlagColour::WhiteFinalLap,
        5 => FlagColour::Red,
        6 => FlagColour::Yellow,
        7 => FlagColour::DoubleYellow,
        8 => FlagColour::BlackAndWhite,
        9 => FlagColour::BlackOrangeCircle,
        10 => FlagColour::Black,
        11 => FlagColour::Chequered,
        _ => FlagColour::None,
    }
}

fn flag_reason(n: i64) -> FlagReason {
    match n {
        1 => FlagReason::SoloCrash,
        2 => FlagReason::VehicleCrash,
        3 => FlagReason::VehicleObstruction,
        _ => FlagReason::None,
    }
}

fn yellow_flag_state(n: i64) -> YellowFlagState {
    match n {
        -1 => YellowFlagState::Invalid,
        1 => YellowFlagState::Pending,
        2 => YellowFlagState::PitsClosed,
        3 => YellowFlagState::PitLeadLap,
        4 => YellowFlagState::PitsOpen,
        5 => YellowFlagState::PitsOpen2,
        6 => YellowFlagState::LastLap,
        7 => YellowFlagState::Resume,
        8 => YellowFlagState::RaceHalt,
        _ => YellowFlagState::NoFlag,
    }
}

fn ers_mode(n: i64) -> ErsDeploymentMode {
    match n {
        1 => ErsDeploymentMode::Off,
        2 => ErsDeploymentMode::Build,
        3 => ErsDeploymentMode::Balanced,
        4 => ErsDeploymentMode::Attack,
        5 => ErsDeploymentMode::Qual,
        _ => ErsDeploymentMode::None,
    }
}

use super::testdata_frames::{pit_mode, race_state, session_state};

/// The fields, in the order of `Codec.cs`: how each is written and read.
macro_rules! fields {
    ($( $kind:ident $field:ident ),* $(,)?) => {
        fn plain_values(t: &TelemetryData) -> Vec<(&'static str, String)> {
            vec![ $( (stringify!($field), fields!(@get $kind t.$field)) ),* ]
        }

        fn set_plain(t: &mut TelemetryData, key: &str, v: &str) -> bool {
            match key {
                $( stringify!($field) => { fields!(@set $kind t.$field, v); true } )*
                _ => false,
            }
        }
    };
    (@get text $e:expr) => { $e.clone() };
    (@set text $e:expr, $v:ident) => { $e = $v.to_string() };
    (@get opt_text $e:expr) => { $e.clone().unwrap_or_else(|| "~".to_string()) };
    (@set opt_text $e:expr, $v:ident) => { $e = ($v != "~").then(|| $v.to_string()) };
    (@get real $e:expr) => { hex($e) };
    (@set real $e:expr, $v:ident) => { $e = f32_of($v) };
    (@get whole $e:expr) => { $e.to_string() };
    (@set whole $e:expr, $v:ident) => { $e = $v.parse().expect("a whole number") };
    (@get flag $e:expr) => { bit($e) };
    (@set flag $e:expr, $v:ident) => { $e = $v == "1" };
    (@get opt_flag $e:expr) => { $e.map(bit).unwrap_or_else(|| "~".to_string()) };
    (@set opt_flag $e:expr, $v:ident) => { $e = ($v != "~").then(|| $v == "1") };
    (@get reals $e:expr) => { join(&$e) };
    (@set reals $e:expr, $v:ident) => { $e = floats($v) };
    (@get opt_reals $e:expr) => { $e.map(|a| join(&a)).unwrap_or_else(|| "~".to_string()) };
    (@set opt_reals $e:expr, $v:ident) => { $e = ($v != "~").then(|| floats($v)) };
    (@get game_state $e:expr) => { ($e as i32).to_string() };
    (@set game_state $e:expr, $v:ident) => { $e = game_state($v.parse().expect("a number")) };
    (@get session_state $e:expr) => { ($e as i32).to_string() };
    (@set session_state $e:expr, $v:ident) => { $e = session_state($v.parse().expect("a number")) };
    (@get race_state $e:expr) => { ($e as i32).to_string() };
    (@set race_state $e:expr, $v:ident) => { $e = race_state($v.parse().expect("a number")) };
    (@get pit_mode $e:expr) => { ($e as i32).to_string() };
    (@set pit_mode $e:expr, $v:ident) => { $e = pit_mode($v.parse().expect("a number")) };
    (@get pit_schedule $e:expr) => { ($e as i32).to_string() };
    (@set pit_schedule $e:expr, $v:ident) => { $e = pit_schedule($v.parse().expect("a number")) };
    (@get flag_colour $e:expr) => { ($e as i32).to_string() };
    (@set flag_colour $e:expr, $v:ident) => { $e = flag_colour($v.parse().expect("a number")) };
    (@get flag_reason $e:expr) => { ($e as i32).to_string() };
    (@set flag_reason $e:expr, $v:ident) => { $e = flag_reason($v.parse().expect("a number")) };
    (@get yellow $e:expr) => { ($e as i32).to_string() };
    (@set yellow $e:expr, $v:ident) => { $e = yellow_flag_state($v.parse().expect("a number")) };
    (@get ers $e:expr) => { ($e as i32).to_string() };
    (@set ers $e:expr, $v:ident) => { $e = ers_mode($v.parse().expect("a number")) };
    (@get wholes $e:expr) => { $e.iter().map(|v| v.to_string()).collect::<Vec<_>>().join(",") };
    (@set wholes $e:expr, $v:ident) => {
        for (i, part) in $v.split(',').enumerate().take($e.len()) { $e[i] = part.parse().expect("a number"); }
    };
    (@get texts $e:expr) => { $e.join("|") };
    (@set texts $e:expr, $v:ident) => {
        for (i, part) in $v.split('|').enumerate().take($e.len()) { $e[i] = part.to_string(); }
    };
}

fields! {
    text track_name, text track_variation, text car_name, text car_display_name, text car_class, text player_name,
    opt_text online_lobby_id,
    real track_length, real lap_distance, real current_lap_time, real last_lap_time, real best_lap_time,
    real sector1_time, real sector2_time, real sector3_time,
    real world_fastest_sector1, real world_fastest_sector2, real world_fastest_sector3,
    real split_time_ahead, real split_time_behind, real session_time_remaining,
    real throttle, real brake, real steering, real clutch, real handbrake, real speed, real rpm, real max_rpm,
    real boost_amount, real engine_torque, real turbo_boost_pressure, real brake_bias, real fuel_level,
    real fuel_capacity, real clutch_temp, real clutch_wear, real steering_shaft_torque, real steering_force_raw, real oil_temp,
    real water_temp, real ambient_temp, real track_temp, real aero_damage, real engine_damage,
    real battery_charge, real brake_migration, real rain_density, real snow_density, real wind_speed,
    real session_duration,
    whole position, whole num_participants, whole current_lap, whole laps_completed, whole current_sector,
    whole gear, whole num_gears, whole anti_lock_setting, whole traction_control_setting, whole tyres_out,
    whole electric_motor_state, whole motor_map, whole num_sectors,
    whole version, whole sequence_number, whole car_flags, whole crash_state, whole drs_state,
    whole laps_in_event,
    flag viewing_other_car, flag lap_invalidated, flag abs_active,
    opt_flag lap_validity_known, opt_flag previous_lap_valid,
    game_state game_state, session_state session_state, race_state race_state, pit_mode pit_mode,
    pit_schedule pit_schedule, flag_colour highest_flag, flag_reason flag_reason, yellow yellow_flag_state,
    ers ers_deployment_mode,
    reals tyre_temp, reals tyre_temp_left, reals tyre_temp_center, reals tyre_temp_right, reals tyre_wear,
    reals tyre_pressure, reals brake_temp, reals brake_damage, reals suspension_damage, reals suspension_travel,
    reals ride_height, reals tyre_rps, reals tyre_height_above_ground, reals tyre_tread_temp,
    reals tyre_layer_temp, reals tyre_carcass_temp, reals tyre_rim_temp, reals tyre_internal_air_temp,
    reals wheel_local_position_y,
    reals orientation, reals local_velocity, reals angular_velocity, reals local_acceleration,
    reals world_position, reals wings, wholes terrain, texts tyre_compound,
    opt_reals tyre_slip_angle, opt_reals tyre_load, opt_reals tyre_camber, opt_reals tyre_aligning_torque,
    // the engine's generator (engine/testdata/generator/Codec.cs): after the race generator's fields
    reals world_velocity, real last_collision_magnitude,
}

fn replay_text(r: Option<&ReplayTelemetry>) -> String {
    let Some(r) = r else { return "~".to_string() };
    let none = || "~".to_string();
    [
        r.active.map(bit).unwrap_or_else(none),
        r.position_seconds.map(hex64).unwrap_or_else(none),
        r.playback_speed.map(hex).unwrap_or_else(none),
        r.focus_id.clone(),
        r.timeline_id.clone(),
        r.focus_world_position.map(|w| join(&w)).unwrap_or_else(none),
        r.focus_distance_meters.map(hex64).unwrap_or_else(none),
        bit(r.vehicle_telemetry_available),
        bit(r.inputs_available),
        bit(r.wheel_telemetry_available),
        bit(r.field_available),
        bit(r.weather_available),
        bit(r.race_clock_available),
    ]
    .join(";")
}

fn replay_of(text: &str) -> Option<ReplayTelemetry> {
    if text == "~" {
        return None;
    }
    let p: Vec<&str> = text.split(';').collect();
    let some = |s: &str| s != "~";
    Some(ReplayTelemetry {
        active: some(p[0]).then(|| p[0] == "1"),
        position_seconds: some(p[1]).then(|| f64_of(p[1])),
        playback_speed: some(p[2]).then(|| f32_of(p[2])),
        focus_id: p[3].to_string(),
        timeline_id: p[4].to_string(),
        focus_world_position: some(p[5]).then(|| floats(p[5])),
        focus_distance_meters: some(p[6]).then(|| f64_of(p[6])),
        vehicle_telemetry_available: p[7] == "1",
        inputs_available: p[8] == "1",
        wheel_telemetry_available: p[9] == "1",
        field_available: p[10] == "1",
        weather_available: p[11] == "1",
        race_clock_available: p[12] == "1",
    })
}

fn participant_text(p: &ParticipantData) -> String {
    let mut text = [
        p.vehicle_id.clone(),
        bit(p.is_active),
        p.name.clone(),
        p.car_class.clone(),
        p.race_position.to_string(),
        p.laps_completed.to_string(),
        hex(p.current_lap_distance),
        hex(p.speed),
        (p.race_state as i32).to_string(),
        (p.pit_mode as i32).to_string(),
        hex(p.fastest_lap_time),
        hex(p.last_lap_time),
    ]
    .join("|");
    // the engine's generator: the world position as a thirteenth part, only when it is not 0,0,0
    if p.world_position.iter().any(|v| *v != 0.0) {
        text.push('|');
        text.push_str(&join(&p.world_position));
    }
    text
}

fn participant_of(text: &str) -> ParticipantData {
    let p: Vec<&str> = text.split('|').collect();
    let number = |s: &str| s.parse::<i64>().expect("a number");
    ParticipantData {
        vehicle_id: p[0].to_string(),
        is_active: p[1] == "1",
        name: p[2].to_string(),
        car_class: p[3].to_string(),
        race_position: number(p[4]) as i32,
        laps_completed: number(p[5]) as i32,
        current_lap_distance: f32_of(p[6]),
        speed: f32_of(p[7]),
        race_state: race_state(number(p[8])),
        pit_mode: pit_mode(number(p[9])),
        fastest_lap_time: f32_of(p[10]),
        last_lap_time: f32_of(p[11]),
        world_position: p.get(12).map_or([0.0; 3], |w| floats(w)),
        ..ParticipantData::default()
    }
}

/// Reads frames: each line changes the frame before.
#[derive(Default)]
pub struct Decoder {
    pub frame: TelemetryData,
}

impl Decoder {
    pub fn apply(&mut self, line: &str) -> &TelemetryData {
        self.apply_parts(line.split('\t'))
    }

    pub fn apply_parts<'a>(&mut self, parts: impl Iterator<Item = &'a str>) -> &TelemetryData {
        let t = &mut self.frame;
        for part in parts.filter(|part| !part.is_empty()) {
            let (key, v) = part.split_once('=').expect("key=value");
            if set_plain(t, key, v) {
                continue;
            }
            match key {
                "replay" => t.replay = replay_of(v),
                "track_limits" => {
                    t.track_limits = TrackLimitTelemetryCodec::deserialize((v != "~").then_some(v)).map(Box::new)
                }
                "other_cars" => {
                    t.other_cars = v
                        .split(';')
                        .filter(|car| !car.is_empty())
                        .map(|car| {
                            let c: Vec<&str> = car.split(',').collect();
                            CarPosition {
                                id: c[0].to_string(),
                                x: f32_of(c[1]),
                                y: f32_of(c[2]),
                                z: f32_of(c[3]),
                            }
                        })
                        .collect()
                }
                "participants" => t
                    .participants
                    .resize_with(v.parse().expect("a count"), ParticipantData::default),
                _ => {
                    let i: usize = key
                        .strip_prefix('p')
                        .and_then(|i| i.parse().ok())
                        .unwrap_or_else(|| panic!("frame key {key}"));
                    t.participants[i] = participant_of(v);
                }
            }
        }
        &self.frame
    }
}

/// Writes frames as `Codec.Emit` does.
pub struct Encoder {
    last: HashMap<String, String>,
}

impl Encoder {
    pub fn new() -> Encoder {
        let mut encoder = Encoder {
            last: HashMap::new(),
        };
        encoder.emit(&TelemetryData::default());
        encoder
    }

    pub fn emit(&mut self, t: &TelemetryData) -> String {
        let mut now: Vec<(String, String)> = plain_values(t)
            .into_iter()
            .map(|(key, value)| (key.to_string(), value))
            .collect();
        now.push(("replay".to_string(), replay_text(t.replay.as_ref())));
        now.push((
            "track_limits".to_string(),
            TrackLimitTelemetryCodec::serialize(t.track_limits.as_deref()).unwrap_or_else(|| "~".to_string()),
        ));
        now.push((
            "other_cars".to_string(),
            t.other_cars
                .iter()
                .map(|c| format!("{},{},{},{}", c.id, hex(c.x), hex(c.y), hex(c.z)))
                .collect::<Vec<_>>()
                .join(";"),
        ));
        now.push(("participants".to_string(), t.participants.len().to_string()));
        for (i, p) in t.participants.iter().enumerate() {
            now.push((format!("p{i}"), participant_text(p)));
        }
        let mut out: Vec<String> = Vec::new();
        for (key, value) in now {
            if self.last.get(&key) == Some(&value) {
                continue;
            }
            out.push(format!("{key}={value}"));
            self.last.insert(key, value);
        }
        let count = t.participants.len();
        self.last.retain(|key, _| {
            key.strip_prefix('p')
                .and_then(|i| i.parse::<usize>().ok())
                .is_none_or(|i| i < count)
        });
        out.join("\t")
    }
}
