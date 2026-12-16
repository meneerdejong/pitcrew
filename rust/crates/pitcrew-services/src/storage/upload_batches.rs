//! Port of `LocalTelemetryStore.UploadBatches.cs`.

use super::dotnet::{convert_to_i32, exec, p, query, query_first, scalar, transaction, SdsRow, StoreError, StoreResult};
use super::local_telemetry_store::{unsynced_telemetry, LocalTelemetryStore};
use super::telemetry_models::SyncTelemetry;
use crate::logging::AppLog;
use pitcrew_core::championship::json as dotnet_json;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct TelemetryUploadBatch {
    pub server_id: i32,
    pub key: String,
    pub row_ids: Vec<i32>,
    pub json: String,
}

impl LocalTelemetryStore {
    /// Finished locally recorded or legacy sessions with something left to send.
    /// Include a session interrupted between saving its server id and committing
    /// its last frame, even when that session has no unacknowledged frames left.
    pub fn closed_uploads(&self) -> StoreResult<Vec<(i32, i32, bool)>> {
        let g = self.lock();
        let mut rows = Vec::new();
        query(g.writer()?, "SELECT id, COALESCE(server_id, 0), synced FROM sessions
            WHERE ended_at IS NOT NULL AND sync_origin <> 'server' AND id <> @current
              AND (synced = 0 OR (server_id > 0 AND
                (upload_completion_pending = 1 OR id IN (SELECT session_id FROM pending_telemetry_batches)
                 OR id IN (SELECT session_id FROM telemetry WHERE synced = 0)
                 OR id IN (SELECT session_id FROM lap_times WHERE synced = 0)
                 OR id IN (SELECT session_id FROM corner_passes WHERE synced = 0))))
            ORDER BY id", &p! { "@current" => g.current_session_id }, |r| {
            rows.push((r.int32(0)?, r.int32(1)?, r.int32(2)? != 0));
            Ok(())
        })?;
        Ok(rows)
    }

    /// (local id, server id).
    pub fn get_ready_upload_completions(&self) -> StoreResult<Vec<(i32, i32)>> {
        let mut result = Vec::new();
        let g = self.lock();
        query(
            g.writer()?,
            "SELECT s.id, s.server_id FROM sessions s
            WHERE s.upload_completion_pending = 1 AND s.synced = 1 AND s.server_id > 0 AND s.ended_at IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM telemetry t WHERE t.session_id = s.id AND t.synced = 0)
              AND NOT EXISTS (SELECT 1 FROM lap_times l WHERE l.session_id = s.id AND l.synced = 0)
              AND NOT EXISTS (SELECT 1 FROM corner_passes c WHERE c.session_id = s.id AND c.synced = 0)
              AND NOT EXISTS (SELECT 1 FROM pending_telemetry_batches b WHERE b.session_id = s.id)",
            &[],
            |r| {
                result.push((r.int32(0)?, r.int32(1)?));
                Ok(())
            },
        )?;
        Ok(result)
    }

    pub fn mark_upload_completion_sent(&self, local_id: i32, server_id: i32) -> StoreResult<()> {
        let g = self.lock();
        exec(
            g.writer()?,
            "UPDATE sessions SET upload_completion_pending = 0 WHERE id = @id AND server_id = @server",
            &p! { "@id" => local_id, "@server" => server_id },
        )?;
        Ok(())
    }

    pub fn has_pending_telemetry_batches(&self) -> StoreResult<bool> {
        let g = self.lock();
        Ok(convert_to_i32(scalar(g.writer()?, "SELECT EXISTS(SELECT 1 FROM pending_telemetry_batches)", &[])?)? != 0)
    }

    /// Persist the exact wire payload before sending it. Retention or a restart cannot reshape a retry.
    ///
    /// `prepare` (server id, frames) makes the batch; it is called while the store is held and must not call the
    /// store.
    pub fn get_telemetry_upload_batch(
        &self,
        local_id: i32,
        server_id: i32,
        limit: i32,
        prepare: impl FnOnce(i32, Vec<SyncTelemetry>) -> TelemetryUploadBatch,
    ) -> StoreResult<Option<TelemetryUploadBatch>> {
        self.try_get_telemetry_upload_batch(local_id, server_id, limit, |id, rows| Ok(prepare(id, rows)))
    }

    /// Keep a failed serialization out of the persistent retry queue.
    pub fn try_get_telemetry_upload_batch(
        &self, local_id: i32, server_id: i32, limit: i32,
        prepare: impl FnOnce(i32, Vec<SyncTelemetry>) -> StoreResult<TelemetryUploadBatch>,
    ) -> StoreResult<Option<TelemetryUploadBatch>> {
        let g = self.lock();
        let conn = g.writer()?;
        let mut stale = false;
        let pending = query_first(
            conn,
            "SELECT server_id, client_batch_id, row_ids, payload_json \
             FROM pending_telemetry_batches WHERE session_id = @id",
            &p! { "@id" => local_id },
            |r| {
                stale = r.int32(0)? != server_id;
                if stale {
                    return Ok(None);
                }
                let row_ids = dotnet_json::from_str::<Option<Vec<i32>>>(&r.string(2)?)?
                    .ok_or_else(|| StoreError::Json("The row ids of the pending batch are null.".to_string()))?;
                Ok(Some(TelemetryUploadBatch { server_id, key: r.string(1)?, row_ids, json: r.string(3)? }))
            },
        )?;
        if let Some(Some(batch)) = pending {
            return Ok(Some(batch));
        }
        if stale {
            exec(conn, "DELETE FROM pending_telemetry_batches WHERE session_id = @id", &p! { "@id" => local_id })?;
            AppLog::sync().append(&format!(
                "Discarded outdated telemetry snapshot for local session {local_id}{}",
                dotnet_json::NEW_LINE
            ));
        }
        let frames = unsynced_telemetry(conn, local_id, limit)?;
        if frames.is_empty() {
            return Ok(None);
        }
        let batch = prepare(server_id, frames)?;
        exec(
            conn,
            "INSERT INTO pending_telemetry_batches \
             (session_id, server_id, client_batch_id, row_ids, payload_json) VALUES (@id, @server, @key, @rows, @json)",
            &p! {
                "@id" => local_id,
                "@server" => server_id,
                "@key" => &batch.key,
                "@rows" => dotnet_json::to_string(&batch.row_ids),
                "@json" => &batch.json,
            },
        )?;
        Ok(Some(batch))
    }

    pub fn complete_telemetry_upload_batch(&self, local_id: i32, batch: &TelemetryUploadBatch) -> StoreResult<()> {
        let g = self.lock();
        let conn = g.writer()?;
        transaction(conn, || {
            let pending = scalar(
                conn,
                "SELECT COUNT(*) FROM pending_telemetry_batches \
                 WHERE session_id = @id AND server_id = @server AND client_batch_id = @key",
                &p! { "@id" => local_id, "@server" => batch.server_id, "@key" => &batch.key },
            )?;
            if convert_to_i32(pending)? != 1 {
                return Err(StoreError::InvalidOperation(
                    "The acknowledged batch is no longer pending in this profile".to_string(),
                ));
            }
            let ids = batch.row_ids.iter().map(i32::to_string).collect::<Vec<_>>().join(",");
            exec(
                conn,
                &format!("UPDATE telemetry SET synced = 1 WHERE session_id = @id AND id IN ({ids})"),
                &p! { "@id" => local_id },
            )?;
            exec(
                conn,
                "DELETE FROM pending_telemetry_batches WHERE session_id = @id AND client_batch_id = @key",
                &p! { "@id" => local_id, "@key" => &batch.key },
            )?;
            exec(conn, "UPDATE sessions SET upload_completion_pending = 1 WHERE id = @id", &p! { "@id" => local_id })?;
            Ok(())
        })
    }
}
