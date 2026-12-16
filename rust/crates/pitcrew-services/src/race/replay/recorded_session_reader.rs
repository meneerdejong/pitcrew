//! Port of `Replay/RecordedSessionReader.cs`.
//!
//! Differences in shape: the C# stamps each frame with `DateTime.UtcNow` (the Rust frame has no time stamp of its
//! own); [`TelemetryReader::game_name`] wants a `&'static str`, so the game names of the recordings are kept for the
//! life of the program (a few short texts per reader); a number in the recording that is no value of its enum (a pit
//! mode 9) becomes the enum's zero, where the C# keeps the number.

use std::collections::HashMap;

use rusqlite::types::ValueRef;
use rusqlite::Connection;

use pitcrew_core::championship::dotnet::{eq_ignore_case, to_lower_invariant};
use pitcrew_core::models::{
    ErsDeploymentMode, FlagColour, FlagReason, GameState, PitMode, PitSchedule, RaceState, SessionState,
    TelemetryData, TrackLimitTelemetryCodec, YellowFlagState,
};
use pitcrew_core::shared_memory::ac_content_names;
use pitcrew_core::shared_memory::{ConnectionChanged, ConnectionState, TelemetryReader};

use crate::storage::dotnet::UNIX_EPOCH_TICKS;
use crate::storage::local_telemetry_database::create_connection;
use crate::storage::{DateTime, StoreResult};

/// Menu frames after a session: three seconds, long enough for the app to close it.
pub const MENU_FRAMES: i32 = 60;

/// 50 ms in ticks.
const FRAME_TICKS: i64 = 500_000;

struct Recording {
    id: i32,
    game_name: &'static str,
    track: String,
    variation: String,
    car: String,
    car_class: String,
    track_length: f32,
    kind: SessionState,
    frames: Vec<TelemetryData>,
    times: Vec<DateTime>,
}

/// Recorded sessions from a telemetry.db played back as if a game sent them, for `PitCrew.exe --replay` and
/// `tools/session-replay`: one stored frame per [`read_telemetry`](TelemetryReader::read_telemetry) (the app reads
/// at 20 Hz, the rate it recorded at), the menu for a few seconds after each session, and the menu for good after
/// the last. The app then does what it did live: starts a session, finishes laps, saves telemetry, and the coaches
/// talk.
///
/// A recording doesn't hold everything a game sends, so the rest is filled in the way the game would: in-game and
/// racing, the session's track, car, type and setup, a sequence number per frame, the last lap time once the lap
/// count goes up (from lap_times, else the lap's own clock on its last frame) and the best valid lap so far. Not
/// there: the other cars (no participants), and the time in the pits or the garage (only live driving was stored),
/// which is a jump here.
pub struct RecordedSessionReader {
    sessions: Vec<Recording>,
    session: usize,
    frame: usize,
    menu: i32,
    sequence: u32,
    connection: ConnectionState,
    finished: bool,
    frames_read: i64,
    recorded_at: DateTime,
}

fn session_state(text: &str) -> SessionState {
    match text {
        "Invalid" | "0" => SessionState::Invalid,
        "Practice" | "1" => SessionState::Practice,
        "Test" | "2" => SessionState::Test,
        "Qualify" | "3" => SessionState::Qualify,
        "FormationLap" | "4" => SessionState::FormationLap,
        "Race" | "5" => SessionState::Race,
        "TimeAttack" | "6" => SessionState::TimeAttack,
        // `Enum.TryParse` failed
        _ => SessionState::Practice,
    }
}

fn pit_mode(n: i32) -> PitMode {
    match n {
        1 => PitMode::DrivingIntoPits,
        2 => PitMode::InPit,
        3 => PitMode::DrivingOutOfPits,
        4 => PitMode::InGarage,
        5 => PitMode::DrivingOutOfGarage,
        _ => PitMode::None,
    }
}

fn pit_schedule(n: i32) -> PitSchedule {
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

fn flag_colour(n: i32) -> FlagColour {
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

fn flag_reason(n: i32) -> FlagReason {
    match n {
        1 => FlagReason::SoloCrash,
        2 => FlagReason::VehicleCrash,
        3 => FlagReason::VehicleObstruction,
        _ => FlagReason::None,
    }
}

fn yellow_flag_state(n: i32) -> YellowFlagState {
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

fn ers_mode(n: i32) -> ErsDeploymentMode {
    match n {
        1 => ErsDeploymentMode::Off,
        2 => ErsDeploymentMode::Build,
        3 => ErsDeploymentMode::Balanced,
        4 => ErsDeploymentMode::Attack,
        5 => ErsDeploymentMode::Qual,
        _ => ErsDeploymentMode::None,
    }
}

/// The number a text starts with, as SQLite reads a text as a number (0 when it starts with none).
fn leading_number(text: &[u8]) -> f64 {
    let text = String::from_utf8_lossy(text);
    let text = text.trim_start();
    let mut end = 0;
    for (i, _) in text.char_indices().chain([(text.len(), ' ')]) {
        if text[..i].parse::<f64>().is_ok() {
            end = i;
        }
    }
    text[..end].parse().unwrap_or(0.0)
}

/// `sqlite3_column_double`.
fn as_double(value: ValueRef<'_>) -> Option<f64> {
    match value {
        ValueRef::Null => None,
        ValueRef::Integer(n) => Some(n as f64),
        ValueRef::Real(x) => Some(x),
        ValueRef::Text(text) => Some(leading_number(text)),
        ValueRef::Blob(_) => Some(0.0),
    }
}

/// `sqlite3_column_int64`.
fn as_int64(value: ValueRef<'_>) -> Option<i64> {
    match value {
        ValueRef::Null => None,
        ValueRef::Integer(n) => Some(n),
        ValueRef::Real(x) => Some(x as i64),
        ValueRef::Text(text) => Some(leading_number(text) as i64),
        ValueRef::Blob(_) => Some(0),
    }
}

/// `Convert.ToString(row.GetValue(i), InvariantCulture)`, "" for NULL.
fn text_of(value: ValueRef<'_>) -> String {
    match value {
        ValueRef::Null => String::new(),
        ValueRef::Integer(n) => n.to_string(),
        ValueRef::Real(x) => x.to_string(),
        ValueRef::Text(text) => String::from_utf8_lossy(text).into_owned(),
        ValueRef::Blob(_) => "System.Byte[]".to_string(),
    }
}

/// `(float)Convert.ToDouble(row.GetValue(i), InvariantCulture)`, 0 for NULL (and for a text that is no number, where
/// the C# throws).
fn real_of(value: ValueRef<'_>) -> f32 {
    match value {
        ValueRef::Text(text) => String::from_utf8_lossy(text).trim().parse::<f64>().unwrap_or(0.0) as f32,
        other => as_double(other).unwrap_or(0.0) as f32,
    }
}

impl RecordedSessionReader {
    /// The sessions `session_ids` of the database at `database_path` (opened read-only); an id that is not there is
    /// left out.
    pub fn new(database_path: &str, session_ids: &[i32]) -> StoreResult<Self> {
        let conn = create_connection(database_path, true, 5)?;
        let mut sessions = Vec::new();
        for &id in session_ids {
            if let Some(recording) = load(&conn, id,None)? {
                sessions.push(recording);
            }
        }
        Ok(RecordedSessionReader {
            sessions,
            session: 0,
            frame: 0,
            menu: 0,
            sequence: 0,
            connection: ConnectionState::new(),
            finished: false,
            frames_read: 0,
            recorded_at: DateTime::MIN_VALUE,
        })
    }

    /// Every session played and the menu shown after the last.
    pub fn finished(&self) -> bool {
        self.finished
    }

    /// Frames given so far, menu frames included: the replay's own clock (50 ms each).
    pub fn frames_read(&self) -> i64 {
        self.frames_read
    }

    /// When the frame just given was recorded (UTC); a menu frame 50 ms after the one before. For a run that keeps
    /// the drive's own time instead of the wall's: the app read at about 18 frames a second, not 20.
    pub fn recorded_at(&self) -> DateTime {
        self.recorded_at
    }

    pub fn session_ids(&self) -> Vec<i32> {
        self.sessions.iter().map(|s| s.id).collect()
    }

    pub fn total_frames(&self) -> usize {
        self.sessions.iter().map(|s| s.frames.len()).sum()
    }

    /// `Dispose`.
    pub fn dispose(&mut self) {
        self.sessions.clear();
    }
}

impl TelemetryReader for RecordedSessionReader {
    fn game_name(&self) -> &'static str {
        match self.sessions.len() {
            0 => "",
            n => self.sessions[self.session.min(n - 1)].game_name,
        }
    }

    fn is_connected(&self) -> bool {
        self.connection.is_connected()
    }

    fn set_connection_changed(&mut self, handler: Option<ConnectionChanged>) {
        self.connection.set_handler(handler);
    }

    fn try_connect(&mut self) -> bool {
        self.connection.set(true);
        true
    }

    fn disconnect(&mut self) {
        self.connection.set(false);
    }

    fn read_telemetry(&mut self) -> Option<TelemetryData> {
        if !self.connection.is_connected() {
            self.try_connect();
        }
        if self.sessions.is_empty() {
            self.finished = true;
            return None;
        }

        let recording = &self.sessions[self.session];
        let mut t;
        if self.frame < recording.frames.len() {
            self.recorded_at = recording.times[self.frame];
            t = recording.frames[self.frame].clone();
            self.frame += 1;
        } else {
            self.recorded_at = DateTime {
                ticks: self.recorded_at.ticks + FRAME_TICKS,
                kind: self.recorded_at.kind,
            };
            t = menu(recording);
            self.menu += 1;
            if self.menu >= MENU_FRAMES {
                if self.session + 1 < self.sessions.len() {
                    self.session += 1;
                    self.frame = 0;
                    self.menu = 0;
                } else {
                    self.finished = true;
                }
            }
        }
        self.sequence = self.sequence.wrapping_add(1);
        t.sequence_number = self.sequence;
        self.frames_read += 1;
        Some(t)
    }
}

/// The game's menu after a session: the car standing still, nothing driving.
fn menu(recording: &Recording) -> TelemetryData {
    let last = recording.frames.last();
    TelemetryData {
        game_state: GameState::FrontEnd,
        session_state: recording.kind,
        track_name: recording.track.clone(),
        track_variation: recording.variation.clone(),
        car_name: recording.car.clone(),
        car_class: recording.car_class.clone(),
        track_length: recording.track_length,
        laps_completed: last.map(|t| t.laps_completed).unwrap_or(0),
        last_lap_time: last.map(|t| t.last_lap_time).unwrap_or(0.0),
        best_lap_time: last.map(|t| t.best_lap_time).unwrap_or(0.0),
        ..TelemetryData::default()
    }
}

/// A row of the telemetry table, by column name (without regard to case).
struct Row<'a, 'r> {
    row: &'a rusqlite::Row<'r>,
    col: &'a HashMap<String, usize>,
}

impl Row<'_, '_> {
    fn value(&self, name: &str) -> Option<ValueRef<'_>> {
        let i = *self.col.get(name)?;
        self.row.get_ref(i).ok()
    }

    fn f_or(&self, name: &str, missing: f32) -> f32 {
        self.value(name)
            .and_then(as_double)
            .map(|x| x as f32)
            .unwrap_or(missing)
    }

    fn f(&self, name: &str) -> f32 {
        self.f_or(name, 0.0)
    }

    fn i_or(&self, name: &str, missing: i32) -> i32 {
        self.value(name)
            .and_then(as_int64)
            .map(|n| n as i32)
            .unwrap_or(missing)
    }

    fn i(&self, name: &str) -> i32 {
        self.i_or(name, 0)
    }

    fn s(&self, name: &str) -> Option<String> {
        match self.value(name)? {
            ValueRef::Null => None,
            other => Some(text_of(other)),
        }
    }

    fn f4(&self, name: &str) -> [f32; 4] {
        ["_fl", "_fr", "_rl", "_rr"].map(|wheel| self.f(&format!("{name}{wheel}")))
    }

    fn f3(&self, name: &str) -> [f32; 3] {
        ["_x", "_y", "_z"].map(|axis| self.f(&format!("{name}{axis}")))
    }
}

/// Visit a recorded session through a read-only SQLite connection. Each page releases
/// its read transaction before handing frames to the (possibly paused) player.
pub fn stream_session_frames(path:&str,id:i32,mut visit:impl FnMut(&str,TelemetryData,DateTime)->bool)->StoreResult<()>{
    let conn=create_connection(path,true,5)?;
    load(&conn,id,Some(&mut visit))?;
    Ok(())
}

type FrameSink<'a>=dyn FnMut(&str,TelemetryData,DateTime)->bool+'a;
fn load(conn: &Connection, id: i32, mut sink: Option<&mut FrameSink<'_>>) -> StoreResult<Option<Recording>> {
    let mut statement = conn.prepare(
        "SELECT track, track_variation, car, car_class, session_type, track_length, game_name,
                setup_anti_lock, setup_traction_control, setup_fuel_capacity, setup_max_rpm, setup_num_gears,
                setup_tyre_compound_fl, setup_tyre_compound_fr, setup_tyre_compound_rl, setup_tyre_compound_rr
                FROM sessions WHERE id = ?1",
    )?;
    let mut rows = statement.query([id])?;
    let Some(row) = rows.next()? else {
        return Ok(None);
    };
    let text = |i: usize| row.get_ref(i).map(text_of);
    let real = |i: usize| row.get_ref(i).map(real_of);
    let game = text(6)?;
    let mut r = Recording {
        id,
        track: text(0)?,
        variation: text(1)?,
        car: text(2)?,
        car_class: text(3)?,
        kind: session_state(&text(4)?),
        track_length: real(5)?,
        game_name: if sink.is_none(){ Box::leak(game.clone().into_boxed_str()) }else{""},
        frames: Vec::new(),
        times: Vec::new(),
    };
    let anti_lock = real(7)? as i32;
    let traction = real(8)? as i32;
    let fuel_capacity = real(9)?;
    let max_rpm = real(10)?;
    let num_gears = real(11)? as i32;
    let compounds = [text(12)?, text(13)?, text(14)?, text(15)?];
    drop(rows);

    // The laps as the app saved them: lap_number is the stored lap count of the lap + 1.
    let mut laps: HashMap<i32, (f32, bool)> = HashMap::new();
    let mut statement =
        conn.prepare("SELECT lap_number, lap_time, valid FROM lap_times WHERE session_id = ?1 ORDER BY id")?;
    let mut rows = statement.query([id])?;
    while let Some(row) = rows.next()? {
        let number = as_int64(row.get_ref(0)?).unwrap_or(0) as i32;
        let time = as_double(row.get_ref(1)?).unwrap_or(0.0) as f32;
        let valid = as_int64(row.get_ref(2)?).is_none_or(|v| v as i32 != 0);
        laps.insert(number, (time, valid));
    }
    drop(rows);

    let mut statement = conn.prepare("SELECT * FROM telemetry WHERE session_id = ?1 AND id > ?2 ORDER BY id LIMIT 256")?;
    let mut col: HashMap<String, usize> = HashMap::new();
    for (i, name) in statement.column_names().into_iter().enumerate() {
        col.insert(to_lower_invariant(name), i);
    }
    let assetto_corsa = eq_ignore_case(&game, "Assetto Corsa");
    let car_display_name = if game == "Assetto Corsa" {
        ac_content_names::car(&r.car).unwrap_or_default()
    } else {
        String::new()
    };
    let mut after=0i64;
    let mut previous:Option<DateTime>=None;
    let mut last_lap = i32::MIN;
    let (mut last_lap_time, mut best_lap, mut clock_at_last_frame) = (0.0f32, 0.0f32, 0.0f32);
    loop {
        let mut batch=Vec::with_capacity(256);
        let mut rows=statement.query(rusqlite::params![id,after])?;
        while let Some(row) = rows.next()? {
        after=row.get("id")?;
        let row = Row { row, col: &col };
        let lap = row.i("lap");
        if last_lap != i32::MIN && lap > last_lap {
            // The lap that just ended had count last_lap, so lap_times numbers it last_lap + 1.
            match laps.get(&last_lap.wrapping_add(1)) {
                Some(&(time, valid)) => {
                    last_lap_time = time;
                    if valid && (best_lap <= 0.0 || time < best_lap) {
                        best_lap = time;
                    }
                }
                None => last_lap_time = clock_at_last_frame,
            }
        }
        last_lap = lap;

        let tyres_out = row.i_or("tyres_out", -1);
        let track_limits = TrackLimitTelemetryCodec::deserialize(row.s("track_limits_json").as_deref());
        let mut t = TelemetryData {
            tyres_out: if (0..=4).contains(&tyres_out) { tyres_out } else { -1 },
            game_state: GameState::IngamePlaying,
            session_state: r.kind,
            race_state: RaceState::Racing,
            track_name: r.track.clone(),
            track_variation: r.variation.clone(),
            car_name: r.car.clone(),
            car_display_name: car_display_name.clone(),
            car_class: r.car_class.clone(),
            track_length: r.track_length,
            anti_lock_setting: anti_lock,
            traction_control_setting: traction,
            fuel_capacity,
            max_rpm,
            num_gears,
            tyre_compound: compounds.clone(),

            laps_completed: lap,
            current_lap: lap.wrapping_add(1),
            lap_distance: row.f("lap_distance"),
            current_sector: row.i("current_sector"),
            lap_invalidated: row.i("lap_invalidated") != 0,
            position: row.i("position"),
            current_lap_time: row.f("lap_time"),
            last_lap_time,
            best_lap_time: best_lap,
            sector1_time: row.f("sector1_time"),
            sector2_time: row.f("sector2_time"),
            sector3_time: row.f("sector3_time"),
            split_time_ahead: row.f("split_ahead"),
            split_time_behind: row.f("split_behind"),

            throttle: row.f("throttle"),
            brake: row.f("brake"),
            steering: row.f("steering"),
            clutch: row.f("clutch"),
            handbrake: row.f("handbrake"),

            speed: row.f("speed"),
            rpm: row.f("rpm"),
            gear: row.i("gear"),
            boost_amount: row.f("boost_amount"),
            engine_torque: row.f("engine_torque"),
            turbo_boost_pressure: row.f("turbo_boost"),
            brake_bias: row.f("brake_bias"),
            fuel_level: row.f("fuel_level"),

            local_acceleration: row.f3("local_accel"),
            orientation: row.f3("orientation"),
            world_position: row.f3("world_pos"),
            angular_velocity: row.f3("angular_vel"),
            local_velocity: row.f3("local_vel"),

            tyre_temp: row.f4("tyre_temp"),
            tyre_temp_left: row.f4("tyre_temp_left"),
            tyre_temp_center: row.f4("tyre_temp_center"),
            tyre_temp_right: row.f4("tyre_temp_right"),
            tyre_wear: row.f4("tyre_wear"),
            tyre_pressure: row.f4("tyre_pressure"),
            brake_temp: row.f4("brake_temp"),
            brake_damage: row.f4("brake_damage"),
            suspension_damage: row.f4("suspension_damage"),
            suspension_travel: row.f4("suspension_travel"),
            ride_height: row.f4("ride_height"),
            tyre_rps: row.f4("tyre_rps"),
            terrain: ["terrain_fl", "terrain_fr", "terrain_rl", "terrain_rr"].map(|name| row.i(name) as u32),
            tyre_tread_temp: row.f4("tyre_tread_temp"),
            tyre_layer_temp: row.f4("tyre_layer_temp"),
            tyre_carcass_temp: row.f4("tyre_carcass_temp"),
            tyre_rim_temp: row.f4("tyre_rim_temp"),
            tyre_internal_air_temp: row.f4("tyre_air_temp"),
            tyre_height_above_ground: row.f4("tyre_height"),
            wheel_local_position_y: row.f4("wheel_pos_y"),

            oil_temp: row.f("oil_temp"),
            water_temp: row.f("water_temp"),
            ambient_temp: row.f("ambient_temp"),
            track_temp: row.f("track_temp"),
            aero_damage: row.f("aero_damage"),
            engine_damage: row.f("engine_damage"),
            crash_state: row.i("crash_state") as u32,
            clutch_temp: row.f("clutch_temp"),
            clutch_wear: row.f("clutch_wear"),

            pit_mode: pit_mode(row.i("pit_mode")),
            pit_schedule: pit_schedule(row.i("pit_schedule")),
            highest_flag: flag_colour(row.i("flag_colour")),
            flag_reason: flag_reason(row.i("flag_reason")),
            yellow_flag_state: yellow_flag_state(row.i("yellow_flag_state")),
            drs_state: row.i("drs_state") as u32,
            ers_deployment_mode: ers_mode(row.i("ers_mode")),
            battery_charge: row.f_or("battery_charge", -1.0),
            electric_motor_state: row.i("electric_motor_state"),
            brake_migration: row.f_or("brake_migration", -1.0),
            motor_map: row.i_or("motor_map", -1),

            rain_density: row.f("rain_density"),
            snow_density: row.f("snow_density"),
            wind_speed: row.f("wind_speed"),
            wings: [row.f("wing_front"), row.f("wing_rear")],

            world_fastest_sector1: row.f("world_fastest_s1"),
            world_fastest_sector2: row.f("world_fastest_s2"),
            world_fastest_sector3: row.f("world_fastest_s3"),
            num_sectors: row.i("num_sectors"),
            ..TelemetryData::default()
        };
        t.lap_validity_known = track_limits
            .as_ref()
            .and_then(|limits| limits.joined_lap_validity_known)
            .or(assetto_corsa.then_some(false));
        t.previous_lap_valid = track_limits
            .as_ref()
            .and_then(|limits| limits.joined_previous_lap_valid);
        t.track_limits = track_limits.map(Box::new);
        clock_at_last_frame = t.current_lap_time;
        let at = match row.value("timestamp") {
            Some(ValueRef::Null) | None => None,
            Some(value) => DateTime::try_parse_universal(&text_of(value)),
        };
        let at = at.unwrap_or_else(|| match previous {
            Some(before) => DateTime {
                ticks: before.ticks + FRAME_TICKS,
                kind: before.kind,
            },
            None => DateTime::utc(UNIX_EPOCH_TICKS),
        });
        previous=Some(at);batch.push((t,at));
        }
        drop(rows);
        let more=batch.len()==256;
        for (frame,at) in batch{
            if let Some(visit)=sink.as_mut(){if !visit(&game,frame,at){return Ok(Some(r))}}
            else{r.frames.push(frame);r.times.push(at);}
        }
        if !more{break}
    }
    Ok(Some(r))
}
