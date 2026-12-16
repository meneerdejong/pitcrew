//! Port of `SharedMemory/AcrSharedMemoryReader.cs`.
//!
//! Reads Assetto Corsa Rally through the shared memory in the layout of Assetto Corsa Competizione
//! (Local\acpmf_physics, acpmf_graphics, acpmf_static). Nothing to switch on in the game.
//!
//! Measured on a real stage (30 September 2026, Wales Cwmbiga, tools/acr-probe): the physics page is filled as in
//! ACC, but temperatures are in kelvin, damage and tyre wear stay zero and the fuel stands still. Of the graphics
//! page ACR fills only the packet number, the clock as text ("08:40.467"), distanceTraveled and the position of the
//! car; status, session, laps, the clock in ms and the normalised position stay zero. The static page gives car,
//! stage and the spline length.
//!
//! So: the stage time comes from the clock text. The clock starts at the start and stops at the finish while the car
//! drives on to the stop control; that is how the finish is recognised. The distance on the stage is
//! distanceTraveled minus its value at the start (before that the car is already driving to the start line).

use super::ac_pages::{tick_ms, wide_string, PageMaps, ACPMF_NAMES};
use super::bytes::{f32_at, i32_at};
use super::{process_check, ConnectionChanged, ConnectionState, GameRunningCheck, RallyStageSource, TelemetryReader};
use crate::models::{GameState, RaceState, ReplayTelemetry, SessionState, TelemetryData};

pub const ACR_PROCESS_NAMES: [&str; 1] = ["acr"];

// What we read, not the full ACC size: physics up to waterTemp, graphics up to the position, static up to the spline
// length.
pub const ACR_PHYSICS_BYTES: usize = 720;
pub const ACR_GRAPHICS_BYTES: usize = 268;
pub const ACR_STATIC_BYTES: usize = 524;

/// The physics packet number runs while the game computes. In the pause menu it stands still; only after standing
/// still this long is the drive over, as with DiRT Rally 2.0 and Richard Burns Rally.
const STALE_MS: i64 = 10000;

/// The car drives this far after the finish with the clock standing still before it counts as the finish (m).
pub const FINISH_ROLL_METERS: f32 = 5.0;

/// Offsets (bytes), ACC layout.
pub mod offsets {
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
    pub const P_CAMBER: usize = 168;
    pub const P_SUSPENSION: usize = 184;
    pub const P_HEADING: usize = 208;
    pub const P_PITCH: usize = 212;
    pub const P_ROLL: usize = 216;
    pub const P_AIR_TEMP: usize = 288;
    pub const P_ROAD_TEMP: usize = 292;
    /// localAngularVel as in AC's physics page.
    pub const P_LOCAL_ANGULAR_VEL: usize = 296;
    pub const P_FINAL_FF: usize = 308;
    pub const P_BRAKE_TEMP: usize = 348;
    pub const P_CLUTCH: usize = 364;
    pub const P_LOCAL_VELOCITY: usize = 568;
    pub const P_MAX_RPM: usize = 588;
    pub const P_ALIGNING_TORQUE: usize = 592;
    pub const P_SLIP_ANGLE: usize = 656;
    pub const P_TYRE_TEMP: usize = 696;
    pub const P_WATER_TEMP: usize = 712;

    pub const G_PACKET: usize = 0;
    pub const G_STATUS: usize = 4;
    /// currentTime: wchar_t[15].
    pub const G_CLOCK: usize = 12;
    pub const G_DISTANCE: usize = 156;
    pub const G_CAR_POSITION: usize = 256;

    pub const S_CAR: usize = 68;
    pub const S_TRACK: usize = 134;
    pub const S_SPLINE_LENGTH: usize = 520;
}

use offsets::*;

/// What the reader remembers about the stage between frames.
#[derive(Debug, Clone, Copy)]
pub struct AcrStageState {
    /// distanceTraveled at the start (m); NaN while the clock is not running.
    pub start_distance: f32,
    /// The final time (s), NaN until the finish.
    pub finish_time: f32,
    pub last_clock: f32,
    /// `i32::MIN` before the first frame.
    pub last_graphics_packet: i32,
    /// distanceTraveled when the clock last changed.
    pub clock_changed_at: f32,
    /// Joined halfway: the distance then counts from where the car appeared.
    pub joined_late: bool,
}

impl Default for AcrStageState {
    fn default() -> Self {
        Self {
            start_distance: f32::NAN,
            finish_time: f32::NAN,
            last_clock: f32::NAN,
            last_graphics_packet: i32::MIN,
            clock_changed_at: f32::NAN,
            joined_late: false,
        }
    }
}

impl AcrStageState {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn reset(&mut self) {
        *self = Self::default();
    }
}

/// A float that is a number, 0 otherwise.
fn f(b: &[u8], o: usize) -> f32 {
    let value = f32_at(b, o);
    if value.is_finite() {
        value
    } else {
        0.0
    }
}

fn four(p: &[u8], o: usize) -> [f32; 4] {
    [f(p, o), f(p, o + 4), f(p, o + 8), f(p, o + 12)]
}

fn celsius(kelvin: f32) -> f32 {
    if kelvin > 0.0 {
        kelvin - 273.15
    } else {
        0.0
    }
}

fn read_wide(b: &[u8], offset: usize, chars: usize) -> String {
    wide_string(b, offset, chars).trim().to_owned()
}

/// One part of a clock as the C# `float.TryParse(NumberStyles.Float, InvariantCulture)` reads it.
fn parse_part(part: &str) -> Option<f32> {
    part.trim().parse::<f32>().ok()
}

/// Turns the three pages into `TelemetryData` (AMS2's shape), or `None` when nobody is in the car (menu, results)
/// or a page is shorter than what is read. Public for the tests.
pub fn map(p: &[u8], g: &[u8], s: &[u8], stage: &mut AcrStageState) -> Option<TelemetryData> {
    if p.len() < ACR_PHYSICS_BYTES || g.len() < ACR_GRAPHICS_BYTES || s.len() < ACR_STATIC_BYTES {
        return None;
    }
    // Outside the car (menu, results) the rev limit is zero.
    if i32_at(p, P_MAX_RPM) <= 0 {
        return None;
    }

    let native_status = i32_at(g, G_STATUS);
    let speed_kmh = f(p, P_SPEED).abs();
    let clock_text = read_wide(g, G_CLOCK, 15);
    let clock = parse_clock(&clock_text);
    let clock_parts: Vec<&str> = clock_text.split(':').collect();
    let clock_known = (1..=3).contains(&clock_parts.len())
        && clock_parts.iter().all(|part| parse_part(part).is_some_and(|value| value.is_finite() && value >= 0.0));
    let distance = f(g, G_DISTANCE);
    let graphics_packet = i32_at(g, G_PACKET);
    track_stage(stage, clock, distance, speed_kmh / 3.6, graphics_packet);
    let finished = !stage.finish_time.is_nan();
    let running = clock > 0.0 && !stage.start_distance.is_nan();

    let length = f(s, S_SPLINE_LENGTH);
    let acc_g = [f(p, P_ACC_G), f(p, P_ACC_G + 4), f(p, P_ACC_G + 8)];
    let local = [f(p, P_LOCAL_VELOCITY), f(p, P_LOCAL_VELOCITY + 4), f(p, P_LOCAL_VELOCITY + 8)];
    let track = read_wide(s, S_TRACK, 33);
    let car = read_wide(s, S_CAR, 33);
    let car_name = if car.is_empty() { "ACR car".to_owned() } else { car };
    let world_position = [f(g, G_CAR_POSITION), f(g, G_CAR_POSITION + 4), f(g, G_CAR_POSITION + 8)];
    let tyre_temp = four(p, P_TYRE_TEMP).map(celsius);
    Some(TelemetryData {
        sequence_number: i32_at(p, 0) as u32,
        // The measured ACR build leaves this field zero. Zero does not prove either live or replay. If a later
        // build explicitly supplies the documented AC/ACC status, preserve that native evidence.
        game_state: match native_status {
            1 => GameState::IngameReplay,
            3 => GameState::IngamePaused,
            _ => GameState::IngamePlaying,
        },
        session_state: SessionState::TimeAttack,
        race_state: RaceState::Racing,
        track_name: if track.is_empty() { "ACR stage".to_owned() } else { track },
        car_class: "Rally".to_owned(),
        // The spline runs from the time control to the stop control: a little longer than the stage itself.
        track_length: if length > 100.0 && length < 100_000.0 { length } else { 0.0 },
        position: 1,
        num_participants: 1,
        laps_completed: if finished { 1 } else { 0 },
        current_lap: if finished { 2 } else { 1 },
        lap_distance: if running { (distance - stage.start_distance).max(0.0) } else { 0.0 },
        current_lap_time: if finished { stage.finish_time } else { clock.max(0.0) },
        last_lap_time: if finished { stage.finish_time } else { -1.0 },
        best_lap_time: -1.0,
        personal_best_lap_time: -1.0,
        world_best_lap_time: -1.0,
        sector1_time: -1.0,
        sector2_time: -1.0,
        sector3_time: -1.0,
        throttle: f(p, P_GAS).clamp(0.0, 1.0),
        brake: f(p, P_BRAKE).clamp(0.0, 1.0),
        steering: f(p, P_STEER).clamp(-1.0, 1.0),
        clutch: 1.0 - f(p, P_CLUTCH).clamp(0.0, 1.0), // as with AC: the game gives 1 = pressed
        speed: speed_kmh / 3.6,
        rpm: (i32_at(p, P_RPM) as f32).max(0.0),
        max_rpm: i32_at(p, P_MAX_RPM) as f32,
        gear: i32_at(p, P_GEAR).wrapping_sub(1), // 0 = reverse, 1 = neutral, 2 = first
        water_temp: celsius(f(p, P_WATER_TEMP)),
        ambient_temp: celsius(f(p, P_AIR_TEMP)),
        track_temp: celsius(f(p, P_ROAD_TEMP)),
        world_position,
        world_velocity: [f(p, P_VELOCITY), f(p, P_VELOCITY + 4), f(p, P_VELOCITY + 8)],
        // AMS2 axes: +x left, +y up, +z backwards. Measured: accG[0] is positive to the left, accG[2] positive when
        // accelerating, localVelocity[2] positive forward.
        local_velocity: [local[0], local[1], -local[2]],
        // rad/s, [1] the yaw rate. Not seen in a drive yet: when the game leaves it zero, nothing changes.
        angular_velocity: [f(p, P_LOCAL_ANGULAR_VEL), f(p, P_LOCAL_ANGULAR_VEL + 4), f(p, P_LOCAL_ANGULAR_VEL + 8)],
        steering_force_raw: f(p, P_FINAL_FF),
        local_acceleration: [acc_g[0] * 9.81, acc_g[1] * 9.81, -acc_g[2] * 9.81],
        orientation: [f(p, P_PITCH), f(p, P_HEADING), f(p, P_ROLL)],
        participants: Vec::new(),
        tyre_pressure: four(p, P_PRESSURE),
        tyre_rps: four(p, P_WHEEL_SPEED),
        suspension_travel: four(p, P_SUSPENSION),
        // Grip per wheel and the aligning torque in the ACC layout (26 October 2026); what ACR fills, the
        // GripChannels line says
        tyre_slip_angle: Some(four(p, P_SLIP_ANGLE)),
        tyre_load: Some(four(p, P_WHEEL_LOAD)),
        tyre_camber: Some(four(p, P_CAMBER).map(|r| r * (180.0 / std::f32::consts::PI))),
        tyre_aligning_torque: Some(four(p, P_ALIGNING_TORQUE)),
        brake_temp: four(p, P_BRAKE_TEMP).map(celsius),
        tyre_temp,
        tyre_temp_left: tyre_temp,
        tyre_temp_center: tyre_temp,
        tyre_temp_right: tyre_temp,
        replay: Some(ReplayTelemetry {
            active: match native_status {
                1 => Some(true),
                2 => Some(false),
                _ => None,
            },
            position_seconds: (clock_known && clock.is_finite() && clock >= 0.0).then_some(clock as f64),
            focus_id: format!("acr:{car_name}"),
            focus_world_position: Some(world_position),
            // The graphics car position/clock and physics page are different sources. In the current build there is
            // no native proof that replay images and physics controls refer to the same recorded car.
            vehicle_telemetry_available: false,
            inputs_available: false,
            wheel_telemetry_available: false,
            ..Default::default()
        }),
        car_name,
        ..Default::default()
    })
}

/// Start, finish and restart from the clock and the distance.
fn track_stage(stage: &mut AcrStageState, clock: f32, distance: f32, speed_ms: f32, graphics_packet: i32) {
    if clock <= 0.0 {
        // Before the start, or started again: the clock is at zero.
        if !stage.last_clock.is_nan() {
            stage.reset();
        }
        return;
    }
    if !stage.last_clock.is_nan() && clock < stage.last_clock - 1.0 {
        stage.reset();
    }
    if stage.start_distance.is_nan() {
        // The clock has just started: the car is (almost) on the start line. When it has been running longer,
        // PitCrew joined halfway; the distance then counts from where the car appeared and the stage is not complete.
        stage.joined_late = clock > 2.0;
        stage.start_distance = if stage.joined_late { 0.0 } else { distance - speed_ms * clock };
        stage.clock_changed_at = distance;
    }
    if stage.finish_time.is_nan() {
        if clock != stage.last_clock {
            stage.clock_changed_at = distance;
        } else if graphics_packet != stage.last_graphics_packet && distance - stage.clock_changed_at > FINISH_ROLL_METERS {
            stage.finish_time = clock;
        }
    }
    stage.last_clock = clock;
    stage.last_graphics_packet = graphics_packet;
}

/// "08:40.467" or "1:02:03.456" to seconds; 0 when it is not a time.
pub fn parse_clock(text: &str) -> f32 {
    let parts: Vec<&str> = text.trim().split(':').collect();
    if parts.is_empty() || parts.len() > 3 {
        return 0.0;
    }
    let mut total = 0.0f32;
    for part in parts {
        match parse_part(part) {
            Some(value) if !(value < 0.0) => total = total * 60.0 + value,
            _ => return 0.0,
        }
    }
    total
}

/// Reads Assetto Corsa Rally from the three shared memory pages of the AC family.
pub struct AcrSharedMemoryReader {
    is_game_running: GameRunningCheck,
    stage: AcrStageState,
    pages: PageMaps,
    connection: ConnectionState,
    last_frame: Option<TelemetryData>,
    last_packet: i32,
    last_packet_at: i64,
}

impl Default for AcrSharedMemoryReader {
    fn default() -> Self {
        Self::new()
    }
}

impl AcrSharedMemoryReader {
    pub fn new() -> Self {
        Self::with_source(ACPMF_NAMES, Box::new(Self::is_game_process_running))
    }

    /// For tests: other map names and something else than the process check.
    pub(crate) fn with_source(map_names: [&str; 3], is_game_running: GameRunningCheck) -> Self {
        Self {
            is_game_running,
            stage: AcrStageState::new(),
            pages: PageMaps::new(map_names),
            connection: ConnectionState::new(),
            last_frame: None,
            last_packet: i32::MIN,
            last_packet_at: 0,
        }
    }

    pub fn is_game_process_running() -> bool {
        process_check::any_running(ACR_PROCESS_NAMES)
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
                self.pages.read_exact(0, ACR_PHYSICS_BYTES)?,
                self.pages.read_exact(1, ACR_GRAPHICS_BYTES)?,
                self.pages.read_exact(2, ACR_STATIC_BYTES)?,
            ))
        })();
        if read.is_err() {
            self.pages.close();
        }
        read.ok()
    }

    fn end_ride(&mut self) -> Option<TelemetryData> {
        let last = self.last_frame.take();
        self.stage.reset();
        self.connection.set(false);
        let mut last = last?;
        last.game_state = GameState::FrontEnd;
        last.replay = None;
        last.speed = 0.0;
        Some(last)
    }

    /// One tick at `now` (milliseconds on a clock that only runs forward).
    fn read_at(&mut self, now: i64) -> Option<TelemetryData> {
        if !self.ensure_open() {
            return None;
        }
        let Some((p, g, s)) = self.try_read_blocks() else { return self.end_ride() };
        let packet = i32_at(&p, 0);
        if packet != self.last_packet {
            self.last_packet = packet;
            self.last_packet_at = now;
        }
        let frame = if now - self.last_packet_at < STALE_MS { map(&p, &g, &s, &mut self.stage) } else { None };
        let Some(frame) = frame else {
            let end = self.end_ride();
            if end.is_none() && !(self.is_game_running)() {
                self.pages.close();
            }
            return end;
        };
        self.connection.set(true);
        self.last_frame = Some(frame.clone());
        Some(frame)
    }
}

impl RallyStageSource for AcrSharedMemoryReader {
    fn times_stages(&self) -> bool {
        true
    }

    /// ACR does not fill the damage fields (yet).
    fn reports_damage(&self) -> bool {
        false
    }
}
impl TelemetryReader for AcrSharedMemoryReader {
    fn game_name(&self) -> &'static str {
        "Assetto Corsa Rally"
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
        map(&p, &g, &s, &mut AcrStageState::new()).is_some()
    }

    fn disconnect(&mut self) {
        self.pages.close();
        self.last_frame = None;
        self.stage.reset();
        self.connection.set(false);
    }

    fn read_telemetry(&mut self) -> Option<TelemetryData> {
        self.read_at(tick_ms())
    }
}

impl Drop for AcrSharedMemoryReader {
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
        fn new() -> Self {
            let mut p = Page::new(ACR_PHYSICS_BYTES);
            p.i32(0, 900).f32(P_GAS, 0.75).f32(P_BRAKE, 0.25).i32(P_GEAR, 3).i32(P_RPM, 5200).f32(P_STEER, 1.5);
            p.f32(P_SPEED, -72.0).f32s(P_VELOCITY, &[10.0, 0.5, 17.0]).f32s(P_ACC_G, &[1.0, 0.0, -0.5]);
            p.f32s(P_WHEEL_LOAD, &[3000.0, 3100.0, 3200.0, 3300.0]).f32s(P_PRESSURE, &[26.0, 26.1, 25.0, 25.1]);
            p.f32s(P_WHEEL_SPEED, &[60.0, 61.0, 62.0, 63.0]).f32s(P_CAMBER, &[std::f32::consts::PI / 90.0, 0.0, 0.0, 0.0]);
            p.f32s(P_SUSPENSION, &[0.01, 0.02, 0.03, 0.04]).f32(P_HEADING, 1.5).f32(P_PITCH, 0.02).f32(P_ROLL, -0.03);
            p.f32(P_AIR_TEMP, 288.15).f32(P_ROAD_TEMP, 0.0).f32s(P_LOCAL_ANGULAR_VEL, &[0.1, 0.4, -0.1]);
            p.f32(P_FINAL_FF, -1.25);
            p.f32s(P_BRAKE_TEMP, &[573.15, 573.15, 473.15, 0.0]).f32(P_CLUTCH, 0.25);
            p.f32s(P_LOCAL_VELOCITY, &[0.3, 0.0, 20.0]).i32(P_MAX_RPM, 7500).f32s(P_ALIGNING_TORQUE, &[10.0, 11.0, 12.0, 13.0]);
            p.f32s(P_SLIP_ANGLE, &[0.05, 0.06, 0.02, 0.03]).f32s(P_TYRE_TEMP, &[323.15, 323.15, 313.15, 313.15]).f32(P_WATER_TEMP, 363.15);
            let mut g = Page::new(ACR_GRAPHICS_BYTES);
            g.i32(G_PACKET, 100).wide(G_CLOCK, 15, "00:00.000").f32(G_DISTANCE, 250.0).f32s(G_CAR_POSITION, &[100.0, 12.0, -250.0]);
            let mut s = Page::new(ACR_STATIC_BYTES);
            s.wide(S_CAR, 33, "lancia_stratos").wide(S_TRACK, 33, "Wales Cwmbiga").f32(S_SPLINE_LENGTH, 8200.0);
            Pages { p, g, s }
        }

        /// The next graphics frame: the clock as text and the distance driven.
        fn at(&mut self, clock: &str, distance: f32) -> &mut Self {
            let next = i32_at(&self.g.0, G_PACKET) + 1;
            self.g.i32(G_PACKET, next).wide(G_CLOCK, 15, clock).f32(G_DISTANCE, distance);
            self
        }

        fn map(&self, stage: &mut AcrStageState) -> Option<TelemetryData> {
            map(&self.p.0, &self.g.0, &self.s.0, stage)
        }
    }

    #[test]
    fn the_pages_are_read_up_to_the_last_field() {
        assert_eq!((P_WATER_TEMP + 4, P_TYRE_TEMP + 16), (716, P_WATER_TEMP));
        assert_eq!((G_CAR_POSITION + 12, S_SPLINE_LENGTH + 4), (ACR_GRAPHICS_BYTES, ACR_STATIC_BYTES));
        assert_eq!((ACR_PHYSICS_BYTES, ACR_GRAPHICS_BYTES, ACR_STATIC_BYTES), (720, 268, 524));
        // currentTime is the first of the four clock texts, after packet, status and session.
        assert_eq!(G_CLOCK, 12);
    }

    #[test]
    fn every_field_lands_where_the_csharp_puts_it() {
        let mut pages = Pages::new();
        pages.at("01:05.500", 900.0);
        let t = pages.map(&mut AcrStageState::new()).unwrap();
        assert_eq!((t.sequence_number, t.game_state, t.session_state, t.race_state), (900, GameState::IngamePlaying, SessionState::TimeAttack, RaceState::Racing));
        assert_eq!((t.track_name.as_str(), t.car_name.as_str(), t.car_class.as_str(), t.track_length), ("Wales Cwmbiga", "lancia_stratos", "Rally", 8200.0));
        assert_eq!((t.position, t.num_participants, t.laps_completed, t.current_lap), (1, 1, 0, 1));
        // Joined halfway (the clock was already past two seconds): the distance counts from zero.
        assert_eq!((t.lap_distance, t.current_lap_time, t.last_lap_time), (900.0, 65.5, -1.0));
        assert_eq!((t.best_lap_time, t.personal_best_lap_time, t.world_best_lap_time, t.sector1_time), (-1.0, -1.0, -1.0, -1.0));
        // Inputs clamped, the speed without its sign.
        assert_eq!((t.throttle, t.brake, t.steering, t.clutch, t.speed), (0.75, 0.25, 1.0, 0.75, 20.0));
        assert_eq!((t.rpm, t.max_rpm, t.gear), (5200.0, 7500.0, 2));
        // Kelvin to Celsius; zero stays zero.
        assert!((t.water_temp - 90.0).abs() < 1e-3 && (t.ambient_temp - 15.0).abs() < 1e-3);
        assert_eq!(t.track_temp, 0.0);
        assert!((t.brake_temp[0] - 300.0).abs() < 1e-3 && (t.brake_temp[2] - 200.0).abs() < 1e-3);
        assert_eq!(t.brake_temp[3], 0.0);
        assert!((t.tyre_temp[0] - 50.0).abs() < 1e-3 && (t.tyre_temp[3] - 40.0).abs() < 1e-3);
        assert_eq!((t.tyre_temp_left, t.tyre_temp_center, t.tyre_temp_right), (t.tyre_temp, t.tyre_temp, t.tyre_temp));
        assert_eq!((t.world_position, t.world_velocity), ([100.0, 12.0, -250.0], [10.0, 0.5, 17.0]));
        assert_eq!((t.local_velocity, t.angular_velocity), ([0.3, 0.0, -20.0], [0.1, 0.4, -0.1]));
        assert_eq!(t.steering_force_raw, -1.25);
        assert!(t.steering_force_output.is_nan());
        assert_eq!((t.local_acceleration, t.orientation), ([9.81, 0.0, 0.5 * 9.81], [0.02, 1.5, -0.03]));
        assert_eq!((t.tyre_pressure, t.tyre_rps, t.suspension_travel), ([26.0, 26.1, 25.0, 25.1], [60.0, 61.0, 62.0, 63.0], [0.01, 0.02, 0.03, 0.04]));
        assert_eq!((t.tyre_slip_angle, t.tyre_load), (Some([0.05, 0.06, 0.02, 0.03]), Some([3000.0, 3100.0, 3200.0, 3300.0])));
        assert!((t.tyre_camber.unwrap()[0] - 2.0).abs() < 1e-4);
        assert_eq!(t.tyre_aligning_torque, Some([10.0, 11.0, 12.0, 13.0]));
        let replay = t.replay.unwrap();
        // The status the game leaves at zero proves neither live nor replay.
        assert_eq!((replay.active, replay.position_seconds, replay.focus_id.as_str()), (None, Some(65.5), "acr:lancia_stratos"));
        assert_eq!(replay.focus_world_position, Some([100.0, 12.0, -250.0]));
    }

    #[test]
    fn nobody_in_the_car_or_a_short_page_gives_no_frame() {
        let mut pages = Pages::new();
        let mut stage = AcrStageState::new();
        assert!(map(&pages.p.0[..ACR_PHYSICS_BYTES - 1], &pages.g.0, &pages.s.0, &mut stage).is_none());
        assert!(map(&pages.p.0, &pages.g.0[..ACR_GRAPHICS_BYTES - 1], &pages.s.0, &mut stage).is_none());
        assert!(map(&pages.p.0, &pages.g.0, &pages.s.0[..ACR_STATIC_BYTES - 1], &mut stage).is_none());
        pages.p.i32(P_MAX_RPM, 0);
        assert!(pages.map(&mut stage).is_none());
        // Names the game leaves empty, a status a later build may fill.
        let mut pages = Pages::new();
        pages.s.wide(S_CAR, 33, "").wide(S_TRACK, 33, "").f32(S_SPLINE_LENGTH, 50.0);
        pages.g.i32(G_STATUS, 1);
        let t = pages.map(&mut stage).unwrap();
        assert_eq!((t.track_name.as_str(), t.car_name.as_str(), t.track_length, t.game_state), ("ACR stage", "ACR car", 0.0, GameState::IngameReplay));
        assert_eq!(t.replay.unwrap().active, Some(true));
        pages.g.i32(G_STATUS, 2);
        assert_eq!(pages.map(&mut stage).unwrap().replay.unwrap().active, Some(false));
        pages.g.i32(G_STATUS, 3);
        assert_eq!(pages.map(&mut stage).unwrap().game_state, GameState::IngamePaused);
    }

    #[test]
    fn a_stage_from_the_start_line_to_the_stop_control() {
        let mut pages = Pages::new();
        let mut stage = AcrStageState::new();
        // Driving to the start line: the clock at zero, no distance on the stage.
        let waiting = pages.map(&mut stage).unwrap();
        assert_eq!((waiting.lap_distance, waiting.current_lap_time, waiting.laps_completed), (0.0, 0.0, 0));

        // The clock has just started at 20 m/s: the start was half a second, 10 m, ago.
        pages.at("00:00.500", 260.0);
        let started = pages.map(&mut stage).unwrap();
        assert_eq!((started.lap_distance, started.current_lap_time), (10.0, 0.5));
        assert!(!stage.joined_late);
        pages.at("05:00.000", 6250.0);
        assert_eq!(pages.map(&mut stage).unwrap().lap_distance, 6000.0);

        // The finish: the clock stands still while the car rolls on. A few metres are not the finish yet...
        pages.at("05:00.000", 6254.0);
        let rolling = pages.map(&mut stage).unwrap();
        assert_eq!((rolling.laps_completed, rolling.last_lap_time), (0, -1.0));
        // ...more than five are.
        pages.at("05:00.000", 6256.0);
        let finished = pages.map(&mut stage).unwrap();
        assert_eq!((finished.laps_completed, finished.current_lap, finished.last_lap_time, finished.current_lap_time), (1, 2, 300.0, 300.0));
        pages.at("05:00.000", 6400.0);
        assert_eq!(pages.map(&mut stage).unwrap().current_lap_time, 300.0);

        // Started again: the clock back at zero, and the next stage counts afresh.
        pages.at("00:00.000", 240.0);
        let again = pages.map(&mut stage).unwrap();
        assert_eq!((again.laps_completed, again.lap_distance), (0, 0.0));
        assert!(stage.start_distance.is_nan());
        pages.at("00:01.000", 270.0);
        assert_eq!(pages.map(&mut stage).unwrap().lap_distance, 20.0);
    }

    #[test]
    fn a_standing_clock_without_a_new_frame_or_a_clock_that_jumps_back() {
        let mut pages = Pages::new();
        let mut stage = AcrStageState::new();
        pages.at("00:01.000", 270.0);
        pages.map(&mut stage);
        // The same graphics frame read twice (the game renders slower than PitCrew reads): no finish.
        pages.g.f32(G_DISTANCE, 300.0);
        assert_eq!(pages.map(&mut stage).unwrap().laps_completed, 0);
        // The clock more than a second back: a new start, joined at once.
        pages.at("01:00.000", 1500.0);
        pages.map(&mut stage);
        pages.at("00:30.000", 700.0);
        let restarted = pages.map(&mut stage).unwrap();
        assert!(stage.joined_late);
        assert_eq!(restarted.lap_distance, 700.0);
    }

    #[test]
    fn clock_texts() {
        assert_eq!(parse_clock("08:40.467"), 8.0 * 60.0 + 40.467);
        assert_eq!(parse_clock("1:02:03.5"), 3723.5);
        assert_eq!(parse_clock(" 12.5 "), 12.5);
        assert_eq!(parse_clock(""), 0.0);
        assert_eq!(parse_clock("--:--.---"), 0.0);
        assert_eq!(parse_clock("1:2:3:4"), 0.0);
        assert_eq!(parse_clock("-1:30"), 0.0);
        assert_eq!(parse_clock("1,5"), 0.0);
        // A text that is no time gives no replay position.
        let mut pages = Pages::new();
        pages.at("--:--.---", 300.0);
        assert_eq!(pages.map(&mut AcrStageState::new()).unwrap().replay.unwrap().position_seconds, None);
    }

    #[test]
    fn without_a_game_there_is_no_frame() {
        let name = format!("PitCrewRustTest_{}_no_acr", std::process::id());
        let mut reader = AcrSharedMemoryReader::with_source([&name, &name, &name], Box::new(|| false));
        assert_eq!(reader.game_name(), "Assetto Corsa Rally");
        assert!(reader.times_stages() && !reader.reports_damage());
        assert!(reader.read_telemetry().is_none() && !reader.try_connect());
        let mut reader = AcrSharedMemoryReader::with_source([&name, &name, &name], Box::new(|| true));
        assert!(reader.read_telemetry().is_none() && !reader.try_connect());
    }

    #[cfg(windows)]
    #[test]
    fn reads_the_three_maps_and_ends_the_ride_when_the_packet_stands_still() {
        use crate::shared_memory::shared_memory_map::test_map::TestMap;
        use std::sync::{Arc, Mutex};

        let made = [
            TestMap::create("acr_p", ACR_PHYSICS_BYTES),
            TestMap::create("acr_g", ACR_GRAPHICS_BYTES),
            TestMap::create("acr_s", ACR_STATIC_BYTES),
        ];
        let mut pages = Pages::new();
        pages.at("00:10.000", 400.0);
        made[0].write(0, &pages.p.0);
        made[1].write(0, &pages.g.0);
        made[2].write(0, &pages.s.0);

        let heard = Arc::new(Mutex::new(Vec::new()));
        let sink = heard.clone();
        let mut reader = AcrSharedMemoryReader::with_source([&made[0].name, &made[1].name, &made[2].name], Box::new(|| true));
        reader.set_connection_changed(Some(Box::new(move |connected| sink.lock().unwrap().push(connected))));
        assert!(reader.try_connect());

        let first = reader.read_at(1_000).unwrap();
        assert!(reader.is_connected());
        assert_eq!((first.track_name.as_str(), first.speed, first.current_lap_time), ("Wales Cwmbiga", 20.0, 10.0));
        // The pause menu: the packet stands still, the ride goes on for ten seconds.
        assert!(reader.read_at(10_999).is_some());
        let end = reader.read_at(11_000).unwrap();
        assert_eq!((end.game_state, end.speed, end.replay), (GameState::FrontEnd, 0.0, None));
        assert!(!reader.is_connected());
        assert!(reader.read_at(11_050).is_none());
        // Out of the car: no frame either.
        pages.p.i32(0, 901).i32(P_MAX_RPM, 0);
        made[0].write(0, &pages.p.0);
        assert!(reader.read_at(11_100).is_none());
        assert_eq!(*heard.lock().unwrap(), [true, false]);
    }
}
