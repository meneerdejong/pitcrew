//! Port of `LocalTelemetryStore.cs`.
//!
//! Local SQLite storage for telemetry data. Data is stored locally first, then synced to server on user request.
//! Stores complete AMS2 shared memory data for coaching analysis.
//!
//! The C# class has no lock of its own: the app calls it from the UI thread and gives the downloads a gate. Here the
//! writer's connection and the fields beside it sit in one mutex, taken for the length of one public method, so the
//! store is `Send + Sync`. Methods that read on a connection of their own (`create_read_connection`) take the mutex
//! only to learn the path.
//!
//! What the C# lets throw comes back as `StoreResult`; where it catches and logs, so does this.

use super::corner_models::{Corner, CornerPassData, TrackLayout};
use super::dotnet::{
    convert_to_f64, convert_to_i32, debug_line, exec, exec_cached, p, query, query_first, scalar, transaction,
    DateTime, MdsRow, Params, SdsRow, StoreError, StoreResult,
};
use super::local_telemetry_database::{create_connection, prepare, DEFAULT_TIMEOUT_SECONDS};
use super::schema::{crlf, CUSTOM_RESPONSES_SCHEMA, MAIN_SCHEMA, RATINGS_SCHEMA};
use super::telemetry_models::{
    get_float, get_int, read_sync_telemetry, CoachingTranslation, LocalLapPositionPoint, SessionInfo, SyncLapTime,
    SyncSession, SyncStats, SyncTelemetry, TelemetryRecord, TrackLapInfo,
};
use crate::logging::app_log::writable_profile_folder;
use pitcrew_core::championship::json;
use pitcrew_core::timing::LapTrace;
use rusqlite::types::Value;
use rusqlite::{Connection, Row};
use serde_json::Value as Json;
use std::collections::{HashMap, HashSet};
use std::path::Path;
use std::sync::{Mutex, MutexGuard};
use std::time::Duration;

const MAX_HELD_TELEMETRY: usize = 1200;
/// `BusyBackOff`, in seconds.
const BUSY_BACK_OFF: f64 = 2.0;

// Verschil tussen de hoogste lap_time van de juiste telemetry-ronde en de gemeten
// rondetijd: op echte sessies p95 ~0,06 s, p99 ~0,22 s. Buurrondes liggen vaak ook
// binnen 0,5 s, dus de duur beslist niet: lap_number - 1 blijft de regel, en we wijken
// alleen af als die duidelijk niet past en lap_number zelf vrijwel exact.
// (The difference between the highest lap_time of the right telemetry lap and the measured lap time: the duration
// does not decide, lap_number - 1 stays the rule.)
const LAP_DURATION_MISMATCH: f64 = 0.5;
const LAP_DURATION_EXACT: f64 = 0.1;

/// The writer and the fields of the C# class.
pub(crate) struct Inner {
    pub(crate) conn: Option<Connection>,
    pub(crate) db_path: String,
    pub(crate) current_session_id: i32,
    pub(crate) total_records: i32,
    pub(crate) last_init_error: Option<String>,
    // Rows the database could not take yet because another connection held the write lock (bug report #6, 19 October
    // 2026: "database is locked" from SaveTelemetry closed the session with an error box in the middle of a drive).
    // They wait here and go in, oldest first, as soon as the lock is free; past a minute of them the oldest are
    // dropped.
    held_telemetry: Vec<(TelemetryRecord, i32, String)>,
    writer_busy_until: DateTime,
    telemetry_rows_dropped: i32,
    write_log: Option<Box<dyn Fn(&str) + Send>>,
}

impl Inner {
    /// The connection of a command the C# makes without asking whether there is one: without, executing it is an
    /// `InvalidOperationException`.
    pub(crate) fn writer(&self) -> StoreResult<&Connection> {
        self.conn
            .as_ref()
            .ok_or_else(|| StoreError::InvalidOperation("No connection associated with this command".to_string()))
    }

    fn log(&self, text: &str) {
        if let Some(write) = &self.write_log {
            write(text);
        }
    }
}

pub struct LocalTelemetryStore {
    inner: Mutex<Inner>,
}

impl Default for LocalTelemetryStore {
    fn default() -> Self {
        Self::new()
    }
}

impl Drop for LocalTelemetryStore {
    fn drop(&mut self) {
        self.dispose();
    }
}

impl LocalTelemetryStore {
    pub fn new() -> Self {
        LocalTelemetryStore {
            inner: Mutex::new(Inner {
                conn: None,
                db_path: String::new(),
                current_session_id: 0,
                total_records: 0,
                last_init_error: None,
                held_telemetry: Vec::new(),
                writer_busy_until: DateTime::MIN_VALUE,
                telemetry_rows_dropped: 0,
                write_log: None,
            }),
        }
    }

    pub(crate) fn lock(&self) -> MutexGuard<'_, Inner> {
        self.inner.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
    }

    pub fn is_initialized(&self) -> bool {
        self.lock().conn.is_some()
    }

    pub fn current_session_id(&self) -> i32 {
        self.lock().current_session_id
    }

    pub fn total_records(&self) -> i32 {
        self.lock().total_records
    }

    pub fn last_init_error(&self) -> Option<String> {
        self.lock().last_init_error.clone()
    }

    /// Rows dropped because the database stayed locked for more than a minute (since the store was opened).
    pub fn telemetry_rows_dropped(&self) -> i32 {
        self.lock().telemetry_rows_dropped
    }

    /// Where the store reports a locked database and what it did about it (the app's sync.log). It is called while
    /// the store is held: it must not call the store.
    pub fn set_write_log(&self, write_log: Option<Box<dyn Fn(&str) + Send>>) {
        self.lock().write_log = write_log;
    }

    /// `base_path`: the per-user data folder; `None` or "" is the default, `%LocalAppData%\PitCrew\Data`.
    pub fn initialize(&self, base_path: Option<&str>) -> bool {
        let mut g = self.lock();
        match initialize(&mut g, base_path) {
            Ok(()) => {
                debug_line(&format!("[LocalStore] Initialized: {}", g.db_path));
                true
            }
            Err(e) => {
                g.last_init_error = Some(format!("{}: {}", exception_name(&e), e.message()));
                debug_line(&format!("LocalStore init failed: {e}"));
                false
            }
        }
    }

    pub fn start_session(
        &self,
        track: &str,
        car: &str,
        session_type: &str,
        track_variation: Option<&str>,
        car_class: Option<&str>,
        track_length: f32,
        game_name: Option<&str>,
        ambient_temp: Option<f32>,
        track_temp: Option<f32>,
        rain_density: Option<f32>,
        wind_speed: Option<f32>,
    ) -> StoreResult<i32> {
        let mut g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(0) };

        let sql = "INSERT INTO sessions (track, track_variation, car, car_class, session_type, track_length, started_at,
                        game_name, weather_ambient_temp, weather_track_temp, weather_rain_density, weather_wind_speed, client_session_id, sync_origin)
                    VALUES (@track, @trackVar, @car, @carClass, @type, @trackLen, @time,
                        @gameName, @ambTemp, @trackTmp, @rain, @wind, @clientSessionId, 'local')";
        exec(
            conn,
            sql,
            &p! {
                "@clientSessionId" => super::dotnet::new_guid_n(),
                "@track" => track,
                "@trackVar" => track_variation,
                "@car" => car,
                "@carClass" => car_class,
                "@type" => session_type,
                "@trackLen" => track_length,
                "@time" => DateTime::utc_now().to_o(),
                "@gameName" => game_name,
                "@ambTemp" => ambient_temp,
                "@trackTmp" => track_temp,
                "@rain" => rain_density,
                "@wind" => wind_speed,
            },
        )?;

        let id = conn.last_insert_rowid() as i32;
        g.current_session_id = id;
        Ok(id)
    }

    /// Update session with car setup data (called on first frame with speed > 5 m/s).
    /// Captures all setup parameters relevant for race engineer analysis.
    #[allow(clippy::too_many_arguments)]
    pub fn update_session_setup(
        &self,
        session_id: i32,
        brake_bias: f32,
        tyre_pressure_fl: f32,
        tyre_pressure_fr: f32,
        tyre_pressure_rl: f32,
        tyre_pressure_rr: f32,
        anti_lock: i32,
        traction_control: i32,
        wing_front: f32,
        wing_rear: f32,
        fuel_capacity: f32,
        fuel_start: f32,
        compound_fl: Option<&str>,
        compound_fr: Option<&str>,
        compound_rl: Option<&str>,
        compound_rr: Option<&str>,
        ride_height_fl: f32,
        ride_height_fr: f32,
        ride_height_rl: f32,
        ride_height_rr: f32,
        ers_mode: i32,
        max_rpm: f32,
        num_gears: i32,
    ) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };
        if session_id == 0 {
            return Ok(());
        }

        let sql = "UPDATE sessions SET
                        setup_brake_bias = @bb,
                        setup_tyre_pressure_fl = @tpfl, setup_tyre_pressure_fr = @tpfr,
                        setup_tyre_pressure_rl = @tprl, setup_tyre_pressure_rr = @tprr,
                        setup_anti_lock = @al, setup_traction_control = @tc,
                        setup_wing_front = @wf, setup_wing_rear = @wr,
                        setup_fuel_capacity = @fc, setup_fuel_start = @fs,
                        setup_tyre_compound_fl = @cfl, setup_tyre_compound_fr = @cfr,
                        setup_tyre_compound_rl = @crl, setup_tyre_compound_rr = @crr,
                        setup_ride_height_fl = @rhfl, setup_ride_height_fr = @rhfr,
                        setup_ride_height_rl = @rhrl, setup_ride_height_rr = @rhrr,
                        setup_ers_mode = @ers, setup_max_rpm = @rpm, setup_num_gears = @gears
                    WHERE id = @id";
        exec(
            conn,
            sql,
            &p! {
                "@bb" => brake_bias,
                "@tpfl" => tyre_pressure_fl,
                "@tpfr" => tyre_pressure_fr,
                "@tprl" => tyre_pressure_rl,
                "@tprr" => tyre_pressure_rr,
                "@al" => anti_lock,
                "@tc" => traction_control,
                "@wf" => wing_front,
                "@wr" => wing_rear,
                "@fc" => fuel_capacity,
                "@fs" => fuel_start,
                "@cfl" => compound_fl,
                "@cfr" => compound_fr,
                "@crl" => compound_rl,
                "@crr" => compound_rr,
                "@rhfl" => ride_height_fl,
                "@rhfr" => ride_height_fr,
                "@rhrl" => ride_height_rl,
                "@rhrr" => ride_height_rr,
                "@ers" => ers_mode,
                "@rpm" => max_rpm,
                "@gears" => num_gears,
                "@id" => session_id,
            },
        )?;
        debug_line(&format!("[LocalStore] Setup captured for session {session_id}"));
        Ok(())
    }

    pub fn end_session(&self) -> StoreResult<()> {
        let mut g = self.lock();
        if g.conn.is_none() || g.current_session_id == 0 {
            return Ok(());
        }

        // Rows held back by a locked database belong to this session: in before the summary and the upload
        try_flush_held_telemetry(&mut g)?;

        let session = g.current_session_id;
        let conn = g.writer()?;
        // Compute weather summary from telemetry data before closing
        compute_weather_summary(conn, session);

        exec(
            conn,
            "UPDATE sessions SET ended_at = @time WHERE id = @id",
            &p! { "@time" => DateTime::utc_now().to_o(), "@id" => session },
        )?;

        g.current_session_id = 0;
        Ok(())
    }

    /// Save one row of telemetry, on the UI thread, 20 times a second. A locked database (the retention trimming old
    /// sessions, another writer) never throws from here: the row is held and saved with the next ones once the lock
    /// is free.
    pub fn save_telemetry(&self, record: &TelemetryRecord) -> StoreResult<i32> {
        let mut g = self.lock();
        if g.conn.is_none() || g.current_session_id == 0 {
            return Ok(0);
        }
        let time = DateTime::utc_now().to_o();
        let now = DateTime::utc_now();
        if now.ticks < g.writer_busy_until.ticks {
            hold_telemetry(&mut g, record.clone(), time);
            return Ok(0);
        }
        let saved = (|| {
            if !g.held_telemetry.is_empty() {
                flush_held_telemetry(&mut g)?;
            }
            let session = g.current_session_id;
            insert_telemetry(&mut g, record, session, &time)
        })();
        match saved {
            Err(e) if e.is_busy() => {
                let first = g.writer_busy_until == DateTime::MIN_VALUE
                    || now.seconds_since(&g.writer_busy_until) > 30.0;
                g.writer_busy_until = now.add_seconds(BUSY_BACK_OFF);
                hold_telemetry(&mut g, record.clone(), time);
                if first {
                    let message = e.message();
                    let reason = message.split('\n').next().unwrap_or("").trim();
                    g.log(&format!("database locked ({reason}): rows wait in memory ({})", g.held_telemetry.len()));
                }
                Ok(0)
            }
            other => other,
        }
    }

    pub fn save_lap_time(
        &self,
        lap_number: i32,
        lap_time: f32,
        s1: Option<f32>,
        s2: Option<f32>,
        s3: Option<f32>,
        valid: bool,
    ) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };
        if g.current_session_id == 0 {
            return Ok(());
        }

        let sql = "INSERT INTO lap_times
            (session_id, lap_number, lap_time, sector1, sector2, sector3, valid, timestamp)
            VALUES (@session, @lap, @time, @s1, @s2, @s3, @valid, @ts)";
        exec(
            conn,
            sql,
            &p! {
                "@session" => g.current_session_id,
                "@lap" => lap_number,
                "@time" => lap_time,
                "@s1" => s1,
                "@s2" => s2,
                "@s3" => s3,
                "@valid" => i32::from(valid),
                "@ts" => DateTime::utc_now().to_o(),
            },
        )?;
        Ok(())
    }

    // ── Sync Methods ────────────────────────────────────────────────────────

    pub fn get_unsynced_sessions(&self) -> StoreResult<Vec<SyncSession>> {
        let mut sessions = Vec::new();
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(sessions) };

        super::sync_safety::ensure_client_session_ids(conn)?;
        let sql = "SELECT id, track, car, session_type, started_at, ended_at,
                        track_variation, car_class, track_length, game_name,
                        setup_brake_bias, setup_tyre_pressure_fl, setup_tyre_pressure_fr,
                        setup_tyre_pressure_rl, setup_tyre_pressure_rr,
                        setup_anti_lock, setup_traction_control,
                        setup_wing_front, setup_wing_rear,
                        setup_fuel_capacity, setup_fuel_start,
                        setup_tyre_compound_fl, setup_tyre_compound_fr,
                        setup_tyre_compound_rl, setup_tyre_compound_rr,
                        setup_ride_height_fl, setup_ride_height_fr,
                        setup_ride_height_rl, setup_ride_height_rr,
                        setup_ers_mode, setup_max_rpm, setup_num_gears,
                        weather_ambient_temp, weather_track_temp, weather_rain_density, weather_wind_speed,
                        weather_avg_rain, weather_max_rain,
                        weather_avg_ambient_temp, weather_min_ambient_temp, weather_max_ambient_temp,
                        weather_avg_track_temp, weather_avg_wind_speed, client_session_id
                    FROM sessions WHERE synced = 0 AND server_id IS NULL";
        query(conn, sql, &[], |r| {
            sessions.push(SyncSession {
                local_id: r.int32(0)?,
                client_session_id: r.string(43)?,
                track: r.string(1)?,
                car: r.string(2)?,
                session_type: r.string(3)?,
                started_at: r.string(4)?,
                ended_at: r.string_or_null(5)?,
                track_variation: r.string_or_null(6)?,
                car_class: r.string_or_null(7)?,
                track_length: get_float(r, 8)?,
                game_name: r.string_or_null(9)?,
                // Setup (basic)
                setup_brake_bias: get_float(r, 10)?,
                setup_tyre_pressure_fl: get_float(r, 11)?,
                setup_tyre_pressure_fr: get_float(r, 12)?,
                setup_tyre_pressure_rl: get_float(r, 13)?,
                setup_tyre_pressure_rr: get_float(r, 14)?,
                setup_anti_lock: get_int(r, 15)?,
                setup_traction_control: get_int(r, 16)?,
                // Setup (extended)
                setup_wing_front: get_float(r, 17)?,
                setup_wing_rear: get_float(r, 18)?,
                setup_fuel_capacity: get_float(r, 19)?,
                setup_fuel_start: get_float(r, 20)?,
                setup_tyre_compound_fl: r.string_or_null(21)?,
                setup_tyre_compound_fr: r.string_or_null(22)?,
                setup_tyre_compound_rl: r.string_or_null(23)?,
                setup_tyre_compound_rr: r.string_or_null(24)?,
                setup_ride_height_fl: get_float(r, 25)?,
                setup_ride_height_fr: get_float(r, 26)?,
                setup_ride_height_rl: get_float(r, 27)?,
                setup_ride_height_rr: get_float(r, 28)?,
                setup_ers_mode: get_int(r, 29)?,
                setup_max_rpm: get_float(r, 30)?,
                setup_num_gears: get_int(r, 31)?,
                // Weather
                weather_ambient_temp: get_float(r, 32)?,
                weather_track_temp: get_float(r, 33)?,
                weather_rain_density: get_float(r, 34)?,
                weather_wind_speed: get_float(r, 35)?,
                weather_avg_rain: get_float(r, 36)?,
                weather_max_rain: get_float(r, 37)?,
                weather_avg_ambient_temp: get_float(r, 38)?,
                weather_min_ambient_temp: get_float(r, 39)?,
                weather_max_ambient_temp: get_float(r, 40)?,
                weather_avg_track_temp: get_float(r, 41)?,
                weather_avg_wind_speed: get_float(r, 42)?,
            });
            Ok(())
        })?;
        Ok(sessions)
    }

    /// (local id, server id, track).
    pub fn get_partial_synced_sessions(&self) -> StoreResult<Vec<(i32, i32, String)>> {
        let g = self.lock();
        match g.conn.as_ref() {
            Some(conn) => partial_synced_sessions(conn),
            None => Ok(Vec::new()),
        }
    }

    pub fn get_unsynced_telemetry(&self, session_id: i32, batch_size: i32) -> StoreResult<Vec<SyncTelemetry>> {
        let g = self.lock();
        match g.conn.as_ref() {
            Some(conn) => unsynced_telemetry(conn, session_id, batch_size),
            None => Ok(Vec::new()),
        }
    }

    /// Get synced sessions that have unsynced lap times (orphaned lap times from auto-sync during session).
    pub fn get_sessions_with_unsynced_lap_times(&self) -> StoreResult<Vec<(i32, i32, String)>> {
        let mut sessions = Vec::new();
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(sessions) };

        // The cheap lap_times test first: in the order below SQLite only looks at the telemetry of a session that has
        // a lap to send. The other way round it read all 2.5 million telemetry rows on every sync, on the UI thread:
        // a 3.7 s freeze of the coaches every five minutes and 26 s at an ACC race start (26 October 2026; now 1 ms).
        let sql = "SELECT s.id, s.server_id, s.track FROM sessions s
                    WHERE s.server_id IS NOT NULL AND s.synced = 1
                    AND EXISTS (SELECT 1 FROM lap_times lt WHERE lt.session_id = s.id AND lt.synced = 0)
                    AND NOT EXISTS (SELECT 1 FROM pending_telemetry_batches b WHERE b.session_id = s.id)
                    AND NOT EXISTS (SELECT 1 FROM telemetry t WHERE t.session_id = s.id AND t.synced = 0)";
        query(conn, sql, &[], |r| {
            sessions.push((r.int32(0)?, r.int32(1)?, r.string(2)?));
            Ok(())
        })?;
        Ok(sessions)
    }

    pub fn get_unsynced_lap_times(&self, session_id: i32) -> StoreResult<Vec<SyncLapTime>> {
        let mut laps = Vec::new();
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(laps) };

        let sql = "SELECT id, lap_number, lap_time, sector1, sector2, sector3, valid, timestamp
                    FROM lap_times WHERE session_id = @session AND synced = 0";
        query(conn, sql, &p! { "@session" => session_id }, |r| {
            laps.push(read_lap_time(r)?);
            Ok(())
        })?;
        Ok(laps)
    }

    pub fn mark_session_synced(&self, local_session_id: i32, server_id: i32) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };

        // Only mark the session row itself: telemetry and lap_times are marked
        // individually as they are confirmed uploaded by MarkTelemetrySynced/MarkLapTimeSynced
        let sql = "UPDATE sessions SET synced = 1, server_id = @serverId, upload_completion_pending = 1 WHERE id = @id";
        exec(conn, sql, &p! { "@serverId" => server_id, "@id" => local_session_id })?;
        Ok(())
    }

    pub fn store_server_session_id(&self, local_session_id: i32, server_id: i32) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };

        // Store server_id WITHOUT marking as synced: allows resume of telemetry upload
        let sql = "UPDATE sessions SET server_id = @serverId, upload_completion_pending = 1 WHERE id = @id";
        exec(conn, sql, &p! { "@serverId" => server_id, "@id" => local_session_id })?;
        Ok(())
    }

    pub fn mark_telemetry_synced(&self, local_ids: &[i32]) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };
        if local_ids.is_empty() {
            return Ok(());
        }

        exec(conn, &format!("UPDATE telemetry SET synced = 1 WHERE id IN ({})", join_ids(local_ids)), &[])?;
        Ok(())
    }

    pub fn mark_lap_times_synced(&self, local_ids: &[i32]) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };
        if local_ids.is_empty() {
            return Ok(());
        }
        transaction(conn, || {
            exec(
                conn,
                &format!(
                    "UPDATE sessions SET upload_completion_pending = 1 WHERE id IN (SELECT session_id FROM lap_times WHERE id IN ({}))",
                    join_ids(local_ids)
                ),
                &[],
            )?;
            exec(conn, &format!("UPDATE lap_times SET synced = 1 WHERE id IN ({})", join_ids(local_ids)), &[])?;
            Ok(())
        })
    }

    // ── Corner passes to the server ──────────────────────────────────────────
    // Saved by the corner detection since March, never sent (found 17 October 2026): the server's corner benchmarks
    // and the per-corner summary of its analysis read them. They go after the session itself, so only sessions on
    // the server.

    /// Sessions on the server (fully synced) that still have corner passes to send, the one recording now left out.
    pub fn get_sessions_with_unsynced_corner_passes(&self) -> StoreResult<Vec<(i32, i32, String)>> {
        let mut sessions = Vec::new();
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(sessions) };

        let sql = "SELECT s.id, s.server_id, s.track FROM sessions s
                    WHERE s.server_id IS NOT NULL AND s.synced = 1 AND s.id <> @current
                    AND EXISTS (SELECT 1 FROM corner_passes cp WHERE cp.session_id = s.id AND cp.synced = 0)
                    ORDER BY s.id";
        query(conn, sql, &p! { "@current" => g.current_session_id }, |r| {
            sessions.push((r.int32(0)?, r.int32(1)?, r.string_or_empty(2)?));
            Ok(())
        })?;
        Ok(sessions)
    }

    /// The next corner passes of a session not sent yet, in the order they were driven: (local id, pass).
    pub fn get_unsynced_corner_passes(&self, session_id: i32, max: i32) -> StoreResult<Vec<(i32, CornerPassData)>> {
        let mut passes = Vec::new();
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(passes) };

        let sql = "SELECT id, lap_number, corner_number, IFNULL(entry_time, 0), IFNULL(apex_time, 0), IFNULL(exit_time, 0),
                    IFNULL(brake_point_distance, 0), IFNULL(max_brake_pressure, 0), IFNULL(entry_speed, 0), IFNULL(apex_speed, 0),
                    IFNULL(exit_speed, 0), IFNULL(min_speed, 0), IFNULL(trail_braking, 0), IFNULL(throttle_on_apex, 0),
                    IFNULL(max_steering, 0), IFNULL(entry_gear, 0), IFNULL(apex_gear, 0), IFNULL(exit_gear, 0)
                    FROM corner_passes WHERE session_id = @session AND synced = 0
                    ORDER BY id LIMIT @max";
        query(conn, sql, &p! { "@session" => session_id, "@max" => max }, |r| {
            passes.push((
                r.int32(0)?,
                CornerPassData {
                    session_id,
                    lap_number: r.int32(1)?,
                    corner_number: r.int32(2)?,
                    entry_time: r.float(3)?,
                    apex_time: r.float(4)?,
                    exit_time: r.float(5)?,
                    brake_point_distance: r.float(6)?,
                    max_brake_pressure: r.float(7)?,
                    entry_speed: r.float(8)?,
                    apex_speed: r.float(9)?,
                    exit_speed: r.float(10)?,
                    min_speed: r.float(11)?,
                    trail_braking: r.int32(12)? == 1,
                    throttle_on_apex: r.float(13)?,
                    max_steering: r.float(14)?,
                    entry_gear: r.int32(15)?,
                    apex_gear: r.int32(16)?,
                    exit_gear: r.int32(17)?,
                    ..CornerPassData::default()
                },
            ));
            Ok(())
        })?;
        Ok(passes)
    }

    /// Every pass of a session marked sent (the server refused the session).
    pub fn mark_all_corner_passes_synced(&self, session_id: i32) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };
        exec(conn, "UPDATE corner_passes SET synced = 1 WHERE session_id = @session", &p! { "@session" => session_id })?;
        Ok(())
    }

    pub fn mark_corner_passes_synced(&self, local_ids: &[i32]) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };
        if local_ids.is_empty() {
            return Ok(());
        }

        exec(conn, &format!("UPDATE corner_passes SET synced = 1 WHERE id IN ({})", join_ids(local_ids)), &[])?;
        Ok(())
    }

    pub fn reset_sync_status(&self) -> StoreResult<()> {
        self.reset_sync(false).map(|_| ())
    }

    /// The recorder and the UI share this lock. A new recording between the dialog and confirmation is left in place.
    pub fn reset_sync_status_when_idle(&self) -> StoreResult<bool> {
        self.reset_sync(true)
    }

    fn reset_sync(&self, idle_only: bool) -> StoreResult<bool> {
        let g = self.lock();
        if idle_only && g.current_session_id != 0 { return Ok(false); }
        let Some(conn) = g.conn.as_ref() else { return Ok(false) };

        transaction(conn, || {
            exec(conn, "UPDATE sessions SET synced = 0, server_id = NULL, upload_completion_pending = 0", &[])?;
            exec(conn, "DELETE FROM pending_telemetry_batches", &[])?;
            exec(conn, "UPDATE telemetry SET synced = 0", &[])?;
            exec(conn, "UPDATE lap_times SET synced = 0", &[])?;
            Ok(())
        })?;
        debug_line("[LocalStore] Sync status reset for all records");
        Ok(true)
    }

    /// Get all server_ids that already exist locally (for pull-sync dedup).
    pub fn get_all_server_session_ids(&self) -> StoreResult<HashSet<i32>> {
        let mut ids = HashSet::new();
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(ids) };

        query(conn, "SELECT server_id FROM sessions WHERE server_id IS NOT NULL AND server_id > 0", &[], |r| {
            ids.insert(r.int32(0)?);
            Ok(())
        })?;
        Ok(ids)
    }

    /// Insert a session pulled from the server (already synced, has server_id).
    pub fn insert_pulled_session(&self, session: &Json) -> StoreResult<i32> {
        let g = self.lock();
        match g.conn.as_ref() {
            Some(conn) => insert_pulled_session(conn, session),
            None => Ok(0),
        }
    }

    /// Insert a batch of telemetry records pulled from the server. Uses a transaction for performance.
    pub fn insert_pulled_telemetry(
        &self,
        local_session_id: i32,
        telemetry_array: &Json,
        expected_offset: Option<i32>,
        next_after_id: Option<i64>,
    ) -> StoreResult<()> {
        let g = self.lock();
        let (Some(conn), Some(records)) = (g.conn.as_ref(), telemetry_array.as_array()) else { return Ok(()) };

        if let Some(expected) = expected_offset {
            if super::sync_safety::pull_offset(conn, local_session_id)? != expected {
                return Err(StoreError::InvalidOperation(
                    "The download offset changed; reload its progress before retrying.".to_string(),
                ));
            }
        }
        transaction(conn, || {
            for record in records {
                let sql = "INSERT INTO telemetry
                    (session_id, timestamp, lap, lap_distance, current_sector, lap_invalidated, position,
                     lap_time, sector1_time, sector2_time, sector3_time,
                     throttle, brake, steering, clutch, handbrake,
                     speed, rpm, gear, boost_amount, engine_torque, turbo_boost, brake_bias,
                     fuel_level,
                     local_accel_x, local_accel_y, local_accel_z,
                     orientation_x, orientation_y, orientation_z,
                     world_pos_x, world_pos_y, world_pos_z,
                     tyre_temp_fl, tyre_temp_fr, tyre_temp_rl, tyre_temp_rr,
                     tyre_wear_fl, tyre_wear_fr, tyre_wear_rl, tyre_wear_rr,
                     tyre_pressure_fl, tyre_pressure_fr, tyre_pressure_rl, tyre_pressure_rr,
                     brake_temp_fl, brake_temp_fr, brake_temp_rl, brake_temp_rr,
                     oil_temp, water_temp, ambient_temp, track_temp,
                     aero_damage, engine_damage, crash_state,
                     pit_mode, flag_colour,
                     rain_density, wind_speed, wing_front, wing_rear,
                     synced)
                    VALUES
                    (@session, @time, @lap, @dist, @sector, @invalid, @pos,
                     @laptime, @s1, @s2, @s3,
                     @throttle, @brake, @steering, @clutch, @handbrake,
                     @speed, @rpm, @gear, @boost, @torque, @turbo, @brakeBias,
                     @fuel,
                     @lax, @lay, @laz,
                     @ox, @oy, @oz,
                     @wpx, @wpy, @wpz,
                     @ttfl, @ttfr, @ttrl, @ttrr,
                     @twfl, @twfr, @twrl, @twrr,
                     @tpfl, @tpfr, @tprl, @tprr,
                     @btfl, @btfr, @btrl, @btrr,
                     @oilT, @waterT, @ambT, @trackT,
                     @aeroDmg, @engDmg, @crash,
                     @pitMode, @flag,
                     @rain, @wind, @wf, @wr,
                     1)";
                let f = |prop: &str| get_json_float(record, prop);
                let i = |prop: &str| get_json_int(record, prop);
                exec_cached(
                    conn,
                    sql,
                    &p! {
                        "@session" => local_session_id,
                        "@time" => get_json_string(record, "timestamp"),
                        "@lap" => i("lap")?,
                        "@dist" => f("lap_distance"),
                        "@sector" => i("current_sector")?,
                        "@invalid" => i("lap_invalidated")?,
                        "@pos" => i("position")?,
                        "@laptime" => f("lap_time"),
                        "@s1" => f("sector1_time"),
                        "@s2" => f("sector2_time"),
                        "@s3" => f("sector3_time"),
                        "@throttle" => f("throttle"),
                        "@brake" => f("brake"),
                        "@steering" => f("steering"),
                        "@clutch" => f("clutch"),
                        "@handbrake" => f("handbrake"),
                        "@speed" => f("speed"),
                        "@rpm" => f("rpm"),
                        "@gear" => i("gear")?,
                        "@boost" => f("boost_amount"),
                        "@torque" => f("engine_torque"),
                        "@turbo" => f("turbo_boost"),
                        "@brakeBias" => f("brake_bias"),
                        "@fuel" => f("fuel_level"),
                        "@lax" => f("local_accel_x"),
                        "@lay" => f("local_accel_y"),
                        "@laz" => f("local_accel_z"),
                        "@ox" => f("orientation_x"),
                        "@oy" => f("orientation_y"),
                        "@oz" => f("orientation_z"),
                        "@wpx" => f("world_pos_x"),
                        "@wpy" => f("world_pos_y"),
                        "@wpz" => f("world_pos_z"),
                        "@ttfl" => f("tyre_temp_fl"),
                        "@ttfr" => f("tyre_temp_fr"),
                        "@ttrl" => f("tyre_temp_rl"),
                        "@ttrr" => f("tyre_temp_rr"),
                        "@twfl" => f("tyre_wear_fl"),
                        "@twfr" => f("tyre_wear_fr"),
                        "@twrl" => f("tyre_wear_rl"),
                        "@twrr" => f("tyre_wear_rr"),
                        "@tpfl" => f("tyre_pressure_fl"),
                        "@tpfr" => f("tyre_pressure_fr"),
                        "@tprl" => f("tyre_pressure_rl"),
                        "@tprr" => f("tyre_pressure_rr"),
                        "@btfl" => f("brake_temp_fl"),
                        "@btfr" => f("brake_temp_fr"),
                        "@btrl" => f("brake_temp_rl"),
                        "@btrr" => f("brake_temp_rr"),
                        "@oilT" => f("oil_temp"),
                        "@waterT" => f("water_temp"),
                        "@ambT" => f("ambient_temp"),
                        "@trackT" => f("track_temp"),
                        "@aeroDmg" => f("aero_damage"),
                        "@engDmg" => f("engine_damage"),
                        "@crash" => i("crash_state")?,
                        "@pitMode" => i("pit_mode")?,
                        "@flag" => i("flag_colour")?,
                        "@rain" => f("rain_density"),
                        "@wind" => f("wind_speed"),
                        "@wf" => f("wing_front"),
                        "@wr" => f("wing_rear"),
                    },
                )?;
            }
            if let Some(expected) = expected_offset {
                exec(
                    conn,
                    "UPDATE sessions SET pull_offset = @offset, pull_after_id = @after WHERE id = @id",
                    &p! {
                        "@offset" => expected + records.len() as i32,
                        "@id" => local_session_id,
                        "@after" => next_after_id,
                    },
                )?;
            }
            Ok(())
        })
    }

    /// Insert lap times pulled from the server.
    pub fn insert_pulled_lap_times(
        &self,
        local_session_id: i32,
        laps_array: &Json,
        complete_pull: bool,
        replace_existing: bool,
    ) -> StoreResult<()> {
        let g = self.lock();
        let (Some(conn), Some(laps)) = (g.conn.as_ref(), laps_array.as_array()) else { return Ok(()) };

        transaction(conn, || {
            if complete_pull || replace_existing {
                exec(
                    conn,
                    "DELETE FROM lap_times WHERE session_id = @id AND synced = 1",
                    &p! { "@id" => local_session_id },
                )?;
            }
            for lap in laps {
                let sql = "INSERT INTO lap_times (session_id, lap_number, lap_time, sector1, sector2, sector3, valid, timestamp, synced)
                            VALUES (@session, @lapNum, @lapTime, @s1, @s2, @s3, @valid, @ts, 1)";
                exec(
                    conn,
                    sql,
                    &p! {
                        "@session" => local_session_id,
                        "@lapNum" => get_json_int(lap, "lap_number")?,
                        "@lapTime" => get_json_float(lap, "lap_time"),
                        "@s1" => get_json_float_or_null(lap, "sector1"),
                        "@s2" => get_json_float_or_null(lap, "sector2"),
                        "@s3" => get_json_float_or_null(lap, "sector3"),
                        "@valid" => get_json_int(lap, "valid")?,
                        "@ts" => get_json_string(lap, "timestamp"),
                    },
                )?;
            }
            if complete_pull {
                exec(conn, "UPDATE sessions SET pull_completed = 1 WHERE id = @id", &p! { "@id" => local_session_id })?;
            }
            Ok(())
        })
    }

    // ── Statistics ──────────────────────────────────────────────────────────

    pub fn get_unsynced_session_count(&self) -> StoreResult<i32> {
        let g = self.lock();
        match g.conn.as_ref() {
            Some(conn) => unsynced_session_count(conn),
            None => Ok(0),
        }
    }

    pub fn get_unsynced_telemetry_count(&self) -> StoreResult<i32> {
        let g = self.lock();
        match g.conn.as_ref() {
            Some(conn) => unsynced_telemetry_count(conn),
            None => Ok(0),
        }
    }

    pub fn get_unsynced_lap_time_count(&self) -> StoreResult<i32> {
        let g = self.lock();
        match g.conn.as_ref() {
            Some(conn) => unsynced_lap_time_count(conn),
            None => Ok(0),
        }
    }

    pub fn get_sync_stats(&self) -> StoreResult<SyncStats> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(SyncStats::default()) };
        Ok(SyncStats {
            unsynced_sessions: unsynced_session_count(conn)? + partial_synced_sessions(conn)?.len() as i32,
            unsynced_telemetry: unsynced_telemetry_count(conn)?,
            unsynced_lap_times: unsynced_lap_time_count(conn)?,
        })
    }

    pub fn get_database_path(&self) -> String {
        self.lock().db_path.clone()
    }

    /// A new read-only connection to the database, for queries next to the writer (the benchmarks, the ratings,
    /// Jack's and Carlo's history). The caller drops it.
    pub fn create_read_connection(&self) -> StoreResult<Connection> {
        let path = self.get_database_path();
        if path.is_empty() {
            return Err(StoreError::InvalidOperation("Database not initialized. Call Initialize() first.".to_string()));
        }
        create_connection(&path, true, DEFAULT_TIMEOUT_SECONDS)
    }

    /// A store that only reads an existing database, for a tool or a process next to the app (the AI coach tools'
    /// test, later the MCP server): no writer and no migrations, so nothing in the file changes. Only what reads
    /// through [`Self::create_read_connection`] works; [`Self::is_initialized`] stays false.
    pub fn open_for_reading(db_path: &str) -> StoreResult<LocalTelemetryStore> {
        if !Path::new(db_path).is_file() {
            return Err(StoreError::Io(format!("no PitCrew database here: {db_path}")));
        }
        let store = LocalTelemetryStore::new();
        store.lock().db_path = db_path.to_string();
        Ok(store)
    }

    pub fn get_database_size(&self) -> i64 {
        let path = self.get_database_path();
        if path.is_empty() {
            return 0;
        }
        std::fs::metadata(&path).ok().filter(|m| m.is_file()).map_or(0, |m| m.len() as i64)
    }

    /// Get all sessions (for summarizer/AI context).
    pub fn get_all_sessions(&self) -> StoreResult<Vec<SessionInfo>> {
        let g = self.lock();
        g.conn.as_ref().map_or_else(|| Ok(Vec::new()), Self::sessions_from)
    }

    /// Read all sessions on the caller's connection, including a consistent export transaction.
    pub fn sessions_from(conn: &Connection) -> StoreResult<Vec<SessionInfo>> {
        let mut sessions = Vec::new();
        let sql = "SELECT s.id, s.track, s.car, s.session_type, s.started_at, s.ended_at, s.synced, s.track_variation, \
                   (SELECT COUNT(*) FROM telemetry t WHERE t.session_id=s.id), s.game_name FROM sessions s ORDER BY s.started_at DESC";
        query(conn, sql, &[], |r| {
            sessions.push(SessionInfo {
                id: r.int32(0)?,
                track: r.string(1)?,
                car: r.string(2)?,
                session_type: r.string(3)?,
                started_at: DateTime::try_parse(&r.string(4)?).unwrap_or(DateTime::MIN_VALUE),
                ended_at: match r.string_or_null(5)? {
                    Some(text) => DateTime::try_parse(&text),
                    None => None,
                },
                synced: r.int32(6)? == 1,
                track_variation: r.string_or_empty(7)?,
                record_count: r.int32(8)?,
                game: r.string_or_empty(9)?,
            });
            Ok(())
        })?;
        Ok(sessions)
    }

    /// Get lap times for a session (for summarizer).
    pub fn get_lap_times_for_session(&self, session_id: i32) -> StoreResult<Vec<SyncLapTime>> {
        let g = self.lock();
        g.conn.as_ref().map_or_else(|| Ok(Vec::new()), |conn| Self::lap_times_from(conn, session_id))
    }

    pub fn lap_times_from(conn: &Connection, session_id: i32) -> StoreResult<Vec<SyncLapTime>> {
        let mut laps = Vec::new();
        let sql = "SELECT id, lap_number, lap_time, sector1, sector2, sector3, valid, timestamp FROM lap_times WHERE session_id = @session ORDER BY lap_number";
        query(conn, sql, &p! { "@session" => session_id }, |r| {
            laps.push(read_lap_time(r)?);
            Ok(())
        })?;
        Ok(laps)
    }

    /// The number this session has on the server, or 0 when it is not there yet.
    ///
    /// The championship sends this with a result, so that the lap times of that race can be found again later. When
    /// the session has not been synced yet, 0 is the honest answer: the server then looks by circuit name itself.
    pub fn get_server_session_id(&self, local_session_id: i32) -> StoreResult<i32> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(0) };

        match scalar(conn, "SELECT server_id FROM sessions WHERE id = @id", &p! { "@id" => local_session_id })? {
            None | Some(Value::Null) => Ok(0),
            value => convert_to_i32(value),
        }
    }

    /// The local session that was uploaded as this server session; 0 when there is none on this PC.
    pub fn get_local_session_id_by_server_id(&self, server_id: i32) -> StoreResult<i32> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(0) };
        if server_id <= 0 {
            return Ok(0);
        }
        let value =
            scalar(conn, "SELECT id FROM sessions WHERE server_id = @sid ORDER BY id DESC LIMIT 1", &p! { "@sid" => server_id })?;
        Ok(match value {
            Some(Value::Integer(id)) => id as i32,
            _ => 0,
        })
    }

    /// Get lap count for a session identified by server_id (for dashboard display fallback).
    pub fn get_lap_count_by_server_id(&self, server_id: i32) -> StoreResult<i32> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(0) };

        let sql = "SELECT COUNT(*) FROM lap_times lt
                    JOIN sessions s ON s.id = lt.session_id
                    WHERE s.server_id = @sid";
        convert_to_i32(scalar(conn, sql, &p! { "@sid" => server_id })?)
    }

    /// Get the all-time best valid lap time for a specific track+car combination.
    pub fn get_all_time_best_lap(&self, track: &str, car: &str) -> StoreResult<Option<f32>> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(None) };
        if track.is_empty() || car.is_empty() {
            return Ok(None);
        }
        let sql = "SELECT MIN(lt.lap_time) FROM lap_times lt
                    JOIN sessions s ON lt.session_id = s.id
                    WHERE s.track = @track AND s.car = @car AND lt.valid = 1 AND lt.lap_time > 0";
        match scalar(conn, sql, &p! { "@track" => track, "@car" => car })? {
            None | Some(Value::Null) => Ok(None),
            value => Ok(Some(convert_to_f64(value)? as f32)),
        }
    }

    /// Your fastest saved valid lap with this car on this track (in this game, on a layout of this length) as a trace
    /// for the delta: the "personal best" mode. A lap whose frames do not make a whole, regular lap (frames missing,
    /// the pit lane, a recording from before laps were checked) is passed over for the next fastest. `None` when
    /// there is none. Reads on its own connection: call it off the UI thread.
    pub fn get_personal_best_trace(&self, game: &str, track: &str, car: &str, track_length: f32) -> Option<LapTrace> {
        if track.is_empty() || car.is_empty() {
            return None;
        }
        let found = (|| -> StoreResult<Option<LapTrace>> {
            let conn = self.create_read_connection()?;
            let mut candidates: Vec<(i64, i32, f64, f64)> = Vec::new();
            query(
                &conn,
                "SELECT lt.session_id, lt.lap_number, lt.lap_time, COALESCE(s.track_length, 0)
                    FROM lap_times lt JOIN sessions s ON lt.session_id = s.id
                    WHERE s.track = @track AND s.car = @car AND lt.valid = 1 AND lt.lap_time > 0
                      AND (@game = '' OR COALESCE(s.game_name, '') = '' OR s.game_name = @game)
                    ORDER BY lt.lap_time ASC LIMIT 8",
                &p! { "@track" => track, "@car" => car, "@game" => game },
                |r| {
                    candidates.push((r.m_int64(0)?, r.m_int32(1)?, r.m_double(2)?, r.m_double(3)?));
                    Ok(())
                },
            )?;
            for (session, lap_number, lap_time, length) in candidates {
                // Another layout under the same name (a National and a GP circuit) is no reference.
                if track_length > 0.0
                    && length > 0.0
                    && (length - f64::from(track_length)).abs() > f64::from(track_length * 0.02)
                {
                    continue;
                }
                let telemetry_lap = resolve_telemetry_lap(&conn, session, lap_number, Some(lap_time))?;
                let mut frames: Vec<(f32, f32)> = Vec::new();
                query(
                    &conn,
                    "SELECT lap_distance, lap_time FROM telemetry
                        WHERE session_id = @sid AND lap = @lap AND lap_distance IS NOT NULL AND lap_time IS NOT NULL
                        ORDER BY timestamp, id",
                    &p! { "@sid" => session, "@lap" => telemetry_lap },
                    |r| {
                        frames.push((r.m_float(0)?, r.m_float(1)?));
                        Ok(())
                    },
                )?;
                let length0 = if track_length > 0.0 { track_length } else { length as f32 };
                // Assetto Corsa sessions recorded before 28 September 2026 hold the place on the track's spline
                // (0..1), not metres.
                if length0 > 100.0
                    && !frames.is_empty()
                    && frames.iter().map(|f| f.0).fold(f32::NEG_INFINITY, f32::max) <= 1.01
                {
                    frames = frames.iter().map(|f| (f.0 * length0, f.1)).collect();
                }
                if let Some(trace) = LapTrace::from_frames(frames, length0, lap_time as f32) {
                    if !trace.irregular()
                        && trace.flying_start()
                        && (length0 <= 0.0 || trace.end_distance() - trace.start_distance() >= length0 * 0.9)
                    {
                        return Ok(Some(trace));
                    }
                }
                debug_line(&format!(
                    "[LocalStore] Personal best {session}:{lap_number} ({lap_time:.3}) has no usable trace, trying the next"
                ));
            }
            Ok(None)
        })();
        match found {
            Ok(trace) => trace,
            Err(e) => {
                debug_line(&format!("[LocalStore] GetPersonalBestTrace error: {e}"));
                None
            }
        }
    }

    // ── Corner & Track Layout Methods ───────────────────────────────────────

    pub fn load_track_layout(&self, track_name: &str, track_variation: &str) -> StoreResult<Option<TrackLayout>> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(None) };

        let sql = "SELECT track_name, track_variation, track_length, corners_json, laps_analyzed, game_version, last_updated FROM track_layouts WHERE track_name = @name AND (track_variation = @var OR (@var IS NULL AND track_variation IS NULL))";
        let variation = if track_variation.is_empty() { None } else { Some(track_variation) };
        query_first(conn, sql, &p! { "@name" => track_name, "@var" => variation }, |r| {
            let mut layout = TrackLayout {
                track_name: r.string(0)?,
                track_variation: r.string_or_empty(1)?,
                track_length: r.float(2)?,
                laps_analyzed: r.int32(4)?,
                game_version: r.string_or_empty(5)?,
                last_updated: {
                    let text = r.string(6)?;
                    DateTime::try_parse(&text).ok_or_else(|| {
                        StoreError::Format(format!("String '{text}' was not recognized as a valid DateTime."))
                    })?
                },
                corners: Vec::new(),
            };

            let corners_json = r.string_or_null(3)?.unwrap_or_else(|| "[]".to_string());
            layout.corners = json::from_str::<Option<Vec<Corner>>>(&corners_json)?.unwrap_or_default();
            Ok(layout)
        })
    }

    pub fn save_track_layout(&self, layout: &TrackLayout) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };

        let corners_json = json::to_string(&layout.corners);
        let sql = "INSERT OR REPLACE INTO track_layouts
            (track_name, track_variation, track_length, corners_json, laps_analyzed, game_version, last_updated)
            VALUES (@name, @var, @length, @corners, @laps, @version, @updated)";
        exec(
            conn,
            sql,
            &p! {
                "@name" => &layout.track_name,
                "@var" => if layout.track_variation.is_empty() { None } else { Some(&layout.track_variation) },
                "@length" => layout.track_length,
                "@corners" => corners_json,
                "@laps" => layout.laps_analyzed,
                "@version" => &layout.game_version,
                "@updated" => DateTime::utc_now().to_o(),
            },
        )?;
        Ok(())
    }

    pub fn save_corner_pass(&self, pass: &CornerPassData) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };
        if g.current_session_id == 0 {
            return Ok(());
        }

        let sql = "INSERT INTO corner_passes
            (session_id, lap_number, corner_number, entry_time, apex_time, exit_time,
             brake_point_distance, max_brake_pressure, entry_speed, apex_speed, exit_speed, min_speed,
             trail_braking, throttle_on_apex, max_steering,
             screenshot_brake_id, screenshot_turnin_id, screenshot_throttle_id, screenshot_exit_id,
             entry_gear, apex_gear, exit_gear, timestamp)
            VALUES (@session, @lap, @corner, @entry, @apex, @exit,
                    @brake, @maxbrake, @espeed, @aspeed, @xspeed, @minspeed,
                    @trail, @throttle, @steering,
                    @ss_brake_id, @ss_turnin_id, @ss_throttle_id, @ss_exit_id,
                    @entry_gear, @apex_gear, @exit_gear, @ts)";
        exec(
            conn,
            sql,
            &p! {
                "@session" => g.current_session_id,
                "@lap" => pass.lap_number,
                "@corner" => pass.corner_number,
                "@entry" => pass.entry_time,
                "@apex" => pass.apex_time,
                "@exit" => pass.exit_time,
                "@brake" => pass.brake_point_distance,
                "@maxbrake" => pass.max_brake_pressure,
                "@espeed" => pass.entry_speed,
                "@aspeed" => pass.apex_speed,
                "@xspeed" => pass.exit_speed,
                "@minspeed" => pass.min_speed,
                "@trail" => i32::from(pass.trail_braking),
                "@throttle" => pass.throttle_on_apex,
                "@steering" => pass.max_steering,
                "@ss_brake_id" => pass.screenshot_brake_id.as_ref(),
                "@ss_turnin_id" => pass.screenshot_turn_in_id.as_ref(),
                "@ss_throttle_id" => pass.screenshot_throttle_id.as_ref(),
                "@ss_exit_id" => pass.screenshot_exit_id.as_ref(),
                "@entry_gear" => pass.entry_gear,
                "@apex_gear" => pass.apex_gear,
                "@exit_gear" => pass.exit_gear,
                "@ts" => DateTime::utc_now().to_o(),
            },
        )?;
        Ok(())
    }

    pub fn get_corner_passes(&self, corner_number: i32, max_laps: i32) -> StoreResult<Vec<CornerPassData>> {
        let mut passes = Vec::new();
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(passes) };

        let sql = "SELECT lap_number, corner_number, entry_time, exit_time,
                    brake_point_distance, max_brake_pressure, entry_speed, min_speed, exit_speed,
                    trail_braking, throttle_on_apex, max_steering,
                    screenshot_brake_id, screenshot_turnin_id, screenshot_throttle_id, screenshot_exit_id,
                    IFNULL(entry_gear, 0) AS entry_gear, IFNULL(apex_gear, 0) AS apex_gear, IFNULL(exit_gear, 0) AS exit_gear
                    FROM corner_passes WHERE corner_number = @corner
                    ORDER BY id DESC LIMIT @limit";
        query(conn, sql, &p! { "@corner" => corner_number, "@limit" => max_laps }, |r| {
            passes.push(CornerPassData {
                lap_number: r.int32(0)?,
                corner_number: r.int32(1)?,
                entry_time: r.float(2)?,
                exit_time: r.float(3)?,
                brake_point_distance: r.float(4)?,
                max_brake_pressure: r.float(5)?,
                entry_speed: r.float(6)?,
                min_speed: r.float(7)?,
                exit_speed: r.float(8)?,
                trail_braking: r.int32(9)? == 1,
                throttle_on_apex: r.float(10)?,
                max_steering: r.float(11)?,
                screenshot_brake_id: r.string_or_null(12)?,
                screenshot_turn_in_id: r.string_or_null(13)?,
                screenshot_throttle_id: r.string_or_null(14)?,
                screenshot_exit_id: r.string_or_null(15)?,
                entry_gear: r.int32(16)?,
                apex_gear: r.int32(17)?,
                exit_gear: r.int32(18)?,
                ..CornerPassData::default()
            });
            Ok(())
        })?;
        Ok(passes)
    }

    pub fn get_corner_passes_for_session(&self, track_name: &str, max_laps: i32) -> StoreResult<Vec<CornerPassData>> {
        let mut passes = Vec::new();
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(passes) };

        let sql = "SELECT cp.lap_number, cp.corner_number, cp.entry_time, cp.exit_time,
                    cp.brake_point_distance, cp.max_brake_pressure, cp.entry_speed, cp.min_speed, cp.exit_speed,
                    cp.trail_braking, cp.throttle_on_apex, cp.max_steering,
                    IFNULL(cp.entry_gear, 0), IFNULL(cp.apex_gear, 0), IFNULL(cp.exit_gear, 0)
                    FROM corner_passes cp
                    JOIN sessions s ON cp.session_id = s.id
                    WHERE s.track = @track
                    ORDER BY cp.id DESC LIMIT @limit";
        query(conn, sql, &p! { "@track" => track_name, "@limit" => max_laps.wrapping_mul(20) }, |r| {
            passes.push(CornerPassData {
                lap_number: r.int32(0)?,
                corner_number: r.int32(1)?,
                entry_time: r.float(2)?,
                exit_time: r.float(3)?,
                brake_point_distance: r.float(4)?,
                max_brake_pressure: r.float(5)?,
                entry_speed: r.float(6)?,
                min_speed: r.float(7)?,
                exit_speed: r.float(8)?,
                trail_braking: r.int32(9)? == 1,
                throttle_on_apex: r.float(10)?,
                max_steering: r.float(11)?,
                entry_gear: r.int32(12)?,
                apex_gear: r.int32(13)?,
                exit_gear: r.int32(14)?,
                ..CornerPassData::default()
            });
            Ok(())
        })?;
        Ok(passes)
    }

    // ── Coach Settings ──────────────────────────────────────────────────────

    /// Save a coach setting (prompt or responses) to local database.
    /// Marks as unsynced so it can be pushed to server later.
    pub fn save_coach_setting(&self, key: &str, value: &str) -> StoreResult<()> {
        let g = self.lock();
        match g.conn.as_ref() {
            Some(conn) => save_coach_setting(conn, key, value),
            None => Ok(()),
        }
    }

    /// Get a coach setting value by key. Returns `None` if not found.
    pub fn get_coach_setting(&self, key: &str) -> StoreResult<Option<String>> {
        let g = self.lock();
        match g.conn.as_ref() {
            Some(conn) => coach_setting(conn, key),
            None => Ok(None),
        }
    }

    /// Get all unsynced coach settings for pushing to server: (key, value).
    /// Excludes ui_ prefixed settings (local-only UI preferences).
    pub fn get_unsynced_coach_settings(&self) -> StoreResult<Vec<(String, String)>> {
        let mut results = Vec::new();
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(results) };

        // Only the coach prompts, not local preferences (the coach lines are the user's own, see
        // MainWindow.CoachTexts)
        query(
            conn,
            "SELECT setting_key, setting_value FROM coach_settings
              WHERE synced = 0 AND setting_key NOT LIKE 'ui_%'
              AND setting_key LIKE '%_system_prompt'",
            &[],
            |r| {
                results.push((r.string(0)?, r.string_or_empty(1)?));
                Ok(())
            },
        )?;
        Ok(results)
    }

    /// Mark coach settings as synced after successful push to server.
    pub fn mark_coach_settings_synced(&self, keys: &[String]) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };
        if keys.is_empty() {
            return Ok(());
        }

        let names: Vec<String> = (0..keys.len()).map(|i| format!("@k{i}")).collect();
        let params: Vec<(&str, Value)> =
            names.iter().zip(keys).map(|(name, key)| (name.as_str(), Value::Text(key.clone()))).collect();
        exec(conn, &format!("UPDATE coach_settings SET synced = 1 WHERE setting_key IN ({})", names.join(",")), &params)?;
        Ok(())
    }

    /// Count unsynced coach settings for sync status display.
    /// Excludes ui_ prefixed settings (local-only UI preferences).
    pub fn get_unsynced_coach_settings_count(&self) -> StoreResult<i32> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(0) };

        // Only the coach prompts, not local preferences
        convert_to_i32(scalar(
            conn,
            "SELECT COUNT(*) FROM coach_settings WHERE synced = 0 AND setting_key NOT LIKE 'ui_%'
              AND setting_key LIKE '%_system_prompt'",
            &[],
        )?)
    }

    // ── Coaching Translations ───────────────────────────────────────────────

    /// Save a batch of coaching translations to local SQLite.
    /// Used when downloading a language pack from the server.
    pub fn save_translations(&self, lang: &str, translations: &[CoachingTranslation]) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };

        transaction(conn, || replace_translations(conn, lang, translations))
    }

    /// Publish the downloaded audio directory and its matching lines in the same profile transaction.
    pub fn install_coach_pack(&self, lang:&str, version:i32, audio_count:i32, translations:&[CoachingTranslation], generation:&str)->StoreResult<()> {
        let g=self.lock();
        let conn=g.conn.as_ref().ok_or_else(||StoreError::InvalidOperation("Profile storage is not initialized.".into()))?;
        transaction(conn,|| {
            replace_translations(conn,lang,translations)?;
            if version>0 {
                exec(conn,"INSERT OR REPLACE INTO language_pack_meta(lang,version,downloaded_at,audio_count) VALUES(@lang,@version,@now,@count)",&p!{"@lang"=>lang,"@version"=>version,"@now"=>DateTime::utc_now().to_o(),"@count"=>audio_count})?;
            } else {
                exec(conn,"DELETE FROM language_pack_meta WHERE lang=@lang",&p!{"@lang"=>lang})?;
            }
            save_coach_setting(conn,&format!("ui_coach_pack_directory_{lang}"),generation)
        })
    }

    /// Get all coaching translations for a language from local cache.
    pub fn get_translations(&self, lang: &str) -> StoreResult<Vec<CoachingTranslation>> {
        let mut results = Vec::new();
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(results) };

        query(
            conn,
            "
            SELECT coach, trigger_type, variant_index, response_text, is_static, has_audio, audio_filename
            FROM coaching_translations WHERE lang = @lang
            ORDER BY coach, trigger_type, variant_index",
            &p! { "@lang" => lang },
            |r| {
                results.push(CoachingTranslation {
                    coach: r.string(0)?,
                    trigger_type: r.string(1)?,
                    variant_index: r.int32(2)?,
                    text: r.string(3)?,
                    is_static: r.int32(4)? == 1,
                    has_audio: r.int32(5)? == 1,
                    audio_filename: r.string_or_null(6)?,
                });
                Ok(())
            },
        )?;
        Ok(results)
    }

    /// Get the locally cached version number for a language pack.
    /// Returns 0 if no pack is cached.
    pub fn get_language_pack_version(&self, lang: &str) -> StoreResult<i32> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(0) };

        convert_to_i32(scalar(conn, "SELECT version FROM language_pack_meta WHERE lang = @lang", &p! { "@lang" => lang })?)
    }

    /// Update the locally cached language pack version and metadata.
    pub fn set_language_pack_version(&self, lang: &str, version: i32, audio_count: i32) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };

        exec(
            conn,
            "
            INSERT INTO language_pack_meta (lang, version, downloaded_at, audio_count)
            VALUES (@lang, @ver, @dt, @cnt)
            ON CONFLICT(lang) DO UPDATE SET version = @ver, downloaded_at = @dt, audio_count = @cnt",
            &p! { "@lang" => lang, "@ver" => version, "@dt" => DateTime::utc_now().to_o(), "@cnt" => audio_count },
        )?;
        Ok(())
    }

    /// Get list of all cached language packs with their versions: (lang, version, downloaded at, audio count).
    pub fn get_cached_language_packs(&self) -> StoreResult<Vec<(String, i32, Option<String>, i32)>> {
        let mut results = Vec::new();
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(results) };

        query(conn, "SELECT lang, version, downloaded_at, audio_count FROM language_pack_meta", &[], |r| {
            results.push((r.string(0)?, r.int32(1)?, r.string_or_null(2)?, r.int32(3)?));
            Ok(())
        })?;
        Ok(results)
    }

    /// Delete a cached language pack (translations + metadata).
    pub fn delete_language_pack(&self, lang: &str) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };

        exec(conn, "DELETE FROM coaching_translations WHERE lang = @lang", &p! { "@lang" => lang })?;
        exec(conn, "DELETE FROM language_pack_meta WHERE lang = @lang", &p! { "@lang" => lang })?;
        Ok(())
    }

    /// Get user-customized responses that haven't been synced to the server yet: (coach, trigger type, lang, text).
    pub fn get_custom_responses(&self, lang: &str) -> Vec<(String, String, String, String)> {
        let mut results = Vec::new();
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return results };
        let read = (|| -> StoreResult<()> {
            // Ensure table exists
            conn.execute_batch(&crlf(CUSTOM_RESPONSES_SCHEMA))?;

            query(
                conn,
                "SELECT coach, trigger_type, lang, response_text FROM custom_responses WHERE lang = @lang AND synced = 0",
                &p! { "@lang" => lang },
                |r| {
                    results.push((r.string(0)?, r.string(1)?, r.string(2)?, r.string(3)?));
                    Ok(())
                },
            )
        })();
        if let Err(e) = read {
            debug_line(&format!("[LocalStore] GetCustomResponses error: {e}"));
        }
        results
    }

    /// Mark all custom responses for a language as synced.
    pub fn mark_custom_responses_synced(&self, lang: &str) {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return };
        if let Err(e) =
            exec(conn, "UPDATE custom_responses SET synced = 1 WHERE lang = @lang AND synced = 0", &p! { "@lang" => lang })
        {
            debug_line(&format!("[LocalStore] MarkCustomResponsesSynced error: {e}"));
        }
    }

    /// Save a user-customized response locally.
    pub fn save_custom_response(&self, coach: &str, trigger_type: &str, lang: &str, text: &str) {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return };
        let saved = (|| -> StoreResult<()> {
            conn.execute_batch(&crlf(CUSTOM_RESPONSES_SCHEMA))?;

            exec(
                conn,
                "
                INSERT INTO custom_responses (coach, trigger_type, lang, response_text)
                VALUES (@coach, @trigger, @lang, @text)",
                &p! { "@coach" => coach, "@trigger" => trigger_type, "@lang" => lang, "@text" => text },
            )?;
            Ok(())
        })();
        if let Err(e) = saved {
            debug_line(&format!("[LocalStore] SaveCustomResponse error: {e}"));
        }
    }

    // ── Track/Car Selection & Local Lap Positions ───────────────────────────

    /// Get all distinct track names from local sessions.
    pub fn get_distinct_tracks(&self) -> Vec<String> {
        let mut tracks = Vec::new();
        let read = (|| -> StoreResult<()> {
            let conn = self.create_read_connection()?;
            query(
                &conn,
                "SELECT DISTINCT track FROM sessions WHERE track IS NOT NULL AND track != '' ORDER BY track",
                &[],
                |r| {
                    tracks.push(r.m_string(0)?);
                    Ok(())
                },
            )
        })();
        if let Err(e) = read {
            debug_line(&format!("[LocalStore] GetDistinctTracks error: {e}"));
        }
        tracks
    }

    /// Get all distinct car names driven on a specific track.
    pub fn get_cars_for_track(&self, track: &str) -> Vec<String> {
        let mut cars = Vec::new();
        if track.is_empty() {
            return cars;
        }
        let read = (|| -> StoreResult<()> {
            let conn = self.create_read_connection()?;
            query(
                &conn,
                "SELECT DISTINCT car FROM sessions WHERE track = @track AND car IS NOT NULL AND car != '' ORDER BY car",
                &p! { "@track" => track },
                |r| {
                    cars.push(r.m_string(0)?);
                    Ok(())
                },
            )
        })();
        if let Err(e) = read {
            debug_line(&format!("[LocalStore] GetCarsForTrack error: {e}"));
        }
        cars
    }

    /// Get the best valid lap across all sessions for a track+car combo: (session id, lap number, lap time).
    pub fn get_best_lap_for_track_car(&self, track: &str, car: &str) -> Option<(i32, i32, f32)> {
        if track.is_empty() || car.is_empty() {
            return None;
        }
        let read = (|| -> StoreResult<Option<(i32, i32, f32)>> {
            let conn = self.create_read_connection()?;
            query_first(
                &conn,
                "SELECT lt.session_id, lt.lap_number, lt.lap_time
                FROM lap_times lt JOIN sessions s ON lt.session_id = s.id
                WHERE s.track = @track AND s.car = @car AND lt.valid = 1 AND lt.lap_time > 0
                ORDER BY lt.lap_time ASC LIMIT 1",
                &p! { "@track" => track, "@car" => car },
                |r| Ok((r.m_int32(0)?, r.m_int32(1)?, r.m_float(2)?)),
            )
        })();
        match read {
            Ok(best) => best,
            Err(e) => {
                debug_line(&format!("[LocalStore] GetBestLapForTrackCar error: {e}"));
                None
            }
        }
    }

    /// Get ALL valid laps driven on a specific track+variation (any car, any session).
    /// Returns laps sorted by lap_time ascending, with car name, session type, and session date.
    /// Used to populate the multi-column lap selector in Jack's circuit view.
    pub fn get_all_laps_for_track(&self, track: &str, track_variation: Option<&str>) -> Vec<TrackLapInfo> {
        let mut laps = Vec::new();
        if track.is_empty() {
            return laps;
        }
        let read = (|| -> StoreResult<()> {
            let conn = self.create_read_connection()?;
            let (sql, params) = match track_variation.filter(|v| !v.is_empty()) {
                Some(variation) => (
                    "SELECT lt.session_id, lt.lap_number, lt.lap_time,
                        s.car, s.session_type, s.started_at, s.game_name, s.server_id
                    FROM lap_times lt
                    JOIN sessions s ON lt.session_id = s.id
                    WHERE s.track = @track AND COALESCE(s.track_variation, '') = @variation
                          AND lt.valid = 1 AND lt.lap_time > 0
                    ORDER BY lt.lap_time ASC",
                    p! { "@track" => track, "@variation" => variation },
                ),
                None => (
                    "SELECT lt.session_id, lt.lap_number, lt.lap_time,
                        s.car, s.session_type, s.started_at, s.game_name, s.server_id
                    FROM lap_times lt
                    JOIN sessions s ON lt.session_id = s.id
                    WHERE s.track = @track AND lt.valid = 1 AND lt.lap_time > 0
                    ORDER BY lt.lap_time ASC",
                    p! { "@track" => track },
                ),
            };
            query(&conn, sql, &params, |r| {
                let text = |i: usize| -> StoreResult<String> {
                    if r.m_is_null(i)? {
                        Ok(String::new())
                    } else {
                        r.m_string(i)
                    }
                };
                laps.push(TrackLapInfo {
                    session_id: r.m_int32(0)?,
                    lap_number: r.m_int32(1)?,
                    lap_time: r.m_float(2)?,
                    car: text(3)?,
                    session_type: text(4)?,
                    session_date: text(5)?,
                    game_name: text(6)?,
                    server_session_id: if r.m_is_null(7)? { 0 } else { convert_to_i32(Some(r.get::<_, Value>(7)?))? },
                    ..TrackLapInfo::default()
                });
                Ok(())
            })
        })();
        if let Err(e) = read {
            debug_line(&format!("[LocalStore] GetAllLapsForTrack error: {e}"));
        }
        laps
    }

    /// The trace of one lap. Found by when it ended (lap_times.timestamp) and how long it took, in the order it was
    /// driven; the telemetry's lap number only when that is not known. AMS2 does not count a lap after a visit to
    /// the garage, so its lap number can hold the way to the garage, the way out and two full laps; sorted by
    /// distance, as before 22 November 2026, those were woven into one trace that zigzagged between them and drew
    /// as a filled band (Barcelona, Dallara F309). Of what is left, the one run without a step back is the lap: the
    /// longest, or the one whose duration is the lap time.
    ///
    /// `lap_number` is the lap_times lap number (as in the lap list), not telemetry.lap: the translation happens
    /// here through [`resolve_telemetry_lap`].
    pub fn get_lap_positions_local(
        &self,
        session_id: i32,
        lap_number: i32,
        lap_time: Option<f64>,
    ) -> Vec<LocalLapPositionPoint> {
        let read = (|| -> StoreResult<Vec<LocalLapPositionPoint>> {
            let mut lap_time = lap_time;
            let conn = self.create_read_connection()?;

            let mut end_stamp: Option<String> = None;
            query_first(
                &conn,
                "SELECT timestamp, lap_time FROM lap_times
                    WHERE session_id = @sid AND lap_number = @lap AND lap_time > 0 ORDER BY lap_time LIMIT 1",
                &p! { "@sid" => session_id, "@lap" => lap_number },
                |r| {
                    end_stamp = if r.m_is_null(0)? { None } else { Some(r.m_string(0)?) };
                    if !is_positive(lap_time) && !r.m_is_null(1)? {
                        lap_time = Some(r.m_double(1)?);
                    }
                    Ok(())
                },
            )?;

            const COLUMNS: &str = "world_pos_x, world_pos_z, lap_distance, speed,
                    throttle, brake, steering, gear, clutch,
                    tyre_temp_left_fl, tyre_temp_center_fl, tyre_temp_right_fl,
                    tyre_temp_left_fr, tyre_temp_center_fr, tyre_temp_right_fr,
                    tyre_temp_left_rl, tyre_temp_center_rl, tyre_temp_right_rl,
                    tyre_temp_left_rr, tyre_temp_center_rr, tyre_temp_right_rr,
                    brake_temp_fl, brake_temp_fr, brake_temp_rl, brake_temp_rr, timestamp";
            const USABLE: &str =
                "world_pos_x IS NOT NULL AND world_pos_z IS NOT NULL AND lap_distance IS NOT NULL AND lap_distance > 0";

            let mut frames: Vec<(LocalLapPositionPoint, DateTime)> = Vec::new();
            if let (Some(stamp), Some(seconds)) = (&end_stamp, lap_time.filter(|t| *t > 0.0)) {
                if let Some(end_at) = DateTime::try_parse_universal(stamp) {
                    read_frames(
                        &conn,
                        &format!("SELECT {COLUMNS} FROM telemetry WHERE session_id = @sid AND timestamp >= @from AND timestamp <= @to AND {USABLE} ORDER BY id"),
                        &p! {
                            "@sid" => session_id,
                            "@from" => end_at.add_seconds(-seconds - 1.5).to_o(),
                            "@to" => end_at.add_seconds(1.0).to_o(),
                        },
                        &mut frames,
                    )?;
                }
            }
            if frames.len() < 20 {
                frames.clear();
                let telemetry_lap = resolve_telemetry_lap(&conn, i64::from(session_id), lap_number, lap_time)?;
                read_frames(
                    &conn,
                    &format!("SELECT {COLUMNS} FROM telemetry WHERE session_id = @sid AND lap = @lap AND {USABLE} ORDER BY id"),
                    &p! { "@sid" => session_id, "@lap" => telemetry_lap },
                    &mut frames,
                )?;
            }
            let points = one_run(&frames, lap_time);

            // Completeness check: log warning if lap doesn't close
            if points.len() >= 20 {
                let (first, last) = (&points[0], &points[points.len() - 1]);
                let gap = ((last.x - first.x).powi(2) + (last.z - first.z).powi(2)).sqrt();
                if gap > 100.0 {
                    debug_line(&format!(
                        "[LocalStore] Lap {session_id}:{lap_number} may be incomplete (closing gap: {gap:.0}m, points: {})",
                        points.len()
                    ));
                }
            }
            Ok(points)
        })();
        match read {
            Ok(points) => points,
            Err(e) => {
                debug_line(&format!("[LocalStore] GetLapPositionsLocal error: {e}"));
                Vec::new()
            }
        }
    }

    /// All screenshot ids in this database. Needed when an account is removed: the JPEGs are in a shared folder,
    /// not in the user's folder.
    pub fn get_screenshot_ids(&self) -> Vec<String> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Vec::new() };
        Self::screenshot_ids_from(conn).unwrap_or_else(|e| {
            debug_line(&format!("[LocalStore] GetScreenshotIds error: {e}"));
            Vec::new()
        })
    }

    pub fn screenshot_ids_from(conn: &Connection) -> StoreResult<Vec<String>> {
        let mut ids = Vec::new();
        query(
            conn,
            "SELECT screenshot_brake_id, screenshot_turnin_id, screenshot_throttle_id, screenshot_exit_id
                  FROM corner_passes",
            &[],
            |r| {
                for i in 0..4 {
                    if let Some(id) = r.string_or_null(i)?.filter(|id| !id.is_empty()) {
                        ids.push(id);
                    }
                }
                Ok(())
            },
        )?;
        Ok(ids)
    }

    /// The C# providers keep closed connections in a pool, and with them the file; this empties the pools so that a
    /// database file can be deleted. This port has no pool: a connection that is dropped is closed, so there is
    /// nothing to do. Kept so that callers read the same.
    pub fn release_file_handles() {}

    pub fn dispose(&self) {
        let mut g = self.lock();
        if g.conn.is_some() {
            close_writer(&mut g);
        }
    }
}

// ── What the public methods share ───────────────────────────────────────────

/// `ex.GetType().Name`, as near as the port has it.
fn exception_name(e: &StoreError) -> &'static str {
    match e {
        StoreError::Sqlite(_) => "SQLiteException",
        StoreError::InvalidOperation(_) => "InvalidOperationException",
        StoreError::InvalidCast(_) => "InvalidCastException",
        StoreError::Format(_) => "FormatException",
        StoreError::Json(_) => "JsonException",
        StoreError::Io(_) => "IOException",
        StoreError::Cancelled => "OperationCanceledException",
    }
}

fn join_ids(ids: &[i32]) -> String {
    ids.iter().map(i32::to_string).collect::<Vec<_>>().join(",")
}

/// `x is > 0`.
fn is_positive(value: Option<f64>) -> bool {
    matches!(value, Some(v) if v > 0.0)
}

fn initialize(g: &mut Inner, base_path: Option<&str>) -> StoreResult<()> {
    // Close existing connection if re-initializing
    if g.conn.is_some() {
        try_flush_held_telemetry(g)?;
        g.held_telemetry.clear(); // rows of the old database never go into the new one
        g.writer_busy_until = DateTime::MIN_VALUE;
        close_writer(g);
        g.current_session_id = 0;
        debug_line("[LocalStore] Closed previous connection for re-init");
    }

    let data_folder = match base_path.filter(|p| !p.is_empty()) {
        // Per-user data folder provided
        Some(path) => Path::new(path).to_path_buf(),
        // Fall back to the data folder belonging to the current desktop executable.
        None => writable_profile_folder().join("Data"),
    };

    std::fs::create_dir_all(&data_folder)?;
    let db_path = data_folder.join("telemetry.db");
    g.db_path = db_path.to_string_lossy().into_owned();

    let conn = Connection::open(&db_path)?;
    prepare(&conn, DEFAULT_TIMEOUT_SECONDS)?;
    use_write_ahead_log(&conn);
    // The C# keeps the connection from here on, also when what follows fails
    let conn = g.conn.insert(conn);

    create_tables(conn)?;
    migrate_if_needed(conn)?;
    close_unended_recordings(conn)?;
    g.total_records = convert_to_i32(scalar(g.writer()?, "SELECT COUNT(*) FROM telemetry", &[])?)?;
    Ok(())
}

/// A recording of this app that never ended (the app closed or crashed during the race, or another game was started:
/// ACC to RaceRoom, 26 October 2026) ends at its last frame. Without ended_at its upload is never completed and the
/// server keeps its laps out of every ranking for good. Nothing records while the database opens; older and
/// downloaded sessions are left as they are.
fn close_unended_recordings(conn: &Connection) -> StoreResult<()> {
    let closed = exec(
        conn,
        "UPDATE sessions SET ended_at = COALESCE(
                (SELECT MAX(t.timestamp) FROM telemetry t WHERE t.session_id = sessions.id), started_at)
            WHERE ended_at IS NULL AND sync_origin = 'local'",
        &[],
    )?;
    if closed > 0 {
        debug_line(&format!("[LocalStore] {closed} unended recording(s) closed at their last frame"));
    }
    Ok(())
}

fn create_tables(conn: &Connection) -> StoreResult<()> {
    let sql = crlf(MAIN_SCHEMA);
    add_missing_columns(conn, &sql)?;
    conn.execute_batch(&sql)?;
    super::drift::ensure_drift_tables(conn)?;
    super::modes::ensure_mode_tables(conn)?;
    super::coach::ensure_coach_tables(conn)?;
    super::practice::ensure_practice_tables(conn)?;
    super::memory::ensure_memory_tables(conn)?;
    super::ai_laps::ensure_ai_lap_tables(conn)?;
    Ok(())
}

/// Migrate old database schemas to the new expanded format.
fn migrate_if_needed(conn: &Connection) -> StoreResult<()> {
    // v0.9.5: Local rating tables for offline SR + XP calculation
    if conn.prepare("SELECT id FROM local_driver_ratings LIMIT 0").is_err() {
        debug_line("[LocalStore] Creating local_driver_ratings and local_rating_history tables...");
        conn.execute_batch(&crlf(RATINGS_SCHEMA))?;
        debug_line("[LocalStore] Rating tables created.");
    }
    Ok(())
}

/// An older database gets every column the schema has and its tables lack: the schema is built in memory and the two
/// compared table by table. Inserts name every column, so one missing column lost every frame of a drive. Tables the
/// database doesn't have yet are left to the schema, which creates them whole.
pub(crate) fn add_missing_columns(conn: &Connection, schema: &str) -> StoreResult<()> {
    let model = Connection::open_in_memory()?;
    model.execute_batch(schema)?;

    for table in strings(&model, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'")? {
        let present: HashSet<String> =
            strings(conn, &format!("SELECT name FROM pragma_table_info('{table}')"))?.into_iter().collect();
        if present.is_empty() {
            continue;
        }

        query(
            &model,
            &format!("SELECT name, type, \"notnull\", dflt_value FROM pragma_table_info('{table}')"),
            &[],
            |r| {
                let name = r.string(0)?;
                if present.contains(&name) {
                    return Ok(());
                }
                let mut definition = r.string(1)?;
                if r.int64(2)? != 0 {
                    definition += " NOT NULL";
                }
                if !r.is_null(3)? {
                    definition += " DEFAULT ";
                    definition += &r.string(3)?;
                }
                try_add_column(conn, &table, &name, &definition);
                Ok(())
            },
        )?;
    }
    Ok(())
}

fn strings(conn: &Connection, sql: &str) -> StoreResult<Vec<String>> {
    let mut values = Vec::new();
    query(conn, sql, &[], |r| {
        values.push(r.string(0)?);
        Ok(())
    })?;
    Ok(values)
}

fn try_add_column(conn: &Connection, table: &str, column: &str, definition: &str) {
    // Column already exists, ignore
    let _ = conn.execute_batch(&format!("ALTER TABLE {table} ADD COLUMN {column} {definition}"));
}

/// Compute weather summary statistics from per-frame telemetry data.
fn compute_weather_summary(conn: &Connection, session_id: i32) {
    let computed = (|| -> StoreResult<()> {
        let sql = "SELECT AVG(rain_density), MAX(rain_density),
                               AVG(ambient_temp), MIN(ambient_temp), MAX(ambient_temp),
                               AVG(track_temp), AVG(wind_speed)
                        FROM telemetry WHERE session_id = @id";
        let summary = query_first(conn, sql, &p! { "@id" => session_id }, |r| {
            if r.is_null(0)? {
                return Ok(None);
            }
            let mut values = [0f32; 7];
            for (i, value) in values.iter_mut().enumerate() {
                *value = r.float(i)?;
            }
            Ok(Some(values))
        })?;

        if let Some(Some(v)) = summary {
            let update_sql = "UPDATE sessions SET
                                    weather_avg_rain = @avgRain, weather_max_rain = @maxRain,
                                    weather_avg_ambient_temp = @avgAmb, weather_min_ambient_temp = @minAmb,
                                    weather_max_ambient_temp = @maxAmb,
                                    weather_avg_track_temp = @avgTrack, weather_avg_wind_speed = @avgWind
                                  WHERE id = @id";
            exec(
                conn,
                update_sql,
                &p! {
                    "@avgRain" => v[0],
                    "@maxRain" => v[1],
                    "@avgAmb" => v[2],
                    "@minAmb" => v[3],
                    "@maxAmb" => v[4],
                    "@avgTrack" => v[5],
                    "@avgWind" => v[6],
                    "@id" => session_id,
                },
            )?;
            debug_line(&format!("[LocalStore] Weather summary computed for session {session_id}"));
        }
        Ok(())
    })();
    if let Err(e) = computed {
        debug_line(&format!("[LocalStore] Weather summary failed: {e}"));
    }
}

fn hold_telemetry(g: &mut Inner, record: TelemetryRecord, time: String) {
    let session = g.current_session_id;
    g.held_telemetry.push((record, session, time));
    if g.held_telemetry.len() <= MAX_HELD_TELEMETRY {
        return;
    }
    g.held_telemetry.remove(0);
    let dropped_before = g.telemetry_rows_dropped;
    g.telemetry_rows_dropped += 1;
    if dropped_before == 0 {
        g.log("database locked for over a minute: the oldest telemetry rows are dropped");
    }
}

/// The held rows in their own order; stops (keeping the rest) at the first one the database refuses.
fn flush_held_telemetry(g: &mut Inner) -> StoreResult<()> {
    let held = std::mem::take(&mut g.held_telemetry);
    let mut saved = 0;
    let mut result = Ok(());
    for (record, session_id, time) in &held {
        match insert_telemetry(g, record, *session_id, time) {
            Ok(_) => saved += 1,
            Err(e) => {
                result = Err(e);
                break;
            }
        }
    }
    g.held_telemetry = held.into_iter().skip(saved).collect();
    if saved > 0 && g.held_telemetry.is_empty() {
        g.log(&format!("database free again: {saved} held rows saved"));
    }
    result
}

/// Held rows in if the database lets them; still locked, they wait for the next save.
fn try_flush_held_telemetry(g: &mut Inner) -> StoreResult<()> {
    if g.held_telemetry.is_empty() || g.conn.is_none() {
        return Ok(());
    }
    match flush_held_telemetry(g) {
        Err(e) if e.is_busy() => {
            g.writer_busy_until = DateTime::utc_now().add_seconds(BUSY_BACK_OFF);
            Ok(())
        }
        other => other,
    }
}

const INSERT_TELEMETRY_SQL: &str = "INSERT INTO telemetry
            (session_id, timestamp,
             lap, lap_distance, current_sector, lap_invalidated, position, tyres_out, track_limits_json,
             lap_time, sector1_time, sector2_time, sector3_time, split_ahead, split_behind,
             throttle, brake, steering, clutch, handbrake,
             speed, rpm, gear, boost_amount, engine_torque, turbo_boost, brake_bias,
             fuel_level,
             local_accel_x, local_accel_y, local_accel_z,
             orientation_x, orientation_y, orientation_z,
             world_pos_x, world_pos_y, world_pos_z,
             angular_vel_x, angular_vel_y, angular_vel_z,
             local_vel_x, local_vel_y, local_vel_z,
             tyre_temp_fl, tyre_temp_fr, tyre_temp_rl, tyre_temp_rr,
             tyre_temp_left_fl, tyre_temp_left_fr, tyre_temp_left_rl, tyre_temp_left_rr,
             tyre_temp_center_fl, tyre_temp_center_fr, tyre_temp_center_rl, tyre_temp_center_rr,
             tyre_temp_right_fl, tyre_temp_right_fr, tyre_temp_right_rl, tyre_temp_right_rr,
             tyre_wear_fl, tyre_wear_fr, tyre_wear_rl, tyre_wear_rr,
             tyre_pressure_fl, tyre_pressure_fr, tyre_pressure_rl, tyre_pressure_rr,
             brake_temp_fl, brake_temp_fr, brake_temp_rl, brake_temp_rr,
             brake_damage_fl, brake_damage_fr, brake_damage_rl, brake_damage_rr,
             suspension_damage_fl, suspension_damage_fr, suspension_damage_rl, suspension_damage_rr,
             suspension_travel_fl, suspension_travel_fr, suspension_travel_rl, suspension_travel_rr,
             ride_height_fl, ride_height_fr, ride_height_rl, ride_height_rr,
             tyre_rps_fl, tyre_rps_fr, tyre_rps_rl, tyre_rps_rr,
             terrain_fl, terrain_fr, terrain_rl, terrain_rr,
             tyre_tread_temp_fl, tyre_tread_temp_fr, tyre_tread_temp_rl, tyre_tread_temp_rr,
             tyre_layer_temp_fl, tyre_layer_temp_fr, tyre_layer_temp_rl, tyre_layer_temp_rr,
             tyre_carcass_temp_fl, tyre_carcass_temp_fr, tyre_carcass_temp_rl, tyre_carcass_temp_rr,
             tyre_rim_temp_fl, tyre_rim_temp_fr, tyre_rim_temp_rl, tyre_rim_temp_rr,
             tyre_air_temp_fl, tyre_air_temp_fr, tyre_air_temp_rl, tyre_air_temp_rr,
             tyre_height_fl, tyre_height_fr, tyre_height_rl, tyre_height_rr,
             wheel_pos_y_fl, wheel_pos_y_fr, wheel_pos_y_rl, wheel_pos_y_rr,
             tyre_slip_angle_fl, tyre_slip_angle_fr, tyre_slip_angle_rl, tyre_slip_angle_rr,
             tyre_load_fl, tyre_load_fr, tyre_load_rl, tyre_load_rr,
             tyre_camber_fl, tyre_camber_fr, tyre_camber_rl, tyre_camber_rr,
             tyre_mz_fl, tyre_mz_fr, tyre_mz_rl, tyre_mz_rr, steering_torque, ffb_raw,
             oil_temp, water_temp, ambient_temp, track_temp,
             aero_damage, engine_damage, crash_state,
             clutch_temp, clutch_wear,
             pit_mode, pit_schedule, flag_colour, flag_reason, yellow_flag_state,
             drs_state, ers_mode, battery_charge, electric_motor_state, brake_migration, motor_map,
             rain_density, snow_density, wind_speed,
             wing_front, wing_rear,
             world_fastest_s1, world_fastest_s2, world_fastest_s3, num_sectors)
            VALUES
            (@session, @time,
             @lap, @dist, @sector, @invalid, @pos, @tyresOut, @trackLimits,
             @laptime, @s1, @s2, @s3, @splitAhead, @splitBehind,
             @throttle, @brake, @steering, @clutch, @handbrake,
             @speed, @rpm, @gear, @boost, @torque, @turbo, @brakeBias,
             @fuel,
             @lax, @lay, @laz,
             @ox, @oy, @oz,
             @wpx, @wpy, @wpz,
             @avx, @avy, @avz,
             @lvx, @lvy, @lvz,
             @ttfl, @ttfr, @ttrl, @ttrr,
             @ttlfl, @ttlfr, @ttlrl, @ttlrr,
             @ttcfl, @ttcfr, @ttcrl, @ttcrr,
             @ttrfl, @ttrfr, @ttrrl, @ttrrr,
             @twfl, @twfr, @twrl, @twrr,
             @tpfl, @tpfr, @tprl, @tprr,
             @btfl, @btfr, @btrl, @btrr,
             @bdfl, @bdfr, @bdrl, @bdrr,
             @sdfl, @sdfr, @sdrl, @sdrr,
             @stfl, @stfr, @strl, @strr,
             @rhfl, @rhfr, @rhrl, @rhrr,
             @rpsfl, @rpsfr, @rpsrl, @rpsrr,
             @terfl, @terfr, @terrl, @terrr,
             @trdfl, @trdfr, @trdrl, @trdrr,
             @tlyfl, @tlyfr, @tlyrl, @tlyrr,
             @tcrfl, @tcrfr, @tcrrl, @tcrrr,
             @trmfl, @trmfr, @trmrl, @trmrr,
             @taifl, @taifr, @tairl, @tairr,
             @thfl, @thfr, @thrl, @thrr,
             @wpyfl, @wpyfr, @wpyrl, @wpyrr,
             @tsafl, @tsafr, @tsarl, @tsarr,
             @tldfl, @tldfr, @tldrl, @tldrr,
             @tcbfl, @tcbfr, @tcbrl, @tcbrr,
             @tmzfl, @tmzfr, @tmzrl, @tmzrr, @steerTq, @ffbRaw,
             @oilT, @waterT, @ambT, @trackT,
             @aeroDmg, @engDmg, @crash,
             @clutchT, @clutchW,
             @pitMode, @pitSched, @flagCol, @flagReason, @yflag,
             @drs, @ers, @battery, @motor, @migration, @motorMap,
             @rain, @snow, @wind,
             @wingF, @wingR,
             @wfs1, @wfs2, @wfs3, @numSec)";

/// `AddFloat3` and `AddFloat4`: the first `N` of the array, 0 where it is shorter or missing.
fn add_floats<'a, const N: usize>(params: &mut Vec<(&'a str, Value)>, names: [&'a str; N], arr: &Option<Vec<f32>>) {
    for (i, name) in names.into_iter().enumerate() {
        let value = arr.as_ref().and_then(|a| a.get(i)).copied().unwrap_or(0.0);
        params.push((name, Value::Real(f64::from(value))));
    }
}

/// NULL for a channel the game does not give, so "not given" stays apart from a real zero.
fn add_float4_or_null<'a>(params: &mut Vec<(&'a str, Value)>, names: [&'a str; 4], arr: &Option<Vec<f32>>) {
    for (i, name) in names.into_iter().enumerate() {
        let value = match arr {
            Some(a) if a.len() == 4 && a[i].is_finite() => Value::Real(f64::from(a[i])),
            _ => Value::Null,
        };
        params.push((name, value));
    }
}

fn insert_telemetry(g: &mut Inner, record: &TelemetryRecord, session_id: i32, time: &str) -> StoreResult<i32> {
    let conn = g.writer()?;
    let terrain = |i: usize| record.terrain.as_ref().and_then(|t| t.get(i)).map_or(0, |v| *v as i32);

    let mut params: Vec<(&str, Value)> = p! {
        "@session" => session_id,
        "@time" => time,
        "@tyresOut" => if (0..=4).contains(&record.tyres_out) { Some(record.tyres_out) } else { None },
        "@trackLimits" => record.track_limits_json.as_ref(),

        // Position & Lap
        "@lap" => record.lap,
        "@dist" => record.lap_distance,
        "@sector" => record.current_sector,
        "@invalid" => i32::from(record.lap_invalidated),
        "@pos" => record.position,

        // Timing
        "@laptime" => record.lap_time,
        "@s1" => record.sector1_time,
        "@s2" => record.sector2_time,
        "@s3" => record.sector3_time,
        "@splitAhead" => record.split_ahead,
        "@splitBehind" => record.split_behind,

        // Inputs
        "@throttle" => record.throttle,
        "@brake" => record.brake,
        "@steering" => record.steering,
        "@clutch" => record.clutch,
        "@handbrake" => record.handbrake,

        // Car State
        "@speed" => record.speed,
        "@rpm" => record.rpm,
        "@gear" => record.gear,
        "@boost" => record.boost_amount,
        "@torque" => record.engine_torque,
        "@turbo" => record.turbo_boost,
        "@brakeBias" => record.brake_bias,

        // Fuel
        "@fuel" => record.fuel_level,

        // Terrain (int array)
        "@terfl" => terrain(0),
        "@terfr" => terrain(1),
        "@terrl" => terrain(2),
        "@terrr" => terrain(3),

        "@steerTq" => if record.steering_shaft_torque.is_finite() { Some(record.steering_shaft_torque) } else { None },
        "@ffbRaw" => record.steering_force_raw.is_finite().then_some(record.steering_force_raw),

        // Temperatures
        "@oilT" => record.oil_temp,
        "@waterT" => record.water_temp,
        "@ambT" => record.ambient_temp,
        "@trackT" => record.track_temp,

        // Damage
        "@aeroDmg" => record.aero_damage,
        "@engDmg" => record.engine_damage,
        "@crash" => record.crash_state,

        // Clutch
        "@clutchT" => record.clutch_temp,
        "@clutchW" => record.clutch_wear,

        // Pit & Flags
        "@pitMode" => record.pit_mode,
        "@pitSched" => record.pit_schedule,
        "@flagCol" => record.flag_colour,
        "@flagReason" => record.flag_reason,
        "@yflag" => record.yellow_flag_state,

        // DRS/ERS
        "@drs" => record.drs_state,
        "@ers" => record.ers_mode,
        "@battery" => if record.battery_charge < 0.0 { None } else { Some(record.battery_charge) },
        "@motor" => record.electric_motor_state,
        "@migration" => if record.brake_migration < 0.0 { None } else { Some(record.brake_migration) },
        "@motorMap" => if record.motor_map < 0 { None } else { Some(record.motor_map) },

        // Weather
        "@rain" => record.rain_density,
        "@snow" => record.snow_density,
        "@wind" => record.wind_speed,

        // Wings
        "@wingF" => record.wing_front,
        "@wingR" => record.wing_rear,

        // Sector benchmarks
        "@wfs1" => record.world_fastest_s1,
        "@wfs2" => record.world_fastest_s2,
        "@wfs3" => record.world_fastest_s3,
        "@numSec" => record.num_sectors,
    };

    // G-forces / Motion
    add_floats(&mut params, ["@lax", "@lay", "@laz"], &record.local_acceleration);
    add_floats(&mut params, ["@ox", "@oy", "@oz"], &record.orientation);
    add_floats(&mut params, ["@wpx", "@wpy", "@wpz"], &record.world_position);
    add_floats(&mut params, ["@avx", "@avy", "@avz"], &record.angular_velocity);
    add_floats(&mut params, ["@lvx", "@lvy", "@lvz"], &record.local_velocity);

    // Tyres (all 4-element arrays)
    add_floats(&mut params, ["@ttfl", "@ttfr", "@ttrl", "@ttrr"], &record.tyre_temp);
    add_floats(&mut params, ["@ttlfl", "@ttlfr", "@ttlrl", "@ttlrr"], &record.tyre_temp_left);
    add_floats(&mut params, ["@ttcfl", "@ttcfr", "@ttcrl", "@ttcrr"], &record.tyre_temp_center);
    add_floats(&mut params, ["@ttrfl", "@ttrfr", "@ttrrl", "@ttrrr"], &record.tyre_temp_right);
    add_floats(&mut params, ["@twfl", "@twfr", "@twrl", "@twrr"], &record.tyre_wear);
    add_floats(&mut params, ["@tpfl", "@tpfr", "@tprl", "@tprr"], &record.tyre_pressure);
    add_floats(&mut params, ["@btfl", "@btfr", "@btrl", "@btrr"], &record.brake_temp);
    add_floats(&mut params, ["@bdfl", "@bdfr", "@bdrl", "@bdrr"], &record.brake_damage);
    add_floats(&mut params, ["@sdfl", "@sdfr", "@sdrl", "@sdrr"], &record.suspension_damage);
    add_floats(&mut params, ["@stfl", "@stfr", "@strl", "@strr"], &record.suspension_travel);
    add_floats(&mut params, ["@rhfl", "@rhfr", "@rhrl", "@rhrr"], &record.ride_height);
    add_floats(&mut params, ["@rpsfl", "@rpsfr", "@rpsrl", "@rpsrr"], &record.tyre_rps);

    // Detailed tyre temps
    add_floats(&mut params, ["@trdfl", "@trdfr", "@trdrl", "@trdrr"], &record.tyre_tread_temp);
    add_floats(&mut params, ["@tlyfl", "@tlyfr", "@tlyrl", "@tlyrr"], &record.tyre_layer_temp);
    add_floats(&mut params, ["@tcrfl", "@tcrfr", "@tcrrl", "@tcrrr"], &record.tyre_carcass_temp);
    add_floats(&mut params, ["@trmfl", "@trmfr", "@trmrl", "@trmrr"], &record.tyre_rim_temp);
    add_floats(&mut params, ["@taifl", "@taifr", "@tairl", "@tairr"], &record.tyre_air_temp);
    add_floats(&mut params, ["@thfl", "@thfr", "@thrl", "@thrr"], &record.tyre_height);
    add_floats(&mut params, ["@wpyfl", "@wpyfr", "@wpyrl", "@wpyrr"], &record.wheel_pos_y);
    add_float4_or_null(&mut params, ["@tsafl", "@tsafr", "@tsarl", "@tsarr"], &record.tyre_slip_angle);
    add_float4_or_null(&mut params, ["@tldfl", "@tldfr", "@tldrl", "@tldrr"], &record.tyre_load);
    add_float4_or_null(&mut params, ["@tcbfl", "@tcbfr", "@tcbrl", "@tcbrr"], &record.tyre_camber);
    add_float4_or_null(&mut params, ["@tmzfl", "@tmzfr", "@tmzrl", "@tmzrr"], &record.tyre_aligning_torque);

    // One command for the whole session, prepared once: parsing this 150-column insert on every row cost as much as
    // writing it (17 October 2026). A second at most on a locked database (the default is 30): this runs on the UI
    // thread, the row can wait instead.
    conn.busy_timeout(Duration::from_secs(1))?;
    let inserted = exec_cached(conn, INSERT_TELEMETRY_SQL, &params);
    conn.busy_timeout(Duration::from_secs(DEFAULT_TIMEOUT_SECONDS))?;
    inserted?;
    let id = conn.last_insert_rowid() as i32;
    g.total_records += 1;
    Ok(id)
}

fn read_lap_time(r: &Row) -> StoreResult<SyncLapTime> {
    Ok(SyncLapTime {
        local_id: r.int32(0)?,
        lap_number: r.int32(1)?,
        lap_time: r.float(2)?,
        sector1: r.float_or_null(3)?,
        sector2: r.float_or_null(4)?,
        sector3: r.float_or_null(5)?,
        valid: r.int32(6)? == 1,
        timestamp: r.string(7)?,
    })
}

pub(crate) fn partial_synced_sessions(conn: &Connection) -> StoreResult<Vec<(i32, i32, String)>> {
    let mut sessions = Vec::new();
    // Sessions that have a server_id (already created on server) but still have unsynced telemetry. Through the index
    // on synced: the EXISTS per session it used to be walked every telemetry row of every uploaded session, 1.4 s on
    // 1.7 million rows, on the UI thread and three times per sync (2 October 2026). Now about 5 ms.
    let sql = "SELECT s.id, s.server_id, s.track FROM sessions s
                    WHERE s.server_id IS NOT NULL
                    AND (s.id IN (SELECT t.session_id FROM telemetry t WHERE t.synced = 0)
                         OR s.id IN (SELECT session_id FROM pending_telemetry_batches))";
    query(conn, sql, &[], |r| {
        sessions.push((r.int32(0)?, r.int32(1)?, r.string(2)?));
        Ok(())
    })?;
    Ok(sessions)
}

pub(crate) fn unsynced_telemetry(conn: &Connection, session_id: i32, batch_size: i32) -> StoreResult<Vec<SyncTelemetry>> {
    let mut records = Vec::new();
    // Query all telemetry fields for full sync to server
    let sql = "SELECT id, timestamp,
                    lap, lap_distance, current_sector, lap_invalidated, position,
                    lap_time, sector1_time, sector2_time, sector3_time, split_ahead, split_behind,
                    throttle, brake, steering, clutch, handbrake,
                    speed, rpm, gear, boost_amount, engine_torque, turbo_boost, brake_bias,
                    fuel_level,
                    local_accel_x, local_accel_y, local_accel_z,
                    orientation_x, orientation_y, orientation_z,
                    world_pos_x, world_pos_y, world_pos_z,
                    angular_vel_x, angular_vel_y, angular_vel_z,
                    local_vel_x, local_vel_y, local_vel_z,
                    tyre_temp_fl, tyre_temp_fr, tyre_temp_rl, tyre_temp_rr,
                    tyre_temp_left_fl, tyre_temp_left_fr, tyre_temp_left_rl, tyre_temp_left_rr,
                    tyre_temp_center_fl, tyre_temp_center_fr, tyre_temp_center_rl, tyre_temp_center_rr,
                    tyre_temp_right_fl, tyre_temp_right_fr, tyre_temp_right_rl, tyre_temp_right_rr,
                    tyre_wear_fl, tyre_wear_fr, tyre_wear_rl, tyre_wear_rr,
                    tyre_pressure_fl, tyre_pressure_fr, tyre_pressure_rl, tyre_pressure_rr,
                    brake_temp_fl, brake_temp_fr, brake_temp_rl, brake_temp_rr,
                    brake_damage_fl, brake_damage_fr, brake_damage_rl, brake_damage_rr,
                    suspension_damage_fl, suspension_damage_fr, suspension_damage_rl, suspension_damage_rr,
                    suspension_travel_fl, suspension_travel_fr, suspension_travel_rl, suspension_travel_rr,
                    ride_height_fl, ride_height_fr, ride_height_rl, ride_height_rr,
                    tyre_rps_fl, tyre_rps_fr, tyre_rps_rl, tyre_rps_rr,
                    terrain_fl, terrain_fr, terrain_rl, terrain_rr,
                    tyre_tread_temp_fl, tyre_tread_temp_fr, tyre_tread_temp_rl, tyre_tread_temp_rr,
                    tyre_layer_temp_fl, tyre_layer_temp_fr, tyre_layer_temp_rl, tyre_layer_temp_rr,
                    tyre_carcass_temp_fl, tyre_carcass_temp_fr, tyre_carcass_temp_rl, tyre_carcass_temp_rr,
                    tyre_rim_temp_fl, tyre_rim_temp_fr, tyre_rim_temp_rl, tyre_rim_temp_rr,
                    tyre_air_temp_fl, tyre_air_temp_fr, tyre_air_temp_rl, tyre_air_temp_rr,
                    tyre_height_fl, tyre_height_fr, tyre_height_rl, tyre_height_rr,
                    wheel_pos_y_fl, wheel_pos_y_fr, wheel_pos_y_rl, wheel_pos_y_rr,
                    oil_temp, water_temp, ambient_temp, track_temp,
                    aero_damage, engine_damage, crash_state,
                    clutch_temp, clutch_wear,
                    pit_mode, pit_schedule, flag_colour, flag_reason, yellow_flag_state,
                    drs_state, ers_mode,
                    rain_density, snow_density, wind_speed,
                    wing_front, wing_rear,
                    world_fastest_s1, world_fastest_s2, world_fastest_s3, num_sectors,
                    tyres_out
                    FROM telemetry WHERE session_id = @session AND synced = 0 ORDER BY id LIMIT @limit";
    query(conn, sql, &p! { "@session" => session_id, "@limit" => batch_size }, |r| {
        records.push(read_sync_telemetry(r)?);
        Ok(())
    })?;
    Ok(records)
}

pub(crate) fn insert_pulled_session(conn: &Connection, session: &Json) -> StoreResult<i32> {
    let sql = "INSERT INTO sessions (track, track_variation, car, car_class, session_type, track_length,
                        started_at, ended_at, game_name,
                        weather_ambient_temp, weather_track_temp, weather_rain_density, weather_wind_speed,
                        setup_brake_bias, setup_wing_front, setup_wing_rear, setup_fuel_capacity, setup_fuel_start,
                        setup_anti_lock, setup_traction_control,
                        setup_tyre_pressure_fl, setup_tyre_pressure_fr, setup_tyre_pressure_rl, setup_tyre_pressure_rr,
                        setup_ride_height_fl, setup_ride_height_fr, setup_ride_height_rl, setup_ride_height_rr,
                        setup_ers_mode, setup_max_rpm, setup_num_gears,
                        synced, server_id, pull_completed, pull_offset, client_session_id, sync_origin)
                    VALUES (@track, @trackVar, @car, @carClass, @type, @trackLen,
                        @startedAt, @endedAt, @gameName,
                        @ambTemp, @trackTmp, @rain, @wind,
                        @bb, @wf, @wr, @fc, @fs, @al, @tc,
                        @tpfl, @tpfr, @tprl, @tprr,
                        @rhfl, @rhfr, @rhrl, @rhrr,
                        @ers, @rpm, @gears,
                        1, @serverId, 0, 0, @clientSessionId, 'server')";
    let f = |prop: &str| get_json_float(session, prop);
    exec(
        conn,
        sql,
        &p! {
            "@track" => get_json_string(session, "track_name"),
            "@trackVar" => get_json_string_or_null(session, "track_variation"),
            "@car" => get_json_string(session, "car_name"),
            "@carClass" => get_json_string_or_null(session, "car_class"),
            "@type" => get_json_string(session, "session_type"),
            "@trackLen" => f("track_length"),
            "@startedAt" => get_json_string(session, "started_at"),
            "@endedAt" => get_json_string_or_null(session, "ended_at"),
            "@gameName" => get_json_string_or_null(session, "game_name"),
            "@ambTemp" => get_json_float_or_null(session, "weather_ambient_temp"),
            "@trackTmp" => get_json_float_or_null(session, "weather_track_temp"),
            "@rain" => get_json_float_or_null(session, "weather_rain_density"),
            "@wind" => get_json_float_or_null(session, "weather_wind_speed"),
            "@bb" => f("setup_brake_bias"),
            "@wf" => f("setup_wing_front"),
            "@wr" => f("setup_wing_rear"),
            "@fc" => f("setup_fuel_capacity"),
            "@fs" => f("setup_fuel_start"),
            "@al" => get_json_int(session, "setup_anti_lock")?,
            "@tc" => get_json_int(session, "setup_traction_control")?,
            "@tpfl" => f("setup_tyre_pressure_fl"),
            "@tpfr" => f("setup_tyre_pressure_fr"),
            "@tprl" => f("setup_tyre_pressure_rl"),
            "@tprr" => f("setup_tyre_pressure_rr"),
            "@rhfl" => f("setup_ride_height_fl"),
            "@rhfr" => f("setup_ride_height_fr"),
            "@rhrl" => f("setup_ride_height_rl"),
            "@rhrr" => f("setup_ride_height_rr"),
            "@ers" => get_json_int(session, "setup_ers_mode")?,
            "@rpm" => f("setup_max_rpm"),
            "@gears" => get_json_int(session, "setup_num_gears")?,
            "@serverId" => get_json_int(session, "id")?,
            "@clientSessionId" => get_json_string_or_null(session, "client_session_id"),
        },
    )?;

    Ok(conn.last_insert_rowid() as i32)
}

// JSON helper methods for pull-sync

/// `JsonElement.ToString()`: a string as it is, true and false as .NET names them, anything else as its JSON text
/// (a number as this port's JSON writer writes it, which is not always the text the server sent: 1.50 becomes 1.5).
pub(crate) fn json_element_to_string(value: &Json) -> String {
    match value {
        Json::String(s) => s.clone(),
        Json::Bool(true) => "True".to_string(),
        Json::Bool(false) => "False".to_string(),
        Json::Null => String::new(),
        other => other.to_string(),
    }
}

fn get_json_string(el: &Json, prop: &str) -> String {
    get_json_string_or_null(el, prop).unwrap_or_default()
}

fn get_json_string_or_null(el: &Json, prop: &str) -> Option<String> {
    el.get(prop).filter(|v| !v.is_null()).map(json_element_to_string)
}

fn get_json_float(el: &Json, prop: &str) -> f32 {
    get_json_float_or_null(el, prop).unwrap_or(0.0)
}

fn get_json_float_or_null(el: &Json, prop: &str) -> Option<f32> {
    el.get(prop).and_then(Json::as_f64).map(|v| v as f32)
}

/// `JsonElement.GetInt32()`: a number that is no whole number of 32 bits is a `FormatException`.
pub(crate) fn json_get_int32(value: &Json) -> StoreResult<i32> {
    value
        .as_i64()
        .and_then(|v| i32::try_from(v).ok())
        .ok_or_else(|| StoreError::Format("One of the identified items was in an invalid format.".to_string()))
}

fn get_json_int(el: &Json, prop: &str) -> StoreResult<i32> {
    match el.get(prop) {
        Some(value) if value.is_number() => json_get_int32(value),
        Some(Json::Bool(true)) => Ok(1),
        _ => Ok(0),
    }
}

pub(crate) fn unsynced_session_count(conn: &Connection) -> StoreResult<i32> {
    convert_to_i32(scalar(conn, "SELECT COUNT(*) FROM sessions WHERE synced = 0 AND server_id IS NULL", &[])?)
}

pub(crate) fn unsynced_telemetry_count(conn: &Connection) -> StoreResult<i32> {
    convert_to_i32(scalar(conn, "SELECT COUNT(*) FROM telemetry WHERE synced = 0", &[])?)
}

pub(crate) fn unsynced_lap_time_count(conn: &Connection) -> StoreResult<i32> {
    convert_to_i32(scalar(conn, "SELECT COUNT(*) FROM lap_times WHERE synced = 0", &[])?)
}

fn replace_translations(conn:&Connection,lang:&str,translations:&[CoachingTranslation])->StoreResult<()> {
            // Clear existing translations for this language
            exec(conn, "DELETE FROM coaching_translations WHERE lang = @lang", &p! { "@lang" => lang })?;

            for t in translations {
                exec_cached(
                    conn,
                    "
                    INSERT INTO coaching_translations (coach, trigger_type, lang, variant_index, response_text, is_static, has_audio, audio_filename)
                    VALUES (@coach, @trigger, @lang, @idx, @text, @static, @audio, @filename)",
                    &p! {
                        "@coach" => &t.coach,
                        "@trigger" => &t.trigger_type,
                        "@lang" => lang,
                        "@idx" => t.variant_index,
                        "@text" => &t.text,
                        "@static" => i32::from(t.is_static),
                        "@audio" => i32::from(t.has_audio),
                        "@filename" => t.audio_filename.as_ref(),
                    },
                )?;
            }
    Ok(())
}

pub(crate) fn save_coach_setting(conn: &Connection, key: &str, value: &str) -> StoreResult<()> {
    exec(
        conn,
        "
            INSERT INTO coach_settings (setting_key, setting_value, updated_at, synced)
            VALUES (@key, @value, @now, 0)
            ON CONFLICT(setting_key) DO UPDATE SET
                setting_value = @value,
                updated_at = @now,
                synced = 0",
        &p! { "@key" => key, "@value" => value, "@now" => DateTime::utc_now().to_o() },
    )?;
    Ok(())
}

/// `ExecuteScalar() as string`: the value when it is a text, else nothing.
pub(crate) fn coach_setting(conn: &Connection, key: &str) -> StoreResult<Option<String>> {
    Ok(match scalar(conn, "SELECT setting_value FROM coach_settings WHERE setting_key = @key", &p! { "@key" => key })? {
        Some(Value::Text(text)) => Some(text),
        _ => None,
    })
}

/// Translates a lap_times lap number to the telemetry.lap that belongs to it.
/// telemetry.lap is LapsCompleted during the sample (0-based, the first lap is 0), lap_times.lap_number is
/// LapsCompleted after the lap is done. The same physical lap is therefore in telemetry under lap_number - 1. That is
/// checked with the lap's duration; only when lap_number - 1 clearly does not fit and lap_number itself does, that
/// one is taken. The stored data is left alone, so sessions already synced work without a migration.
///
/// `expected_lap_time`: the lap time from the lap list; `None` = look it up in lap_times.
pub fn resolve_telemetry_lap(
    conn: &Connection,
    session_id: i64,
    lap_number: i32,
    expected_lap_time: Option<f64>,
) -> StoreResult<i32> {
    let primary = lap_number - 1;

    let expected = match expected_lap_time.filter(|t| *t > 0.0) {
        Some(expected) => expected,
        None => {
            let v = scalar(
                conn,
                "SELECT MIN(lap_time) FROM lap_times
                WHERE session_id = @sid AND lap_number = @lap AND lap_time > 0",
                &p! { "@sid" => session_id, "@lap" => lap_number },
            )?;
            if matches!(v, None | Some(Value::Null)) {
                return Ok(primary);
            }
            convert_to_f64(v)?
        }
    };

    // The duration per candidate. The timer must start at ~0 in that lap: after the finish lap_time stays at the
    // last lap time in AMS2, and that "lap" must not match.
    let mut diffs: HashMap<i32, f64> = HashMap::new();
    query(
        conn,
        "SELECT lap, MAX(lap_time), MIN(lap_time) FROM telemetry
                WHERE session_id = @sid AND lap IN (@primary, @lap) AND lap_time >= 0
                GROUP BY lap",
        &p! { "@sid" => session_id, "@primary" => primary, "@lap" => lap_number },
        |r| {
            if r.m_double(2)? < 5.0 {
                diffs.insert(r.m_int32(0)?, (r.m_double(1)? - expected).abs());
            }
            Ok(())
        },
    )?;

    let primary_off = diffs.get(&primary).is_none_or(|d| *d > LAP_DURATION_MISMATCH);
    if primary_off && diffs.get(&lap_number).is_some_and(|d| *d <= LAP_DURATION_EXACT) {
        debug_line(&format!(
            "[LocalStore] Lap {session_id}:{lap_number} matcht telemetry-ronde {lap_number} i.p.v. {primary} (duur)"
        ));
        return Ok(lap_number);
    }
    Ok(primary)
}

fn read_frames(
    conn: &Connection,
    sql: &str,
    params: &Params,
    frames: &mut Vec<(LocalLapPositionPoint, DateTime)>,
) -> StoreResult<()> {
    query(conn, sql, params, |r| {
        let d = |i: usize| -> StoreResult<f64> {
            if r.m_is_null(i)? {
                Ok(0.0)
            } else {
                r.m_double(i)
            }
        };
        let p = LocalLapPositionPoint {
            x: d(0)?,
            z: d(1)?,
            dist: d(2)?,
            speed: d(3)?,
            throttle: d(4)?,
            brake: d(5)?,
            steering: d(6)?,
            gear: if r.m_is_null(7)? { 0 } else { r.m_int32(7)? },
            clutch: d(8)?,
            tyre_temps: Some([
                [d(9)?, d(10)?, d(11)?],  // FL: left/center/right
                [d(12)?, d(13)?, d(14)?], // FR
                [d(15)?, d(16)?, d(17)?], // RL
                [d(18)?, d(19)?, d(20)?], // RR
            ]),
            brake_temps: Some([d(21)?, d(22)?, d(23)?, d(24)?]),
        };
        let stamp = if r.m_is_null(25)? { String::new() } else { r.m_string(25)? };
        let at = DateTime::try_parse_universal(&stamp).unwrap_or(DateTime::MIN_VALUE);
        frames.push((p, at));
        Ok(())
    })
}

/// The frames in the order driven, cut wherever the distance falls back (past the line, back to the garage); of the
/// runs the one that covers the lap: the longest stretch of track, and of runs as long, the one whose duration is
/// nearest the lap time. Inside it a sample that does not move on is left out, as before.
pub(crate) fn one_run(frames: &[(LocalLapPositionPoint, DateTime)], lap_time: Option<f64>) -> Vec<LocalLapPositionPoint> {
    let mut runs: Vec<Vec<&(LocalLapPositionPoint, DateTime)>> = Vec::new();
    for f in frames {
        match runs.last_mut() {
            Some(run) if f.0.dist >= run[run.len() - 1].0.dist - 50.0 => run.push(f),
            _ => runs.push(vec![f]),
        }
    }
    if runs.is_empty() {
        return Vec::new();
    }
    let span = |r: &Vec<&(LocalLapPositionPoint, DateTime)>| {
        r.iter().map(|x| x.0.dist).fold(f64::NEG_INFINITY, f64::max)
            - r.iter().map(|x| x.0.dist).fold(f64::INFINITY, f64::min)
    };
    let longest = runs.iter().map(span).fold(f64::NEG_INFINITY, f64::max);
    let full: Vec<&Vec<&(LocalLapPositionPoint, DateTime)>> = runs.iter().filter(|r| span(r) >= longest * 0.95).collect();
    let pick = match lap_time.filter(|t| *t > 0.0) {
        Some(seconds) if full.len() > 1 => {
            let off = |r: &Vec<&(LocalLapPositionPoint, DateTime)>| {
                (r[r.len() - 1].1.seconds_since(&r[0].1) - seconds).abs()
            };
            // OrderBy(...).First(): the first of the nearest
            let mut best = full[0];
            for r in &full[1..] {
                if off(r) < off(best) {
                    best = r;
                }
            }
            best
        }
        _ => full[full.len() - 1],
    };
    let mut points = Vec::new();
    let mut prev = -1.0;
    for (p, _) in pick.iter().copied() {
        if p.dist <= prev + 0.1 {
            continue;
        }
        prev = p.dist;
        points.push(p.clone());
    }
    points
}

/// Every telemetry row is saved on the UI thread, 20 times a second. With SQLite's default rollback journal each one
/// was its own transaction: a journal file made and deleted and the disk flushed, 5.8 ms a row on the game PC (spikes
/// to 90 ms), a tenth of every 50 ms tick and a hundred times all the coaching put together (measured 17 October
/// 2026). A write-ahead log with synchronous NORMAL takes 0.3 ms: the rows go to the -wal file beside the database
/// and are folded into it in the background. The database cannot be corrupted by a crash; a power cut may lose the
/// last moments of telemetry. Readers (the sync, the dashboard, Jack's history) no longer wait for the writer
/// either. The mode is kept in the file, so it is set once; failing (a read-only folder) leaves the old journal.
fn use_write_ahead_log(conn: &Connection) {
    if let Err(e) = conn.execute_batch("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;") {
        debug_line(&format!("[LocalStore] write-ahead log not set: {e}"));
    }
}

/// Close the database so the write-ahead log goes back into the file and the -wal and -shm files go: the log folded
/// in, then this connection. A copy of telemetry.db alone is then the whole database.
fn close_writer(g: &mut Inner) {
    let Some(conn) = g.conn.take() else { return };
    if let Err(e) = conn.execute_batch("PRAGMA wal_checkpoint(TRUNCATE)") {
        debug_line(&format!("[LocalStore] checkpoint at close: {e}"));
    }
    drop(conn);
}
