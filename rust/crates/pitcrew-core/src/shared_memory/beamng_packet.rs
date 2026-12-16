//! Port of `SharedMemory/BeamNGPacket.cs`.

use super::bytes::{c_string_utf8_lossy, f32_at, i32_at, u32_at};
use crate::models::{Vec3, VehicleDamage};
use crate::drift::DriftProximity;
use crate::models::{TrackLimitTelemetry, WheelTrackTelemetry};

/// One packet of the PitCrew bridge in BeamNG (PitCrew.Services/Integrations/BeamNG/pitcrew.lua). The order and
/// width of the fields must be exactly those of getStructDefinition in that Lua file. All fields are 4 bytes (or a
/// multiple), so there is no padding and the offsets simply add up.
///
/// "PCB2" has the measurements of the surroundings at the end (walls and other cars, for the drift points). "PCB3"
/// after that the wheels (ground contact, off, flat) and the damage per part, for the destruction mode and the damage
/// in the drift scoring. "PCB4" after that the state of the game from the game engine (pitcrew_game.lua): the mission,
/// a loading screen, and in a rally stage the official time, distance and length. "PCB5" after that the player's laps
/// in a race of the game (Time Trials) and the co-driver's last note. "PCB6" after that the damage the car did to
/// other cars (destruction mode: a monster truck wrecks the other). "PCB7" adds explicitly available native
/// wheel/material and race observations. "PCB8" appends explicit native replay state and image time. "PCB1" to "PCB7"
/// are still read: whoever has not updated the bridge in BeamNG yet just drives on, only without what came later.
#[derive(Debug, Clone, PartialEq)]
pub struct BeamNgPacket {
    /// The number from the label: 1 for PCB1 to 8 for PCB8.
    pub version: i32,

    pub sequence: u32,
    pub sim_time: f32,
    pub vehicle_id: u32,
    pub vehicle: String,
    pub model: String,
    pub level: String,
    pub position: Vec3,
    pub velocity: Vec3,
    pub forward: Vec3,
    pub up: Vec3,
    pub rpm: f32,
    pub max_rpm: f32,
    pub gear: i32,
    pub throttle: f32,
    pub brake: f32,
    pub clutch: f32,
    pub handbrake: f32,
    pub steering: f32,
    pub fuel_ratio: f32,
    pub fuel_volume: f32,
    pub fuel_capacity: f32,
    pub wheel_speed: f32,
    pub air_speed: f32,
    pub water_temp: f32,
    pub oil_temp: f32,
    pub wheel_angular_velocity: [f32; 4],
    pub wheel_radius: [f32; 4],
    pub brake_temp: [f32; 4],
    pub flags: u32,
    pub damage: f32,

    // Surroundings (PCB2 only). Distances are -1 when nothing was measured; zero would mean "touching the wall".
    pub wall_left: f32,
    pub wall_right: f32,
    pub wall_nearest: f32,
    pub wall_bearing: f32,
    pub other_count: u32,
    pub other_gap: f32,
    pub other_bearing: f32,
    pub other_heading: f32,
    pub other_closing: f32,
    pub other_speed: f32,
    pub other_slip: f32,
    pub vehicle_width: f32,
    pub vehicle_length: f32,

    // Wheels and damage (PCB3 only).
    /// Force on the ground per wheel (N), FL FR RL RR; zero in the air.
    pub wheel_load: [f32; 4],
    /// Bits 0-3 on the ground, 4-7 wheel off, 8-11 tyre flat, 15 all four found.
    pub wheel_state: u32,
    pub destruction: f32,
    pub parts_damaged: u32,
    pub parts_lost: u32,
    pub alignment_damage: f32,
    pub alignment_axle: u32,
    pub last_lost_part: String,

    // The state of the game (PCB4 only).
    /// The running mission, e.g. "east_coast_usa/rallyStage/001-backroads"; empty without one.
    pub mission_id: String,
    /// Kind of mission: "rallyStage", "rallyLoop", "timeTrial" ...
    pub mission_type: String,
    /// The name as the game shows it (in the game's language).
    pub mission_name: String,
    /// 1 mission, 2 mission starts/stops, 4 rally stage, 8 clock runs, 16 finished, 32 scenario.
    pub game_flags: u32,
    /// Official stage time (s), to 0.1 s.
    pub stage_time: f32,
    pub stage_distance: f32,
    pub stage_length: f32,
    /// Counts up at every (re)start of a stage.
    pub stage_serial: u32,
    /// Times put back on the road this stage.
    pub recoveries: u32,
    pub checkpoints: u32,

    // Laps in a race of the game and the co-driver (PCB5 only).
    pub race_time: f32,
    /// Time in the running lap (s).
    pub lap_time: f32,
    /// Previous lap (s), 0 = none yet.
    pub last_lap_time: f32,
    pub laps_completed: u32,
    pub lap_count: u32,
    /// 1 race known, 2 closed circuit, 4 finished, 8 running.
    pub race_flags: u32,
    /// The last note the co-driver read out, e.g. "left 4 tightens"; empty without one.
    pub pacenote: String,
    pub pacenote_serial: u32,

    // Damage to other cars (PCB6 only).
    /// Damage other cars took while they touched us or just after, added up since the bridge started in this car
    /// (BeamNG's own damage unit, like [`damage`](Self::damage)). NaN without PCB6.
    pub damage_dealt: f32,
    /// Cars with at least 500 damage from us.
    pub cars_hit: u32,
    /// Cars with at least 10,000 damage from us: a write-off.
    pub cars_wrecked: u32,

    // PCB7: absent, nonfinite or negative-sentinel values stay `None`. Legacy fields above keep their old semantics.
    pub observation_flags: u32,
    pub wheel_observation_flags: [u32; 4],
    pub contact_material1_raw: Option<[i32; 4]>,
    pub contact_material2_raw: Option<[i32; 4]>,
    pub dynamic_radius_m: [Option<f32>; 4],
    pub tyre_width_m: [Option<f32>; 4],
    pub contact_depth_m: [Option<f32>; 4],
    pub longitudinal_slip_raw: [Option<f32>; 4],
    pub lateral_slip_raw: [Option<f32>; 4],
    pub slip_energy_raw: [Option<f32>; 4],
    pub peak_force_raw: [Option<f32>; 4],
    pub native_wheel_load_n: [Option<f32>; 4],
    pub native_on_road: Option<i32>,
    pub native_invalid_lap: Option<i32>,
    pub native_placement: Option<i32>,
    pub native_segment: Option<i32>,
    /// Vehicle simulation seconds since the mailbox counter changed; this clock can pause with physics.
    pub game_observation_age_s: Option<f32>,
    pub native_wheel_count: Option<u32>,
    pub measured_body_width_m: Option<f32>,
    pub measured_body_length_m: Option<f32>,

    // PCB8: the GE replay clock is clip time, not race time. Unknown mode never means live.
    pub replay_flags: u32,
    pub replay_position_seconds: Option<f32>,
    pub replay_playback_speed: Option<f32>,
    pub replay_serial: u32,
    pub replay_focus_vehicle_id: Option<u32>,
}

impl BeamNgPacket {
    /// Smallest packet that is read (PCB1, without measurements of the surroundings).
    pub const SIZE: usize = 308;
    /// PCB2: the same packet with thirteen fields about the surroundings after it.
    pub const SIZE_WITH_PROXIMITY: usize = 360;
    /// PCB3: after that the wheels and the damage (18 fields, 72 bytes).
    pub const SIZE_WITH_DAMAGE: usize = 432;
    /// PCB4: after that the state of the game (mission, rally stage; 164 bytes).
    pub const SIZE_WITH_GAME: usize = 596;
    /// PCB5: after that the laps in a race of the game and the last note (92 bytes).
    pub const SIZE_WITH_RACE: usize = 688;
    /// PCB6: after that the damage to other cars (12 bytes).
    pub const SIZE_WITH_DEALT: usize = 700;
    /// PCB7: explicit availability, native wheel/material and mission observations (append-only).
    pub const SIZE_WITH_OBSERVATIONS: usize = 912;
    /// PCB8: native replay state and image clock from the game engine (append-only).
    pub const SIZE_WITH_REPLAY: usize = 932;

    pub const MAGIC: &'static [u8; 4] = b"PCB1";
    pub const MAGIC_WITH_PROXIMITY: &'static [u8; 4] = b"PCB2";
    pub const MAGIC_WITH_DAMAGE: &'static [u8; 4] = b"PCB3";
    pub const MAGIC_WITH_GAME: &'static [u8; 4] = b"PCB4";
    pub const MAGIC_WITH_RACE: &'static [u8; 4] = b"PCB5";
    pub const MAGIC_WITH_DEALT: &'static [u8; 4] = b"PCB6";
    pub const MAGIC_WITH_OBSERVATIONS: &'static [u8; 4] = b"PCB7";
    pub const MAGIC_WITH_REPLAY: &'static [u8; 4] = b"PCB8";

    pub fn in_mission(&self) -> bool {
        self.game_flags & 1 != 0
    }
    /// A mission starts or stops: loading screen, fade, cars being placed.
    pub fn mission_transition(&self) -> bool {
        self.game_flags & 2 != 0
    }
    /// A rally stage of the game with time, distance and length.
    pub fn rally_stage(&self) -> bool {
        self.game_flags & 4 != 0 && self.stage_length > 0.0
    }
    pub fn stage_running(&self) -> bool {
        self.game_flags & 8 != 0
    }
    pub fn stage_complete(&self) -> bool {
        self.game_flags & 16 != 0
    }

    /// `None` when the bridge does not say whether a replay plays.
    pub fn replay_active(&self) -> Option<bool> {
        (self.replay_flags & 1 != 0).then_some(self.replay_flags & 2 != 0)
    }
    pub fn replay_paused(&self) -> Option<bool> {
        (self.replay_active() == Some(true)).then_some(self.replay_flags & 4 != 0)
    }

    /// A race of the game with the player in it (Time Trials and the like).
    pub fn in_race(&self) -> bool {
        self.race_flags & 1 != 0
    }
    pub fn race_closed(&self) -> bool {
        self.race_flags & 2 != 0
    }
    pub fn race_complete(&self) -> bool {
        self.race_flags & 4 != 0
    }

    /// Do we know which wheels touch the ground? Only from PCB3, and only when all four were found.
    pub fn wheel_contact_known(&self) -> bool {
        self.version >= 3 && self.wheel_state & 0x8000 != 0
    }
    /// Bits FL FR RL RR: this wheel touches the ground.
    pub fn wheel_contact(&self) -> i32 {
        (self.wheel_state & 0xF) as i32
    }
    pub fn wheels_broken(&self) -> i32 {
        ((self.wheel_state >> 4) & 0xF) as i32
    }
    pub fn tyres_deflated(&self) -> i32 {
        ((self.wheel_state >> 8) & 0xF) as i32
    }

    pub fn abs_active(&self) -> bool {
        self.flags & 1 != 0
    }
    pub fn traction_control_active(&self) -> bool {
        self.flags & 2 != 0
    }
    pub fn engine_running(&self) -> bool {
        self.flags & 4 != 0
    }

    /// Reads PCB1–PCB8, or `None` for an unknown label or a truncated packet.
    pub fn try_parse(data: &[u8]) -> Option<BeamNgPacket> {
        if data.len() < Self::SIZE {
            return None;
        }
        let label = &data[..4];
        let replay = label == Self::MAGIC_WITH_REPLAY;
        let observations = replay || label == Self::MAGIC_WITH_OBSERVATIONS;
        let dealt = observations || label == Self::MAGIC_WITH_DEALT;
        let race = dealt || label == Self::MAGIC_WITH_RACE;
        let game = race || label == Self::MAGIC_WITH_GAME;
        let damage = game || label == Self::MAGIC_WITH_DAMAGE;
        let proximity = damage || label == Self::MAGIC_WITH_PROXIMITY;
        if !proximity && label != Self::MAGIC {
            return None;
        }
        if (proximity && data.len() < Self::SIZE_WITH_PROXIMITY)
            || (damage && data.len() < Self::SIZE_WITH_DAMAGE)
            || (game && data.len() < Self::SIZE_WITH_GAME)
            || (race && data.len() < Self::SIZE_WITH_RACE)
            || (dealt && data.len() < Self::SIZE_WITH_DEALT)
            || (observations && data.len() < Self::SIZE_WITH_OBSERVATIONS)
            || (replay && data.len() < Self::SIZE_WITH_REPLAY)
        {
            return None;
        }

        let mut r = Cursor { data, at: 4 };

        // Order of assignment = order in the packet.
        let mut packet = BeamNgPacket {
            sequence: r.u(),
            sim_time: r.f(),
            vehicle_id: r.u(),
            vehicle: r.s(48),
            model: r.s(32),
            level: r.s(48),
            position: r.v(),
            velocity: r.v(),
            forward: r.v(),
            up: r.v(),
            rpm: r.f(),
            max_rpm: r.f(),
            gear: r.i(),
            throttle: r.f(),
            brake: r.f(),
            clutch: r.f(),
            handbrake: r.f(),
            steering: r.f(),
            fuel_ratio: r.f(),
            fuel_volume: r.f(),
            fuel_capacity: r.f(),
            wheel_speed: r.f(),
            air_speed: r.f(),
            water_temp: r.f(),
            oil_temp: r.f(),
            wheel_angular_velocity: r.a(),
            wheel_radius: r.a(),
            brake_temp: r.a(),
            flags: r.u(),
            damage: r.f(),

            version: if replay {
                8
            } else if observations {
                7
            } else if dealt {
                6
            } else if race {
                5
            } else if game {
                4
            } else if damage {
                3
            } else if proximity {
                2
            } else {
                1
            },
            wall_left: if proximity { r.f() } else { -1.0 },
            wall_right: if proximity { r.f() } else { -1.0 },
            wall_nearest: if proximity { r.f() } else { -1.0 },
            wall_bearing: if proximity { r.f() } else { 0.0 },
            other_count: if proximity { r.u() } else { 0 },
            other_gap: if proximity { r.f() } else { -1.0 },
            other_bearing: if proximity { r.f() } else { 0.0 },
            other_heading: if proximity { r.f() } else { 0.0 },
            other_closing: if proximity { r.f() } else { 0.0 },
            other_speed: if proximity { r.f() } else { 0.0 },
            other_slip: if proximity { r.f() } else { 0.0 },
            vehicle_width: if proximity { r.f() } else { 0.0 },
            vehicle_length: if proximity { r.f() } else { 0.0 },

            wheel_load: if damage { r.a() } else { [0.0; 4] },
            wheel_state: if damage { r.u() } else { 0 },
            destruction: if damage { r.f().clamp(0.0, 1.0) } else { 0.0 },
            parts_damaged: if damage { r.u() } else { 0 },
            parts_lost: if damage { r.u() } else { 0 },
            alignment_damage: if damage { r.f().clamp(0.0, 1.0) } else { 0.0 },
            alignment_axle: if damage { r.u() } else { 0 },
            last_lost_part: if damage { r.s(32) } else { String::new() },

            mission_id: if game { r.s(64) } else { String::new() },
            mission_type: if game { r.s(24) } else { String::new() },
            mission_name: if game { r.s(48) } else { String::new() },
            game_flags: if game { r.u() } else { 0 },
            stage_time: if game { r.f().max(0.0) } else { 0.0 },
            stage_distance: if game { r.f().max(0.0) } else { 0.0 },
            stage_length: if game { r.f().max(0.0) } else { 0.0 },
            stage_serial: if game { r.u() } else { 0 },
            recoveries: if game { r.u() } else { 0 },
            checkpoints: if game { r.u() } else { 0 },

            race_time: if race { r.f().max(0.0) } else { 0.0 },
            lap_time: if race { r.f().max(0.0) } else { 0.0 },
            last_lap_time: if race { r.f().max(0.0) } else { 0.0 },
            laps_completed: if race { r.u() } else { 0 },
            lap_count: if race { r.u() } else { 0 },
            race_flags: if race { r.u() } else { 0 },
            pacenote: if race { r.s(64) } else { String::new() },
            pacenote_serial: if race { r.u() } else { 0 },

            damage_dealt: if dealt { r.f().max(0.0) } else { f32::NAN },
            cars_hit: if dealt { r.u() } else { 0 },
            cars_wrecked: if dealt { r.u() } else { 0 },

            observation_flags: 0,
            wheel_observation_flags: [0; 4],
            contact_material1_raw: None,
            contact_material2_raw: None,
            dynamic_radius_m: [None; 4],
            tyre_width_m: [None; 4],
            contact_depth_m: [None; 4],
            longitudinal_slip_raw: [None; 4],
            lateral_slip_raw: [None; 4],
            slip_energy_raw: [None; 4],
            peak_force_raw: [None; 4],
            native_wheel_load_n: [None; 4],
            native_on_road: None,
            native_invalid_lap: None,
            native_placement: None,
            native_segment: None,
            game_observation_age_s: None,
            native_wheel_count: None,
            measured_body_width_m: None,
            measured_body_length_m: None,

            replay_flags: 0,
            replay_position_seconds: None,
            replay_playback_speed: None,
            replay_serial: 0,
            replay_focus_vehicle_id: None,
        };
        if !observations {
            return Some(packet);
        }
        packet.read_observations(&mut r);
        if replay {
            packet.replay_flags = r.u();
            let position = r.optional();
            let speed = r.optional();
            packet.replay_serial = r.u();
            let focus = r.u();
            if packet.replay_flags & (1 | 2 | 8) == (1 | 2 | 8) {
                packet.replay_position_seconds = position.filter(|&seconds| seconds >= 0.0);
            }
            if packet.replay_flags & (1 | 2 | 16) == (1 | 2 | 16) {
                packet.replay_playback_speed = speed.filter(|&factor| factor >= 0.0);
            }
            if packet.replay_flags & 32 != 0 {
                packet.replay_focus_vehicle_id = Some(focus);
            }
        }
        Some(packet)
    }

    fn read_observations(&mut self, r: &mut Cursor) {
        self.observation_flags = r.u();
        self.wheel_observation_flags = [r.u(), r.u(), r.u(), r.u()];
        self.contact_material1_raw = Some([r.i(), r.i(), r.i(), r.i()]);
        self.contact_material2_raw = Some([r.i(), r.i(), r.i(), r.i()]);
        let wheel_flags = self.wheel_observation_flags;
        let mut read_array = |mask: u32, positive: bool| -> [Option<f32>; 4] {
            let mut values = [None; 4];
            for (wheel, slot) in values.iter_mut().enumerate() {
                let value = r.optional();
                if wheel_flags[wheel] & (1 | mask) == (1 | mask) {
                    *slot = value.filter(|&v| !positive || v > 0.0);
                }
            }
            values
        };
        self.dynamic_radius_m = read_array(4, true);
        self.tyre_width_m = read_array(8, true);
        self.contact_depth_m = read_array(16, false);
        self.longitudinal_slip_raw = read_array(32, false);
        self.lateral_slip_raw = read_array(64, false);
        self.slip_energy_raw = read_array(128, false);
        self.peak_force_raw = read_array(256, false);
        self.native_wheel_load_n = read_array(512, false);
        let (on_road, invalid, placement, segment) = (r.i(), r.i(), r.i(), r.i());
        let game_known = self.observation_flags & 4 != 0;
        self.native_on_road = (game_known && matches!(on_road, 0 | 1)).then_some(on_road);
        self.native_invalid_lap = (game_known && matches!(invalid, 0 | 1)).then_some(invalid);
        self.native_placement = (game_known && placement >= 0).then_some(placement);
        self.native_segment = (game_known && segment >= 0).then_some(segment);
        self.game_observation_age_s = r.optional().filter(|&age| age >= 0.0);
        let count = r.u();
        self.native_wheel_count = (self.observation_flags & 8 != 0).then_some(count);
        let width = r.optional();
        let length = r.optional();
        self.measured_body_width_m = width.filter(|&w| self.observation_flags & 1 != 0 && w > 0.0);
        self.measured_body_length_m = length.filter(|&l| self.observation_flags & 2 != 0 && l > 0.0);
    }

    /// Source-labelled observations only; BeamNG's isOnRoad is not a universal penalty rule. `observed_at_utc`: the
    /// wall clock of this packet, seconds since the Unix epoch.
    pub fn to_track_limits(&self, observed_at_utc: f64) -> TrackLimitTelemetry {
        let version = self.version;
        let mut result = TrackLimitTelemetry {
            source: format!("BeamNG.PCB{version}"),
            source_version: if version >= 7 { "observations-v1".to_owned() } else { format!("PCB{version}") },
            observed_at_utc,
            source_time_seconds: Some(self.sim_time as f64),
            source_sequence: Some(self.sequence as i64),
            track_id: self.level.clone(),
            layout_id: self.mission_id.clone(),
            car_id: self.model.clone(),
            lap_valid: self.native_invalid_lap.map(|invalid| invalid == 0),
            ..Default::default()
        };
        for i in 0..4 {
            let mut wheel = WheelTrackTelemetry::default();
            let flags = self.wheel_observation_flags[i];
            let mapped = version >= 7 && flags & 1 != 0;
            if mapped {
                wheel.radius_m = self.dynamic_radius_m[i].map(f64::from);
                wheel.width_m = self.tyre_width_m[i].map(f64::from);
                if let (true, Some(material1), Some(material2)) = (flags & 2 != 0, self.contact_material1_raw, self.contact_material2_raw) {
                    wheel.contact_material_id1 = (material1[i] >= 0).then_some(material1[i]);
                    wheel.contact_material_id2 = (material2[i] >= 0).then_some(material2[i]);
                    wheel.channels.insert("beamng.raw.contact_material_id1".to_owned(), material1[i] as f64);
                    wheel.channels.insert("beamng.raw.contact_material_id2".to_owned(), material2[i] as f64);
                }
                let mut add = |name: &str, value: Option<f32>| {
                    if let Some(v) = value {
                        wheel.channels.insert(name.to_owned(), v as f64);
                    }
                };
                add("beamng.dynamic_radius_m", self.dynamic_radius_m[i]);
                add("beamng.contact_depth_m", self.contact_depth_m[i]);
                add("beamng.longitudinal_slip_raw", self.longitudinal_slip_raw[i]);
                add("beamng.lateral_slip_raw", self.lateral_slip_raw[i]);
                add("beamng.slip_energy_raw", self.slip_energy_raw[i]);
                add("beamng.peak_force_raw", self.peak_force_raw[i]);
                add("beamng.wheel_load_n", self.native_wheel_load_n[i]);
                if let Some(load) = self.native_wheel_load_n[i] {
                    wheel.in_contact = Some(load > 50.0);
                    wheel.channels.insert("beamng.contact_threshold_n".to_owned(), 50.0);
                }
                if flags & 1024 != 0 && self.wheel_radius[i] > 0.0 {
                    wheel.channels.insert("beamng.nominal_radius_m".to_owned(), self.wheel_radius[i] as f64);
                }
            } else if (3..7).contains(&version) && self.wheel_contact_known() {
                wheel.in_contact = Some(self.wheel_contact() & (1 << i) != 0);
                wheel.channels.insert("beamng.contact_threshold_n".to_owned(), 50.0);
                wheel.channels.insert("beamng.legacy_wheel_load_n".to_owned(), self.wheel_load[i] as f64);
            }
            result.wheels.push(wheel);
        }
        let mut set = |name: &str, value: f64| {
            result.channels.insert(name.to_owned(), value);
        };
        if version >= 7 {
            set("beamng.body.width_measured", if self.measured_body_width_m.is_some() { 1.0 } else { 0.0 });
            set("beamng.body.length_measured", if self.measured_body_length_m.is_some() { 1.0 } else { 0.0 });
            if let Some(width) = self.measured_body_width_m {
                set("beamng.body.width_m", width as f64);
            }
            if let Some(length) = self.measured_body_length_m {
                set("beamng.body.length_m", length as f64);
            }
            if let Some(count) = self.native_wheel_count {
                set("beamng.native_wheel_count", count as f64);
            }
            set("beamng.game_snapshot_available", if self.observation_flags & 4 != 0 { 1.0 } else { 0.0 });
            if let Some(road) = self.native_on_road {
                set("beamng.race.is_on_road", road as f64);
            }
            if let Some(invalid_lap) = self.native_invalid_lap {
                set("beamng.race.invalid_lap", invalid_lap as f64);
            }
            if let Some(place) = self.native_placement {
                set("beamng.race.placement", place as f64);
            }
            if let Some(segment) = self.native_segment {
                set("beamng.race.first_segment", segment as f64);
            }
            if let Some(age) = self.game_observation_age_s {
                set("beamng.game_snapshot_age_s", age as f64);
            }
        }
        if version >= 4 {
            set("beamng.game_flags", self.game_flags as f64);
            set("beamng.checkpoints", self.checkpoints as f64);
            set("beamng.recoveries", self.recoveries as f64);
        }
        if version >= 5 {
            set("beamng.race_flags", self.race_flags as f64);
        }
        result
    }

    /// The damage as the drift and destruction scoring want it, or `None` for PCB1/PCB2.
    pub fn to_damage(&self) -> Option<VehicleDamage> {
        (self.version >= 3).then(|| VehicleDamage {
            destruction: self.destruction,
            parts_damaged: self.parts_damaged as i32,
            parts_lost: self.parts_lost as i32,
            last_lost_part: self.last_lost_part.clone(),
            alignment_damage: self.alignment_damage,
            alignment_axle: self.alignment_axle as i32,
            wheels_broken: self.wheels_broken(),
            tyres_deflated: self.tyres_deflated(),
        })
    }

    /// The surroundings as the drift scoring wants them: -1 becomes "unknown".
    pub fn to_proximity(&self) -> DriftProximity {
        DriftProximity {
            wall_left: known(self.wall_left),
            wall_right: known(self.wall_right),
            wall_nearest: known(self.wall_nearest),
            wall_bearing_deg: self.wall_bearing,
            other_count: self.other_count as i32,
            other_gap: known(self.other_gap),
            other_bearing_deg: self.other_bearing,
            other_heading_deg: self.other_heading,
            other_closing: self.other_closing,
            other_speed: self.other_speed,
            other_slip_deg: self.other_slip,
        }
    }
}

fn known(v: f32) -> f32 {
    if v >= 0.0 {
        v
    } else {
        f32::NAN
    }
}

/// Walks the packet field by field.
struct Cursor<'a> {
    data: &'a [u8],
    at: usize,
}

impl Cursor<'_> {
    fn u(&mut self) -> u32 {
        let v = u32_at(self.data, self.at);
        self.at += 4;
        v
    }

    fn i(&mut self) -> i32 {
        let v = i32_at(self.data, self.at);
        self.at += 4;
        v
    }

    // A NaN from the game (e.g. a division by zero at standstill) must not leak through the whole app.
    fn f(&mut self) -> f32 {
        self.optional().unwrap_or(0.0)
    }

    fn optional(&mut self) -> Option<f32> {
        let v = f32_at(self.data, self.at);
        self.at += 4;
        v.is_finite().then_some(v)
    }

    fn s(&mut self, size: usize) -> String {
        let v = c_string_utf8_lossy(self.data, self.at, size).trim().to_owned();
        self.at += size;
        v
    }

    fn v(&mut self) -> Vec3 {
        Vec3::new(self.f(), self.f(), self.f())
    }

    fn a(&mut self) -> [f32; 4] {
        [self.f(), self.f(), self.f(), self.f()]
    }
}

/// Where the fields of the packet are, for tests that build one (the layout of getStructDefinition in pitcrew.lua,
/// as tools/beamng-test reads it from the Lua).
#[cfg(test)]
pub(crate) mod test_layout {
    pub const SEQUENCE: usize = 4;
    pub const SIM_TIME: usize = 8;
    pub const VEHICLE_ID: usize = 12;
    pub const VEHICLE: usize = 16;
    pub const MODEL: usize = 64;
    pub const LEVEL: usize = 96;
    pub const POSITION: usize = 144;
    pub const VELOCITY: usize = 156;
    pub const FORWARD: usize = 168;
    pub const UP: usize = 180;
    pub const RPM: usize = 192;
    pub const MAX_RPM: usize = 196;
    pub const GEAR: usize = 200;
    pub const THROTTLE: usize = 204;
    pub const BRAKE: usize = 208;
    pub const CLUTCH: usize = 212;
    pub const HANDBRAKE: usize = 216;
    pub const STEERING: usize = 220;
    pub const FUEL_RATIO: usize = 224;
    pub const FUEL_VOLUME: usize = 228;
    pub const FUEL_CAPACITY: usize = 232;
    pub const WHEEL_SPEED: usize = 236;
    pub const AIR_SPEED: usize = 240;
    pub const WATER_TEMP: usize = 244;
    pub const OIL_TEMP: usize = 248;
    pub const WHEEL_ANGULAR_VELOCITY: usize = 252;
    pub const WHEEL_RADIUS: usize = 268;
    pub const BRAKE_TEMP: usize = 284;
    pub const FLAGS: usize = 300;
    pub const DAMAGE: usize = 304;
    pub const WALL_LEFT: usize = 308;
    pub const WALL_RIGHT: usize = 312;
    pub const WALL_NEAREST: usize = 316;
    pub const WALL_BEARING: usize = 320;
    pub const OTHER_COUNT: usize = 324;
    pub const OTHER_GAP: usize = 328;
    pub const OTHER_BEARING: usize = 332;
    pub const OTHER_HEADING: usize = 336;
    pub const OTHER_CLOSING: usize = 340;
    pub const OTHER_SPEED: usize = 344;
    pub const OTHER_SLIP: usize = 348;
    pub const VEHICLE_WIDTH: usize = 352;
    pub const VEHICLE_LENGTH: usize = 356;
    pub const WHEEL_LOAD: usize = 360;
    pub const WHEEL_STATE: usize = 376;
    pub const DESTRUCTION: usize = 380;
    pub const PARTS_DAMAGED: usize = 384;
    pub const PARTS_LOST: usize = 388;
    pub const ALIGNMENT_DAMAGE: usize = 392;
    pub const ALIGNMENT_AXLE: usize = 396;
    pub const LAST_LOST_PART: usize = 400;
    pub const MISSION_ID: usize = 432;
    pub const MISSION_TYPE: usize = 496;
    pub const MISSION_NAME: usize = 520;
    pub const GAME_FLAGS: usize = 568;
    pub const STAGE_TIME: usize = 572;
    pub const STAGE_DISTANCE: usize = 576;
    pub const STAGE_LENGTH: usize = 580;
    pub const STAGE_SERIAL: usize = 584;
    pub const RECOVERIES: usize = 588;
    pub const CHECKPOINTS: usize = 592;
    pub const RACE_TIME: usize = 596;
    pub const LAP_TIME: usize = 600;
    pub const LAST_LAP_TIME: usize = 604;
    pub const LAPS_COMPLETED: usize = 608;
    pub const LAP_COUNT: usize = 612;
    pub const RACE_FLAGS: usize = 616;
    pub const PACENOTE: usize = 620;
    pub const PACENOTE_SERIAL: usize = 684;
    pub const DAMAGE_DEALT: usize = 688;
    pub const CARS_HIT: usize = 692;
    pub const CARS_WRECKED: usize = 696;
    pub const OBSERVATION_FLAGS: usize = 700;
    pub const WHEEL_OBSERVATION_FLAGS: usize = 704;
    pub const CONTACT_MATERIAL1_RAW: usize = 720;
    pub const CONTACT_MATERIAL2_RAW: usize = 736;
    pub const DYNAMIC_RADIUS_M: usize = 752;
    pub const TYRE_WIDTH_M: usize = 768;
    pub const CONTACT_DEPTH_M: usize = 784;
    pub const LONGITUDINAL_SLIP_RAW: usize = 800;
    pub const LATERAL_SLIP_RAW: usize = 816;
    pub const SLIP_ENERGY_RAW: usize = 832;
    pub const PEAK_FORCE_RAW: usize = 848;
    pub const NATIVE_WHEEL_LOAD_N: usize = 864;
    pub const NATIVE_ON_ROAD: usize = 880;
    pub const NATIVE_INVALID_LAP: usize = 884;
    pub const NATIVE_PLACEMENT: usize = 888;
    pub const NATIVE_SEGMENT: usize = 892;
    pub const GAME_OBSERVATION_AGE_S: usize = 896;
    pub const NATIVE_WHEEL_COUNT: usize = 900;
    pub const MEASURED_BODY_WIDTH_M: usize = 904;
    pub const MEASURED_BODY_LENGTH_M: usize = 908;
    pub const REPLAY_FLAGS: usize = 912;
    pub const REPLAY_POSITION_SECONDS: usize = 916;
    pub const REPLAY_SPEED: usize = 920;
    pub const REPLAY_SERIAL: usize = 924;
    pub const REPLAY_FOCUS_VEHICLE_ID: usize = 928;

    pub fn f(p: &mut [u8], offset: usize, value: f32) {
        p[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
    }
    pub fn u(p: &mut [u8], offset: usize, value: u32) {
        p[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
    }
    pub fn i(p: &mut [u8], offset: usize, value: i32) {
        p[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
    }
    /// A text field of `size` bytes: cleared, then the text (room for the closing zero is the caller's concern).
    pub fn s(p: &mut [u8], offset: usize, size: usize, value: &str) {
        p[offset..offset + size].fill(0);
        p[offset..offset + value.len()].copy_from_slice(value.as_bytes());
    }
    pub fn magic(p: &mut [u8], label: &[u8; 4]) {
        p[..4].copy_from_slice(label);
    }
}

#[cfg(test)]
mod tests {
    use super::test_layout as l;
    use super::*;

    /// The PCB3 packet of tools/modes-sim (case 24).
    fn pcb3() -> Vec<u8> {
        let mut p = vec![0u8; BeamNgPacket::SIZE_WITH_DAMAGE];
        l::magic(&mut p, b"PCB3");
        l::u(&mut p, l::SEQUENCE, 7);
        l::f(&mut p, l::SIM_TIME, 12.5);
        l::s(&mut p, l::VEHICLE, 48, "Beam Monster");
        l::s(&mut p, l::MODEL, 32, "BMChassisPack");
        l::s(&mut p, l::LEVEL, 48, "motorsports_playground");
        // Forward, up
        for (offset, value) in [(168, 0.0), (172, 1.0), (176, 0.0), (180, 0.0), (184, 0.0), (188, 1.0)] {
            l::f(&mut p, offset, value);
        }
        for wheel in 0..4 {
            l::f(&mut p, l::WHEEL_RADIUS + wheel * 4, 0.84);
        }
        l::f(&mut p, l::DAMAGE, 1234.0);
        // Wall, other car
        l::f(&mut p, l::WALL_NEAREST, 0.7);
        l::u(&mut p, l::OTHER_COUNT, 1);
        l::f(&mut p, l::OTHER_GAP, 2.5);
        // Front on the ground, rear off
        l::f(&mut p, l::WHEEL_LOAD, 9000.0);
        l::f(&mut p, l::WHEEL_LOAD + 4, 9100.0);
        // Contact FL FR, tyre FL flat, all four found
        l::u(&mut p, l::WHEEL_STATE, 0b11 | (1 << 8) | 0x8000);
        l::f(&mut p, l::DESTRUCTION, 0.25);
        l::u(&mut p, l::PARTS_DAMAGED, 7);
        l::u(&mut p, l::PARTS_LOST, 2);
        l::f(&mut p, l::ALIGNMENT_DAMAGE, 0.4);
        l::u(&mut p, l::ALIGNMENT_AXLE, 1);
        l::s(&mut p, l::LAST_LOST_PART, 32, "Front Bumper");
        p
    }

    #[test]
    fn the_layout_adds_up_to_the_packet_sizes() {
        assert_eq!(l::DAMAGE + 4, BeamNgPacket::SIZE);
        assert_eq!(l::VEHICLE_LENGTH + 4, BeamNgPacket::SIZE_WITH_PROXIMITY);
        assert_eq!(l::LAST_LOST_PART + 32, BeamNgPacket::SIZE_WITH_DAMAGE);
        assert_eq!(l::CHECKPOINTS + 4, BeamNgPacket::SIZE_WITH_GAME);
        assert_eq!(l::PACENOTE_SERIAL + 4, BeamNgPacket::SIZE_WITH_RACE);
        assert_eq!(l::CARS_WRECKED + 4, BeamNgPacket::SIZE_WITH_DEALT);
        assert_eq!(l::MEASURED_BODY_LENGTH_M + 4, BeamNgPacket::SIZE_WITH_OBSERVATIONS);
        assert_eq!(l::REPLAY_FOCUS_VEHICLE_ID + 4, BeamNgPacket::SIZE_WITH_REPLAY);
    }

    #[test]
    fn pcb3_wheels_and_damage() {
        let p = pcb3();
        let pkt = BeamNgPacket::try_parse(&p).unwrap();
        assert_eq!((pkt.version, pkt.sequence, pkt.sim_time), (3, 7, 12.5));
        assert_eq!((pkt.vehicle.as_str(), pkt.model.as_str(), pkt.level.as_str()), ("Beam Monster", "BMChassisPack", "motorsports_playground"));
        assert_eq!((pkt.forward, pkt.up), (Vec3::new(0.0, 1.0, 0.0), Vec3::new(0.0, 0.0, 1.0)));
        // Wheels: contact at the front, front left tyre flat
        assert!(pkt.wheel_contact_known());
        assert_eq!((pkt.wheel_contact(), pkt.tyres_deflated(), pkt.wheels_broken()), (3, 1, 0));
        let d = pkt.to_damage().unwrap();
        assert_eq!((d.destruction, d.parts_damaged, d.parts_lost, d.last_lost_part.as_str()), (0.25, 7, 2, "Front Bumper"));
        assert_eq!((d.alignment_damage, d.alignment_axle, d.wheels_broken, d.tyres_deflated), (0.4, 1, 0, 1));
        // Wheel radius and surroundings from PCB2 still hold
        assert_eq!((pkt.wheel_radius, pkt.other_gap, pkt.damage), ([0.84; 4], 2.5, 1234.0));
        let prox = pkt.to_proximity();
        assert!(prox.has_wall() && prox.has_other());
        assert_eq!((prox.wall_nearest, prox.other_count, prox.other_gap), (0.7, 1, 2.5));
        // 0 is a measured distance (touching), not "unknown"
        assert_eq!((prox.wall_left, prox.wall_right), (0.0, 0.0));
        assert!(pkt.damage_dealt.is_nan());
        let limits = pkt.to_track_limits(5.0);
        assert_eq!((limits.source.as_str(), limits.source_version.as_str(), limits.observed_at_utc), ("BeamNG.PCB3", "PCB3", 5.0));
        assert_eq!((limits.source_time_seconds, limits.source_sequence), (Some(12.5), Some(7)));
        assert_eq!((limits.wheels[0].in_contact, limits.wheels[2].in_contact), (Some(true), Some(false)));
        assert_eq!(limits.wheels[1].channels["beamng.legacy_wheel_load_n"], 9100.0);
        assert!(limits.channels.is_empty() && limits.lap_valid.is_none());

        // A PCB2 packet (old bridge) is still read, without damage.
        let mut old = p[..BeamNgPacket::SIZE_WITH_PROXIMITY].to_vec();
        l::magic(&mut old, b"PCB2");
        let pkt2 = BeamNgPacket::try_parse(&old).unwrap();
        assert!(pkt2.version == 2 && pkt2.to_damage().is_none() && !pkt2.wheel_contact_known());
        assert!(pkt2.to_track_limits(0.0).wheels.iter().all(|wheel| wheel.in_contact.is_none() && wheel.channels.is_empty()));
        // A truncated PCB3 packet is not read as PCB3
        assert!(BeamNgPacket::try_parse(&p[..400]).is_none());

        // PCB6: the damage to others at the end; truncated it is no PCB6.
        let mut p6 = vec![0u8; BeamNgPacket::SIZE_WITH_DEALT];
        p6[..p.len()].copy_from_slice(&p);
        l::magic(&mut p6, b"PCB6");
        l::f(&mut p6, l::DAMAGE_DEALT, 23456.0);
        l::u(&mut p6, l::CARS_HIT, 4);
        l::u(&mut p6, l::CARS_WRECKED, 2);
        let pkt6 = BeamNgPacket::try_parse(&p6).unwrap();
        assert_eq!((pkt6.version, pkt6.damage_dealt, pkt6.cars_hit, pkt6.cars_wrecked), (6, 23456.0, 4, 2));
        assert_eq!(pkt6.to_damage().unwrap().last_lost_part, "Front Bumper");
        assert!(BeamNgPacket::try_parse(&p6[..BeamNgPacket::SIZE_WITH_RACE]).is_none());
    }

    #[test]
    fn labels_lengths_and_numbers_that_are_not_numbers() {
        let mut p = vec![0u8; BeamNgPacket::SIZE];
        assert!(BeamNgPacket::try_parse(&p).is_none());
        l::magic(&mut p, b"XXXX");
        assert!(BeamNgPacket::try_parse(&p).is_none());
        l::magic(&mut p, b"PCB1");
        assert!(BeamNgPacket::try_parse(&p[..BeamNgPacket::SIZE - 1]).is_none());
        l::f(&mut p, l::RPM, f32::NAN);
        l::f(&mut p, l::MAX_RPM, f32::INFINITY);
        l::i(&mut p, l::GEAR, -1);
        l::u(&mut p, l::FLAGS, 1 | 4);
        l::s(&mut p, l::VEHICLE, 48, "  Ibishu 200BX ");
        let pkt = BeamNgPacket::try_parse(&p).unwrap();
        assert_eq!((pkt.version, pkt.rpm, pkt.max_rpm, pkt.gear, pkt.vehicle.as_str()), (1, 0.0, 0.0, -1, "Ibishu 200BX"));
        assert!(pkt.abs_active() && pkt.engine_running() && !pkt.traction_control_active());
        // Without PCB2 nothing was measured: -1, which the drift scoring gets as unknown.
        assert_eq!((pkt.wall_left, pkt.wall_nearest, pkt.other_gap), (-1.0, -1.0, -1.0));
        assert_eq!(pkt.to_proximity().other_count, 0);
        assert!(!pkt.to_proximity().has_wall() && !pkt.to_proximity().has_other());
        assert!(pkt.replay_active().is_none() && pkt.replay_paused().is_none() && pkt.contact_material1_raw.is_none());
        // A text field without a closing zero is the whole field.
        l::s(&mut p, l::MODEL, 32, &"m".repeat(32));
        assert_eq!(BeamNgPacket::try_parse(&p).unwrap().model.len(), 32);
    }

    #[test]
    fn pcb4_and_pcb5_the_game_state() {
        let mut p = vec![0u8; BeamNgPacket::SIZE_WITH_RACE];
        l::magic(&mut p, b"PCB4");
        l::s(&mut p, l::MISSION_ID, 64, "east_coast_usa/rallyStage/001-backroads");
        l::s(&mut p, l::MISSION_TYPE, 24, "rallyStage");
        l::s(&mut p, l::MISSION_NAME, 48, "SS Backroads Stage");
        l::u(&mut p, l::GAME_FLAGS, 1 | 4 | 8);
        l::f(&mut p, l::STAGE_TIME, 83.4);
        l::f(&mut p, l::STAGE_DISTANCE, -5.0);
        l::f(&mut p, l::STAGE_LENGTH, 5400.0);
        l::u(&mut p, l::STAGE_SERIAL, 3);
        l::u(&mut p, l::RECOVERIES, 1);
        l::u(&mut p, l::CHECKPOINTS, 9);
        l::f(&mut p, l::LAP_TIME, 12.0);
        l::u(&mut p, l::RACE_FLAGS, 1 | 2);
        l::s(&mut p, l::PACENOTE, 64, "left 4 tightens");
        let pkt = BeamNgPacket::try_parse(&p).unwrap();
        assert_eq!((pkt.version, pkt.mission_type.as_str(), pkt.mission_name.as_str()), (4, "rallyStage", "SS Backroads Stage"));
        assert!(pkt.in_mission() && !pkt.mission_transition() && pkt.rally_stage() && pkt.stage_running() && !pkt.stage_complete());
        assert_eq!((pkt.stage_time, pkt.stage_distance, pkt.stage_length), (83.4, 0.0, 5400.0));
        assert_eq!((pkt.stage_serial, pkt.recoveries, pkt.checkpoints), (3, 1, 9));
        // PCB4 does not read what PCB5 added
        assert!(!pkt.in_race() && pkt.pacenote.is_empty() && pkt.lap_time == 0.0);
        let limits = pkt.to_track_limits(0.0);
        assert_eq!((limits.channels["beamng.game_flags"], limits.channels["beamng.checkpoints"], limits.channels["beamng.recoveries"]), (13.0, 9.0, 1.0));
        assert!(!limits.channels.contains_key("beamng.race_flags"));
        assert_eq!(limits.layout_id, "east_coast_usa/rallyStage/001-backroads");
        // A stage without a length is no stage
        l::f(&mut p, l::STAGE_LENGTH, 0.0);
        assert!(!BeamNgPacket::try_parse(&p).unwrap().rally_stage());

        l::magic(&mut p, b"PCB5");
        l::u(&mut p, l::PACENOTE_SERIAL, 18);
        l::f(&mut p, l::LAST_LAP_TIME, -1.0);
        l::u(&mut p, l::LAPS_COMPLETED, 2);
        l::u(&mut p, l::LAP_COUNT, 3);
        let pkt = BeamNgPacket::try_parse(&p).unwrap();
        assert!(pkt.version == 5 && pkt.in_race() && pkt.race_closed() && !pkt.race_complete());
        assert_eq!((pkt.lap_time, pkt.last_lap_time, pkt.laps_completed, pkt.lap_count), (12.0, 0.0, 2, 3));
        assert_eq!((pkt.pacenote.as_str(), pkt.pacenote_serial), ("left 4 tightens", 18));
        assert_eq!(pkt.to_track_limits(0.0).channels["beamng.race_flags"], 3.0);
        assert!(BeamNgPacket::try_parse(&p[..BeamNgPacket::SIZE_WITH_GAME]).is_none());
    }

    /// The PCB7 packet of tools/beamng-test.
    pub(crate) fn pcb7() -> Vec<u8> {
        let mut p = vec![0u8; BeamNgPacket::SIZE_WITH_REPLAY];
        p[..BeamNgPacket::SIZE_WITH_DAMAGE].copy_from_slice(&pcb3());
        l::magic(&mut p, b"PCB7");
        l::u(&mut p, l::VEHICLE_ID, 12);
        l::s(&mut p, l::LEVEL, 48, "utah");
        l::s(&mut p, l::MISSION_ID, 64, "utah/timeTrial/002-loop");
        l::f(&mut p, l::DAMAGE_DEALT, 12345.0);
        l::u(&mut p, l::CARS_HIT, 3);
        l::u(&mut p, l::CARS_WRECKED, 1);
        l::u(&mut p, l::OBSERVATION_FLAGS, 1 | 4 | 8);
        l::f(&mut p, l::MEASURED_BODY_WIDTH_M, 1.85);
        l::f(&mut p, l::MEASURED_BODY_LENGTH_M, 4.4);
        l::u(&mut p, l::NATIVE_WHEEL_COUNT, 6);
        l::i(&mut p, l::NATIVE_ON_ROAD, 0);
        l::i(&mut p, l::NATIVE_INVALID_LAP, -1);
        l::i(&mut p, l::NATIVE_PLACEMENT, 2);
        l::i(&mut p, l::NATIVE_SEGMENT, 12);
        l::f(&mut p, l::GAME_OBSERVATION_AGE_S, 0.1);
        l::u(&mut p, l::WHEEL_OBSERVATION_FLAGS, 1 | 2 | 4 | 8 | 512 | 1024);
        l::i(&mut p, l::CONTACT_MATERIAL1_RAW, -1);
        l::i(&mut p, l::CONTACT_MATERIAL2_RAW, 4);
        l::f(&mut p, l::DYNAMIC_RADIUS_M, 0.31);
        l::f(&mut p, l::TYRE_WIDTH_M, 0.23);
        l::f(&mut p, l::NATIVE_WHEEL_LOAD_N, 0.0);
        l::u(&mut p, l::WHEEL_OBSERVATION_FLAGS + 4, 1 | 4 | 8 | 512);
        l::f(&mut p, l::DYNAMIC_RADIUS_M + 4, f32::NAN);
        l::f(&mut p, l::TYRE_WIDTH_M + 4, f32::INFINITY);
        l::f(&mut p, l::NATIVE_WHEEL_LOAD_N + 4, f32::NAN);
        // No availability bit: this is not an observation
        l::f(&mut p, l::DYNAMIC_RADIUS_M + 8, 0.4);
        p.truncate(BeamNgPacket::SIZE_WITH_OBSERVATIONS);
        p
    }

    #[test]
    fn pcb7_observations_stay_unknown_unless_available() {
        let observed = pcb7();
        let parsed = BeamNgPacket::try_parse(&observed).unwrap();
        // PCB7 preserves PCB6 prefix offsets
        assert_eq!((parsed.version, parsed.cars_wrecked, parsed.damage_dealt), (7, 1, 12345.0));
        // Measured bounds stay separate from fallback dimensions and extra wheel count
        assert_eq!((parsed.measured_body_width_m, parsed.measured_body_length_m, parsed.native_wheel_count), (Some(1.85), None, Some(6)));
        // Nonfinite and unavailable optional values remain unknown
        assert_eq!((parsed.dynamic_radius_m, parsed.tyre_width_m[1]), ([Some(0.31), None, None, None], None));
        assert_eq!((parsed.native_on_road, parsed.native_invalid_lap, parsed.native_placement, parsed.native_segment), (Some(0), None, Some(2), Some(12)));
        assert_eq!(parsed.game_observation_age_s, Some(0.1));
        let track = parsed.to_track_limits(0.0);
        // The material pair and the raw negative sentinel are kept without inventing a material
        assert_eq!((track.wheels[0].contact_material_id1, track.wheels[0].contact_material_id2), (None, Some(4)));
        assert_eq!(track.wheels[0].channels["beamng.raw.contact_material_id1"], -1.0);
        // Zero load is measured no-contact; absent load/legality stay unknown
        assert_eq!((track.wheels[0].in_contact, track.wheels[1].in_contact), (Some(false), None));
        assert!(track.wheels[0].surface_valid.is_none() && track.lap_valid.is_none());
        assert!((track.wheels[0].width_m.unwrap() - 0.23).abs() < 1e-6 && (track.wheels[0].radius_m.unwrap() - 0.31).abs() < 1e-6);
        assert!((track.wheels[0].channels["beamng.nominal_radius_m"] - 0.84).abs() < 1e-6);
        assert!(!track.wheels[1].channels.contains_key("beamng.nominal_radius_m") && track.wheels[2].channels.is_empty());
        // Source, mission identity and diagnostic road state retained
        assert_eq!((track.source.as_str(), track.source_version.as_str()), ("BeamNG.PCB7", "observations-v1"));
        assert_eq!((track.track_id.as_str(), track.layout_id.as_str(), track.car_id.as_str()), ("utah", "utah/timeTrial/002-loop", "BMChassisPack"));
        assert_eq!((track.channels["beamng.race.is_on_road"], track.channels["beamng.native_wheel_count"]), (0.0, 6.0));
        assert_eq!((track.channels["beamng.body.width_measured"], track.channels["beamng.body.length_measured"]), (1.0, 0.0));
        assert!(!track.channels.contains_key("beamng.race.invalid_lap") && !track.channels.contains_key("beamng.body.length_m"));
        assert_eq!((track.channels["beamng.game_snapshot_available"], track.channels["beamng.race.placement"]), (1.0, 2.0));
        // Truncated PCB7 rejected
        assert!(BeamNgPacket::try_parse(&observed[..BeamNgPacket::SIZE_WITH_OBSERVATIONS - 1]).is_none());
        // A valid lap verdict
        let mut valid = observed.clone();
        l::i(&mut valid, l::NATIVE_INVALID_LAP, 1);
        assert_eq!(BeamNgPacket::try_parse(&valid).unwrap().to_track_limits(0.0).lap_valid, Some(false));

        // An original-length packet of every older version is accepted; PCB7-only fields unavailable
        for (version, size) in [(1, 308), (2, 360), (3, 432), (4, 596), (5, 688), (6, 700)] {
            let mut legacy = observed[..size].to_vec();
            legacy[..4].copy_from_slice(format!("PCB{version}").as_bytes());
            let parsed = BeamNgPacket::try_parse(&legacy).unwrap();
            assert_eq!(parsed.version, version);
            assert!(parsed.measured_body_width_m.is_none() && parsed.contact_material1_raw.is_none());
        }
    }

    #[test]
    fn every_wheel_observation_has_its_own_availability_bit() {
        let mut p = pcb7();
        l::f(&mut p, l::BRAKE, 0.5);
        l::f(&mut p, l::CLUTCH, 0.25);
        l::f(&mut p, l::RACE_TIME, 42.0);
        // The rear right wheel: mapped, with depth, both slips, energy and peak force, but no load.
        let wheel = 3;
        l::u(&mut p, l::WHEEL_OBSERVATION_FLAGS + wheel * 4, 1 | 16 | 32 | 64 | 128 | 256);
        for (field, value) in [
            (l::CONTACT_DEPTH_M, -0.01),
            (l::LONGITUDINAL_SLIP_RAW, 0.2),
            (l::LATERAL_SLIP_RAW, -1.5),
            (l::SLIP_ENERGY_RAW, 800.0),
            (l::PEAK_FORCE_RAW, 5000.0),
            (l::NATIVE_WHEEL_LOAD_N, 3000.0),
        ] {
            l::f(&mut p, field + wheel * 4, value);
        }
        // The rear left wheel has the values but only the bit for the depth, and is not mapped (bit 1).
        l::u(&mut p, l::WHEEL_OBSERVATION_FLAGS + 2 * 4, 16);
        l::f(&mut p, l::CONTACT_DEPTH_M + 2 * 4, 0.02);
        let parsed = BeamNgPacket::try_parse(&p).unwrap();
        assert_eq!((parsed.brake, parsed.clutch, parsed.race_time), (0.5, 0.25, 42.0));
        assert_eq!((parsed.contact_depth_m, parsed.longitudinal_slip_raw[3]), ([None, None, None, Some(-0.01)], Some(0.2)));
        assert_eq!((parsed.lateral_slip_raw[3], parsed.slip_energy_raw[3], parsed.peak_force_raw[3]), (Some(-1.5), Some(800.0), Some(5000.0)));
        assert_eq!(parsed.native_wheel_load_n, [Some(0.0), None, None, None]);
        let channels = &parsed.to_track_limits(0.0).wheels[3].channels;
        assert_eq!((channels["beamng.slip_energy_raw"], channels["beamng.peak_force_raw"]), (800.0, 5000.0));
        assert!((channels["beamng.contact_depth_m"] + 0.01).abs() < 1e-6 && (channels["beamng.lateral_slip_raw"] + 1.5).abs() < 1e-6);
        assert!(!channels.contains_key("beamng.wheel_load_n") && !channels.contains_key("beamng.contact_threshold_n"));
    }

    #[test]
    fn pcb8_native_replay_evidence() {
        let mut replayed = pcb7();
        replayed.resize(BeamNgPacket::SIZE_WITH_REPLAY, 0);
        l::magic(&mut replayed, b"PCB8");
        l::u(&mut replayed, l::REPLAY_FLAGS, 1 | 2 | 8 | 16 | 32);
        l::f(&mut replayed, l::REPLAY_POSITION_SECONDS, 12.5);
        l::f(&mut replayed, l::REPLAY_SPEED, 2.0);
        l::u(&mut replayed, l::REPLAY_SERIAL, 3);
        l::u(&mut replayed, l::REPLAY_FOCUS_VEHICLE_ID, 12);
        // Native replay mode, image clock, speed and opaque clip serial
        let parsed = BeamNgPacket::try_parse(&replayed).unwrap();
        assert_eq!((parsed.version, parsed.replay_active(), parsed.replay_paused()), (8, Some(true), Some(false)));
        assert_eq!((parsed.replay_position_seconds, parsed.replay_playback_speed, parsed.replay_serial), (Some(12.5), Some(2.0), 3));
        assert_eq!(parsed.replay_focus_vehicle_id, Some(12));
        l::u(&mut replayed, l::REPLAY_FLAGS, 1 | 2 | 4 | 8 | 16);
        let paused = BeamNgPacket::try_parse(&replayed).unwrap();
        assert_eq!((paused.replay_paused(), paused.replay_focus_vehicle_id), (Some(true), None));
        // Known to be live: not active, and no pause or clock
        l::u(&mut replayed, l::REPLAY_FLAGS, 1 | 4 | 8 | 16);
        let live = BeamNgPacket::try_parse(&replayed).unwrap();
        assert_eq!((live.replay_active(), live.replay_paused(), live.replay_position_seconds), (Some(false), None, None));
        // Nonfinite or negative native replay clock/speed stay unknown
        l::u(&mut replayed, l::REPLAY_FLAGS, 1 | 2 | 8 | 16 | 32);
        l::f(&mut replayed, l::REPLAY_POSITION_SECONDS, f32::NAN);
        l::f(&mut replayed, l::REPLAY_SPEED, f32::INFINITY);
        let parsed = BeamNgPacket::try_parse(&replayed).unwrap();
        assert_eq!((parsed.replay_position_seconds, parsed.replay_playback_speed), (None, None));
        l::f(&mut replayed, l::REPLAY_POSITION_SECONDS, -1.0);
        assert_eq!(BeamNgPacket::try_parse(&replayed).unwrap().replay_position_seconds, None);
        // Absent replay availability never turns packet zeroes or stale values into live/replay evidence
        l::u(&mut replayed, l::REPLAY_FLAGS, 0);
        l::f(&mut replayed, l::REPLAY_POSITION_SECONDS, 99.0);
        l::f(&mut replayed, l::REPLAY_SPEED, 2.0);
        let parsed = BeamNgPacket::try_parse(&replayed).unwrap();
        assert_eq!((parsed.replay_active(), parsed.replay_position_seconds, parsed.replay_playback_speed), (None, None, None));
        // Truncated PCB8 rejected; PCB8 cannot claim replay fields from a PCB7-length packet
        assert!(BeamNgPacket::try_parse(&replayed[..BeamNgPacket::SIZE_WITH_REPLAY - 1]).is_none());
        assert!(BeamNgPacket::try_parse(&replayed[..BeamNgPacket::SIZE_WITH_OBSERVATIONS]).is_none());
    }
}
