//! Port of `TelemetryRetention.cs`.
//!
//! Keeps the local telemetry database from growing with every lap ever driven (2.5 GB on the game PC by October
//! 2026, about 14 rows a second with 148 columns). Agreed with the owner on 9 October 2026, the same rule as the
//! server's telemetry_retention.py:
//!
//! - a session younger than [`KEEP_DAYS`] keeps all of its telemetry;
//! - an older one keeps only the telemetry of its fastest valid lap (found with `resolve_telemetry_lap`, the rule the
//!   personal best, the track map and Jack's history use), or none when it has no valid lap (BeamNG free roam, rally,
//!   drift: their results are in their own tables);
//! - rows not yet uploaded are never touched: such a session waits until it is synced;
//! - sessions, lap times, corner passes and every other table stay; only the corner pictures that builds before
//!   13 September 2026 kept inside corner_passes are emptied. Corner pictures are off since 9 October (never read
//!   back), and the JPEG files the later builds wrote go after a day (ScreenshotService.PurgeOlderThan).
//!
//! A trimmed session is marked (sessions.telemetry_trimmed_at), so a later run skips it. Afterwards the file is
//! compacted (VACUUM) when at least a quarter of it is free space.

use super::dotnet::{convert_to_i64, exec, p, query, query_first, scalar, transaction, DateTime, MdsRow, Params, StoreError, StoreResult};
use super::local_telemetry_database::{create_connection, DEFAULT_TIMEOUT_SECONDS};
use super::local_telemetry_store::resolve_telemetry_lap;
use rusqlite::types::Value;
use rusqlite::Connection;
use std::time::Instant;

pub const KEEP_DAYS: i32 = 30;
const VACUUM_FREE_SHARE: f64 = 0.25;

const OLD_PICTURES: &str = "screenshot_brake IS NOT NULL OR screenshot_turnin IS NOT NULL OR screenshot_throttle IS NOT NULL OR screenshot_exit IS NOT NULL";

/// `TelemetryRetention.Result`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct RetentionResult {
    pub sessions: i32,
    pub rows: i64,
    pub kept_laps: i32,
    pub waiting_for_sync: i32,
    pub bytes_before: i64,
    pub bytes_after: i64,
    pub picture_passes: i64,
}

fn file_length(path: &str) -> i64 {
    std::fs::metadata(path).ok().filter(|m| m.is_file()).map_or(0, |m| m.len() as i64)
}

/// One pass over the database file. With `apply` false nothing changes: the result is what would go.
///
/// The C# defaults: `apply` true, `keep_days` [`KEEP_DAYS`], `vacuum` true, no `log`, no `may_compact`.
pub fn run(
    db_path: &str,
    apply: bool,
    keep_days: i32,
    vacuum: bool,
    log: Option<&dyn Fn(&str)>,
    may_compact: Option<&dyn Fn() -> bool>,
) -> StoreResult<RetentionResult> {
    let before = file_length(db_path);
    let (mut sessions, mut kept_laps, mut waiting) = (0, 0, 0);
    let mut rows: i64 = 0;
    let conn = create_connection(db_path, !apply, DEFAULT_TIMEOUT_SECONDS)?;

    let mut has_mark = column_exists(&conn, "sessions", "telemetry_trimmed_at")?;
    if apply && !has_mark {
        conn.execute_batch("ALTER TABLE sessions ADD COLUMN telemetry_trimmed_at TEXT")?;
        has_mark = true;
    }

    let cutoff = DateTime::utc_now().add_days(-f64::from(keep_days)).to_seconds_text();
    let mut candidates: Vec<i64> = Vec::new();
    query(
        &conn,
        &format!(
            "SELECT id FROM sessions WHERE COALESCE(started_at, '') < @cutoff{} ORDER BY id",
            if has_mark { " AND telemetry_trimmed_at IS NULL" } else { "" }
        ),
        &p! { "@cutoff" => cutoff },
        |r| {
            candidates.push(r.m_int64(0)?);
            Ok(())
        },
    )?;

    for session_id in candidates {
        if count(&conn, "SELECT COUNT(*) FROM telemetry WHERE session_id = @s AND synced = 0", Some(session_id), None)? > 0 {
            waiting += 1;
            continue;
        }
        let keep = keep_lap(&conn, session_id)?;
        let condition = if keep.is_none() { "session_id = @s" } else { "session_id = @s AND (lap IS NULL OR lap <> @lap)" };
        if !apply {
            rows += count(&conn, &format!("SELECT COUNT(*) FROM telemetry WHERE {condition}"), Some(session_id), keep)?;
        } else {
            rows += transaction(&conn, || {
                let mut params = p! { "@s" => session_id };
                if let Some(lap) = keep {
                    params.push(("@lap", Value::Integer(i64::from(lap))));
                }
                let deleted = exec(&conn, &format!("DELETE FROM telemetry WHERE {condition}"), &params)?;
                exec(
                    &conn,
                    "UPDATE sessions SET telemetry_trimmed_at = @now WHERE id = @s",
                    &p! { "@now" => DateTime::utc_now().to_o(), "@s" => session_id },
                )?;
                Ok(deleted as i64)
            })?;
        }
        sessions += 1;
        if keep.is_some() {
            kept_laps += 1;
        }
    }

    let mut picture_passes: i64 = 0;
    if column_exists(&conn, "corner_passes", "screenshot_brake")? {
        if !apply {
            picture_passes = count(&conn, &format!("SELECT COUNT(*) FROM corner_passes WHERE {OLD_PICTURES}"), None, None)?;
        } else {
            // A few hundred rows at a time, each its own write: a session being recorded meanwhile waits a moment at
            // most.
            loop {
                let cleared = exec(
                    &conn,
                    &format!(
                        "UPDATE corner_passes SET screenshot_brake = NULL, screenshot_turnin = NULL,
                        screenshot_throttle = NULL, screenshot_exit = NULL
                        WHERE id IN (SELECT id FROM corner_passes WHERE {OLD_PICTURES} LIMIT 500)"
                    ),
                    &[],
                )? as i64;
                picture_passes += cleared;
                if cleared <= 0 {
                    break;
                }
            }
        }
    }

    if apply && vacuum {
        let pages = count(&conn, "PRAGMA page_count", None, None)?;
        let free = count(&conn, "PRAGMA freelist_count", None, None)?;
        let worth_it = pages > 0 && free as f64 >= pages as f64 * VACUUM_FREE_SHARE;
        if worth_it && may_compact.is_some_and(|may| !may()) {
            if let Some(log) = log {
                log("compacting skipped: a game is running");
            }
        } else if worth_it {
            let watch = Instant::now();
            // With the write-ahead log (LocalTelemetryStore) the compacted pages sit in the -wal file until a
            // checkpoint: only then does the database file itself shrink.
            let compacted = conn
                .execute_batch("VACUUM")
                .and_then(|()| conn.query_row("PRAGMA wal_checkpoint(TRUNCATE)", [], |_| Ok(())).or_else(no_rows_is_fine));
            match compacted {
                Ok(()) => {
                    if let Some(log) = log {
                        log(&format!("compacted in {} s", watch.elapsed().as_secs_f64().round()));
                    }
                }
                // Busy (a session started) or too little disk space: the free pages are reused anyway, try next time.
                Err(e) => {
                    if let Some(log) = log {
                        log(&format!("compacting skipped: {}", StoreError::Sqlite(e).message()));
                    }
                }
            }
        }
    }
    drop(conn);
    let after = file_length(db_path);
    Ok(RetentionResult {
        sessions,
        rows,
        kept_laps,
        waiting_for_sync: waiting,
        bytes_before: before,
        bytes_after: after,
        picture_passes,
    })
}

fn no_rows_is_fine(e: rusqlite::Error) -> rusqlite::Result<()> {
    match e {
        rusqlite::Error::QueryReturnedNoRows => Ok(()),
        e => Err(e),
    }
}

/// The telemetry lap of the session's fastest valid lap, or `None` when it has none.
fn keep_lap(conn: &Connection, session_id: i64) -> StoreResult<Option<i32>> {
    let fastest = query_first(
        conn,
        "SELECT lap_number, lap_time FROM lap_times
                WHERE session_id = @s AND valid = 1 AND lap_time > 0
                ORDER BY lap_time ASC, lap_number ASC LIMIT 1",
        &p! { "@s" => session_id },
        |r| Ok((r.m_int32(0)?, r.m_double(1)?)),
    )?;
    match fastest {
        None => Ok(None),
        Some((lap_number, lap_time)) => resolve_telemetry_lap(conn, session_id, lap_number, Some(lap_time)).map(Some),
    }
}

fn column_exists(conn: &Connection, table: &str, column: &str) -> StoreResult<bool> {
    let found =
        scalar(conn, &format!("SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = @c"), &p! { "@c" => column })?;
    Ok(convert_to_i64(found)? > 0)
}

/// The C# `Scalar`: the number a query gives, 0 when it gives nothing or NULL.
fn count(conn: &Connection, sql: &str, session_id: Option<i64>, lap: Option<i32>) -> StoreResult<i64> {
    let mut params: Vec<(&str, Value)> = Vec::new();
    if let Some(session_id) = session_id {
        params.push(("@s", Value::Integer(session_id)));
    }
    if let Some(lap) = lap {
        params.push(("@lap", Value::Integer(i64::from(lap))));
    }
    let params: &Params = &params;
    match scalar(conn, sql, params)? {
        None | Some(Value::Null) => Ok(0),
        value => convert_to_i64(value),
    }
}
