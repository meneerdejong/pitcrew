//! Port of `SessionDeletion.cs` (the class `SessionDeletion`; the client's part of that file is in
//! `client_sync.rs`, the store's part belongs to `storage`).
//!
//! A driver deletes one of their sessions (22 November 2026: a player on overtake.gg asked for it). The session goes
//! from this PC and, when it was synced, from the server too (Server session_deletion.py: its telemetry, laps and
//! analysis; the safety rating and XP stay as they are, so a race that cost rating cannot be deleted to get it
//! back).
//!
//! The server copy goes first: a session deleted here but left on the server would come back with the next
//! download, so when the server cannot be reached nothing is deleted and the driver is told why. A session deleted
//! on the website stays on this PC; the server refuses to take it again (410) and the sync stops offering it.

use super::client::PitCrewApiClient;
use super::host::{self, check, ApiHost, Cancel, Cancelled};

/// What deleting uses of `LocalTelemetryStore` (ported elsewhere, in `storage`). The C# reaches the store through a
/// function of the host (the Linux host locks it); here whoever implements this does the locking.
pub trait SessionDeletionStore {
    /// `LocalSessionIdForServer`.
    fn local_session_id_for_server(&self, server_id: i32) -> Option<i32>;
    /// `GetServerSessionId` (0: none).
    fn get_server_session_id(&self, local_id: i32) -> i32;
    /// `CurrentSessionId`: the session being recorded.
    fn current_session_id(&self) -> i32;
    /// `DeleteSession`.
    fn delete_session(&self, local_id: i32);
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Outcome {
    Deleted,
    Recording,
    NeedsLogin,
    ServerFailed,
    NotFound,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DeletionResult {
    pub outcome: Outcome,
    pub error: Option<String>,
}

impl DeletionResult {
    fn of(outcome: Outcome) -> Self {
        Self { outcome, error: None }
    }

    pub fn success(&self) -> bool {
        self.outcome == Outcome::Deleted
    }

    /// The line to show the driver, in the app's language.
    pub fn message(&self, host: &dyn ApiHost) -> String {
        match self.outcome {
            Outcome::Deleted => host::text(host, "ui.session_delete.done", &[]),
            Outcome::Recording => host::text(host, "ui.session_delete.recording", &[]),
            Outcome::NeedsLogin => host::text(host, "ui.session_delete.needs_login", &[]),
            Outcome::NotFound => host::text(host, "ui.session_delete.not_found", &[]),
            Outcome::ServerFailed => host::text(host, "ui.session_delete.server_failed", &[self.error.as_deref().unwrap_or("")]),
        }
    }
}

pub struct SessionDeletion;

impl SessionDeletion {
    /// Delete a session by its id on this PC and/or on the server (0 for "not there"). Either id may be unknown:
    /// the other is looked up.
    pub fn delete(
        api: &PitCrewApiClient, store: &dyn SessionDeletionStore, mut local_id: i32, mut server_id: i32, cancel: Cancel,
    ) -> Result<DeletionResult, Cancelled> {
        if local_id <= 0 && server_id > 0 {
            local_id = store.local_session_id_for_server(server_id).unwrap_or(0);
        }
        if server_id <= 0 && local_id > 0 {
            server_id = store.get_server_session_id(local_id);
        }
        if local_id <= 0 && server_id <= 0 {
            return Ok(DeletionResult::of(Outcome::NotFound));
        }
        if local_id > 0 && store.current_session_id() == local_id {
            return Ok(DeletionResult::of(Outcome::Recording));
        }

        if server_id > 0 {
            if !api.is_logged_in() {
                return Ok(DeletionResult::of(Outcome::NeedsLogin));
            }
            let (status, error) = api.delete_session(server_id, cancel)?;
            check(cancel)?;
            // 404: not (or no longer) on the server, which is what was asked
            if status != 200 && status != 404 {
                return Ok(DeletionResult { outcome: Outcome::ServerFailed, error: Some(error.unwrap_or_else(|| status.to_string())) });
            }
            if status == 404 && local_id <= 0 {
                return Ok(DeletionResult::of(Outcome::NotFound));
            }
        }
        if local_id > 0 {
            store.delete_session(local_id);
        }
        Ok(DeletionResult::of(Outcome::Deleted))
    }
}
