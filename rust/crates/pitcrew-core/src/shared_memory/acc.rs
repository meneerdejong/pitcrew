//! Port of `SharedMemory/AcCompetizioneSharedMemoryReader.cs`.
//!
//! ACC's own graphics layout (Kunos Shared Memory v1.8.12), not the original AC layout after byte 256. Physics refers
//! to the player's car, not the replay camera. An optional existing Broadcasting configuration supplies the field
//! (names, places, laps), the session phase and, in a replay, the replay time. Configuration is read only; no
//! passwords, endpoints or configuration contents are logged.
//!
//! Offsets checked 26 October 2026 against the official v1.8.12 document and two independent readers, after the first
//! ACC race (Zandvoort, 25 cars) recorded lap distance 0 all race, a "sector" of 75545 (the last sector time in ms),
//! fuel 0, "driving into the pits" for every frame and the world position at 0,0,0: from currentSectorIndex on, every
//! graphics field was read 4 bytes too far, and maxFuel 4 bytes too far in the static page. Jack had no corners,
//! Carlo no fuel, Fred no field.
//!
//! [`map`] turns copies of the three pages into [`TelemetryData`] and runs anywhere;
//! [`AcCompetizioneSharedMemoryReader`] copies the pages and joins Broadcasting to them.

use super::ac_pages::{clock_seconds, finite_floats, finite_or_zero as f, int_or_zero as i, wide_string, PageMaps, ACPMF_NAMES};
use super::acc_broadcast::AccBroadcastClient;
use super::{process_check, ConnectionChanged, ConnectionState, GameRunningCheck, TelemetryReader};
use crate::models::{CarPosition, FlagColour, GameState, PitMode, RaceState, ReplayTelemetry, SessionState, TelemetryData};
use regex::Regex;
use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::OnceLock;

pub const ACC_PROCESS_NAMES: [&str; 1] = ["AC2-Win64-Shipping"];
pub const ACC_PHYSICS_BYTES: usize = 800;
pub const ACC_GRAPHICS_BYTES: usize = 1588;
pub const ACC_STATIC_BYTES: usize = 820;

/// The offsets [`map`] reads at, by the names of Kunos' structs.
pub mod offsets {
    // SPageFilePhysics (the AC layout, continued)
    pub const P_GAS: usize = 4;
    pub const P_BRAKE: usize = 8;
    pub const P_FUEL: usize = 12;
    pub const P_GEAR: usize = 16;
    pub const P_RPM: usize = 20;
    pub const P_STEER_ANGLE: usize = 24;
    pub const P_SPEED_KMH: usize = 28;
    pub const P_VELOCITY: usize = 32;
    pub const P_ACC_G: usize = 44;
    pub const P_WHEEL_LOAD: usize = 72;
    pub const P_WHEEL_PRESSURE: usize = 88;
    pub const P_WHEEL_ANGULAR_SPEED: usize = 104;
    pub const P_TYRE_CORE_TEMP: usize = 152;
    pub const P_CAMBER_RAD: usize = 168;
    pub const P_SUSPENSION_TRAVEL: usize = 184;
    /// numberOfTyresOut, after carDamage[5] as in AC's physics page.
    pub const P_TYRES_OUT: usize = 244;
    pub const P_AIR_TEMP: usize = 288;
    pub const P_ROAD_TEMP: usize = 292;
    /// localAngularVel, as in AC's physics page (between roadTemp 292 and finalFF 308).
    pub const P_LOCAL_ANGULAR_VEL: usize = 296;
    pub const P_FINAL_FF: usize = 308;
    pub const P_BRAKE_TEMP: usize = 348;
    pub const P_CLUTCH: usize = 364;
    pub const P_TYRE_TEMP_I: usize = 368;
    pub const P_TYRE_TEMP_M: usize = 384;
    pub const P_TYRE_TEMP_O: usize = 400;
    pub const P_BRAKE_BIAS: usize = 564;
    pub const P_LOCAL_VELOCITY: usize = 568;
    /// mz, the force feedback's main ingredient (the document: not used in ACC).
    pub const P_MZ: usize = 592;
    pub const P_SLIP_ANGLE: usize = 656;
    pub const P_ABS_IN_ACTION: usize = 676;
    pub const P_WATER_TEMP: usize = 712;

    // SPageFileGraphic
    pub const G_PACKET_ID: usize = 0;
    pub const G_STATUS: usize = 4;
    pub const G_SESSION: usize = 8;
    pub const G_COMPLETED_LAPS: usize = 132;
    pub const G_POSITION: usize = 136;
    pub const G_I_CURRENT_TIME: usize = 140;
    pub const G_I_LAST_TIME: usize = 144;
    pub const G_I_BEST_TIME: usize = 148;
    pub const G_SESSION_TIME_LEFT: usize = 152;
    /// isInPit is the pit box, isInPitLane the lane (the reader tells the way in from the way out).
    pub const G_IS_IN_PIT: usize = 160;
    pub const G_CURRENT_SECTOR_INDEX: usize = 164;
    pub const G_NORMALIZED_CAR_POSITION: usize = 248;
    pub const G_ACTIVE_CARS: usize = 252;
    /// carCoordinates[60][3].
    pub const G_CAR_COORDINATES: usize = 256;
    /// carID[60].
    pub const G_CAR_ID: usize = 976;
    pub const G_PLAYER_CAR_ID: usize = 1216;
    pub const G_FLAG: usize = 1224;
    pub const G_IS_IN_PIT_LANE: usize = 1236;
    pub const G_WIND_SPEED: usize = 1248;
    pub const G_IS_VALID_LAP: usize = 1408;
    /// The least of the graphics page [`map`](super::map) takes.
    pub const G_MINIMUM: usize = 1420;
    pub const G_RAIN_INTENSITY: usize = 1560;

    // SPageFileStatic
    pub const S_CAR_MODEL: usize = 68;
    pub const S_TRACK: usize = 134;
    pub const S_PLAYER_NAME: usize = 200;
    pub const S_PLAYER_SURNAME: usize = 266;
    pub const S_SECTOR_COUNT: usize = 400;
    pub const S_MAX_RPM: usize = 412;
    pub const S_MAX_FUEL: usize = 416;
    /// The least of the static page [`map`](super::map) takes.
    pub const S_MINIMUM: usize = 424;
}

use offsets::*;

/// ACC's tread temperatures (tyreTempI/M/O at 368/384/400) where the game fills them, else the core temperature in
/// every zone. The official document says "not shown in ACC" for the three, and the owner sees three zones in colour
/// in the game (26 October 2026): which it is shows in sync.log after a drive (the tyre zones note). With one
/// temperature per tyre the zones are flat, and Carlo then gives no camber or pressure advice from them
/// (StintData.FlatTread), as for AC EVO.
pub fn tread_zones_given(p: &[u8]) -> bool {
    if p.len() < 416 {
        return false;
    }
    let raw = |o: usize| super::bytes::f32_at(p, o);
    let mut varied = false;
    for w in 0..4 {
        let (inner, middle, outer) = (raw(P_TYRE_TEMP_I + w * 4), raw(P_TYRE_TEMP_M + w * 4), raw(P_TYRE_TEMP_O + w * 4));
        let sane = |t: f32| t > 5.0 && t < 200.0;
        if !(sane(inner) && sane(middle) && sane(outer)) {
            return false;
        }
        varied |= (inner - middle).abs() > 0.05 || (outer - middle).abs() > 0.05;
    }
    varied
}

/// One tread zone as AMS2 gives them (left and right as seen from the car, as AC's reader): on the left wheels the
/// left zone is the outer one, on the right wheels the inner one; `None` is the middle.
fn zone(p: &[u8], left: Option<bool>) -> [f32; 4] {
    let given = tread_zones_given(p);
    std::array::from_fn(|w| {
        let left_wheel = w == 0 || w == 2;
        let offset = match left {
            None => P_TYRE_TEMP_M,
            Some(true) => {
                if left_wheel {
                    P_TYRE_TEMP_O
                } else {
                    P_TYRE_TEMP_I
                }
            }
            Some(false) => {
                if left_wheel {
                    P_TYRE_TEMP_I
                } else {
                    P_TYRE_TEMP_O
                }
            }
        };
        f(p, if given { offset + w * 4 } else { P_TYRE_CORE_TEMP + w * 4 })
    })
}

/// Lap length in metres of ACC's tracks, by the name in the static page (lower case, no separators, without a season
/// suffix such as _2019). ACC's own trackSplineLength is "not used in ACC"; Broadcasting gives the length too, but
/// only when it is switched on, and Jack's corner map of a track has to be in the same metres every session.
const TRACK_LENGTHS: [(&str, f32); 25] = [
    ("monza", 5793.0),
    ("zolder", 4011.0),
    ("brandshatch", 3908.0),
    ("silverstone", 5891.0),
    ("paulricard", 5770.0),
    ("misano", 4226.0),
    ("spa", 7004.0),
    ("nurburgring", 5137.0),
    ("barcelona", 4655.0),
    ("hungaroring", 4381.0),
    ("zandvoort", 4259.0),
    ("kyalami", 4522.0),
    ("mountpanorama", 6213.0),
    ("suzuka", 5807.0),
    ("lagunaseca", 3602.0),
    ("imola", 4959.0),
    ("oultonpark", 4307.0),
    ("donington", 4020.0),
    ("snetterton", 4779.0),
    ("cota", 5513.0),
    ("indianapolis", 4167.0),
    ("watkinsglen", 5552.0),
    ("valencia", 4005.0),
    ("redbullring", 4318.0),
    ("nurburgring24h", 25378.0),
];

/// The lap length of an ACC track by its static-page name, 0 when unknown.
pub fn track_length_for(track: &str) -> f32 {
    static SEASON: OnceLock<Regex> = OnceLock::new();
    let season = SEASON.get_or_init(|| Regex::new(r"_(19|20)\d\d$").expect("a valid pattern"));
    let lower = track.trim().to_lowercase();
    let key: String = season.replace(&lower, "").chars().filter(|c| c.is_alphanumeric()).collect();
    TRACK_LENGTHS.iter().find(|(name, _)| *name == key).map_or(0.0, |(_, length)| *length)
}

/// A wchar_t string of the static page, trimmed.
fn w(s: &[u8], o: usize, n: usize) -> String {
    wide_string(s, o, n).trim().to_owned()
}

/// Maps official ACC bytes; unexported replay physics and the unused spline length remain unavailable.
/// `fallback_length`: Broadcasting's track length, used for a track [`track_length_for`] does not know.
/// `None` outside a session (status off, no track) and for pages shorter than what is read.
pub fn map(p: &[u8], g: &[u8], s: &[u8], fallback_length: f32) -> Option<TelemetryData> {
    if p.len() < ACC_PHYSICS_BYTES || g.len() < G_MINIMUM || s.len() < S_MINIMUM {
        return None;
    }
    let status = i(g, G_STATUS);
    let track = w(s, S_TRACK, 33);
    if !(1..=3).contains(&status) || track.is_empty() {
        return None;
    }
    let replay = status == 1;
    // SPageFileGraphic: activeCars 252, carCoordinates[60][3] 256, carID[60] 976, playerCarID 1216
    let count = i(g, G_ACTIVE_CARS).clamp(0, 60);
    let player_id = i(g, G_PLAYER_CAR_ID);
    let mut world = [0.0f32; 3];
    let mut others = Vec::new();
    for row in 0..count as usize {
        let id = i(g, G_CAR_ID + row * 4);
        let pos: [f32; 3] = finite_floats(g, G_CAR_COORDINATES + row * 12);
        if id == player_id {
            world = pos;
        } else {
            others.push(CarPosition { id: format!("ACC:{id}"), x: pos[0], y: pos[1], z: pos[2] });
        }
    }
    let (fuel, capacity) = (f(p, P_FUEL), f(s, S_MAX_FUEL));
    let bias = f(p, P_BRAKE_BIAS);
    let mut length = track_length_for(&track);
    if length <= 0.0 && fallback_length > 0.0 {
        length = fallback_length;
    }
    let spline = f(g, G_NORMALIZED_CAR_POSITION).clamp(0.0, 1.0);
    let tyres_out = i(p, P_TYRES_OUT);
    let laps = i(g, G_COMPLETED_LAPS).max(0);
    Some(TelemetryData {
        sequence_number: i(g, G_PACKET_ID) as u32,
        game_state: match status {
            1 => GameState::IngameReplay,
            3 => GameState::IngamePaused,
            _ => GameState::IngamePlaying,
        },
        session_state: match i(g, G_SESSION) {
            1 | 8 => SessionState::Qualify,
            2 => SessionState::Race,
            3 | 4 | 7 => SessionState::TimeAttack,
            _ => SessionState::Practice,
        },
        race_state: if status == 3 { RaceState::NotStarted } else { RaceState::Racing },
        track_name: track,
        car_name: w(s, S_CAR_MODEL, 33),
        player_name: format!("{} {}", w(s, S_PLAYER_NAME, 33), w(s, S_PLAYER_SURNAME, 33)).trim().to_owned(),
        // ACC declares trackSplineLength unused and numberOfLaps a duplicate of completedLaps, not a race length.
        track_length: length,
        lap_distance: if length > 0.0 { spline * length } else { 0.0 },
        num_participants: count,
        position: i(g, G_POSITION).max(0),
        laps_completed: laps,
        current_lap: laps + 1,
        current_lap_time: i(g, G_I_CURRENT_TIME).max(0) as f32 / 1000.0,
        last_lap_time: i(g, G_I_LAST_TIME).max(0) as f32 / 1000.0,
        best_lap_time: i(g, G_I_BEST_TIME).max(0) as f32 / 1000.0,
        current_sector: i(g, G_CURRENT_SECTOR_INDEX).max(0),
        num_sectors: i(s, S_SECTOR_COUNT).max(0),
        // The verdict while the lap runs. Not lap_validity_known: a reader that sets it must also give the verdict on
        // the lap that just ended (previous_lap_valid), which ACC does not, and every lap of the race was then stored
        // invalid.
        lap_invalidated: i(g, G_IS_VALID_LAP) == 0,
        // The game's own gaps are not passed on: in a 36-minute race at Spa (11 November 2026) "gap ahead" read
        // nothing for two laps and then stood at 0.634 s from lap 3 to the flag, whoever was ahead, and "gap behind"
        // never left zero. The HUD then measures the gaps itself from the field's timing points (FieldGaps), as Fred
        // does.
        split_time_ahead: 0.0,
        split_time_behind: 0.0,
        session_time_remaining: f(g, G_SESSION_TIME_LEFT).max(0.0) / 1000.0,
        speed: f(p, P_SPEED_KMH).max(0.0) / 3.6,
        rpm: i(p, P_RPM).max(0) as f32,
        max_rpm: i(s, S_MAX_RPM).max(0) as f32,
        gear: i(p, P_GEAR) - 1,
        throttle: f(p, P_GAS).clamp(0.0, 1.0),
        brake: f(p, P_BRAKE).clamp(0.0, 1.0),
        steering: f(p, P_STEER_ANGLE).clamp(-1.0, 1.0),
        clutch: 1.0 - f(p, P_CLUTCH).clamp(0.0, 1.0),
        abs_active: i(p, P_ABS_IN_ACTION) != 0,
        brake_bias: if (0.0..=1.0).contains(&bias) { bias * 100.0 } else { 0.0 },
        fuel_capacity: capacity,
        fuel_level: if capacity > 0.0 { (fuel / capacity).clamp(0.0, 1.0) } else { 0.0 },
        tyre_pressure: finite_floats(p, P_WHEEL_PRESSURE),
        tyre_rps: finite_floats(p, P_WHEEL_ANGULAR_SPEED),
        tyre_temp: finite_floats(p, P_TYRE_CORE_TEMP),
        brake_temp: finite_floats(p, P_BRAKE_TEMP),
        tyre_temp_left: zone(p, Some(true)),
        tyre_temp_center: zone(p, None),
        tyre_temp_right: zone(p, Some(false)),
        suspension_travel: finite_floats(p, P_SUSPENSION_TRAVEL),
        ambient_temp: f(p, P_AIR_TEMP),
        track_temp: f(p, P_ROAD_TEMP),
        water_temp: f(p, P_WATER_TEMP),
        // numberOfTyresOut, after carDamage[5] as in AC's physics page: the server's off-track measure for ACC
        tyres_out: if (0..=4).contains(&tyres_out) { tyres_out } else { -1 },
        // Grip per wheel (26 October 2026): slipAngle 656, wheelLoad 72, camberRAD 168. The document calls the last
        // two unused in ACC; the GripChannels line in sync.log says what a drive shows.
        tyre_slip_angle: Some(finite_floats(p, P_SLIP_ANGLE)),
        tyre_load: Some(finite_floats(p, P_WHEEL_LOAD)),
        tyre_camber: Some(finite_floats::<4>(p, P_CAMBER_RAD).map(|r| r * (180.0 / std::f32::consts::PI))),
        tyre_aligning_torque: Some(finite_floats(p, P_MZ)),
        wind_speed: f(g, G_WIND_SPEED).max(0.0),
        rain_density: i(g, G_RAIN_INTENSITY).clamp(0, 5) as f32 / 5.0,
        world_position: world,
        world_velocity: finite_floats(p, P_VELOCITY),
        other_cars: others,
        // Kunos' world is the mirror image of AMS2's, as AC EVO's (measured there 22 October); in ACC the spotter and
        // its glow had left and right the wrong way round (the owner, 26 October)
        world_mirrored: true,
        local_velocity: [f(p, P_LOCAL_VELOCITY), f(p, P_LOCAL_VELOCITY + 4), -f(p, P_LOCAL_VELOCITY + 8)],
        // rad/s, [1] the yaw rate: without it Jack's over- and understeer and Carlo's countersteer count never fired
        // in ACC (10 November 2026).
        angular_velocity: finite_floats(p, P_LOCAL_ANGULAR_VEL),
        steering_force_raw: f(p, P_FINAL_FF),
        local_acceleration: [f(p, P_ACC_G) * 9.81, f(p, P_ACC_G + 4) * 9.81, -f(p, P_ACC_G + 8) * 9.81],
        pit_mode: if i(g, G_IS_IN_PIT) != 0 {
            PitMode::InPit
        } else if i(g, G_IS_IN_PIT_LANE) != 0 {
            PitMode::DrivingIntoPits
        } else {
            PitMode::None
        },
        highest_flag: match i(g, G_FLAG) {
            1 => FlagColour::Blue,
            2 => FlagColour::Yellow,
            3 => FlagColour::Black,
            4 => FlagColour::WhiteSlowCar,
            5 => FlagColour::Chequered,
            6 => FlagColour::BlackAndWhite,
            7 => FlagColour::Green,
            8 => FlagColour::BlackOrangeCircle,
            _ => FlagColour::None,
        },
        viewing_other_car: replay, // no camera identity in shared memory: never match replay physics to it
        replay: Some(ReplayTelemetry {
            active: if status == 3 { None } else { Some(replay) },
            // The player row is useful as an anonymous picture-motion source, but is not proof of camera focus.
            focus_id: String::new(),
            vehicle_telemetry_available: false,
            inputs_available: false,
            wheel_telemetry_available: false,
            ..Default::default()
        }),
        ..Default::default()
    })
}

/// The field's places in the world from shared memory, by car id, instead of Broadcasting's: those come four times a
/// second and flat (height 0), so the spotter's glow jumped in steps and a car on a slope could be "not level" with
/// you. A car shared memory does not list keeps Broadcasting's place, at the player's height.
pub fn place_field(t: &mut TelemetryData) {
    if t.participants.is_empty() {
        return;
    }
    // Two rows with one id: the last one (the C# dictionary refuses them).
    let places: HashMap<&str, &CarPosition> = t.other_cars.iter().map(|car| (car.id.as_str(), car)).collect();
    let height = t.world_position[1];
    for p in &mut t.participants {
        if let Some(car) = places.get(p.vehicle_id.as_str()) {
            p.world_position = [car.x, car.y, car.z];
        } else if p.name == t.player_name {
            p.world_position = t.world_position;
        } else {
            p.world_position[1] = height;
        }
    }
}

/// A float as the C# `ToString("0")` writes it: no decimals, halves away from zero.
fn whole(value: f32) -> String {
    if value.is_infinite() {
        return if value > 0.0 { "∞".to_owned() } else { "-∞".to_owned() };
    }
    format!("{:.0}", value.round())
}

/// Reads Assetto Corsa Competizione from its three shared memory pages, with Broadcasting when it is switched on.
pub struct AcCompetizioneSharedMemoryReader {
    is_game_running: GameRunningCheck,
    broadcast: AccBroadcastClient,
    pages: PageMaps,
    connection: ConnectionState,
    /// In the pit box during this visit to the pit lane: the car is on its way out.
    pit_stop_seen: bool,
    /// The physics page of the last live frame, for a pause.
    live_physics: Option<Vec<u8>>,
    last: Option<TelemetryData>,
    tyre_zones_note: Option<String>,
}

impl Default for AcCompetizioneSharedMemoryReader {
    fn default() -> Self {
        Self::new()
    }
}

impl AcCompetizioneSharedMemoryReader {
    pub fn new() -> Self {
        Self::with_source(ACPMF_NAMES, Box::new(Self::is_game_process_running), None)
    }

    /// Another Broadcasting configuration than the one in Documents.
    pub fn with_broadcast_config(broadcast_config_path: PathBuf) -> Self {
        Self::with_source(ACPMF_NAMES, Box::new(Self::is_game_process_running), Some(broadcast_config_path))
    }

    /// For tests: other map names, something else than the process check, another configuration.
    pub(crate) fn with_source(map_names: [&str; 3], is_game_running: GameRunningCheck, broadcast_config_path: Option<PathBuf>) -> Self {
        Self {
            is_game_running,
            broadcast: AccBroadcastClient::new(broadcast_config_path),
            pages: PageMaps::new(map_names),
            connection: ConnectionState::new(),
            pit_stop_seen: false,
            live_physics: None,
            last: None,
            tyre_zones_note: None,
        }
    }

    pub fn is_game_process_running() -> bool {
        process_check::any_running(ACC_PROCESS_NAMES)
    }

    /// What the game gives for the tyres' tread, once a car is moving with warm tyres; for the log.
    pub fn tyre_zones_note(&self) -> Option<&str> {
        self.tyre_zones_note.as_deref()
    }

    fn note_tyre_zones(&mut self, p: &[u8], t: &TelemetryData) {
        if self.tyre_zones_note.is_some() || t.game_state != GameState::IngamePlaying || t.speed < 15.0 || !(t.tyre_temp[0] > 30.0) {
            return;
        }
        let at = |o: usize| whole(super::bytes::f32_at(p, o));
        let what = if tread_zones_given(p) {
            "inner/middle/outer from the game"
        } else {
            "one temperature per tyre (inner/middle/outer not filled)"
        };
        self.tyre_zones_note = Some(format!(
            "{what}: FL inner {}, middle {}, outer {}, core {}",
            at(P_TYRE_TEMP_I),
            at(P_TYRE_TEMP_M),
            at(P_TYRE_TEMP_O),
            at(P_TYRE_CORE_TEMP)
        ));
    }

    /// ACC says "in the pit lane" and "in the pit box"; the lane after the box is the way out.
    fn track_pit_visit(&mut self, t: &mut TelemetryData) {
        if t.pit_mode == PitMode::InPit {
            self.pit_stop_seen = true;
        } else if t.pit_mode == PitMode::None {
            self.pit_stop_seen = false;
        } else if t.pit_mode == PitMode::DrivingIntoPits && self.pit_stop_seen {
            t.pit_mode = PitMode::DrivingOutOfPits;
        }
    }

    /// The frame of the three pages, `None` when they are not there, cannot be read or hold no session.
    fn read_pages(&mut self) -> Option<TelemetryData> {
        if self.pages.open().is_err() {
            self.pages.close();
            return None;
        }
        let read = (|| {
            let p = self.pages.read_up_to(0, ACC_PHYSICS_BYTES)?;
            let g = self.pages.read_up_to(1, ACC_GRAPHICS_BYTES)?;
            let s = self.pages.read_up_to(2, ACC_STATIC_BYTES)?;
            Ok::<_, super::MapError>((p, g, s))
        })();
        let Ok((mut p, g, s)) = read else {
            self.pages.close();
            return None;
        };
        // Paused, ACC's physics page reads empty: Carlo saw a dry tank and started the race over at every pause
        // (26 October 2026, three times in one race). The car stands where it stood, so its last live physics hold.
        let status = if g.len() >= 8 { i(&g, G_STATUS) } else { 0 };
        if status == 2 {
            self.live_physics = Some(p.clone());
        } else if status == 3 {
            if let Some(live) = &self.live_physics {
                p = live.clone();
            }
        }
        let frame = map(&p, &g, &s, self.broadcast.track_length())?;
        self.note_tyre_zones(&p, &frame);
        Some(frame)
    }

    /// One tick at `now` (seconds on a clock that only runs forward).
    fn read_at(&mut self, now: f64) -> Option<TelemetryData> {
        if !(self.is_game_running)() {
            let mut last = self.last.take();
            self.disconnect();
            if let Some(last) = last.as_mut() {
                last.game_state = GameState::FrontEnd;
                last.replay = Some(ReplayTelemetry { active: Some(false), ..Default::default() });
            }
            return last;
        }
        self.broadcast.poll(now);
        let mut frame = self.read_pages().unwrap_or_default();
        let broadcast = self.broadcast.apply(&mut frame, now);
        if !broadcast && self.broadcast.apply_live(&mut frame, now) {
            place_field(&mut frame);
        }
        self.track_pit_visit(&mut frame);
        let usable = matches!(frame.game_state, GameState::IngamePlaying | GameState::IngameReplay | GameState::IngamePaused)
            && !frame.track_name.is_empty();
        if !usable && !broadcast {
            self.connection.set(false);
            return None;
        }
        self.connection.set(true);
        self.last = Some(frame.clone());
        Some(frame)
    }
}

impl TelemetryReader for AcCompetizioneSharedMemoryReader {
    fn game_name(&self) -> &'static str {
        "Assetto Corsa Competizione"
    }

    fn is_connected(&self) -> bool {
        self.connection.is_connected()
    }

    fn set_connection_changed(&mut self, handler: Option<ConnectionChanged>) {
        self.connection.set_handler(handler);
    }

    fn try_connect(&mut self) -> bool {
        self.read_telemetry().is_some()
    }

    fn disconnect(&mut self) {
        self.pages.close();
        self.broadcast.reset();
        self.last = None;
        self.live_physics = None;
        self.pit_stop_seen = false;
        self.connection.set(false);
    }

    fn read_telemetry(&mut self) -> Option<TelemetryData> {
        self.read_at(clock_seconds())
    }
}

impl Drop for AcCompetizioneSharedMemoryReader {
    fn drop(&mut self) {
        self.disconnect();
    }
}

#[cfg(test)]
mod tests {
    use super::super::ac_pages::test_page::Page;
    use super::super::acc_broadcast::test_packets as packets;
    use super::*;
    use crate::models::ParticipantData;

    fn pages(status: i32) -> (Page, Page, Page) {
        let mut p = Page::new(ACC_PHYSICS_BYTES);
        p.f32(P_GAS, 0.75).f32(P_BRAKE, 1.5).f32(P_FUEL, 60.0).i32(P_GEAR, 5).i32(P_RPM, 7000).f32(P_STEER_ANGLE, -2.0);
        p.f32(P_SPEED_KMH, 180.0).f32s(P_VELOCITY, &[30.0, 0.5, 40.0]).f32s(P_ACC_G, &[1.0, 0.0, -0.5]);
        p.f32s(P_WHEEL_LOAD, &[3000.0, 3100.0, 3200.0, 3300.0]).f32s(P_WHEEL_PRESSURE, &[27.0, 27.1, 26.5, 26.6]);
        p.f32s(P_WHEEL_ANGULAR_SPEED, &[150.0, 151.0, 152.0, 153.0]).f32s(P_TYRE_CORE_TEMP, &[80.0, 81.0, 82.0, 83.0]);
        p.f32s(P_CAMBER_RAD, &[std::f32::consts::PI / 90.0, 0.0, 0.0, 0.0]).f32s(P_SUSPENSION_TRAVEL, &[0.01, 0.02, 0.03, 0.04]);
        p.i32(P_TYRES_OUT, 3).f32(P_AIR_TEMP, 21.0).f32(P_ROAD_TEMP, 30.0).f32s(P_LOCAL_ANGULAR_VEL, &[0.1, 0.4, -0.1]);
        p.f32(P_FINAL_FF, -1.25);
        p.f32s(P_BRAKE_TEMP, &[400.0, 410.0, 300.0, 310.0]).f32(P_CLUTCH, 0.25);
        p.f32s(P_TYRE_TEMP_I, &[90.0, 91.0, 92.0, 93.0]).f32s(P_TYRE_TEMP_M, &[85.0, 86.0, 87.0, 88.0]);
        p.f32s(P_TYRE_TEMP_O, &[78.0, 79.0, 76.0, 77.0]);
        p.f32(P_BRAKE_BIAS, 0.5).f32s(P_LOCAL_VELOCITY, &[0.3, 0.0, 50.0]).f32s(P_MZ, &[10.0, 11.0, 12.0, 13.0]);
        p.f32s(P_SLIP_ANGLE, &[0.05, 0.06, 0.02, 0.03]).i32(P_ABS_IN_ACTION, 1).f32(P_WATER_TEMP, 88.0);

        let mut g = Page::new(ACC_GRAPHICS_BYTES);
        g.i32(G_PACKET_ID, 4711).i32(G_STATUS, status).i32(G_SESSION, 2);
        g.i32(G_COMPLETED_LAPS, 3).i32(G_POSITION, 5).i32(G_I_CURRENT_TIME, 43500).i32(G_I_LAST_TIME, 105250).i32(G_I_BEST_TIME, 104500);
        g.f32(G_SESSION_TIME_LEFT, 600_000.0).i32(G_IS_IN_PIT, 0).i32(G_CURRENT_SECTOR_INDEX, 1).f32(G_NORMALIZED_CAR_POSITION, 0.5);
        g.i32(G_ACTIVE_CARS, 3);
        g.f32s(G_CAR_COORDINATES, &[1.0, 2.0, 3.0, 100.0, 12.0, -250.0, 7.0, 8.0, 9.0]);
        g.i32(G_CAR_ID, 1001).i32(G_CAR_ID + 4, 1002).i32(G_CAR_ID + 8, 1003).i32(G_PLAYER_CAR_ID, 1002);
        g.i32(G_FLAG, 7).i32(G_IS_IN_PIT_LANE, 0).f32(G_WIND_SPEED, 4.0).i32(G_IS_VALID_LAP, 1).i32(G_RAIN_INTENSITY, 2);

        let mut s = Page::new(ACC_STATIC_BYTES);
        s.wide(S_CAR_MODEL, 33, "amr_v8_vantage_gt3").wide(S_TRACK, 33, "Zandvoort_2019");
        s.wide(S_PLAYER_NAME, 33, "Andre").wide(S_PLAYER_SURNAME, 33, "de Jong");
        s.i32(S_SECTOR_COUNT, 3).i32(S_MAX_RPM, 7750).f32(S_MAX_FUEL, 120.0);
        (p, g, s)
    }

    #[test]
    fn the_offsets_are_the_documents() {
        // The AC physics layout, and after it: mz 592 and slipAngle 656 as in AC 1.14.
        assert_eq!((P_LOCAL_VELOCITY + 12 + 12, P_MZ + 4 * 16), (P_MZ, P_SLIP_ANGLE));
        // SPageFileGraphic: 60 rows of three floats, then 60 ids, then the player's id.
        assert_eq!(G_NORMALIZED_CAR_POSITION + 4, G_ACTIVE_CARS);
        assert_eq!(G_ACTIVE_CARS + 4 + 60 * 12, G_CAR_ID);
        assert_eq!(G_CAR_ID + 60 * 4, G_PLAYER_CAR_ID);
        // SPageFileStatic: the AC layout up to maxFuel.
        assert_eq!((S_CAR_MODEL + 66, S_TRACK + 66, S_PLAYER_NAME + 66), (S_TRACK, S_PLAYER_NAME, S_PLAYER_SURNAME));
        assert_eq!(S_MAX_RPM + 4, S_MAX_FUEL);
        assert_eq!((ACC_PHYSICS_BYTES, ACC_GRAPHICS_BYTES, ACC_STATIC_BYTES, G_MINIMUM, S_MINIMUM), (800, 1588, 820, 1420, 424));
    }

    #[test]
    fn every_field_lands_where_the_csharp_puts_it() {
        let (p, g, s) = pages(2);
        let t = map(&p.0, &g.0, &s.0, 0.0).unwrap();
        assert_eq!((t.sequence_number, t.game_state, t.session_state, t.race_state), (4711, GameState::IngamePlaying, SessionState::Race, RaceState::Racing));
        assert_eq!((t.track_name.as_str(), t.car_name.as_str(), t.player_name.as_str()), ("Zandvoort_2019", "amr_v8_vantage_gt3", "Andre de Jong"));
        assert_eq!((t.track_length, t.lap_distance, t.num_participants), (4259.0, 2129.5, 3));
        assert_eq!((t.position, t.laps_completed, t.current_lap, t.current_sector, t.num_sectors), (5, 3, 4, 1, 3));
        assert_eq!((t.current_lap_time, t.last_lap_time, t.best_lap_time, t.session_time_remaining), (43.5, 105.25, 104.5, 600.0));
        assert!(!t.lap_invalidated);
        assert_eq!((t.split_time_ahead, t.split_time_behind), (0.0, 0.0));
        // Inputs are clamped to their range.
        assert_eq!((t.speed, t.rpm, t.max_rpm, t.gear), (50.0, 7000.0, 7750.0, 4));
        assert_eq!((t.throttle, t.brake, t.steering, t.clutch), (0.75, 1.0, -1.0, 0.75));
        assert!(t.abs_active);
        assert_eq!((t.brake_bias, t.fuel_capacity, t.fuel_level), (50.0, 120.0, 0.5));
        assert_eq!((t.tyre_pressure, t.tyre_rps), ([27.0, 27.1, 26.5, 26.6], [150.0, 151.0, 152.0, 153.0]));
        assert_eq!((t.tyre_temp, t.brake_temp), ([80.0, 81.0, 82.0, 83.0], [400.0, 410.0, 300.0, 310.0]));
        // Three zones from the game: left as seen from the car.
        assert_eq!(t.tyre_temp_left, [78.0, 91.0, 76.0, 93.0]);
        assert_eq!(t.tyre_temp_center, [85.0, 86.0, 87.0, 88.0]);
        assert_eq!(t.tyre_temp_right, [90.0, 79.0, 92.0, 77.0]);
        assert_eq!((t.suspension_travel, t.ambient_temp, t.track_temp, t.water_temp), ([0.01, 0.02, 0.03, 0.04], 21.0, 30.0, 88.0));
        assert_eq!(t.tyres_out, 3);
        assert_eq!((t.tyre_slip_angle, t.tyre_load), (Some([0.05, 0.06, 0.02, 0.03]), Some([3000.0, 3100.0, 3200.0, 3300.0])));
        assert!((t.tyre_camber.unwrap()[0] - 2.0).abs() < 1e-4);
        assert_eq!(t.tyre_aligning_torque, Some([10.0, 11.0, 12.0, 13.0]));
        assert_eq!((t.wind_speed, t.rain_density), (4.0, 0.4));
        // The player's row is the one with the player's id; the others are known by theirs.
        assert_eq!((t.world_position, t.world_velocity), ([100.0, 12.0, -250.0], [30.0, 0.5, 40.0]));
        assert_eq!(
            t.other_cars,
            [CarPosition { id: "ACC:1001".into(), x: 1.0, y: 2.0, z: 3.0 }, CarPosition { id: "ACC:1003".into(), x: 7.0, y: 8.0, z: 9.0 }]
        );
        assert!(t.world_mirrored && !t.viewing_other_car);
        assert_eq!((t.local_velocity, t.angular_velocity), ([0.3, 0.0, -50.0], [0.1, 0.4, -0.1]));
        assert_eq!(t.steering_force_raw, -1.25);
        assert!(t.steering_force_output.is_nan());
        assert_eq!(t.local_acceleration, [9.81, 0.0, 0.5 * 9.81]);
        assert_eq!((t.pit_mode, t.highest_flag), (PitMode::None, FlagColour::Green));
        let replay = t.replay.unwrap();
        assert_eq!((replay.active, replay.focus_id.as_str()), (Some(false), ""));
    }

    #[test]
    fn status_session_pit_and_odd_numbers() {
        let (mut p, mut g, mut s) = pages(1);
        g.i32(G_SESSION, 8).i32(G_IS_IN_PIT_LANE, 1).i32(G_IS_VALID_LAP, 0).i32(G_FLAG, 8).i32(G_RAIN_INTENSITY, 9);
        g.i32(G_COMPLETED_LAPS, -4).f32(G_NORMALIZED_CAR_POSITION, 1.5).i32(G_ACTIVE_CARS, 500);
        p.i32(P_TYRES_OUT, 9).f32(P_BRAKE_BIAS, 3.0).f32(P_FUEL, f32::NAN).f32(P_SPEED_KMH, -5.0);
        let t = map(&p.0, &g.0, &s.0, 0.0).unwrap();
        assert_eq!((t.game_state, t.session_state, t.race_state), (GameState::IngameReplay, SessionState::Qualify, RaceState::Racing));
        assert!(t.viewing_other_car && t.lap_invalidated);
        assert_eq!(t.replay.as_ref().unwrap().active, Some(true));
        assert_eq!((t.pit_mode, t.highest_flag, t.rain_density), (PitMode::DrivingIntoPits, FlagColour::BlackOrangeCircle, 1.0));
        assert_eq!((t.laps_completed, t.current_lap, t.lap_distance, t.num_participants), (0, 1, 4259.0, 60));
        assert_eq!((t.tyres_out, t.brake_bias, t.fuel_level, t.speed), (-1, 0.0, 0.0, 0.0));

        // Paused: not racing, and whether it is a replay is not known. The pit box wins over the lane.
        g.i32(G_STATUS, 3).i32(G_IS_IN_PIT, 1).i32(G_SESSION, 4);
        let t = map(&p.0, &g.0, &s.0, 0.0).unwrap();
        assert_eq!((t.game_state, t.race_state, t.session_state, t.pit_mode), (GameState::IngamePaused, RaceState::NotStarted, SessionState::TimeAttack, PitMode::InPit));
        assert_eq!(t.replay.unwrap().active, None);

        // Off, no track, short pages: no frame.
        g.i32(G_STATUS, 0);
        assert!(map(&p.0, &g.0, &s.0, 0.0).is_none());
        g.i32(G_STATUS, 2);
        assert!(map(&p.0[..ACC_PHYSICS_BYTES - 1], &g.0, &s.0, 0.0).is_none());
        assert!(map(&p.0, &g.0[..G_MINIMUM - 1], &s.0, 0.0).is_none());
        assert!(map(&p.0, &g.0, &s.0[..S_MINIMUM - 1], 0.0).is_none());
        // A graphics page that ends before the rain: the rain reads as none.
        assert_eq!(map(&p.0, &g.0[..G_MINIMUM], &s.0, 0.0).unwrap().rain_density, 0.0);
        s.wide(S_TRACK, 33, "");
        assert!(map(&p.0, &g.0, &s.0, 0.0).is_none());
    }

    #[test]
    fn track_lengths_by_static_page_name() {
        assert_eq!(track_length_for("Zandvoort"), 4259.0);
        assert_eq!(track_length_for(" brands_hatch_2019 "), 3908.0);
        assert_eq!(track_length_for("nurburgring_24h"), 25378.0);
        assert_eq!(track_length_for("Spa"), 7004.0);
        assert_eq!(track_length_for("red_bull_ring"), 4318.0);
        assert_eq!(track_length_for("some_mod_track"), 0.0);
        // Only a season at the end is a suffix.
        assert_eq!(track_length_for("spa_1850"), 0.0);

        // A track the table does not know takes Broadcasting's length.
        let (p, g, mut s) = pages(2);
        s.wide(S_TRACK, 33, "new_track");
        assert_eq!(map(&p.0, &g.0, &s.0, 0.0).unwrap().lap_distance, 0.0);
        let t = map(&p.0, &g.0, &s.0, 5000.0).unwrap();
        assert_eq!((t.track_length, t.lap_distance), (5000.0, 2500.0));
    }

    #[test]
    fn tread_zones_only_when_the_game_fills_them() {
        let (mut p, g, s) = pages(2);
        assert!(tread_zones_given(&p.0));
        // Flat (one temperature per tyre in all three), empty, or out of range: the core temperature in every zone.
        p.f32s(P_TYRE_TEMP_I, &[85.0, 86.0, 87.0, 88.0]).f32s(P_TYRE_TEMP_O, &[85.0, 86.0, 87.0, 88.0]);
        assert!(!tread_zones_given(&p.0));
        let t = map(&p.0, &g.0, &s.0, 0.0).unwrap();
        assert_eq!((t.tyre_temp_left, t.tyre_temp_center, t.tyre_temp_right), (t.tyre_temp, t.tyre_temp, t.tyre_temp));
        p.f32(P_TYRE_TEMP_I, 90.0).f32(P_TYRE_TEMP_O + 12, 250.0);
        assert!(!tread_zones_given(&p.0));
        assert!(!tread_zones_given(&p.0[..415]));
    }

    #[test]
    fn the_field_takes_its_places_from_shared_memory() {
        let mut t = TelemetryData {
            player_name: "Andre".to_owned(),
            world_position: [100.0, 12.0, -250.0],
            other_cars: vec![CarPosition { id: "ACC:2".into(), x: 7.0, y: 8.0, z: 9.0 }],
            participants: vec![
                ParticipantData { vehicle_id: "ACC:1".into(), name: "Andre".into(), world_position: [99.0, 0.0, -249.0], ..Default::default() },
                ParticipantData { vehicle_id: "ACC:2".into(), name: "Pete".into(), world_position: [6.0, 0.0, 8.5], ..Default::default() },
                ParticipantData { vehicle_id: "ACC:3".into(), name: "Rob".into(), world_position: [50.0, 0.0, 60.0], ..Default::default() },
            ],
            ..Default::default()
        };
        place_field(&mut t);
        assert_eq!(t.participants[0].world_position, [100.0, 12.0, -250.0]);
        assert_eq!(t.participants[1].world_position, [7.0, 8.0, 9.0]);
        // Not listed: Broadcasting's place at the player's height.
        assert_eq!(t.participants[2].world_position, [50.0, 12.0, 60.0]);
    }

    #[test]
    fn whole_numbers_as_the_csharp_writes_them() {
        assert_eq!((whole(82.5), whole(83.4), whole(-0.4), whole(0.0)), ("83".to_owned(), "83".to_owned(), "-0".to_owned(), "0".to_owned()));
        assert_eq!((whole(f32::NAN), whole(f32::INFINITY)), ("NaN".to_owned(), "∞".to_owned()));
    }

    #[test]
    fn without_a_game_or_its_pages_there_is_no_frame() {
        let name = format!("PitCrewRustTest_{}_no_acc", std::process::id());
        let config = PathBuf::from("pitcrew-test-no-such-broadcasting.json");
        let mut reader = AcCompetizioneSharedMemoryReader::with_source([&name, &name, &name], Box::new(|| false), Some(config.clone()));
        assert_eq!(reader.game_name(), "Assetto Corsa Competizione");
        assert!(reader.read_telemetry().is_none());
        let mut reader = AcCompetizioneSharedMemoryReader::with_source([&name, &name, &name], Box::new(|| true), Some(config));
        assert!(!reader.try_connect());
        assert!(!reader.is_connected());
    }

    #[test]
    fn broadcasting_alone_carries_a_replay_and_the_pit_lane_after_the_box_is_the_way_out() {
        let name = format!("PitCrewRustTest_{}_acc_broadcast_only", std::process::id());
        let config = PathBuf::from("pitcrew-test-no-such-broadcasting.json");
        let mut reader = AcCompetizioneSharedMemoryReader::with_source([&name, &name, &name], Box::new(|| true), Some(config));
        // No pages, but a replay over Broadcasting: a frame with the field.
        for packet in [
            packets::registration(7, true),
            packets::entry_list(7, &[1, 2]),
            packets::entry(1, 20, &[("Andre", "de Jong")]),
            packets::entry(2, 55, &[("Pete", "Townsend")]),
            packets::track(7, "Zandvoort", 4259),
            packets::realtime(1, 1, 10, 6, 1, Some(1000.0)),
            packets::car(1, 0, 1, 10.0, 20.0, 1, 180, 1, 0.5, 5),
            packets::car(2, 0, 1, 30.0, 40.0, 1, 72, 2, 0.25, 4),
        ] {
            assert!(reader.broadcast.process_packet(&packet, 1.0));
        }
        let frame = reader.read_at(1.5).unwrap();
        assert!(reader.is_connected());
        assert_eq!((frame.game_state, frame.participants.len(), frame.track_name.as_str()), (GameState::IngameReplay, 2, "Zandvoort"));
        // Stale: nothing, and no connection.
        assert!(reader.read_at(4.0).is_none());
        assert!(!reader.is_connected());

        let mut t = TelemetryData { pit_mode: PitMode::DrivingIntoPits, ..Default::default() };
        reader.track_pit_visit(&mut t);
        assert_eq!(t.pit_mode, PitMode::DrivingIntoPits);
        t.pit_mode = PitMode::InPit;
        reader.track_pit_visit(&mut t);
        t.pit_mode = PitMode::DrivingIntoPits;
        reader.track_pit_visit(&mut t);
        assert_eq!(t.pit_mode, PitMode::DrivingOutOfPits);
        t.pit_mode = PitMode::None;
        reader.track_pit_visit(&mut t);
        t.pit_mode = PitMode::DrivingIntoPits;
        reader.track_pit_visit(&mut t);
        assert_eq!(t.pit_mode, PitMode::DrivingIntoPits);
    }

    #[cfg(windows)]
    #[test]
    fn reads_the_three_maps_keeps_the_physics_through_a_pause_and_closes_the_session_when_the_game_goes() {
        use crate::shared_memory::shared_memory_map::test_map::TestMap;
        use std::sync::atomic::{AtomicBool, Ordering};
        use std::sync::{Arc, Mutex};

        let made = [
            TestMap::create("acc_p", ACC_PHYSICS_BYTES),
            TestMap::create("acc_g", ACC_GRAPHICS_BYTES),
            TestMap::create("acc_s", ACC_STATIC_BYTES),
        ];
        let (p, mut g, s) = pages(2);
        made[0].write(0, &p.0);
        made[1].write(0, &g.0);
        made[2].write(0, &s.0);

        let running = Arc::new(AtomicBool::new(true));
        let heard = Arc::new(Mutex::new(Vec::new()));
        let (is_running, sink) = (running.clone(), heard.clone());
        let mut reader = AcCompetizioneSharedMemoryReader::with_source(
            [&made[0].name, &made[1].name, &made[2].name],
            Box::new(move || is_running.load(Ordering::SeqCst)),
            Some(PathBuf::from("pitcrew-test-no-such-broadcasting.json")),
        );
        reader.set_connection_changed(Some(Box::new(move |connected| sink.lock().unwrap().push(connected))));

        let live = reader.read_at(1.0).unwrap();
        assert!(reader.is_connected());
        assert_eq!((live.fuel_level, live.speed, live.game_state), (0.5, 50.0, GameState::IngamePlaying));
        assert_eq!(
            reader.tyre_zones_note(),
            Some("inner/middle/outer from the game: FL inner 90, middle 85, outer 78, core 80")
        );

        // Paused, the physics page reads empty: the last live physics hold.
        made[0].write(0, &vec![0; ACC_PHYSICS_BYTES]);
        g.i32(G_STATUS, 3);
        made[1].write(0, &g.0);
        let paused = reader.read_at(1.1).unwrap();
        assert_eq!((paused.game_state, paused.fuel_level, paused.speed), (GameState::IngamePaused, 0.5, 50.0));

        // Back in the menu: no frame, not connected.
        g.i32(G_STATUS, 0);
        made[1].write(0, &g.0);
        assert!(reader.read_at(1.2).is_none());
        assert!(!reader.is_connected());

        // Driving again, then the game goes: the last frame once more as the front end.
        g.i32(G_STATUS, 2);
        made[1].write(0, &g.0);
        made[0].write(0, &p.0);
        assert!(reader.read_at(1.3).is_some());
        running.store(false, Ordering::SeqCst);
        let end = reader.read_at(1.4).unwrap();
        assert_eq!((end.game_state, end.replay.unwrap().active), (GameState::FrontEnd, Some(false)));
        assert!(reader.read_at(1.5).is_none());
        assert_eq!(*heard.lock().unwrap(), [true, false, true, false]);
    }
}
