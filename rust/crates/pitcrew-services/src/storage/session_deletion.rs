//! Port of `SessionDeletion.cs` (the `SessionDeletion` class and the `LocalTelemetryStore` part; the
//! `PitCrewApiClient` part belongs to the API port and is taken here as [`SessionDeletionApi`]).
//!
//! A driver deletes one of their sessions (22 November 2026: a player on overtake.gg asked for it). The session goes
//! from this PC and, when it was synced, from the server too (Server session_deletion.py: its telemetry, laps and
//! analysis; the safety rating and XP stay as they are, so a race that cost rating cannot be deleted to get it back).
//!
//! The server copy goes first: a session deleted here but left on the server would come back with the next download,
//! so when the server cannot be reached nothing is deleted and the driver is told why. A session deleted on the
//! website stays on this PC; the server refuses to take it again (410) and the sync stops offering it
//! (`forget_server_copy`).

use super::dotnet::{exec, p, query, transaction, SdsRow, StoreError, StoreResult};
use super::local_telemetry_store::LocalTelemetryStore;

/// What the deletion needs of `PitCrewApiClient`.
pub trait SessionDeletionApi {
    /// `IsLoggedIn`.
    fn is_logged_in(&self) -> bool;
    /// `DeleteSessionAsync`: the HTTP status (200, 404 not theirs or already gone, or another) and the server's
    /// error text. `Err(StoreError::Cancelled)` when cancelled.
    fn delete_session(&self, server_session_id: i32, cancelled: &dyn Fn() -> bool) -> StoreResult<(u16, Option<String>)>;
}

const HTTP_OK: u16 = 200;
const HTTP_NOT_FOUND: u16 = 404;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Outcome {
    Deleted,
    Recording,
    NeedsLogin,
    ServerFailed,
    NotFound,
}

/// `SessionDeletion.Result`.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DeletionResult {
    pub outcome: Outcome,
    pub error: Option<String>,
}

impl DeletionResult {
    fn new(outcome: Outcome) -> Self {
        DeletionResult { outcome, error: None }
    }

    pub fn success(&self) -> bool {
        self.outcome == Outcome::Deleted
    }

    /// The line to show the driver: the key of the text and what goes in it (the C# `Message` looks it up in the
    /// app's language; the localization is not ported yet).
    pub fn message_key(&self) -> (&'static str, Option<String>) {
        match self.outcome {
            Outcome::Deleted => ("ui.session_delete.done", None),
            Outcome::Recording => ("ui.session_delete.recording", None),
            Outcome::NeedsLogin => ("ui.session_delete.needs_login", None),
            Outcome::NotFound => ("ui.session_delete.not_found", None),
            Outcome::ServerFailed => {
                ("ui.session_delete.server_failed", Some(self.error.clone().unwrap_or_default()))
            }
        }
    }
}

/// Delete a session by its id on this PC and/or on the server (0 for "not there"). Either id may be unknown: the
/// other is looked up. Access to the store goes through `use_store` (the Linux host locks it).
pub fn delete(
    api: &dyn SessionDeletionApi,
    use_store: &dyn Fn(&mut dyn FnMut(&LocalTelemetryStore) -> StoreResult<()>) -> StoreResult<()>,
    local_id: i32,
    server_id: i32,
    cancelled: &dyn Fn() -> bool,
) -> StoreResult<DeletionResult> {
    let (mut local_id, mut server_id) = (local_id, server_id);
    if local_id <= 0 && server_id > 0 {
        use_store(&mut |s| {
            local_id = s.local_session_id_for_server(server_id).unwrap_or(0);
            Ok(())
        })?;
    }
    if server_id <= 0 && local_id > 0 {
        use_store(&mut |s| {
            server_id = s.get_server_session_id(local_id)?;
            Ok(())
        })?;
    }
    if local_id <= 0 && server_id <= 0 {
        return Ok(DeletionResult::new(Outcome::NotFound));
    }
    if local_id > 0 {
        let mut recording = false;
        use_store(&mut |s| {
            recording = s.current_session_id() == local_id;
            Ok(())
        })?;
        if recording {
            return Ok(DeletionResult::new(Outcome::Recording));
        }
    }

    if server_id > 0 {
        if !api.is_logged_in() {
            return Ok(DeletionResult::new(Outcome::NeedsLogin));
        }
        let (status, error) = api.delete_session(server_id, cancelled)?;
        if cancelled() {
            return Err(StoreError::Cancelled);
        }
        // 404: not (or no longer) on the server, which is what was asked
        if status != HTTP_OK && status != HTTP_NOT_FOUND {
            return Ok(DeletionResult {
                outcome: Outcome::ServerFailed,
                error: Some(error.unwrap_or_else(|| status.to_string())),
            });
        }
        if status == HTTP_NOT_FOUND && local_id <= 0 {
            return Ok(DeletionResult::new(Outcome::NotFound));
        }
    }
    if local_id > 0 {
        use_store(&mut |s| s.delete_session(local_id))?;
    }
    Ok(DeletionResult::new(Outcome::Deleted))
}

impl LocalTelemetryStore {
    /// Remove a session and everything recorded with it from this PC: every table with a session_id column
    /// (telemetry, lap times, corner passes, pending uploads, coach notes, AI laps, drift runs...), then the session
    /// itself, in one transaction. The track's corner map and the driver's settings are not the session's and stay.
    pub fn delete_session(&self, local_session_id: i32) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };
        if local_session_id <= 0 {
            return Ok(());
        }
        if local_session_id == g.current_session_id {
            return Err(StoreError::InvalidOperation("The session being recorded cannot be deleted".to_string()));
        }
        let mut tables: Vec<String> = Vec::new();
        query(
            conn,
            "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name <> 'sessions'",
            &[],
            |r| {
                tables.push(r.string(0)?);
                Ok(())
            },
        )?;
        transaction(conn, || {
            for table in &tables {
                let quoted = table.replace('"', "\"\"");
                let mut has_session = false;
                query(conn, &format!("PRAGMA table_info(\"{quoted}\")"), &[], |r| {
                    has_session |= r.string(1)?.eq_ignore_ascii_case("session_id");
                    Ok(())
                })?;
                if !has_session {
                    continue;
                }
                exec(conn, &format!("DELETE FROM \"{quoted}\" WHERE session_id = @id"), &p! { "@id" => local_session_id })?;
            }
            exec(conn, "DELETE FROM sessions WHERE id = @id", &p! { "@id" => local_session_id })?;
            Ok(())
        })
    }

    /// The driver deleted this session's server copy (on the website): it stays here, and the sync stops trying to
    /// upload it (no server id, marked synced). Its frames stay marked unsynced, so the local trimming never removes
    /// them.
    pub fn forget_server_copy(&self, local_session_id: i32) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };
        transaction(conn, || {
            for sql in [
                "UPDATE sessions SET synced = 1, server_id = NULL, upload_completion_pending = 0 WHERE id = @id",
                "DELETE FROM pending_telemetry_batches WHERE session_id = @id",
            ] {
                exec(conn, sql, &p! { "@id" => local_session_id })?;
            }
            Ok(())
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::storage::dotnet::new_guid_n;
    use std::cell::RefCell;

    struct FakeApi {
        logged_in: bool,
        answer: (u16, Option<String>),
        asked: RefCell<Vec<i32>>,
    }

    impl SessionDeletionApi for FakeApi {
        fn is_logged_in(&self) -> bool {
            self.logged_in
        }
        fn delete_session(&self, id: i32, _: &dyn Fn() -> bool) -> StoreResult<(u16, Option<String>)> {
            self.asked.borrow_mut().push(id);
            Ok(self.answer.clone())
        }
    }

    fn api(logged_in: bool, status: u16, error: Option<&str>) -> FakeApi {
        FakeApi { logged_in, answer: (status, error.map(str::to_string)), asked: RefCell::new(Vec::new()) }
    }

    #[test]
    fn the_server_copy_goes_first_and_the_local_one_only_after_it() {
        let folder = std::env::temp_dir().join(format!("pitcrew-rust-delete-{}", new_guid_n()));
        std::fs::create_dir_all(&folder).unwrap();
        let store = LocalTelemetryStore::new();
        assert!(store.initialize(Some(&folder.to_string_lossy())));
        let mut ids = Vec::new();
        for n in 0..4 {
            let id = store.start_session("Track", "Car", "Practice", None, None, 0.0, None, None, None, None, None).unwrap();
            store.save_lap_time(1, 90.0 + n as f32, None, None, None, true).unwrap();
            store.end_session().unwrap();
            ids.push(id);
        }
        store.mark_session_synced(ids[0], 501).unwrap();
        store.mark_session_synced(ids[1], 502).unwrap();
        let recording = store.start_session("Track", "Car", "Race", None, None, 0.0, None, None, None, None, None).unwrap();
        let use_store = |work: &mut dyn FnMut(&LocalTelemetryStore) -> StoreResult<()>| work(&store);
        let never = || false;
        let outcome = |api: &FakeApi, local: i32, server: i32| delete(api, &use_store, local, server, &never).unwrap();

        assert_eq!(outcome(&api(true, 200, None), 0, 0).outcome, Outcome::NotFound);
        assert_eq!(outcome(&api(true, 200, None), recording, 0).outcome, Outcome::Recording);
        assert_eq!(outcome(&api(false, 200, None), ids[0], 0).outcome, Outcome::NeedsLogin);

        // The server fails: nothing goes
        let failed = outcome(&api(true, 503, None), ids[0], 0);
        assert_eq!((failed.outcome, failed.error.as_deref()), (Outcome::ServerFailed, Some("503")));
        assert_eq!(failed.message_key(), ("ui.session_delete.server_failed", Some("503".to_string())));
        let refused = outcome(&api(true, 501, Some("server")), 0, 501);
        assert_eq!(refused.error.as_deref(), Some("server"));
        assert_eq!(store.get_lap_times_for_session(ids[0]).unwrap().len(), 1);

        // Found by its server id, deleted on both sides
        let server = api(true, 200, None);
        let done = outcome(&server, 0, 501);
        assert!(done.success());
        assert_eq!(*server.asked.borrow(), vec![501]);
        assert!(store.get_lap_times_for_session(ids[0]).unwrap().is_empty());
        assert_eq!(store.get_local_session_id_by_server_id(501).unwrap(), 0);

        // Already gone on the server: the local copy goes; a session that is nowhere is not found
        assert_eq!(outcome(&api(true, 404, None), ids[1], 0).outcome, Outcome::Deleted);
        assert_eq!(outcome(&api(true, 404, None), 0, 999).outcome, Outcome::NotFound);

        // Never uploaded: the server is not asked
        let unasked = api(false, 500, None);
        assert_eq!(outcome(&unasked, ids[2], 0).outcome, Outcome::Deleted);
        assert!(unasked.asked.borrow().is_empty());

        // Cancelled while the server answered: the local copy stays
        store.mark_session_synced(ids[3], 504).unwrap();
        assert!(matches!(delete(&api(true, 200, None), &use_store, ids[3], 0, &|| true), Err(StoreError::Cancelled)));
        assert_eq!(store.get_lap_times_for_session(ids[3]).unwrap().len(), 1);

        assert!(matches!(store.delete_session(recording), Err(StoreError::InvalidOperation(_))));
        store.forget_server_copy(ids[3]).unwrap();
        assert_eq!(store.get_server_session_id(ids[3]).unwrap(), 0);
        store.dispose();
        let _ = std::fs::remove_dir_all(&folder);
    }
}