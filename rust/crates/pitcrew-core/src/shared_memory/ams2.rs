//! Port of `SharedMemory/AMS2SharedMemoryReader.cs`.
//!
//! Reads telemetry data from AMS2/PC2 shared memory. Uses offset-based reading to match SharedMemory.h version 14
//! exactly. Reads all available data including participant info, motion, DRS/ERS, weather.
//!
//! [`Ams2FrameParser`] turns a copy of the map into [`TelemetryData`] and runs anywhere;
//! [`Ams2SharedMemoryReader`] connects, copies and watches for a game that has gone.

use super::bytes::{c_string_utf8_lossy, f32_at, f32s_at, i32_at, u32_at, u32s_at};
use super::enum_cast;
use super::{
    process_check, ConnectionChanged, ConnectionState, GameRunningCheck, InvalidFrame, MapBytes, MapError,
    SharedMemoryMap, TelemetryReader,
};
use crate::coaching::DriverNames;
use crate::models::{
    ParticipantData, TelemetryData, SHARED_MEMORY_NAME, STORED_PARTICIPANTS_MAX, STRING_LENGTH_MAX,
    TYRE_COMPOUND_NAME_LENGTH_MAX, TYRE_MAX,
};

const PARTICIPANT_INFO_SIZE: usize = 100;

/// Where mName in sParticipantInfo begins.
///
/// mIsActive is a bool of one byte and char needs no alignment, so the name is at 1 - not at 4. With 4 the first
/// three letters of every name disappeared: "Jasper Hoogendoorn" came in as "per Hoogendoorn". Because of that the
/// championship could not find a single driver, and the coach named them wrongly too.
///
/// The rest of the struct is right: mName[64] runs up to and including 64, after that it pads to 68 for
/// mWorldPosition, and the whole is 100 long.
const PARTICIPANT_NAME_OFFSET: usize = 1;

/// Where each part of the struct begins, as the C# reader's running offset reaches it. The parser checks its own
/// position against these in debug builds.
pub mod offsets {
    pub const VERSION: usize = 0;
    pub const GAME_STATES: usize = 8;
    pub const VIEWED_PARTICIPANT_INDEX: usize = 20;
    /// sParticipantInfo[64], 100 bytes each.
    pub const PARTICIPANTS: usize = 28;
    pub const UNFILTERED_INPUT: usize = 6428;
    pub const VEHICLE_INFORMATION: usize = 6444;
    pub const EVENT_INFORMATION: usize = 6572;
    pub const TIMINGS: usize = 6708;
    pub const FLAGS: usize = 6800;
    pub const PIT_INFO: usize = 6808;
    pub const CAR_STATE: usize = 6816;
    pub const MOTION: usize = 6908;
    pub const WHEELS: usize = 6992;
    pub const CAR_DAMAGE: usize = 7280;
    pub const WEATHER: usize = 7292;
    /// mSequenceNumber and the PCars2 additions of version 8.
    pub const SEQUENCE_NUMBER: usize = 7320;
    /// The per-participant arrays (64 entries each): sector times first.
    pub const PARTICIPANT_TIMES: usize = 7408;
    pub const LAPS_INVALIDATED: usize = 9456;
    pub const RACE_STATES: usize = 9520;
    pub const ORIENTATIONS: usize = 10032;
    pub const SPEEDS: usize = 10800;
    pub const CAR_NAMES: usize = 11056;
    pub const CAR_CLASS_NAMES: usize = 15152;
    pub const ENFORCED_PIT_STOP_LAP: usize = 19248;
    pub const TYRE_COMPOUNDS: usize = 19388;
    pub const PIT_SCHEDULES: usize = 19548;
    pub const SNOW_DENSITY: usize = 20572;
    /// The AMS2 additions of version 10.
    pub const SESSION_DURATION: usize = 20576;
    /// One past the last field the reader uses (mLaunchStage). The game's struct goes on after it.
    pub const END: usize = 20704;
}

/// How many bytes of the map the parser reads.
pub const AMS2_READ_SIZE: usize = offsets::END;

/// Walks the struct field by field, as the C# does with its running `offset`.
struct Cursor<'a> {
    bytes: &'a [u8],
    at: usize,
}

impl Cursor<'_> {
    fn u32(&mut self) -> u32 {
        let value = u32_at(self.bytes, self.at);
        self.at += 4;
        value
    }

    fn i32(&mut self) -> i32 {
        self.u32() as i32
    }

    fn f32(&mut self) -> f32 {
        let value = f32_at(self.bytes, self.at);
        self.at += 4;
        value
    }

    /// A C++ bool followed by three bytes of padding.
    fn flag(&mut self) -> bool {
        let value = self.bytes[self.at] != 0;
        self.at += 4;
        value
    }

    fn f32s<const N: usize>(&mut self) -> [f32; N] {
        let value = f32s_at(self.bytes, self.at);
        self.at += N * 4;
        value
    }

    fn u32s<const N: usize>(&mut self) -> [u32; N] {
        let value = u32s_at(self.bytes, self.at);
        self.at += N * 4;
        value
    }

    fn string(&mut self, max: usize) -> String {
        let value = c_string_utf8_lossy(self.bytes, self.at, max);
        self.at += max;
        value
    }

    /// The C# comments name the offset of each part; here the position is checked against it.
    fn expect(&self, offset: usize) {
        debug_assert_eq!(self.at, offset, "AMS2 layout: the parser is not where the struct says");
    }
}

/// A copy of AMS2's shared memory to [`TelemetryData`].
#[derive(Debug, Default)]
pub struct Ams2FrameParser {
    // Local player identification for online sessions: viewedParticipantIndex can point to other players in online
    // mode, so we cache the local player name and search for it each frame.
    local_player_name: Option<String>,
}

impl Ams2FrameParser {
    pub fn new() -> Self {
        Self::default()
    }

    /// Forgets the local player's name: for a new connection.
    pub fn reset(&mut self) {
        self.local_player_name = None;
    }

    /// `map`: at least the first [`AMS2_READ_SIZE`] bytes of "$pcars2$".
    pub fn parse(&mut self, map: &[u8]) -> Result<TelemetryData, InvalidFrame> {
        if map.len() < AMS2_READ_SIZE {
            return Err(InvalidFrame("AMS2 snapshot is shorter than the fields of SharedMemory.h version 14"));
        }
        let mut c = Cursor { bytes: map, at: offsets::VERSION };

        // ===== Version =====
        let version = c.u32();
        let build_version = c.u32();

        // ===== Game states =====
        c.expect(offsets::GAME_STATES);
        let game_state = c.u32();
        let session_state = c.u32();
        let race_state = c.u32();

        // ===== Participant info =====
        c.expect(offsets::VIEWED_PARTICIPANT_INDEX);
        let viewed_participant_index = c.i32();
        let num_participants = c.i32();
        c.expect(offsets::PARTICIPANTS);

        let viewed_idx = viewed_participant_index.clamp(0, STORED_PARTICIPANTS_MAX as i32 - 1) as usize;
        let participant_offset = |i: usize| offsets::PARTICIPANTS + i * PARTICIPANT_INFO_SIZE;
        let participant_name = |i: usize| c_string_utf8_lossy(map, participant_offset(i) + PARTICIPANT_NAME_OFFSET, STRING_LENGTH_MAX);

        // -- Local player detection (online-safe) --
        // In offline mode, viewedParticipantIndex is always the local player.
        // In online mode, it can change to other participants (camera switches, server resyncs, spectator mode). We
        // cache the player name on first valid frame and search for it every frame to find the real local player.
        let mut player_idx = viewed_idx;

        // First: read the viewed participant's name to seed our cache
        let viewed_name = participant_name(viewed_idx);
        if self.local_player_name.is_none() && !viewed_name.is_empty() {
            self.local_player_name = Some(viewed_name);
        }

        let actual_participants = num_participants.clamp(0, STORED_PARTICIPANTS_MAX as i32) as usize;

        // If we know the local player's name, find them in the participant array
        if let Some(local) = &self.local_player_name {
            for i in 0..actual_participants {
                let is_active = map[participant_offset(i)] != 0;
                if !is_active {
                    continue;
                }
                if participant_name(i) == *local {
                    player_idx = i;
                    break;
                }
            }
        }

        // Read local player's participant data
        let p_off = participant_offset(player_idx);
        let player_name = participant_name(player_idx);
        let player_position: [f32; 3] = f32s_at(map, p_off + 68);
        let current_lap_distance = f32_at(map, p_off + 80);
        let race_position = u32_at(map, p_off + 84);
        let laps_completed = u32_at(map, p_off + 88);
        let current_lap = u32_at(map, p_off + 92);
        let current_sector = i32_at(map, p_off + 96);

        // Read ALL participants for Fred (opponent awareness)
        let mut participants: Vec<ParticipantData> = (0..actual_participants)
            .map(|i| {
                let po = participant_offset(i);
                ParticipantData {
                    is_active: map[po] != 0,
                    // Without the "(AI)" AMS2 puts after computer drivers online: the coaches say the name
                    name: DriverNames::clean(&participant_name(i)),
                    world_position: f32s_at(map, po + 68),
                    current_lap_distance: f32_at(map, po + 80),
                    race_position: u32_at(map, po + 84) as i32,
                    laps_completed: u32_at(map, po + 88) as i32,
                    current_lap: u32_at(map, po + 92) as i32,
                    current_sector: i32_at(map, po + 96),
                    ..Default::default()
                }
            })
            .collect();

        // After all 64 participants
        c.at = offsets::PARTICIPANTS + STORED_PARTICIPANTS_MAX * PARTICIPANT_INFO_SIZE;

        // ===== Unfiltered input =====
        c.expect(offsets::UNFILTERED_INPUT);
        let unfiltered_throttle = c.f32();
        let unfiltered_brake = c.f32();
        let unfiltered_steering = c.f32();
        let unfiltered_clutch = c.f32();

        // ===== Vehicle information =====
        c.expect(offsets::VEHICLE_INFORMATION);
        let car_name = c.string(STRING_LENGTH_MAX);
        let car_class_name = c.string(STRING_LENGTH_MAX);

        // ===== Event information =====
        c.expect(offsets::EVENT_INFORMATION);
        let laps_in_event = c.u32();
        let track_location = c.string(STRING_LENGTH_MAX);
        let track_variation = c.string(STRING_LENGTH_MAX);
        let track_length = c.f32();

        // ===== Timings =====
        c.expect(offsets::TIMINGS);
        let num_sectors = c.i32();
        let lap_invalidated = c.flag();
        let best_lap_time = c.f32();
        let last_lap_time = c.f32();
        let current_time = c.f32();
        let split_time_ahead = c.f32();
        let split_time_behind = c.f32();
        let split_time = c.f32();
        let event_time_remaining = c.f32();
        let personal_fastest_lap_time = c.f32();
        let world_fastest_lap_time = c.f32();
        let current_sector1_time = c.f32();
        let current_sector2_time = c.f32();
        let current_sector3_time = c.f32();
        let fastest_sector1_time = c.f32();
        let fastest_sector2_time = c.f32();
        let fastest_sector3_time = c.f32();
        let personal_fastest_sector1_time = c.f32();
        let personal_fastest_sector2_time = c.f32();
        let personal_fastest_sector3_time = c.f32();
        let world_fastest_sector1_time = c.f32();
        let world_fastest_sector2_time = c.f32();
        let world_fastest_sector3_time = c.f32();

        // ===== Flags =====
        c.expect(offsets::FLAGS);
        let highest_flag_colour = c.u32();
        let highest_flag_reason = c.u32();

        // ===== Pit info =====
        c.expect(offsets::PIT_INFO);
        let pit_mode = c.u32();
        let pit_schedule = c.u32();

        // ===== Car state =====
        c.expect(offsets::CAR_STATE);
        let car_flags = c.u32();
        let oil_temp_celsius = c.f32();
        let oil_pressure_kpa = c.f32();
        let water_temp_celsius = c.f32();
        let water_pressure_kpa = c.f32();
        let fuel_pressure_kpa = c.f32();
        let fuel_level = c.f32();
        let fuel_capacity = c.f32();
        let speed = c.f32();
        let rpm = c.f32();
        let max_rpm = c.f32();
        // The filtered inputs: read past, the coaches use the unfiltered ones.
        let _brake = c.f32();
        let _throttle = c.f32();
        let _clutch = c.f32();
        let _steering = c.f32();
        let gear = c.i32();
        let num_gears = c.i32();
        let odometer_km = c.f32();
        let anti_lock_active = c.flag();
        let last_opponent_collision_index = c.i32();
        let last_opponent_collision_magnitude = c.f32();
        let boost_active = c.flag();
        let boost_amount = c.f32();

        // ===== Motion vectors =====
        c.expect(offsets::MOTION);
        let orientation: [f32; 3] = c.f32s();
        let local_velocity: [f32; 3] = c.f32s();
        let world_velocity: [f32; 3] = c.f32s();
        let angular_velocity: [f32; 3] = c.f32s();
        let local_acceleration: [f32; 3] = c.f32s();
        let world_acceleration: [f32; 3] = c.f32s();
        let extents_centre: [f32; 3] = c.f32s();

        // ===== Wheels/tyres =====
        c.expect(offsets::WHEELS);
        let tyre_flags: [u32; TYRE_MAX] = c.u32s();
        let terrain: [u32; TYRE_MAX] = c.u32s();
        let tyre_y: [f32; TYRE_MAX] = c.f32s();
        let tyre_rps: [f32; TYRE_MAX] = c.f32s();
        let tyre_slip_speed: [f32; TYRE_MAX] = c.f32s(); // mTyreSlipSpeed (OBSOLETE: still filled? GripChannels)
        let tyre_temp: [f32; TYRE_MAX] = c.f32s();
        let tyre_grip: [f32; TYRE_MAX] = c.f32s(); // mTyreGrip (OBSOLETE)
        let tyre_height_above_ground: [f32; TYRE_MAX] = c.f32s();
        let tyre_lateral_stiffness: [f32; TYRE_MAX] = c.f32s(); // mTyreLateralStiffness (OBSOLETE)
        let tyre_wear: [f32; TYRE_MAX] = c.f32s();
        let brake_damage: [f32; TYRE_MAX] = c.f32s();
        let suspension_damage: [f32; TYRE_MAX] = c.f32s();
        let brake_temp_celsius: [f32; TYRE_MAX] = c.f32s();
        let tyre_tread_temp: [f32; TYRE_MAX] = c.f32s();
        let tyre_layer_temp: [f32; TYRE_MAX] = c.f32s();
        let tyre_carcass_temp: [f32; TYRE_MAX] = c.f32s();
        let tyre_rim_temp: [f32; TYRE_MAX] = c.f32s();
        let tyre_internal_air_temp: [f32; TYRE_MAX] = c.f32s();

        // ===== Car damage =====
        c.expect(offsets::CAR_DAMAGE);
        let crash_state = c.u32();
        let aero_damage = c.f32();
        let engine_damage = c.f32();

        // ===== Weather =====
        c.expect(offsets::WEATHER);
        let ambient_temperature = c.f32();
        let track_temperature = c.f32();
        let rain_density = c.f32();
        let wind_speed = c.f32();
        let wind_direction_x = c.f32();
        let wind_direction_y = c.f32();
        let cloud_brightness = c.f32();

        // ===== PCars2 additions v8 =====
        c.expect(offsets::SEQUENCE_NUMBER);
        let sequence_number = c.u32();
        let wheel_local_position_y: [f32; TYRE_MAX] = c.f32s();
        let suspension_travel: [f32; TYRE_MAX] = c.f32s();
        let suspension_velocity: [f32; TYRE_MAX] = c.f32s();
        let air_pressure: [f32; TYRE_MAX] = c.f32s();
        let engine_speed_rad_s = c.f32();
        let engine_torque = c.f32();
        let wings: [f32; 2] = c.f32s();
        let hand_brake = c.f32();

        // Per-participant race data arrays (64 entries each)
        // Sector times
        c.expect(offsets::PARTICIPANT_TIMES);
        let p_current_sector1_times: [f32; STORED_PARTICIPANTS_MAX] = c.f32s();
        let p_current_sector2_times: [f32; STORED_PARTICIPANTS_MAX] = c.f32s();
        let p_current_sector3_times: [f32; STORED_PARTICIPANTS_MAX] = c.f32s();
        let p_fastest_sector1_times: [f32; STORED_PARTICIPANTS_MAX] = c.f32s();
        let p_fastest_sector2_times: [f32; STORED_PARTICIPANTS_MAX] = c.f32s();
        let p_fastest_sector3_times: [f32; STORED_PARTICIPANTS_MAX] = c.f32s();
        let p_fastest_lap_times: [f32; STORED_PARTICIPANTS_MAX] = c.f32s();
        let p_last_lap_times: [f32; STORED_PARTICIPANTS_MAX] = c.f32s();

        // Bool array: laps invalidated. 64 bools = 64 bytes, already aligned to 4.
        c.expect(offsets::LAPS_INVALIDATED);
        let p_laps_invalidated: [bool; STORED_PARTICIPANTS_MAX] = std::array::from_fn(|i| map[c.at + i] != 0);
        c.at += STORED_PARTICIPANTS_MAX;

        // Race states per participant
        c.expect(offsets::RACE_STATES);
        let p_race_states: [u32; STORED_PARTICIPANTS_MAX] = c.u32s();
        let p_pit_modes: [u32; STORED_PARTICIPANTS_MAX] = c.u32s();

        // Orientations [64][3]
        c.expect(offsets::ORIENTATIONS);
        let orientations_at = c.at;
        c.at += STORED_PARTICIPANTS_MAX * 3 * 4;

        // Speeds
        c.expect(offsets::SPEEDS);
        let p_speeds: [f32; STORED_PARTICIPANTS_MAX] = c.f32s();

        // Car names [64][64], car class names [64][64]
        c.expect(offsets::CAR_NAMES);
        let car_names_at = c.at;
        c.at += STORED_PARTICIPANTS_MAX * STRING_LENGTH_MAX;
        c.expect(offsets::CAR_CLASS_NAMES);
        let car_class_names_at = c.at;
        c.at += STORED_PARTICIPANTS_MAX * STRING_LENGTH_MAX;

        // Additional race vars
        c.expect(offsets::ENFORCED_PIT_STOP_LAP);
        let enforced_pit_stop_lap = c.i32();
        let translated_track_location = c.string(STRING_LENGTH_MAX);
        let translated_track_variation = c.string(STRING_LENGTH_MAX);
        let brake_bias = c.f32();
        let turbo_boost_pressure = c.f32();

        // Tyre compound names [4][40]
        c.expect(offsets::TYRE_COMPOUNDS);
        let tyre_compound: [String; TYRE_MAX] = std::array::from_fn(|_| c.string(TYRE_COMPOUND_NAME_LENGTH_MAX));

        // Per-participant pit schedules, flags, nationalities
        c.expect(offsets::PIT_SCHEDULES);
        let p_pit_schedules: [u32; STORED_PARTICIPANTS_MAX] = c.u32s();
        let p_highest_flag_colours: [u32; STORED_PARTICIPANTS_MAX] = c.u32s();
        let p_highest_flag_reasons: [u32; STORED_PARTICIPANTS_MAX] = c.u32s();
        let p_nationalities: [u32; STORED_PARTICIPANTS_MAX] = c.u32s();

        c.expect(offsets::SNOW_DENSITY);
        let snow_density = c.f32();

        // ===== AMS2 additions v10 =====
        c.expect(offsets::SESSION_DURATION);
        let session_duration = c.f32();
        let session_additional_laps = c.i32();

        // 3-zone tyre temps
        let tyre_temp_left: [f32; TYRE_MAX] = c.f32s();
        let tyre_temp_center: [f32; TYRE_MAX] = c.f32s();
        let tyre_temp_right: [f32; TYRE_MAX] = c.f32s();

        // DRS
        let drs_state = c.u32();

        // Ride height
        let ride_height: [f32; TYRE_MAX] = c.f32s();

        // Input buttons
        let joy_pad0 = c.u32();
        let d_pad = c.u32();

        // ABS/TCS settings
        let anti_lock_setting = c.i32();
        let traction_control_setting = c.i32();

        // ERS
        let ers_deployment_mode = c.i32();
        let ers_auto_mode_enabled = c.flag();

        // Clutch state
        let clutch_temp = c.f32();
        let clutch_wear = c.f32();
        let clutch_overheated = c.flag();
        let clutch_slipping = c.flag();

        // Yellow flag & session
        let yellow_flag_state = c.i32();
        let session_is_private = c.flag();
        let launch_stage = c.i32();
        c.expect(offsets::END);

        // ===== Enrich participant data with per-participant arrays =====
        for (i, participant) in participants.iter_mut().enumerate() {
            participant.speed = p_speeds[i];
            participant.orientation = f32s_at(map, orientations_at + i * 12);
            participant.car_name = c_string_utf8_lossy(map, car_names_at + i * STRING_LENGTH_MAX, STRING_LENGTH_MAX);
            participant.car_class = c_string_utf8_lossy(map, car_class_names_at + i * STRING_LENGTH_MAX, STRING_LENGTH_MAX);
            participant.race_state = enum_cast::race_state(p_race_states[i]);
            participant.pit_mode = enum_cast::pit_mode(p_pit_modes[i]);
            participant.fastest_lap_time = p_fastest_lap_times[i];
            participant.last_lap_time = p_last_lap_times[i];
            participant.current_sector1_time = p_current_sector1_times[i];
            participant.current_sector2_time = p_current_sector2_times[i];
            participant.current_sector3_time = p_current_sector3_times[i];
            participant.highest_flag = p_highest_flag_colours[i];
            participant.highest_flag_reason = p_highest_flag_reasons[i];
            participant.nationality = p_nationalities[i];
            participant.lap_invalidated = p_laps_invalidated[i];
            participant.pit_schedule = enum_cast::pit_schedule(p_pit_schedules[i]);
            participant.fastest_sector1_time = p_fastest_sector1_times[i];
            participant.fastest_sector2_time = p_fastest_sector2_times[i];
            participant.fastest_sector3_time = p_fastest_sector3_times[i];
        }

        // ===== Build complete TelemetryData =====
        Ok(TelemetryData {
            version,
            build_version,
            sequence_number,

            // Game state
            game_state: enum_cast::game_state(game_state),
            session_state: enum_cast::session_state(session_state),
            race_state: enum_cast::race_state(race_state),
            // The car state below (speed, inputs, tyres) is the viewed car's: in a replay or when spectating that is
            // not the player.
            viewing_other_car: player_idx != viewed_idx,

            // Track & car
            track_name: track_location,
            track_variation,
            translated_track_name: translated_track_location,
            translated_track_variation,
            car_name,
            car_class: car_class_name,
            track_length,

            // Position & lap
            position: race_position as i32,
            num_participants,
            current_lap: current_lap as i32,
            laps_completed: laps_completed as i32,
            lap_distance: current_lap_distance,
            current_sector,
            lap_invalidated: p_laps_invalidated.get(player_idx).copied().unwrap_or(lap_invalidated),
            player_name,

            // Timing - use per-participant arrays for local player (online-safe).
            // The global timing section (currentTime, bestLapTime, lastLapTime) is for viewedParticipantIndex which
            // can be a different player in online mode. Per-participant arrays (pFastestLapTimes, pLastLapTimes) are
            // always correct. CurrentLapTime has no per-participant equivalent, so we use the global value only when
            // viewedParticipantIndex matches the local player; otherwise we fall back to 0 (the delta system will
            // skip frames with CurrentLapTime == 0).
            current_lap_time: if player_idx == viewed_idx { current_time } else { 0.0 },
            last_lap_time: p_last_lap_times.get(player_idx).copied().unwrap_or(last_lap_time),
            best_lap_time: p_fastest_lap_times.get(player_idx).copied().unwrap_or(best_lap_time),
            personal_best_lap_time: p_fastest_lap_times.get(player_idx).copied().unwrap_or(personal_fastest_lap_time),
            world_best_lap_time: world_fastest_lap_time,
            sector1_time: current_sector1_time,
            sector2_time: current_sector2_time,
            sector3_time: current_sector3_time,
            fastest_sector1: fastest_sector1_time,
            fastest_sector2: fastest_sector2_time,
            fastest_sector3: fastest_sector3_time,
            personal_fastest_sector1: personal_fastest_sector1_time,
            personal_fastest_sector2: personal_fastest_sector2_time,
            personal_fastest_sector3: personal_fastest_sector3_time,
            world_fastest_sector1: world_fastest_sector1_time,
            world_fastest_sector2: world_fastest_sector2_time,
            world_fastest_sector3: world_fastest_sector3_time,
            num_sectors,
            split_time_ahead,
            split_time_behind,
            split_time,
            session_time_remaining: event_time_remaining,

            // Inputs - unfiltered for accuracy
            throttle: unfiltered_throttle,
            brake: unfiltered_brake,
            steering: unfiltered_steering,
            clutch: unfiltered_clutch,
            handbrake: hand_brake,

            // Car state
            speed,
            rpm,
            max_rpm,
            gear,
            num_gears,
            car_flags,
            abs_active: anti_lock_active,
            boost_active,
            boost_amount,
            odometer_km,
            engine_torque,
            engine_speed: engine_speed_rad_s,
            turbo_boost_pressure,
            brake_bias, // AMS2 mBrakeBias: direct passthrough, displayed as front bias %
            anti_lock_setting,
            traction_control_setting,

            // Fuel
            fuel_level,
            fuel_capacity,
            fuel_pressure: fuel_pressure_kpa,

            // Clutch state
            clutch_temp,
            clutch_wear,
            clutch_overheated,
            clutch_slipping,

            // Tyres - complete data
            tyre_temp,
            tyre_temp_left,
            tyre_temp_center,
            tyre_temp_right,
            tyre_wear,
            tyre_pressure: air_pressure,
            brake_temp: brake_temp_celsius,
            brake_damage,
            suspension_damage,
            suspension_travel,
            suspension_velocity,
            ride_height,
            tyre_rps,
            tyre_y,
            tyre_height_above_ground,
            tyre_slip_speed: Some(tyre_slip_speed),
            tyre_grip: Some(tyre_grip),
            tyre_lateral_stiffness: Some(tyre_lateral_stiffness),
            tyre_tread_temp,
            tyre_layer_temp,
            tyre_carcass_temp,
            tyre_rim_temp,
            tyre_internal_air_temp,
            tyre_flags,
            terrain,
            tyre_compound,

            // Wings
            wings,

            // Motion & physics
            orientation,
            local_velocity,
            world_velocity,
            angular_velocity,
            local_acceleration,
            world_acceleration,
            extents_centre,
            world_position: player_position,
            wheel_local_position_y,

            // Temperatures
            oil_temp: oil_temp_celsius,
            oil_pressure: oil_pressure_kpa,
            water_temp: water_temp_celsius,
            water_pressure: water_pressure_kpa,
            ambient_temp: ambient_temperature,
            track_temp: track_temperature,

            // Damage
            aero_damage,
            engine_damage,
            crash_state,
            last_collision_index: last_opponent_collision_index,
            last_collision_magnitude: last_opponent_collision_magnitude,

            // Pit
            pit_mode: enum_cast::pit_mode(pit_mode),
            pit_schedule: enum_cast::pit_schedule(pit_schedule),
            enforced_pit_stop_lap,

            // Flags
            highest_flag: enum_cast::flag_colour(highest_flag_colour),
            flag_reason: enum_cast::flag_reason(highest_flag_reason),
            yellow_flag_state: enum_cast::yellow_flag_state(yellow_flag_state),

            // DRS & ERS
            drs_state,
            ers_deployment_mode: enum_cast::ers_deployment_mode(ers_deployment_mode),
            ers_auto_mode: ers_auto_mode_enabled,

            // Input state
            joy_pad0,
            d_pad,

            // Weather
            rain_density,
            snow_density,
            wind_speed,
            wind_direction_x,
            wind_direction_y,
            cloud_brightness,

            // Session
            session_duration,
            session_additional_laps,
            laps_in_event,
            session_is_private,
            launch_stage: enum_cast::launch_stage(launch_stage),

            // Participants
            participants,

            ..Default::default()
        })
    }
}

// Game process & stale data detection
const AMS2_PROCESS_NAMES: [&str; 2] = ["AMS2AVX", "AMS2"];
/// ~2 seconds at 20 Hz polling.
const STALE_FRAME_THRESHOLD: i32 = 40;

/// Reads Automobilista 2 (and Project CARS 2) from the shared memory "$pcars2$".
pub struct Ams2SharedMemoryReader {
    map_name: String,
    map: Option<SharedMemoryMap>,
    connection: ConnectionState,
    parser: Ams2FrameParser,
    buffer: Vec<u8>,
    is_game_running: GameRunningCheck,
    last_sequence_number: u32,
    stale_frame_count: i32,
}

impl Default for Ams2SharedMemoryReader {
    fn default() -> Self {
        Self::new()
    }
}

impl Ams2SharedMemoryReader {
    pub fn new() -> Self {
        Self::with_source(SHARED_MEMORY_NAME, Box::new(Self::is_game_process_running))
    }

    /// For tests: another map name and something else than the process check.
    pub(crate) fn with_source(map_name: &str, is_game_running: GameRunningCheck) -> Self {
        Self {
            map_name: map_name.to_owned(),
            map: None,
            connection: ConnectionState::new(),
            parser: Ams2FrameParser::new(),
            buffer: vec![0; AMS2_READ_SIZE],
            is_game_running,
            last_sequence_number: 0,
            stale_frame_count: 0,
        }
    }

    /// Check if the AMS2 game process is running.
    pub fn is_game_process_running() -> bool {
        process_check::any_running(AMS2_PROCESS_NAMES)
    }

    fn read_frame(&mut self) -> Result<TelemetryData, MapError> {
        let map = self.map.as_mut().ok_or(MapError::NotFound)?;
        map.refresh()?;
        MapBytes::read(map, 0, &mut self.buffer)?;
        self.parser.parse(&self.buffer).map_err(|invalid| MapError::Io(invalid.to_string()))
    }
}

impl TelemetryReader for Ams2SharedMemoryReader {
    fn game_name(&self) -> &'static str {
        "Automobilista 2"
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
        match SharedMemoryMap::open_read(&self.map_name) {
            Ok(map) => {
                self.map = Some(map);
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
        self.map = None;
        self.last_sequence_number = 0;
        self.stale_frame_count = 0;
        self.parser.reset();
        self.connection.set(false);
    }

    fn read_telemetry(&mut self) -> Option<TelemetryData> {
        if !self.connection.is_connected() || self.map.is_none() {
            // Only try to connect if the game process is actually running
            if !(self.is_game_running)() {
                return None;
            }
            if !self.try_connect() {
                return None;
            }
            // Reset stale detection on fresh connect
            self.last_sequence_number = 0;
            self.stale_frame_count = 0;
        }

        let data = match self.read_frame() {
            Ok(data) => data,
            Err(_) => {
                // A map that cannot be read (any more): the game is gone or is another version.
                self.disconnect();
                return None;
            }
        };

        // Stale data detection: if sequence number doesn't change, data is stale
        if data.sequence_number == self.last_sequence_number {
            self.stale_frame_count += 1;
            if self.stale_frame_count >= STALE_FRAME_THRESHOLD {
                // Double check: is the game process still running?
                if !(self.is_game_running)() {
                    // Game process gone + stale data: disconnecting
                    self.disconnect();
                    return None;
                }
                // Process still running but data frozen (e.g. loading screen) - reset counter
                self.stale_frame_count = STALE_FRAME_THRESHOLD / 2;
            }
        } else {
            self.stale_frame_count = 0;
            self.last_sequence_number = data.sequence_number;
        }

        Some(data)
    }
}

impl Drop for Ams2SharedMemoryReader {
    fn drop(&mut self) {
        self.disconnect();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::coaching::DriverNames;
use crate::models::{
        car_flags, ErsDeploymentMode, FlagColour, FlagReason, GameState, LaunchStage, PitMode, PitSchedule, RaceState,
        SessionState, YellowFlagState,
    };

    /// A zeroed copy of the map, written at the offsets of SharedMemory.h.
    struct Frame(Vec<u8>);

    impl Frame {
        fn new() -> Self {
            Frame(vec![0; AMS2_READ_SIZE])
        }
        fn u32(&mut self, offset: usize, value: u32) -> &mut Self {
            self.0[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
            self
        }
        fn i32(&mut self, offset: usize, value: i32) -> &mut Self {
            self.u32(offset, value as u32)
        }
        fn f32(&mut self, offset: usize, value: f32) -> &mut Self {
            self.u32(offset, value.to_bits())
        }
        fn f32s(&mut self, offset: usize, values: &[f32]) -> &mut Self {
            for (i, value) in values.iter().enumerate() {
                self.f32(offset + i * 4, *value);
            }
            self
        }
        fn byte(&mut self, offset: usize, value: u8) -> &mut Self {
            self.0[offset] = value;
            self
        }
        fn text(&mut self, offset: usize, value: &str) -> &mut Self {
            self.0[offset..offset + value.len()].copy_from_slice(value.as_bytes());
            self
        }
        /// sParticipantInfo `index`: active, name, position, lap distance, race position, laps, lap, sector.
        fn participant(&mut self, index: usize, name: &str, race_position: u32) -> &mut Self {
            let at = 28 + index * 100;
            self.byte(at, 1)
                .text(at + 1, name)
                .f32s(at + 68, &[100.0 + index as f32, 2.0, -300.0])
                .f32(at + 80, 1234.5 + index as f32)
                .u32(at + 84, race_position)
                .u32(at + 88, 4)
                .u32(at + 92, 5)
                .i32(at + 96, 2)
        }
    }

    #[test]
    fn the_layout_adds_up_to_the_csharp_offsets() {
        // The running offset of the C# reader, part by part: sizes from SharedMemory.h version 14.
        assert_eq!(offsets::PARTICIPANTS + 64 * 100, offsets::UNFILTERED_INPUT);
        assert_eq!(offsets::UNFILTERED_INPUT + 4 * 4, offsets::VEHICLE_INFORMATION);
        assert_eq!(offsets::VEHICLE_INFORMATION + 2 * 64, offsets::EVENT_INFORMATION);
        assert_eq!(offsets::EVENT_INFORMATION + 4 + 2 * 64 + 4, offsets::TIMINGS);
        assert_eq!(offsets::TIMINGS + 4 + 4 + 21 * 4, offsets::FLAGS);
        assert_eq!(offsets::FLAGS + 8, offsets::PIT_INFO);
        assert_eq!(offsets::PIT_INFO + 8, offsets::CAR_STATE);
        assert_eq!(offsets::CAR_STATE + 23 * 4, offsets::MOTION);
        assert_eq!(offsets::MOTION + 7 * 12, offsets::WHEELS);
        assert_eq!(offsets::WHEELS + 18 * 16, offsets::CAR_DAMAGE);
        assert_eq!(offsets::CAR_DAMAGE + 12, offsets::WEATHER);
        assert_eq!(offsets::WEATHER + 7 * 4, offsets::SEQUENCE_NUMBER);
        assert_eq!(offsets::SEQUENCE_NUMBER + 4 + 4 * 16 + 8 + 8 + 4, offsets::PARTICIPANT_TIMES);
        assert_eq!(offsets::PARTICIPANT_TIMES + 8 * 256, offsets::LAPS_INVALIDATED);
        assert_eq!(offsets::LAPS_INVALIDATED + 64, offsets::RACE_STATES);
        assert_eq!(offsets::RACE_STATES + 2 * 256, offsets::ORIENTATIONS);
        assert_eq!(offsets::ORIENTATIONS + 64 * 12, offsets::SPEEDS);
        assert_eq!(offsets::SPEEDS + 256, offsets::CAR_NAMES);
        assert_eq!(offsets::CAR_NAMES + 64 * 64, offsets::CAR_CLASS_NAMES);
        assert_eq!(offsets::CAR_CLASS_NAMES + 64 * 64, offsets::ENFORCED_PIT_STOP_LAP);
        assert_eq!(offsets::ENFORCED_PIT_STOP_LAP + 4 + 2 * 64 + 8, offsets::TYRE_COMPOUNDS);
        assert_eq!(offsets::TYRE_COMPOUNDS + 4 * 40, offsets::PIT_SCHEDULES);
        assert_eq!(offsets::PIT_SCHEDULES + 4 * 256, offsets::SNOW_DENSITY);
        assert_eq!(offsets::SNOW_DENSITY + 4, offsets::SESSION_DURATION);
        assert_eq!(offsets::SESSION_DURATION + 8 + 3 * 16 + 4 + 16 + 8 + 8 + 8 + 16 + 12, offsets::END);
        assert_eq!(AMS2_READ_SIZE, 20704);
    }

    #[test]
    fn a_short_copy_is_refused_and_an_empty_one_parses() {
        let mut parser = Ams2FrameParser::new();
        assert!(parser.parse(&vec![0; AMS2_READ_SIZE - 1]).is_err());
        // The debug checks of the parser's position run over the whole struct here.
        let data = parser.parse(&vec![0; AMS2_READ_SIZE]).unwrap();
        assert_eq!(data.game_state, GameState::Exited);
        assert!(data.participants.is_empty());
        assert!(!data.viewing_other_car);
        assert_eq!(data.tyre_slip_speed, Some([0.0; 4]));
    }

    #[test]
    fn every_part_of_the_struct_lands_in_its_field() {
        let mut f = Frame::new();
        f.u32(0, 14).u32(4, 1502).u32(8, 2).u32(12, 5).u32(16, 2);
        f.i32(20, 1).i32(24, 3);
        f.participant(0, "Pete Townsend (AI)", 2).participant(1, "Jasper Hoogendoorn", 1).participant(2, "Zoë Ångström", 3);
        // Unfiltered input, vehicle, event
        f.f32s(6428, &[0.75, 0.25, -0.5, 0.125]);
        f.text(6444, "Formula Ultimate Gen2").text(6508, "F-Ultimate");
        f.u32(6572, 12).text(6576, "Spa-Francorchamps").text(6640, "Grand Prix").f32(6704, 7004.0);
        // Timings: sectors, invalid, then 21 floats from 6716
        f.i32(6708, 3).byte(6712, 1);
        f.f32s(6716, &[101.0, 102.0, 43.5, 1.5, 2.5, -0.25, 600.0, 100.5, 99.0]);
        f.f32s(6752, &[30.0, 31.0, 32.0, 29.0, 30.5, 31.5, 29.5, 30.75, 31.75, 28.0, 29.25, 30.25]);
        // Flags, pit, car state
        f.u32(6800, 6).u32(6804, 2).u32(6808, 2).u32(6812, 4);
        f.u32(6816, car_flags::ENGINE_ACTIVE | car_flags::TCS);
        f.f32s(6820, &[110.0, 450.0, 95.0, 180.0, 380.0, 0.5, 110.0, 71.5, 9000.0, 12500.0]);
        f.i32(6876, 5).i32(6880, 8).f32(6884, 321.5).byte(6888, 1).i32(6892, 7).f32(6896, 0.6).byte(6900, 1).f32(6904, 0.3);
        // Motion: orientation .. extents centre
        f.f32s(6908, &[0.01, 1.5, -0.02]).f32s(6920, &[0.5, 0.0, -71.5]).f32s(6932, &[70.0, 0.1, 14.0]);
        f.f32s(6944, &[0.1, 0.2, 0.3]).f32s(6956, &[4.9, 0.0, -9.81]).f32s(6968, &[1.0, 2.0, 3.0]).f32s(6980, &[0.0, 0.4, 0.1]);
        // Wheels: 18 arrays of four
        f.u32(6992, 7).u32(7004, 5).u32(7008, 3).u32(7020, 9);
        f.f32s(7024, &[0.31, 0.32, 0.33, 0.34]).f32s(7040, &[-210.0, -211.0, -212.0, -213.0]).f32s(7056, &[0.5, 0.6, 0.7, 0.8]);
        f.f32s(7072, &[85.0, 86.0, 87.0, 88.0]).f32s(7088, &[0.9, 0.91, 0.92, 0.93]).f32s(7104, &[0.0, 0.01, 0.0, 0.02]);
        f.f32s(7120, &[1.1, 1.2, 1.3, 1.4]).f32s(7136, &[0.05, 0.06, 0.07, 0.08]).f32s(7152, &[0.0, 0.1, 0.0, 0.0]);
        f.f32s(7168, &[0.0, 0.0, 0.2, 0.0]).f32s(7184, &[400.0, 410.0, 300.0, 310.0]).f32s(7200, &[360.0, 361.0, 362.0, 363.0]);
        f.f32s(7216, &[350.0, 351.0, 352.0, 353.0]).f32s(7232, &[340.0, 341.0, 342.0, 343.0]);
        f.f32s(7248, &[330.0, 331.0, 332.0, 333.0]).f32s(7264, &[320.0, 321.0, 322.0, 323.0]);
        // Damage, weather
        f.u32(7280, 1).f32(7284, 0.15).f32(7288, 0.05);
        f.f32s(7292, &[21.0, 33.0, 0.4, 12.0, 0.6, -0.8, 1.2]);
        // v8
        f.u32(7320, 4711).f32s(7324, &[0.2, 0.2, 0.25, 0.25]).f32s(7340, &[0.03, 0.04, 0.05, 0.06]);
        f.f32s(7356, &[0.3, -0.3, 0.2, -0.2]).f32s(7372, &[165.0, 166.0, 150.0, 151.0]);
        f.f32(7388, 942.5).f32(7392, 480.0).f32s(7396, &[0.35, 0.65]).f32(7404, 0.9);
        // Per participant, index 1 (the player): the eight time arrays, invalid, states, orientation, speed, names
        for (array, value) in [40.0f32, 41.0, 42.0, 38.0, 39.0, 40.5, 118.25, 119.5].iter().enumerate() {
            f.f32(7408 + array * 256 + 4, *value);
        }
        f.byte(9456 + 1, 1).u32(9520 + 4, 2).u32(9776 + 4, 2);
        f.f32s(10032 + 12, &[0.1, 0.2, 0.3]).f32(10800 + 4, 71.5);
        f.text(11056 + 64, "Formula Ultimate Gen2").text(15152 + 64, "F-Ultimate");
        f.u32(9520, 3).u32(9776, 4).f32(10800, 60.0).text(11056, "Mercedes-AMG GT3").text(15152, "GT3");
        // Additional race vars, compounds
        f.i32(19248, 9).text(19252, "Spa").text(19316, "GP").f32(19380, 0.58).f32(19384, 150.0);
        f.text(19388, "Soft").text(19428, "Soft").text(19468, "Medium").text(19508, "Medium");
        // Pit schedules, flags, reasons, nationalities for the player
        f.u32(19548 + 4, 5).u32(19804 + 4, 2).u32(20060 + 4, 1).u32(20316 + 4, 31);
        f.f32(20572, 0.2);
        // v10
        f.f32(20576, 1800.0).i32(20580, 1);
        f.f32s(20584, &[80.0, 81.0, 82.0, 83.0]).f32s(20600, &[84.0, 85.0, 86.0, 87.0]).f32s(20616, &[88.0, 89.0, 90.0, 91.0]);
        f.u32(20632, 0b11001).f32s(20636, &[5.5, 5.6, 7.5, 7.6]);
        f.u32(20652, 0x10).u32(20656, 0x2).i32(20660, 3).i32(20664, 4).i32(20668, 4).byte(20672, 1);
        f.f32(20676, 420.0).f32(20680, 0.1).byte(20684, 1).byte(20688, 1).i32(20692, 4).byte(20696, 1).i32(20700, 2);

        let data = Ams2FrameParser::new().parse(&f.0).unwrap();

        assert_eq!((data.version, data.build_version, data.sequence_number), (14, 1502, 4711));
        assert_eq!(data.game_state, GameState::IngamePlaying);
        assert_eq!(data.session_state, SessionState::Race);
        assert_eq!(data.race_state, RaceState::Racing);
        assert!(!data.viewing_other_car);
        assert_eq!((data.track_name.as_str(), data.track_variation.as_str()), ("Spa-Francorchamps", "Grand Prix"));
        assert_eq!((data.translated_track_name.as_str(), data.translated_track_variation.as_str()), ("Spa", "GP"));
        assert_eq!((data.car_name.as_str(), data.car_class.as_str()), ("Formula Ultimate Gen2", "F-Ultimate"));
        assert_eq!((data.track_length, data.laps_in_event), (7004.0, 12));

        // The player is participant 1: the viewed one.
        assert_eq!(data.player_name, "Jasper Hoogendoorn");
        assert_eq!((data.position, data.num_participants, data.current_lap, data.laps_completed), (1, 3, 5, 4));
        assert_eq!((data.lap_distance, data.current_sector), (1235.5, 2));
        assert_eq!(data.world_position, [101.0, 2.0, -300.0]);
        assert!(data.lap_invalidated);

        // Timing: lap times from the per-participant arrays, the rest from the global block.
        assert_eq!((data.current_lap_time, data.last_lap_time, data.best_lap_time), (43.5, 119.5, 118.25));
        assert_eq!((data.personal_best_lap_time, data.world_best_lap_time), (118.25, 99.0));
        assert_eq!((data.split_time_ahead, data.split_time_behind, data.split_time), (1.5, 2.5, -0.25));
        assert_eq!(data.session_time_remaining, 600.0);
        assert_eq!((data.sector1_time, data.sector2_time, data.sector3_time), (30.0, 31.0, 32.0));
        assert_eq!((data.fastest_sector1, data.fastest_sector2, data.fastest_sector3), (29.0, 30.5, 31.5));
        assert_eq!((data.personal_fastest_sector1, data.personal_fastest_sector2, data.personal_fastest_sector3), (29.5, 30.75, 31.75));
        assert_eq!((data.world_fastest_sector1, data.world_fastest_sector2, data.world_fastest_sector3), (28.0, 29.25, 30.25));
        assert_eq!(data.num_sectors, 3);

        assert_eq!((data.throttle, data.brake, data.steering, data.clutch, data.handbrake), (0.75, 0.25, -0.5, 0.125, 0.9));
        assert_eq!((data.speed, data.rpm, data.max_rpm, data.gear, data.num_gears), (71.5, 9000.0, 12500.0, 5, 8));
        assert!(data.engine_active() && data.tcs_active() && !data.speed_limiter_active());
        assert!(data.abs_active && data.boost_active);
        assert_eq!((data.boost_amount, data.odometer_km), (0.3, 321.5));
        assert_eq!((data.engine_torque, data.engine_speed), (480.0, 942.5));
        assert_eq!((data.turbo_boost_pressure, data.brake_bias), (150.0, 0.58));
        assert_eq!((data.anti_lock_setting, data.traction_control_setting), (3, 4));
        assert_eq!((data.fuel_level, data.fuel_capacity, data.fuel_pressure), (0.5, 110.0, 380.0));
        assert_eq!((data.oil_temp, data.oil_pressure, data.water_temp, data.water_pressure), (110.0, 450.0, 95.0, 180.0));
        assert_eq!((data.clutch_temp, data.clutch_wear, data.clutch_overheated, data.clutch_slipping), (420.0, 0.1, true, true));

        assert_eq!(data.orientation, [0.01, 1.5, -0.02]);
        assert_eq!(data.local_velocity, [0.5, 0.0, -71.5]);
        assert_eq!(data.world_velocity, [70.0, 0.1, 14.0]);
        assert_eq!(data.angular_velocity, [0.1, 0.2, 0.3]);
        assert_eq!(data.local_acceleration, [4.9, 0.0, -9.81]);
        assert_eq!(data.world_acceleration, [1.0, 2.0, 3.0]);
        assert_eq!(data.extents_centre, [0.0, 0.4, 0.1]);

        assert_eq!(data.tyre_flags, [7, 0, 0, 5]);
        assert_eq!(data.terrain, [3, 0, 0, 9]);
        assert_eq!(data.tyre_y, [0.31, 0.32, 0.33, 0.34]);
        assert_eq!(data.tyre_rps, [-210.0, -211.0, -212.0, -213.0]);
        assert_eq!(data.tyre_slip_speed, Some([0.5, 0.6, 0.7, 0.8]));
        assert_eq!(data.tyre_temp, [85.0, 86.0, 87.0, 88.0]);
        assert_eq!(data.tyre_grip, Some([0.9, 0.91, 0.92, 0.93]));
        assert_eq!(data.tyre_height_above_ground, [0.0, 0.01, 0.0, 0.02]);
        assert_eq!(data.tyre_lateral_stiffness, Some([1.1, 1.2, 1.3, 1.4]));
        assert_eq!(data.tyre_wear, [0.05, 0.06, 0.07, 0.08]);
        assert_eq!(data.brake_damage, [0.0, 0.1, 0.0, 0.0]);
        assert_eq!(data.suspension_damage, [0.0, 0.0, 0.2, 0.0]);
        assert_eq!(data.brake_temp, [400.0, 410.0, 300.0, 310.0]);
        assert_eq!(data.tyre_tread_temp, [360.0, 361.0, 362.0, 363.0]);
        assert_eq!(data.tyre_layer_temp, [350.0, 351.0, 352.0, 353.0]);
        assert_eq!(data.tyre_carcass_temp, [340.0, 341.0, 342.0, 343.0]);
        assert_eq!(data.tyre_rim_temp, [330.0, 331.0, 332.0, 333.0]);
        assert_eq!(data.tyre_internal_air_temp, [320.0, 321.0, 322.0, 323.0]);
        assert_eq!(data.wheel_local_position_y, [0.2, 0.2, 0.25, 0.25]);
        assert_eq!(data.suspension_travel, [0.03, 0.04, 0.05, 0.06]);
        assert_eq!(data.suspension_velocity, [0.3, -0.3, 0.2, -0.2]);
        assert_eq!(data.tyre_pressure, [165.0, 166.0, 150.0, 151.0]);
        assert_eq!(data.tyre_temp_left, [80.0, 81.0, 82.0, 83.0]);
        assert_eq!(data.tyre_temp_center, [84.0, 85.0, 86.0, 87.0]);
        assert_eq!(data.tyre_temp_right, [88.0, 89.0, 90.0, 91.0]);
        assert_eq!(data.ride_height, [5.5, 5.6, 7.5, 7.6]);
        assert_eq!(data.tyre_compound, ["Soft", "Soft", "Medium", "Medium"]);
        assert_eq!(data.wings, [0.35, 0.65]);
        // AMS2 does not give these.
        assert!(data.tyre_slip_angle.is_none() && data.tyre_load.is_none() && data.steering_shaft_torque.is_nan());

        assert_eq!((data.crash_state, data.aero_damage, data.engine_damage), (1, 0.15, 0.05));
        assert_eq!((data.last_collision_index, data.last_collision_magnitude), (7, 0.6));
        assert_eq!((data.ambient_temp, data.track_temp, data.rain_density, data.snow_density), (21.0, 33.0, 0.4, 0.2));
        assert_eq!((data.wind_speed, data.wind_direction_x, data.wind_direction_y, data.cloud_brightness), (12.0, 0.6, -0.8, 1.2));

        assert_eq!((data.pit_mode, data.pit_schedule, data.enforced_pit_stop_lap), (PitMode::InPit, PitSchedule::Mandatory, 9));
        assert_eq!((data.highest_flag, data.flag_reason), (FlagColour::Yellow, FlagReason::VehicleCrash));
        assert_eq!(data.yellow_flag_state, YellowFlagState::PitsOpen);
        assert_eq!((data.drs_state, data.ers_deployment_mode, data.ers_auto_mode), (0b11001, ErsDeploymentMode::Attack, true));
        assert_eq!((data.joy_pad0, data.d_pad), (0x10, 0x2));
        assert_eq!((data.session_duration, data.session_additional_laps), (1800.0, 1));
        assert!(data.session_is_private);
        assert_eq!(data.launch_stage, LaunchStage::On);

        // The field: names from byte 1 of the record, without the AI marker; the per-participant arrays joined in.
        assert_eq!(data.participants.len(), 3);
        let names: Vec<&str> = data.participants.iter().map(|p| p.name.as_str()).collect();
        assert_eq!(names, ["Pete Townsend", "Jasper Hoogendoorn", "Zoë Ångström"]);
        let ai = &data.participants[0];
        assert_eq!((ai.race_state, ai.pit_mode, ai.speed), (RaceState::Finished, PitMode::InGarage, 60.0));
        assert_eq!((ai.car_name.as_str(), ai.car_class.as_str()), ("Mercedes-AMG GT3", "GT3"));
        let me = &data.participants[1];
        assert!(me.is_active && me.lap_invalidated);
        assert_eq!(me.world_position, [101.0, 2.0, -300.0]);
        assert_eq!((me.current_lap_distance, me.race_position, me.laps_completed, me.current_lap, me.current_sector), (1235.5, 1, 4, 5, 2));
        assert_eq!((me.race_state, me.pit_mode, me.pit_schedule), (RaceState::Racing, PitMode::InPit, PitSchedule::DriveThrough));
        assert_eq!((me.speed, me.orientation), (71.5, [0.1, 0.2, 0.3]));
        assert_eq!((me.current_sector1_time, me.current_sector2_time, me.current_sector3_time), (40.0, 41.0, 42.0));
        assert_eq!((me.fastest_sector1_time, me.fastest_sector2_time, me.fastest_sector3_time), (38.0, 39.0, 40.5));
        assert_eq!((me.fastest_lap_time, me.last_lap_time), (118.25, 119.5));
        assert_eq!((me.highest_flag, me.highest_flag_reason, me.nationality), (2, 1, 31));
        assert_eq!((me.car_name.as_str(), me.car_class.as_str()), ("Formula Ultimate Gen2", "F-Ultimate"));
    }

    #[test]
    fn the_local_player_is_found_by_name_when_the_camera_moves() {
        let mut f = Frame::new();
        f.i32(20, 0).i32(24, 3);
        f.participant(0, "Andre", 3).participant(1, "Carlos", 1).participant(2, "Lena", 2);
        f.f32(6724, 55.0); // mCurrentTime
        f.f32(7408 + 7 * 256, 91.0).f32(7408 + 7 * 256 + 4, 88.0); // last lap times of 0 and 1
        f.f32(6848, 50.0); // mSpeed: the viewed car's

        let mut parser = Ams2FrameParser::new();
        let own = parser.parse(&f.0).unwrap();
        assert_eq!((own.player_name.as_str(), own.position, own.current_lap_time, own.last_lap_time), ("Andre", 3, 55.0, 91.0));
        assert!(!own.viewing_other_car);

        // The camera goes to Carlos: position, lap times and name stay Andre's, the lap clock is not his.
        f.i32(20, 1);
        let spectating = parser.parse(&f.0).unwrap();
        assert_eq!((spectating.player_name.as_str(), spectating.position), ("Andre", 3));
        assert_eq!((spectating.current_lap_time, spectating.last_lap_time), (0.0, 91.0));
        assert!(spectating.viewing_other_car);
        assert_eq!(spectating.speed, 50.0);

        // An inactive record with the player's name is passed over: the viewed car is taken.
        f.byte(28, 0);
        let gone = parser.parse(&f.0).unwrap();
        assert_eq!((gone.player_name.as_str(), gone.last_lap_time), ("Carlos", 88.0));
        assert!(!gone.viewing_other_car);

        // After a reset the first viewed name is the player again.
        parser.reset();
        assert_eq!(parser.parse(&f.0).unwrap().player_name, "Carlos");
    }

    #[test]
    fn indexes_and_counts_outside_the_array_are_clamped() {
        let mut f = Frame::new();
        f.i32(20, -1).i32(24, 500);
        f.participant(0, "First", 1).participant(63, "Last", 64);
        let data = Ams2FrameParser::new().parse(&f.0).unwrap();
        assert_eq!(data.player_name, "First");
        assert_eq!(data.num_participants, 500);
        assert_eq!(data.participants.len(), 64);
        assert_eq!(data.participants[63].name, "Last");

        f.i32(20, 9999).i32(24, -3);
        let data = Ams2FrameParser::new().parse(&f.0).unwrap();
        assert_eq!(data.player_name, "Last");
        assert!(data.participants.is_empty());
    }

    #[test]
    fn driver_names_lose_the_ai_marker_and_the_tracker_id() {
        assert_eq!(DriverNames::clean("Pete Townsend (AI)"), "Pete Townsend");
        assert_eq!(DriverNames::clean("  Pete Townsend [ai] "), "Pete Townsend");
        assert_eq!(DriverNames::clean("Rob (Bot)"), "Rob");
        assert_eq!(DriverNames::clean("Bortolotti [RR:27]"), "Bortolotti");
        assert_eq!(DriverNames::clean("Bortolotti [RR:27] 2"), "Bortolotti");
        // A name that is only the marker stays.
        assert_eq!(DriverNames::clean("(AI)"), "(AI)");
        assert_eq!(DriverNames::clean("Zoë Ångström"), "Zoë Ångström");
        assert_eq!(DriverNames::clean(""), "");
    }

    #[test]
    fn without_a_game_there_is_no_frame_and_no_connection() {
        let name = format!("PitCrewRustTest_{}_no_ams2", std::process::id());
        let mut reader = Ams2SharedMemoryReader::with_source(&name, Box::new(|| false));
        assert_eq!(reader.game_name(), "Automobilista 2");
        assert!(reader.read_telemetry().is_none());
        assert!(!reader.try_connect());
        assert!(!reader.is_connected());
    }

    #[cfg(windows)]
    #[test]
    fn reads_a_map_and_lets_go_when_the_game_is_gone() {
        use crate::shared_memory::shared_memory_map::test_map::TestMap;
        use std::sync::atomic::{AtomicBool, Ordering};
        use std::sync::{Arc, Mutex};

        let made = TestMap::create("ams2", AMS2_READ_SIZE);
        let mut f = Frame::new();
        f.i32(24, 1).participant(0, "Andre", 1).u32(7320, 1).f32(6848, 42.0);
        made.write(0, &f.0);

        let running = Arc::new(AtomicBool::new(true));
        let heard = Arc::new(Mutex::new(Vec::new()));
        let (is_running, sink) = (running.clone(), heard.clone());
        let mut reader = Ams2SharedMemoryReader::with_source(&made.name, Box::new(move || is_running.load(Ordering::SeqCst)));
        reader.set_connection_changed(Some(Box::new(move |connected| sink.lock().unwrap().push(connected))));

        let first = reader.read_telemetry().unwrap();
        assert!(reader.is_connected());
        assert_eq!((first.player_name.as_str(), first.speed, first.sequence_number), ("Andre", 42.0, 1));

        // A frozen sequence number with the game still there (a loading screen): frames keep coming.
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
        // No process, so no new attempt.
        assert!(reader.read_telemetry().is_none());
    }
}
