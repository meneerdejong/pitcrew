//! Port of `SharedMemory/RbrUdpReader.cs`.

use super::bytes::{f32_at, i32_at, u32_at};
use super::dirt_rally2::RallyStageSource;
use super::{process_check, ConnectionChanged, ConnectionState, GameRunningCheck, InvalidFrame, TelemetryReader, UdpLatestReceiver};
use crate::models::{GameState, RaceState, ReplayTelemetry, SessionState, TelemetryData, TrackLimitTelemetry, WheelTrackTelemetry};
use std::collections::BTreeMap;
use std::time::{SystemTime, UNIX_EPOCH};

pub const DEFAULT_PORT: u16 = 6777;
pub const PACKET_SIZE: usize = 664;
/// The game's processes, without .exe.
pub const PROCESS_NAMES: [&str; 2] = ["RichardBurnsRally_SSE", "RichardBurnsRally"];

const SILENCE_MS: i64 = 10000;

/// What the reader remembers between packets: the length of the stage (the largest distance to the end) and the
/// final time, because after the finish the clock in the packet simply runs on.
#[derive(Debug, Clone, PartialEq)]
pub struct RbrStageState {
    pub stage_index: i32,
    pub length: f32,
    pub finish_time: f32,
    /// The SDK does not explain the dampers' damage_. A new car should give 0; when all four are at 1, it is the
    /// health and it is turned around. `None` as long as that cannot be said: then it counts as damage, as the name
    /// says.
    pub damper_health: Option<bool>,
}

impl Default for RbrStageState {
    fn default() -> Self {
        Self { stage_index: -1, length: f32::NAN, finish_time: f32::NAN, damper_health: None }
    }
}

impl RbrStageState {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn reset(&mut self) {
        *self = Self::default();
    }
}

/// Offsets (bytes) by the SDK header.
mod offset {
    pub const STAGE_INDEX: usize = 4;
    pub const PROGRESS: usize = 8;
    pub const RACE_TIME: usize = 12;
    pub const DISTANCE_TO_END: usize = 20;
    pub const STEERING: usize = 24;
    pub const THROTTLE: usize = 28;
    pub const BRAKE: usize = 32;
    pub const HANDBRAKE: usize = 36;
    pub const CLUTCH: usize = 40;
    pub const GEAR: usize = 44;
    pub const CAR_INDEX: usize = 56;
    pub const SPEED: usize = 60;
    pub const POS_X: usize = 64;
    pub const ROLL: usize = 76;
    pub const PITCH: usize = 80;
    pub const YAW: usize = 84;
    pub const VELOCITIES: usize = 88;
    pub const ACCELERATIONS: usize = 112;
    pub const RPM: usize = 136;
    pub const COOLANT: usize = 144;
    pub const SUSPENSION: usize = 152;
    pub const SUSPENSION_SIZE: usize = 128;
    // Within one suspension: dampers, brake disc and tyre.
    pub const S_DAMPER_DAMAGE: usize = 24;
    pub const S_BRAKE_TEMPERATURE: usize = 36;
    pub const S_TYRE_PRESSURE: usize = 44;
    pub const S_TYRE_TEMPERATURE: usize = 48;
    pub const S_TYRE_SEGMENTS: usize = 64;
}

/// Reads Richard Burns Rally through the UDP telemetry of the NGP plugin (RallySimFans). The layout comes from the
/// SDK that ships with the plugin: Plugins\NGP\sdk\rbr.telemetry.data.TelemetryData.h, "#pragma pack(1)", 664 bytes.
/// Switching on: in RichardBurnsRally.ini under [NGP] udpTelemetry=1, and our address in udpTelemetryEndpoints (a
/// list, so next to another program that already listens). PitCrew listens on 127.0.0.1:6777; 6776 is the default
/// other programs (SimHub) already use.
///
/// Names of stage or car are not in it, only numbers: "RBR stage 41". Temperatures are in kelvin.
pub struct RbrUdpReader {
    receiver: UdpLatestReceiver,
    is_game_running: GameRunningCheck,
    stage: RbrStageState,
    connection: ConnectionState,
    last_frame: Option<TelemetryData>,
}

impl Default for RbrUdpReader {
    fn default() -> Self {
        Self::new()
    }
}

impl RbrUdpReader {
    pub fn new() -> Self {
        Self::with_port(DEFAULT_PORT)
    }

    pub fn with_port(port: u16) -> Self {
        Self::with_source(port, Box::new(Self::is_game_process_running))
    }

    /// For tests: replaces the process check.
    pub fn with_source(port: u16, is_game_running: GameRunningCheck) -> Self {
        Self {
            receiver: UdpLatestReceiver::new(port, PACKET_SIZE, "RBR"),
            is_game_running,
            stage: RbrStageState::new(),
            connection: ConnectionState::new(),
            last_frame: None,
        }
    }

    /// How the damper damage is read: "damage", "health" (turned around) or "unknown". For the log.
    pub fn damper_reading(&self) -> &'static str {
        match self.stage.damper_health {
            Some(true) => "health",
            Some(false) => "damage",
            None => "unknown",
        }
    }

    pub fn port(&self) -> u16 {
        self.receiver.port()
    }

    pub fn last_connect_error(&self) -> Option<&str> {
        self.receiver.last_error()
    }

    pub fn is_game_process_running() -> bool {
        process_check::any_running(PROCESS_NAMES)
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

    /// Turns a packet into `TelemetryData` (AMS2's form). `observed_at_utc`: the wall clock of this packet, seconds
    /// since the Unix epoch.
    pub fn map(data: &[u8], stage: &mut RbrStageState, observed_at_utc: f64) -> Result<TelemetryData, InvalidFrame> {
        use offset::*;

        if data.len() < PACKET_SIZE {
            return Err(InvalidFrame("RBR packet is shorter than the 664-byte NGP SDK layout"));
        }
        let bytes = &data[..PACKET_SIZE];
        let i = |o: usize| i32_at(bytes, o);
        let raw = |o: usize| f32_at(bytes, o);
        let f = |o: usize| {
            let v = raw(o);
            if v.is_finite() {
                v
            } else {
                0.0
            }
        };
        let celsius = |kelvin: f32| if kelvin > 0.0 { (kelvin - 273.15).max(0.0) } else { 0.0 };

        let stage_index = i(STAGE_INDEX);
        let progress = f(PROGRESS);
        let race_time = f(RACE_TIME);
        let to_end = f(DISTANCE_TO_END);
        if stage_index != stage.stage_index {
            stage.reset();
            stage.stage_index = stage_index;
        }
        // Started again: the clock is (almost) at zero again.
        if !stage.finish_time.is_nan() && race_time < stage.finish_time - 1.0 {
            stage.finish_time = f32::NAN;
        }
        // progress_ is not a distance (measured 30-09: 564 at the end of a stage of 6.2 km, not linear); the
        // distance to the end is (m). The length is the largest distance to the end (at the start).
        if to_end > 0.0 && (stage.length.is_nan() || to_end > stage.length) {
            stage.length = to_end;
        }
        let distance = if stage.length.is_nan() { 0.0 } else { (stage.length - to_end.max(0.0)).max(0.0) };
        let finished = progress > 50.0 && to_end <= 0.0;
        if finished && stage.finish_time.is_nan() {
            stage.finish_time = race_time;
        }

        // Speed: from the velocity vector (m/s); the speed value is km/h or mph, by the setting.
        let (surge, sway, heave) = (f(VELOCITIES), f(VELOCITIES + 4), f(VELOCITIES + 8));
        let mut speed = (surge * surge + sway * sway + heave * heave).sqrt();
        if speed < 0.1 {
            speed = f(SPEED).abs() / 3.6;
        }

        let gear = i(GEAR);
        let car_index = i(CAR_INDEX);
        let world_position = [f(POS_X), f(POS_X + 4), f(POS_X + 8)];
        let mut t = TelemetryData {
            sequence_number: u32_at(bytes, 0),
            game_state: GameState::IngamePlaying,
            session_state: SessionState::TimeAttack,
            race_state: RaceState::Racing,
            track_name: format!("RBR stage {stage_index}"),
            car_name: format!("RBR car {car_index}"),
            car_class: "Rally".to_owned(),
            track_length: if stage.length.is_nan() { 0.0 } else { stage.length },
            position: 1,
            num_participants: 1,
            laps_completed: if stage.finish_time.is_nan() { 0 } else { 1 },
            current_lap: if stage.finish_time.is_nan() { 1 } else { 2 },
            lap_distance: distance,
            current_lap_time: race_time,
            last_lap_time: if stage.finish_time.is_nan() { -1.0 } else { stage.finish_time },
            best_lap_time: -1.0,
            personal_best_lap_time: -1.0,
            world_best_lap_time: -1.0,
            sector1_time: -1.0,
            sector2_time: -1.0,
            sector3_time: -1.0,
            steering: f(STEERING).clamp(-1.0, 1.0),
            throttle: f(THROTTLE).clamp(0.0, 1.0),
            brake: f(BRAKE).clamp(0.0, 1.0),
            handbrake: f(HANDBRAKE).clamp(0.0, 1.0),
            clutch: f(CLUTCH).clamp(0.0, 1.0),
            // RBR counts 0 = reverse, 1 = neutral, 2 = first gear.
            gear: if gear <= 0 { -1 } else { gear - 1 },
            speed,
            rpm: f(RPM),
            water_temp: celsius(f(COOLANT)),
            world_position,
            orientation: [f(PITCH), f(YAW), f(ROLL)],
            // AMS2's axes: +x left, +y up, +z backwards.
            local_velocity: [sway, heave, -surge],
            local_acceleration: [f(ACCELERATIONS + 4), f(ACCELERATIONS + 8), -f(ACCELERATIONS)],
            ..Default::default()
        };
        // Suspensions in the packet: LF, RF, LB, RB = PitCrew FL FR RL RR.
        let damper: [f32; 4] = std::array::from_fn(|w| f(SUSPENSION + w * SUSPENSION_SIZE + S_DAMPER_DAMAGE).clamp(0.0, 1.0));
        if stage.damper_health.is_none() {
            if damper.iter().all(|&d| d >= 0.99) {
                stage.damper_health = Some(true);
            } else if race_time > 0.0 && race_time < 2.0 && damper.iter().all(|&d| d <= 0.01) {
                stage.damper_health = Some(false);
            }
        }
        for w in 0..4 {
            let s = SUSPENSION + w * SUSPENSION_SIZE;
            t.suspension_damage[w] = if stage.damper_health == Some(true) { 1.0 - damper[w] } else { damper[w] };
            t.brake_temp[w] = celsius(f(s + S_BRAKE_TEMPERATURE));
            t.tyre_pressure[w] = f(s + S_TYRE_PRESSURE);
            t.tyre_temp[w] = celsius(f(s + S_TYRE_TEMPERATURE));
            t.tyre_temp_center[w] = t.tyre_temp[w];
            let mut wear = 0.0;
            for segment in 0..8 {
                wear += f(s + S_TYRE_SEGMENTS + segment * 8 + 4);
            }
            t.tyre_wear[w] = (wear / 8.0).clamp(0.0, 1.0);
        }
        t.track_limits = Some(Box::new(read_source_channels(bytes, observed_at_utc, stage_index, car_index)));
        t.replay = Some(ReplayTelemetry {
            // NGP's 664-byte wire layout has no replay-mode flag, and its current documented provider emits only in
            // GAME mode. These same-packet observations do not make an RBR replay feed available; that needs
            // another source.
            active: None,
            position_seconds: (raw(RACE_TIME).is_finite() && race_time >= 0.0).then_some(race_time as f64),
            timeline_id: format!("rbr-stage:{stage_index}"),
            focus_id: format!("rbr-car:{car_index}"),
            focus_world_position: Some(world_position),
            vehicle_telemetry_available: [POS_X, POS_X + 4, POS_X + 8, VELOCITIES, VELOCITIES + 4, VELOCITIES + 8]
                .iter()
                .all(|&o| raw(o).is_finite()),
            inputs_available: [STEERING, THROTTLE, BRAKE].iter().all(|&o| raw(o).is_finite()),
            // Wheel temperatures and wear are present; wheel angular speed is not. No lock-up diagnosis from zeroes.
            wheel_telemetry_available: false,
            ..Default::default()
        });
        Ok(t)
    }
}

const RAW_FLOAT_FIELDS: [(&str, usize); 22] = [
    ("stage_.progress_", 8),
    ("stage_.raceTime_", 12),
    ("stage_.driveLineLocation_", 16),
    ("stage_.distanceToEnd_", 20),
    ("control_.footbrakePressure_", 48),
    ("control_.handbrakePressure_", 52),
    ("car_.speed_", 60), // kph or mph according to the game's setting; no guessed conversion here.
    ("car_.velocities_.surge_", 88),
    ("car_.velocities_.sway_", 92),
    ("car_.velocities_.heave_", 96),
    ("car_.velocities_.roll_", 100),
    ("car_.velocities_.pitch_", 104),
    ("car_.velocities_.yaw_", 108),
    ("car_.accelerations_.surge_", 112),
    ("car_.accelerations_.sway_", 116),
    ("car_.accelerations_.heave_", 120),
    ("car_.accelerations_.roll_", 124),
    ("car_.accelerations_.pitch_", 128),
    ("car_.accelerations_.yaw_", 132),
    ("car_.engine_.radiatorCoolantTemperature_", 140),
    ("car_.engine_.engineCoolantTemperature_", 144),
    ("car_.engine_.engineTemperature_", 148),
];

const RAW_WHEEL_FLOATS: [(&str, usize); 14] = [
    ("springDeflection_", 0),
    ("rollbarForce_", 4),
    ("springForce_", 8),
    ("damperForce_", 12),
    ("strutForce_", 16),
    ("damper_.damage_", 24),
    ("damper_.pistonVelocity_", 28),
    ("wheel_.brakeDisk_.layerTemperature_", 32),
    ("wheel_.brakeDisk_.temperature_", 36),
    ("wheel_.brakeDisk_.wear_", 40),
    ("wheel_.tire_.pressure_", 44),
    ("wheel_.tire_.temperature_", 48),
    ("wheel_.tire_.carcassTemperature_", 52),
    ("wheel_.tire_.treadTemperature_", 56),
];

fn read_source_channels(bytes: &[u8], observed_at_utc: f64, stage_id: i32, car_id: i32) -> TrackLimitTelemetry {
    use offset::*;

    let raw = |channels: &mut BTreeMap<String, f64>, name: &str, offset: usize| {
        let value = f32_at(bytes, offset);
        if value.is_finite() {
            channels.insert(name.to_owned(), value as f64);
        }
    };
    let race_time = f32_at(bytes, RACE_TIME);
    let mut result = TrackLimitTelemetry {
        source: "RBR NGP UDP".to_owned(),
        source_version: "TelemetryData pack(1), 664 bytes".to_owned(),
        observed_at_utc,
        source_sequence: Some(u32_at(bytes, 0) as i64),
        source_time_seconds: race_time.is_finite().then_some(race_time as f64),
        track_id: stage_id.to_string(),
        car_id: car_id.to_string(),
        // This wire format has no legal boundary, surface validity, lap validity or cut verdict.
        ..Default::default()
    };
    result.channels.insert("stage_.index_".to_owned(), stage_id as f64);
    result.channels.insert("car_.index_".to_owned(), car_id as f64);
    for (name, offset) in RAW_FLOAT_FIELDS {
        raw(&mut result.channels, name, offset);
    }
    for wheel_index in 0..4 {
        let offset = SUSPENSION + wheel_index * SUSPENSION_SIZE;
        let mut wheel = WheelTrackTelemetry::default();
        for (name, field) in RAW_WHEEL_FLOATS {
            raw(&mut wheel.channels, name, offset + field);
        }
        wheel.channels.insert("helperSpringIsActive_".to_owned(), i32_at(bytes, offset + 20) as f64);
        wheel.channels.insert("wheel_.tire_.currentSegment_".to_owned(), u32_at(bytes, offset + 60) as f64);
        for segment in 0..8 {
            raw(&mut wheel.channels, &format!("wheel_.tire_.segment{}_.temperature_", segment + 1), offset + S_TYRE_SEGMENTS + segment * 8);
            raw(&mut wheel.channels, &format!("wheel_.tire_.segment{}_.wear_", segment + 1), offset + S_TYRE_SEGMENTS + segment * 8 + 4);
        }
        result.wheels.push(wheel);
    }
    result
}

impl TelemetryReader for RbrUdpReader {
    fn game_name(&self) -> &'static str {
        "Richard Burns Rally"
    }

    fn is_connected(&self) -> bool {
        self.connection.is_connected()
    }

    fn set_connection_changed(&mut self, handler: Option<ConnectionChanged>) {
        self.connection.set_handler(handler);
    }

    fn try_connect(&mut self) -> bool {
        if !self.receiver.ensure_open() {
            return false;
        }
        let (data, age) = self.receiver.latest();
        data.is_some() && age < SILENCE_MS
    }

    fn disconnect(&mut self) {
        self.receiver.close();
        self.last_frame = None;
        self.stage.reset();
        self.connection.set(false);
    }

    fn read_telemetry(&mut self) -> Option<TelemetryData> {
        if !self.receiver.is_open() && (!(self.is_game_running)() || !self.receiver.ensure_open()) {
            return None;
        }
        let data = match self.receiver.latest() {
            (Some(data), age) if age < SILENCE_MS => data,
            _ => {
                let end = self.end_ride();
                if end.is_none() && !(self.is_game_running)() {
                    self.receiver.close();
                }
                return end;
            }
        };
        self.connection.set(true);
        let observed_at_utc = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0.0, |since| since.as_secs_f64());
        // The receiver drops packets shorter than the layout, so this always maps.
        let frame = Self::map(&data, &mut self.stage, observed_at_utc).ok()?;
        self.last_frame = Some(frame.clone());
        Some(frame)
    }
}

impl RallyStageSource for RbrUdpReader {
    fn times_stages(&self) -> bool {
        true
    }

    /// Damage to the dampers.
    fn reports_damage(&self) -> bool {
        true
    }
}

impl Drop for RbrUdpReader {
    fn drop(&mut self) {
        self.disconnect();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::net::{Ipv4Addr, UdpSocket};
    use std::time::Duration;

    fn f(p: &mut [u8], offset: usize, value: f32) {
        p[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
    }

    fn i(p: &mut [u8], offset: usize, value: i32) {
        p[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
    }

    fn map(p: &[u8], stage: &mut RbrStageState) -> TelemetryData {
        RbrUdpReader::map(p, stage, 3.0).unwrap()
    }

    /// The stage of tools/modes-sim (case 26).
    #[test]
    fn a_stage_from_the_start_over_the_finish_to_a_restart() {
        let mut p = vec![0u8; PACKET_SIZE];
        let mut stage = RbrStageState::new();
        // progress_ (8) is not a distance; the distance is the length minus the distance to the end (20).
        f(&mut p, 152 + 24, 0.3); // damper damage LF and RB
        f(&mut p, 536 + 24, 0.9);
        i(&mut p, 4, 41);
        f(&mut p, 8, 0.1);
        f(&mut p, 12, 0.2);
        f(&mut p, 20, 6234.5);
        let start = map(&p, &mut stage);
        assert_eq!((start.lap_distance, start.track_length, start.laps_completed, start.last_lap_time), (0.0, 6234.5, 0, -1.0));
        f(&mut p, 8, 110.7);
        f(&mut p, 12, 88.8);
        f(&mut p, 20, 5000.0);
        i(&mut p, 44, 3); // third position = second gear
        f(&mut p, 88, 25.0); // 25 m/s
        f(&mut p, 152 + 48, 353.15); // tyre LF 80 °C (kelvin)
        let t = map(&p, &mut stage);
        // Stage, distance, time
        assert_eq!((t.track_name.as_str(), t.lap_distance, t.current_lap_time), ("RBR stage 41", 1234.5, 88.8));
        assert_eq!((t.car_name.as_str(), t.car_class.as_str()), ("RBR car 0", "Rally"));
        // Length = distance to the end at the start
        assert!((t.track_length - 6234.5).abs() < 0.01);
        assert!(t.gear == 2 && (t.speed - 25.0).abs() < 0.01);
        // Damper damage per wheel, temperature in °C
        assert_eq!((t.suspension_damage[0], t.suspension_damage[3]), (0.3, 0.9));
        assert!((t.tyre_temp[0] - 80.0).abs() < 0.01 && t.tyre_temp_center[0] == t.tyre_temp[0] && t.tyre_temp[1] == 0.0);
        assert_eq!((t.game_state, t.session_state, t.race_state), (GameState::IngamePlaying, SessionState::TimeAttack, RaceState::Racing));
        // Forward is -z
        assert_eq!(t.local_velocity, [0.0, 0.0, -25.0]);
        // 0 is reverse
        i(&mut p, 44, 0);
        assert_eq!(map(&p, &mut stage).gear, -1);
        i(&mut p, 44, 1);
        assert_eq!(map(&p, &mut stage).gear, 0);
        // Over the finish: the final time fixed, the whole stage driven
        f(&mut p, 8, 560.0);
        f(&mut p, 20, 0.0);
        f(&mut p, 12, 300.0);
        let t = map(&p, &mut stage);
        assert_eq!((t.laps_completed, t.current_lap, t.last_lap_time, t.lap_distance), (1, 2, 300.0, 6234.5));
        // The clock runs on, the final time stays
        f(&mut p, 12, 305.0);
        let t = map(&p, &mut stage);
        assert_eq!((t.last_lap_time, t.current_lap_time), (300.0, 305.0));
        // A restart: not finished any more
        f(&mut p, 8, 1.0);
        f(&mut p, 20, 6233.5);
        f(&mut p, 12, 0.5);
        assert_eq!(map(&p, &mut stage).laps_completed, 0);
        // Dampers at 0.3 and 0.9 say nothing about the meaning
        assert_eq!(stage.damper_health, None);
        // Another stage: everything starts again
        i(&mut p, 4, 42);
        f(&mut p, 20, 900.0);
        let t = map(&p, &mut stage);
        assert_eq!((t.track_name.as_str(), t.track_length, stage.stage_index), ("RBR stage 42", 900.0, 42));

        // Dampers: when everything is at 1 on a new car, it is health and it is turned around.
        let mut fresh = RbrStageState::new();
        for w in 0..4 {
            f(&mut p, 152 + w * 128 + 24, 1.0);
        }
        let t = map(&p, &mut fresh);
        assert!(fresh.damper_health == Some(true) && t.suspension_damage == [0.0; 4]);
        f(&mut p, 152 + 24, 0.4);
        let t = map(&p, &mut fresh);
        assert!((t.suspension_damage[0] - 0.6).abs() < 0.001 && t.suspension_damage[1] == 0.0);
        // At the start 0 = damage, 0.3 stays 0.3
        let mut clean = RbrStageState::new();
        for w in 0..4 {
            f(&mut p, 152 + w * 128 + 24, 0.0);
        }
        map(&p, &mut clean);
        f(&mut p, 152 + 24, 0.3);
        let t = map(&p, &mut clean);
        assert!(clean.damper_health == Some(false) && (t.suspension_damage[0] - 0.3).abs() < 0.001);
    }

    #[test]
    fn units_axes_and_the_raw_channels() {
        let mut p = vec![0u8; PACKET_SIZE];
        p[..4].copy_from_slice(&77u32.to_le_bytes());
        i(&mut p, 4, 41);
        i(&mut p, 56, 5);
        f(&mut p, 12, 10.0);
        f(&mut p, 20, 1000.0);
        f(&mut p, 24, -1.5);
        f(&mut p, 28, 0.6);
        f(&mut p, 32, 1.5);
        f(&mut p, 36, 0.25);
        f(&mut p, 40, 0.5);
        f(&mut p, 60, 72.0); // km/h, used only when the car has no velocity
        for (axis, value) in [1.0, 2.0, 3.0].into_iter().enumerate() {
            f(&mut p, 64 + axis * 4, value);
        }
        f(&mut p, 76, 0.1); // roll
        f(&mut p, 80, 0.2); // pitch
        f(&mut p, 84, 0.3); // yaw
        f(&mut p, 112, 4.0); // surge
        f(&mut p, 116, 5.0); // sway
        f(&mut p, 120, 6.0); // heave
        f(&mut p, 136, 5500.0);
        f(&mut p, 144, 363.15);
        let rear_right = 152 + 3 * 128;
        f(&mut p, rear_right + 36, 573.15);
        f(&mut p, rear_right + 44, 180.0);
        f(&mut p, rear_right + 48, 200.0); // below freezing in kelvin: 0 °C at least
        for segment in 0..8 {
            f(&mut p, rear_right + 64 + segment * 8, 350.0);
            f(&mut p, rear_right + 64 + segment * 8 + 4, 0.5);
        }
        f(&mut p, rear_right + 64 + 4, f32::NAN);
        i(&mut p, rear_right + 20, 1);
        i(&mut p, rear_right + 60, 6);
        let mut stage = RbrStageState::new();
        let t = map(&p, &mut stage);
        assert_eq!((t.sequence_number, t.car_name.as_str()), (77, "RBR car 5"));
        assert_eq!((t.steering, t.throttle, t.brake, t.handbrake, t.clutch), (-1.0, 0.6, 1.0, 0.25, 0.5));
        assert!((t.speed - 20.0).abs() < 1e-4);
        assert_eq!((t.world_position, t.orientation), ([1.0, 2.0, 3.0], [0.2, 0.3, 0.1]));
        assert_eq!(t.local_acceleration, [5.0, 6.0, -4.0]);
        assert!(t.rpm == 5500.0 && (t.water_temp - 90.0).abs() < 0.01);
        assert!((t.brake_temp[3] - 300.0).abs() < 0.01 && t.tyre_pressure[3] == 180.0 && t.tyre_temp[3] == 0.0);
        // Seven segments at a half, one not a number
        assert_eq!(t.tyre_wear, [0.0, 0.0, 0.0, 3.5 / 8.0]);

        let replay = t.replay.unwrap();
        assert_eq!((replay.active, replay.position_seconds), (None, Some(10.0)));
        assert_eq!((replay.timeline_id.as_str(), replay.focus_id.as_str()), ("rbr-stage:41", "rbr-car:5"));
        assert_eq!(replay.focus_world_position, Some([1.0, 2.0, 3.0]));
        assert!(replay.vehicle_telemetry_available && replay.inputs_available && !replay.wheel_telemetry_available);

        let limits = t.track_limits.unwrap();
        assert_eq!((limits.source.as_str(), limits.source_version.as_str()), ("RBR NGP UDP", "TelemetryData pack(1), 664 bytes"));
        assert_eq!((limits.observed_at_utc, limits.source_sequence, limits.source_time_seconds), (3.0, Some(77), Some(10.0)));
        assert_eq!((limits.track_id.as_str(), limits.car_id.as_str()), ("41", "5"));
        assert_eq!((limits.channels["stage_.index_"], limits.channels["car_.index_"], limits.channels["car_.speed_"]), (41.0, 5.0, 72.0));
        assert_eq!(limits.channels.len(), 24);
        let wheel = &limits.wheels[3];
        assert_eq!((wheel.channels["helperSpringIsActive_"], wheel.channels["wheel_.tire_.currentSegment_"]), (1.0, 6.0));
        assert_eq!((wheel.channels["wheel_.tire_.pressure_"], wheel.channels["wheel_.tire_.segment8_.wear_"]), (180.0, 0.5));
        assert!(!wheel.channels.contains_key("wheel_.tire_.segment1_.wear_"));
        assert_eq!((wheel.channels.len(), limits.wheels[0].channels.len()), (14 + 2 + 15, 14 + 2 + 16));

        // Numbers that are not numbers: no clock, no claim that the car or the inputs are known.
        f(&mut p, 12, f32::NAN);
        f(&mut p, 64, f32::INFINITY);
        f(&mut p, 28, f32::NAN);
        let t = map(&p, &mut stage);
        let replay = t.replay.unwrap();
        assert_eq!((t.current_lap_time, t.world_position[0], t.throttle, replay.position_seconds), (0.0, 0.0, 0.0, None));
        assert!(!replay.vehicle_telemetry_available && !replay.inputs_available);
        assert_eq!(t.track_limits.unwrap().source_time_seconds, None);

        assert_eq!(
            RbrUdpReader::map(&p[..PACKET_SIZE - 1], &mut stage, 0.0),
            Err(InvalidFrame("RBR packet is shorter than the 664-byte NGP SDK layout"))
        );
    }

    /// Waits (at most two seconds) until `done` holds.
    fn wait_for(mut done: impl FnMut() -> bool) -> bool {
        for _ in 0..200 {
            if done() {
                return true;
            }
            std::thread::sleep(Duration::from_millis(10));
        }
        done()
    }

    #[test]
    fn packets_over_udp_become_frames() {
        for _ in 0..20 {
            let port = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap().local_addr().unwrap().port();
            let mut reader = RbrUdpReader::with_source(port, Box::new(|| true));
            assert!(reader.read_telemetry().is_none());
            if reader.last_connect_error().is_some() {
                continue; // another program took the port in between
            }
            assert_eq!((reader.game_name(), reader.port(), reader.damper_reading()), ("Richard Burns Rally", port, "unknown"));
            assert!(reader.times_stages() && reader.reports_damage() && !reader.try_connect());

            let mut p = vec![0u8; PACKET_SIZE];
            i(&mut p, 4, 41);
            f(&mut p, 12, 1.0);
            f(&mut p, 20, 6234.5);
            let sender = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();
            sender.connect((Ipv4Addr::LOCALHOST, port)).unwrap();
            sender.send(&p).unwrap();
            assert!(wait_for(|| reader.try_connect()));
            let first = reader.read_telemetry().unwrap();
            assert!(reader.is_connected());
            assert_eq!((first.track_name.as_str(), first.track_length, reader.damper_reading()), ("RBR stage 41", 6234.5, "damage"));
            assert!(first.track_limits.unwrap().observed_at_utc > 1_700_000_000.0);

            reader.disconnect();
            assert!(!reader.is_connected() && reader.damper_reading() == "unknown");
            return;
        }
        panic!("no free UDP port");
    }
}
