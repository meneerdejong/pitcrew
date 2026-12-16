//! Port of `LocalTelemetryStore.SyncSafety.cs`.

use super::dotnet::{convert_to_i32, convert_to_i64, exec, p, query, query_first, scalar, transaction, SdsRow, StoreError, StoreResult};
use super::local_telemetry_store::{insert_pulled_session, json_get_int32, LocalTelemetryStore};
use rusqlite::Connection;
use serde_json::Value as Json;

/// `Localization.L.Get("ui.dashboard.select_session")`: the localization is not ported yet, so the message of that
/// exception is the key of its text.
const SELECT_SESSION: &str = "ui.dashboard.select_session";

pub(crate) fn ensure_client_session_ids(conn: &Connection) -> StoreResult<()> {
    let missing =
        scalar(conn, "SELECT COUNT(*) FROM sessions WHERE client_session_id IS NULL OR client_session_id = ''", &[])?;
    if convert_to_i64(missing)? == 0 {
        return Ok(());
    }
    exec(
        conn,
        "UPDATE sessions SET client_session_id = lower(hex(randomblob(16))) \
         WHERE client_session_id IS NULL OR client_session_id = ''",
        &[],
    )?;
    Ok(())
}

pub(crate) fn pull_offset(conn: &Connection, local_id: i32) -> StoreResult<i32> {
    convert_to_i32(scalar(conn, "SELECT pull_offset FROM sessions WHERE id = @id", &p! { "@id" => local_id })?)
}

/// (server id, managed, complete).
fn cloud_download_state(conn: &Connection, local_id: i32) -> StoreResult<(i32, bool, bool)> {
    query_first(
        conn,
        "SELECT server_id, sync_origin, pull_completed, telemetry_trimmed_at FROM sessions WHERE id=@id",
        &p! { "@id" => local_id },
        |r| {
            Ok((
                if r.is_null(0)? { 0 } else { r.int32(0)? },
                r.string(1)? == "server" && r.is_null(3)?,
                r.int32(2)? != 0,
            ))
        },
    )?
    .ok_or_else(|| StoreError::InvalidOperation(SELECT_SESSION.to_string()))
}

/// `server.GetProperty("id").GetInt32()`.
fn server_id_of(session: &Json) -> StoreResult<i32> {
    json_get_int32(
        session
            .get("id")
            .ok_or_else(|| StoreError::Format("The given key was not present in the dictionary.".to_string()))?,
    )
}

/// `el.TryGetProperty(name, out var n) && n.TryGetInt64(out var value)`. A property that is no number is an
/// `InvalidOperationException` in the C#.
fn try_get_int64(el: &Json, name: &str) -> StoreResult<Option<i64>> {
    match el.get(name) {
        None => Ok(None),
        Some(Json::Number(n)) => Ok(n.as_i64()),
        Some(_) => Err(StoreError::InvalidOperation(
            "The requested operation requires an element of type 'Number'.".to_string(),
        )),
    }
}

fn restart_managed_pull(conn: &Connection, local_id: i32) -> StoreResult<()> {
    // Only a session explicitly created by the download path can be rebuilt from the server. Local/legacy rows stay
    // intact.
    transaction(conn, || {
        for sql in [
            "DELETE FROM telemetry WHERE session_id = @id AND synced = 1",
            "DELETE FROM lap_times WHERE session_id = @id AND synced = 1",
            "UPDATE sessions SET pull_completed = 0, pull_offset = 0, pull_after_id = NULL WHERE id = @id",
        ] {
            exec(conn, sql, &p! { "@id" => local_id })?;
        }
        Ok(())
    })
}

#[derive(Debug)]
pub struct CloudSessionSummary {
    pub local_id: i32,
    pub started_at: String,
    pub game: String,
    pub track: String,
    pub car: String,
}

impl LocalTelemetryStore {
    pub fn get_pull_offset(&self, local_id: i32) -> StoreResult<i32> {
        let g = self.lock();
        pull_offset(g.writer()?, local_id)
    }

    /// Returns a managed incomplete download. Local/legacy recordings and retained/trimmed sessions are never
    /// overwritten.
    pub fn get_incomplete_download_count(&self) -> StoreResult<i32> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(0) };
        convert_to_i32(scalar(
            conn,
            "SELECT COUNT(*) FROM sessions WHERE sync_origin='server' AND pull_completed=0 AND telemetry_trimmed_at IS NULL",
            &[],
        )?)
    }

    /// Sessions for which the signed-in driver can request telemetry, newest first.
    /// This list only reads the index, even on a profile containing millions of samples.
    pub fn pending_cloud_sessions(&self) -> StoreResult<Vec<CloudSessionSummary>> {
        let lock = self.lock();
        let mut rows = Vec::new();
        query(lock.writer()?,
            "SELECT id, started_at, game_name, track, car FROM sessions
             WHERE sync_origin='server' AND pull_completed=0 AND telemetry_trimmed_at IS NULL
             ORDER BY started_at DESC, id DESC",
            &[], |r| {
                rows.push(CloudSessionSummary { local_id: r.int32(0)?, started_at: r.string_or_empty(1)?,
                    game: r.string_or_empty(2)?, track: r.string_or_empty(3)?, car: r.string_or_empty(4)? });
                Ok(())
        })?;
        Ok(rows)
    }

    /// (server id, managed, complete).
    pub fn get_cloud_download_state(&self, local_id: i32) -> StoreResult<(i32, bool, bool)> {
        let g = self.lock();
        cloud_download_state(g.writer()?, local_id)
    }

    /// Refresh the lightweight index without discarding cached samples or advancing their download cursor.
    pub fn refresh_cloud_session_metadata(&self, session: &Json) -> StoreResult<i32> {
        let server_id = server_id_of(session)?;
        let local_id = self.local_session_id_for_server(server_id);
        let g = self.lock();
        let Some(id) = local_id else {
            return match g.conn.as_ref() {
                Some(conn) => insert_pulled_session(conn, session),
                None => Ok(0),
            };
        };
        let conn = g.writer()?;
        let (_, managed, _) = cloud_download_state(conn, id)?;
        if !managed {
            return Ok(0);
        }
        if let Some(total) = try_get_int64(session, "total_telemetry")? {
            exec(
                conn,
                "UPDATE sessions SET pull_completed=0 WHERE id=@id AND @total > (SELECT COUNT(*) FROM telemetry WHERE session_id=@id)",
                &p! { "@id" => id, "@total" => total },
            )?;
        }
        Ok(id)
    }

    /// (local id, offset, complete, after id).
    pub fn prepare_session_pull(&self, server: &Json) -> StoreResult<(i32, i32, bool, Option<i64>)> {
        let server_id = server_id_of(server)?;
        let g = self.lock();
        let conn = g.writer()?;
        let found = query_first(
            conn,
            "SELECT id, pull_offset, pull_completed, telemetry_trimmed_at, sync_origin, pull_after_id \
             FROM sessions WHERE server_id = @sid ORDER BY id LIMIT 1",
            &p! { "@sid" => server_id },
            |r| {
                Ok((
                    r.int32(0)?,
                    r.int32(1)?,
                    r.int32(2)? != 0,
                    !r.is_null(3)?,
                    r.string(4)?,
                    if r.is_null(5)? { None } else { Some(r.int64(5)?) },
                ))
            },
        )?;
        let (local_id, offset, complete, trimmed, origin, after_id) =
            found.unwrap_or((0, 0, false, false, "legacy".to_string(), None));
        if local_id == 0 {
            return Ok((insert_pulled_session(conn, server)?, 0, false, None));
        }
        // Counts cannot establish origin: older servers may contain duplicate rows. Never erase a local/unknown
        // recording.
        if origin != "server" || trimmed {
            return Ok((local_id, offset, true, after_id));
        }
        if !complete {
            if offset > 0 && after_id.is_none() {
                // An offset-only partial copy cannot be safely resumed across server retention.
                restart_managed_pull(conn, local_id)?;
                return Ok((local_id, 0, false, None));
            }
            return Ok((local_id, offset, false, after_id));
        }

        let count = |table: &str, suffix: &str| -> StoreResult<i64> {
            convert_to_i64(scalar(
                conn,
                &format!("SELECT COUNT(*) FROM {table} WHERE session_id = @id {suffix}"),
                &p! { "@id" => local_id },
            )?)
        };
        let missing_frames = match try_get_int64(server, "total_telemetry")? {
            Some(n) => n > count("telemetry", "")?,
            None => false,
        };
        let missing_laps = match try_get_int64(server, "total_laps")? {
            Some(l) => l > count("lap_times", "")?,
            None => false,
        };
        if (!missing_frames && !missing_laps)
            || count("telemetry", "AND synced = 0")? != 0
            || count("lap_times", "AND synced = 0")? != 0
        {
            return Ok((local_id, offset, true, after_id));
        }

        restart_managed_pull(conn, local_id)?;
        Ok((local_id, 0, false, None))
    }
}
