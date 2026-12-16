//! Port of `SharedMemory/DirtRally2UdpReader.cs`.

use super::bytes::f32_at;
use super::{process_check, ConnectionChanged, ConnectionState, GameRunningCheck, InvalidFrame, TelemetryReader, UdpLatestReceiver};
use crate::models::{GameState, RaceState, SessionState, TelemetryData, TrackLimitTelemetry, WheelTrackTelemetry};
use std::time::{SystemTime, UNIX_EPOCH};

/// A reader that times rally stages itself: time, distance and length of the stage are in the telemetry
/// (`current_lap_time`, `lap_distance`, `track_length`), and a finished stage is a completed "lap"
/// (`laps_completed`, `last_lap_time`). The C# `IRallyStageSource`.
pub trait RallyStageSource {
    /// A stage now (true), or laps as in rallycross (false: that is a race).
    fn times_stages(&self) -> bool;
    /// Does the game pass on damage? If not, the HUD says nothing about the state of the car.
    fn reports_damage(&self) -> bool;
}

/// What a game tells about the rally stage itself, besides time and distance: the co-driver and being put back on
/// the road. Only BeamNG (the rally missions, PCB5). The C# `IRallyCodriverSource`.
pub trait RallyCodriverSource {
    /// The last note the co-driver read out, e.g. "left 4 tightens"; empty without one.
    fn last_pacenote(&self) -> &str;
    /// Times put back on the road in this stage.
    fn recoveries(&self) -> i32;
}

pub const DEFAULT_PORT: u16 = 20777;
pub const PACKET_SIZE: usize = 264;
/// The game's process, without .exe.
pub const PROCESS_NAMES: [&str; 1] = ["dirtrally2"];

// Pause menu and loading screens: the game then sends nothing. Only after this long a silence is the ride over.
const SILENCE_MS: i64 = 10000;

/// How many floats the packet holds.
const SLOTS: usize = PACKET_SIZE / 4;

/// Field numbers in the packet (floats).
mod field {
    pub const RUN_TIME: usize = 0;
    pub const LAP_TIME: usize = 1;
    pub const DISTANCE: usize = 2;
    pub const POS_X: usize = 4;
    pub const POS_Y: usize = 5;
    pub const POS_Z: usize = 6;
    pub const SPEED_MS: usize = 7;
    pub const VEL_X: usize = 8;
    pub const VEL_Y: usize = 9;
    pub const VEL_Z: usize = 10;
    pub const RIGHT_X: usize = 11;
    pub const RIGHT_Y: usize = 12;
    pub const RIGHT_Z: usize = 13;
    pub const FWD_X: usize = 14;
    pub const FWD_Y: usize = 15;
    pub const FWD_Z: usize = 16;
    pub const SUSP_RL: usize = 17;
    pub const SUSP_VEL_RL: usize = 21;
    pub const WHEEL_SPEED_RL: usize = 25;
    pub const THROTTLE: usize = 29;
    pub const STEERING: usize = 30;
    pub const BRAKES: usize = 31;
    pub const CLUTCH: usize = 32;
    pub const GEAR: usize = 33;
    pub const G_LAT: usize = 34;
    pub const G_LON: usize = 35;
    pub const RPM: usize = 37;
    pub const CAR_POS: usize = 39;
    pub const FUEL: usize = 45;
    pub const FUEL_CAPACITY: usize = 46;
    pub const SECTOR: usize = 48;
    pub const SECTOR1: usize = 49;
    pub const SECTOR2: usize = 50;
    pub const BRAKE_TEMP_RL: usize = 51;
    pub const TYRE_PRESS_RL: usize = 55;
    pub const LAPS_COMPLETED: usize = 59;
    pub const TOTAL_LAPS: usize = 60;
    pub const TRACK_LENGTH: usize = 61;
    pub const LAST_LAP_TIME: usize = 62;
    pub const MAX_RPM: usize = 63;
    pub const MAX_GEARS: usize = 65;
}

/// Reads DiRT Rally 2.0 through the game's UDP telemetry (the old Codemasters format with extradata="3": 66 floats,
/// 264 bytes). It is switched on in the game's settings (Documents\My Games\DiRT Rally 2.0\hardwaresettings\
/// hardware_settings_config.xml, line `<udp enabled="true" extradata="3" port="..."/>`); PitCrew listens on the port
/// that is there.
///
/// The game says nothing about names: no car, no stage. A stage can be recognised by its length (that is in it, to
/// the metre), so that becomes the name: "DR2 stage 10840 m". Rallycross has more than one lap (total_laps): that is
/// a race, not a stage.
pub struct DirtRally2UdpReader {
    receiver: UdpLatestReceiver,
    is_game_running: GameRunningCheck,
    connection: ConnectionState,
    last_frame: Option<TelemetryData>,
    sequence: u32,
}

impl Default for DirtRally2UdpReader {
    fn default() -> Self {
        Self::new()
    }
}

impl DirtRally2UdpReader {
    pub fn new() -> Self {
        Self::with_port(DEFAULT_PORT)
    }

    /// `port`: the one in the game's settings.
    pub fn with_port(port: u16) -> Self {
        Self::with_source(port, Box::new(Self::is_game_process_running))
    }

    /// For tests: replaces the process check.
    pub fn with_source(port: u16, is_game_running: GameRunningCheck) -> Self {
        Self {
            receiver: UdpLatestReceiver::new(port, PACKET_SIZE, "DR2"),
            is_game_running,
            connection: ConnectionState::new(),
            last_frame: None,
            sequence: 0,
        }
    }

    pub fn port(&self) -> u16 {
        self.receiver.port()
    }

    /// Why nothing comes in: port taken, or packets in another format.
    pub fn last_connect_error(&self) -> Option<String> {
        self.receiver.last_error().map(str::to_owned).or_else(|| {
            (self.receiver.short_packets() > 0 && self.receiver.packets_received() == 0)
                .then(|| "extradata moet 3 zijn in hardware_settings_config.xml".to_owned())
        })
    }

    pub fn is_game_process_running() -> bool {
        process_check::any_running(PROCESS_NAMES)
    }

    fn end_ride(&mut self) -> Option<TelemetryData> {
        let last = self.last_frame.take();
        self.connection.set(false);
        let mut last = last?;
        last.game_state = GameState::FrontEnd;
        last.speed = 0.0;
        Some(last)
    }

    /// Turns a packet into `TelemetryData` (AMS2's form). `observed_at_utc`: the wall clock of this packet, seconds
    /// since the Unix epoch.
    pub fn map(data: &[u8], sequence: u32, observed_at_utc: f64) -> Result<TelemetryData, InvalidFrame> {
        use field::*;

        if data.len() < PACKET_SIZE {
            return Err(InvalidFrame("DR2 packet is shorter than the 264-byte extradata=3 format"));
        }
        let raw: [f32; SLOTS] = std::array::from_fn(|slot| f32_at(data, slot * 4));
        let f = |slot: usize| if raw[slot].is_finite() { raw[slot] } else { 0.0 };
        // Wheels in the packet: rear left, rear right, front left, front right. PitCrew: FL FR RL RR.
        let wheels = |first: usize| [f(first + 2), f(first + 3), f(first), f(first + 1)];

        let track_length = f(TRACK_LENGTH);
        let laps = f(LAPS_COMPLETED).round_ties_even() as i32;
        let total_laps = (f(TOTAL_LAPS).round_ties_even() as i32).max(0);
        let rallycross = total_laps > 1;
        let last_lap = f(LAST_LAP_TIME);
        let mut gear = f(GEAR).round_ties_even() as i32;
        if gear == 10 || gear < 0 {
            gear = -1; // the game gives 10 (sometimes -1) for reverse
        }

        let velocity = [f(VEL_X), f(VEL_Y), f(VEL_Z)];
        let right = [f(RIGHT_X), f(RIGHT_Y), f(RIGHT_Z)];
        let forward = [f(FWD_X), f(FWD_Y), f(FWD_Z)];
        let dot = |a: [f32; 3], b: [f32; 3]| a[0] * b[0] + a[1] * b[1] + a[2] * b[2];

        let mut track_name = (if rallycross { "DR2 rallycross" } else { "DR2 stage" }).to_owned();
        if track_length > 0.0 {
            // The C# format "0": a whole number, halves away from zero.
            track_name.push_str(&format!(" {:.0} m", track_length.round()));
        }
        let wheel_speed = wheels(WHEEL_SPEED_RL);

        Ok(TelemetryData {
            sequence_number: sequence,
            // Without a length no stage is loaded: the result after the finish and the menus still send. Seen as
            // driving, that gave an empty session "DR2 stage" after every stage (30-09).
            game_state: if track_length > 0.0 { GameState::IngamePlaying } else { GameState::FrontEnd },
            session_state: if rallycross { SessionState::Race } else { SessionState::TimeAttack },
            race_state: RaceState::Racing,
            track_name,
            car_name: "DR2 car".to_owned(),
            car_class: "Rally".to_owned(),
            track_length,
            position: (f(CAR_POS).round_ties_even() as i32).max(1),
            num_participants: 1,
            laps_completed: laps,
            current_lap: laps.wrapping_add(1),
            laps_in_event: total_laps as u32,
            lap_distance: f(DISTANCE),
            current_sector: f(SECTOR).round_ties_even() as i32,
            current_lap_time: f(LAP_TIME),
            last_lap_time: if laps > 0 && last_lap > 0.0 { last_lap } else { -1.0 },
            best_lap_time: -1.0,
            personal_best_lap_time: -1.0,
            world_best_lap_time: -1.0,
            sector1_time: if f(SECTOR1) > 0.0 { f(SECTOR1) } else { -1.0 },
            sector2_time: if f(SECTOR2) > 0.0 { f(SECTOR2) } else { -1.0 },
            sector3_time: -1.0,
            throttle: f(THROTTLE).clamp(0.0, 1.0),
            brake: f(BRAKES).clamp(0.0, 1.0),
            clutch: f(CLUTCH).clamp(0.0, 1.0),
            steering: f(STEERING).clamp(-1.0, 1.0),
            speed: f(SPEED_MS).abs(),
            rpm: f(RPM) * 10.0, // the game sends revs divided by ten
            max_rpm: f(MAX_RPM) * 10.0,
            gear,
            num_gears: f(MAX_GEARS).round_ties_even() as i32,
            fuel_capacity: if f(FUEL_CAPACITY) > 0.0 { f(FUEL_CAPACITY) } else { 0.0 },
            fuel_level: if f(FUEL_CAPACITY) > 0.0 { (f(FUEL) / f(FUEL_CAPACITY)).clamp(0.0, 1.0) } else { 0.0 },
            world_position: [f(POS_X), f(POS_Y), f(POS_Z)],
            world_velocity: velocity,
            // AMS2's axes: +x left, +y up, +z backwards.
            local_velocity: [-dot(velocity, right), velocity[1], -dot(velocity, forward)],
            local_acceleration: [-f(G_LAT) * 9.81, 0.0, -f(G_LON) * 9.81],
            orientation: [forward[1].clamp(-1.0, 1.0).asin(), forward[0].atan2(forward[2]), right[1].clamp(-1.0, 1.0).asin()],
            suspension_travel: wheels(SUSP_RL),
            suspension_velocity: wheels(SUSP_VEL_RL),
            brake_temp: wheels(BRAKE_TEMP_RL),
            tyre_pressure: wheels(TYRE_PRESS_RL),
            tyre_rps: wheel_speed.map(|speed| -speed / 0.32), // rad/s for a rally wheel of ~0.32 m
            track_limits: Some(Box::new(read_source_channels(&raw, observed_at_utc))),
            ..Default::default()
        })
    }
}

fn read_source_channels(values: &[f32; SLOTS], observed_at_utc: f64) -> TrackLimitTelemetry {
    use field::*;

    let mut result = TrackLimitTelemetry {
        source: "DiRT Rally 2.0 UDP".to_owned(),
        source_version: "Legacy extradata=3, 66 float32 values".to_owned(),
        observed_at_utc,
        source_time_seconds: values[RUN_TIME].is_finite().then_some(values[RUN_TIME] as f64),
        // No native sequence, car/stage IDs, legality verdict or measured wheel geometry in this packet.
        ..Default::default()
    };
    // Keep all finite original slots, including legacy channels whose runtime population is unverified.
    // Index labels deliberately avoid assigning unsupported meanings to inherited F1-era slots.
    for (slot, &value) in values.iter().enumerate() {
        if value.is_finite() {
            result.channels.insert(format!("extradata3.float[{slot}]"), value as f64);
        }
    }
    const SOURCE_WHEEL: [usize; 4] = [2, 3, 0, 1]; // Wire RL RR FL FR -> target FL FR RL RR.
    const CHANNELS: [(&str, usize); 5] = [
        ("suspension_position", SUSP_RL),
        ("suspension_velocity", SUSP_VEL_RL),
        ("wheel_speed", WHEEL_SPEED_RL),
        ("brake_temperature", BRAKE_TEMP_RL),
        ("tyre_pressure", TYRE_PRESS_RL),
    ];
    for source in SOURCE_WHEEL {
        let mut wheel = WheelTrackTelemetry::default();
        for (name, offset) in CHANNELS {
            let value = values[offset + source];
            if value.is_finite() {
                wheel.channels.insert(format!("extradata3.{name}"), value as f64);
            }
        }
        result.wheels.push(wheel);
    }
    result
}

impl TelemetryReader for DirtRally2UdpReader {
    fn game_name(&self) -> &'static str {
        "DiRT Rally 2.0"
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
        self.sequence = self.sequence.wrapping_add(1);
        let observed_at_utc = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0.0, |since| since.as_secs_f64());
        // The receiver drops packets shorter than the format, so this always maps.
        let frame = Self::map(&data, self.sequence, observed_at_utc).ok()?;
        self.last_frame = Some(frame.clone());
        Some(frame)
    }
}

impl RallyStageSource for DirtRally2UdpReader {
    fn times_stages(&self) -> bool {
        !self.last_frame.as_ref().is_some_and(|frame| frame.laps_in_event > 1)
    }

    /// The packet has no damage values.
    fn reports_damage(&self) -> bool {
        false
    }
}

impl Drop for DirtRally2UdpReader {
    fn drop(&mut self) {
        self.disconnect();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::net::{Ipv4Addr, UdpSocket};
    use std::time::Duration;

    fn packet(values: &[f32; SLOTS]) -> Vec<u8> {
        values.iter().flat_map(|value| value.to_le_bytes()).collect()
    }

    /// The stage of tools/modes-sim (case 25).
    fn stage() -> [f32; SLOTS] {
        let mut f = [0.0f32; SLOTS];
        f[1] = 12.5;
        f[2] = 345.6;
        f[7] = 20.0;
        f[29] = 0.8;
        f[33] = 10.0;
        f[37] = 650.0;
        f[63] = 800.0;
        f[65] = 6.0;
        f[61] = 10840.0;
        // Suspension: RL RR FL FR
        (f[17], f[18], f[19], f[20]) = (1.0, 2.0, 3.0, 4.0);
        // Brakes: RL RR FL FR
        (f[51], f[52], f[53], f[54]) = (100.0, 200.0, 300.0, 400.0);
        f[16] = 1.0; // forward
        f[11] = 1.0; // right
        f[10] = 20.0; // speed forward
        f
    }

    fn map(values: &[f32; SLOTS], sequence: u32) -> TelemetryData {
        DirtRally2UdpReader::map(&packet(values), sequence, 9.0).unwrap()
    }

    #[test]
    fn a_stage_its_length_as_its_name_and_the_wheels_in_pitcrews_order() {
        let mut f = stage();
        let t = map(&f, 1);
        // Stage distance, length, time and name
        assert_eq!((t.lap_distance, t.track_length, t.current_lap_time, t.track_name.as_str()), (345.6, 10840.0, 12.5, "DR2 stage 10840 m"));
        assert_eq!((t.car_name.as_str(), t.car_class.as_str(), t.sequence_number), ("DR2 car", "Rally", 1));
        // Revs x10, 10 is reverse
        assert_eq!((t.rpm, t.max_rpm, t.gear, t.num_gears), (6500.0, 8000.0, -1, 6));
        // Wheels turned into FL FR RL RR
        assert_eq!((t.suspension_travel, t.brake_temp), ([3.0, 4.0, 1.0, 2.0], [300.0, 400.0, 100.0, 200.0]));
        // Forward is -z
        assert!((t.local_velocity[2] + 20.0).abs() < 0.01 && t.local_velocity[0].abs() < 0.01);
        // Not finished yet
        assert!(t.last_lap_time < 0.0 && t.laps_completed == 0 && t.current_lap == 1);
        assert_eq!((t.game_state, t.session_state, t.race_state), (GameState::IngamePlaying, SessionState::TimeAttack, RaceState::Racing));
        assert_eq!((t.speed, t.throttle, t.position, t.num_participants), (20.0, 0.8, 1, 1));
        assert_eq!((t.sector1_time, t.sector2_time, t.sector3_time, t.best_lap_time), (-1.0, -1.0, -1.0, -1.0));
        assert_eq!((t.fuel_level, t.fuel_capacity), (0.0, 0.0));

        // Finished with the final time
        f[59] = 1.0;
        f[62] = 245.3;
        let t = map(&f, 2);
        assert_eq!((t.laps_completed, t.current_lap, t.last_lap_time), (1, 2, 245.3));
        // A stage is time attack
        assert_eq!((t.session_state, t.laps_in_event), (SessionState::TimeAttack, 0));
        // Rallycross (4 laps) is a race
        f[60] = 4.0;
        f[61] = 1180.0;
        let t = map(&f, 3);
        assert_eq!((t.session_state, t.laps_in_event, t.track_name.as_str()), (SessionState::Race, 4, "DR2 rallycross 1180 m"));
        // Without a length (result, menu) nobody is driving
        f[61] = 0.0;
        let t = map(&f, 4);
        assert_eq!((t.game_state, t.track_name.as_str()), (GameState::FrontEnd, "DR2 rallycross"));
    }

    #[test]
    fn units_rounding_and_numbers_that_are_not_numbers() {
        let mut f = stage();
        f[61] = 10840.5;
        f[33] = 2.5; // banker's rounding, as MathF.Round: 2
        f[39] = 0.0;
        f[45] = 30.0;
        f[46] = 60.0;
        f[48] = 1.0;
        f[49] = 61.5;
        f[30] = -1.4;
        f[31] = 1.4;
        f[7] = -15.0;
        f[34] = 1.0;
        f[35] = -0.5;
        f[25] = 3.2; // wheel speed rear left
        f[55] = 22.0; // tyre pressure rear left
        f[15] = 0.5; // nose up
        f[4] = f32::NAN;
        f[37] = f32::INFINITY;
        let t = map(&f, 1);
        assert_eq!(t.track_name, "DR2 stage 10841 m");
        assert_eq!((t.gear, t.position, t.current_sector, t.sector1_time), (2, 1, 1, 61.5));
        assert_eq!((t.fuel_level, t.fuel_capacity, t.steering, t.brake, t.speed), (0.5, 60.0, -1.0, 1.0, 15.0));
        assert_eq!(t.local_acceleration, [-9.81, 0.0, 0.5 * 9.81]);
        assert_eq!((t.tyre_rps, t.tyre_pressure), ([0.0, 0.0, -3.2 / 0.32, 0.0], [0.0, 0.0, 22.0, 0.0]));
        assert!((t.orientation[0] - 0.5f32.asin()).abs() < 1e-6 && t.orientation[1] == 0.0);
        assert_eq!((t.world_position[0], t.rpm), (0.0, 0.0));
        f[33] = -1.0;
        assert_eq!(map(&f, 1).gear, -1);
        f[33] = 3.5;
        assert_eq!(map(&f, 1).gear, 4);

        // The raw slots: every finite one under its number, the wheels in PitCrew's order.
        let limits = t.track_limits.unwrap();
        assert_eq!((limits.source.as_str(), limits.source_version.as_str()), ("DiRT Rally 2.0 UDP", "Legacy extradata=3, 66 float32 values"));
        assert_eq!((limits.observed_at_utc, limits.source_time_seconds, limits.source_sequence), (9.0, Some(0.0), None));
        assert_eq!(limits.channels.len(), 64);
        assert!(!limits.channels.contains_key("extradata3.float[4]") && !limits.channels.contains_key("extradata3.float[37]"));
        assert_eq!((limits.channels["extradata3.float[61]"], limits.channels["extradata3.float[65]"]), (10840.5, 6.0));
        assert_eq!(limits.wheels.len(), 4);
        assert_eq!((limits.wheels[0].channels["extradata3.suspension_position"], limits.wheels[2].channels["extradata3.suspension_position"]), (3.0, 1.0));
        assert_eq!((limits.wheels[3].channels["extradata3.brake_temperature"], limits.wheels[2].channels["extradata3.tyre_pressure"]), (200.0, 22.0));
        assert_eq!(limits.wheels[1].channels.len(), 5);

        assert_eq!(
            DirtRally2UdpReader::map(&[0u8; PACKET_SIZE - 1], 1, 0.0),
            Err(InvalidFrame("DR2 packet is shorter than the 264-byte extradata=3 format"))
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
    fn packets_over_udp_become_frames_and_another_format_is_named() {
        for _ in 0..20 {
            let port = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap().local_addr().unwrap().port();
            let mut reader = DirtRally2UdpReader::with_source(port, Box::new(|| true));
            assert!(reader.read_telemetry().is_none());
            if reader.last_connect_error().is_some() {
                continue; // another program took the port in between
            }
            assert_eq!((reader.game_name(), reader.port()), ("DiRT Rally 2.0", port));
            assert!(reader.times_stages() && !reader.reports_damage() && !reader.try_connect());

            let sender = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();
            sender.connect((Ipv4Addr::LOCALHOST, port)).unwrap();
            // extradata 0 sends a shorter packet: nothing to read, and the reason is named.
            sender.send(&[0u8; 152]).unwrap();
            assert!(wait_for(|| reader.last_connect_error().is_some()));
            assert_eq!(reader.last_connect_error().as_deref(), Some("extradata moet 3 zijn in hardware_settings_config.xml"));
            assert!(reader.read_telemetry().is_none() && !reader.is_connected());

            let mut f = stage();
            sender.send(&packet(&f)).unwrap();
            assert!(wait_for(|| reader.try_connect()));
            let first = reader.read_telemetry().unwrap();
            assert!(reader.is_connected() && reader.last_connect_error().is_none());
            assert_eq!((first.sequence_number, first.track_name.as_str()), (1, "DR2 stage 10840 m"));
            assert!(first.track_limits.unwrap().observed_at_utc > 1_700_000_000.0);
            // The same packet read again is the next frame of the reader.
            assert_eq!(reader.read_telemetry().unwrap().sequence_number, 2);

            // Rallycross: laps, so no stage.
            f[60] = 4.0;
            sender.send(&packet(&f)).unwrap();
            assert!(wait_for(|| reader.read_telemetry().is_some_and(|frame| frame.laps_in_event == 4)));
            assert!(!reader.times_stages());

            reader.disconnect();
            assert!(!reader.is_connected() && reader.times_stages());
            return;
        }
        panic!("no free UDP port");
    }
}
