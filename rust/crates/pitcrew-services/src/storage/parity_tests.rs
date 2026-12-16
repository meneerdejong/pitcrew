//! The port held to what the C# store wrote. `testdata/GoldenGenerator.cs` ran a fixed script through the C#
//! `LocalTelemetryStore` and wrote down the schema, every table, and what every read method gave; the tests here run
//! the same script through the port and compare text for text, and read the database the C# store wrote.
//!
//! The script and the read list below follow `GoldenGenerator.cs` line for line: change both together.

use super::carlo::CarloHistory;
use super::corner_models::{Corner, CornerPassData, TrackLayout};
use super::delta_reference::known_delta_circuit;
use super::dotnet::{new_guid_n, DateTime, DateTimeKind, StoreResult};
use super::drift::DriftRunRecord;
use super::focus_point::{CoachFocusPlan, FocusPoint};
use super::local_telemetry_store::LocalTelemetryStore;
use super::memory::MEMORY_SESSIONS;
use super::modes::{DestructionRunRecord, RallyStageRecord};
use super::telemetry_models::{
    CoachingTranslation, LocalLapPositionPoint, SessionInfo, SyncLapTime, SyncSession, SyncStats, SyncTelemetry,
    TelemetryRecord, TrackLapInfo,
};
use super::upload_batches::TelemetryUploadBatch;
use super::welcome::GAME_DRIVER_NAME_SETTING;
use pitcrew_core::championship::ai_lap_log::{AiDuelRecord, AiLapRecord};
use pitcrew_core::coaching::{CoachSample, SessionMemory, TrackCornerMap, TrackTurn, WelcomeFacts};
use pitcrew_core::timing::LapTrace;
use regex::Regex;
use rusqlite::types::ValueRef;
use rusqlite::{Connection, OpenFlags};
use serde_json::Value as Json;
use std::collections::{BTreeMap, HashSet};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Once};

// ── The test's own folders ──────────────────────────────────────────────────

fn testdata(name: &str) -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR")).join("src").join("storage").join("testdata").join(name)
}

fn golden(name: &str) -> Vec<String> {
    let text = std::fs::read_to_string(testdata(name)).expect("the golden file of the C# store");
    text.trim_start_matches('\u{feff}').lines().map(str::to_string).collect()
}

/// A folder of this test's own under the temp folder, removed when the test is done. The logs of the test go there
/// too, not to the player's log folder.
struct TempFolder(PathBuf);

impl TempFolder {
    fn new(what: &str) -> TempFolder {
        static LOGS: Once = Once::new();
        LOGS.call_once(|| {
            let logs = std::env::temp_dir().join(format!("pitcrew-rust-test-logs-{}", new_guid_n()));
            std::env::set_var(crate::logging::app_log::FOLDER_VARIABLE, logs);
        });
        let path = std::env::temp_dir().join(format!("pitcrew-rust-{what}-{}", new_guid_n()));
        std::fs::create_dir_all(&path).unwrap();
        TempFolder(path)
    }

    fn text(&self) -> String {
        self.0.to_string_lossy().into_owned()
    }

    fn db(&self) -> PathBuf {
        self.0.join("telemetry.db")
    }
}

impl Drop for TempFolder {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

/// The one known difference in what is written, outside this module: `TrackCornerMap::to_json` of `pitcrew-core`
/// writes a whole float as `200.0` where the C# writes `200` (both read either). Taken out of the lines with a
/// corner map before they are compared.
fn without_whole_float_zero(lines: &[String]) -> Vec<String> {
    let whole = Regex::new(r"([0-9])\.0([,}\]])").unwrap();
    lines
        .iter()
        .map(|line| {
            if line.starts_with("coach_track_map = ") || line.contains("|map_json=") {
                whole.replace_all(line, "$1$2").into_owned()
            } else {
                line.clone()
            }
        })
        .collect()
}

/// What depends on how fast the script ran: the lap on the map is found by the times of the frames around the end of
/// the lap, and the script writes five laps in a few milliseconds. Compared on the database the C# store wrote
/// (`the_database_the_csharp_store_wrote_reads_the_same`), where the times are the same for both.
fn without_timing(lines: &[String]) -> Vec<String> {
    lines.iter().filter(|line| !line.contains(".lap_positions") && !line.starts_with("driven_shape")).cloned().collect()
}

/// The first lines that differ, with their place: a readable failure for files of thousands of lines.
fn assert_same_lines(what: &str, expected: &[String], actual: &[String]) {
    let (expected, actual) = (&without_whole_float_zero(expected), &without_whole_float_zero(actual));
    let mut differences = Vec::new();
    for i in 0..expected.len().max(actual.len()) {
        let (e, a) = (expected.get(i), actual.get(i));
        if e != a {
            let cut = |line: Option<&String>| {
                line.map_or("<no line>".to_string(), |l| {
                    let at = e.zip(a).map_or(0, |(e, a)| {
                        e.bytes().zip(a.bytes()).take_while(|(x, y)| x == y).count().saturating_sub(60)
                    });
                    let mut from = at.min(l.len());
                    while !l.is_char_boundary(from) {
                        from -= 1;
                    }
                    l[from..].chars().take(260).collect::<String>()
                })
            };
            differences.push(format!("line {}:\n  C#:   {}\n  Rust: {}", i + 1, cut(e), cut(a)));
            if differences.len() >= 400 {
                break;
            }
        }
    }
    if differences.is_empty() {
        return;
    }
    // The whole list next to the test (the panic shows the first few): PITCREW_PARITY_DIFF names the folder
    if let Some(folder) = std::env::var_os("PITCREW_PARITY_DIFF") {
        let name = format!("parity-{}.txt", what.replace(' ', "-").replace('#', "s"));
        let _ = std::fs::write(Path::new(&folder).join(name), differences.join("\n"));
    }
    differences.truncate(12);
    panic!(
        "{what}: the port differs from the C# store ({} against {} lines)\n{}",
        expected.len(),
        actual.len(),
        differences.join("\n")
    );
}

// ── The text of a value ─────────────────────────────────────────────────────

fn mask(text: &str) -> String {
    let now_o = Regex::new(r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{7}Z").unwrap();
    let now_sql = Regex::new(r"[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{2}:[0-9]{2}:[0-9]{2}").unwrap();
    let guid = Regex::new(r"\b[0-9a-f]{32}\b").unwrap();
    let keep_2020 = |replacement: &'static str| {
        move |m: &regex::Captures| if m[0].starts_with("2020") { m[0].to_string() } else { replacement.to_string() }
    };
    let text = now_o.replace_all(text, keep_2020("<now>"));
    let text = now_sql.replace_all(&text, keep_2020("<now-sql>"));
    guid.replace_all(&text, "<guid>").into_owned()
}

fn text(value: &str) -> String {
    format!("t:\"{}\"", mask(value).replace('\\', "\\\\").replace('"', "\\\"").replace('\r', "\\r").replace('\n', "\\n"))
}

fn float(v: f32) -> String {
    if v.is_nan() {
        "f:nan".to_string()
    } else {
        format!("f:{:08x}", v.to_bits())
    }
}

fn double(v: f64) -> String {
    if v.is_nan() {
        "d:nan".to_string()
    } else {
        format!("d:{:016x}", v.to_bits())
    }
}

/// One value, or one object with everything in it, as lines "path = value".
trait Dump {
    fn dump(&self, path: &str, w: &mut Vec<String>);
}

macro_rules! dump_as {
    ($($ty:ty => |$v:ident| $text:expr),* $(,)?) => {
        $(impl Dump for $ty {
            fn dump(&self, path: &str, w: &mut Vec<String>) {
                let $v = self;
                w.push(format!("{path} = {}", $text));
            }
        })*
    };
}

dump_as! {
    i32 => |v| format!("i:{v}"),
    i64 => |v| format!("i:{v}"),
    usize => |v| format!("i:{v}"),
    f32 => |v| float(*v),
    f64 => |v| double(*v),
    bool => |v| format!("b:{}", i32::from(*v)),
    String => |v| text(v),
    &str => |v| text(v),
    DateTime => |v| {
        let kind = if v.kind == DateTimeKind::Utc { "utc" } else { "unspec" };
        if v.ticks == 0 || v.to_o().starts_with("2020") { format!("dt:{}:{kind}", v.ticks) } else { format!("dt:<now>:{kind}") }
    },
    TrackCornerMap => |v| text(&v.to_json()),
}

impl<T: Dump> Dump for Option<T> {
    fn dump(&self, path: &str, w: &mut Vec<String>) {
        match self {
            Some(value) => value.dump(path, w),
            None => w.push(format!("{path} = n")),
        }
    }
}

impl<T: Dump> Dump for [T] {
    fn dump(&self, path: &str, w: &mut Vec<String>) {
        w.push(format!("{path}.len = i:{}", self.len()));
        for (i, item) in self.iter().enumerate() {
            item.dump(&format!("{path}[{i}]"), w);
        }
    }
}

impl<T: Dump> Dump for Vec<T> {
    fn dump(&self, path: &str, w: &mut Vec<String>) {
        self.as_slice().dump(path, w);
    }
}

impl<T: Dump, const N: usize> Dump for [T; N] {
    fn dump(&self, path: &str, w: &mut Vec<String>) {
        self.as_slice().dump(path, w);
    }
}

impl Dump for HashSet<i32> {
    fn dump(&self, path: &str, w: &mut Vec<String>) {
        let mut sorted: Vec<i32> = self.iter().copied().collect();
        sorted.sort_unstable();
        sorted.dump(path, w);
    }
}

macro_rules! dump_tuple {
    ($(($($t:ident $i:tt),*)),*) => {
        $(impl<$($t: Dump),*> Dump for ($($t,)*) {
            fn dump(&self, path: &str, w: &mut Vec<String>) {
                $( self.$i.dump(&format!("{path}.{}", $i), w); )*
            }
        })*
    };
}
dump_tuple!((A 0, B 1), (A 0, B 1, C 2), (A 0, B 1, C 2, D 3));

/// The members of an object in the order of their names without underscores, as the C# side writes them.
struct Members<'a> {
    path: &'a str,
    parts: Vec<(String, Vec<String>)>,
}

impl<'a> Members<'a> {
    fn new(path: &'a str) -> Self {
        Members { path, parts: Vec::new() }
    }

    fn add(&mut self, name: &str, value: &dyn Dump) {
        let name = name.replace('_', "");
        let mut lines = Vec::new();
        value.dump(&format!("{}.{name}", self.path), &mut lines);
        self.parts.push((name, lines));
    }

    fn finish(mut self, w: &mut Vec<String>) {
        self.parts.sort_by(|a, b| a.0.cmp(&b.0));
        for (_, lines) in self.parts {
            w.extend(lines);
        }
    }
}

macro_rules! dump_struct {
    ($ty:ty { $($field:ident),* $(,)? } $(also |$s:ident| { $($label:literal => $value:expr),* $(,)? })?) => {
        impl Dump for $ty {
            fn dump(&self, path: &str, w: &mut Vec<String>) {
                let mut members = Members::new(path);
                $( members.add(stringify!($field), &self.$field); )*
                $( let $s = self; $( members.add($label, &$value); )* )?
                members.finish(w);
            }
        }
    };
}

dump_struct!(SessionInfo { id, game, track, track_variation, car, session_type, started_at, ended_at, synced, record_count });
dump_struct!(SyncStats { unsynced_sessions, unsynced_telemetry, unsynced_lap_times });
dump_struct!(SyncSession {
    client_session_id, local_id, track, car, session_type, started_at, ended_at, track_variation, car_class, track_length,
    game_name, setup_brake_bias, setup_tyre_pressure_fl, setup_tyre_pressure_fr, setup_tyre_pressure_rl,
    setup_tyre_pressure_rr, setup_anti_lock, setup_traction_control, setup_wing_front, setup_wing_rear,
    setup_fuel_capacity, setup_fuel_start, setup_tyre_compound_fl, setup_tyre_compound_fr, setup_tyre_compound_rl,
    setup_tyre_compound_rr, setup_ride_height_fl, setup_ride_height_fr, setup_ride_height_rl, setup_ride_height_rr,
    setup_ers_mode, setup_max_rpm, setup_num_gears, weather_ambient_temp, weather_track_temp, weather_rain_density,
    weather_wind_speed, weather_avg_rain, weather_max_rain, weather_avg_ambient_temp, weather_min_ambient_temp,
    weather_max_ambient_temp, weather_avg_track_temp, weather_avg_wind_speed,
});
dump_struct!(SyncLapTime { local_id, lap_number, lap_time, sector1, sector2, sector3, valid, timestamp });
dump_struct!(LocalLapPositionPoint { x, z, dist, speed, throttle, brake, steering, gear, clutch, tyre_temps, brake_temps });
dump_struct!(TrackLapInfo {
    session_id, lap_number, lap_time, car, session_type, session_date, game_name, player_name, server_session_id, local,
});
dump_struct!(Corner {
    corner_number, entry_distance, apex_distance, exit_distance, typical_brake_point, direction, corner_type, corner_name,
    is_overtaking_spot,
});
dump_struct!(TrackLayout { track_name, track_variation, track_length, corners, last_updated, laps_analyzed, game_version });
dump_struct!(CornerPassData {
    session_id, lap_number, corner_number, entry_time, apex_time, exit_time, brake_point_distance, max_brake_pressure,
    brake_duration, entry_speed, apex_speed, exit_speed, min_speed, entry_gear, apex_gear, exit_gear, trail_braking,
    throttle_on_apex, max_steering, coasting_duration, screenshot_brake_id, screenshot_turn_in_id,
    screenshot_throttle_id, screenshot_exit_id, timestamp,
} also |s| { "cornertime" => s.corner_time() });
dump_struct!(DriftRunRecord {
    external_ref, session_id, game_name, track_name, car_name, total_points, best_chain_points, chains_banked,
    chains_lost, transitions, spins, hits, drift_seconds, duration_seconds, average_angle, max_angle, max_speed_kmh,
    bonus_points, near_misses, full_360s, tandem_seconds, closest_wall, parts_lost, crashes, damage_points,
    started_at_utc,
});
dump_struct!(DestructionRunRecord {
    external_ref, session_id, game_name, track_name, car_name, destruction_points, style_points, best_combo_points,
    tricks, jumps, flips, rolls, parts_lost, crushes, damage_dealt, cars_wrecked, rollovers, longest_air, highest_air,
    max_destruction, duration_seconds, started_at_utc,
});
dump_struct!(RallyStageRecord {
    external_ref, session_id, game_name, track_name, car_name, stage_time, distance, stage_length, average_speed_kmh,
    top_speed_kmh, hits, worst_condition, game_timed, splits, started_at_utc,
});
dump_struct!(TelemetryUploadBatch { server_id, key, row_ids, json });
dump_struct!(FocusPoint { session_id, corner, aspect, why });
dump_struct!(CoachFocusPlan { session_id, saved_utc, points });
dump_struct!(CoachSample {
    lap_distance, lap_time, speed, throttle, brake, steering, gear, x, z, lap_invalidated, in_pit, traffic, off_track,
    wide, yellow, traffic_ahead, lat_accel, lon_accel, vert_accel,
});
dump_struct!(SessionMemory {
    session_id, game, car, session_type, wet, laps, best_lap, off_distances, spins, finish_rank, grid_rank, field_size,
    class_name, setup_step,
} also |s| {
    "startedutc" => s.started_utc.map_or(DateTime::MIN_VALUE, DateTime::from_unix_seconds),
    "israce" => s.is_race(),
    "ispracticelike" => s.is_practice_like(),
});

impl Dump for SyncTelemetry {
    fn dump(&self, path: &str, w: &mut Vec<String>) {
        let mut members = Members::new(path);
        members.add("local_id", &self.local_id);
        members.add("timestamp", &self.timestamp);
        members.add("tyres_out", &self.tyres_out);
        self.each_channel(&mut |name, value| match value {
            Ok(float) => members.add(name, &float),
            Err(int) => members.add(name, &int),
        });
        members.finish(w);
    }
}

impl Dump for CoachingTranslation {
    /// The C# has a tuple here.
    fn dump(&self, path: &str, w: &mut Vec<String>) {
        self.coach.dump(&format!("{path}.0"), w);
        self.trigger_type.dump(&format!("{path}.1"), w);
        self.variant_index.dump(&format!("{path}.2"), w);
        self.text.dump(&format!("{path}.3"), w);
        self.is_static.dump(&format!("{path}.4"), w);
        self.has_audio.dump(&format!("{path}.5"), w);
        self.audio_filename.dump(&format!("{path}.6"), w);
    }
}

impl Dump for LapTrace {
    fn dump(&self, path: &str, w: &mut Vec<String>) {
        self.lap_time().dump(&format!("{path}.laptime"), w);
        self.count().dump(&format!("{path}.count"), w);
        self.start_distance().dump(&format!("{path}.startdistance"), w);
        self.end_distance().dump(&format!("{path}.enddistance"), w);
        self.has_gap().dump(&format!("{path}.hasgap"), w);
    }
}

impl Dump for WelcomeFacts {
    fn dump(&self, path: &str, w: &mut Vec<String>) {
        self.name.dump(&format!("{path}.name"), w);
        self.sessions.dump(&format!("{path}.sessions"), w);
        self.track.dump(&format!("{path}.track"), w);
        self.recall.as_ref().map(|recall| recall.sessions.clone()).dump(&format!("{path}.recall"), w);
        self.focus_turn.as_ref().map(|turn| turn.number).dump(&format!("{path}.focusturn"), w);
    }
}

impl Dump for CarloHistory {
    fn dump(&self, path: &str, w: &mut Vec<String>) {
        self.litres_per_lap.dump(&format!("{path}.litresperlap"), w);
        self.avg_lap_time.dump(&format!("{path}.avglaptime"), w);
        self.best_lap_time.dump(&format!("{path}.bestlaptime"), w);
        self.tyre_wear_per_lap.dump(&format!("{path}.tyrewearperlap"), w);
    }
}

fn dump(w: &mut Vec<String>, path: &str, value: impl Dump) {
    value.dump(path, w);
}

/// A call that may fail: its result, or "!err".
fn call<T: Dump>(w: &mut Vec<String>, path: &str, result: StoreResult<T>) {
    match result {
        Ok(value) => value.dump(path, w),
        Err(_) => w.push(format!("{path} = !err")),
    }
}

fn act(w: &mut Vec<String>, path: &str, result: StoreResult<()>) {
    w.push(format!("{path} = {}", if result.is_ok() { "ok" } else { "!err" }));
}

/// An upload payload: its JSON, the names in order.
fn payload(w: &mut Vec<String>, path: &str, payload: &Json) {
    let object: BTreeMap<&String, &Json> = payload.as_object().expect("a payload is an object").iter().collect();
    for (name, value) in object {
        let shown = match value {
            Json::Number(n) => double(n.as_f64().unwrap()),
            Json::String(s) => text(s),
            Json::Null => "n".to_string(),
            Json::Bool(b) => format!("b:{}", i32::from(*b)),
            other => text(&other.to_string()),
        };
        w.push(format!("{path}.{name} = {shown}"));
    }
}

// ── The database as text ────────────────────────────────────────────────────

fn open_read_only(db: &Path) -> Connection {
    Connection::open_with_flags(db, OpenFlags::SQLITE_OPEN_READ_ONLY).unwrap()
}

fn cell(value: ValueRef) -> String {
    match value {
        ValueRef::Null => "n".to_string(),
        ValueRef::Integer(i) => format!("i:{i}"),
        ValueRef::Real(r) => double(r),
        ValueRef::Text(t) => text(&String::from_utf8_lossy(t)),
        ValueRef::Blob(b) => format!("x:{}", b.iter().map(|b| format!("{b:02x}")).collect::<String>()),
    }
}

fn schema_lines(db: &Path) -> Vec<String> {
    let conn = open_read_only(db);
    let mut w = Vec::new();
    let mut stmt = conn.prepare("SELECT type, name, tbl_name, sql FROM sqlite_master ORDER BY type, name").unwrap();
    let mut rows = stmt.query([]).unwrap();
    while let Some(r) = rows.next().unwrap() {
        w.push(format!(
            "{}|{}|{}|{}",
            r.get::<_, String>(0).unwrap(),
            r.get::<_, String>(1).unwrap(),
            r.get::<_, String>(2).unwrap(),
            cell(r.get_ref(3).unwrap())
        ));
    }
    for pragma in ["user_version", "application_id", "journal_mode", "auto_vacuum", "encoding", "page_size"] {
        let shown = conn.query_row(&format!("PRAGMA {pragma}"), [], |r| Ok(cell(r.get_ref(0)?))).unwrap();
        w.push(format!("pragma {pragma} = {shown}"));
    }
    w
}

fn table_lines(db: &Path) -> Vec<String> {
    let conn = open_read_only(db);
    let mut tables: Vec<String> = Vec::new();
    {
        let mut stmt = conn
            .prepare("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name")
            .unwrap();
        let mut rows = stmt.query([]).unwrap();
        while let Some(r) = rows.next().unwrap() {
            tables.push(r.get(0).unwrap());
        }
    }
    let mut w = Vec::new();
    for table in tables {
        let mut stmt = conn.prepare(&format!("SELECT * FROM \"{table}\" ORDER BY rowid")).unwrap();
        let names: Vec<String> = stmt.column_names().iter().map(|n| n.to_string()).collect();
        let mut lines = Vec::new();
        let mut rows = stmt.query([]).unwrap();
        while let Some(r) = rows.next().unwrap() {
            let cells: Vec<String> =
                names.iter().enumerate().map(|(i, name)| format!("{name}={}", cell(r.get_ref(i).unwrap()))).collect();
            lines.push(cells.join("|"));
        }
        w.push(format!("## table {table} ({} rows)", lines.len()));
        w.extend(lines);
    }
    w
}

// ── The script ──────────────────────────────────────────────────────────────

fn t0() -> DateTime {
    DateTime::utc_ymd_hms(2020, 5, 17, 12, 0, 0)
}

/// A square of 250 m a side, driven round: where the car is after `dist` metres.
fn square(dist: f32) -> (f32, f32) {
    let d = dist % 1000.0;
    if d < 250.0 {
        (d, 0.0)
    } else if d < 500.0 {
        (250.0, d - 250.0)
    } else if d < 750.0 {
        (750.0 - d, 250.0)
    } else {
        (0.0, 1000.0 - d)
    }
}

fn four(a: f32) -> Option<Vec<f32>> {
    Some(vec![a, a + 1.0, a + 2.0, a + 3.0])
}

fn three(a: f32) -> Option<Vec<f32>> {
    Some(vec![a, a + 0.5, a + 1.0])
}

/// Frame `k` (0..59) of telemetry lap `lap`, every channel filled.
fn frame(lap: i32, k: i32) -> TelemetryRecord {
    let i = lap * 60 + k;
    let kf = k as f32;
    let dist = 5.0 + kf * 16.5;
    let (x, z) = square(dist);
    let off = lap == 1 && (20..=22).contains(&k);
    let even = k % 2 == 0;
    TelemetryRecord {
        tyres_out: if k % 9 == 0 { -1 } else { k % 5 },
        track_limits_json: if k == 7 { Some("{\"cut\":true}".to_string()) } else { None },
        lap,
        lap_distance: dist,
        current_sector: k / 20 + 1,
        lap_invalidated: lap == 2 && k > 40,
        position: 3,
        lap_time: 0.25 + kf * 0.5,
        sector1_time: if k >= 20 { 10.125 } else { 0.0 },
        sector2_time: if k >= 40 { 10.25 } else { 0.0 },
        sector3_time: 0.0,
        split_ahead: 1.5 + kf * 0.01,
        split_behind: 2.5 - kf * 0.01,
        throttle: (k % 4) as f32 * 0.25,
        brake: if k % 5 == 0 { 0.5 } else { 0.0 },
        steering: (k % 7 - 3) as f32 * 0.1,
        clutch: if k % 10 == 0 { 1.0 } else { 0.0 },
        handbrake: if k == 3 { 0.75 } else { 0.0 },
        speed: 30.0 + kf * 0.25,
        rpm: 6000.0 + kf * 50.0,
        gear: 3 + k % 3,
        boost_amount: 0.1 * (k % 3) as f32,
        engine_torque: 300.0 + kf,
        turbo_boost: 1.25,
        brake_bias: 56.5,
        fuel_level: 0.9 - i as f32 * 0.0005,
        local_acceleration: three(0.5 + kf * 0.01),
        orientation: three(0.1 * (k % 6) as f32),
        world_position: Some(vec![x, 12.5, z]),
        angular_velocity: three(-0.25),
        local_velocity: three(kf * 0.125),
        tyre_temp: four(80.0 + kf * 0.1),
        tyre_temp_left: four(81.0),
        tyre_temp_center: four(82.0 + lap as f32),
        tyre_temp_right: four(83.0),
        tyre_wear: four(0.01 + i as f32 * 0.0001),
        tyre_pressure: four(160.0 + kf * 0.05),
        brake_temp: four(400.0 + kf),
        brake_damage: four(0.001),
        suspension_damage: four(0.002),
        suspension_travel: four(0.03),
        ride_height: four(4.5),
        tyre_rps: four(90.0 + kf * 0.5),
        terrain: Some(if off { vec![7, 7, 7, 0] } else { vec![0, 0, 10, 0] }),
        tyre_tread_temp: four(85.0),
        tyre_layer_temp: four(86.0),
        tyre_carcass_temp: four(87.0),
        tyre_rim_temp: four(60.0),
        tyre_air_temp: four(55.0),
        tyre_height: four(0.33),
        wheel_pos_y: four(-0.2),
        tyre_slip_angle: if even { four(0.02) } else { None },
        tyre_load: if even { four(3500.0) } else { None },
        tyre_camber: if even { four(-2.5) } else { None },
        tyre_aligning_torque: if even { four(12.0) } else { None },
        steering_shaft_torque: if k % 3 == 0 { f32::NAN } else { 4.5 + kf },
        steering_force_raw: if k % 3 == 0 { f32::NAN } else { -0.75 * kf },
        oil_temp: 105.5,
        water_temp: 92.25,
        ambient_temp: 21.5,
        track_temp: 30.25,
        aero_damage: if lap >= 3 { 0.125 } else { 0.0 },
        engine_damage: 0.0625,
        crash_state: if lap == 2 && k == 30 { 3 } else { 0 },
        clutch_temp: 150.0,
        clutch_wear: 0.05,
        pit_mode: i32::from(lap == 0 && k < 3),
        pit_schedule: 0,
        flag_colour: if k == 50 { 2 } else { 0 },
        flag_reason: i32::from(k == 50),
        yellow_flag_state: 0,
        drs_state: k % 2,
        ers_mode: 2,
        battery_charge: if k % 4 == 0 { -1.0 } else { 0.5 + kf * 0.005 },
        electric_motor_state: 1,
        brake_migration: if k % 6 == 0 { -1.0 } else { 1.25 },
        motor_map: if k % 8 == 0 { -1 } else { 4 },
        rain_density: if lap == 4 { 0.25 } else { 0.0 },
        snow_density: 0.0,
        wind_speed: 3.5,
        wing_front: 5.5,
        wing_rear: 8.5,
        world_fastest_s1: 9.5,
        world_fastest_s2: 9.75,
        world_fastest_s3: 10.0,
        num_sectors: 3,
    }
}

fn pass(session: i32, lap: i32, corner: i32) -> CornerPassData {
    let (lapf, cornerf) = (lap as f32, corner as f32);
    CornerPassData {
        session_id: session,
        lap_number: lap,
        corner_number: corner,
        entry_time: 5.0 + cornerf,
        apex_time: 6.5 + cornerf,
        exit_time: 8.25 + cornerf + lapf * 0.125,
        brake_point_distance: 200.0 * cornerf - 20.0,
        max_brake_pressure: 0.875,
        brake_duration: 1.25,
        entry_speed: 55.5,
        apex_speed: 28.25 + lapf,
        exit_speed: 40.5,
        min_speed: 27.75,
        entry_gear: 5,
        apex_gear: 2 + corner % 2,
        exit_gear: 3,
        trail_braking: (lap + corner) % 2 == 0,
        throttle_on_apex: 0.125,
        max_steering: 0.625,
        coasting_duration: 0.375,
        screenshot_brake_id: (corner == 1).then(|| format!("shot-brake-{lap}")),
        screenshot_turn_in_id: (corner == 1).then(|| format!("shot-turnin-{lap}")),
        screenshot_throttle_id: None,
        screenshot_exit_id: (corner == 2).then(|| format!("shot-exit-{lap}")),
        timestamp: t0().add_seconds(f64::from(lap * 30 + corner)),
    }
}

fn json(text: &str) -> Json {
    serde_json::from_str(text).unwrap()
}

const AMS2: &str = "Automobilista 2";
const RING: &str = "Testring";
const GP: &str = "GP";
const CAR: &str = "Formula Test";

const PULLED_SESSION: &str = r#"{"id": 9100, "track_name": "Cloudring", "track_variation": "Short", "car_name": "Cloud Car",
        "car_class": null, "session_type": "Race", "track_length": 2345.5, "started_at": "2020-03-01T10:00:00Z",
        "ended_at": "2020-03-01T10:30:00Z", "game_name": "Le Mans Ultimate", "weather_ambient_temp": 18.5,
        "weather_track_temp": null, "weather_rain_density": 0.5, "setup_brake_bias": 54.25, "setup_wing_front": 3,
        "setup_anti_lock": 2, "setup_traction_control": true, "setup_tyre_pressure_fl": 1.75, "setup_max_rpm": 9000,
        "setup_num_gears": 6, "client_session_id": "cloud-abc", "total_telemetry": 3, "total_laps": 2}"#;
const PULLED_TELEMETRY: &str = r#"[
        {"timestamp": "2020-03-01T10:00:01Z", "lap": 0, "lap_distance": 10.5, "current_sector": 1, "lap_invalidated": false,
         "position": 2, "lap_time": 1.25, "throttle": 1, "brake": 0, "steering": -0.125, "speed": 44.5, "rpm": 7000,
         "gear": 4, "fuel_level": 0.75, "world_pos_x": 1.5, "world_pos_y": 2.5, "world_pos_z": 3.5,
         "tyre_temp_fl": 80.5, "tyre_wear_rr": 0.02, "brake_temp_fl": 300, "oil_temp": 100, "crash_state": 0,
         "pit_mode": 1, "flag_colour": 0, "rain_density": 0.5, "wing_rear": 7.5},
        {"timestamp": "2020-03-01T10:00:02Z", "lap": 0, "lap_distance": 55.25, "lap_invalidated": true, "speed": 45.5,
         "gear": 5, "local_accel_x": 0.5, "orientation_y": 1.5, "tyre_pressure_fl": 170.5, "engine_damage": 0.25},
        {"timestamp": "2020-03-01T10:00:03Z", "lap": 1, "lap_distance": 99.75, "speed": 46.5, "gear": 5, "sector1_time": 20.5}]"#;
const PULLED_LAPS: &str = r#"[
        {"lap_number": 1, "lap_time": 81.25, "sector1": 20.5, "sector2": 30.25, "sector3": null, "valid": true, "timestamp": "2020-03-01T10:01:22Z"},
        {"lap_number": 2, "lap_time": 80.5, "valid": 0, "timestamp": "2020-03-01T10:02:43Z"}]"#;

fn prepare(server: i32, frames: Vec<SyncTelemetry>) -> TelemetryUploadBatch {
    TelemetryUploadBatch {
        server_id: server,
        key: format!("key-{server}-{}", frames[0].local_id),
        row_ids: frames.iter().map(|f| f.local_id).collect(),
        json: format!("{{\"n\":{}}}", frames.len()),
    }
}

fn script(store: &LocalTelemetryStore, w: &mut Vec<String>) {
    w.push("## script".to_string());
    // Settings
    store.save_coach_setting("coach_volume", "0.8").unwrap();
    store.save_coach_setting("coach_volume", "0.9").unwrap();
    store.save_coach_setting(GAME_DRIVER_NAME_SETTING, "Test Driver").unwrap();
    act(w, "coach_atomic", store.save_coach_settings_atomically(&[("jack_level", "3"), ("jack_mode", "calm")], true));
    act(w, "coach_atomic_plain", store.save_coach_settings_atomically(&[("jack_level", "4")], false));
    act(
        w,
        "experiment_atomic",
        store.save_experiment_settings_atomically(&[("experiment_share", "off"), ("experiment_queue", "[]")]),
    );

    // Session 1: practice on the test ring, five laps recorded
    let s1 = store
        .start_session(RING, CAR, "Practice", Some(GP), Some("F-Test"), 1000.0, Some(AMS2), Some(21.5), Some(30.25), Some(0.0), Some(3.5))
        .unwrap();
    dump(w, "s1", s1);
    store
        .update_session_setup(
            s1, 56.5, 1.6, 1.61, 1.5, 1.51, 3, 4, 5.5, 8.5, 110.0, 55.5, Some("Soft"), Some("Soft"), Some("Medium"), None,
            3.1, 3.2, 5.1, 5.2, 2, 12500.0, 7,
        )
        .unwrap();
    let lap_times: [f32; 5] = [30.5, 30.25, 30.0, 30.75, 31.0];
    let mut saved = Vec::new();
    for lap in 0..5 {
        for k in 0..60 {
            saved.push(store.save_telemetry(&frame(lap, k)).unwrap());
        }
        let time = lap_times[lap as usize];
        let sector = |value: f32| if lap == 3 { None } else { Some(value) };
        store.save_lap_time(lap + 1, time, sector(10.125), sector(10.25), sector(time - 20.375), lap != 2).unwrap();
        for corner in 1..=3 {
            store.save_corner_pass(&pass(s1, lap + 1, corner)).unwrap();
        }
    }
    dump(w, "save_telemetry.first", saved[0]);
    dump(w, "save_telemetry.last", saved[saved.len() - 1]);
    dump(w, "total_records", store.total_records());
    dump(w, "current_session_id", store.current_session_id());
    dump(w, "telemetry_rows_dropped", store.telemetry_rows_dropped());

    store
        .save_track_layout(&TrackLayout {
            track_name: RING.to_string(),
            track_variation: GP.to_string(),
            track_length: 1000.0,
            last_updated: t0(),
            laps_analyzed: 5,
            game_version: "1.6".to_string(),
            corners: vec![
                Corner {
                    corner_number: 1,
                    entry_distance: 200.0,
                    apex_distance: 250.0,
                    exit_distance: 300.0,
                    typical_brake_point: 180.0,
                    direction: "Left".to_string(),
                    corner_type: "Slow".to_string(),
                    corner_name: "Eén \"quote\"".to_string(),
                    is_overtaking_spot: true,
                },
                Corner {
                    corner_number: 2,
                    entry_distance: 450.0,
                    apex_distance: 500.0,
                    exit_distance: 550.5,
                    typical_brake_point: 430.25,
                    direction: "Left".to_string(),
                    corner_type: "Medium".to_string(),
                    ..Corner::default()
                },
            ],
        })
        .unwrap();
    let turn = |number: i32, start: f32, min_speed_kph: f32, segment_start: f32| TrackTurn {
        number,
        start,
        end: start + 100.0,
        apex: start + 50.0,
        left: true,
        angle_deg: 90.0,
        min_speed_kph,
        segment_start,
        ..TrackTurn::default()
    };
    let map = TrackCornerMap {
        track_length: 1000.0,
        turns: vec![turn(1, 200.0, 80.5, 100.0), turn(2, 450.0, 82.0, 300.0), turn(3, 700.0, 79.25, 550.0)],
        ..TrackCornerMap::default()
    };
    store.save_coach_track_map(AMS2, RING, GP, &map);
    store.save_coach_focus(AMS2, RING, GP, CAR, s1, 2, "ApexSlow", 2);
    dump(
        w,
        "focus_plan",
        store.save_coach_focus_plan(&[
            FocusPoint::new(s1, 2, "minimum_speed", Some("You lose most there")),
            FocusPoint::new(s1, 3, "line", None),
        ]),
    );
    dump(w, "focus_plan_unknown", store.save_coach_focus_plan(&[FocusPoint::new(s1, 1, "no_such_aspect", None)]));
    dump(w, "focus_plan_empty", store.save_coach_focus_plan(&[]));
    store.save_coach_note(s1, Some(4), Some(6), Some(20), Some("F-Test"), Some("wing +1"));
    store.save_coach_note(s1, None, None, None, None, None);
    let skills: Arc<BTreeMap<String, f32>> = Arc::new(
        [
            ("aggression", 0.75),
            ("avoidance_of_mistakes", 0.5),
            ("consistency", 0.625),
            ("defending", 0.25),
            ("qualifying_skill", 0.875),
            ("race_skill", 0.8125),
        ]
        .into_iter()
        .map(|(name, value)| (name.to_string(), value))
        .collect(),
    );
    let at = |seconds: f64| t0().add_seconds(seconds).unix_seconds();
    store
        .save_ai_lap(&AiLapRecord {
            session_id: s1,
            at_utc: at(31.0),
            session_type: "Race".to_string(),
            track: RING.to_string(),
            track_variation: GP.to_string(),
            driver_name: "A. Ivanov".to_string(),
            is_player: false,
            car_class: "F-Test".to_string(),
            car_name: CAR.to_string(),
            lap: 1,
            lap_time: 31.5,
            invalid: false,
            pit_lap: true,
            seen_whole: true,
            traffic: 0.25,
            position: 2,
            rain_density: 0.0,
            ambient_temp: 21.5,
            track_temp: 30.25,
            ai_file: Some("F-Test.xml".to_string()),
            ai_file_written_utc: Some(at(-86_400.0)),
            ai_ambiguous: true,
            skills: Some(skills.clone()),
        })
        .unwrap();
    store
        .save_ai_lap(&AiLapRecord {
            session_id: 0,
            at_utc: at(32.5),
            driver_name: "Player".to_string(),
            is_player: true,
            lap: 1,
            lap_time: 30.5,
            ..AiLapRecord::default()
        })
        .unwrap();
    store
        .save_ai_duel(&AiDuelRecord {
            session_id: s1,
            at_utc: at(62.0),
            track: RING.to_string(),
            track_variation: GP.to_string(),
            car_class: "F-Test".to_string(),
            lap: 2,
            attacker: "A. Ivanov".to_string(),
            defender: "B. Jones".to_string(),
            attacker_is_player: false,
            defender_is_player: false,
            gap_before: 0.4,
            gap_after: -0.2,
            attacker_lap_time: 30.9,
            defender_lap_time: 31.5,
            pit: false,
            invalid: true,
            attacker_file: Some("F-Test.xml".to_string()),
            defender_file: None,
            attacker_skills: Some(skills.clone()),
            defender_skills: None,
        })
        .unwrap();
    store
        .save_ai_duel(&AiDuelRecord {
            session_id: 0,
            at_utc: at(0.0),
            lap: 3,
            attacker: "Player".to_string(),
            defender: "A. Ivanov".to_string(),
            attacker_is_player: true,
            gap_before: 0.5,
            gap_after: 0.25,
            defender_skills: Some(skills.clone()),
            ..AiDuelRecord::default()
        })
        .unwrap();
    store
        .save_drift_run(&DriftRunRecord {
            external_ref: "drift-1".to_string(),
            session_id: s1,
            game_name: "BeamNG.drive".to_string(),
            track_name: "Drift Lot".to_string(),
            car_name: "Slider".to_string(),
            total_points: 12345.5,
            best_chain_points: 4000.25,
            chains_banked: 7,
            chains_lost: 2,
            transitions: 15,
            spins: 1,
            hits: 3,
            drift_seconds: 88.5,
            duration_seconds: 240.25,
            average_angle: 32.5,
            max_angle: 71.25,
            max_speed_kmh: 130.5,
            bonus_points: 500.0,
            near_misses: 4,
            full_360s: 1,
            tandem_seconds: 12.5,
            closest_wall: 0.35,
            parts_lost: 2,
            crashes: 1,
            damage_points: 150.5,
            started_at_utc: t0(),
        })
        .unwrap();
    store
        .save_drift_run(&DriftRunRecord {
            external_ref: "drift-2".to_string(),
            game_name: "Assetto Corsa".to_string(),
            track_name: "Drift Lot".to_string(),
            car_name: "Slider".to_string(),
            total_points: 10.0,
            started_at_utc: t0().add_seconds(1.0),
            ..DriftRunRecord::default()
        })
        .unwrap();
    store
        .save_destruction_run(&DestructionRunRecord {
            external_ref: "wreck-1".to_string(),
            session_id: s1,
            game_name: "BeamNG.drive".to_string(),
            track_name: "Arena".to_string(),
            car_name: "Banger".to_string(),
            destruction_points: 900.5,
            style_points: 300.25,
            best_combo_points: 120.0,
            tricks: 5,
            jumps: 2,
            flips: 1,
            rolls: 3,
            parts_lost: 9,
            crushes: 1,
            damage_dealt: 55.5,
            cars_wrecked: 2,
            rollovers: 1,
            longest_air: 2.5,
            highest_air: 4.25,
            max_destruction: 0.875,
            duration_seconds: 181.5,
            started_at_utc: t0(),
        })
        .unwrap();
    store
        .save_destruction_run(&DestructionRunRecord {
            external_ref: "wreck-2".to_string(),
            game_name: "BeamNG.drive".to_string(),
            track_name: "Arena".to_string(),
            car_name: "Banger".to_string(),
            destruction_points: 100.0,
            style_points: 50.0,
            started_at_utc: t0(),
            ..DestructionRunRecord::default()
        })
        .unwrap();
    store
        .save_rally_stage(&RallyStageRecord {
            external_ref: "stage-1".to_string(),
            session_id: s1,
            game_name: "DiRT Rally 2.0".to_string(),
            track_name: "Forest".to_string(),
            car_name: "Group B".to_string(),
            stage_time: 245.5,
            distance: 6100.5,
            stage_length: 6200.0,
            average_speed_kmh: 91.25,
            top_speed_kmh: 170.5,
            hits: 2,
            worst_condition: 3,
            game_timed: true,
            splits: vec![60.5, 121.25, 183.0],
            started_at_utc: t0(),
        })
        .unwrap();
    store
        .save_rally_stage(&RallyStageRecord {
            external_ref: "stage-2".to_string(),
            game_name: "DiRT Rally 2.0".to_string(),
            track_name: "Forest".to_string(),
            car_name: "Group B".to_string(),
            stage_time: 250.25,
            distance: 6100.0,
            started_at_utc: t0().add_seconds(5.0),
            ..RallyStageRecord::default()
        })
        .unwrap();
    store.end_session().unwrap();

    // Session 2: the same circuit in another game
    let s2 = store
        .start_session(RING, "GT Test", "Race", None, None, 1010.0, Some("Assetto Corsa"), None, None, None, None)
        .unwrap();
    dump(w, "s2", s2);
    for k in 0..12 {
        store.save_telemetry(&frame(0, k)).unwrap();
    }
    store.save_lap_time(1, 33.5, None, None, None, true).unwrap();
    store.save_lap_time(2, 32.25, Some(11.0), Some(11.0), Some(10.25), true).unwrap();
    store.save_coach_note(s2, Some(1), Some(2), Some(12), Some(""), Some(""));
    store.end_session().unwrap();

    // Session 3: a race on the test ring with the same car, wet
    let s3 = store
        .start_session(RING, CAR, "Race", Some(GP), Some("F-Test"), 1000.0, Some(AMS2), Some(15.0), Some(17.5), Some(0.75), Some(9.5))
        .unwrap();
    dump(w, "s3", s3);
    store
        .update_session_setup(
            s3, 55.0, 1.6, 1.6, 1.5, 1.5, 0, 0, 6.0, 9.0, 110.0, 80.0, None, None, None, None, 3.0, 3.0, 5.0, 5.0, 0,
            12500.0, 7,
        )
        .unwrap();
    for k in 0..6 {
        store.save_telemetry(&frame(0, k)).unwrap();
    }
    store.save_lap_time(1, 36.5, Some(12.0), Some(12.25), Some(12.25), true).unwrap();
    store.end_session().unwrap();

    // Session 4: goes again
    let s4 = store.start_session("Gone", "Gone Car", "Practice", None, None, 0.0, None, None, None, None, None).unwrap();
    dump(w, "s4", s4);
    store.save_telemetry(&frame(0, 0)).unwrap();
    store.save_lap_time(1, 99.0, None, None, None, false).unwrap();
    store.save_corner_pass(&pass(s4, 1, 1)).unwrap();
    act(w, "delete_recording", store.delete_session(s4));
    store.end_session().unwrap();
    act(w, "delete_session", store.delete_session(s4));
    act(w, "delete_session_none", store.delete_session(0));

    // Language packs and the player's own lines
    let line = |coach: &str, trigger: &str, variant: i32, text: &str, is_static: bool, has_audio: bool, audio: Option<&str>| {
        CoachingTranslation {
            coach: coach.to_string(),
            trigger_type: trigger.to_string(),
            variant_index: variant,
            text: text.to_string(),
            is_static,
            has_audio,
            audio_filename: audio.map(str::to_string),
        }
    };
    store
        .save_translations(
            "nl",
            &[
                line("jack", "brake_late", 0, "Rem later", false, true, Some("jack_brake_late_0.ogg")),
                line("jack", "brake_late", 1, "Later remmen", false, false, None),
                line("carlo", "fuel_low", 0, "Brandstof laag: {laps} ronden", true, false, None),
            ],
        )
        .unwrap();
    store.save_translations("de", &[line("fred", "start", 0, "Los geht's", true, true, Some("fred_start_0.ogg"))]).unwrap();
    store.set_language_pack_version("nl", 7, 2).unwrap();
    store.set_language_pack_version("de", 3, 0).unwrap();
    store.set_language_pack_version("fr", 1, 0).unwrap();
    store.delete_language_pack("fr").unwrap();
    store.save_custom_response("jack", "brake_late", "nl", "Eigen tekst");
    store.save_custom_response("jack", "brake_late", "nl", "Eigen tekst 2");
    store.save_custom_response("carlo", "fuel_low", "nl", "Tanken!");
    store.save_custom_response("fred", "start", "en", "Go go go");

    // The sync: what is waiting, then one session up
    call(w, "sync.unsynced_sessions", store.get_unsynced_sessions());
    call(w, "sync.stats", store.get_sync_stats());
    store.mark_session_synced(s1, 9001).unwrap();
    store.store_server_session_id(s2, 9002).unwrap();
    call(w, "sync.partial", store.get_partial_synced_sessions());
    call(w, "sync.unsynced_telemetry", store.get_unsynced_telemetry(s1, 3));
    let batch = store.get_telemetry_upload_batch(s1, 9001, 250, prepare).unwrap();
    dump(w, "sync.batch", batch.clone());
    call(w, "sync.batch_again", store.get_telemetry_upload_batch(s1, 9001, 10, prepare));
    call(w, "sync.pending", store.has_pending_telemetry_batches());
    let batch = batch.expect("frames to upload");
    act(w, "sync.complete", store.complete_telemetry_upload_batch(s1, &batch));
    act(w, "sync.complete_twice", store.complete_telemetry_upload_batch(s1, &batch));
    call(w, "sync.batch_stale", store.get_telemetry_upload_batch(s1, 9001, 20, prepare));
    call(w, "sync.batch_other_server", store.get_telemetry_upload_batch(s1, 9009, 20, prepare));
    let rest = store.get_unsynced_telemetry(s1, 5000).unwrap();
    dump(w, "sync.rest", rest.len());
    store.mark_telemetry_synced(&rest.iter().map(|f| f.local_id).collect::<Vec<_>>()).unwrap();
    call(w, "sync.sessions_laps", store.get_sessions_with_unsynced_lap_times());
    let laps = store.get_unsynced_lap_times(s1).unwrap();
    dump(w, "sync.unsynced_laps", laps.clone());
    store.mark_lap_times_synced(&laps.iter().map(|l| l.local_id).collect::<Vec<_>>()).unwrap();
    call(w, "sync.sessions_passes", store.get_sessions_with_unsynced_corner_passes());
    let passes = store.get_unsynced_corner_passes(s1, 4).unwrap();
    dump(w, "sync.unsynced_passes", passes.clone());
    store.mark_corner_passes_synced(&passes.iter().map(|p| p.0).collect::<Vec<_>>()).unwrap();
    call(w, "sync.unsynced_passes_left", store.get_unsynced_corner_passes(s1, 100).map(|p| p.len()));
    store.mark_all_corner_passes_synced(s1).unwrap();
    call(w, "sync.ready", store.get_ready_upload_completions());
    act(w, "sync.completion_sent", store.mark_upload_completion_sent(s1, 9001));
    call(w, "sync.ready_after", store.get_ready_upload_completions());
    call(w, "sync.unsynced_settings", store.get_unsynced_coach_settings());
    store.mark_coach_settings_synced(&["coach_volume".to_string(), "jack_mode".to_string()]).unwrap();
    store.mark_custom_responses_synced("nl");
    let drifts = store.get_unsynced_drift_runs().unwrap();
    dump(w, "sync.drifts", drifts.clone());
    for run in &drifts {
        payload(w, &format!("sync.drift_payload.{}", run.external_ref), &run.to_upload_payload());
    }
    store.mark_drift_run_synced("drift-1").unwrap();
    let wrecks = store.get_unsynced_destruction_runs().unwrap();
    dump(w, "sync.wrecks", wrecks.clone());
    for run in &wrecks {
        payload(w, &format!("sync.wreck_payload.{}", run.external_ref), &run.to_upload_payload());
    }
    store.mark_destruction_run_synced("wreck-2").unwrap();
    let stages = store.get_unsynced_rally_stages().unwrap();
    dump(w, "sync.stages", stages.clone());
    for stage in &stages {
        payload(w, &format!("sync.stage_payload.{}", stage.external_ref), &stage.to_upload_payload());
    }
    store.mark_rally_stage_synced("stage-1").unwrap();

    // The download: a session of the server, its frames and laps
    let pulled = json(PULLED_SESSION);
    call(w, "pull.prepare_new", store.prepare_session_pull(&pulled));
    let cloud = store.get_local_session_id_by_server_id(9100).unwrap();
    dump(w, "pull.local", cloud);
    call(w, "pull.state", store.get_cloud_download_state(cloud));
    call(w, "pull.state_none", store.get_cloud_download_state(4242));
    call(w, "pull.incomplete", store.get_incomplete_download_count());
    act(w, "pull.telemetry_wrong_offset", store.insert_pulled_telemetry(cloud, &json(PULLED_TELEMETRY), Some(5), Some(77)));
    act(w, "pull.telemetry", store.insert_pulled_telemetry(cloud, &json(PULLED_TELEMETRY), Some(0), Some(77)));
    call(w, "pull.offset", store.get_pull_offset(cloud));
    call(w, "pull.prepare_partial", store.prepare_session_pull(&pulled));
    act(w, "pull.laps_index", store.insert_pulled_lap_times(cloud, &json(PULLED_LAPS), false, true));
    act(w, "pull.laps", store.insert_pulled_lap_times(cloud, &json(PULLED_LAPS), true, false));
    call(w, "pull.prepare_complete", store.prepare_session_pull(&pulled));
    call(w, "pull.refresh_known", store.refresh_cloud_session_metadata(&json(r#"{"id": 9100, "total_telemetry": 2}"#)));
    call(w, "pull.refresh_local", store.refresh_cloud_session_metadata(&json(r#"{"id": 9001, "total_telemetry": 999999}"#)));
    call(
        w,
        "pull.refresh_new",
        store.refresh_cloud_session_metadata(&json(
            r#"{"id": 9200, "track_name": "Index Only", "car_name": "Car", "session_type": "Practice", "started_at": "2020-04-01T08:00:00Z"}"#,
        )),
    );
    call(
        w,
        "pull.insert",
        store.insert_pulled_session(&json(r#"{"id": 9300, "track_name": 12, "car_name": "Car", "track_length": "long"}"#)),
    );
    call(w, "pull.prepare_local", store.prepare_session_pull(&json(r#"{"id": 9001}"#)));
    call(w, "pull.prepare_bad", store.prepare_session_pull(&json(r#"{"name": 1}"#)));
    act(w, "forget_server_copy", store.forget_server_copy(s2));

    // A new session, left open: the reads below see it as the one being recorded
    let s5 = store
        .start_session(RING, CAR, "Practice", Some(GP), Some("F-Test"), 1000.0, Some(AMS2), Some(22.0), Some(31.0), Some(0.0), Some(1.0))
        .unwrap();
    dump(w, "s5", s5);
    for k in 0..4 {
        store.save_telemetry(&frame(0, k)).unwrap();
    }
    store.save_lap_time(1, 29.75, Some(9.75), Some(10.0), Some(10.0), true).unwrap();
    for corner in 1..=2 {
        store.save_corner_pass(&pass(s5, 1, corner)).unwrap();
    }
    store.save_corner_pass(&pass(s5, 2, 1)).unwrap();
}

fn reads(store: &LocalTelemetryStore, w: &mut Vec<String>) {
    let never = || false;
    dump(w, "is_initialized", store.is_initialized());
    dump(w, "current_session_id", store.current_session_id());
    dump(w, "total_records", store.total_records());
    dump(w, "last_init_error", store.last_init_error());
    let path = store.get_database_path();
    dump(w, "database_path", Path::new(&path).file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default());
    dump(w, "database_size_positive", store.get_database_size() > 0);
    call(w, "all_sessions", store.get_all_sessions());
    call(w, "unsynced_sessions", store.get_unsynced_sessions());
    call(w, "partial_synced", store.get_partial_synced_sessions());
    call(w, "unsynced_session_count", store.get_unsynced_session_count());
    call(w, "unsynced_telemetry_count", store.get_unsynced_telemetry_count());
    call(w, "unsynced_lap_time_count", store.get_unsynced_lap_time_count());
    call(w, "sync_stats", store.get_sync_stats());
    call(w, "all_server_session_ids", store.get_all_server_session_ids());
    call(w, "sessions_unsynced_laps", store.get_sessions_with_unsynced_lap_times());
    call(w, "sessions_unsynced_passes", store.get_sessions_with_unsynced_corner_passes());
    call(w, "unsynced_coach_settings", store.get_unsynced_coach_settings());
    call(w, "unsynced_coach_settings_count", store.get_unsynced_coach_settings_count());
    call(w, "incomplete_downloads", store.get_incomplete_download_count());
    call(w, "ready_completions", store.get_ready_upload_completions());
    call(w, "pending_batches", store.has_pending_telemetry_batches());
    call(w, "unsynced_drifts", store.get_unsynced_drift_runs());
    call(w, "unsynced_wrecks", store.get_unsynced_destruction_runs());
    call(w, "unsynced_stages", store.get_unsynced_rally_stages());
    call(w, "best_destruction", store.get_best_destruction_total("Arena", "BeamNG.drive"));
    call(w, "best_destruction_none", store.get_best_destruction_total("Nowhere", "BeamNG.drive"));
    call(w, "best_stage", store.get_best_rally_stage("DiRT Rally 2.0", "Forest"));
    call(w, "best_stage_none", store.get_best_rally_stage("DiRT Rally 2.0", "Nowhere"));
    for session in 1..=8 {
        call(w, &format!("session[{session}].unsynced_telemetry"), store.get_unsynced_telemetry(session, 2));
        call(w, &format!("session[{session}].unsynced_laps"), store.get_unsynced_lap_times(session));
        call(w, &format!("session[{session}].unsynced_passes"), store.get_unsynced_corner_passes(session, 2));
        call(w, &format!("session[{session}].lap_times"), store.get_lap_times_for_session(session));
        call(w, &format!("session[{session}].server_id"), store.get_server_session_id(session));
        call(w, &format!("session[{session}].pull_offset"), store.get_pull_offset(session));
        call(w, &format!("session[{session}].cloud_state"), store.get_cloud_download_state(session));
        dump(w, &format!("session[{session}].car"), store.get_session_car(session));
        dump(w, &format!("session[{session}].track_info"), store.get_session_track_info(session));
        let samples = store.read_coach_samples(session);
        let first: Vec<CoachSample> = samples.iter().take(3).cloned().collect();
        let last: Vec<CoachSample> = samples.iter().skip(samples.len().saturating_sub(2)).cloned().collect();
        dump(w, &format!("session[{session}].coach_samples"), (samples.len(), first, last));
        let points = store.get_lap_positions_local(session, 2, None);
        let first: Vec<LocalLapPositionPoint> = points.iter().take(2).cloned().collect();
        dump(w, &format!("session[{session}].lap_positions"), (points.len(), first));
        dump(w, &format!("session[{session}].lap_positions_timed"), store.get_lap_positions_local(session, 1, Some(30.5)).len());
    }
    for server in [9001, 9002, 9100, 9200, 1] {
        call(w, &format!("server[{server}].local"), store.get_local_session_id_by_server_id(server));
        dump(w, &format!("server[{server}].local_for_server"), store.local_session_id_for_server(server));
        call(w, &format!("server[{server}].lap_count"), store.get_lap_count_by_server_id(server));
    }
    call(w, "all_time_best", store.get_all_time_best_lap(RING, CAR));
    call(w, "all_time_best_none", store.get_all_time_best_lap(RING, "No Car"));
    dump(w, "pb_trace", store.get_personal_best_trace(AMS2, RING, CAR, 1000.0));
    dump(w, "pb_trace_other_game", store.get_personal_best_trace("Assetto Corsa", RING, "GT Test", 1010.0));
    call(w, "pb_trace_layout", store.get_personal_best_trace_for_layout(AMS2, RING, Some(GP), CAR, 1000.0, &never));
    call(w, "pb_trace_layout_blank", store.get_personal_best_trace_for_layout(AMS2, RING, Some(""), CAR, 1000.0, &never));
    call(w, "pb_trace_layout_length", store.get_personal_best_trace_for_layout(AMS2, RING, Some(GP), CAR, 1100.0, &never));
    dump(
        w,
        "known_delta_circuit",
        vec![
            known_delta_circuit(Some(AMS2), Some(RING), Some(GP), Some(CAR), 1000.0),
            known_delta_circuit(Some(AMS2), Some(RING), Some(" "), Some(CAR), 1000.0),
            known_delta_circuit(Some("Assetto Corsa"), Some(RING), None, Some(CAR), 1000.0),
            known_delta_circuit(None, Some(RING), Some(GP), Some(CAR), 1000.0),
            known_delta_circuit(Some("RR"), Some(RING), Some(""), Some(CAR), 1000.0),
            known_delta_circuit(Some(AMS2), Some(RING), Some(GP), Some(CAR), f32::NAN),
        ],
    );
    call(w, "track_layout", store.load_track_layout(RING, GP));
    call(w, "track_layout_none", store.load_track_layout(RING, "Other"));
    for corner in 1..=3 {
        call(w, &format!("corner_passes[{corner}]"), store.get_corner_passes(corner, 3));
    }
    call(w, "corner_passes_session", store.get_corner_passes_for_session(RING, 2));
    call(w, "coach_setting", store.get_coach_setting("coach_volume"));
    call(w, "coach_setting_atomic", store.get_coach_setting("jack_level"));
    call(w, "coach_setting_experiment", store.get_coach_setting("experiment_queue"));
    call(w, "coach_setting_none", store.get_coach_setting("no_such_setting"));
    call(w, "translations_nl", store.get_translations("nl"));
    call(w, "translations_none", store.get_translations("ko"));
    for lang in ["nl", "de", "fr", "ko"] {
        call(w, &format!("pack_version[{lang}]"), store.get_language_pack_version(lang));
    }
    call(w, "cached_packs", store.get_cached_language_packs());
    dump(w, "custom_responses_nl", store.get_custom_responses("nl"));
    dump(w, "custom_responses_en", store.get_custom_responses("en"));
    dump(w, "distinct_tracks", store.get_distinct_tracks());
    dump(w, "cars_for_track", store.get_cars_for_track(RING));
    dump(w, "best_lap_track_car", store.get_best_lap_for_track_car(RING, CAR));
    dump(w, "best_lap_track_car_none", store.get_best_lap_for_track_car("Nowhere", CAR));
    dump(w, "all_laps_for_track", store.get_all_laps_for_track(RING, None));
    dump(w, "all_laps_for_track_gp", store.get_all_laps_for_track(RING, Some(GP)));
    dump(w, "screenshot_ids", store.get_screenshot_ids());
    dump(w, "coach_track_map", store.load_coach_track_map(AMS2, RING, GP));
    dump(w, "coach_track_map_none", store.load_coach_track_map(AMS2, RING, "Other"));
    dump(w, "coach_track_map_same_length", store.load_coach_track_map_same_length("Assetto Corsa", RING, "", 1004.0));
    dump(w, "coach_track_map_other_length", store.load_coach_track_map_same_length("Assetto Corsa", RING, "", 1500.0));
    dump(w, "coach_history", store.get_coach_history_sessions(AMS2, RING, GP, Some(CAR), 0, 5, None));
    dump(w, "coach_history_any_car", store.get_coach_history_sessions(AMS2, RING, GP, None, 1, 5, None));
    dump(w, "coach_history_wet", store.get_coach_history_sessions(AMS2, RING, GP, Some(CAR), 0, 5, Some(true)));
    dump(w, "coach_history_dry", store.get_coach_history_sessions(AMS2, RING, GP, Some(CAR), 0, 5, Some(false)));
    dump(w, "focus_plan", store.get_coach_focus_plan(AMS2, RING, GP, CAR, 99));
    dump(w, "focus_plan_before", store.get_coach_focus_plan(AMS2, RING, GP, CAR, 1));
    dump(w, "focus_turn", store.get_coach_focus_turn(AMS2, RING, GP, CAR, 0));
    dump(w, "focus_turn_excluded", store.get_coach_focus_turn(AMS2, RING, GP, CAR, 1));
    dump(w, "practice_bests", store.get_recent_practice_bests(AMS2, RING, GP, CAR, 0, 5, None));
    dump(w, "practice_bests_dry", store.get_recent_practice_bests(AMS2, RING, GP, CAR, 3, 5, Some(false)));
    dump(w, "session_memories", store.get_session_memories(AMS2, RING, GP, 0, MEMORY_SESSIONS));
    dump(w, "session_memories_before", store.get_session_memories(AMS2, RING, GP, 3, 1));
    dump(w, "other_game_memories", store.get_other_game_memories(AMS2, RING, GP, 1000.0, 0, 4));
    dump(w, "other_game_memories_ac", store.get_other_game_memories("Assetto Corsa", RING, "", 1010.0, 0, 4));
    dump(w, "welcome", store.read_welcome_facts(Some("André")));
    let shape = store.load_driven_track_shape(AMS2, RING, GP);
    dump(
        w,
        "driven_shape",
        shape.map(|s| (s.track_length, s.points.len(), s.points.iter().take(2).cloned().collect::<Vec<_>>())),
    );
    dump(
        w,
        "driven_shape_none",
        store.load_driven_track_shape("Assetto Corsa", RING, "").map(|s| (s.track_length, s.points.len())),
    );
    dump(w, "carlo_history", store.load_carlo_history(AMS2, RING, CAR, 0));
    dump(w, "carlo_history_none", store.load_carlo_history(AMS2, RING, "No Car", 0));
}

// ── The tests ───────────────────────────────────────────────────────────────

#[test]
fn the_store_is_send_and_sync() {
    fn check<T: Send + Sync>() {}
    check::<LocalTelemetryStore>();
}

#[test]
fn a_new_database_has_the_schema_of_the_csharp_store() {
    let folder = TempFolder::new("schema");
    let store = LocalTelemetryStore::new();
    assert!(store.initialize(Some(&folder.text())), "{:?}", store.last_init_error());
    store.dispose();
    assert_same_lines("schema", &golden("schema.txt"), &schema_lines(&folder.db()));
}

#[test]
fn the_script_writes_what_the_csharp_store_writes_and_reads_it_back_the_same() {
    let folder = TempFolder::new("data");
    let mut w = Vec::new();
    {
        let store = LocalTelemetryStore::new();
        assert!(store.initialize(Some(&folder.text())), "{:?}", store.last_init_error());
        script(&store, &mut w);
        w.push("## reads while recording".to_string());
        reads(&store, &mut w);
        store.dispose();
    }
    w.extend(table_lines(&folder.db()));
    assert_same_lines("data", &without_timing(&golden("data.txt")), &without_timing(&w));

    // Opened again, as the C# generator does before it reads
    let store = LocalTelemetryStore::new();
    assert!(store.initialize(Some(&folder.text())), "{:?}", store.last_init_error());
    let mut r = Vec::new();
    reads(&store, &mut r);
    store.dispose();
    assert_same_lines("reads", &without_timing(&golden("reads.txt")), &without_timing(&r));
}

#[test]
fn the_database_the_csharp_store_wrote_reads_the_same() {
    let folder = TempFolder::new("csharp-db");
    std::fs::copy(testdata("telemetry.db"), folder.db()).unwrap();
    let before = table_lines(&folder.db());
    let store = LocalTelemetryStore::new();
    assert!(store.initialize(Some(&folder.text())), "{:?}", store.last_init_error());
    let mut r = Vec::new();
    reads(&store, &mut r);
    store.dispose();
    assert_same_lines("reads of the C# database", &golden("reads.txt"), &r);

    // Opening it changed nothing but the end of the recording that was left open (as the C# store does too)
    let after = table_lines(&folder.db());
    let changed: Vec<usize> = (0..before.len().max(after.len())).filter(|i| before.get(*i) != after.get(*i)).collect();
    assert_eq!(changed.len(), 1, "lines changed by opening: {changed:?}");
    assert!(before[changed[0]].starts_with("id=i:8|"), "{}", before[changed[0]]);
    // ... and not the schema: what a new database has, and the table of the player's own lines, which is made when
    // the first one is saved
    let schema: Vec<String> =
        schema_lines(&folder.db()).into_iter().filter(|line| !line.contains("|custom_responses|")).collect();
    assert_same_lines("schema of the C# database after opening", &golden("schema.txt"), &schema);
}

#[test]
fn an_old_database_gets_its_missing_columns_and_keeps_its_rows() {
    let folder = TempFolder::new("migrate");
    {
        let conn = Connection::open(folder.db()).unwrap();
        conn.execute_batch(
            "CREATE TABLE sessions (id INTEGER PRIMARY KEY AUTOINCREMENT, track TEXT NOT NULL, car TEXT NOT NULL,
                 session_type TEXT NOT NULL, started_at TEXT NOT NULL, ended_at TEXT, synced INTEGER DEFAULT 0, server_id INTEGER);
             CREATE TABLE telemetry (id INTEGER PRIMARY KEY AUTOINCREMENT, session_id INTEGER NOT NULL, timestamp TEXT NOT NULL,
                 lap INTEGER, lap_distance REAL, speed REAL, synced INTEGER DEFAULT 0);
             CREATE TABLE lap_times (id INTEGER PRIMARY KEY AUTOINCREMENT, session_id INTEGER NOT NULL, lap_number INTEGER NOT NULL,
                 lap_time REAL NOT NULL, timestamp TEXT NOT NULL, synced INTEGER DEFAULT 0);
             INSERT INTO sessions (track, car, session_type, started_at) VALUES ('Old Track', 'Old Car', 'Practice', '2020-01-01T10:00:00.0000000Z');
             INSERT INTO telemetry (session_id, timestamp, lap, lap_distance, speed) VALUES (1, '2020-01-01T10:00:01.0000000Z', 0, 12.5, 40.0);
             INSERT INTO lap_times (session_id, lap_number, lap_time, timestamp) VALUES (1, 1, 91.5, '2020-01-01T10:01:32.0000000Z');",
        )
        .unwrap();
    }
    let store = LocalTelemetryStore::new();
    assert!(store.initialize(Some(&folder.text())), "{:?}", store.last_init_error());
    let sessions = store.get_all_sessions().unwrap();
    assert_eq!(sessions.len(), 1);
    assert_eq!((sessions[0].track.as_str(), sessions[0].record_count), ("Old Track", 1));
    assert!(sessions[0].ended_at.is_none(), "a session from before the app knew where a session came from is left as it is");
    assert_eq!(store.get_lap_times_for_session(1).unwrap()[0].lap_time, 91.5);
    assert_eq!(store.get_unsynced_sessions().unwrap()[0].client_session_id.len(), 32);
    // It records on
    let id = store.start_session("New", "Car", "Race", None, None, 0.0, None, None, None, None, None).unwrap();
    assert_eq!(id, 2);
    let saved = store.save_telemetry(&frame(0, 1)).unwrap();
    assert!(saved > 0);
    store.dispose();
    let db = open_read_only(&folder.db());
    let signal = |id| db.query_row("SELECT ffb_raw FROM telemetry WHERE id = ?1", [id], |r| r.get::<_, Option<f64>>(0)).unwrap();
    assert_eq!(signal(1), None);
    assert_eq!(signal(saved), Some(-0.75));

    // Every column of a new database is there
    let fresh = TempFolder::new("migrate-fresh");
    let new_store = LocalTelemetryStore::new();
    assert!(new_store.initialize(Some(&fresh.text())));
    new_store.dispose();
    let columns = |db: &Path| -> Vec<String> {
        let conn = open_read_only(db);
        let mut all = Vec::new();
        for table in ["sessions", "telemetry", "lap_times"] {
            let mut stmt = conn.prepare(&format!("SELECT name FROM pragma_table_info('{table}')")).unwrap();
            let mut names: Vec<String> = stmt.query_map([], |r| r.get(0)).unwrap().map(Result::unwrap).collect();
            names.sort();
            all.extend(names.into_iter().map(|n| format!("{table}.{n}")));
        }
        all
    };
    assert_eq!(columns(&folder.db()), columns(&fresh.db()));
}

#[test]
fn old_telemetry_is_trimmed_to_the_fastest_lap() {
    use super::telemetry_retention::{run, KEEP_DAYS};
    let folder = TempFolder::new("retention");
    std::fs::copy(testdata("telemetry.db"), folder.db()).unwrap();
    let db = folder.db().to_string_lossy().into_owned();
    // Read from the copy: opening a database with a write-ahead log leaves files next to it, and testdata stays as it is
    let untouched = table_lines(&folder.db());
    // Everything from before 2023 goes: the three sessions that came from the server (2020, or without a date). The
    // sessions the script recorded are of the day the C# database was made.
    assert_eq!(KEEP_DAYS, 30);
    let keep_days = (DateTime::utc_now().seconds_since(&DateTime::utc_ymd_hms(2023, 1, 1, 0, 0, 0)) / 86_400.0) as i32;
    let dry = run(&db, false, keep_days, true, None, None).unwrap();
    assert_eq!((dry.sessions, dry.waiting_for_sync), (3, 0), "{dry:?}");
    assert_eq!(table_lines(&folder.db()), untouched, "a dry run changes nothing");
    let done = run(&db, true, keep_days, true, Some(&|_| {}), Some(&|| true)).unwrap();
    assert_eq!((done.sessions, done.rows, done.kept_laps), (dry.sessions, dry.rows, dry.kept_laps));
    let conn = open_read_only(&folder.db());
    let left: i64 = conn.query_row("SELECT COUNT(*) FROM telemetry WHERE session_id = 5", [], |r| r.get(0)).unwrap();
    let marked: i64 =
        conn.query_row("SELECT COUNT(*) FROM sessions WHERE telemetry_trimmed_at IS NOT NULL", [], |r| r.get(0)).unwrap();
    assert_eq!(marked, 3);
    assert_eq!(left, 3 - done.rows);
    // A second run finds nothing more
    drop(conn);
    assert_eq!(run(&db, true, keep_days, false, None, None).unwrap().sessions, 0);
}

/// The owner's own database, read only on a copy: `PITCREW_REAL_DB_COPY` is the folder of the copy (never the live
/// one: opening migrates). Prints what `tools/delta-sim --store` prints, to lay next to it.
#[test]
#[ignore = "needs a copy of a real database: set PITCREW_REAL_DB_COPY and PITCREW_REAL_SESSIONS"]
fn the_personal_best_of_real_sessions() {
    let Ok(folder) = std::env::var("PITCREW_REAL_DB_COPY") else { return };
    let ids: Vec<i32> = std::env::var("PITCREW_REAL_SESSIONS")
        .unwrap_or_default()
        .split(',')
        .filter_map(|id| id.trim().parse().ok())
        .take(64)
        .collect();
    let store = LocalTelemetryStore::open_for_reading(&Path::new(&folder).join("telemetry.db").to_string_lossy()).unwrap();
    let conn = store.create_read_connection().unwrap();
    for id in ids {
        let row = conn.query_row(
            "select track, car, coalesce(game_name, ''), track_length from sessions where id = ?1",
            [id],
            |r| Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?, r.get::<_, String>(2)?, r.get::<_, f64>(3)? as f32)),
        );
        let Ok((track, car, game, length)) = row else { continue };
        let pb = store.get_personal_best_trace(&game, &track, &car, length);
        let shown = |value: Option<String>| value.unwrap_or_default();
        println!(
            "session {id} {game} / {track} / {car}: personal best trace {} ({} points, {}..{} m, gap {})",
            shown(pb.as_ref().map(|p| format!("{:.3}", p.lap_time()))),
            shown(pb.as_ref().map(|p| p.count().to_string())),
            shown(pb.as_ref().map(|p| format!("{:.0}", p.start_distance()))),
            shown(pb.as_ref().map(|p| format!("{:.0}", p.end_distance()))),
            shown(pb.as_ref().map(|p| if p.has_gap() { "True" } else { "False" }.to_string())),
        );
    }
}
