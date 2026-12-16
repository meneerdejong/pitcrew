//! Port of `SharedMemory/Lmu/LmuFrameParser.cs`.
//!
//! Turns a copy of LMU_Data into [`TelemetryData`], in the form and units of AMS2. The rest of PitCrew (coaches, HUD,
//! sync, delta) knows only one language; every exception per game that would have to go there is solved here.
//!
//! Conversions that do not speak for themselves (established with real AMS2 telemetry from the local database, not
//! from header comments - those are not always right for AMS2):
//!  - Local axes: rF2 and AMS2 both use +x left, +y up, +z backwards. Velocity and acceleration pass unchanged.
//!  - Rotation speed: rF2 counts yaw to the right positive, AMS2 negative. Reverse.
//!  - Tyre wear: rF2 mWear is 1.0 on a new tyre, AMS2 0.0. So 1 - mWear.
//!  - Ride height: rF2 in metres, AMS2 in centimetres.
//!  - Brake bias: rF2 gives the rear share, and the AMS2 value turns out to be that share in practice too
//!    (0.36-0.43) - passed unchanged.
//!  - Temperatures: tyre zones in rF2 in Kelvin, AMS2 shows them in Celsius; the "tread/layer/carcass" values AMS2
//!    does keep in Kelvin. As tyre temperature we take the core (mTireInnerLayerTemperature), not the surface: that
//!    is what LMU itself shows in the tyre screen. See the explanation at the wheel below.
//!  - Times: not set is -1 in AMS2.

use super::layout::{self as l, generic, root, scoring_block, scoring_info, telem, telemetry_block, vehicle, wheel};
use crate::models::{
    car_flags, drs_state, tyre_flags, FlagColour, GameState, ParticipantData, PitMode, RaceState, ReplayTelemetry,
    SessionState, TelemetryData, TrackLimitTelemetry, WheelTrackTelemetry, YellowFlagState,
};
use crate::shared_memory::bytes::{c_string_utf8_or_latin1, f32_at, f64_at, i16_at, i32_at, u16_at, u32_at};
use crate::shared_memory::{online_lobby, InvalidFrame};
use std::collections::{BTreeMap, HashMap};
use std::f64::consts::PI;

const KELVIN_OFFSET: f64 = 273.15;

/// A telemetry slot this far (s) behind the player's is not this moment's: an empty slot or a car gone.
const FRESH_TELEMETRY_SECONDS: f64 = 0.25;
/// The scoring block is carried forward at most this long (s): its 5 Hz, and a little.
const MAX_SCORING_AGE: f64 = 0.3;

const WHEEL_RAW_DOUBLES: [(&str, usize); 16] = [
    ("mSuspensionDeflection", wheel::SUSPENSION_DEFLECTION),
    ("mRideHeight", wheel::RIDE_HEIGHT),
    ("mSuspForce", wheel::SUSP_FORCE),
    ("mBrakePressure", wheel::BRAKE_PRESSURE),
    ("mLateralPatchVel", wheel::LATERAL_PATCH_VEL),
    ("mLongitudinalPatchVel", wheel::LONGITUDINAL_PATCH_VEL),
    ("mLateralGroundVel", wheel::LATERAL_GROUND_VEL),
    ("mLongitudinalGroundVel", wheel::LONGITUDINAL_GROUND_VEL),
    ("mCamber", wheel::CAMBER),
    ("mLateralForce", wheel::LATERAL_FORCE),
    ("mLongitudinalForce", wheel::LONGITUDINAL_FORCE),
    ("mTireLoad", wheel::TIRE_LOAD),
    ("mGripFract", wheel::GRIP_FRACT),
    ("mVerticalTireDeflection", wheel::VERTICAL_TIRE_DEFLECTION),
    ("mWheelYLocation", wheel::WHEEL_Y_LOCATION),
    ("mToe", wheel::TOE),
];

/// A copy of LMU_Data to [`TelemetryData`]. Keeps what it needs from frame to frame: one parser per connection.
#[derive(Debug)]
pub struct LmuFrameParser {
    sequence: u32,
    last_elapsed: f64,
    /// The local-yellow bytes of the last frame (`TelemetryData::lmu_flag_raw`).
    last_flag_raw: i64,
    last_scoring_et: f64,
    options_location_seen: bool,
    advanced: bool,
    game_version: i32,
}

impl Default for LmuFrameParser {
    fn default() -> Self {
        Self {
            sequence: 0,
            last_elapsed: f64::NAN,
            last_flag_raw: -1,
            last_scoring_et: f64::NAN,
            options_location_seen: false,
            advanced: false,
            game_version: 0,
        }
    }
}

impl LmuFrameParser {
    pub fn new() -> Self {
        Self::default()
    }

    /// True when this frame had new data compared with the previous one.
    pub fn advanced(&self) -> bool {
        self.advanced
    }

    pub fn game_version(&self) -> i32 {
        self.game_version
    }

    pub fn reset(&mut self) {
        self.sequence = 0;
        self.last_elapsed = f64::NAN;
        self.last_scoring_et = f64::NAN;
        self.options_location_seen = false;
        self.advanced = false;
    }

    /// `map`: a copy of LMU_Data of at least [`MAP_SIZE`](l::MAP_SIZE) bytes. `observed_at_utc`: the wall clock of
    /// the copy in seconds since the Unix epoch (the C# frame's `Timestamp`), for the track-limit observations.
    pub fn parse(&mut self, map: &[u8], observed_at_utc: f64) -> Result<TelemetryData, InvalidFrame> {
        if map.len() < l::MAP_SIZE {
            return Err(InvalidFrame("LMU snapshot is shorter than the verified SDK layout"));
        }
        let si = root::SCORING + scoring_block::SCORING_INFO;
        let tb = root::TELEMETRY;

        self.game_version = i32_at(map, root::GENERIC + generic::GAME_VERSION);
        let options_location = map[root::GENERIC + generic::OPTIONS_LOCATION] as i32;
        if options_location != 0 {
            self.options_location_seen = true;
        }

        let track_name = text(map, si + scoring_info::TRACK_NAME, 64);
        let num_vehicles = i32_at(map, si + scoring_info::NUM_VEHICLES);
        if num_vehicles < 0 || num_vehicles > l::MAX_VEHICLES as i32 {
            return Err(InvalidFrame("LMU scoring vehicle count outside the verified array"));
        }
        let num_vehicles = num_vehicles as usize;
        let session = i32_at(map, si + scoring_info::SESSION);
        let game_phase = map[si + scoring_info::GAME_PHASE] as i32;
        let in_realtime = map[si + scoring_info::IN_REALTIME] != 0;
        let scoring_et = f64_at(map, si + scoring_info::CURRENT_ET);

        let player_has_vehicle = map[tb + telemetry_block::PLAYER_HAS_VEHICLE] != 0;
        if map[tb + telemetry_block::ACTIVE_VEHICLES] as usize > l::MAX_VEHICLES {
            return Err(InvalidFrame("LMU telemetry vehicle count outside the verified array"));
        }
        let player_telem_idx = map[tb + telemetry_block::PLAYER_VEHICLE_IDX] as usize;
        if player_has_vehicle && player_telem_idx >= l::MAX_VEHICLES {
            return Err(InvalidFrame("LMU player telemetry index outside the verified array"));
        }
        let t = tb + telemetry_block::TELEM_INFO + player_telem_idx * telem::SIZE;
        let mut has_telem = player_has_vehicle && player_telem_idx < l::MAX_VEHICLES;
        let telem_id = if has_telem { i32_at(map, t + telem::ID) } else { -1 };

        // Never combine a scoring player with telemetry from a different vehicle during loading.
        let mut scoring_player: Option<usize> = None;
        let mut matching_telem: Option<usize> = None;
        for i in 0..num_vehicles {
            let vo = vehicle_offset(i);
            if map[vo + vehicle::IS_PLAYER] != 0 {
                if scoring_player.is_some() {
                    return Err(InvalidFrame("LMU scoring contains multiple player records"));
                }
                scoring_player = Some(vo);
            }
            if has_telem && i32_at(map, vo + vehicle::ID) == telem_id {
                if matching_telem.is_some() {
                    return Err(InvalidFrame("LMU scoring contains duplicate player vehicle IDs"));
                }
                matching_telem = Some(vo);
            }
        }
        let control = |vo: usize| map[vo + vehicle::CONTROL] as i8;
        let mut replay = match scoring_player {
            Some(player) => control(player) == 3,
            None => matching_telem.is_some_and(|matching| control(matching) == 3),
        };
        // A saved spectator replay can contain a scoring field without a player telemetry slot. Only an explicit
        // replay control on every scored car establishes replay in that case; absent telemetry alone is also normal
        // in a garage.
        if matching_telem.is_none() && scoring_player.is_none() && num_vehicles > 0 {
            replay = (0..num_vehicles).all(|i| control(vehicle_offset(i)) == 3);
        }
        if has_telem
            && (replay && matching_telem.is_none()
                || scoring_player.is_some_and(|player| i32_at(map, player + vehicle::ID) != telem_id))
        {
            if !replay {
                return Err(InvalidFrame("LMU scoring and telemetry player IDs differ during transition"));
            }
            // Explicit replay scoring remains usable when a camera transition points the telemetry slot at another
            // car. Discard that entire physics block instead of mixing identities or dropping Fred's coherent
            // scoring field.
            has_telem = false;
        }
        let v = if has_telem { matching_telem } else { scoring_player };

        let elapsed = if has_telem { f64_at(map, t + telem::ELAPSED_TIME) } else { scoring_et };
        self.advanced = elapsed != self.last_elapsed || scoring_et != self.last_scoring_et;
        if self.advanced {
            self.sequence = self.sequence.wrapping_add(1);
        }
        self.last_elapsed = elapsed;
        self.last_scoring_et = scoring_et;

        let mut data = TelemetryData {
            version: self.game_version.max(0) as u32,
            steering_force_raw: f32_at(map, root::GENERIC + generic::FFB_TORQUE),
            sequence_number: self.sequence,
            track_name: track_name.clone(),
            translated_track_name: track_name.clone(),
            track_length: f64_at(map, si + scoring_info::LAP_DIST) as f32,
            num_participants: num_vehicles as i32,
            num_sectors: 3,
            player_name: text(map, si + scoring_info::PLAYER_NAME, 32),
            session_state: map_session(session, game_phase),
            session_time_remaining: f32_at(map, si + scoring_info::SESSION_TIME_REMAINING),
            session_duration: f64_at(map, si + scoring_info::END_ET) as f32,
            laps_in_event: map_max_laps(i32_at(map, si + scoring_info::MAX_LAPS)),
            yellow_flag_state: map_yellow(map[si + scoring_info::YELLOW_FLAG_STATE] as i8),
            ambient_temp: f64_at(map, si + scoring_info::AMBIENT_TEMP) as f32,
            track_temp: f64_at(map, si + scoring_info::TRACK_TEMP) as f32,
            rain_density: f64_at(map, si + scoring_info::RAINING) as f32,
            cloud_brightness: (1.0 - f64_at(map, si + scoring_info::DARK_CLOUD)) as f32,
            ..Default::default()
        };

        let wind = vec3(map, si + scoring_info::WIND);
        data.wind_speed = length(wind);
        if data.wind_speed > 0.01 {
            data.wind_direction_x = wind[0] / data.wind_speed;
            data.wind_direction_y = wind[2] / data.wind_speed;
        }

        data.game_state = self.map_game_state(
            &track_name,
            num_vehicles,
            in_realtime,
            options_location,
            game_phase,
            has_telem,
            v.map_or(0, |v| map[v + vehicle::FINISH_STATUS] as i8 as i32),
            replay,
        );

        let (participants, world_best) =
            read_participants(map, num_vehicles, if has_telem { elapsed } else { f64::NAN }, scoring_et);
        data.participants = participants;
        data.world_best_lap_time = world_best;
        // Multiplayer: the server, hashed, for the shared voice room (mGameMode 2 = client, 3 = server and client).
        data.online_lobby_id = online_lobby::for_lmu(
            map[si + scoring_info::GAME_MODE],
            u16_at(map, si + scoring_info::SERVER_PORT),
            u32_at(map, si + scoring_info::SERVER_PUBLIC_IP),
            &text(map, si + scoring_info::SERVER_NAME, 32),
        );

        if let Some(v) = v {
            fill_from_scoring(map, v, &mut data, game_phase, si);
        }
        if has_telem {
            fill_from_telemetry(map, t, &mut data);
        }
        data.replay = Some(ReplayTelemetry {
            active: Some(replay),
            field_available: !data.participants.is_empty(),
            weather_available: true,
            // LMU's scoring/simulation elapsed time is not documented as the replay cursor. Picture motion supplies a
            // safe fallback clock. Nor does this SDK identify the viewed camera: player telemetry is not a focus
            // contract.
            vehicle_telemetry_available: !replay && has_telem,
            inputs_available: !replay && has_telem,
            wheel_telemetry_available: !replay && has_telem,
            race_clock_available: false,
            ..Default::default()
        });
        data.track_limits = Some(Box::new(self.read_track_limit_observations(
            map,
            si,
            v,
            has_telem.then_some(t),
            &data.track_name,
            observed_at_utc,
        )));

        // The local yellows as LMU gives them, for the log only, on the frame they change (see
        // `TelemetryData::lmu_flag_raw`)
        let byte = |offset: usize| map[offset] as i64;
        let sector_flag = si + scoring_info::SECTOR_FLAG;
        let yellow_state = si + scoring_info::YELLOW_FLAG_STATE;
        let mut flag_raw = byte(sector_flag)
            | byte(sector_flag + 1) << 8
            | byte(sector_flag + 2) << 16
            | byte(yellow_state) << 24
            | (game_phase as i64) << 32;
        if let Some(v) = v {
            flag_raw |= byte(v + vehicle::SECTOR) << 40 | byte(v + vehicle::INDIVIDUAL_PHASE) << 48 | byte(v + vehicle::FLAG) << 56;
        }
        if flag_raw != self.last_flag_raw {
            self.last_flag_raw = flag_raw;
            let mut raw = format!(
                "sectors {},{},{}, yellow state {}, phase {}",
                map[sector_flag] as i8,
                map[sector_flag + 1] as i8,
                map[sector_flag + 2] as i8,
                map[yellow_state] as i8,
                game_phase
            );
            if let Some(v) = v {
                raw.push_str(&format!(
                    ", player sector {}, own phase {}, flag {}",
                    map[v + vehicle::SECTOR],
                    map[v + vehicle::INDIVIDUAL_PHASE],
                    map[v + vehicle::FLAG]
                ));
            }
            data.lmu_flag_raw = Some(raw);
        }

        Ok(data)
    }

    fn read_track_limit_observations(
        &self,
        m: &[u8],
        si: usize,
        v: Option<usize>,
        t: Option<usize>,
        track_name: &str,
        observed_at_utc: f64,
    ) -> TrackLimitTelemetry {
        let penalty_scale = m[si + scoring_info::TRACK_LIMITS_STEPS_PER_PENALTY] as i32;
        let point_scale = m[si + scoring_info::TRACK_LIMITS_STEPS_PER_POINT] as i32;
        let mut result = TrackLimitTelemetry {
            source: "LMU_Data SDK".to_owned(),
            source_version: self.game_version.to_string(),
            observed_at_utc,
            source_time_seconds: finite(f64_at(m, t.map_or(si + scoring_info::CURRENT_ET, |t| t + telem::ELAPSED_TIME))),
            // The adapter's sequence is local; the inspected SDK exposes no native frame sequence here.
            track_id: track_name.to_owned(),
            steps_per_penalty: (penalty_scale > 0).then_some(penalty_scale),
            steps_per_point: (point_scale > 0).then_some(point_scale),
            ..Default::default()
        };
        add_raw(&mut result.channels, "ScoringInfoV01.mCurrentET", f64_at(m, si + scoring_info::CURRENT_ET));
        set(&mut result.channels, "ScoringInfoV01.mTrackLimitsStepsPerPenalty", penalty_scale as f64);
        set(&mut result.channels, "ScoringInfoV01.mTrackLimitsStepsPerPoint", point_scale as f64);
        set(&mut result.channels, "ScoringInfoV01.mSession", i32_at(m, si + scoring_info::SESSION) as f64);
        set(&mut result.channels, "ScoringInfoV01.mGamePhase", m[si + scoring_info::GAME_PHASE] as f64);
        set(&mut result.channels, "ScoringInfoV01.mInRealtime", m[si + scoring_info::IN_REALTIME] as f64);
        set(
            &mut result.channels,
            "SharedMemoryTelemetryData.activeVehicles",
            m[root::TELEMETRY + telemetry_block::ACTIVE_VEHICLES] as f64,
        );
        set(
            &mut result.channels,
            "SharedMemoryTelemetryData.playerHasVehicle",
            m[root::TELEMETRY + telemetry_block::PLAYER_HAS_VEHICLE] as f64,
        );
        if let Some(v) = v {
            result.path_lateral_m = finite(f64_at(m, v + vehicle::PATH_LATERAL));
            // Approximate, same-side path reference; never a legal boundary.
            result.track_edge_m = finite(f64_at(m, v + vehicle::TRACK_EDGE));
            let penalties = i16_at(m, v + vehicle::NUM_PENALTIES) as i32;
            result.num_penalties = (penalties >= 0).then_some(penalties);
            set(&mut result.channels, "VehicleScoringInfoV01.mNumPenalties", penalties as f64);
            set(&mut result.channels, "VehicleScoringInfoV01.mID", i32_at(m, v + vehicle::ID) as f64);
            set(&mut result.channels, "VehicleScoringInfoV01.mCountLapFlag", m[v + vehicle::COUNT_LAP_FLAG] as f64);
            set(&mut result.channels, "VehicleScoringInfoV01.mControl", m[v + vehicle::CONTROL] as i8 as f64);
        }
        let Some(t) = t else { return result };
        result.lap_valid = Some(m[t + telem::LAP_INVALIDATED] == 0);
        result.limit_steps = Some(m[t + telem::TRACK_LIMITS_STEPS] as f64);
        set(&mut result.channels, "TelemInfoV01.mID", i32_at(m, t + telem::ID) as f64);
        set(&mut result.channels, "TelemInfoV01.mTCSlip", m[t + telem::TC_SLIP] as f64);
        set(&mut result.channels, "TelemInfoV01.mTCCut", m[t + telem::TC_CUT] as f64);
        add_raw(&mut result.channels, "TelemInfoV01.mRegen", f32_at(m, t + telem::REGEN) as f64);
        add_raw(&mut result.channels, "TelemInfoV01.mSoC", f32_at(m, t + telem::SOC) as f64);
        add_raw(&mut result.channels, "TelemInfoV01.mVirtualEnergy", f32_at(m, t + telem::VIRTUAL_ENERGY) as f64);
        add_raw(&mut result.channels, "TelemInfoV01.mDeltaBest", f64_at(m, t + telem::DELTA_BEST));
        result.wheels = (0..4)
            .map(|w| {
                let offset = t + telem::WHEEL + w * wheel::SIZE;
                let radius_cm = m[offset + wheel::STATIC_UNDEFLECTED_RADIUS];
                let mut observed = WheelTrackTelemetry {
                    surface_type: Some(m[offset + wheel::SURFACE_TYPE] as i32),
                    surface_name: c_string_utf8_or_latin1(m, offset + wheel::TERRAIN_NAME, 16),
                    radius_m: (radius_cm > 0).then(|| radius_cm as f64 / 100.0),
                    // No wheel-world positions, contact/validity verdict or body dimensions in this SDK.
                    ..Default::default()
                };
                for (name, field) in WHEEL_RAW_DOUBLES {
                    add_raw(&mut observed.channels, name, f64_at(m, offset + field));
                }
                add_raw(&mut observed.channels, "mOptimalTemp", f32_at(m, offset + wheel::OPTIMAL_TEMP) as f64);
                set(&mut observed.channels, "mStaticUndeflectedRadius", radius_cm as f64);
                set(&mut observed.channels, "mFlat", m[offset + wheel::FLAT] as f64);
                set(&mut observed.channels, "mDetached", m[offset + wheel::DETACHED] as f64);
                observed
            })
            .collect();
        result
    }

    // --- states -------------------------------------------------------------

    #[allow(clippy::too_many_arguments)]
    fn map_game_state(
        &self,
        track_name: &str,
        num_vehicles: usize,
        in_realtime: bool,
        options_location: i32,
        game_phase: i32,
        has_telem: bool,
        finish_status: i32,
        replay: bool,
    ) -> GameState {
        if track_name.is_empty() || num_vehicles == 0 {
            return GameState::FrontEnd;
        }
        // Replay is an explicit native control mode, including standalone playback outside realtime driving. Do not
        // let the garage/results heuristics hide it when mInRealtime is false or the viewed car has already finished.
        if replay {
            return if game_phase == 9 { GameState::IngamePaused } else { GameState::IngameReplay };
        }
        if !in_realtime {
            // Race driven and back at the screen with the result: the session is over. Without this an LMU session
            // stayed open until the app was closed - the analysis afterwards then came hours later, or not at all.
            //   mGamePhase 8 = session over, mFinishStatus 1/2/3 = finished/DNF/DQ.
            if game_phase == 8 || finish_status > 0 {
                return GameState::FrontEnd;
            }

            // In the garage ("monitor") the session runs on: like AMS2 in the pit menu, otherwise PitCrew cuts every
            // run into a new session. The main menu is recognised by mOptionsLocation, but only when LMU demonstrably
            // fills that field - otherwise everything would be "main menu".
            return if self.options_location_seen && options_location == 0 {
                GameState::FrontEnd
            } else {
                GameState::IngameInMenuTimeTicking
            };
        }
        if game_phase == 9 {
            return GameState::IngamePaused;
        }
        if has_telem {
            GameState::IngamePlaying
        } else {
            GameState::IngameInMenuTimeTicking
        }
    }
}

fn finite(value: f64) -> Option<f64> {
    value.is_finite().then_some(value)
}

fn finite32(value: f64) -> f32 {
    if value.is_finite() {
        value as f32
    } else {
        0.0
    }
}

fn set(channels: &mut BTreeMap<String, f64>, name: &str, value: f64) {
    channels.insert(name.to_owned(), value);
}

fn add_raw(channels: &mut BTreeMap<String, f64>, name: &str, value: f64) {
    if value.is_finite() {
        set(channels, name, value);
    }
}

fn vehicle_offset(i: usize) -> usize {
    root::SCORING + scoring_block::VEHICLE_SCORING + i * vehicle::SIZE
}

// --- player: scoring --------------------------------------------------------

fn fill_from_scoring(m: &[u8], v: usize, d: &mut TelemetryData, game_phase: i32, si: usize) {
    let total_laps = (i16_at(m, v + vehicle::TOTAL_LAPS) as i32).max(0);
    let finish = m[v + vehicle::FINISH_STATUS] as i8 as i32;
    let sector = sector_from_scoring(m[v + vehicle::SECTOR] as i8);

    d.position = m[v + vehicle::PLACE] as i32;
    d.laps_completed = total_laps;
    d.current_lap = total_laps + 1;
    d.lap_distance = at_least_zero(f64_at(m, v + vehicle::LAP_DIST)) as f32;
    d.current_sector = sector;
    d.car_class = text(m, v + vehicle::VEHICLE_CLASS, 32);
    d.car_name = text(m, v + vehicle::VEHICLE_NAME, 64);
    if d.player_name.is_empty() {
        d.player_name = text(m, v + vehicle::DRIVER_NAME, 32);
    }
    d.race_state = map_race_state(finish, game_phase, d.session_state);
    d.pit_mode = map_pit_mode(m, v);

    let best = f64_at(m, v + vehicle::BEST_LAP_TIME);
    let last = f64_at(m, v + vehicle::LAST_LAP_TIME);
    d.best_lap_time = time(best);
    d.personal_best_lap_time = time(best);
    d.last_lap_time = time(last);
    d.current_lap_time = time(f64_at(m, v + vehicle::TIME_INTO_LAP));

    // rF2 counts sectors cumulatively (S2 = S1 + S2); AMS2 per sector.
    let (cur_s1, cur_s2) = (f64_at(m, v + vehicle::CUR_SECTOR1), f64_at(m, v + vehicle::CUR_SECTOR2));
    let (last_s1, last_s2) = (f64_at(m, v + vehicle::LAST_SECTOR1), f64_at(m, v + vehicle::LAST_SECTOR2));
    let (best_s1, best_s2) = (f64_at(m, v + vehicle::BEST_SECTOR1), f64_at(m, v + vehicle::BEST_SECTOR2));
    d.sector1_time = if cur_s1 > 0.0 { cur_s1 as f32 } else { time(last_s1) };
    d.sector2_time = if cur_s1 > 0.0 && cur_s2 > cur_s1 {
        (cur_s2 - cur_s1) as f32
    } else if last_s1 > 0.0 && last_s2 > last_s1 {
        (last_s2 - last_s1) as f32
    } else {
        -1.0
    };
    d.sector3_time = if last > 0.0 && last_s2 > 0.0 && last > last_s2 { (last - last_s2) as f32 } else { -1.0 };
    d.fastest_sector1 = time(best_s1);
    d.personal_fastest_sector1 = d.fastest_sector1;
    d.fastest_sector2 = if best_s1 > 0.0 && best_s2 > best_s1 { (best_s2 - best_s1) as f32 } else { -1.0 };
    d.personal_fastest_sector2 = d.fastest_sector2;
    d.fastest_sector3 = if best > 0.0 && best_s2 > 0.0 && best > best_s2 { (best - best_s2) as f32 } else { -1.0 };
    d.personal_fastest_sector3 = d.fastest_sector3;

    d.split_time_ahead = time(f64_at(m, v + vehicle::TIME_BEHIND_NEXT));

    // Flag: blue for this car, otherwise what holds on the track.
    //
    // mSectorFlag first took part as "local yellow flag". In a whole race at Spa the HUD was on yellow for 22,565 of
    // the 25,281 frames because of it: LMU evidently fills that field differently than the header suggests ("not sure
    // if sector 0 is first or last, so test").
    //
    // The values logged on 23 October 2026 (LmuFlags, a practice at Monza) settle it: 11 is green, 1 is a local
    // yellow, 2 and 3 only come once the session is over; index 0..2 is sector 1..3, the same as sector_from_scoring
    // makes of mSector (yellow at index 2 seconds after the player's own off in sector 3, in sector 3 while another
    // car was stopped there). So a local yellow in the sector the player is driving counts, while the session runs;
    // the old reading took 11 for yellow. Above blue: under yellow nobody passes, whoever is behind.
    let flag = m[v + vehicle::FLAG];
    let local_yellow =
        game_phase == 5 && (0..=2).contains(&sector) && m[si + scoring_info::SECTOR_FLAG + sector as usize] as i8 == 1;
    d.highest_flag = if finish == 1 {
        FlagColour::Chequered
    } else if game_phase == 6 || local_yellow {
        FlagColour::Yellow
    } else if flag == 6 {
        FlagColour::Blue
    } else if game_phase == 5 {
        FlagColour::Green
    } else {
        FlagColour::None
    };

    let vel = vec3(m, v + vehicle::LOCAL_VEL);
    d.speed = length(vel);
    d.world_position = vec3(m, v + vehicle::POS);
    d.local_velocity = vel;
    d.orientation = euler(m, v + vehicle::ORI);
}

// --- player: telemetry (more precise and updated more often) -----------------

fn fill_from_telemetry(m: &[u8], t: usize, d: &mut TelemetryData) {
    let elapsed = f64_at(m, t + telem::ELAPSED_TIME);
    let lap_start = f64_at(m, t + telem::LAP_START_ET);
    if elapsed >= lap_start && lap_start >= 0.0 {
        d.current_lap_time = (elapsed - lap_start) as f32;
    }

    let model = text(m, t + telem::VEHICLE_MODEL, 30);
    if !model.is_empty() {
        d.car_name = model;
    } else if d.car_name.is_empty() {
        d.car_name = text(m, t + telem::VEHICLE_NAME, 64);
    }

    let sector = i32_at(m, t + telem::CURRENT_SECTOR) & 0x7FFF_FFFF;
    if (0..=2).contains(&sector) {
        d.current_sector = sector;
    }
    d.lap_invalidated = m[t + telem::LAP_INVALIDATED] != 0;

    // Motion
    let local_vel = vec3(m, t + telem::LOCAL_VEL);
    let local_accel = vec3(m, t + telem::LOCAL_ACCEL);
    let rot = vec3(m, t + telem::LOCAL_ROT);
    d.local_velocity = local_vel;
    d.local_acceleration = local_accel;
    d.angular_velocity = [-rot[0], -rot[1], -rot[2]];
    d.world_position = vec3(m, t + telem::POS);
    d.world_velocity = to_world(m, t + telem::ORI, local_vel);
    d.world_acceleration = to_world(m, t + telem::ORI, local_accel);
    d.orientation = euler(m, t + telem::ORI);
    d.speed = length(local_vel);

    // Inputs
    d.throttle = f64_at(m, t + telem::UNFILTERED_THROTTLE) as f32;
    d.brake = f64_at(m, t + telem::UNFILTERED_BRAKE) as f32;
    d.steering = f64_at(m, t + telem::UNFILTERED_STEERING) as f32;
    d.clutch = f64_at(m, t + telem::UNFILTERED_CLUTCH) as f32;

    // Engine and car
    let rpm = f64_at(m, t + telem::ENGINE_RPM);
    d.rpm = rpm as f32;
    d.max_rpm = f64_at(m, t + telem::ENGINE_MAX_RPM) as f32;
    d.engine_speed = (rpm * PI / 30.0) as f32;
    d.engine_torque = f64_at(m, t + telem::ENGINE_TORQUE) as f32;
    d.gear = i32_at(m, t + telem::GEAR);
    d.num_gears = m[t + telem::MAX_GEARS] as i32;
    d.oil_temp = f64_at(m, t + telem::ENGINE_OIL_TEMP) as f32;
    d.water_temp = f64_at(m, t + telem::ENGINE_WATER_TEMP) as f32;
    d.turbo_boost_pressure = f64_at(m, t + telem::TURBO_BOOST_PRESSURE) as f32;
    d.brake_bias = f64_at(m, t + telem::REAR_BRAKE_BIAS) as f32;
    // Hybrid: a car without a motor gives state 0 and no charge
    let motor = m[t + telem::ELECTRIC_BOOST_MOTOR_STATE] as i32;
    d.electric_motor_state = if (1..=3).contains(&motor) { motor } else { 0 };
    let charge = f64_at(m, t + telem::BATTERY_CHARGE_FRACTION);
    d.battery_charge = if d.electric_motor_state != 0 && (0.0..=1.0).contains(&charge) { charge as f32 } else { -1.0 };
    // The step counts down: step 0 is the most migration, 2.5 (the same reading as TinyPedal's brake bias widget).
    let (migration, migration_max) = (m[t + telem::MIGRATION], m[t + telem::MIGRATION_MAX]);
    d.brake_migration = if migration_max > 0 && migration <= migration_max {
        (1.0 - migration as f32 / migration_max as f32) * 2.5
    } else {
        -1.0
    };
    let (motor_map, motor_map_max) = (m[t + telem::MOTOR_MAP], m[t + telem::MOTOR_MAP_MAX]);
    d.motor_map = if motor_map_max > 0 && motor_map <= motor_map_max { motor_map as i32 } else { -1 };
    d.abs_active = m[t + telem::ABS_ACTIVE] != 0;
    d.anti_lock_setting = m[t + telem::ABS] as i32;
    d.traction_control_setting = m[t + telem::TC] as i32;

    let mut flags = 0;
    if m[t + telem::HEADLIGHTS] != 0 {
        flags |= car_flags::HEADLIGHT;
    }
    if rpm > 50.0 {
        flags |= car_flags::ENGINE_ACTIVE;
    }
    if m[t + telem::OVERHEATING] != 0 {
        flags |= car_flags::ENGINE_WARNING;
    }
    if m[t + telem::SPEED_LIMITER_ACTIVE] != 0 {
        flags |= car_flags::SPEED_LIMITER;
    }
    if d.abs_active {
        flags |= car_flags::ABS;
    }
    if m[t + telem::TC_ACTIVE] != 0 {
        flags |= car_flags::TCS;
    }
    d.car_flags = flags;

    let capacity = f64_at(m, t + telem::FUEL_CAPACITY);
    let fuel = f64_at(m, t + telem::FUEL);
    d.fuel_capacity = capacity as f32;
    d.fuel_level = if capacity > 0.0 { (fuel / capacity).clamp(0.0, 1.0) as f32 } else { 0.0 };

    let gap_ahead = f32_at(m, t + telem::TIME_GAP_CAR_AHEAD);
    let gap_behind = f32_at(m, t + telem::TIME_GAP_CAR_BEHIND);
    if gap_ahead > 0.0 {
        d.split_time_ahead = gap_ahead;
    }
    d.split_time_behind = if gap_behind > 0.0 { gap_behind } else { -1.0 };

    if m[t + telem::REAR_FLAP_ACTIVATED] != 0 {
        d.drs_state |= drs_state::ACTIVE;
    }
    if m[t + telem::REAR_FLAP_LEGAL_STATUS] == 2 {
        d.drs_state |= drs_state::AVAILABLE_NOW;
    }

    let dents: i32 = (0..8).map(|i| m[t + telem::DENT_SEVERITY + i] as i32).sum();
    d.aero_damage = dents as f32 / 16.0;
    d.last_collision_magnitude = f64_at(m, t + telem::LAST_IMPACT_MAGNITUDE) as f32;
    d.last_collision_index = -1;

    let front_compound = text(m, t + telem::FRONT_TIRE_COMPOUND_NAME, 18);
    let rear_compound = text(m, t + telem::REAR_TIRE_COMPOUND_NAME, 18);
    d.tyre_compound = [front_compound.clone(), front_compound, rear_compound.clone(), rear_compound];

    // Grip per wheel (26 October 2026, for Carlo's camber and balance advice later), and the torque on the steering
    // shaft: what the force feedback is made of
    d.steering_shaft_torque = finite32(f64_at(m, t + telem::STEERING_SHAFT_TORQUE));
    let mut slip_angle = [0.0f32; 4];
    let mut load = [0.0f32; 4];
    let mut camber = [0.0f32; 4];

    // Wheels, in the order FL, FR, RL, RR - the same as AMS2.
    for w in 0..4 {
        let o = t + telem::WHEEL + w * wheel::SIZE;
        // Surface (mTemperature) and core (mTireInnerLayerTemperature), both per zone: left, centre, right.
        let surf_left = f64_at(m, o + wheel::TEMPERATURE);
        let surf_centre = f64_at(m, o + wheel::TEMPERATURE + 8);
        let surf_right = f64_at(m, o + wheel::TEMPERATURE + 16);
        let core_left = f64_at(m, o + wheel::TIRE_INNER_LAYER_TEMPERATURE);
        let core_centre = f64_at(m, o + wheel::TIRE_INNER_LAYER_TEMPERATURE + 8);
        let core_right = f64_at(m, o + wheel::TIRE_INNER_LAYER_TEMPERATURE + 16);

        // The HUD shows the core, not the surface: that is also the number LMU itself shows in the tyre screen.
        // Measured on Andre's race at Monza (session 36, 18-09-2026): the surface ran 10 to 20 degrees behind and
        // jumped within a lap from 54 to 90 and back to 61, while the core climbed calmly from 66 to 84. With the
        // surface LMU moreover always fell under Carlo's cold-tyre limit (70); with the core it sits neatly in the
        // window of 80 to 105.
        d.tyre_temp_left[w] = celsius(core_left);
        d.tyre_temp_center[w] = celsius(core_centre);
        d.tyre_temp_right[w] = celsius(core_right);
        d.tyre_temp[w] = celsius(core_centre);

        // The surface is not lost: that is the tread, which AMS2 gives in Kelvin too.
        d.tyre_tread_temp[w] = ((surf_left + surf_centre + surf_right) / 3.0) as f32;
        d.tyre_layer_temp[w] = ((core_left + core_centre + core_right) / 3.0) as f32;
        d.tyre_carcass_temp[w] = f64_at(m, o + wheel::TIRE_CARCASS_TEMPERATURE) as f32;

        d.tyre_wear[w] = (1.0 - f64_at(m, o + wheel::WEAR)).clamp(0.0, 1.0) as f32;
        d.tyre_pressure[w] = f64_at(m, o + wheel::PRESSURE) as f32;
        // The header says Celsius, but the game gives Kelvin: a cold car in the garage reported 293.15 at 20 degrees
        // outside temperature (session 18-09-2026).
        d.brake_temp[w] = celsius(f64_at(m, o + wheel::BRAKE_TEMP));
        d.suspension_travel[w] = f64_at(m, o + wheel::SUSPENSION_DEFLECTION) as f32;
        d.ride_height[w] = (f64_at(m, o + wheel::RIDE_HEIGHT) * 100.0) as f32;
        d.tyre_rps[w] = f64_at(m, o + wheel::ROTATION) as f32;

        // The slip angle from how the wheel moves over the ground at its contact patch (across against along;
        // rFactor's forward is negative, hence the size of the second); the load in newtons; the camber from radians.
        let lateral = f64_at(m, o + wheel::LATERAL_GROUND_VEL);
        let along = f64_at(m, o + wheel::LONGITUDINAL_GROUND_VEL).abs();
        slip_angle[w] = if along > 1.0 && lateral.is_finite() { (lateral.atan2(along) * 180.0 / PI) as f32 } else { 0.0 };
        load[w] = finite32(f64_at(m, o + wheel::TIRE_LOAD));
        camber[w] = finite32(f64_at(m, o + wheel::CAMBER) * 180.0 / PI);

        let mut flags = 0;
        if m[o + wheel::DETACHED] == 0 {
            flags |= tyre_flags::ATTACHED;
        }
        if m[o + wheel::FLAT] == 0 {
            flags |= tyre_flags::INFLATED;
        }
        if f64_at(m, o + wheel::TIRE_LOAD) > 0.0 {
            flags |= tyre_flags::IS_ON_GROUND;
        }
        d.tyre_flags[w] = flags;
        d.terrain[w] = terrain(m[o + wheel::SURFACE_TYPE]);
    }
    d.tyre_slip_angle = Some(slip_angle);
    d.tyre_load = Some(load);
    d.tyre_camber = Some(camber);
}

/// LMU's surface under a wheel (0 dry, 1 wet, 2 grass, 3 dirt, 4 gravel, 5 rumble strip, 6 special) as the surface
/// codes TrackSurface knows (AMS2's): without it an off was never seen in Le Mans Ultimate, only a spin ("I had
/// multiple off-tracks, but nobody is saying anything about it", 23 October 2026).
fn terrain(surface: u8) -> u32 {
    match surface {
        2 => 7,  // grass
        3 => 17, // dirt
        4 => 8,  // gravel
        5 => 10, // rumble strip
        _ => 0,  // road, wet or dry, and "special"
    }
}

// --- participants -----------------------------------------------------------

/// Where a car is now. The scoring block comes about five times a second; the player's own position comes from
/// telemetry, every frame. At 60 m/s a car beside you was up to 12 m behind where it really was, jumping forward with
/// each block: it slid out of the overlap and back ("Carlo is late", "the glow pulses", "it did not show the car next
/// to me": the owner after LMU Monza, 6 November 2026, the jumps of Docs/SPOTTER.md since 23 October). So its
/// telemetry slot when it has a fresh one, else the scoring position carried forward at its own speed to the player's
/// moment.
fn fresh_position(m: &[u8], v: usize, slot: Option<usize>, now: f64, scoring_et: f64) -> [f32; 3] {
    if let Some(t) = slot {
        return vec3(m, t + telem::POS);
    }
    let mut position = vec3(m, v + vehicle::POS);
    let age = now - scoring_et;
    if !(age > 0.0 && age <= MAX_SCORING_AGE) {
        return position;
    }
    let velocity = to_world(m, v + vehicle::ORI, vec3(m, v + vehicle::LOCAL_VEL));
    for i in 0..3 {
        position[i] += (velocity[i] as f64 * age) as f32;
    }
    position
}

/// The telemetry slots of this moment, by the id of their car.
fn fresh_telemetry_slots(m: &[u8], now: f64) -> HashMap<i32, usize> {
    let mut slots = HashMap::new();
    if now.is_nan() {
        return slots;
    }
    for i in 0..l::MAX_VEHICLES {
        let t = root::TELEMETRY + telemetry_block::TELEM_INFO + i * telem::SIZE;
        let elapsed = f64_at(m, t + telem::ELAPSED_TIME);
        if elapsed > 0.0 && (now - elapsed).abs() <= FRESH_TELEMETRY_SECONDS {
            slots.insert(i32_at(m, t + telem::ID), t);
        }
    }
    slots
}

/// The field, and the fastest lap in it (-1 when nobody set one).
fn read_participants(m: &[u8], count: usize, now: f64, scoring_et: f64) -> (Vec<ParticipantData>, f32) {
    let mut world_best = -1.0f32;
    let slots = fresh_telemetry_slots(m, now);
    let mut result = Vec::with_capacity(count);
    for i in 0..count {
        let v = vehicle_offset(i);
        let laps = (i16_at(m, v + vehicle::TOTAL_LAPS) as i32).max(0);
        let best = f64_at(m, v + vehicle::BEST_LAP_TIME);
        let (best_s1, best_s2) = (f64_at(m, v + vehicle::BEST_SECTOR1), f64_at(m, v + vehicle::BEST_SECTOR2));
        let (cur_s1, cur_s2) = (f64_at(m, v + vehicle::CUR_SECTOR1), f64_at(m, v + vehicle::CUR_SECTOR2));
        let (last, last_s2) = (f64_at(m, v + vehicle::LAST_LAP_TIME), f64_at(m, v + vehicle::LAST_SECTOR2));
        if best > 0.0 && (world_best < 0.0 || best < world_best as f64) {
            world_best = best as f32;
        }
        let id = i32_at(m, v + vehicle::ID);

        result.push(ParticipantData {
            is_active: true,
            vehicle_id: if id >= 0 { format!("LMU:{id}") } else { String::new() },
            name: text(m, v + vehicle::DRIVER_NAME, 32),
            car_name: text(m, v + vehicle::VEHICLE_NAME, 64),
            car_class: text(m, v + vehicle::VEHICLE_CLASS, 32),
            world_position: fresh_position(m, v, slots.get(&id).copied(), now, scoring_et),
            current_lap_distance: at_least_zero(f64_at(m, v + vehicle::LAP_DIST)) as f32,
            race_position: m[v + vehicle::PLACE] as i32,
            laps_completed: laps,
            current_lap: laps + 1,
            current_sector: sector_from_scoring(m[v + vehicle::SECTOR] as i8),
            speed: length(vec3(m, v + vehicle::LOCAL_VEL)),
            orientation: euler(m, v + vehicle::ORI),
            race_state: map_race_state(m[v + vehicle::FINISH_STATUS] as i8 as i32, 5, SessionState::Race),
            pit_mode: map_pit_mode(m, v),
            fastest_lap_time: time(best),
            last_lap_time: time(last),
            current_sector1_time: time(cur_s1),
            current_sector2_time: if cur_s1 > 0.0 && cur_s2 > cur_s1 { (cur_s2 - cur_s1) as f32 } else { -1.0 },
            current_sector3_time: if last > 0.0 && last_s2 > 0.0 && last > last_s2 { (last - last_s2) as f32 } else { -1.0 },
            highest_flag: if m[v + vehicle::FLAG] == 6 { FlagColour::Blue as u32 } else { 0 },
            lap_invalidated: m[v + vehicle::COUNT_LAP_FLAG] != 2,
            fastest_sector1_time: time(best_s1),
            fastest_sector2_time: if best_s1 > 0.0 && best_s2 > best_s1 { (best_s2 - best_s1) as f32 } else { -1.0 },
            fastest_sector3_time: if best > 0.0 && best_s2 > 0.0 && best > best_s2 { (best - best_s2) as f32 } else { -1.0 },
            ..Default::default()
        });
    }
    (result, world_best)
}

// --- states -----------------------------------------------------------------

fn map_session(session: i32, game_phase: i32) -> SessionState {
    match session {
        0 => SessionState::Test,
        1..=4 => SessionState::Practice,
        5..=8 => SessionState::Qualify,
        9 => SessionState::Practice, // warm-up
        10..=13 => {
            if game_phase == 3 {
                SessionState::FormationLap
            } else {
                SessionState::Race
            }
        }
        _ => SessionState::Invalid,
    }
}

fn map_race_state(finish_status: i32, game_phase: i32, session: SessionState) -> RaceState {
    match finish_status {
        1 => RaceState::Finished,
        2 => RaceState::DNF,
        3 => RaceState::Disqualified,
        _ => {
            if matches!(session, SessionState::Race | SessionState::FormationLap) && game_phase < 5 {
                RaceState::NotStarted
            } else {
                RaceState::Racing
            }
        }
    }
}

fn map_pit_mode(m: &[u8], v: usize) -> PitMode {
    if m[v + vehicle::IN_GARAGE_STALL] != 0 {
        return PitMode::InGarage;
    }
    match m[v + vehicle::PIT_STATE] {
        2 => PitMode::DrivingIntoPits,
        3 => PitMode::InPit,
        4 => PitMode::DrivingOutOfPits,
        _ => {
            if m[v + vehicle::IN_PITS] != 0 {
                PitMode::DrivingIntoPits
            } else {
                PitMode::None
            }
        }
    }
}

fn map_yellow(state: i8) -> YellowFlagState {
    match state {
        0 => YellowFlagState::NoFlag,
        1 => YellowFlagState::Pending,
        2 => YellowFlagState::PitsClosed,
        3 => YellowFlagState::PitLeadLap,
        4 => YellowFlagState::PitsOpen,
        5 => YellowFlagState::LastLap,
        6 => YellowFlagState::Resume,
        7 => YellowFlagState::RaceHalt,
        _ => YellowFlagState::Invalid,
    }
}

/// rF2 gives an absurdly high number of laps for timed races.
fn map_max_laps(max_laps: i32) -> u32 {
    if max_laps > 0 && max_laps < 10000 {
        max_laps as u32
    } else {
        0
    }
}

/// rF2: 0 = sector 3, 1 = sector 1, 2 = sector 2. AMS2: 0, 1, 2 in order.
fn sector_from_scoring(sector: i8) -> i32 {
    match sector {
        1 => 0,
        2 => 1,
        0 => 2,
        _ => -1,
    }
}

// --- reading ----------------------------------------------------------------

/// The C# `Math.Max(0, value)`: a NaN stays a NaN.
fn at_least_zero(value: f64) -> f64 {
    if value.is_nan() {
        value
    } else {
        value.max(0.0)
    }
}

fn time(seconds: f64) -> f32 {
    if seconds > 0.0 {
        seconds as f32
    } else {
        -1.0
    }
}

fn celsius(kelvin: f64) -> f32 {
    if kelvin > 0.0 {
        (kelvin - KELVIN_OFFSET) as f32
    } else {
        0.0
    }
}

fn length(v: [f32; 3]) -> f32 {
    (v[0] * v[0] + v[1] * v[1] + v[2] * v[2]).sqrt()
}

fn vec3(s: &[u8], o: usize) -> [f32; 3] {
    [f64_at(s, o) as f32, f64_at(s, o + 8) as f32, f64_at(s, o + 16) as f32]
}

/// Matrix row r, column c of mOri (three TelemVect3's of three doubles each).
fn ori(s: &[u8], o: usize, r: usize, c: usize) -> f64 {
    f64_at(s, o + r * 24 + c * 8)
}

fn to_world(s: &[u8], o: usize, local: [f32; 3]) -> [f32; 3] {
    std::array::from_fn(|r| {
        (ori(s, o, r, 0) * local[0] as f64 + ori(s, o, r, 1) * local[1] as f64 + ori(s, o, r, 2) * local[2] as f64) as f32
    })
}

/// Pitch, yaw, roll from the orientation matrix. An approximation: PitCrew uses the angles only for storage and
/// display, not for coaching.
fn euler(s: &[u8], o: usize) -> [f32; 3] {
    // The rows turn local vectors into world X/Y/Z; column 2 is local +z (backwards).
    let (fx, fy, fz) = (-ori(s, o, 0, 2), -ori(s, o, 1, 2), -ori(s, o, 2, 2));
    let pitch = fy.clamp(-1.0, 1.0).asin();
    let yaw = fx.atan2(fz);
    let roll = ori(s, o, 1, 0).atan2(ori(s, o, 1, 1));
    [pitch as f32, yaw as f32, roll as f32]
}

/// A C string from a char array, trimmed. LMU writes UTF-8; older rF2 content (mods, names) can be Windows-1252.
/// Strict UTF-8 first, otherwise Latin-1.
fn text(s: &[u8], o: usize, max: usize) -> String {
    c_string_utf8_or_latin1(s, o, max).trim().to_owned()
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;

    /// Writes values into a copy of the map, as the C# test's `MemoryMarshal.Write`.
    pub(crate) trait Put {
        fn put(&self, bytes: &mut [u8], offset: usize);
    }
    macro_rules! put_number {
        ($($t:ty),*) => {$(
            impl Put for $t {
                fn put(&self, bytes: &mut [u8], offset: usize) {
                    let raw = self.to_le_bytes();
                    bytes[offset..offset + raw.len()].copy_from_slice(&raw);
                }
            }
        )*};
    }
    put_number!(i16, u16, i32, u32, f32, f64);
    impl Put for &str {
        fn put(&self, bytes: &mut [u8], offset: usize) {
            bytes[offset..offset + self.len()].copy_from_slice(self.as_bytes());
        }
    }
    pub(crate) fn put(bytes: &mut [u8], offset: usize, value: impl Put) {
        value.put(bytes, offset);
    }

    const SI: usize = root::SCORING + scoring_block::SCORING_INFO;
    const TB: usize = root::TELEMETRY;
    /// The first scored car (id 7) and the second (id 42, the player), and the player's telemetry slot (index 2).
    const CAR: usize = root::SCORING + scoring_block::VEHICLE_SCORING;
    const V: usize = CAR + vehicle::SIZE;
    const T: usize = TB + telemetry_block::TELEM_INFO + 2 * telem::SIZE;

    /// The frame of the C# checks (tools/lmu-layout/test/LmuReaderTest/ParserChecks.cs): two cars, the player second.
    pub(crate) fn frame() -> Vec<u8> {
        let mut b = vec![0u8; l::MAP_SIZE];
        put(&mut b, SI + scoring_info::TRACK_NAME, "Test track");
        put(&mut b, SI + scoring_info::NUM_VEHICLES, 2i32);
        put(&mut b, SI + scoring_info::CURRENT_ET, 100f64);
        put(&mut b, SI + scoring_info::SESSION, 1i32);
        b[SI + scoring_info::TRACK_LIMITS_STEPS_PER_PENALTY] = 40;
        b[SI + scoring_info::TRACK_LIMITS_STEPS_PER_POINT] = 10;
        put(&mut b, CAR + vehicle::ID, 7i32);
        put(&mut b, V + vehicle::ID, 42i32);
        b[V + vehicle::IS_PLAYER] = 1;
        put(&mut b, V + vehicle::PATH_LATERAL, -2.5f64);
        put(&mut b, V + vehicle::TRACK_EDGE, -6.75f64);
        put(&mut b, V + vehicle::NUM_PENALTIES, 3i16);
        b[TB + telemetry_block::ACTIVE_VEHICLES] = 3;
        b[TB + telemetry_block::PLAYER_HAS_VEHICLE] = 1;
        b[TB + telemetry_block::PLAYER_VEHICLE_IDX] = 2;
        put(&mut b, T + telem::ID, 42i32);
        put(&mut b, T + telem::ELAPSED_TIME, 100f64);
        b[T + telem::LAP_INVALIDATED] = 1;
        b[T + telem::TRACK_LIMITS_STEPS] = 17;
        put(&mut b, T + telem::REGEN, 23.5f32);
        for w in 0..4 {
            let o = T + telem::WHEEL + w * wheel::SIZE;
            b[o + wheel::SURFACE_TYPE] = 4;
            b[o + wheel::STATIC_UNDEFLECTED_RADIUS] = 34;
            put(&mut b, o + wheel::TERRAIN_NAME, "GRVL");
            put(&mut b, o + wheel::LATERAL_FORCE, 12.75f64);
        }
        b
    }

    fn parse(bytes: &[u8]) -> TelemetryData {
        LmuFrameParser::new().parse(bytes, 0.0).unwrap()
    }

    fn rejected(bytes: &[u8]) -> bool {
        LmuFrameParser::new().parse(bytes, 0.0).is_err()
    }

    /// The identity matrix in mOri at `o`: local is world.
    fn identity(b: &mut [u8], o: usize) {
        for r in 0..3 {
            put(b, o + (r * 3 + r) * 8, 1f64);
        }
    }

    fn close(a: f32, b: f32) -> bool {
        (a - b).abs() < 1e-4
    }

    #[test]
    fn the_layout_fits_the_map() {
        // The three blocks of SharedMemoryObjectOut, in order and inside the map.
        assert_eq!(l::MAP_SIZE, 324824);
        assert_eq!(l::MAX_VEHICLES, 104);
        assert!(root::GENERIC + root::GENERIC_SIZE <= root::SCORING);
        assert!(scoring_block::SCORING_INFO + scoring_info::SIZE <= scoring_block::VEHICLE_SCORING);
        assert!(vehicle_offset(l::MAX_VEHICLES) <= root::TELEMETRY);
        // The telemetry array ends at the map's end, but for the padding to a multiple of 8.
        let telemetry_end = TB + telemetry_block::TELEM_INFO + l::MAX_VEHICLES * telem::SIZE;
        assert_eq!(telemetry_end, 324820);
        assert_eq!(telemetry_end.next_multiple_of(8), l::MAP_SIZE);
        // Four wheels close a telemetry record: TelemWheelV01[4] is its last member.
        assert_eq!(telem::WHEEL + 4 * wheel::SIZE, telem::SIZE);
        assert_eq!((scoring_info::SIZE, vehicle::SIZE, telem::SIZE, wheel::SIZE), (548, 584, 1888, 260));
        // A few of the generated numbers, against a slip of the hand in carrying them over.
        assert_eq!((root::SCORING, root::TELEMETRY, scoring_block::VEHICLE_SCORING), (1632, 128464, 560));
        assert_eq!((vehicle::IS_PLAYER, vehicle::PLACE, vehicle::ORI, vehicle::IN_GARAGE_STALL), (196, 199, 336, 507));
        assert_eq!((telem::ELAPSED_TIME, telem::ENGINE_RPM, telem::FUEL, telem::VEHICLE_MODEL, telem::WHEEL), (12, 356, 524, 796, 848));
        assert_eq!((wheel::TEMPERATURE, wheel::WEAR, wheel::TIRE_INNER_LAYER_TEMPERATURE, wheel::OPTIMAL_TEMP), (128, 152, 212, 236));
        // Every field the parser reads lies inside its record.
        for (_, field) in WHEEL_RAW_DOUBLES {
            assert!(field + 8 <= wheel::SIZE);
        }
        assert!(wheel::TIRE_INNER_LAYER_TEMPERATURE + 24 <= wheel::SIZE && wheel::OPTIMAL_TEMP + 4 <= wheel::SIZE);
        assert!(vehicle::ORI + 72 <= vehicle::SIZE && vehicle::IN_GARAGE_STALL < vehicle::SIZE);
        assert!(telem::ORI + 72 <= telem::LOCAL_ROT && telem::VEHICLE_MODEL + 30 <= telem::WHEEL);
        assert!(scoring_info::SERVER_NAME + 32 <= scoring_info::SIZE);
    }

    // The checks of tools/lmu-layout/test/LmuReaderTest/ParserChecks.cs, one for one.

    #[test]
    fn track_limit_observations_come_from_the_matching_player() {
        let data = LmuFrameParser::new().parse(&frame(), 1_700_000_000.5).unwrap();
        let limits = data.track_limits.as_ref().unwrap();
        // LMU nullable raw path/edge/penalty/steps from matching player
        assert_eq!((limits.lap_valid, limits.limit_steps), (Some(false), Some(17.0)));
        assert_eq!((limits.steps_per_penalty, limits.steps_per_point), (Some(40), Some(10)));
        assert_eq!((limits.path_lateral_m, limits.track_edge_m, limits.num_penalties), (Some(-2.5), Some(-6.75), Some(3)));
        // LMU source clock retained without invented native sequence
        assert_eq!((limits.source_time_seconds, limits.source_sequence, limits.wheels.len()), (Some(100.0), None, 4));
        assert_eq!((limits.source.as_str(), limits.source_version.as_str(), limits.track_id.as_str()), ("LMU_Data SDK", "0", "Test track"));
        assert_eq!(limits.observed_at_utc, 1_700_000_000.5);
        // LMU wheel material distinct from unknown legality/contact geometry
        let wheel = &limits.wheels[3];
        assert_eq!((wheel.surface_type, wheel.surface_name.as_str(), wheel.radius_m), (Some(4), "GRVL", Some(0.34)));
        assert!(wheel.surface_valid.is_none() && wheel.contact_point.is_none() && wheel.position.is_none());
        assert!(wheel.width_m.is_none() && wheel.in_contact.is_none());
        // LMU native double/float widths
        assert_eq!(limits.wheels[0].channels["mLateralForce"], 12.75);
        assert_eq!(limits.channels["TelemInfoV01.mRegen"], 23.5);
        assert_eq!(limits.channels["VehicleScoringInfoV01.mID"], 42.0);
        assert_eq!(limits.channels["SharedMemoryTelemetryData.activeVehicles"], 3.0);
        assert_eq!(limits.wheels[0].channels["mStaticUndeflectedRadius"], 34.0);
    }

    #[test]
    fn frames_that_disagree_with_themselves_are_rejected() {
        let mut invalid = frame();
        put(&mut invalid, SI + scoring_info::NUM_VEHICLES, 105i32);
        assert!(rejected(&invalid), "LMU rejects excessive scoring count");
        put(&mut invalid, SI + scoring_info::NUM_VEHICLES, -1i32);
        assert!(rejected(&invalid), "LMU rejects negative scoring count");

        let mut invalid = frame();
        invalid[TB + telemetry_block::ACTIVE_VEHICLES] = 255;
        assert!(rejected(&invalid), "LMU rejects excessive telemetry count");

        let mut invalid = frame();
        invalid[TB + telemetry_block::PLAYER_VEHICLE_IDX] = 255;
        assert!(rejected(&invalid), "LMU rejects active invalid player array index");

        assert!(rejected(&vec![0; l::MAP_SIZE - 1]), "LMU rejects short map before offset reads");

        let mut invalid = frame();
        put(&mut invalid, V + vehicle::ID, 99i32);
        assert!(rejected(&invalid), "LMU rejects scoring/telemetry player mismatch");

        let mut invalid = frame();
        invalid[CAR + vehicle::IS_PLAYER] = 1;
        assert!(rejected(&invalid), "LMU rejects ambiguous multiple scoring players");

        let mut invalid = frame();
        put(&mut invalid, CAR + vehicle::ID, 42i32);
        assert!(rejected(&invalid), "LMU rejects duplicate player vehicle ids");
    }

    #[test]
    fn the_player_is_matched_by_id_and_slots_are_read_inside_the_map() {
        let mut parser = LmuFrameParser::new();
        let mut bytes = frame();
        bytes[V + vehicle::IS_PLAYER] = 0;
        // LMU can match native ID without mIsPlayer fallback mix
        assert_eq!(parser.parse(&bytes, 0.0).unwrap().track_limits.unwrap().num_penalties, Some(3));

        let mut bytes = frame();
        bytes[TB + telemetry_block::PLAYER_VEHICLE_IDX] = 103;
        bytes[TB + telemetry_block::ACTIVE_VEHICLES] = 1;
        let last = TB + telemetry_block::TELEM_INFO + 103 * telem::SIZE;
        put(&mut bytes, last + telem::ID, 42i32);
        put(&mut bytes, last + telem::ELAPSED_TIME, 100f64);
        put(&mut bytes, last + telem::WHEEL + 3 * wheel::SIZE + wheel::OPTIMAL_TEMP, 81.5f32);
        // LMU final array slot/final wheel uses native float width within verified map bounds
        assert_eq!(parser.parse(&bytes, 0.0).unwrap().track_limits.unwrap().wheels[3].channels["mOptimalTemp"], 81.5);

        let mut bytes = frame();
        bytes[TB + telemetry_block::PLAYER_HAS_VEHICLE] = 0;
        bytes[TB + telemetry_block::PLAYER_VEHICLE_IDX] = 255;
        let limits = parser.parse(&bytes, 0.0).unwrap().track_limits.unwrap();
        // LMU inactive sentinel index does not read stale telemetry; scoring edge retained
        assert!(limits.lap_valid.is_none() && limits.limit_steps.is_none() && limits.wheels.is_empty());
        assert_eq!(limits.path_lateral_m, Some(-2.5));

        let mut bytes = frame();
        put(&mut bytes, V + vehicle::PATH_LATERAL, f64::NAN);
        put(&mut bytes, V + vehicle::TRACK_EDGE, f64::INFINITY);
        put(&mut bytes, T + telem::REGEN, f32::NAN);
        put(&mut bytes, T + telem::WHEEL + wheel::LATERAL_FORCE, f64::NEG_INFINITY);
        bytes[SI + scoring_info::TRACK_LIMITS_STEPS_PER_PENALTY] = 0;
        bytes[SI + scoring_info::TRACK_LIMITS_STEPS_PER_POINT] = 0;
        bytes[T + telem::WHEEL + wheel::STATIC_UNDEFLECTED_RADIUS] = 0;
        let limits = parser.parse(&bytes, 0.0).unwrap().track_limits.unwrap();
        // LMU nonfinite edges and zero undefined scales stay unknown
        assert!(limits.path_lateral_m.is_none() && limits.track_edge_m.is_none());
        assert!(limits.steps_per_penalty.is_none() && limits.steps_per_point.is_none());
        // LMU nonfinite channels omitted, zero unknown radius not fabricated
        assert!(!limits.channels.contains_key("TelemInfoV01.mRegen"));
        assert!(!limits.wheels[0].channels.contains_key("mLateralForce"));
        assert!(limits.wheels[0].radius_m.is_none());
        // LMU parser accepts valid frame after malformed input tests
        assert_eq!(parser.parse(&frame(), 0.0).unwrap().track_limits.unwrap().path_lateral_m, Some(-2.5));
    }

    #[test]
    fn a_scored_car_is_where_it_is_now() {
        // 6 November 2026: the field comes at 5 Hz, the player every frame; a car must be where it is now, not where
        // it was
        let position_of_7 = |bytes: &[u8]| parse(bytes).participants.iter().find(|p| p.vehicle_id == "LMU:7").unwrap().world_position;
        let mut field = frame();
        put(&mut field, CAR + vehicle::POS, 10f64);
        put(&mut field, CAR + vehicle::LOCAL_VEL, 50f64);
        identity(&mut field, CAR + vehicle::ORI);
        put(&mut field, T + telem::ELAPSED_TIME, 100.2f64);
        // LMU carries a scored car forward to the player's moment
        assert!((position_of_7(&field)[0] - 20.0).abs() < 0.01);
        put(&mut field, T + telem::ELAPSED_TIME, 102f64);
        // LMU does not carry a stale scoring block far
        assert_eq!(position_of_7(&field)[0], 10.0);
        put(&mut field, T + telem::ELAPSED_TIME, 100.2f64);
        let slot = TB + telemetry_block::TELEM_INFO;
        put(&mut field, slot + telem::ID, 7i32);
        put(&mut field, slot + telem::ELAPSED_TIME, 100.19f64);
        put(&mut field, slot + telem::POS, 123f64);
        // LMU prefers a car's fresh telemetry slot
        assert_eq!(position_of_7(&field)[0], 123.0);
        put(&mut field, slot + telem::ELAPSED_TIME, 90f64);
        // LMU ignores an old telemetry slot
        assert!((position_of_7(&field)[0] - 20.0).abs() < 0.01);
    }

    // Beyond the C# checks: the conversions the comments describe.

    #[test]
    fn scoring_fills_the_session_the_player_and_the_field() {
        let mut b = frame();
        put(&mut b, root::GENERIC + generic::GAME_VERSION, 1203i32);
        put(&mut b, root::GENERIC + generic::FFB_TORQUE, -2.25f32);
        put(&mut b, SI + scoring_info::SESSION, 10i32);
        b[SI + scoring_info::GAME_PHASE] = 5;
        b[SI + scoring_info::IN_REALTIME] = 1;
        b[SI + scoring_info::YELLOW_FLAG_STATE] = 0;
        put(&mut b, SI + scoring_info::END_ET, 3600f64);
        put(&mut b, SI + scoring_info::MAX_LAPS, i32::MAX);
        put(&mut b, SI + scoring_info::LAP_DIST, 5793.5f64);
        put(&mut b, SI + scoring_info::PLAYER_NAME, "  Andre  ");
        put(&mut b, SI + scoring_info::SESSION_TIME_REMAINING, 1234.5f32);
        put(&mut b, SI + scoring_info::AMBIENT_TEMP, 21f64);
        put(&mut b, SI + scoring_info::TRACK_TEMP, 30.5f64);
        put(&mut b, SI + scoring_info::RAINING, 0.25f64);
        put(&mut b, SI + scoring_info::DARK_CLOUD, 0.75f64);
        put(&mut b, SI + scoring_info::WIND, 3f64);
        put(&mut b, SI + scoring_info::WIND + 16, -4f64);

        // The player: three laps done, rF2 sector 2 (AMS2's 1), cumulative sector times.
        put(&mut b, V + vehicle::TOTAL_LAPS, 3i16);
        b[V + vehicle::SECTOR] = 2;
        b[V + vehicle::PLACE] = 4;
        put(&mut b, V + vehicle::LAP_DIST, 1500.25f64);
        put(&mut b, V + vehicle::VEHICLE_CLASS, "Hyper");
        put(&mut b, V + vehicle::VEHICLE_NAME, "Toyota GR010 #8");
        put(&mut b, V + vehicle::DRIVER_NAME, "Andre de Jong");
        put(&mut b, V + vehicle::BEST_LAP_TIME, 95.5f64);
        put(&mut b, V + vehicle::LAST_LAP_TIME, 96.75f64);
        put(&mut b, V + vehicle::TIME_INTO_LAP, 40f64);
        put(&mut b, V + vehicle::CUR_SECTOR1, 31f64);
        put(&mut b, V + vehicle::CUR_SECTOR2, 0f64);
        put(&mut b, V + vehicle::LAST_SECTOR1, 30.5f64);
        put(&mut b, V + vehicle::LAST_SECTOR2, 64.25f64);
        put(&mut b, V + vehicle::BEST_SECTOR1, 30f64);
        put(&mut b, V + vehicle::BEST_SECTOR2, 63.5f64);
        put(&mut b, V + vehicle::TIME_BEHIND_NEXT, 1.75f64);
        b[V + vehicle::FLAG] = 6;
        b[V + vehicle::COUNT_LAP_FLAG] = 2;

        // The other car: finished, in its garage stall, faster.
        put(&mut b, CAR + vehicle::DRIVER_NAME, "Jos");
        b[CAR + vehicle::DRIVER_NAME + 3] = 0xE9; // a Latin-1 e-acute: not UTF-8
        b[CAR + vehicle::FINISH_STATUS] = 1;
        b[CAR + vehicle::IN_GARAGE_STALL] = 1;
        b[CAR + vehicle::PLACE] = 1;
        put(&mut b, CAR + vehicle::BEST_LAP_TIME, 94.25f64);
        put(&mut b, CAR + vehicle::LOCAL_VEL + 16, -50f64);
        identity(&mut b, CAR + vehicle::ORI);

        let d = parse(&b);
        assert_eq!((d.version, d.sequence_number), (1203, 1));
        assert_eq!(d.steering_force_raw, -2.25);
        assert!(d.steering_force_output.is_nan());
        assert_eq!((d.track_name.as_str(), d.translated_track_name.as_str()), ("Test track", "Test track"));
        assert_eq!((d.track_length, d.num_participants, d.num_sectors), (5793.5, 2, 3));
        assert_eq!(d.player_name, "Andre");
        assert_eq!((d.session_state, d.game_state, d.race_state), (SessionState::Race, GameState::IngamePlaying, RaceState::Racing));
        assert_eq!((d.session_time_remaining, d.session_duration, d.laps_in_event), (1234.5, 3600.0, 0));
        assert_eq!(d.yellow_flag_state, YellowFlagState::NoFlag);
        assert_eq!((d.ambient_temp, d.track_temp, d.rain_density, d.cloud_brightness), (21.0, 30.5, 0.25, 0.25));
        assert_eq!((d.wind_speed, d.wind_direction_x, d.wind_direction_y), (5.0, 0.6, -0.8));
        assert_eq!(d.online_lobby_id, None);

        // The sector is the telemetry slot's (zero-based, 0 here); the scoring one (rF2's 2 = AMS2's 1) is in the field.
        assert_eq!((d.position, d.laps_completed, d.current_lap, d.current_sector), (4, 3, 4, 0));
        assert_eq!(d.lap_distance, 1500.25);
        assert_eq!((d.car_class.as_str(), d.car_name.as_str()), ("Hyper", "Toyota GR010 #8"));
        assert_eq!((d.best_lap_time, d.personal_best_lap_time, d.last_lap_time), (95.5, 95.5, 96.75));
        // Sector 1 of this lap is set; sector 2 is not yet, so the last lap's (64.25 - 30.5); sector 3 the last lap's.
        assert_eq!((d.sector1_time, d.sector2_time, d.sector3_time), (31.0, 33.75, 32.5));
        assert_eq!((d.fastest_sector1, d.fastest_sector2, d.fastest_sector3), (30.0, 33.5, 32.0));
        assert_eq!((d.personal_fastest_sector1, d.personal_fastest_sector2, d.personal_fastest_sector3), (30.0, 33.5, 32.0));
        assert_eq!(d.split_time_ahead, 1.75);
        // Blue for this car, under green.
        assert_eq!(d.highest_flag, FlagColour::Blue);
        assert_eq!(d.world_best_lap_time, 94.25);
        // The telemetry slot's lap clock (elapsed 100 - lap start 0) replaces the scoring one.
        assert_eq!(d.current_lap_time, 100.0);

        let replay = d.replay.as_ref().unwrap();
        assert_eq!((replay.active, replay.field_available, replay.weather_available), (Some(false), true, true));
        assert!(replay.vehicle_telemetry_available && replay.inputs_available && replay.wheel_telemetry_available);
        assert!(!replay.race_clock_available);

        assert_eq!(d.participants.len(), 2);
        let other = &d.participants[0];
        assert_eq!((other.vehicle_id.as_str(), other.name.as_str()), ("LMU:7", "Jos\u{e9}"));
        assert!(other.is_active);
        assert_eq!((other.race_state, other.pit_mode, other.race_position), (RaceState::Finished, PitMode::InGarage, 1));
        assert_eq!((other.speed, other.fastest_lap_time, other.last_lap_time), (50.0, 94.25, -1.0));
        assert_eq!((other.current_sector, other.current_lap, other.highest_flag), (2, 1, 0));
        // mCountLapFlag 2 counts lap and time; anything else is a lap that does not count.
        assert!(other.lap_invalidated);
        // The identity matrix: forward (local -z) is world -z, half a turn of yaw; no pitch, no roll.
        assert_eq!((other.orientation[0], other.orientation[2]), (0.0, 0.0));
        assert!(close(other.orientation[1].abs(), std::f32::consts::PI));
        let me = &d.participants[1];
        assert_eq!(me.current_sector, 1);
        assert_eq!((me.vehicle_id.as_str(), me.name.as_str(), me.highest_flag), ("LMU:42", "Andre de Jong", FlagColour::Blue as u32));
        assert!(!me.lap_invalidated);
        assert_eq!((me.current_sector1_time, me.current_sector2_time, me.current_sector3_time), (31.0, -1.0, 32.5));
        assert_eq!((me.fastest_sector1_time, me.fastest_sector2_time, me.fastest_sector3_time), (30.0, 33.5, 32.0));
        assert_eq!((me.car_name.as_str(), me.car_class.as_str()), ("Toyota GR010 #8", "Hyper"));
    }

    #[test]
    fn telemetry_is_turned_into_ams2_units() {
        let mut b = frame();
        b[SI + scoring_info::IN_REALTIME] = 1;
        put(&mut b, T + telem::ELAPSED_TIME, 130f64);
        put(&mut b, T + telem::LAP_START_ET, 100f64);
        put(&mut b, T + telem::VEHICLE_MODEL, "GR010_Hybrid");
        put(&mut b, T + telem::CURRENT_SECTOR, (2u32 | 0x8000_0000) as i32);
        put(&mut b, T + telem::POS, 1f64);
        put(&mut b, T + telem::POS + 8, 2f64);
        put(&mut b, T + telem::POS + 16, 3f64);
        put(&mut b, T + telem::LOCAL_VEL, 3f64);
        put(&mut b, T + telem::LOCAL_VEL + 16, -4f64);
        put(&mut b, T + telem::LOCAL_ACCEL, 9.81f64);
        put(&mut b, T + telem::LOCAL_ROT, 0.1f64);
        put(&mut b, T + telem::LOCAL_ROT + 8, 0.2f64);
        put(&mut b, T + telem::LOCAL_ROT + 16, -0.3f64);
        // A quarter turn about the vertical: world x = local z, world z = -local x.
        put(&mut b, T + telem::ORI + 2 * 8, 1f64);
        put(&mut b, T + telem::ORI + 24 + 8, 1f64);
        put(&mut b, T + telem::ORI + 48, -1f64);
        put(&mut b, T + telem::UNFILTERED_THROTTLE, 0.75f64);
        put(&mut b, T + telem::UNFILTERED_BRAKE, 0.25f64);
        put(&mut b, T + telem::UNFILTERED_STEERING, -0.5f64);
        put(&mut b, T + telem::UNFILTERED_CLUTCH, 1f64);
        put(&mut b, T + telem::ENGINE_RPM, 6000f64);
        put(&mut b, T + telem::ENGINE_MAX_RPM, 9000f64);
        put(&mut b, T + telem::ENGINE_TORQUE, 450f64);
        put(&mut b, T + telem::GEAR, 4i32);
        b[T + telem::MAX_GEARS] = 7;
        put(&mut b, T + telem::ENGINE_OIL_TEMP, 105f64);
        put(&mut b, T + telem::ENGINE_WATER_TEMP, 90f64);
        put(&mut b, T + telem::TURBO_BOOST_PRESSURE, 1.5f64);
        put(&mut b, T + telem::REAR_BRAKE_BIAS, 0.4f64);
        b[T + telem::ELECTRIC_BOOST_MOTOR_STATE] = 3;
        put(&mut b, T + telem::BATTERY_CHARGE_FRACTION, 0.5f64);
        b[T + telem::MIGRATION] = 2;
        b[T + telem::MIGRATION_MAX] = 10;
        b[T + telem::MOTOR_MAP] = 3;
        b[T + telem::MOTOR_MAP_MAX] = 5;
        b[T + telem::ABS_ACTIVE] = 1;
        b[T + telem::ABS] = 6;
        b[T + telem::TC] = 4;
        b[T + telem::HEADLIGHTS] = 1;
        b[T + telem::SPEED_LIMITER_ACTIVE] = 1;
        put(&mut b, T + telem::FUEL_CAPACITY, 80f64);
        put(&mut b, T + telem::FUEL, 20f64);
        put(&mut b, T + telem::TIME_GAP_CAR_AHEAD, 2.5f32);
        put(&mut b, T + telem::TIME_GAP_CAR_BEHIND, 0f32);
        b[T + telem::REAR_FLAP_ACTIVATED] = 1;
        b[T + telem::REAR_FLAP_LEGAL_STATUS] = 2;
        b[T + telem::DENT_SEVERITY] = 2;
        b[T + telem::DENT_SEVERITY + 7] = 1;
        put(&mut b, T + telem::LAST_IMPACT_MAGNITUDE, 1200f64);
        put(&mut b, T + telem::FRONT_TIRE_COMPOUND_NAME, "Medium");
        put(&mut b, T + telem::REAR_TIRE_COMPOUND_NAME, "Hard");
        put(&mut b, T + telem::STEERING_SHAFT_TORQUE, f64::NAN);
        // Front left: the wheel the conversions are checked on.
        let o = T + telem::WHEEL;
        for (i, kelvin) in [350.15f64, 360.15, 370.15].iter().enumerate() {
            put(&mut b, o + wheel::TIRE_INNER_LAYER_TEMPERATURE + i * 8, *kelvin);
            put(&mut b, o + wheel::TEMPERATURE + i * 8, kelvin - 20.0);
        }
        put(&mut b, o + wheel::TIRE_CARCASS_TEMPERATURE, 355f64);
        put(&mut b, o + wheel::WEAR, 0.875f64);
        put(&mut b, o + wheel::PRESSURE, 172.5f64);
        put(&mut b, o + wheel::BRAKE_TEMP, 773.15f64);
        put(&mut b, o + wheel::SUSPENSION_DEFLECTION, 0.0625f64);
        put(&mut b, o + wheel::RIDE_HEIGHT, 0.055f64);
        put(&mut b, o + wheel::ROTATION, -150f64);
        put(&mut b, o + wheel::LATERAL_GROUND_VEL, 5f64);
        put(&mut b, o + wheel::LONGITUDINAL_GROUND_VEL, -5f64);
        put(&mut b, o + wheel::TIRE_LOAD, 4500f64);
        put(&mut b, o + wheel::CAMBER, -PI / 60.0);
        b[o + wheel::SURFACE_TYPE] = 5;
        // Rear right: off the ground, flat and detached, on grass, standing still.
        let rr = T + telem::WHEEL + 3 * wheel::SIZE;
        b[rr + wheel::FLAT] = 1;
        b[rr + wheel::DETACHED] = 1;
        b[rr + wheel::SURFACE_TYPE] = 2;
        put(&mut b, rr + wheel::LATERAL_GROUND_VEL, 5f64);
        put(&mut b, rr + wheel::WEAR, 1.5f64);

        let d = parse(&b);
        assert_eq!(d.game_state, GameState::IngamePlaying);
        assert_eq!(d.current_lap_time, 30.0);
        assert_eq!(d.car_name, "GR010_Hybrid");
        assert_eq!(d.current_sector, 2);
        assert!(d.lap_invalidated);

        assert_eq!(d.world_position, [1.0, 2.0, 3.0]);
        assert_eq!(d.local_velocity, [3.0, 0.0, -4.0]);
        assert_eq!(d.speed, 5.0);
        assert_eq!(d.local_acceleration, [9.81, 0.0, 0.0]);
        // rF2 counts yaw to the right positive, AMS2 negative.
        assert_eq!(d.angular_velocity, [-0.1, -0.2, 0.3]);
        assert_eq!(d.world_velocity, [-4.0, 0.0, -3.0]);
        // Forward is -z local, here -x in the world: yaw a quarter turn to the negative side.
        assert!(close(d.orientation[0], 0.0) && close(d.orientation[1], -std::f32::consts::FRAC_PI_2) && close(d.orientation[2], 0.0));

        assert_eq!((d.throttle, d.brake, d.steering, d.clutch), (0.75, 0.25, -0.5, 1.0));
        assert_eq!((d.rpm, d.max_rpm, d.engine_torque, d.gear, d.num_gears), (6000.0, 9000.0, 450.0, 4, 7));
        assert!(close(d.engine_speed, 628.3185));
        assert_eq!((d.oil_temp, d.water_temp, d.turbo_boost_pressure, d.brake_bias), (105.0, 90.0, 1.5, 0.4));
        assert_eq!((d.electric_motor_state, d.battery_charge, d.motor_map), (3, 0.5, 3));
        // Step 2 of 10, counting down from 2.5.
        assert!(close(d.brake_migration, 2.0));
        assert!(d.abs_active);
        assert_eq!((d.anti_lock_setting, d.traction_control_setting), (6, 4));
        assert_eq!(d.car_flags, car_flags::HEADLIGHT | car_flags::ENGINE_ACTIVE | car_flags::SPEED_LIMITER | car_flags::ABS);
        assert_eq!((d.fuel_capacity, d.fuel_level), (80.0, 0.25));
        assert_eq!((d.split_time_ahead, d.split_time_behind), (2.5, -1.0));
        assert_eq!(d.drs_state, drs_state::ACTIVE | drs_state::AVAILABLE_NOW);
        assert_eq!((d.aero_damage, d.last_collision_magnitude, d.last_collision_index), (3.0 / 16.0, 1200.0, -1));
        assert_eq!(d.tyre_compound, ["Medium", "Medium", "Hard", "Hard"]);
        // Not a number becomes 0, not NaN: the field is "read".
        assert_eq!(d.steering_shaft_torque, 0.0);

        // The core in Celsius for the HUD; tread (surface) and layer (core) averaged in Kelvin.
        assert!(close(d.tyre_temp_left[0], 77.0) && close(d.tyre_temp_center[0], 87.0) && close(d.tyre_temp_right[0], 97.0));
        assert!(close(d.tyre_temp[0], 87.0));
        assert!(close(d.tyre_tread_temp[0], 340.15) && close(d.tyre_layer_temp[0], 360.15));
        assert_eq!(d.tyre_carcass_temp[0], 355.0);
        // New is 1.0 in rF2 and 0.0 in AMS2.
        assert_eq!(d.tyre_wear[0], 0.125);
        assert_eq!(d.tyre_pressure[0], 172.5);
        // The header says Celsius, the game gives Kelvin.
        assert!(close(d.brake_temp[0], 500.0));
        assert_eq!(d.suspension_travel[0], 0.0625);
        // Metres to centimetres.
        assert!(close(d.ride_height[0], 5.5));
        assert_eq!(d.tyre_rps[0], -150.0);
        assert!(close(d.tyre_slip_angle.unwrap()[0], 45.0));
        assert_eq!(d.tyre_load.unwrap()[0], 4500.0);
        assert!(close(d.tyre_camber.unwrap()[0], -3.0));
        assert_eq!(d.tyre_flags[0], tyre_flags::ATTACHED | tyre_flags::INFLATED | tyre_flags::IS_ON_GROUND);
        assert_eq!(d.terrain[0], 10);

        assert_eq!(d.tyre_flags[3], 0);
        assert_eq!(d.terrain[3], 7);
        // Slower than 1 m/s along: no slip angle. A temperature of 0 K is "not read": 0, not -273.
        assert_eq!(d.tyre_slip_angle.unwrap()[3], 0.0);
        assert_eq!((d.tyre_temp[3], d.brake_temp[3]), (0.0, 0.0));
        // Wear outside 0..1 is clamped.
        assert_eq!(d.tyre_wear[3], 0.0);
        // Gravel and "special" surfaces of the frame's other wheels: gravel is 8.
        assert_eq!(d.terrain[1], 8);
    }

    #[test]
    fn hybrid_values_are_minus_one_when_the_car_has_none() {
        let mut b = frame();
        put(&mut b, T + telem::BATTERY_CHARGE_FRACTION, 0.5f64);
        let d = parse(&b);
        assert_eq!((d.electric_motor_state, d.battery_charge, d.brake_migration, d.motor_map), (0, -1.0, -1.0, -1));
        // A state outside 1..3 is no motor; a step beyond the maximum is no reading.
        b[T + telem::ELECTRIC_BOOST_MOTOR_STATE] = 9;
        b[T + telem::MIGRATION] = 11;
        b[T + telem::MIGRATION_MAX] = 10;
        b[T + telem::MOTOR_MAP] = 6;
        b[T + telem::MOTOR_MAP_MAX] = 5;
        let d = parse(&b);
        assert_eq!((d.electric_motor_state, d.battery_charge, d.brake_migration, d.motor_map), (0, -1.0, -1.0, -1));
        b[T + telem::ELECTRIC_BOOST_MOTOR_STATE] = 2;
        put(&mut b, T + telem::BATTERY_CHARGE_FRACTION, 1.5f64);
        b[T + telem::MIGRATION] = 0;
        assert_eq!((parse(&b).battery_charge, parse(&b).brake_migration), (-1.0, 2.5));
    }

    #[test]
    fn game_state_follows_realtime_phase_and_the_menu() {
        let state = |parser: &mut LmuFrameParser, b: &[u8]| parser.parse(b, 0.0).unwrap().game_state;
        let mut parser = LmuFrameParser::new();
        let mut b = frame();
        // In the garage ("monitor"): the session runs on.
        assert_eq!(state(&mut parser, &b), GameState::IngameInMenuTimeTicking);
        b[SI + scoring_info::IN_REALTIME] = 1;
        assert_eq!(state(&mut parser, &b), GameState::IngamePlaying);
        b[SI + scoring_info::GAME_PHASE] = 9;
        assert_eq!(state(&mut parser, &b), GameState::IngamePaused);
        // In realtime without a telemetry slot: not driving yet.
        b[SI + scoring_info::GAME_PHASE] = 5;
        b[TB + telemetry_block::PLAYER_HAS_VEHICLE] = 0;
        assert_eq!(state(&mut parser, &b), GameState::IngameInMenuTimeTicking);
        b[TB + telemetry_block::PLAYER_HAS_VEHICLE] = 1;

        // Out of the car with the session over, or the car finished: the session is done.
        b[SI + scoring_info::IN_REALTIME] = 0;
        b[SI + scoring_info::GAME_PHASE] = 8;
        assert_eq!(state(&mut parser, &b), GameState::FrontEnd);
        b[SI + scoring_info::GAME_PHASE] = 5;
        b[V + vehicle::FINISH_STATUS] = 2;
        assert_eq!(state(&mut parser, &b), GameState::FrontEnd);
        b[V + vehicle::FINISH_STATUS] = 0;

        // mOptionsLocation counts as "main menu" only once LMU has been seen to fill it.
        b[root::GENERIC + generic::OPTIONS_LOCATION] = 2;
        assert_eq!(state(&mut parser, &b), GameState::IngameInMenuTimeTicking);
        b[root::GENERIC + generic::OPTIONS_LOCATION] = 0;
        assert_eq!(state(&mut parser, &b), GameState::FrontEnd);
        parser.reset();
        assert_eq!(state(&mut parser, &b), GameState::IngameInMenuTimeTicking);

        // No track or no cars: the front end.
        put(&mut b, SI + scoring_info::NUM_VEHICLES, 0i32);
        assert_eq!(state(&mut parser, &b), GameState::FrontEnd);
        let mut b = frame();
        b[SI + scoring_info::TRACK_NAME] = 0;
        assert_eq!(state(&mut parser, &b), GameState::FrontEnd);
    }

    #[test]
    fn a_replay_is_seen_from_the_control_of_the_cars() {
        // The player's car under replay control: a replay, also outside realtime; paused in phase 9.
        let mut b = frame();
        b[V + vehicle::CONTROL] = 3;
        let d = parse(&b);
        assert_eq!(d.game_state, GameState::IngameReplay);
        let replay = d.replay.unwrap();
        assert_eq!(replay.active, Some(true));
        assert!(!replay.vehicle_telemetry_available && !replay.inputs_available && !replay.wheel_telemetry_available);
        b[SI + scoring_info::GAME_PHASE] = 9;
        assert_eq!(parse(&b).game_state, GameState::IngamePaused);

        // A camera on another car's telemetry during a replay: the physics block is dropped, the field stays.
        let mut b = frame();
        b[V + vehicle::CONTROL] = 3;
        put(&mut b, T + telem::ID, 7i32);
        put(&mut b, T + telem::ENGINE_RPM, 6000f64);
        let d = parse(&b);
        assert_eq!((d.game_state, d.rpm, d.participants.len()), (GameState::IngameReplay, 0.0, 2));
        assert!(d.track_limits.unwrap().wheels.is_empty());

        // A saved spectator replay: no player record and no slot; every car under replay control.
        let mut b = frame();
        b[V + vehicle::IS_PLAYER] = 0;
        b[TB + telemetry_block::PLAYER_HAS_VEHICLE] = 0;
        b[CAR + vehicle::CONTROL] = 3;
        assert_eq!(parse(&b).replay.unwrap().active, Some(false));
        b[V + vehicle::CONTROL] = 3;
        assert_eq!(parse(&b).replay.unwrap().active, Some(true));
        // The same without replay control is a garage: 255 is control -1 (nobody).
        b[V + vehicle::CONTROL] = 255;
        assert_eq!(parse(&b).game_state, GameState::IngameInMenuTimeTicking);
    }

    #[test]
    fn flags_come_from_the_phase_and_the_players_own_sector() {
        let flag = |b: &[u8]| parse(b).highest_flag;
        let mut b = frame();
        assert_eq!(flag(&b), FlagColour::None);
        b[SI + scoring_info::GAME_PHASE] = 5;
        assert_eq!(flag(&b), FlagColour::Green);
        // 11 is green in mSectorFlag; 1 is a local yellow, and it counts in the sector the player drives.
        b[V + vehicle::SECTOR] = 0; // rF2's 0 is sector 3: index 2
        b[SI + scoring_info::SECTOR_FLAG] = 1;
        b[SI + scoring_info::SECTOR_FLAG + 1] = 11;
        b[SI + scoring_info::SECTOR_FLAG + 2] = 11;
        assert_eq!(flag(&b), FlagColour::Green);
        b[SI + scoring_info::SECTOR_FLAG + 2] = 1;
        assert_eq!(flag(&b), FlagColour::Yellow);
        // Yellow goes above blue; blue above green.
        b[V + vehicle::FLAG] = 6;
        assert_eq!(flag(&b), FlagColour::Yellow);
        b[SI + scoring_info::SECTOR_FLAG + 2] = 11;
        assert_eq!(flag(&b), FlagColour::Blue);
        // A full-course yellow; the chequered flag above everything.
        b[SI + scoring_info::GAME_PHASE] = 6;
        assert_eq!(flag(&b), FlagColour::Yellow);
        b[V + vehicle::FINISH_STATUS] = 1;
        assert_eq!(flag(&b), FlagColour::Chequered);
    }

    #[test]
    fn the_raw_flags_are_given_once_per_change() {
        let mut parser = LmuFrameParser::new();
        let mut b = frame();
        b[SI + scoring_info::SECTOR_FLAG] = 11;
        b[SI + scoring_info::SECTOR_FLAG + 1] = 1;
        b[SI + scoring_info::SECTOR_FLAG + 2] = 255;
        b[SI + scoring_info::YELLOW_FLAG_STATE] = 255;
        b[SI + scoring_info::GAME_PHASE] = 5;
        b[V + vehicle::SECTOR] = 2;
        b[V + vehicle::INDIVIDUAL_PHASE] = 10;
        b[V + vehicle::FLAG] = 6;
        let first = parser.parse(&b, 0.0).unwrap();
        assert_eq!(
            first.lmu_flag_raw.as_deref(),
            Some("sectors 11,1,-1, yellow state -1, phase 5, player sector 2, own phase 10, flag 6")
        );
        assert_eq!(first.yellow_flag_state, YellowFlagState::Invalid);
        assert_eq!(parser.parse(&b, 0.0).unwrap().lmu_flag_raw, None);
        b[V + vehicle::FLAG] = 0;
        assert!(parser.parse(&b, 0.0).unwrap().lmu_flag_raw.is_some());
        // Without a player car only the track's part.
        b[V + vehicle::IS_PLAYER] = 0;
        b[TB + telemetry_block::PLAYER_HAS_VEHICLE] = 0;
        assert_eq!(parser.parse(&b, 0.0).unwrap().lmu_flag_raw.as_deref(), Some("sectors 11,1,-1, yellow state -1, phase 5"));
    }

    #[test]
    fn the_sequence_number_counts_frames_with_new_data() {
        let mut parser = LmuFrameParser::new();
        let mut b = frame();
        assert_eq!(parser.parse(&b, 0.0).unwrap().sequence_number, 1);
        assert!(parser.advanced());
        assert_eq!(parser.parse(&b, 0.0).unwrap().sequence_number, 1);
        assert!(!parser.advanced());
        put(&mut b, T + telem::ELAPSED_TIME, 100.02f64);
        assert_eq!(parser.parse(&b, 0.0).unwrap().sequence_number, 2);
        put(&mut b, SI + scoring_info::CURRENT_ET, 100.2f64);
        assert_eq!(parser.parse(&b, 0.0).unwrap().sequence_number, 3);
        assert!(parser.advanced());
        parser.reset();
        assert!(!parser.advanced());
        assert_eq!(parser.parse(&b, 0.0).unwrap().sequence_number, 1);
    }

    #[test]
    fn sessions_laps_and_the_online_server() {
        assert_eq!(map_session(0, 5), SessionState::Test);
        assert_eq!((map_session(1, 5), map_session(4, 5), map_session(9, 5)), (SessionState::Practice, SessionState::Practice, SessionState::Practice));
        assert_eq!((map_session(5, 5), map_session(8, 5)), (SessionState::Qualify, SessionState::Qualify));
        assert_eq!((map_session(10, 3), map_session(13, 5)), (SessionState::FormationLap, SessionState::Race));
        assert_eq!((map_session(14, 5), map_session(-1, 5)), (SessionState::Invalid, SessionState::Invalid));

        assert_eq!(map_race_state(0, 4, SessionState::Race), RaceState::NotStarted);
        assert_eq!(map_race_state(0, 4, SessionState::FormationLap), RaceState::NotStarted);
        assert_eq!(map_race_state(0, 4, SessionState::Practice), RaceState::Racing);
        assert_eq!(map_race_state(0, 5, SessionState::Race), RaceState::Racing);
        assert_eq!((map_race_state(2, 5, SessionState::Race), map_race_state(3, 5, SessionState::Race)), (RaceState::DNF, RaceState::Disqualified));

        assert_eq!((map_max_laps(0), map_max_laps(24), map_max_laps(9999), map_max_laps(10000), map_max_laps(-5)), (0, 24, 9999, 0, 0));
        assert_eq!((sector_from_scoring(1), sector_from_scoring(2), sector_from_scoring(0), sector_from_scoring(3)), (0, 1, 2, -1));
        assert_eq!((map_yellow(5), map_yellow(6), map_yellow(7), map_yellow(8)), (YellowFlagState::LastLap, YellowFlagState::Resume, YellowFlagState::RaceHalt, YellowFlagState::Invalid));
        assert_eq!((time(0.0), time(-1.0), time(f64::NAN), time(1.5)), (-1.0, -1.0, -1.0, 1.5));
        assert!(at_least_zero(f64::NAN).is_nan());
        assert_eq!((at_least_zero(-3.0), at_least_zero(3.0)), (0.0, 3.0));

        let mut b = frame();
        b[SI + scoring_info::GAME_MODE] = 2;
        put(&mut b, SI + scoring_info::SERVER_PORT, 54297u16);
        put(&mut b, SI + scoring_info::SERVER_PUBLIC_IP, 16_909_060u32);
        put(&mut b, SI + scoring_info::SERVER_NAME, "PitCrew");
        assert_eq!(parse(&b).online_lobby_id, Some(online_lobby::id("lmu", "16909060:54297|PitCrew")));
        // The pit states of the scoring block.
        for (state, in_pits, expected) in [(2u8, 0u8, PitMode::DrivingIntoPits), (3, 0, PitMode::InPit), (4, 0, PitMode::DrivingOutOfPits), (0, 1, PitMode::DrivingIntoPits), (0, 0, PitMode::None)] {
            b[V + vehicle::PIT_STATE] = state;
            b[V + vehicle::IN_PITS] = in_pits;
            assert_eq!(parse(&b).pit_mode, expected);
        }
    }
}
