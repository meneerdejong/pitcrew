//! Port of `SharedMemory/AcEvoSharedMemoryReader.cs`.
//!
//! Assetto Corsa EVO through its own shared memory: Local\acevo_pmf_physics, acevo_pmf_graphics and acevo_pmf_static,
//! in the layout of Kunos's SharedFileOut.h (documentation of 1 April 2026, sm_version 1.0). Nothing to switch on in
//! the game. These are not the acpmf_* pages that AC, ACC and ACR share: the physics page keeps their layout, the
//! graphics and static pages are new, and strings are one byte per character (UTF-8). Field offsets:
//! tools/acevo-probe/AcEvoProbe/Layout.cs.
//!
//! Measured on a race weekend at Spa (22 October 2026, game 0.9.1; tools/acevo-probe, reports/Assetto Corsa EVO
//! support.md):
//! - The static page is written once per weekend: it said "Practice" through qualifying, warm-up and race. A new
//!   session shows on the graphics page, where the phase leaves "Ended"; which kind of session it is comes from
//!   [`session_kind_for`].
//! - The race's final lap is not counted by total_lap_count; only last_laptime_ms changes. [`EvoState`] counts it.
//!   A session's first crossing of the line (the out lap from the box) is no lap to the game; it is counted here as
//!   lap 1, as AMS2 counts it.
//! - current_pos is only real in the race. gap_ahead/gap_behind, numberOfTyresOut and tyreWear stay 0.
//! - Physics tyreTempI/M/O and tcinAction/absInAction stay 0: tread temperatures and the TC/ABS lights come from
//!   graphics.
//! - is_in_pit_box flickers for about 10 s while the car stops; refuelling and repairs are instant jumps.
//! - Damage per zone on the graphics page is 0..1; the physics carDamage is the same ×100, uncapped.
//! - Axes as in AC: accG[0] positive to the left, accG[2] positive when accelerating, localVelocity[2] = +speed.
//!
//! The other cars come as world positions only (car_coordinates: no names, positions or laps). They are not given as
//! participants (every coach that reads the field needs the names) but as `TelemetryData::other_cars`, for the
//! spotter's sides.

use super::ac_pages::{finite_floats, finite_or_zero as f, int_or_zero as i, tick_ms, PageMaps};
use super::bytes::i32_at;
use super::{process_check, ConnectionChanged, ConnectionState, GameRunningCheck, TelemetryReader};
use crate::models::{car_flags, CarPosition, FlagColour, GameState, PitMode, RaceState, ReplayTelemetry, SessionState, TelemetryData};

pub const AC_EVO_PROCESS_NAMES: [&str; 1] = ["AssettoCorsaEVO"];
/// The shared-memory version the offsets were checked against.
pub const VERIFIED_SM_VERSION: &str = "1.0";

const EVO_MAP_NAMES: [&str; 3] = [r"Local\acevo_pmf_physics", r"Local\acevo_pmf_graphics", r"Local\acevo_pmf_static"];
pub const AC_EVO_PHYSICS_BYTES: usize = 800;
pub const AC_EVO_GRAPHICS_BYTES: usize = 4900;
pub const AC_EVO_STATIC_BYTES: usize = 208;

/// The physics packet runs while the game computes, also paused. When it stands still this long the game is gone or
/// hung.
const STALE_MS: i64 = 10000;

/// Laps the counter missed are counted this many graphics packets (the game's frames) after the new lap time, if
/// total_lap_count has not gone up by then: the two fields need not change in the same frame.
pub const LAP_COUNT_SLACK: i64 = 30;

/// Offsets (bytes): physics in the AC/ACC layout, graphics and static as SharedFileOut.h for EVO (pack 4).
pub mod offsets {
    pub const P_PACKET: usize = 0;
    pub const P_GAS: usize = 4;
    pub const P_BRAKE: usize = 8;
    pub const P_GEAR: usize = 16;
    pub const P_RPM: usize = 20;
    pub const P_STEER: usize = 24;
    pub const P_SPEED: usize = 28;
    pub const P_VELOCITY: usize = 32;
    pub const P_ACC_G: usize = 44;
    pub const P_WHEEL_LOAD: usize = 72;
    pub const P_PRESSURE: usize = 88;
    pub const P_WHEEL_SPEED: usize = 104;
    pub const P_TYRE_CORE: usize = 152;
    pub const P_CAMBER: usize = 168;
    pub const P_SUSPENSION: usize = 184;
    pub const P_HEADING: usize = 208;
    pub const P_PITCH: usize = 212;
    pub const P_ROLL: usize = 216;
    pub const P_PIT_LIMITER: usize = 248;
    pub const P_RIDE_HEIGHT: usize = 268;
    pub const P_AIR_TEMP: usize = 288;
    pub const P_ROAD_TEMP: usize = 292;
    /// localAngularVel as in AC's physics page.
    pub const P_LOCAL_ANGULAR_VEL: usize = 296;
    pub const P_FINAL_FF: usize = 308;
    pub const P_BRAKE_TEMP: usize = 348;
    pub const P_CLUTCH: usize = 364;
    pub const P_CONTACT_POINT: usize = 420;
    pub const P_BRAKE_BIAS: usize = 564;
    pub const P_LOCAL_VELOCITY: usize = 568;
    pub const P_MAX_RPM: usize = 588;
    pub const P_ALIGNING_TORQUE: usize = 592;
    pub const P_SLIP_ANGLE: usize = 656;
    pub const P_WATER_TEMP: usize = 712;

    pub const G_PACKET: usize = 0;
    pub const G_STATUS: usize = 4;
    pub const G_FOCUSED_ID: usize = 8;
    pub const G_PLAYER_ID: usize = 24;
    pub const G_TC_ACTIVE: usize = 45;
    pub const G_ABS_ACTIVE: usize = 46;
    pub const G_ENGINE_RUNNING: usize = 50;
    pub const G_HANDBRAKE: usize = 84;
    pub const G_OIL_TEMP: usize = 120;
    pub const G_CURRENT_LAP_MS: usize = 188;
    pub const G_FUEL: usize = 196;
    /// Four tyre states of [`G_TYRE_SIZE`] bytes.
    pub const G_TYRES: usize = 220;
    pub const G_TYRE_SIZE: usize = 256;
    pub const G_NPOS: usize = 1244;
    pub const G_DAMAGE: usize = 1260;
    pub const G_CAR_LOCATION: usize = 1388;
    pub const G_TC_LEVEL: usize = 1872;
    pub const G_ABS_LEVEL: usize = 1874;
    pub const G_PIT_LIMITER_ON: usize = 1910;
    pub const G_TOTAL_LAPS: usize = 2384;
    pub const G_POSITION: usize = 2388;
    pub const G_DRIVERS: usize = 2392;
    pub const G_LAST_LAP_MS: usize = 2396;
    pub const G_BEST_LAP_MS: usize = 2400;
    pub const G_FLAG: usize = 2404;
    pub const G_MAX_GEARS: usize = 2412;
    pub const G_PHASE: usize = 2476;
    pub const G_TIME_LEFT_MS: usize = 2524;
    pub const G_SESSION_LAPS: usize = 2544;
    pub const G_DRIVER_NAME: usize = 3020;
    pub const G_DRIVER_SURNAME: usize = 3053;
    pub const G_CAR_MODEL: usize = 3086;
    pub const G_IN_PIT_BOX: usize = 3119;
    pub const G_IN_PIT_LANE: usize = 3120;
    pub const G_VALID_LAP: usize = 3121;
    /// car_coordinates[60][3].
    pub const G_CAR_COORDINATES: usize = 3124;
    pub const G_ACTIVE_CARS: usize = 3852;
    pub const G_MAX_FUEL: usize = 3928;
    /// 60 ids of 16 bytes.
    pub const G_CAR_IDS: usize = 3940;

    // In a tyre state: the tread from inner to outer edge, the compound names.
    pub const T_TREAD_LEFT: usize = 24;
    pub const T_TREAD_CENTRE: usize = 28;
    pub const T_TREAD_RIGHT: usize = 32;
    pub const T_COMPOUND_FRONT: usize = 36;
    pub const T_COMPOUND_REAR: usize = 69;

    pub const S_SM_VERSION: usize = 0;
    pub const S_GAME_VERSION: usize = 15;
    pub const S_SESSION: usize = 32;
    pub const S_SESSION_NAME: usize = 36;
    pub const S_SESSIONS: usize = 88;
    pub const S_TRACK: usize = 136;
    pub const S_TRACK_CONFIG: usize = 169;
    pub const S_TRACK_LENGTH: usize = 204;
}

use offsets::*;

const STATUS_REPLAY: i32 = 1;
const STATUS_LIVE: i32 = 2;
const STATUS_PAUSE: i32 = 3;
const LOCATION_PIT_LANE: i32 = 1;
const LOCATION_PIT_ENTRY: i32 = 2;
const LOCATION_PIT_EXIT: i32 = 3;
const LOCATION_TRACK: i32 = 4;
const SESSION_TIME_ATTACK: i32 = 0;

/// What the reader keeps between frames: the session of the weekend, the laps the game leaves out, the pit visit.
#[derive(Debug, Clone, PartialEq)]
pub struct EvoState {
    /// The static page as last seen: a new one is a new weekend (the first session).
    pub static_key: String,
    /// Sessions since the static page was written: 0 the first, then one more each time the phase leaves "Ended".
    pub session_index: i32,
    /// This session showed itself as a race (a lap total, the start lights, the leader finishing).
    pub is_race: bool,
    pub last_phase: String,
    pub last_total_laps: i32,
    pub last_lap_ms: i32,
    /// Laps completed that total_lap_count did not count: the race's final lap.
    pub extra_laps: i32,
    /// A new last lap time while total_lap_count stood still, waiting to see whether the counter follows.
    pub lap_pending: bool,
    pub lap_pending_at: i64,
    /// Graphics packet when total_lap_count last went up.
    pub total_rose_at: i64,
    /// The car stopped in its box during this pit visit.
    pub stopped_in_box: bool,
    /// The car stood still in the pit lane on the frame before.
    pub was_standing: bool,
    /// The session's first crossing (the out lap from the box) has been counted, or laps were driven already.
    pub out_lap_done: bool,
    pub out_lap_ms: i32,
    pub last_clock_ms: i32,
    /// The car has been out on the track this session (until then the box is the garage).
    pub left_garage: bool,
    pub max_rpm: f32,
    pub seen: bool,
}

impl Default for EvoState {
    fn default() -> Self {
        Self {
            static_key: String::new(),
            session_index: 0,
            is_race: false,
            last_phase: String::new(),
            last_total_laps: 0,
            last_lap_ms: 0,
            extra_laps: 0,
            lap_pending: false,
            lap_pending_at: 0,
            total_rose_at: i64::MIN / 2,
            stopped_in_box: false,
            was_standing: false,
            out_lap_done: false,
            out_lap_ms: 0,
            last_clock_ms: 0,
            left_garage: false,
            max_rpm: 0.0,
            seen: false,
        }
    }
}

impl EvoState {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn reset(&mut self) {
        self.static_key.clear();
        self.session_index = 0;
        self.last_phase.clear();
        self.new_session(false);
        self.seen = false;
    }

    fn new_session(&mut self, keep_kind: bool) {
        if !keep_kind {
            self.is_race = false;
        }
        self.extra_laps = 0;
        self.lap_pending = false;
        self.total_rose_at = i64::MIN / 2;
        self.stopped_in_box = false;
        self.was_standing = false;
        self.out_lap_done = false;
        self.out_lap_ms = 0;
        self.left_garage = false;
    }
}

/// A string of one byte per character in a field of `length` bytes, trimmed; "" when the field is outside the page.
fn text(b: &[u8], offset: usize, length: usize) -> String {
    let Some(field) = b.get(offset..offset + length) else { return String::new() };
    let end = field.iter().position(|&c| c == 0).unwrap_or(length);
    String::from_utf8_lossy(&field[..end]).trim().to_owned()
}

fn flag(b: &[u8], o: usize) -> bool {
    b.get(o).is_some_and(|&value| value != 0)
}

fn u64_or_zero(b: &[u8], o: usize) -> u64 {
    match b.get(o..o + 8) {
        Some(raw) => u64::from_le_bytes(raw.try_into().expect("eight bytes")),
        None => 0,
    }
}

/// The three pages as `TelemetryData` (AMS2's shape), or `None` outside a session (the menu: status OFF, the static
/// page empty). Public for the tests and tools/acevo-probe replay.
pub fn map(p: &[u8], g: &[u8], s: &[u8], state: &mut EvoState) -> Option<TelemetryData> {
    let status = i(g, G_STATUS);
    let track = text(s, S_TRACK, 33);
    if !matches!(status, STATUS_REPLAY | STATUS_LIVE | STATUS_PAUSE) || track.is_empty() {
        state.reset();
        return None;
    }

    // ── the session of the weekend
    let session_name = text(s, S_SESSION_NAME, 33);
    let sessions = i(s, S_SESSIONS);
    let track_config = text(s, S_TRACK_CONFIG, 33);
    let static_key = format!("{track}|{track_config}|{session_name}|{sessions}|{}", text(s, S_GAME_VERSION, 15));
    let phase = text(g, G_PHASE, 33);
    let total_laps = i(g, G_TOTAL_LAPS);
    let last_lap_ms = i(g, G_LAST_LAP_MS);
    let packet = i(g, G_PACKET) as u32 as i64;
    let mut fresh = !state.seen;
    if static_key != state.static_key {
        state.reset();
        state.static_key = static_key;
        fresh = true;
    } else if state.last_phase == "Ended" && phase != "Ended" {
        state.session_index += 1;
        state.new_session(false);
        fresh = true;
    } else if total_laps < state.last_total_laps {
        state.new_session(true); // the same session started over
        fresh = true;
    }
    state.last_phase = phase.clone();
    let session_laps = i(g, G_SESSION_LAPS);
    if session_laps > 0 || phase.starts_with("Start_") || phase.starts_with("Overtime") {
        state.is_race = true;
    }
    let kind = session_kind_for(state.session_index, state.is_race, sessions, &session_name, i(s, S_SESSION));

    // ── laps: total_lap_count, plus what it leaves out (the race's final lap)
    if !fresh {
        if total_laps > state.last_total_laps {
            state.total_rose_at = packet;
            state.lap_pending = false;
        }
        if last_lap_ms != state.last_lap_ms
            && last_lap_ms > 0
            && total_laps <= state.last_total_laps
            && packet - state.total_rose_at > LAP_COUNT_SLACK
        {
            state.lap_pending = true;
            state.lap_pending_at = packet;
        }
        if state.lap_pending && packet - state.lap_pending_at > LAP_COUNT_SLACK {
            state.extra_laps += 1;
            state.lap_pending = false;
        }
    }
    state.last_total_laps = total_laps;
    state.last_lap_ms = last_lap_ms;
    state.seen = true;

    // ── the out lap: the game's clock runs from the box, but its first crossing of a session is no lap to the game.
    // AMS2 counts it: lap 1 there is the out lap, which the app keeps from the coaches. Counted the same way here,
    // else the first crossing looks like a lap that ended before its count (LMU's way, LapTracker), and every lap
    // after it got the verdict of the lap before; and with the timer hidden instead, the first flying lap was never
    // whole in Jack's trace.
    let clock_ms = i(g, G_CURRENT_LAP_MS);
    if total_laps > 0 || last_lap_ms > 0 {
        state.out_lap_done = true; // laps driven already (PitCrew came later)
    }
    if !fresh && !state.is_race && !state.out_lap_done && (clock_ms as i64) < state.last_clock_ms as i64 - 1000 {
        state.out_lap_done = true;
        state.out_lap_ms = state.last_clock_ms;
        state.extra_laps += 1;
    }
    state.last_clock_ms = clock_ms;
    let laps_completed = total_laps.wrapping_add(state.extra_laps);

    // ── the pit: the box flag flickers while the car stops, so only standing still in the pit lane counts as the stop
    let speed_kmh = f(p, P_SPEED).abs();
    let location = i(g, G_CAR_LOCATION);
    let in_box = flag(g, G_IN_PIT_BOX);
    if location == LOCATION_TRACK {
        state.left_garage = true;
    }
    if !matches!(location, LOCATION_PIT_LANE | LOCATION_PIT_ENTRY | LOCATION_PIT_EXIT) {
        state.stopped_in_box = false;
    }
    // Standing: below 2 km/h, and once standing until 6 km/h (the car creeps into its box at 1-3 km/h).
    let standing = speed_kmh < if state.was_standing { 6.0 } else { 2.0 };
    if location == LOCATION_PIT_LANE && standing && in_box {
        state.stopped_in_box = true;
    }
    state.was_standing = location == LOCATION_PIT_LANE && standing;
    let pit = match location {
        LOCATION_PIT_ENTRY => PitMode::DrivingIntoPits,
        LOCATION_PIT_LANE if !state.left_garage => {
            if standing {
                PitMode::InGarage
            } else {
                PitMode::DrivingOutOfGarage
            }
        }
        LOCATION_PIT_LANE if standing && state.stopped_in_box => PitMode::InPit,
        LOCATION_PIT_LANE => {
            if state.stopped_in_box {
                PitMode::DrivingOutOfPits
            } else {
                PitMode::DrivingIntoPits
            }
        }
        LOCATION_PIT_EXIT => {
            if state.left_garage {
                PitMode::DrivingOutOfPits
            } else {
                PitMode::DrivingOutOfGarage
            }
        }
        _ => PitMode::None,
    };

    // ── where the player is: the row of car_coordinates that has the player's id, else the middle of the tyres
    let u = |o: usize| u64_or_zero(g, o);
    let row_of = |a: u64, b: u64| {
        if a | b == 0 {
            return None;
        }
        (0..60).find(|row| u(G_CAR_IDS + row * 16) == a && u(G_CAR_IDS + row * 16 + 8) == b)
    };
    let (player_a, player_b) = (u(G_PLAYER_ID), u(G_PLAYER_ID + 8));
    let me = row_of(player_a, player_b);
    let mut world: [f32; 3] = match me {
        Some(row) => finite_floats(g, G_CAR_COORDINATES + row * 12),
        None => [0.0; 3],
    };
    if me.is_none() {
        for w in 0..4 {
            for (axis, sum) in world.iter_mut().enumerate() {
                *sum += f(p, P_CONTACT_POINT + (w * 3 + axis) * 4) / 4.0;
            }
        }
    }

    // ── the other cars: where they are, under the id the game gives them (each row kept its car through every
    // session of the Spa weekend). Only when the player's own row is known: without it the player could be one of
    // them.
    let mut others = Vec::new();
    if let Some(me) = me {
        for row in 0..60 {
            let (a, b) = (u(G_CAR_IDS + row * 16), u(G_CAR_IDS + row * 16 + 8));
            if row == me || a | b == 0 {
                continue;
            }
            let [x, y, z]: [f32; 3] = finite_floats(g, G_CAR_COORDINATES + row * 12);
            if x != 0.0 || z != 0.0 {
                others.push(CarPosition { id: format!("{a:x}-{b:x}"), x, y, z });
            }
        }
    }

    // ── tyres: tread from the graphics page (inner edge "left", outer "right" per the header) as AMS2 gives them,
    // left and right as seen from the car: on the left wheels the left zone is the outer edge. On the Spa recording
    // the edges were within 1 °C of each other, so the side has not been confirmed by measurement.
    let mut tyre_left = [0.0f32; 4];
    let mut tyre_centre = [0.0f32; 4];
    let mut tyre_right = [0.0f32; 4];
    for w in 0..4 {
        let o = G_TYRES + w * G_TYRE_SIZE;
        let (inner, outer) = (f(g, o + T_TREAD_LEFT), f(g, o + T_TREAD_RIGHT));
        let left_wheel = w == 0 || w == 2;
        tyre_left[w] = if left_wheel { outer } else { inner };
        tyre_right[w] = if left_wheel { inner } else { outer };
        tyre_centre[w] = f(g, o + T_TREAD_CENTRE);
    }
    let (front, rear) = (text(g, G_TYRES + T_COMPOUND_FRONT, 33), text(g, G_TYRES + T_COMPOUND_REAR, 33));

    // Ride height: metres on most cars, millimetres on some (the 296 GT3: 8..227). PitCrew's unit is AMS2's,
    // centimetres (Carlo's setup analysis and the bottoming watch): in metres every frame read as bottomed out (Spa
    // replay, 22 October).
    let centimetres = |h: f32| if h.abs() >= 1.0 { h / 10.0 } else { h * 100.0 };
    let (ride_front, ride_rear) = (centimetres(f(p, P_RIDE_HEIGHT)), centimetres(f(p, P_RIDE_HEIGHT + 4)));

    // The rev limit is 0 while paused: keep the last real one.
    let max_rpm = i(p, P_MAX_RPM) as f32;
    if max_rpm > 0.0 {
        state.max_rpm = max_rpm;
    }

    let race = kind == SessionState::Race;
    let (max_fuel, fuel) = (f(g, G_MAX_FUEL), f(g, G_FUEL));
    let damage: [f32; 9] = finite_floats(g, G_DAMAGE);
    let acc_g: [f32; 3] = finite_floats(p, P_ACC_G);
    let local: [f32; 3] = finite_floats(p, P_LOCAL_VELOCITY);
    let seconds = |ms: i32| if ms > 0 { ms as f32 / 1000.0 } else { -1.0 };
    let bit = |on: bool, flag: u32| if on { flag } else { 0 };
    let car_flags = bit(flag(g, G_ABS_ACTIVE), car_flags::ABS)
        | bit(flag(g, G_TC_ACTIVE), car_flags::TCS)
        | bit(flag(g, G_ENGINE_RUNNING), car_flags::ENGINE_ACTIVE)
        | bit(i(p, P_PIT_LIMITER) != 0 || flag(g, G_PIT_LIMITER_ON), car_flags::SPEED_LIMITER);
    let driver = format!("{} {}", text(g, G_DRIVER_NAME, 33), text(g, G_DRIVER_SURNAME, 33)).trim().to_owned();
    let (focus_a, focus_b) = (u(G_FOCUSED_ID), u(G_FOCUSED_ID + 8));
    let focused_world = row_of(focus_a, focus_b).map(|row| finite_floats::<3>(g, G_CAR_COORDINATES + row * 12));
    let track_length = f(s, S_TRACK_LENGTH);
    let time_left_ms = i(g, G_TIME_LEFT_MS);
    let best_lap = seconds(i(g, G_BEST_LAP_MS));
    let level = |o: usize| g.get(o).map_or(0, |&raw| raw as i8 as i32);
    let ended = phase == "Waiting_For_PitBox" || phase == "Ended";

    Some(TelemetryData {
        sequence_number: i(p, P_PACKET) as u32,
        replay: Some(ReplayTelemetry {
            active: if status == STATUS_PAUSE { None } else { Some(status == STATUS_REPLAY) },
            focus_id: if focus_a | focus_b != 0 { format!("EVO:{focus_a:016X}{focus_b:016X}") } else { String::new() },
            focus_world_position: focused_world,
            // The focused GUID is known, but replay physics export has not been qualified against that GUID.
            // Keep the source available for picture continuity without turning player physics into camera-car advice.
            vehicle_telemetry_available: false,
            inputs_available: false,
            wheel_telemetry_available: false,
            ..Default::default()
        }),
        game_state: match status {
            STATUS_REPLAY => GameState::IngameReplay,
            STATUS_PAUSE => GameState::IngamePaused,
            _ => GameState::IngamePlaying,
        },
        session_state: kind,
        race_state: if phase.is_empty() || phase == "Waiting_For_Start" || phase.starts_with("Start_") {
            RaceState::NotStarted
        } else if race && ended {
            RaceState::Finished
        } else {
            RaceState::Racing
        },
        viewing_other_car: player_a | player_b != 0 && focus_a | focus_b != 0 && (focus_a != player_a || focus_b != player_b),
        track_name: track,
        track_variation: track_config,
        car_name: text(g, G_CAR_MODEL, 33),
        car_class: String::new(),
        track_length: if track_length > 100.0 && track_length < 100_000.0 { track_length } else { 0.0 },
        player_name: driver,
        // The race position only: outside the race the game's number means nothing (0, or counting up near the line).
        position: if race { i(g, G_POSITION) } else { 0 },
        num_participants: i(g, G_DRIVERS),
        laps_completed,
        current_lap: laps_completed.wrapping_add(1),
        laps_in_event: if race && session_laps > 0 && session_laps < 1000 { session_laps as u32 } else { 0 },
        lap_distance: f(g, G_NPOS) * if track_length > 0.0 { track_length } else { 1.0 },
        lap_invalidated: !flag(g, G_VALID_LAP),
        current_lap_time: (clock_ms as f32 / 1000.0).max(0.0),
        // The out lap's time is the clock at the line (the game keeps no last lap time for it).
        last_lap_time: if last_lap_ms > 0 {
            last_lap_ms as f32 / 1000.0
        } else if state.out_lap_ms > 0 {
            state.out_lap_ms as f32 / 1000.0
        } else {
            -1.0
        },
        best_lap_time: best_lap,
        personal_best_lap_time: best_lap,
        world_best_lap_time: -1.0,
        sector1_time: -1.0,
        sector2_time: -1.0,
        sector3_time: -1.0,
        session_time_remaining: if time_left_ms > 0 { time_left_ms as f32 / 1000.0 } else { 0.0 },
        throttle: f(p, P_GAS).clamp(0.0, 1.0),
        brake: f(p, P_BRAKE).clamp(0.0, 1.0),
        steering: f(p, P_STEER).clamp(-1.0, 1.0),
        clutch: 1.0 - f(p, P_CLUTCH).clamp(0.0, 1.0), // as in AC: the game gives 1 = pressed
        handbrake: f(g, G_HANDBRAKE).clamp(0.0, 1.0),
        speed: speed_kmh / 3.6,
        rpm: (i(p, P_RPM) as f32).max(0.0),
        max_rpm: state.max_rpm,
        gear: i(p, P_GEAR).wrapping_sub(1), // 0 = reverse, 1 = neutral, 2 = first
        num_gears: i(g, G_MAX_GEARS),
        car_flags,
        abs_active: flag(g, G_ABS_ACTIVE),
        anti_lock_setting: level(G_ABS_LEVEL),
        traction_control_setting: level(G_TC_LEVEL),
        brake_bias: f(p, P_BRAKE_BIAS),
        fuel_level: if max_fuel > 0.0 { (fuel / max_fuel).clamp(0.0, 1.0) } else { 0.0 },
        fuel_capacity: max_fuel,
        water_temp: f(p, P_WATER_TEMP),
        oil_temp: f(g, G_OIL_TEMP),
        ambient_temp: f(p, P_AIR_TEMP),
        track_temp: f(p, P_ROAD_TEMP),
        aero_damage: damage[..5].iter().copied().fold(f32::MIN, f32::max),
        tyres_out: -1, // numberOfTyresOut stays 0, also over the kerbs and on track-limit warnings
        highest_flag: match i(g, G_FLAG) {
            1 => FlagColour::WhiteSlowCar,
            2 => FlagColour::Green, // also after a spin, while the player may rejoin
            3 => FlagColour::Red,
            4 => FlagColour::Blue,
            5 => FlagColour::Yellow,
            6 => FlagColour::Black,
            7 => FlagColour::BlackAndWhite,
            8 => FlagColour::Chequered,
            9 => FlagColour::BlackOrangeCircle,
            _ => FlagColour::None, // 10, red-yellow stripes (slippery): no such flag in AMS2's set
        },
        pit_mode: pit,
        world_position: world,
        world_velocity: finite_floats(p, P_VELOCITY),
        // AMS2 axes: +x left, +y up, +z backwards. As in AC (measured on the Spa recording): accG[0] positive to the
        // left, accG[2] positive when accelerating, localVelocity[2] positive forward.
        local_velocity: [local[0], local[1], -local[2]],
        // rad/s, [1] the yaw rate (for the balance detector). Not seen in a drive yet: when EVO leaves it zero,
        // nothing changes.
        angular_velocity: finite_floats(p, P_LOCAL_ANGULAR_VEL),
        steering_force_raw: f(p, P_FINAL_FF),
        local_acceleration: [acc_g[0] * 9.81, acc_g[1] * 9.81, -acc_g[2] * 9.81],
        orientation: [f(p, P_PITCH), f(p, P_HEADING), f(p, P_ROLL)],
        // No names, places or laps of the others: not given as participants, which every coach that follows the field
        // reads by name. Their positions are for the spotter's sides, in a world mirrored against AMS2's (measured on
        // the Spa weekend, tools/acevo-probe cars: the path bends right where x and z say left, while accG[0] points
        // left).
        participants: Vec::new(),
        other_cars: others,
        world_mirrored: true,
        // "Overtime_Waiting_For_Others": the leader has finished; then the player's own finish
        leader_finished: race && (phase.starts_with("Overtime") || ended),
        tyre_pressure: finite_floats(p, P_PRESSURE), // psi, as AC
        tyre_rps: finite_floats(p, P_WHEEL_SPEED),
        tyre_temp: finite_floats(p, P_TYRE_CORE),
        tyre_temp_left: tyre_left,
        tyre_temp_center: tyre_centre,
        tyre_temp_right: tyre_right,
        tyre_compound: [front.clone(), front, rear.clone(), rear],
        brake_temp: finite_floats(p, P_BRAKE_TEMP),
        suspension_travel: finite_floats(p, P_SUSPENSION),
        // Grip per wheel in the AC/ACC layout (26 October 2026); whether EVO fills them, the GripChannels line in
        // sync.log says
        tyre_slip_angle: Some(finite_floats(p, P_SLIP_ANGLE)),
        tyre_load: Some(finite_floats(p, P_WHEEL_LOAD)),
        tyre_camber: Some(finite_floats::<4>(p, P_CAMBER).map(|r| r * (180.0 / std::f32::consts::PI))),
        tyre_aligning_torque: Some(finite_floats(p, P_ALIGNING_TORQUE)),
        suspension_damage: [damage[5], damage[6], damage[7], damage[8]],
        ride_height: [ride_front, ride_front, ride_rear, ride_rear],
        ..Default::default()
    })
}

/// The kind of session. The static page names only the first session of a weekend, so: a race shows itself (a lap
/// total, the start lights, the leader finishing); the first session goes by its name; of the sessions after it and
/// before the race, the second of a weekend of three or more is qualifying (practice, qualifying, warm-up, race) and
/// the rest practice.
pub fn session_kind_for(index: i32, race: bool, sessions: i32, first_session_name: &str, first_session_type: i32) -> SessionState {
    if race {
        return SessionState::Race;
    }
    if index > 0 {
        return if index == 1 && sessions >= 3 { SessionState::Qualify } else { SessionState::Practice };
    }
    let name = first_session_name.to_lowercase();
    if name.contains("qual") {
        return SessionState::Qualify;
    }
    if name.contains("race") {
        return SessionState::Race;
    }
    if name.contains("pract") || name.contains("warm") {
        return SessionState::Practice;
    }
    if sessions <= 1 && first_session_type == SESSION_TIME_ATTACK {
        SessionState::TimeAttack
    } else {
        SessionState::Practice
    }
}

/// Reads Assetto Corsa EVO from its three shared memory pages.
pub struct AcEvoSharedMemoryReader {
    is_game_running: GameRunningCheck,
    state: EvoState,
    replay_state: EvoState,
    replay_observed: bool,
    pages: PageMaps,
    connection: ConnectionState,
    last_frame: Option<TelemetryData>,
    last_packet: i32,
    last_packet_at: i64,
    versions: String,
    layout_verified: bool,
}

impl Default for AcEvoSharedMemoryReader {
    fn default() -> Self {
        Self::new()
    }
}

impl AcEvoSharedMemoryReader {
    pub fn new() -> Self {
        Self::with_source(EVO_MAP_NAMES, Box::new(Self::is_game_process_running))
    }

    /// For tests: other map names and something else than the process check.
    pub(crate) fn with_source(map_names: [&str; 3], is_game_running: GameRunningCheck) -> Self {
        Self {
            is_game_running,
            state: EvoState::new(),
            replay_state: EvoState::new(),
            replay_observed: false,
            pages: PageMaps::new(map_names),
            connection: ConnectionState::new(),
            last_frame: None,
            last_packet: i32::MIN,
            last_packet_at: 0,
            versions: String::new(),
            layout_verified: false,
        }
    }

    pub fn is_game_process_running() -> bool {
        process_check::any_running(AC_EVO_PROCESS_NAMES)
    }

    /// "shared memory 1.0, game 0.9.1" from the static page, once connected.
    pub fn versions(&self) -> &str {
        &self.versions
    }

    /// The game reports the shared-memory version the offsets were checked against.
    pub fn layout_verified(&self) -> bool {
        self.layout_verified
    }

    fn ensure_open(&mut self) -> bool {
        if self.pages.is_open() {
            return true;
        }
        if !(self.is_game_running)() {
            return false;
        }
        if self.pages.open().is_err() {
            self.pages.close();
            return false;
        }
        true
    }

    fn try_read_blocks(&mut self) -> Option<(Vec<u8>, Vec<u8>, Vec<u8>)> {
        let read = (|| {
            Ok::<_, super::MapError>((
                self.pages.read_exact(0, AC_EVO_PHYSICS_BYTES)?,
                self.pages.read_exact(1, AC_EVO_GRAPHICS_BYTES)?,
                self.pages.read_exact(2, AC_EVO_STATIC_BYTES)?,
            ))
        })();
        if read.is_err() {
            self.pages.close();
        }
        read.ok()
    }

    /// Back in the menu (or the game hung): the last frame once more as the front end, so the session is closed.
    fn end_session(&mut self) -> Option<TelemetryData> {
        let last = self.last_frame.take();
        self.state.reset();
        self.replay_state.reset();
        self.replay_observed = false;
        self.connection.set(false);
        let mut last = last?;
        last.game_state = GameState::FrontEnd;
        last.replay = Some(ReplayTelemetry { active: Some(false), ..Default::default() });
        last.speed = 0.0;
        Some(last)
    }

    /// One tick at `now` (milliseconds on a clock that only runs forward).
    fn read_at(&mut self, now: i64) -> Option<TelemetryData> {
        if !self.ensure_open() {
            return None;
        }
        let Some((p, g, s)) = self.try_read_blocks() else { return self.end_session() };
        let packet = i32_at(&p, P_PACKET);
        if self.last_packet != packet {
            self.last_packet = packet;
            self.last_packet_at = now;
        }
        let native_status = i32_at(&g, G_STATUS);
        let replay = native_status == STATUS_REPLAY || native_status == STATUS_PAUSE && self.replay_observed;
        if replay && !self.replay_observed {
            self.replay_state.reset();
        }
        self.replay_observed = replay;
        let frame = if now - self.last_packet_at < STALE_MS {
            map(&p, &g, &s, if replay { &mut self.replay_state } else { &mut self.state })
        } else {
            None
        };
        let Some(frame) = frame else {
            let end = self.end_session();
            if end.is_none() && !(self.is_game_running)() {
                self.pages.close();
            }
            return end;
        };
        if !self.connection.is_connected() {
            let sm = text(&s, S_SM_VERSION, 15);
            self.versions = format!("shared memory {sm}, game {}", text(&s, S_GAME_VERSION, 15));
            self.layout_verified = sm == VERIFIED_SM_VERSION;
            self.connection.set(true);
        }
        self.last_frame = Some(frame.clone());
        Some(frame)
    }
}

impl TelemetryReader for AcEvoSharedMemoryReader {
    fn game_name(&self) -> &'static str {
        "Assetto Corsa EVO"
    }

    fn is_connected(&self) -> bool {
        self.connection.is_connected()
    }

    fn set_connection_changed(&mut self, handler: Option<ConnectionChanged>) {
        self.connection.set_handler(handler);
    }

    fn try_connect(&mut self) -> bool {
        if !self.ensure_open() {
            return false;
        }
        let Some((p, g, s)) = self.try_read_blocks() else { return false };
        map(&p, &g, &s, &mut EvoState::new()).is_some()
    }

    fn disconnect(&mut self) {
        self.pages.close();
        self.last_frame = None;
        self.state.reset();
        self.replay_state.reset();
        self.replay_observed = false;
        self.connection.set(false);
    }

    fn read_telemetry(&mut self) -> Option<TelemetryData> {
        self.read_at(tick_ms())
    }
}

impl Drop for AcEvoSharedMemoryReader {
    fn drop(&mut self) {
        self.disconnect();
    }
}

#[cfg(test)]
mod tests {
    use super::super::ac_pages::test_page::Page;
    use super::*;

    struct Pages {
        p: Page,
        g: Page,
        s: Page,
    }

    impl Pages {
        /// A practice session at Spa, the car out on the track.
        fn new() -> Self {
            let mut p = Page::new(AC_EVO_PHYSICS_BYTES);
            p.i32(P_PACKET, 500).f32(P_GAS, 0.75).f32(P_BRAKE, 0.25).i32(P_GEAR, 4).i32(P_RPM, 7200).f32(P_STEER, -0.4);
            p.f32(P_SPEED, 180.0).f32s(P_VELOCITY, &[30.0, 0.5, 40.0]).f32s(P_ACC_G, &[1.0, 0.0, -0.5]);
            p.f32s(P_WHEEL_LOAD, &[3000.0, 3100.0, 3200.0, 3300.0]).f32s(P_PRESSURE, &[26.0, 26.1, 25.0, 25.1]);
            p.f32s(P_WHEEL_SPEED, &[150.0, 151.0, 152.0, 153.0]).f32s(P_TYRE_CORE, &[80.0, 81.0, 82.0, 83.0]);
            p.f32s(P_CAMBER, &[std::f32::consts::PI / 90.0, 0.0, 0.0, 0.0]).f32s(P_SUSPENSION, &[0.01, 0.02, 0.03, 0.04]);
            p.f32(P_HEADING, 1.5).f32(P_PITCH, 0.02).f32(P_ROLL, -0.03).f32s(P_RIDE_HEIGHT, &[0.05, 62.0]);
            p.f32(P_AIR_TEMP, 21.0).f32(P_ROAD_TEMP, 30.0).f32s(P_LOCAL_ANGULAR_VEL, &[0.1, 0.4, -0.1]);
            p.f32(P_FINAL_FF, -1.25);
            p.f32s(P_BRAKE_TEMP, &[400.0, 410.0, 300.0, 310.0]).f32(P_CLUTCH, 0.25).f32(P_BRAKE_BIAS, 0.58);
            p.f32s(P_LOCAL_VELOCITY, &[0.3, 0.0, 50.0]).i32(P_MAX_RPM, 8500).f32s(P_ALIGNING_TORQUE, &[10.0, 11.0, 12.0, 13.0]);
            p.f32s(P_SLIP_ANGLE, &[0.05, 0.06, 0.02, 0.03]).f32(P_WATER_TEMP, 88.0);
            for w in 0..4 {
                p.f32s(P_CONTACT_POINT + w * 12, &[100.0 + w as f32, 2.0, -200.0]);
            }

            let mut g = Page::new(AC_EVO_GRAPHICS_BYTES);
            g.i32(G_PACKET, 1000).i32(G_STATUS, STATUS_LIVE);
            g.u64(G_PLAYER_ID, 0xAB).u64(G_PLAYER_ID + 8, 0x1).u64(G_FOCUSED_ID, 0xAB).u64(G_FOCUSED_ID + 8, 0x1);
            g.byte(G_TC_ACTIVE, 1).byte(G_ENGINE_RUNNING, 1).f32(G_HANDBRAKE, 0.5).f32(G_OIL_TEMP, 105.0);
            g.i32(G_CURRENT_LAP_MS, 43500).f32(G_FUEL, 30.0).f32(G_MAX_FUEL, 60.0);
            for w in 0..4 {
                let o = G_TYRES + w * G_TYRE_SIZE;
                g.f32(o + T_TREAD_LEFT, 90.0 + w as f32).f32(o + T_TREAD_CENTRE, 85.0 + w as f32).f32(o + T_TREAD_RIGHT, 78.0 + w as f32);
            }
            g.text(G_TYRES + T_COMPOUND_FRONT, 33, "Medium").text(G_TYRES + T_COMPOUND_REAR, 33, "Hard");
            g.f32(G_NPOS, 0.5).f32s(G_DAMAGE, &[0.1, 0.3, 0.2, 0.0, 0.05, 0.6, 0.7, 0.8, 0.9]);
            g.i32(G_CAR_LOCATION, LOCATION_TRACK).byte(G_TC_LEVEL, 3).byte(G_ABS_LEVEL, 0xFF);
            g.i32(G_TOTAL_LAPS, 0).i32(G_POSITION, 4).i32(G_DRIVERS, 20).i32(G_LAST_LAP_MS, 0).i32(G_BEST_LAP_MS, 0);
            g.i32(G_FLAG, 5).i32(G_MAX_GEARS, 6).text(G_PHASE, 33, "Session").i32(G_TIME_LEFT_MS, 600_000);
            g.text(G_DRIVER_NAME, 33, "Andre").text(G_DRIVER_SURNAME, 33, "de Jong").text(G_CAR_MODEL, 33, "ks_ferrari_296_gt3");
            g.byte(G_VALID_LAP, 1).i32(G_ACTIVE_CARS, 3);
            // Row 0 another car, row 1 the player, row 2 a car standing at the origin (not there).
            g.u64(G_CAR_IDS, 0x10).u64(G_CAR_IDS + 8, 0x2);
            g.u64(G_CAR_IDS + 16, 0xAB).u64(G_CAR_IDS + 24, 0x1);
            g.u64(G_CAR_IDS + 32, 0x11).u64(G_CAR_IDS + 40, 0x3);
            g.f32s(G_CAR_COORDINATES, &[7.0, 8.0, 9.0, 100.0, 12.0, -250.0, 0.0, 5.0, 0.0]);

            let mut s = Page::new(AC_EVO_STATIC_BYTES);
            s.text(S_SM_VERSION, 15, "1.0").text(S_GAME_VERSION, 15, "0.9.1").i32(S_SESSION, 1);
            s.text(S_SESSION_NAME, 33, "Practice").i32(S_SESSIONS, 4);
            s.text(S_TRACK, 33, "Spa").text(S_TRACK_CONFIG, 33, "GP").f32(S_TRACK_LENGTH, 7004.0);
            Pages { p, g, s }
        }

        fn map(&self, state: &mut EvoState) -> Option<TelemetryData> {
            map(&self.p.0, &self.g.0, &self.s.0, state)
        }

        /// The next graphics frame.
        fn step(&mut self, packets: i32) -> &mut Self {
            let next = i32_at(&self.g.0, G_PACKET) + packets;
            self.g.i32(G_PACKET, next);
            self
        }
    }

    #[test]
    fn the_layout_is_the_headers() {
        // Two 16-byte ids before the player's flags; four tyre states; 60 rows of coordinates and of ids.
        assert_eq!(G_FOCUSED_ID + 16, G_PLAYER_ID);
        assert_eq!(G_TYRES + 4 * G_TYRE_SIZE, G_NPOS);
        assert_eq!((G_DRIVER_NAME + 33, G_DRIVER_SURNAME + 33, G_CAR_MODEL + 33), (G_DRIVER_SURNAME, G_CAR_MODEL, G_IN_PIT_BOX));
        assert_eq!((G_IN_PIT_BOX + 1, G_IN_PIT_LANE + 1, G_VALID_LAP + 3), (G_IN_PIT_LANE, G_VALID_LAP, G_CAR_COORDINATES));
        assert_eq!(G_CAR_COORDINATES + 60 * 12 + 8, G_ACTIVE_CARS);
        assert_eq!(G_CAR_IDS + 60 * 16, AC_EVO_GRAPHICS_BYTES);
        assert_eq!((T_COMPOUND_FRONT + 33, S_TRACK + 33, S_TRACK_LENGTH + 4), (T_COMPOUND_REAR, S_TRACK_CONFIG, AC_EVO_STATIC_BYTES));
        assert_eq!((AC_EVO_PHYSICS_BYTES, AC_EVO_GRAPHICS_BYTES, AC_EVO_STATIC_BYTES), (800, 4900, 208));
    }

    #[test]
    fn every_field_lands_where_the_csharp_puts_it() {
        let pages = Pages::new();
        let mut state = EvoState::new();
        let t = pages.map(&mut state).unwrap();
        assert_eq!((t.sequence_number, t.game_state, t.session_state, t.race_state), (500, GameState::IngamePlaying, SessionState::Practice, RaceState::Racing));
        let replay = t.replay.as_ref().unwrap();
        assert_eq!((replay.active, replay.focus_id.as_str()), (Some(false), "EVO:00000000000000AB0000000000000001"));
        assert_eq!(replay.focus_world_position, Some([100.0, 12.0, -250.0]));
        assert!(!t.viewing_other_car);
        assert_eq!((t.track_name.as_str(), t.track_variation.as_str(), t.car_name.as_str()), ("Spa", "GP", "ks_ferrari_296_gt3"));
        assert_eq!((t.player_name.as_str(), t.track_length, t.lap_distance), ("Andre de Jong", 7004.0, 3502.0));
        // Outside the race the position means nothing.
        assert_eq!((t.position, t.num_participants, t.laps_completed, t.current_lap, t.laps_in_event), (0, 20, 0, 1, 0));
        assert!(!t.lap_invalidated);
        assert_eq!((t.current_lap_time, t.last_lap_time, t.best_lap_time, t.personal_best_lap_time), (43.5, -1.0, -1.0, -1.0));
        assert_eq!((t.world_best_lap_time, t.sector1_time, t.sector2_time, t.sector3_time), (-1.0, -1.0, -1.0, -1.0));
        assert_eq!(t.session_time_remaining, 600.0);
        assert_eq!((t.throttle, t.brake, t.steering, t.clutch, t.handbrake), (0.75, 0.25, -0.4, 0.75, 0.5));
        assert_eq!((t.speed, t.rpm, t.max_rpm, t.gear, t.num_gears), (50.0, 7200.0, 8500.0, 3, 6));
        assert_eq!(t.car_flags, car_flags::TCS | car_flags::ENGINE_ACTIVE);
        assert!(!t.abs_active);
        // The levels are signed bytes.
        assert_eq!((t.anti_lock_setting, t.traction_control_setting), (-1, 3));
        assert_eq!((t.brake_bias, t.fuel_level, t.fuel_capacity), (0.58, 0.5, 60.0));
        assert_eq!((t.water_temp, t.oil_temp, t.ambient_temp, t.track_temp), (88.0, 105.0, 21.0, 30.0));
        assert_eq!((t.aero_damage, t.suspension_damage, t.tyres_out), (0.3, [0.6, 0.7, 0.8, 0.9], -1));
        assert_eq!((t.highest_flag, t.pit_mode), (FlagColour::Yellow, PitMode::None));
        assert_eq!((t.world_position, t.world_velocity), ([100.0, 12.0, -250.0], [30.0, 0.5, 40.0]));
        assert_eq!((t.local_velocity, t.angular_velocity), ([0.3, 0.0, -50.0], [0.1, 0.4, -0.1]));
        assert_eq!(t.steering_force_raw, -1.25);
        assert!(t.steering_force_output.is_nan());
        assert_eq!(t.local_acceleration, [9.81, 0.0, 0.5 * 9.81]);
        assert_eq!(t.orientation, [0.02, 1.5, -0.03]);
        assert!(t.participants.is_empty() && t.world_mirrored && !t.leader_finished);
        // The car at the origin is not there; ids as lower-case hex.
        assert_eq!(t.other_cars, [CarPosition { id: "10-2".into(), x: 7.0, y: 8.0, z: 9.0 }]);
        assert_eq!((t.tyre_pressure, t.tyre_rps, t.tyre_temp), ([26.0, 26.1, 25.0, 25.1], [150.0, 151.0, 152.0, 153.0], [80.0, 81.0, 82.0, 83.0]));
        // The header's "left" is the inner edge: on the left wheels PitCrew's left zone is the outer one.
        assert_eq!(t.tyre_temp_left, [78.0, 91.0, 80.0, 93.0]);
        assert_eq!(t.tyre_temp_center, [85.0, 86.0, 87.0, 88.0]);
        assert_eq!(t.tyre_temp_right, [90.0, 79.0, 92.0, 81.0]);
        assert_eq!(t.tyre_compound, ["Medium", "Medium", "Hard", "Hard"].map(String::from));
        assert_eq!((t.brake_temp, t.suspension_travel), ([400.0, 410.0, 300.0, 310.0], [0.01, 0.02, 0.03, 0.04]));
        assert_eq!((t.tyre_slip_angle, t.tyre_load), (Some([0.05, 0.06, 0.02, 0.03]), Some([3000.0, 3100.0, 3200.0, 3300.0])));
        assert!((t.tyre_camber.unwrap()[0] - 2.0).abs() < 1e-4);
        assert_eq!(t.tyre_aligning_torque, Some([10.0, 11.0, 12.0, 13.0]));
        // Metres in front (0.05 m), millimetres at the rear (62 mm): both centimetres.
        assert_eq!(t.ride_height, [0.05 * 100.0, 0.05 * 100.0, 6.2, 6.2]);
    }

    #[test]
    fn outside_a_session_there_is_no_frame_and_the_state_is_forgotten() {
        let mut pages = Pages::new();
        let mut state = EvoState::new();
        assert!(pages.map(&mut state).is_some());
        assert!(state.seen);
        pages.g.i32(G_STATUS, 0);
        assert!(pages.map(&mut state).is_none());
        assert!(!state.seen && state.static_key.is_empty());
        pages.g.i32(G_STATUS, STATUS_LIVE);
        pages.s.text(S_TRACK, 33, "");
        assert!(pages.map(&mut state).is_none());
        // Pages shorter than the layout read as empty: no track, no frame.
        let pages = Pages::new();
        assert!(map(&pages.p.0, &pages.g.0, &pages.s.0[..100], &mut state).is_none());
    }

    #[test]
    fn without_its_own_row_the_player_is_the_middle_of_the_tyres_and_the_others_are_unknown() {
        let mut pages = Pages::new();
        pages.g.u64(G_PLAYER_ID, 0xCD);
        let t = pages.map(&mut EvoState::new()).unwrap();
        assert_eq!(t.world_position, [101.5, 2.0, -200.0]);
        assert!(t.other_cars.is_empty());
        // The camera is on another car.
        assert!(t.viewing_other_car);
        // No ids at all: nothing is known about who is watched.
        pages.g.u64(G_PLAYER_ID, 0).u64(G_PLAYER_ID + 8, 0).u64(G_FOCUSED_ID, 0).u64(G_FOCUSED_ID + 8, 0);
        let t = pages.map(&mut EvoState::new()).unwrap();
        assert!(!t.viewing_other_car);
        let replay = t.replay.unwrap();
        assert_eq!((replay.focus_id.as_str(), replay.focus_world_position), ("", None));
    }

    #[test]
    fn the_out_lap_is_counted_as_lap_one() {
        let mut pages = Pages::new();
        let mut state = EvoState::new();
        pages.g.i32(G_CURRENT_LAP_MS, 95000);
        assert_eq!(pages.map(&mut state).unwrap().laps_completed, 0);
        pages.step(1).g.i32(G_CURRENT_LAP_MS, 96000);
        assert_eq!(pages.map(&mut state).unwrap().laps_completed, 0);
        // The clock starts over at the line: the out lap is done, its time the clock at the line.
        pages.step(1).g.i32(G_CURRENT_LAP_MS, 20);
        let t = pages.map(&mut state).unwrap();
        assert_eq!((t.laps_completed, t.current_lap, t.last_lap_time), (1, 2, 96.0));
        // The first flying lap: the game counts one, with the out lap two.
        pages.step(100).g.i32(G_TOTAL_LAPS, 1).i32(G_LAST_LAP_MS, 138_500).i32(G_CURRENT_LAP_MS, 10);
        let t = pages.map(&mut state).unwrap();
        assert_eq!((t.laps_completed, t.last_lap_time), (2, 138.5));

        // PitCrew came later: laps were driven already, the next crossing is counted by the game alone.
        let mut pages = Pages::new();
        let mut state = EvoState::new();
        pages.g.i32(G_TOTAL_LAPS, 3).i32(G_LAST_LAP_MS, 138_500).i32(G_CURRENT_LAP_MS, 95000);
        assert_eq!(pages.map(&mut state).unwrap().laps_completed, 3);
        pages.step(1).g.i32(G_CURRENT_LAP_MS, 20);
        assert_eq!(pages.map(&mut state).unwrap().laps_completed, 3);
    }

    #[test]
    fn the_final_lap_of_the_race_is_counted_when_the_counter_stands_still() {
        let mut pages = Pages::new();
        let mut state = EvoState::new();
        pages.g.i32(G_SESSION_LAPS, 5).text(G_PHASE, 33, "Race").i32(G_TOTAL_LAPS, 4).i32(G_LAST_LAP_MS, 138_500);
        let t = pages.map(&mut state).unwrap();
        assert_eq!((t.session_state, t.position, t.laps_in_event, t.laps_completed), (SessionState::Race, 4, 5, 4));

        // An ordinary lap: the time changes a few frames before the counter. Nothing extra.
        pages.step(100).g.i32(G_LAST_LAP_MS, 137_000);
        assert_eq!(pages.map(&mut state).unwrap().laps_completed, 4);
        pages.step(5).g.i32(G_TOTAL_LAPS, 5);
        assert_eq!(pages.map(&mut state).unwrap().laps_completed, 5);
        pages.step(100);
        assert_eq!(pages.map(&mut state).unwrap().laps_completed, 5);

        // The final lap: only the time changes. Counted once the slack has passed.
        pages.step(100).g.i32(G_LAST_LAP_MS, 136_000).text(G_PHASE, 33, "Waiting_For_PitBox");
        assert_eq!(pages.map(&mut state).unwrap().laps_completed, 5);
        pages.step(LAP_COUNT_SLACK as i32);
        assert_eq!(pages.map(&mut state).unwrap().laps_completed, 5);
        pages.step(1);
        let t = pages.map(&mut state).unwrap();
        assert_eq!((t.laps_completed, t.race_state), (6, RaceState::Finished));
        assert!(t.leader_finished);
        pages.step(100);
        assert_eq!(pages.map(&mut state).unwrap().laps_completed, 6);

        // A time that changes right after the counter rose is that lap's own time.
        let mut pages = Pages::new();
        let mut state = EvoState::new();
        pages.g.i32(G_TOTAL_LAPS, 4).i32(G_LAST_LAP_MS, 138_500);
        pages.map(&mut state);
        pages.step(100).g.i32(G_TOTAL_LAPS, 5);
        pages.map(&mut state);
        pages.step(3).g.i32(G_LAST_LAP_MS, 137_000);
        pages.map(&mut state);
        pages.step(200);
        assert_eq!(pages.map(&mut state).unwrap().laps_completed, 5);
    }

    #[test]
    fn the_sessions_of_a_weekend_follow_the_phase() {
        let mut pages = Pages::new();
        let mut state = EvoState::new();
        assert_eq!(pages.map(&mut state).unwrap().session_state, SessionState::Practice);
        pages.g.text(G_PHASE, 33, "Ended");
        pages.map(&mut state);
        // The second session of a weekend of four: qualifying.
        pages.g.text(G_PHASE, 33, "Session");
        assert_eq!(pages.map(&mut state).unwrap().session_state, SessionState::Qualify);
        pages.g.text(G_PHASE, 33, "Ended");
        pages.map(&mut state);
        // The third: warm-up, practice to PitCrew.
        pages.g.text(G_PHASE, 33, "Session");
        assert_eq!(pages.map(&mut state).unwrap().session_state, SessionState::Practice);
        pages.g.text(G_PHASE, 33, "Ended");
        pages.map(&mut state);
        // The race shows itself by its start lights.
        pages.g.text(G_PHASE, 33, "Start_Lights");
        let t = pages.map(&mut state).unwrap();
        assert_eq!((t.session_state, t.race_state, state.session_index), (SessionState::Race, RaceState::NotStarted, 3));
        pages.g.text(G_PHASE, 33, "Overtime_Waiting_For_Others");
        let t = pages.map(&mut state).unwrap();
        assert_eq!((t.race_state, t.leader_finished), (RaceState::Racing, true));
        // The same session started over keeps its kind.
        pages.g.i32(G_TOTAL_LAPS, 3).text(G_PHASE, 33, "Race");
        pages.map(&mut state);
        pages.g.i32(G_TOTAL_LAPS, 0);
        assert_eq!(pages.map(&mut state).unwrap().session_state, SessionState::Race);
        // A new static page is a new weekend.
        pages.s.text(S_SESSION_NAME, 33, "Qualifying");
        assert_eq!(pages.map(&mut state).unwrap().session_state, SessionState::Qualify);
        assert_eq!(state.session_index, 0);
    }

    #[test]
    fn the_kind_of_the_first_session_goes_by_its_name() {
        assert_eq!(session_kind_for(0, true, 1, "Practice", 1), SessionState::Race);
        assert_eq!(session_kind_for(0, false, 1, "Qualifying", 1), SessionState::Qualify);
        assert_eq!(session_kind_for(0, false, 1, "Quick RACE", 1), SessionState::Race);
        assert_eq!(session_kind_for(0, false, 1, "Warm-up", 0), SessionState::Practice);
        assert_eq!(session_kind_for(0, false, 1, "Hotlap", 0), SessionState::TimeAttack);
        assert_eq!(session_kind_for(0, false, 2, "Hotlap", 0), SessionState::Practice);
        assert_eq!(session_kind_for(0, false, 1, "Hotlap", 1), SessionState::Practice);
        assert_eq!(session_kind_for(1, false, 3, "Practice", 1), SessionState::Qualify);
        assert_eq!(session_kind_for(1, false, 2, "Practice", 1), SessionState::Practice);
        assert_eq!(session_kind_for(2, false, 4, "Practice", 1), SessionState::Practice);
    }

    #[test]
    fn the_pit_lane_is_the_garage_until_the_car_has_been_out() {
        let mut pages = Pages::new();
        let mut state = EvoState::new();
        let at = |pages: &mut Pages, state: &mut EvoState, location: i32, kmh: f32, in_box: bool| {
            pages.g.i32(G_CAR_LOCATION, location).byte(G_IN_PIT_BOX, in_box as u8);
            pages.p.f32(P_SPEED, kmh);
            pages.map(state).unwrap().pit_mode
        };
        // The session starts in the box: the garage.
        assert_eq!(at(&mut pages, &mut state, LOCATION_PIT_LANE, 0.0, true), PitMode::InGarage);
        assert_eq!(at(&mut pages, &mut state, LOCATION_PIT_LANE, 40.0, false), PitMode::DrivingOutOfGarage);
        assert_eq!(at(&mut pages, &mut state, LOCATION_PIT_EXIT, 60.0, false), PitMode::DrivingOutOfGarage);
        assert_eq!(at(&mut pages, &mut state, LOCATION_TRACK, 150.0, false), PitMode::None);
        // A pit stop: in, the box flag flickering while the car still rolls, standing, out.
        assert_eq!(at(&mut pages, &mut state, LOCATION_PIT_ENTRY, 60.0, false), PitMode::DrivingIntoPits);
        assert_eq!(at(&mut pages, &mut state, LOCATION_PIT_LANE, 50.0, false), PitMode::DrivingIntoPits);
        assert_eq!(at(&mut pages, &mut state, LOCATION_PIT_LANE, 10.0, true), PitMode::DrivingIntoPits);
        assert_eq!(at(&mut pages, &mut state, LOCATION_PIT_LANE, 1.0, true), PitMode::InPit);
        // Creeping at 3 km/h is still standing; the flag may flicker off.
        assert_eq!(at(&mut pages, &mut state, LOCATION_PIT_LANE, 3.0, false), PitMode::InPit);
        assert_eq!(at(&mut pages, &mut state, LOCATION_PIT_LANE, 30.0, false), PitMode::DrivingOutOfPits);
        assert_eq!(at(&mut pages, &mut state, LOCATION_PIT_EXIT, 60.0, false), PitMode::DrivingOutOfPits);
        assert_eq!(at(&mut pages, &mut state, LOCATION_TRACK, 150.0, false), PitMode::None);
        // Driving through without stopping.
        assert_eq!(at(&mut pages, &mut state, LOCATION_PIT_LANE, 60.0, false), PitMode::DrivingIntoPits);
    }

    #[test]
    fn the_rev_limit_survives_a_pause() {
        let mut pages = Pages::new();
        let mut state = EvoState::new();
        pages.map(&mut state);
        pages.p.i32(P_MAX_RPM, 0);
        pages.g.i32(G_STATUS, STATUS_PAUSE);
        let t = pages.map(&mut state).unwrap();
        assert_eq!((t.max_rpm, t.game_state), (8500.0, GameState::IngamePaused));
        assert_eq!(t.replay.unwrap().active, None);
    }

    #[test]
    fn without_a_game_there_is_no_frame() {
        let name = format!("PitCrewRustTest_{}_no_evo", std::process::id());
        let mut reader = AcEvoSharedMemoryReader::with_source([&name, &name, &name], Box::new(|| false));
        assert_eq!(reader.game_name(), "Assetto Corsa EVO");
        assert!(reader.read_telemetry().is_none() && !reader.try_connect());
        let mut reader = AcEvoSharedMemoryReader::with_source([&name, &name, &name], Box::new(|| true));
        assert!(reader.read_telemetry().is_none() && !reader.try_connect());
        assert!(!reader.is_connected());
    }

    #[cfg(windows)]
    #[test]
    fn reads_the_three_maps_and_closes_the_session_when_the_packet_stands_still() {
        use crate::shared_memory::shared_memory_map::test_map::TestMap;
        use std::sync::{Arc, Mutex};

        let made = [
            TestMap::create("evo_p", AC_EVO_PHYSICS_BYTES),
            TestMap::create("evo_g", AC_EVO_GRAPHICS_BYTES),
            TestMap::create("evo_s", AC_EVO_STATIC_BYTES),
        ];
        let mut pages = Pages::new();
        made[0].write(0, &pages.p.0);
        made[1].write(0, &pages.g.0);
        made[2].write(0, &pages.s.0);

        let heard = Arc::new(Mutex::new(Vec::new()));
        let sink = heard.clone();
        let mut reader = AcEvoSharedMemoryReader::with_source([&made[0].name, &made[1].name, &made[2].name], Box::new(|| true));
        reader.set_connection_changed(Some(Box::new(move |connected| sink.lock().unwrap().push(connected))));
        assert!(reader.try_connect());
        assert!(!reader.is_connected());

        let first = reader.read_at(1_000).unwrap();
        assert!(reader.is_connected() && reader.layout_verified());
        assert_eq!(reader.versions(), "shared memory 1.0, game 0.9.1");
        assert_eq!((first.track_name.as_str(), first.speed), ("Spa", 50.0));

        // The packet stands still (a pause menu): frames keep coming for ten seconds.
        assert!(reader.read_at(10_999).is_some());
        // Then the session is closed with the last frame as the front end, once.
        let end = reader.read_at(11_000).unwrap();
        assert_eq!((end.game_state, end.speed, end.replay.unwrap().active), (GameState::FrontEnd, 0.0, Some(false)));
        assert!(!reader.is_connected());
        assert!(reader.read_at(11_050).is_none());

        // The packet runs again: connected again.
        pages.p.i32(P_PACKET, 501);
        made[0].write(0, &pages.p.0);
        assert!(reader.read_at(11_100).is_some());
        // A replay keeps its own state, apart from the drive's.
        pages.g.i32(G_STATUS, STATUS_REPLAY);
        made[1].write(0, &pages.g.0);
        let replay = reader.read_at(11_150).unwrap();
        assert_eq!((replay.game_state, replay.replay.unwrap().active), (GameState::IngameReplay, Some(true)));
        assert!(reader.replay_state.seen && reader.replay_observed);
        reader.disconnect();
        assert_eq!(*heard.lock().unwrap(), [true, false, true, false]);
    }
}
