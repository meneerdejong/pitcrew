//! Port of `SharedMemory/BeamNGUdpReader.cs`.
//!
//! Reads BeamNG.drive through the PitCrew bridge (an own UDP protocol in BeamNG, see
//! PitCrew.Services/Integrations/BeamNG/pitcrew.lua). BeamNG has no shared memory; the bridge sends a PCB packet to
//! 127.0.0.1:4580 sixty times a second.
//!
//! BeamNG knows no laps or sessions. A "ride" begins with the first packets and ends after two seconds of silence or
//! at another vehicle or level. The end is passed on as one frame with `GameState::FrontEnd`, so that the app closes
//! the session neatly as when leaving an AMS2 session.
//!
//! The session is called "Test" (free driving): everything that needs laps - recognising corners, delta, lap coaching
//! - the app switches off itself on that.
//!
//! With PCB4 the bridge also knows the state of the game. A mission that starts or stops is a loading screen
//! (FrontEnd): no ride, no session. A rally stage of the game (mission type rallyStage or rallyLoop) is a stage as in
//! DiRT Rally 2.0: TimeAttack, with the game's official time, distance and length, and the name of the stage as the
//! track. Another mission is a ride of its own.
//!
//! With PCB5 also a race of the game with the player in it (Time Trials): TimeAttack with the game's laps and lap
//! times; the lap distance counts from the start of the lap, and after a whole lap on a closed circuit the length is
//! known. In a rally stage the co-driver's last note.

use super::beamng_packet::BeamNgPacket;
use super::dirt_rally2::{RallyCodriverSource, RallyStageSource};
use super::{process_check, ConnectionChanged, ConnectionState, GameRunningCheck, TelemetryReader, UdpLatestReceiver, VehicleStateSource};
use crate::destruction::StuntFrame;
use crate::models::{Vec3, VehicleDamage};
use crate::drift::{DriftProximity, ProximitySource};
use crate::models::{car_flags, GameState, RaceState, ReplayTelemetry, SessionState, TelemetryData};
use std::time::{SystemTime, UNIX_EPOCH};

pub const PORT: u16 = 4580;
/// The game's processes, without .exe.
pub const PROCESS_NAMES: [&str; 2] = ["BeamNG.drive.x64", "BeamNG.drive"];

const SILENCE_MS: i64 = 2000;
// The level comes in by a detour (the game engine's mailbox). That long we wait for it before the ride begins under
// a general name.
const LEVEL_GRACE_SECONDS: f32 = 3.0;
const UNKNOWN_LEVEL: &str = "beamng";

/// Reads BeamNG.drive from the PitCrew bridge's UDP packets.
pub struct BeamNgUdpReader {
    is_game_running: GameRunningCheck,
    mapper: BeamNgTelemetryMapper,
    receiver: UdpLatestReceiver,

    connection: ConnectionState,
    last_frame: Option<TelemetryData>,
    proximity: DriftProximity,
    damage: Option<VehicleDamage>,
    stunt: Option<StuntFrame>,
    wheel_radius: f32,
    ride_vehicle_id: u32,
    ride_level: String,
    ride_mission: String,
    last_packet: Option<BeamNgPacket>,
    protocol_version: i32,
    // Laps in a race of the game: the ride distance at the start of this lap, and the length of a lap.
    laps_seen: u32,
    lap_start_distance: f32,
    lap_length: f32,
}

impl Default for BeamNgUdpReader {
    fn default() -> Self {
        Self::new()
    }
}

impl BeamNgUdpReader {
    pub fn new() -> Self {
        Self::with_game_running_check(Box::new(Self::is_game_process_running))
    }

    /// For tests only: replaces the process check.
    pub fn with_game_running_check(is_game_running: GameRunningCheck) -> Self {
        Self::with_source(PORT, is_game_running)
    }

    /// For tests: another port than the bridge's.
    pub(crate) fn with_source(port: u16, is_game_running: GameRunningCheck) -> Self {
        Self {
            is_game_running,
            mapper: BeamNgTelemetryMapper::default(),
            receiver: UdpLatestReceiver::new(port, BeamNgPacket::SIZE, "BeamNG"),
            connection: ConnectionState::new(),
            last_frame: None,
            proximity: DriftProximity::NONE,
            damage: None,
            stunt: None,
            wheel_radius: 0.0,
            ride_vehicle_id: 0,
            ride_level: String::new(),
            ride_mission: String::new(),
            last_packet: None,
            protocol_version: 0,
            laps_seen: 0,
            lap_start_distance: 0.0,
            lap_length: 0.0,
        }
    }

    /// Why there is no connection (port taken), for a hint in the app.
    pub fn last_connect_error(&self) -> Option<&str> {
        self.receiver.last_error()
    }

    /// Number of packets received since the port was opened.
    pub fn packets_received(&self) -> u64 {
        self.receiver.packets_received()
    }

    /// Version of the bridge in BeamNG: 2 measures the surroundings, 1 not yet.
    pub fn protocol_version(&self) -> i32 {
        self.protocol_version
    }

    /// The running mission (PCB4), otherwise empty.
    pub fn mission_id(&self) -> &str {
        self.last_packet.as_ref().map_or("", |packet| &packet.mission_id)
    }

    /// A race of the game with laps (Time Trials, PCB5), not a rally stage: the race HUD.
    pub fn in_game_race(&self) -> bool {
        self.last_packet.as_ref().is_some_and(|p| p.in_race() && !p.rally_stage() && p.replay_active() != Some(true))
    }

    pub fn is_game_process_running() -> bool {
        process_check::any_running(PROCESS_NAMES)
    }

    /// The last packet when the game times a rally stage in it and it is no replay.
    fn live_stage(&self) -> Option<&BeamNgPacket> {
        self.last_packet.as_ref().filter(|p| p.rally_stage() && p.replay_active() != Some(true))
    }

    /// Replay status comes from the native GE replay module, never from a stopped or rewound vehicle clock.
    pub(crate) fn apply_replay(frame: &mut TelemetryData, packet: &BeamNgPacket) {
        let focus_matches = packet.replay_focus_vehicle_id == Some(packet.vehicle_id);
        let active = packet.replay_active();
        if active == Some(true) {
            frame.game_state = if packet.replay_paused() == Some(true) { GameState::IngamePaused } else { GameState::IngameReplay };
            // Live mission/race state may outlive the replay segment. Only the replay clip's own observed car is
            // known.
            frame.session_state = SessionState::Test;
            frame.viewing_other_car = !focus_matches;
        }
        frame.replay = Some(ReplayTelemetry {
            active,
            position_seconds: packet.replay_position_seconds.map(f64::from),
            playback_speed: packet.replay_playback_speed,
            timeline_id: if active == Some(true) { format!("beamng-replay:{}", packet.replay_serial) } else { String::new() },
            focus_id: format!("beamng-vehicle:{}", packet.vehicle_id),
            focus_world_position: Some(frame.world_position),
            vehicle_telemetry_available: active != Some(true) || focus_matches,
            // The GFX object supplies position and velocity during playback. Recorded controls and wheel dynamics
            // are not established by this API; current controller inputs must not become a replay driving diagnosis.
            inputs_available: active == Some(false),
            wheel_telemetry_available: active == Some(false) && packet.wheel_contact_known(),
            ..Default::default()
        });
    }

    /// A rally stage of the game: the time, distance and length as the game measures them, and finished when the
    /// game says so. That way the rally scoring works as with DiRT Rally 2.0 and Richard Burns Rally.
    pub(crate) fn apply_stage(frame: &mut TelemetryData, packet: &BeamNgPacket) {
        frame.session_state = SessionState::TimeAttack;
        frame.track_length = packet.stage_length;
        frame.lap_distance = packet.stage_distance.min(packet.stage_length);
        frame.current_lap_time = packet.stage_time;
        frame.laps_completed = if packet.stage_complete() { 1 } else { 0 };
        frame.current_lap = if packet.stage_complete() { 2 } else { 1 };
        frame.last_lap_time = if packet.stage_complete() { packet.stage_time } else { -1.0 };
    }

    /// A race of the game (Time Trials): the game's laps and times. The distance in the lap counts from the start of
    /// the lap (the mapper's ride distance), and after a whole lap on a closed circuit the length of a lap is known.
    fn apply_race(&mut self, frame: &mut TelemetryData, packet: &BeamNgPacket) {
        let ride = frame.lap_distance;
        if packet.laps_completed < self.laps_seen || ride < self.lap_start_distance {
            // Started again.
            self.lap_start_distance = ride;
            self.lap_length = 0.0;
        } else if packet.laps_completed > self.laps_seen {
            if packet.race_closed() {
                self.lap_length = ride - self.lap_start_distance;
            }
            self.lap_start_distance = ride;
        }
        self.laps_seen = packet.laps_completed;

        frame.session_state = SessionState::TimeAttack;
        frame.current_lap_time = packet.lap_time;
        frame.last_lap_time = if packet.last_lap_time > 0.0 { packet.last_lap_time } else { -1.0 };
        frame.laps_completed = packet.laps_completed as i32;
        frame.current_lap = (packet.laps_completed as i32).wrapping_add(1);
        frame.laps_in_event = packet.lap_count;
        frame.lap_distance = (ride - self.lap_start_distance).max(0.0);
        frame.track_length = self.lap_length;
    }

    /// One closing frame (FrontEnd) when a ride was running, otherwise `None`.
    fn end_ride(&mut self) -> Option<TelemetryData> {
        let last = self.last_frame.take();
        self.ride_level.clear();
        self.ride_mission.clear();
        self.laps_seen = 0;
        self.lap_start_distance = 0.0;
        self.lap_length = 0.0;
        self.clear_vehicle_state();
        self.mapper.reset();
        self.last_packet = None;
        self.connection.set(false);
        let mut last = last?;
        last.game_state = GameState::FrontEnd;
        last.replay = None;
        last.speed = 0.0;
        Some(last)
    }

    fn clear_vehicle_state(&mut self) {
        self.proximity = DriftProximity::NONE;
        self.damage = None;
        self.stunt = None;
        self.wheel_radius = 0.0;
    }
}

fn is_walking(p: &BeamNgPacket) -> bool {
    p.model.eq_ignore_ascii_case("unicycle") || p.vehicle.eq_ignore_ascii_case("unicycle")
}

impl TelemetryReader for BeamNgUdpReader {
    fn game_name(&self) -> &'static str {
        "BeamNG.drive"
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
        self.clear_vehicle_state();
        self.mapper.reset();
        self.connection.set(false);
    }

    fn read_telemetry(&mut self) -> Option<TelemetryData> {
        if !self.receiver.is_open() && (!(self.is_game_running)() || !self.receiver.ensure_open()) {
            return None;
        }

        let raw = match self.receiver.latest() {
            (Some(raw), age) if age < SILENCE_MS => raw,
            _ => {
                let end = self.end_ride();
                if end.is_none() && !(self.is_game_running)() {
                    self.receiver.close(); // game gone: free the port
                }
                return end;
            }
        };

        let Some(packet) = BeamNgPacket::try_parse(&raw) else { return self.last_frame.clone() };

        // A mission starts or stops: loading screen and fade, the car is being placed. No ride; a ride that was
        // running is over. Otherwise the placing became a short session of its own with an intro.
        if packet.mission_transition() && packet.replay_active() != Some(true) {
            return if self.last_frame.is_some() { self.end_ride() } else { None };
        }

        // Walking (BeamNG's "Unicycle", got out) is no ride: no session, no Carlo, no wrecking or drift run
        // (8 October: getting out after the monster truck started a wrecking session with "Unicycle").
        if is_walking(&packet) {
            return if self.last_frame.is_some() { self.end_ride() } else { None };
        }

        // Another vehicle, another level or another mission: first close the running ride.
        if self.last_frame.is_some() {
            let other_vehicle = packet.vehicle_id != self.ride_vehicle_id;
            let other_level = !packet.level.is_empty() && !self.ride_level.is_empty() && packet.level != self.ride_level;
            let other_mission = packet.version >= 4 && packet.mission_id != self.ride_mission;
            if other_vehicle || other_level || other_mission {
                return self.end_ride();
            }
        }

        self.connection.set(true);

        self.ride_vehicle_id = packet.vehicle_id;
        self.ride_mission.clone_from(&packet.mission_id);
        self.protocol_version = packet.version;
        self.proximity = packet.to_proximity();
        if !packet.level.is_empty() {
            self.ride_level.clone_from(&packet.level);
        }

        let observed_at_utc = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0.0, |since| since.as_secs_f64());
        let mut frame = self.mapper.map(&packet, observed_at_utc);
        self.damage = packet.to_damage();
        self.wheel_radius = packet.wheel_radius.into_iter().fold(f32::NEG_INFINITY, f32::max);
        self.stunt = self.damage.clone().map(|damage| StuntFrame {
            sim_time: packet.sim_time,
            position: packet.position,
            velocity: packet.velocity,
            forward: packet.forward,
            up: packet.up,
            wheel_contact: packet.wheel_contact(),
            wheel_contact_known: packet.wheel_contact_known(),
            damage,
            other_gap: if packet.other_gap >= 0.0 { packet.other_gap } else { f32::NAN },
            collision_magnitude: frame.last_collision_magnitude,
            damage_dealt: packet.damage_dealt,
            cars_wrecked: packet.cars_wrecked as i32,
        });
        if !self.ride_level.is_empty() {
            frame.track_name.clone_from(&self.ride_level);
        } else if self.mapper.ride_seconds() >= LEVEL_GRACE_SECONDS {
            self.ride_level = UNKNOWN_LEVEL.to_owned();
            frame.track_name = UNKNOWN_LEVEL.to_owned();
        }
        let replaying = packet.replay_active() == Some(true);
        if packet.in_mission() && !replaying {
            // The mission is the track: a stage has its own best time, not the whole level.
            frame.track_name = if packet.mission_name.is_empty() { packet.mission_id.clone() } else { packet.mission_name.clone() };
            frame.track_variation = String::new();
        }
        if !replaying {
            if packet.rally_stage() {
                Self::apply_stage(&mut frame, &packet);
            } else if packet.in_race() {
                self.apply_race(&mut frame, &packet);
            }
        }
        Self::apply_replay(&mut frame, &packet);
        frame.translated_track_name.clone_from(&frame.track_name);

        self.last_packet = Some(packet);
        self.last_frame = Some(frame.clone());
        Some(frame)
    }
}

impl Drop for BeamNgUdpReader {
    fn drop(&mut self) {
        self.disconnect();
    }
}

impl ProximitySource for BeamNgUdpReader {
    /// The room around the car from the last packet (PCB2).
    fn proximity(&self) -> DriftProximity {
        self.proximity
    }
}

impl VehicleStateSource for BeamNgUdpReader {
    /// Damage per part from the last packet (PCB3), otherwise `None`.
    fn damage(&self) -> Option<&VehicleDamage> {
        self.damage.as_ref()
    }

    /// The state of the car for the destruction scoring (PCB3), otherwise `None`.
    fn stunt(&self) -> Option<&StuntFrame> {
        self.stunt.as_ref()
    }

    /// Largest wheel radius from the last packet (m).
    fn wheel_radius(&self) -> f32 {
        self.wheel_radius
    }
}

impl RallyStageSource for BeamNgUdpReader {
    /// Does the game time a stage now (a rally mission, PCB4)? If not, the rally scoring times itself: from driving
    /// off to standing still, as before PCB4.
    fn times_stages(&self) -> bool {
        self.live_stage().is_some()
    }

    /// BeamNG passes on damage per part (PCB3 and later).
    fn reports_damage(&self) -> bool {
        true
    }
}

impl RallyCodriverSource for BeamNgUdpReader {
    /// The co-driver's last note (PCB5, rally stage), otherwise empty.
    fn last_pacenote(&self) -> &str {
        self.live_stage().map_or("", |packet| &packet.pacenote)
    }

    /// Times put back on the road in this stage (PCB4).
    fn recoveries(&self) -> i32 {
        self.last_packet.as_ref().map_or(0, |packet| packet.recoveries as i32)
    }
}

/// Turns PCB packets into `TelemetryData` in AMS2's form.
///
/// BeamNG gives world vectors (Z up). PitCrew reckons in AMS2's local axes: +x left, +y up, +z backwards. The bridge
/// deliberately does not send acceleration and yaw rate: the axes and signs of BeamNG's sensors are not documented,
/// so those are derived here from successive packets, whose meaning is certain.
#[derive(Debug, Default)]
pub(crate) struct BeamNgTelemetryMapper {
    has_previous: bool,
    prev_sim_time: f32,
    prev_velocity: Vec3,
    prev_heading: f32,
    prev_damage: f32,
    ride_start_sim_time: f32,
    ride_distance: f32,
    accel: [f32; 3],
    yaw_rate: f32,
    ride_seconds: f32,
}

const SMOOTHING: f32 = 0.35;

impl BeamNgTelemetryMapper {
    pub fn ride_seconds(&self) -> f32 {
        self.ride_seconds
    }

    pub fn reset(&mut self) {
        self.has_previous = false;
        self.ride_distance = 0.0;
        self.accel = [0.0; 3];
        self.yaw_rate = 0.0;
        self.ride_seconds = 0.0;
    }

    /// `observed_at_utc`: the wall clock of this packet, seconds since the Unix epoch.
    pub fn map(&mut self, p: &BeamNgPacket, observed_at_utc: f64) -> TelemetryData {
        use std::f32::consts::PI;

        let forward = normalize(p.forward, Vec3::new(0.0, 1.0, 0.0));
        let up = normalize(p.up, Vec3::new(0.0, 0.0, 1.0));
        let right = forward.cross(up);
        let v = p.velocity;

        let heading = forward.x.atan2(forward.y); // turning right = larger

        if !self.has_previous || p.sim_time < self.prev_sim_time {
            // First packet, or the vehicle was reset (simTime starts again).
            self.ride_start_sim_time =
                if self.has_previous { self.ride_start_sim_time - (self.prev_sim_time - p.sim_time) } else { p.sim_time };
            self.prev_sim_time = p.sim_time;
            self.prev_velocity = v;
            self.prev_heading = heading;
            self.prev_damage = p.damage;
            self.has_previous = true;
        }

        let dt = p.sim_time - self.prev_sim_time;
        let mut collision = 0.0;
        if dt > 0.0001 && dt < 0.5 {
            let dv = (v - self.prev_velocity) * (1.0 / dt);
            let local_accel = [-dv.dot(right), dv.dot(up), -dv.dot(forward)];
            for (smoothed, now) in self.accel.iter_mut().zip(local_accel) {
                *smoothed += (now - *smoothed) * SMOOTHING;
            }

            let mut d_heading = heading - self.prev_heading;
            if d_heading > PI {
                d_heading -= 2.0 * PI;
            }
            if d_heading < -PI {
                d_heading += 2.0 * PI;
            }
            self.yaw_rate += (d_heading / dt - self.yaw_rate) * SMOOTHING;

            self.ride_distance += v.length() * dt;
            collision = (p.damage - self.prev_damage).max(0.0);
        }
        if dt > 0.0 {
            self.prev_sim_time = p.sim_time;
            self.prev_velocity = v;
            self.prev_heading = heading;
            self.prev_damage = p.damage;
        }
        self.ride_seconds = (p.sim_time - self.ride_start_sim_time).max(0.0);

        let local_velocity = [-v.dot(right), v.dot(up), -v.dot(forward)];
        let forward_speed = v.dot(forward);

        let mut flags = 0;
        if p.engine_running() {
            flags |= car_flags::ENGINE_ACTIVE;
        }
        if p.abs_active() {
            flags |= car_flags::ABS;
        }
        if p.traction_control_active() {
            flags |= car_flags::TCS;
        }
        if p.handbrake > 0.5 {
            flags |= car_flags::HANDBRAKE;
        }

        let mut data = TelemetryData {
            track_limits: Some(Box::new(p.to_track_limits(observed_at_utc))),
            sequence_number: p.sequence,
            game_state: GameState::IngamePlaying,
            session_state: SessionState::Test,
            race_state: RaceState::Racing,

            car_name: if p.vehicle.is_empty() { p.model.clone() } else { p.vehicle.clone() },
            car_class: p.model.clone(),
            position: 1,
            num_participants: 1,
            current_lap: 1,
            laps_completed: 0,
            lap_distance: self.ride_distance,
            current_lap_time: self.ride_seconds,
            last_lap_time: -1.0,
            best_lap_time: -1.0,
            personal_best_lap_time: -1.0,
            world_best_lap_time: -1.0,
            sector1_time: -1.0,
            sector2_time: -1.0,
            sector3_time: -1.0,

            throttle: p.throttle,
            brake: p.brake,
            clutch: p.clutch,
            handbrake: p.handbrake,
            steering: p.steering.clamp(-1.0, 1.0),

            speed: v.length(),
            rpm: p.rpm,
            max_rpm: p.max_rpm,
            gear: p.gear,
            car_flags: flags,
            abs_active: p.abs_active(),
            fuel_level: p.fuel_ratio.clamp(0.0, 1.0),
            fuel_capacity: if p.fuel_capacity > 1.0 { p.fuel_capacity } else { 0.0 },
            water_temp: p.water_temp,
            oil_temp: p.oil_temp,
            last_collision_magnitude: collision,
            last_collision_index: -1,

            local_velocity,
            local_acceleration: self.accel,
            angular_velocity: [0.0, -self.yaw_rate, 0.0], // AMS2: yawing right is negative
            world_position: [p.position.x, p.position.z, -p.position.y],
            world_velocity: [v.x, v.z, -v.y],
            orientation: [forward.z.clamp(-1.0, 1.0).asin(), heading, right.z.clamp(-1.0, 1.0).asin()],
            ..Default::default()
        };

        for w in 0..4 {
            data.brake_temp[w] = p.brake_temp[w];
            // AMS2 counts rolling forward as negative.
            data.tyre_rps[w] = -p.wheel_angular_velocity[w].abs() * sign(forward_speed);
        }

        // Grip per wheel from the mod (26 October 2026): the force on the ground (N), and the slip angle from the
        // sideways sliding speed at the contact patch (BeamNG's lastSideSlip, m/s: it comes from
        // getSlipVelEnergy...) against the car's speed. No camber or steering torque in the packet.
        if p.native_wheel_load_n.iter().any(Option::is_some) {
            data.tyre_load = Some(p.native_wheel_load_n.map(|load| load.unwrap_or(0.0)));
        } else if p.wheel_load.iter().any(|&load| load > 0.0) {
            data.tyre_load = Some(p.wheel_load);
        }
        if p.lateral_slip_raw.iter().any(Option::is_some) && forward_speed.abs() > 5.0 {
            data.tyre_slip_angle =
                Some(p.lateral_slip_raw.map(|slip| slip.map_or(0.0, |side| side.atan2(forward_speed.abs()) * (180.0 / PI))));
        }
        data
    }
}

/// The C# `MathF.Sign`: 0 for zero.
fn sign(value: f32) -> f32 {
    if value > 0.0 {
        1.0
    } else if value < 0.0 {
        -1.0
    } else {
        0.0
    }
}

fn normalize(v: Vec3, fallback: Vec3) -> Vec3 {
    let len = v.length();
    if len > 0.5 {
        v * (1.0 / len)
    } else {
        fallback
    }
}

#[cfg(test)]
mod tests {
    use super::super::beamng_packet::test_layout as l;
    use super::*;
    use std::net::{Ipv4Addr, UdpSocket};
    use std::time::Duration;

    fn near(a: f32, b: f32) -> bool {
        (a - b).abs() < 0.01
    }

    /// The car of tools/beamng-test: on level "akagi", driving north (+Y) at `speed`, `heading` to the right of it.
    struct Car {
        sequence: u32,
        vehicle_id: u32,
        level: &'static str,
        model: &'static str,
        vehicle: &'static str,
        damage: f32,
        wall: f32,
        other_gap: f32,
        other_slip: f32,
        other_speed: f32,
    }

    impl Car {
        fn new() -> Self {
            Car {
                sequence: 0,
                vehicle_id: 7,
                level: "akagi",
                model: "200bx",
                vehicle: "Ibishu 200BX",
                damage: 0.0,
                wall: -1.0,
                other_gap: -1.0,
                other_slip: 0.0,
                other_speed: 0.0,
            }
        }

        /// A PCB2 packet in a buffer long enough for PCB8.
        fn packet(&mut self, t: f32, heading: f32, speed: f32) -> Vec<u8> {
            self.sequence += 1;
            let fwd = [heading.sin(), heading.cos(), 0.0];
            let mut p = vec![0u8; BeamNgPacket::SIZE_WITH_REPLAY];
            l::magic(&mut p, b"PCB2");
            l::u(&mut p, l::SEQUENCE, self.sequence);
            l::f(&mut p, l::SIM_TIME, t);
            l::u(&mut p, l::VEHICLE_ID, self.vehicle_id);
            l::s(&mut p, l::VEHICLE, 48, self.vehicle);
            l::s(&mut p, l::MODEL, 32, self.model);
            l::s(&mut p, l::LEVEL, 48, self.level);
            for (axis, value) in [10.0, 20.0, 3.0].into_iter().enumerate() {
                l::f(&mut p, l::POSITION + axis * 4, value);
            }
            for axis in 0..3 {
                l::f(&mut p, l::VELOCITY + axis * 4, fwd[axis] * speed);
                l::f(&mut p, l::FORWARD + axis * 4, fwd[axis]);
            }
            l::f(&mut p, l::UP + 8, 1.0);
            l::f(&mut p, l::RPM, 6500.0);
            l::f(&mut p, l::MAX_RPM, 7500.0);
            l::i(&mut p, l::GEAR, 3);
            l::f(&mut p, l::THROTTLE, 0.8);
            l::f(&mut p, l::STEERING, 0.3);
            l::f(&mut p, l::FUEL_RATIO, 0.5);
            l::f(&mut p, l::FUEL_VOLUME, 20.0);
            l::f(&mut p, l::FUEL_CAPACITY, 40.0);
            l::f(&mut p, l::WHEEL_SPEED, speed);
            l::f(&mut p, l::AIR_SPEED, speed);
            l::f(&mut p, l::WATER_TEMP, 90.0);
            l::f(&mut p, l::OIL_TEMP, 100.0);
            for (wheel, brake) in [200.0, 210.0, 150.0, 155.0].into_iter().enumerate() {
                l::f(&mut p, l::WHEEL_ANGULAR_VELOCITY + wheel * 4, 60.0);
                l::f(&mut p, l::WHEEL_RADIUS + wheel * 4, 0.3);
                l::f(&mut p, l::BRAKE_TEMP + wheel * 4, brake);
            }
            l::u(&mut p, l::FLAGS, 1 | 4);
            l::f(&mut p, l::DAMAGE, self.damage);
            l::f(&mut p, l::WALL_LEFT, self.wall);
            l::f(&mut p, l::WALL_RIGHT, -1.0);
            l::f(&mut p, l::WALL_NEAREST, self.wall);
            l::f(&mut p, l::WALL_BEARING, -90.0);
            l::u(&mut p, l::OTHER_COUNT, if self.other_gap >= 0.0 { 1 } else { 0 });
            l::f(&mut p, l::OTHER_GAP, self.other_gap);
            l::f(&mut p, l::OTHER_BEARING, 80.0);
            l::f(&mut p, l::OTHER_HEADING, 5.0);
            l::f(&mut p, l::OTHER_CLOSING, 0.5);
            l::f(&mut p, l::OTHER_SPEED, self.other_speed);
            l::f(&mut p, l::OTHER_SLIP, self.other_slip);
            l::f(&mut p, l::VEHICLE_WIDTH, 1.8);
            l::f(&mut p, l::VEHICLE_LENGTH, 4.4);
            p
        }
    }

    const BACKROADS: &str = "east_coast_usa/rallyStage/001-backroads";
    const LOOP: &str = "utah/timeTrial/002-loop";

    /// Makes the packet a PCB4 one with this mission and stage.
    fn game(mut p: Vec<u8>, mission: &str, flags: u32, time: f32, distance: f32, length: f32) -> Vec<u8> {
        l::magic(&mut p, b"PCB4");
        l::s(&mut p, l::MISSION_ID, 64, mission);
        l::s(&mut p, l::MISSION_TYPE, 24, if mission.is_empty() { "" } else { "rallyStage" });
        l::s(&mut p, l::MISSION_NAME, 48, if mission.is_empty() { "" } else { "SS Backroads Stage" });
        l::u(&mut p, l::GAME_FLAGS, flags);
        l::f(&mut p, l::STAGE_TIME, time);
        l::f(&mut p, l::STAGE_DISTANCE, distance);
        l::f(&mut p, l::STAGE_LENGTH, length);
        p
    }

    /// Makes the packet a PCB5 one with these laps.
    fn race(mut p: Vec<u8>, race_flags: u32, laps: u32, lap_count: u32, lap_time: f32, last_lap: f32) -> Vec<u8> {
        l::magic(&mut p, b"PCB5");
        l::f(&mut p, l::LAP_TIME, lap_time);
        l::f(&mut p, l::LAST_LAP_TIME, last_lap);
        l::u(&mut p, l::LAPS_COMPLETED, laps);
        l::u(&mut p, l::LAP_COUNT, lap_count);
        l::u(&mut p, l::RACE_FLAGS, race_flags);
        p
    }

    fn parsed(p: &[u8]) -> BeamNgPacket {
        BeamNgPacket::try_parse(p).unwrap()
    }

    #[test]
    fn the_mapper_turns_world_vectors_into_ams2_axes() {
        let mut car = Car::new();
        let mut mapper = BeamNgTelemetryMapper::default();
        let t = mapper.map(&parsed(&car.packet(0.0, 0.0, 20.0)), 7.0);
        assert_eq!((t.car_name.as_str(), t.car_class.as_str()), ("Ibishu 200BX", "200bx"));
        assert_eq!((t.game_state, t.session_state, t.race_state), (GameState::IngamePlaying, SessionState::Test, RaceState::Racing));
        // No lap-bound coaching
        assert!(!t.is_racing());
        // Straight on: forward is -z
        assert!(near(t.local_velocity[2], -20.0) && near(t.local_velocity[0], 0.0));
        assert!(near(t.speed, 20.0) && t.gear == 3 && near(t.rpm, 6500.0) && near(t.max_rpm, 7500.0));
        assert!(near(t.fuel_level, 0.5) && near(t.fuel_capacity, 40.0) && near(t.fuel_liters(), 20.0));
        assert!(t.abs_active && t.engine_active() && !t.tcs_active());
        assert!(near(t.steering, 0.3) && near(t.throttle, 0.8));
        assert_eq!((t.brake_temp, t.water_temp, t.oil_temp), ([200.0, 210.0, 150.0, 155.0], 90.0, 100.0));
        // World: BeamNG's Z up becomes AMS2's Y up
        assert_eq!((t.world_position, t.world_velocity), ([10.0, 3.0, -20.0], [0.0, 0.0, -20.0]));
        assert_eq!(t.tyre_rps, [-60.0; 4]);
        assert_eq!((t.position, t.num_participants, t.current_lap, t.last_lap_time, t.last_collision_index), (1, 1, 1, -1.0, -1));
        assert_eq!((t.lap_distance, t.current_lap_time, t.sequence_number), (0.0, 0.0, 1));
        let limits = t.track_limits.as_deref().unwrap();
        assert_eq!((limits.source.as_str(), limits.observed_at_utc, limits.track_id.as_str()), ("BeamNG.PCB2", 7.0, "akagi"));
        assert!(t.tyre_load.is_none() && t.tyre_slip_angle.is_none() && t.tyre_camber.is_none());

        // Accelerating: 20 -> 22 m/s in 0.1 s = 20 m/s² forward -> AMS2 local z negative.
        let mut a = t;
        for i in 1..=10 {
            a = mapper.map(&parsed(&car.packet(i as f32 * 0.01, 0.0, 20.0 + i as f32 * 0.2)), 0.0);
        }
        assert!(a.local_acceleration[2] < -10.0, "{}", a.local_acceleration[2]);

        // A right-hand corner: heading grows by 0.5 rad/s -> AMS2 yaw rate negative.
        let (mut time, mut heading) = (0.10f32, 0.0f32);
        let mut r = a;
        for _ in 0..30 {
            time += 0.0167;
            heading += 0.5 * 0.0167;
            r = mapper.map(&parsed(&car.packet(time, heading, 22.0)), 0.0);
        }
        assert!((r.angular_velocity[1] + 0.5).abs() < 0.05, "{}", r.angular_velocity[1]);
        // Centripetal to the right -> AMS2 local x (left positive) negative, like real AMS2 data.
        assert!(r.local_acceleration[0] < -5.0, "{}", r.local_acceleration[0]);
        assert!(r.lap_distance > 5.0 && r.current_lap_time > 0.4);
        assert!(near(mapper.ride_seconds(), r.current_lap_time));

        // Damage grows -> a collision reported as the last collision magnitude.
        time += 0.0167;
        car.damage = 1500.0;
        let hit = mapper.map(&parsed(&car.packet(time, heading, 22.0)), 0.0);
        assert!(hit.last_collision_magnitude >= 1500.0);
        // The same packet again (no time passed): nothing new.
        let again = mapper.map(&parsed(&car.packet(time, heading, 22.0)), 0.0);
        assert_eq!((again.last_collision_magnitude, again.lap_distance), (0.0, hit.lap_distance));

        // The vehicle is reset (its clock starts again): the ride time goes on, nothing is derived from the jump.
        let before = mapper.ride_seconds();
        let reset = mapper.map(&parsed(&car.packet(0.0, 0.0, 0.0)), 0.0);
        assert!(near(reset.current_lap_time, before) && reset.last_collision_magnitude == 0.0);
        assert_eq!(reset.tyre_rps, [-0.0; 4]);

        mapper.reset();
        let fresh = mapper.map(&parsed(&car.packet(50.0, 0.0, 10.0)), 0.0);
        assert_eq!((fresh.lap_distance, fresh.current_lap_time, fresh.local_acceleration), (0.0, 0.0, [0.0; 3]));
    }

    #[test]
    fn the_mapper_guards_what_the_game_may_send() {
        let mut car = Car::new();
        car.vehicle = "";
        let mut p = car.packet(1.0, 0.0, -10.0);
        // No usable direction: the fallbacks (forward +Y, up +Z)
        for axis in 0..3 {
            l::f(&mut p, l::FORWARD + axis * 4, 0.0);
            l::f(&mut p, l::UP + axis * 4, 0.0);
        }
        l::f(&mut p, l::VELOCITY, 0.0);
        l::f(&mut p, l::VELOCITY + 4, -10.0);
        l::f(&mut p, l::STEERING, 1.7);
        l::f(&mut p, l::FUEL_RATIO, 1.2);
        l::f(&mut p, l::FUEL_CAPACITY, 1.0);
        l::f(&mut p, l::HANDBRAKE, 0.9);
        l::u(&mut p, l::FLAGS, 2);
        let t = BeamNgTelemetryMapper::default().map(&parsed(&p), 0.0);
        assert_eq!((t.car_name.as_str(), t.steering, t.fuel_level, t.fuel_capacity), ("200bx", 1.0, 1.0, 0.0));
        assert!(t.tcs_active() && !t.engine_active() && !t.abs_active && t.car_flags & car_flags::HANDBRAKE != 0);
        // Reversing: the wheels count the other way, and forward speed is +z
        assert!(near(t.local_velocity[2], 10.0));
        assert_eq!(t.tyre_rps, [60.0; 4]);
        assert_eq!(t.orientation, [0.0, 0.0, 0.0]);
    }

    #[test]
    fn grip_per_wheel_from_the_observations() {
        // Legacy load (PCB3) when the native one is not there
        let mut car = Car::new();
        let mut p = car.packet(1.0, 0.0, 20.0);
        l::magic(&mut p, b"PCB3");
        l::f(&mut p, l::WHEEL_LOAD + 8, 4000.0);
        let t = BeamNgTelemetryMapper::default().map(&parsed(&p), 0.0);
        assert_eq!((t.tyre_load, t.tyre_slip_angle), (Some([0.0, 0.0, 4000.0, 0.0]), None));

        // PCB7: the load in N and the sideways sliding speed made a slip angle against the car's speed
        l::magic(&mut p, b"PCB7");
        for wheel in 0..4 {
            l::u(&mut p, l::WHEEL_OBSERVATION_FLAGS + wheel * 4, 1 | 64 | 512);
            l::f(&mut p, l::LATERAL_SLIP_RAW + wheel * 4, if wheel == 0 { 2.0 } else { 0.0 });
            l::f(&mut p, l::NATIVE_WHEEL_LOAD_N + wheel * 4, 3500.0 + wheel as f32);
        }
        l::f(&mut p, l::TYRE_WIDTH_M, 0.23);
        l::u(&mut p, l::WHEEL_OBSERVATION_FLAGS, 1 | 8 | 64 | 512);
        let t = BeamNgTelemetryMapper::default().map(&parsed(&p), 0.0);
        assert_eq!(t.tyre_load, Some([3500.0, 3501.0, 3502.0, 3503.0]));
        let slip = t.tyre_slip_angle.unwrap();
        assert!((slip[0] - 2f32.atan2(20.0).to_degrees()).abs() < 1e-3 && slip[1] == 0.0);
        assert!(t.tyre_camber.is_none() && t.steering_shaft_torque.is_nan());
        // The observations reach the frame
        assert!((t.track_limits.unwrap().wheels[0].width_m.unwrap() - 0.23).abs() < 1e-6);
        // Too slow for an angle
        let mut slow = car.packet(1.0, 0.0, 4.0);
        slow[700..912].copy_from_slice(&p[700..912]);
        l::magic(&mut slow, b"PCB7");
        assert!(BeamNgTelemetryMapper::default().map(&parsed(&slow), 0.0).tyre_slip_angle.is_none());
    }

    #[test]
    fn a_stage_a_replay_and_what_the_frame_says_of_them() {
        let mut car = Car::new();
        let packet = parsed(&game(car.packet(80.0, 0.0, 25.0), BACKROADS, 1 | 4 | 16, 326.0, 6000.0, 5400.0));
        let mut frame = TelemetryData { world_position: [1.0, 2.0, 3.0], ..Default::default() };
        BeamNgUdpReader::apply_stage(&mut frame, &packet);
        assert_eq!((frame.session_state, frame.track_length, frame.lap_distance), (SessionState::TimeAttack, 5400.0, 5400.0));
        assert_eq!((frame.current_lap_time, frame.laps_completed, frame.current_lap, frame.last_lap_time), (326.0, 1, 2, 326.0));

        // No replay information (before PCB8): nothing is claimed either way.
        BeamNgUdpReader::apply_replay(&mut frame, &packet);
        let replay = frame.replay.clone().unwrap();
        assert_eq!((replay.active, replay.position_seconds, replay.timeline_id.as_str()), (None, None, ""));
        assert_eq!((replay.focus_id.as_str(), replay.focus_world_position), ("beamng-vehicle:7", Some([1.0, 2.0, 3.0])));
        assert!(replay.vehicle_telemetry_available && !replay.inputs_available && !replay.wheel_telemetry_available);
        assert_eq!(frame.session_state, SessionState::TimeAttack);

        // A replay of another car than the one in the packet
        let mut p = car.packet(80.0, 0.0, 25.0);
        l::magic(&mut p, b"PCB8");
        l::u(&mut p, l::REPLAY_FLAGS, 1 | 2 | 4 | 8 | 32);
        l::f(&mut p, l::REPLAY_POSITION_SECONDS, 12.5);
        l::u(&mut p, l::REPLAY_SERIAL, 3);
        l::u(&mut p, l::REPLAY_FOCUS_VEHICLE_ID, 99);
        BeamNgUdpReader::apply_replay(&mut frame, &parsed(&p));
        let replay = frame.replay.clone().unwrap();
        assert_eq!((frame.game_state, frame.session_state, frame.viewing_other_car), (GameState::IngamePaused, SessionState::Test, true));
        assert_eq!((replay.active, replay.position_seconds, replay.timeline_id.as_str()), (Some(true), Some(12.5), "beamng-replay:3"));
        assert!(!replay.vehicle_telemetry_available && !replay.inputs_available);

        // Known to be live, with the wheels found: inputs and wheels count.
        l::magic(&mut p, b"PCB8");
        l::u(&mut p, l::REPLAY_FLAGS, 1);
        l::u(&mut p, l::WHEEL_STATE, 0x8000);
        let mut live = TelemetryData::default();
        BeamNgUdpReader::apply_replay(&mut live, &parsed(&p));
        let replay = live.replay.unwrap();
        assert_eq!((replay.active, live.viewing_other_car), (Some(false), false));
        assert!(replay.vehicle_telemetry_available && replay.inputs_available && replay.wheel_telemetry_available);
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

    /// A reader on a port the system picked as free, with the game "running", and a socket to send to it.
    fn open_reader() -> (BeamNgUdpReader, UdpSocket) {
        for _ in 0..20 {
            let port = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap().local_addr().unwrap().port();
            let mut reader = BeamNgUdpReader::with_source(port, Box::new(|| true));
            // Opens the port; no ride yet.
            let nothing = reader.read_telemetry();
            if reader.receiver.is_open() {
                assert!(nothing.is_none() && reader.last_connect_error().is_none() && !reader.try_connect());
                let sender = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();
                sender.connect((Ipv4Addr::LOCALHOST, port)).unwrap();
                return (reader, sender);
            }
        }
        panic!("no free UDP port");
    }

    /// Sends a packet and reads the frame the reader makes of it.
    fn send(reader: &mut BeamNgUdpReader, sender: &UdpSocket, packet: &[u8]) -> Option<TelemetryData> {
        let before = reader.packets_received();
        sender.send(packet).unwrap();
        assert!(wait_for(|| reader.packets_received() > before), "the packet did not arrive");
        reader.read_telemetry()
    }

    /// The live part of tools/beamng-test over a real socket on this computer: rides, missions, a stage, a time
    /// trial, the damage to others and a replay.
    #[test]
    fn rides_missions_stages_and_races_over_udp() {
        use std::sync::{Arc, Mutex};

        let (mut reader, sender) = open_reader();
        let heard = Arc::new(Mutex::new(Vec::new()));
        let sink = heard.clone();
        reader.set_connection_changed(Some(Box::new(move |connected| sink.lock().unwrap().push(connected))));
        let reader = &mut reader;
        let mut car = Car::new();

        // A packet without a valid label is ignored
        let mut junk = car.packet(0.0, 0.0, 20.0);
        l::magic(&mut junk, b"XXXX");
        assert!(send(reader, &sender, &junk).is_none() && !reader.is_connected());

        // Straight on, 20 m/s, the level comes along at once.
        let t = send(reader, &sender, &car.packet(0.0, 0.0, 20.0)).unwrap();
        assert!(reader.is_connected() && reader.try_connect());
        assert_eq!((t.track_name.as_str(), t.translated_track_name.as_str(), t.car_name.as_str()), ("akagi", "akagi", "Ibishu 200BX"));
        assert_eq!((t.game_state, t.session_state, reader.protocol_version()), (GameState::IngamePlaying, SessionState::Test, 2));
        assert!(reader.damage().is_none() && reader.stunt().is_none() && near(reader.wheel_radius(), 0.3));
        assert!(!reader.times_stages() && reader.reports_damage() && reader.mission_id().is_empty());

        // Another vehicle: first one closing frame, then a new ride.
        car.vehicle_id = 99;
        let switch = send(reader, &sender, &car.packet(0.5, 0.0, 22.0)).unwrap();
        assert_eq!((switch.game_state, switch.speed, switch.replay), (GameState::FrontEnd, 0.0, None));
        assert!(!reader.is_connected() && reader.wheel_radius() == 0.0);
        let new_ride = send(reader, &sender, &car.packet(0.52, 0.0, 22.0)).unwrap();
        assert!(new_ride.game_state == GameState::IngamePlaying && new_ride.current_lap_time < 0.1);

        // Getting out (walking = BeamNG's "Unicycle"): the ride is over and walking is no new ride.
        let mut walker = Car::new();
        (walker.vehicle_id, walker.model, walker.vehicle) = (100, "unicycle", "Unicycle");
        assert_eq!(send(reader, &sender, &walker.packet(0.55, 0.0, 1.5)).unwrap().game_state, GameState::FrontEnd);
        assert!(send(reader, &sender, &walker.packet(0.57, 0.0, 1.5)).is_none());
        assert_eq!(send(reader, &sender, &car.packet(0.6, 0.0, 22.0)).unwrap().game_state, GameState::IngamePlaying);

        // Level not known yet: the ride only gets a general name after 3 s.
        (car.vehicle_id, car.level) = (5, "");
        assert_eq!(send(reader, &sender, &car.packet(0.0, 0.0, 10.0)).unwrap().game_state, GameState::FrontEnd);
        assert_eq!(send(reader, &sender, &car.packet(0.02, 0.0, 10.0)).unwrap().track_name, "");
        assert_eq!(send(reader, &sender, &car.packet(3.5, 0.0, 10.0)).unwrap().track_name, "beamng");

        // A NaN from the game must not leak through.
        let mut nan = car.packet(3.6, 0.0, 10.0);
        l::f(&mut nan, l::RPM, f32::NAN);
        assert_eq!(send(reader, &sender, &nan).unwrap().rpm, 0.0);

        // The surroundings
        (car.wall, car.other_gap, car.other_slip, car.other_speed) = (0.4, 2.5, 30.0, 18.0);
        send(reader, &sender, &car.packet(3.7, 0.0, 10.0)).unwrap();
        let prox = reader.proximity();
        assert!(prox.has_wall() && near(prox.wall_nearest, 0.4) && near(prox.wall_bearing_deg, -90.0) && prox.wall_right.is_nan());
        assert!(prox.has_other() && prox.other_count == 1 && near(prox.other_gap, 2.5) && near(prox.other_slip_deg, 30.0));
        assert!((prox.other_speed_kmh() - 64.8).abs() < 0.2);

        // An old bridge (PCB1, 308 bytes) must simply keep working, without measurements.
        let mut legacy = car.packet(3.8, 0.0, 10.0);
        legacy.truncate(BeamNgPacket::SIZE);
        l::magic(&mut legacy, b"PCB1");
        assert_eq!(send(reader, &sender, &legacy).unwrap().game_state, GameState::IngamePlaying);
        assert!(reader.protocol_version() == 1 && !reader.proximity().has_wall() && !reader.proximity().has_other());
        (car.wall, car.other_gap) = (-1.0, -1.0);

        // The mission starts while driving freely: the ride is over, and the loading is no ride.
        let loading = send(reader, &sender, &game(car.packet(3.9, 0.0, 0.0), "", 2, 0.0, 0.0, 0.0)).unwrap();
        assert_eq!(loading.game_state, GameState::FrontEnd);
        (car.vehicle_id, car.level) = (12, "east_coast_usa");
        assert!(send(reader, &sender, &game(car.packet(4.0, 0.0, 0.0), "", 2, 0.0, 0.0, 0.0)).is_none());

        // On the start: the stage is known, the clock does not run yet.
        let ready = send(reader, &sender, &game(car.packet(0.1, 0.0, 0.0), BACKROADS, 1 | 4, 0.0, 0.0, 5400.0)).unwrap();
        assert_eq!((ready.game_state, ready.session_state), (GameState::IngamePlaying, SessionState::TimeAttack));
        assert_eq!((ready.track_name.as_str(), ready.track_length), ("SS Backroads Stage", 5400.0));
        assert!(reader.times_stages() && reader.protocol_version() == 4 && reader.mission_id() == BACKROADS);
        assert_eq!((ready.current_lap_time, ready.laps_completed), (0.0, 0));

        let running = send(reader, &sender, &game(car.packet(80.0, 0.0, 25.0), BACKROADS, 1 | 4 | 8, 83.4, 1350.0, 5400.0)).unwrap();
        assert!(near(running.current_lap_time, 83.4) && near(running.lap_distance, 1350.0) && running.laps_completed == 0);

        let mut note = race(game(car.packet(120.0, 0.0, 0.0), BACKROADS, 1 | 4 | 8, 124.0, 2100.0, 5400.0), 1 | 8, 0, 0, 0.0, 0.0);
        l::s(&mut note, l::PACENOTE, 64, "left 4 tightens");
        l::u(&mut note, l::PACENOTE_SERIAL, 18);
        l::u(&mut note, l::RECOVERIES, 1);
        let called = send(reader, &sender, &note).unwrap();
        assert!(reader.protocol_version() == 5 && reader.last_pacenote() == "left 4 tightens" && reader.recoveries() == 1);
        // The stage goes before the race under it
        assert!(!reader.in_game_race() && called.session_state == SessionState::TimeAttack && near(called.current_lap_time, 124.0));

        let finished = send(reader, &sender, &game(car.packet(330.0, 0.0, 20.0), BACKROADS, 1 | 4 | 16, 326.0, 5400.0, 5400.0)).unwrap();
        assert!(finished.laps_completed == 1 && near(finished.last_lap_time, 326.0) && near(finished.current_lap_time, 326.0));

        // Back to free driving (same car): the mission is over, so the ride too; after that "Test" again.
        assert_eq!(send(reader, &sender, &game(car.packet(331.0, 0.0, 5.0), "", 0, 0.0, 0.0, 0.0)).unwrap().game_state, GameState::FrontEnd);
        let free_roam = send(reader, &sender, &game(car.packet(331.1, 0.0, 5.0), "", 0, 0.0, 0.0, 0.0)).unwrap();
        assert_eq!((free_roam.session_state, free_roam.track_name.as_str()), (SessionState::Test, "east_coast_usa"));
        assert!(!reader.times_stages() && reader.last_pacenote().is_empty());

        // A Time Trial (PCB5): the game's laps.
        car.level = "utah";
        let lap = |car: &mut Car, sim_time: f32, laps: u32, lap_time: f32, last_lap: f32| {
            race(game(car.packet(sim_time, 0.0, 20.0), LOOP, 1, 0.0, 0.0, 0.0), 1 | 2 | 8, laps, 3, lap_time, last_lap)
        };
        // Another mission: the ride changes
        assert_eq!(send(reader, &sender, &lap(&mut car, 500.0, 0, 0.0, 0.0)).unwrap().game_state, GameState::FrontEnd);
        let lap1 = send(reader, &sender, &lap(&mut car, 500.25, 0, 1.0, 0.0)).unwrap();
        assert!(lap1.session_state == SessionState::TimeAttack && reader.in_game_race() && !reader.times_stages());
        assert!(lap1.laps_in_event == 3 && near(lap1.current_lap_time, 1.0) && lap1.laps_completed == 0 && lap1.last_lap_time < 0.0);
        assert_eq!(lap1.track_name, "SS Backroads Stage");
        // 10 s at 20 m/s
        let mut lap_frame = lap1;
        for i in 1..=40 {
            lap_frame = send(reader, &sender, &lap(&mut car, 500.25 + i as f32 * 0.25, 0, 1.0 + i as f32 * 0.25, 0.0)).unwrap();
        }
        let lap_one_distance = lap_frame.lap_distance;
        let lap2 = send(reader, &sender, &lap(&mut car, 510.5, 1, 0.1, 11.1)).unwrap();
        assert!(lap2.laps_completed == 1 && lap2.current_lap == 2 && near(lap2.last_lap_time, 11.1) && near(lap2.current_lap_time, 0.1));
        // The lap length is measured, and the distance starts again
        assert!((lap2.track_length - lap_one_distance).abs() < 10.0 && lap2.track_length > 150.0 && lap2.lap_distance < 10.0);

        // PCB5: the damage to others is unknown (NaN) - only with PCB3's wheels and damage is there a stunt frame.
        assert!(reader.stunt().unwrap().damage_dealt.is_nan());
        // PCB6: the damage to other cars
        let mut dealt = lap(&mut car, 511.0, 1, 0.6, 11.1);
        l::magic(&mut dealt, b"PCB6");
        l::f(&mut dealt, l::DAMAGE_DEALT, 12345.0);
        l::u(&mut dealt, l::CARS_HIT, 3);
        l::u(&mut dealt, l::CARS_WRECKED, 1);
        l::f(&mut dealt, l::OTHER_GAP, 4.0);
        send(reader, &sender, &dealt).unwrap();
        let stunt = reader.stunt().unwrap().clone();
        assert_eq!((reader.protocol_version(), stunt.damage_dealt, stunt.cars_wrecked, stunt.other_gap), (6, 12345.0, 1, 4.0));
        assert_eq!((stunt.sim_time, stunt.forward, stunt.up), (511.0, Vec3::UNIT_Y, Vec3::UNIT_Z));
        assert!(!stunt.wheel_contact_known && reader.damage().unwrap().parts_lost == 0);

        // PCB8: native playback reaches the frame without inventing recorded inputs or a race field, and the live
        // mission and co-driver state are not described as part of a replay.
        let mut replayed = lap(&mut car, 511.2, 1, 0.8, 11.1);
        l::magic(&mut replayed, b"PCB8");
        l::u(&mut replayed, l::REPLAY_FLAGS, 1 | 2 | 8 | 16 | 32);
        l::f(&mut replayed, l::REPLAY_POSITION_SECONDS, 12.5);
        l::f(&mut replayed, l::REPLAY_SPEED, 2.0);
        l::u(&mut replayed, l::REPLAY_SERIAL, 3);
        l::u(&mut replayed, l::REPLAY_FOCUS_VEHICLE_ID, 12);
        let frame8 = send(reader, &sender, &replayed).unwrap();
        assert_eq!((frame8.game_state, frame8.session_state, frame8.viewing_other_car), (GameState::IngameReplay, SessionState::Test, false));
        let replay = frame8.replay.unwrap();
        assert_eq!((replay.active, replay.position_seconds, replay.playback_speed), (Some(true), Some(12.5), Some(2.0)));
        assert!(replay.vehicle_telemetry_available && !replay.inputs_available && !replay.wheel_telemetry_available && !replay.field_available);
        assert_eq!((replay.timeline_id.as_str(), frame8.track_name.as_str()), ("beamng-replay:3", "utah"));
        assert!(!reader.times_stages() && !reader.in_game_race() && reader.last_pacenote().is_empty());
        l::u(&mut replayed, l::REPLAY_FLAGS, 1 | 2 | 4 | 8 | 16 | 32);
        assert_eq!(send(reader, &sender, &replayed).unwrap().game_state, GameState::IngamePaused);

        // Disconnecting frees the port and tells it once; the handler heard every ride begin and end.
        assert!(reader.is_connected());
        reader.disconnect();
        assert!(!reader.is_connected() && !reader.receiver.is_open() && reader.stunt().is_none());
        let heard = heard.lock().unwrap();
        assert_eq!(heard.len(), 14, "{heard:?}");
        assert!(heard.chunks(2).all(|pair| pair == [true, false]));
    }

    #[test]
    fn silence_ends_the_ride_with_one_closing_frame() {
        let (mut reader, sender) = open_reader();
        let mut car = Car::new();
        (car.wall, car.other_gap) = (0.4, 2.5);
        assert!(send(&mut reader, &sender, &car.packet(0.0, 0.0, 20.0)).is_some());
        assert!(reader.is_connected() && reader.proximity().has_wall());
        // After 2 s of silence one closing frame, after that nothing.
        std::thread::sleep(Duration::from_millis(SILENCE_MS as u64 + 100));
        assert!(!reader.try_connect());
        let end = reader.read_telemetry().unwrap();
        assert!(end.game_state == GameState::FrontEnd && end.speed == 0.0 && !reader.is_connected());
        // After the ride nothing is measured any more
        assert!(!reader.proximity().has_wall() && !reader.proximity().has_other());
        assert!(reader.read_telemetry().is_none());
        // The game is still there: the port stays open for the next ride.
        assert!(reader.receiver.is_open());

        // Port taken: a second reader reports that neatly.
        let mut second = BeamNgUdpReader::with_source(reader.receiver.port(), Box::new(|| true));
        assert!(second.read_telemetry().is_none() && second.last_connect_error().is_some());
    }

    #[test]
    fn without_the_game_the_port_is_not_opened_and_is_freed_after_the_ride() {
        use std::sync::atomic::{AtomicBool, Ordering};
        use std::sync::Arc;

        let running = Arc::new(AtomicBool::new(false));
        let is_running = running.clone();
        let port = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).unwrap().local_addr().unwrap().port();
        let mut reader = BeamNgUdpReader::with_source(port, Box::new(move || is_running.load(Ordering::SeqCst)));
        assert_eq!(reader.game_name(), "BeamNG.drive");
        assert!(reader.read_telemetry().is_none() && !reader.receiver.is_open());
        running.store(true, Ordering::SeqCst);
        assert!(reader.read_telemetry().is_none());
        if !reader.receiver.is_open() {
            return; // another program took the port in between
        }
        // No packets and the game gone: the port is given back.
        running.store(false, Ordering::SeqCst);
        assert!(reader.read_telemetry().is_none() && !reader.receiver.is_open());
    }
}
