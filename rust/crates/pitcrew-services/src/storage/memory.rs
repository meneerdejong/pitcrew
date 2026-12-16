//! Port of `LocalTelemetryStore.Memory.cs`: what the coaches remember of earlier sessions on a track
//! (`SessionMemory`), read from the sessions, their laps, their telemetry and the note saved at the end of a session.
//!
//! `PostSessionAnalyzer.OffFrameSql` and `CountEvents` are copied here: the analyzer is not ported yet, and when it
//! is, these two belong there.

use super::dotnet::{debug_line, exec, p, query, query_first, scalar, DateTime, MdsRow, StoreResult};
use super::local_telemetry_store::{add_missing_columns, LocalTelemetryStore};
use super::schema::{crlf, MEMORY_SCHEMA};
use pitcrew_core::coaching::{CircuitIdentity, SessionMemory, TrackSurface};
use rusqlite::Connection;

/// Earlier sessions the coaches look back on (on this track and layout, any car).
pub const MEMORY_SESSIONS: i32 = 8;

pub(crate) fn ensure_memory_tables(conn: &Connection) -> StoreResult<()> {
    let schema = crlf(MEMORY_SCHEMA);
    add_missing_columns(conn, &schema)?;
    conn.execute_batch(&schema)?;
    Ok(())
}

/// SQL for TrackSurface.IsOff on a telemetry row: three wheels without grip, or two with none on the track.
/// (`PostSessionAnalyzer.OffFrameSql`.)
pub(crate) fn off_frame_sql() -> String {
    fn count(codes: &[u32]) -> String {
        let list = codes.iter().map(u32::to_string).collect::<Vec<_>>().join(",");
        ["fl", "fr", "rl", "rr"].iter().map(|w| format!("(terrain_{w} IN ({list}))")).collect::<Vec<_>>().join(" + ")
    }
    let no_grip = count(TrackSurface::no_grip_codes());
    let track = count(TrackSurface::track_codes());
    format!("(({no_grip}) >= 3 OR (({no_grip}) >= 2 AND ({track}) = 0))")
}

/// Separate events among the frame ids where something happened: a new one after more than `gap` frames without.
/// (`PostSessionAnalyzer.CountEvents`.)
pub(crate) fn count_events(ids: &[i64], gap: i64) -> i32 {
    let mut events = 0;
    let mut last = i64::MIN;
    for id in ids {
        if last == i64::MIN || id - last > gap {
            events += 1;
        }
        last = *id;
    }
    events
}

/// The start of a session as `SessionMemory` keeps it: seconds since 1970 (UTC), `None` for the C#
/// `DateTime.MinValue` (a text that is no time).
fn started_utc(text: &str) -> Option<f64> {
    DateTime::try_parse_universal(text).map(|at| at.unix_seconds())
}

pub(crate) fn table_exists(conn: &Connection, table: &str) -> StoreResult<bool> {
    Ok(scalar(conn, "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $n", &p! { "$n" => table })?.is_some())
}

/// The sessions before `before_session_id` (0: all) on this track and layout with at least one timed lap, newest
/// first. Also for the replay tools, on their own read-only connection.
pub fn read_session_memories(
    conn: &Connection,
    game: &str,
    track: &str,
    variation: &str,
    before_session_id: i32,
    limit: i32,
) -> StoreResult<Vec<SessionMemory>> {
    let mut rows: Vec<(i32, String, String, String, bool)> = Vec::new();
    query(
        conn,
        "
                SELECT s.id, IFNULL(s.car, ''), IFNULL(s.session_type, ''), IFNULL(s.started_at, ''),
                       IFNULL(s.weather_avg_rain, IFNULL(s.weather_rain_density, 0)) > 0.1
                FROM sessions s
                WHERE s.track = $t AND IFNULL(s.track_variation, '') = $v AND IFNULL(s.game_name, '') = $g
                  AND ($b <= 0 OR s.id < $b)
                  AND EXISTS (SELECT 1 FROM lap_times l WHERE l.session_id = s.id AND l.lap_time > 0)
                ORDER BY s.id DESC LIMIT $n",
        &p! { "$t" => track, "$v" => variation, "$g" => game, "$b" => before_session_id, "$n" => limit },
        |r| {
            rows.push((r.m_int32(0)?, r.m_string(1)?, r.m_string(2)?, r.m_string(3)?, r.m_int64(4)? != 0));
            Ok(())
        },
    )?;

    // `Contains("Automobilista", OrdinalIgnoreCase)`
    let surface = game.to_uppercase().contains("AUTOMOBILISTA");
    let has_notes = table_exists(conn, "coach_notes")?;
    let mut list = Vec::new();
    for (id, car, session_type, started, wet) in rows {
        let mut laps = 0;
        let mut best = 0f32;
        query_first(
            conn,
            "SELECT COUNT(*), MIN(CASE WHEN valid = 1 THEN lap_time END) FROM lap_times
                                    WHERE session_id = $s AND lap_time > 0",
            &p! { "$s" => id },
            |r| {
                laps = r.m_int32(0)?;
                best = if r.m_is_null(1)? { 0.0 } else { r.m_double(1)? as f32 };
                Ok(())
            },
        )?;

        let mut offs: Vec<f32> = Vec::new();
        let mut spins = 0;
        if surface {
            let mut last = i64::MIN;
            query(
                conn,
                &format!(
                    "SELECT id, lap_distance FROM telemetry WHERE session_id = $s AND speed > 10 AND {} ORDER BY id",
                    off_frame_sql()
                ),
                &p! { "$s" => id },
                |r| {
                    let row_id = r.m_int64(0)?;
                    if last == i64::MIN || row_id - last > 20 {
                        offs.push(if r.m_is_null(1)? { 0.0 } else { r.m_double(1)? as f32 });
                    }
                    last = row_id;
                    Ok(())
                },
            )?;
            let mut ids: Vec<i64> = Vec::new();
            query(
                conn,
                "SELECT id FROM telemetry WHERE session_id = $s AND crash_state = 3 ORDER BY id",
                &p! { "$s" => id },
                |r| {
                    ids.push(r.m_int64(0)?);
                    Ok(())
                },
            )?;
            spins = count_events(&ids, 40);
        }

        let (mut finish, mut grid, mut field) = (None, None, None);
        let (mut cls, mut setup) = (None, None);
        if has_notes {
            query_first(
                conn,
                "SELECT finish_rank, grid_rank, field_size, class_name, setup_step FROM coach_notes WHERE session_id = $s",
                &p! { "$s" => id },
                |r| {
                    let int = |i: usize| -> StoreResult<Option<i32>> {
                        if r.m_is_null(i)? {
                            Ok(None)
                        } else {
                            r.m_int32(i).map(Some)
                        }
                    };
                    let text = |i: usize| -> StoreResult<Option<String>> {
                        if r.m_is_null(i)? {
                            Ok(None)
                        } else {
                            r.m_string(i).map(Some)
                        }
                    };
                    finish = int(0)?;
                    grid = int(1)?;
                    field = int(2)?;
                    cls = text(3)?;
                    setup = text(4)?;
                    Ok(())
                },
            )?;
        }

        list.push(SessionMemory {
            session_id: id,
            game: String::new(),
            started_utc: started_utc(&started),
            car,
            session_type,
            wet,
            laps,
            best_lap: best,
            off_distances: offs,
            spins,
            finish_rank: finish,
            grid_rank: grid,
            field_size: field,
            class_name: cls,
            setup_step: setup,
        });
    }
    Ok(list)
}

/// Also for the replay tools, on their own read-only connection.
pub fn read_other_game_memories(
    conn: &Connection,
    game: &str,
    track: &str,
    variation: &str,
    track_length: f32,
    before_session_id: i32,
    limit: i32,
) -> StoreResult<Vec<SessionMemory>> {
    let mut list = Vec::new();
    if CircuitIdentity::key(track, variation).is_none() || track_length < 500.0 {
        return Ok(list);
    }
    // The length first (cheap, in SQL), then the name through the track guides' index
    query(
        conn,
        "
            SELECT s.id, IFNULL(s.game_name, ''), IFNULL(s.track, ''), IFNULL(s.track_variation, ''), IFNULL(s.track_length, 0),
                   IFNULL(s.car, ''), IFNULL(s.session_type, ''), IFNULL(s.started_at, ''),
                   IFNULL(s.weather_avg_rain, IFNULL(s.weather_rain_density, 0)) > 0.1,
                   (SELECT COUNT(*) FROM lap_times l WHERE l.session_id = s.id AND l.lap_time > 0),
                   (SELECT MIN(l.lap_time) FROM lap_times l WHERE l.session_id = s.id AND l.lap_time > 0 AND l.valid = 1)
            FROM sessions s
            WHERE IFNULL(s.game_name, '') <> $g AND ($b <= 0 OR s.id < $b)
              AND s.track_length BETWEEN $lo AND $hi
            ORDER BY s.id DESC LIMIT 500",
        &p! {
            "$g" => game,
            "$b" => before_session_id,
            "$lo" => track_length * (1.0 - CircuitIdentity::LENGTH_TOLERANCE),
            "$hi" => track_length * (1.0 + CircuitIdentity::LENGTH_TOLERANCE),
        },
        |r| {
            if list.len() as i64 >= i64::from(limit) {
                return Ok(());
            }
            let laps = r.m_int32(9)?;
            if laps == 0 {
                return Ok(());
            }
            if !CircuitIdentity::same_circuit(
                track,
                variation,
                track_length,
                &r.m_string(2)?,
                &r.m_string(3)?,
                r.m_double(4)? as f32,
            ) {
                return Ok(());
            }
            list.push(SessionMemory {
                session_id: r.m_int32(0)?,
                game: r.m_string(1)?,
                started_utc: started_utc(&r.m_string(7)?),
                car: r.m_string(5)?,
                session_type: r.m_string(6)?,
                wet: r.m_int64(8)? != 0,
                laps,
                best_lap: if r.m_is_null(10)? { 0.0 } else { r.m_double(10)? as f32 },
                off_distances: Vec::new(),
                spins: 0,
                finish_rank: None,
                grid_rank: None,
                field_size: None,
                class_name: None,
                setup_step: None,
            });
            Ok(())
        },
    )?;
    Ok(list)
}

impl LocalTelemetryStore {
    /// Only from the UI thread: what the coaches noted at the end of a session.
    pub fn save_coach_note(
        &self,
        session_id: i32,
        finish_rank: Option<i32>,
        grid_rank: Option<i32>,
        field_size: Option<i32>,
        class_name: Option<&str>,
        setup_step: Option<&str>,
    ) {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return };
        if session_id <= 0 {
            return;
        }
        if finish_rank.is_none() && setup_step.is_none() {
            return;
        }
        let saved = exec(
            conn,
            "
                INSERT OR REPLACE INTO coach_notes (session_id, finish_rank, grid_rank, field_size, class_name, setup_step, saved_at)
                VALUES (@s, @f, @g, @n, @c, @u, @t)",
            &p! {
                "@s" => session_id,
                "@f" => finish_rank,
                "@g" => grid_rank,
                "@n" => field_size,
                "@c" => class_name.filter(|c| !c.is_empty()),
                "@u" => setup_step.filter(|u| !u.is_empty()),
                "@t" => DateTime::utc_now().to_o(),
            },
        );
        if let Err(e) = saved {
            debug_line(&format!("[LocalStore] SaveCoachNote: {e}"));
        }
    }

    /// The earlier sessions on this track and layout, newest first (background thread).
    pub fn get_session_memories(
        &self,
        game: &str,
        track: &str,
        variation: &str,
        before_session_id: i32,
        limit: i32,
    ) -> Vec<SessionMemory> {
        let read = self
            .create_read_connection()
            .and_then(|conn| read_session_memories(&conn, game, track, variation, before_session_id, limit));
        match read {
            Ok(list) => list,
            Err(e) => {
                debug_line(&format!("[LocalStore] GetSessionMemories: {e}"));
                Vec::new()
            }
        }
    }

    /// The sessions on the same circuit and layout in the other games (CircuitIdentity), newest first, with their
    /// laps and best lap; no offs or notes (their corners are another game's). Background thread.
    pub fn get_other_game_memories(
        &self,
        game: &str,
        track: &str,
        variation: &str,
        track_length: f32,
        before_session_id: i32,
        limit: i32,
    ) -> Vec<SessionMemory> {
        let read = self.create_read_connection().and_then(|conn| {
            read_other_game_memories(&conn, game, track, variation, track_length, before_session_id, limit)
        });
        match read {
            Ok(list) => list,
            Err(e) => {
                debug_line(&format!("[LocalStore] GetOtherGameMemories: {e}"));
                Vec::new()
            }
        }
    }
}
