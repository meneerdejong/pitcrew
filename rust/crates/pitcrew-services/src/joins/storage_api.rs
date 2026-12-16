//! The local store, the server connection and the log redactor as each other's stand-ins.
//!
//! Where a stand-in trait has no way to report a failure of the database (the C# method throws there and its caller
//! catches), the store's error becomes "nothing": an empty list, no id. The store has written the failure to the
//! app log by then.

use std::sync::atomic::{AtomicBool, Ordering};

use serde_json::Value;

use pitcrew_core::coaching::{CoachSample, TrackCornerMap};

use crate::api::dto::{CornerPassData, SyncLapTime};
use crate::api::{self, CornerCoachStore, CornerPassStore, PitCrewApiClient, SessionDeletionStore};
use crate::logging;
use crate::storage::cloud_session_cache::CloudSessionApi;
use crate::storage::session_deletion::SessionDeletionApi;
use crate::storage::{LocalTelemetryStore, StoreError, StoreResult};

// ── api's view of the store ─────────────────────────────────────────────────

impl CornerPassStore for LocalTelemetryStore {
    fn get_sessions_with_unsynced_corner_passes(&mut self) -> Vec<(i32, i32, String)> {
        LocalTelemetryStore::get_sessions_with_unsynced_corner_passes(self).unwrap_or_default()
    }

    fn get_unsynced_corner_passes(&mut self, session_id: i32, max: usize) -> Vec<(i32, CornerPassData)> {
        let max = i32::try_from(max).unwrap_or(i32::MAX);
        LocalTelemetryStore::get_unsynced_corner_passes(self, session_id, max).unwrap_or_default()
    }

    fn mark_corner_passes_synced(&mut self, local_ids: &[i32]) {
        let _ = LocalTelemetryStore::mark_corner_passes_synced(self, local_ids);
    }

    fn mark_all_corner_passes_synced(&mut self, session_id: i32) {
        let _ = LocalTelemetryStore::mark_all_corner_passes_synced(self, session_id);
    }
}

impl CornerCoachStore for LocalTelemetryStore {
    fn get_session_track_info(&self, session_id: i32) -> Option<(String, String, String, f32)> {
        LocalTelemetryStore::get_session_track_info(self, session_id)
    }

    fn load_coach_track_map(&self, game: &str, track: &str, variation: &str) -> Option<TrackCornerMap> {
        LocalTelemetryStore::load_coach_track_map(self, game, track, variation)
    }

    fn read_coach_samples(&self, session_id: i32) -> Vec<CoachSample> {
        LocalTelemetryStore::read_coach_samples(self, session_id)
    }

    fn get_lap_times_for_session(&self, session_id: i32) -> Vec<SyncLapTime> {
        LocalTelemetryStore::get_lap_times_for_session(self, session_id).unwrap_or_default()
    }

    fn get_session_car(&self, session_id: i32) -> Option<(String, String)> {
        LocalTelemetryStore::get_session_car(self, session_id)
    }
}

impl SessionDeletionStore for LocalTelemetryStore {
    fn local_session_id_for_server(&self, server_id: i32) -> Option<i32> {
        LocalTelemetryStore::local_session_id_for_server(self, server_id)
    }

    fn get_server_session_id(&self, local_id: i32) -> i32 {
        LocalTelemetryStore::get_server_session_id(self, local_id).unwrap_or(0)
    }

    fn current_session_id(&self) -> i32 {
        LocalTelemetryStore::current_session_id(self)
    }

    fn delete_session(&self, local_id: i32) {
        let _ = LocalTelemetryStore::delete_session(self, local_id);
    }
}

// ── api's view of the redactor ──────────────────────────────────────────────

impl api::LogRedactor for logging::LogRedactor {
    fn redact(&self, text: Option<&str>, windows_user: Option<&str>, machine_name: Option<&str>) -> Option<String> {
        logging::LogRedactor::redact(text, windows_user, machine_name)
    }

    fn redact_secrets(&self, text: &str) -> String {
        logging::LogRedactor::redact_secrets(Some(text))
    }
}

// ── storage's view of the server ────────────────────────────────────────────

/// The store's side asks "cancelled?" with a function, the client looks at a flag: the flag is set from the function
/// before the call, and the function is asked again after it. (A request that is on its way runs to its end either
/// way; see `api`.)
fn with_flag<T>(cancelled: &dyn Fn() -> bool, call: impl FnOnce(&AtomicBool) -> T) -> StoreResult<T> {
    let flag = AtomicBool::new(cancelled());
    if flag.load(Ordering::SeqCst) {
        return Err(StoreError::Cancelled);
    }
    let result = call(&flag);
    if cancelled() {
        return Err(StoreError::Cancelled);
    }
    Ok(result)
}

impl SessionDeletionApi for PitCrewApiClient {
    fn is_logged_in(&self) -> bool {
        PitCrewApiClient::is_logged_in(self)
    }

    fn delete_session(&self, server_session_id: i32, cancelled: &dyn Fn() -> bool) -> StoreResult<(u16, Option<String>)> {
        with_flag(cancelled, |flag| PitCrewApiClient::delete_session(self, server_session_id, Some(flag)))?.map_err(|_| StoreError::Cancelled)
    }
}

impl CloudSessionApi for PitCrewApiClient {
    fn is_logged_in(&self) -> bool {
        PitCrewApiClient::is_logged_in(self)
    }

    fn pull_sessions(&self, cancelled: &dyn Fn() -> bool) -> StoreResult<Option<Value>> {
        with_flag(cancelled, |flag| PitCrewApiClient::pull_sessions(self, Some(flag)))
    }

    fn pull_lap_times(&self, server_session_id: i32, cancelled: &dyn Fn() -> bool) -> StoreResult<Option<Value>> {
        with_flag(cancelled, |flag| PitCrewApiClient::pull_lap_times(self, server_session_id, Some(flag)))
    }

    fn pull_telemetry(
        &self, server_session_id: i32, offset: i32, limit: i32, cancelled: &dyn Fn() -> bool, after_id: Option<i64>,
    ) -> StoreResult<Option<Value>> {
        with_flag(cancelled, |flag| PitCrewApiClient::pull_telemetry(self, server_session_id, offset, limit, Some(flag), after_id))
    }
}

#[cfg(test)]
mod tests {
    use std::sync::Mutex;

    use super::*;
    use crate::api::test_server::TestServer;
    use crate::api::{BugReportBuilder, CornerCoachPayload, CornerPassUpload, CornerUpload, CrashInfo, Outcome, SessionDeletion};
    use crate::joins::testing::TempFolder;
    use crate::storage::cloud_session_cache::{CloudSessionCache, DownloadGate};
    use crate::storage::session_deletion;

    const LOGIN: &str = r#"{"token":"tok-test-1","username":"ann","user_id":7,"display_name":"Ann"}"#;

    fn logged_in() -> (TestServer, PitCrewApiClient) {
        let server = TestServer::start();
        let api = PitCrewApiClient::new();
        api.set_base_url(&server.url());
        server.push(200, LOGIN);
        assert!(api.login("ann", "pw", None).success);
        server.take();
        (server, api)
    }

    /// A finished session with two laps and three corner passes, known to the server as `server_id` (0: not synced).
    fn session(store: &LocalTelemetryStore, track: &str, server_id: i32) -> i32 {
        let id = store.start_session(track, "Car", "Practice", None, Some("GT3"), 5000.0, Some("AMS2"), None, None, None, None).unwrap();
        store.save_lap_time(1, 91.5, Some(30.0), Some(31.0), Some(30.5), true).unwrap();
        store.save_lap_time(2, 90.25, None, None, None, true).unwrap();
        for corner in 1..=3 {
            let pass = CornerPassData { session_id: id, lap_number: 1, corner_number: corner, entry_time: 1.0, exit_time: 4.5, ..Default::default() };
            store.save_corner_pass(&pass).unwrap();
        }
        store.end_session().unwrap();
        if server_id > 0 {
            store.mark_session_synced(id, server_id).unwrap();
        }
        id
    }

    #[test]
    fn the_corner_passes_of_the_real_store_go_out_through_the_real_client() {
        let folder = TempFolder::new("join-corner-passes");
        let mut store = folder.store();
        let local = session(&store, "Spa", 77);
        let (server, api) = logged_in();

        server.push(200, r#"{"inserted":3}"#);
        let mut log = Vec::new();
        let sent = CornerPassUpload::run(&mut store, |server_id, rows| api.send_corner_passes(server_id, rows), 10, |line| log.push(line.to_string()), None);
        assert_eq!(sent, Ok((3, 1)), "{log:?}");
        let requests = server.take();
        assert_eq!(requests.len(), 1);
        assert_eq!(requests[0].target, "/api/telemetry/corner-batch");
        let body = requests[0].text();
        assert!(body.contains("\"session_id\":77"), "{body}");
        assert_eq!(body.matches("\"corner_number\"").count(), 3, "{body}");

        // Marked as sent in the database: a second round has nothing to offer
        assert!(LocalTelemetryStore::get_sessions_with_unsynced_corner_passes(&store).unwrap().is_empty());
        assert_eq!(CornerPassUpload::run(&mut store, |_, _| CornerUpload::Failed, 10, |_| {}, None), Ok((0, 0)));
        assert!(server.take().is_empty());

        // The laps the website's corner table is built from are the store's rows
        let laps = CornerCoachStore::get_lap_times_for_session(&store, local);
        assert_eq!(laps.iter().map(|l| (l.lap_number, l.lap_time)).collect::<Vec<_>>(), [(1, 91.5), (2, 90.25)]);
        assert_eq!(CornerCoachStore::get_session_car(&store, local), Some(("Car".to_string(), "GT3".to_string())));
        assert_eq!(CornerCoachStore::get_session_track_info(&store, local).map(|t| (t.0, t.1, t.3)), Some(("AMS2".to_string(), "Spa".to_string(), 5000.0)));
        // No corner map was learned for this track, so there are no figures to send: the builder asks the real store
        // and says so
        assert!(CornerCoachPayload::build(&store, local).is_none());
        store.dispose();
    }

    #[test]
    fn a_session_is_deleted_on_the_real_server_connection_and_in_the_real_store() {
        let folder = TempFolder::new("join-delete");
        let store = folder.store();
        let first = session(&store, "Spa", 41);
        let second = session(&store, "Monza", 42);
        let third = session(&store, "Imola", 43);
        let (server, api) = logged_in();

        // The api module's deletion, with the store as its stand-in
        server.push(200, r#"{"deleted":true}"#);
        let result = SessionDeletion::delete(&api, &store, first, 0, None).unwrap();
        assert_eq!(result.outcome, Outcome::Deleted);
        let requests = server.take();
        assert_eq!((requests[0].method.as_str(), requests[0].target.as_str()), ("DELETE", "/api/sessions/41"));
        assert_eq!(SessionDeletionStore::get_server_session_id(&store, first), 0);
        assert_eq!(SessionDeletionStore::local_session_id_for_server(&store, 41), None);

        // The storage module's deletion, with the client as its stand-in; found by its server id
        server.push(200, r#"{"deleted":true}"#);
        let use_store = |work: &mut dyn FnMut(&LocalTelemetryStore) -> StoreResult<()>| work(&store);
        let result = session_deletion::delete(&api, &use_store, 0, 42, &|| false).unwrap();
        assert_eq!(result.outcome, session_deletion::Outcome::Deleted);
        assert_eq!(server.take()[0].target, "/api/sessions/42");
        assert_eq!(store.local_session_id_for_server(42), None);
        assert!(CornerCoachStore::get_lap_times_for_session(&store, second).is_empty());

        // The server refuses: nothing is deleted here
        server.push(500, r#"{"error":"database is down"}"#);
        let result = session_deletion::delete(&api, &use_store, third, 0, &|| false).unwrap();
        assert_eq!(result.outcome, session_deletion::Outcome::ServerFailed);
        assert_eq!(result.error.as_deref(), Some("database is down"));
        assert_eq!(store.local_session_id_for_server(43), Some(third));
        server.take();

        // Cancelled before it starts: no request, and the store's own error for it
        assert!(matches!(session_deletion::delete(&api, &use_store, third, 0, &|| true), Err(StoreError::Cancelled)));
        assert!(server.take().is_empty());
        store.dispose();
    }

    #[test]
    fn the_cloud_cache_asks_the_real_client() {
        let folder = TempFolder::new("join-cloud");
        let store = folder.store();
        let (server, api) = logged_in();
        let (gate, downloads) = (Mutex::new(()), DownloadGate::new(2));
        let cache = CloudSessionCache::new(&store, &api, &gate, &downloads);

        server.push(200, r#"{"sessions":[]}"#);
        assert_eq!(cache.refresh_index(&|| false, None).unwrap(), 0);
        let requests = server.take();
        assert_eq!((requests[0].method.as_str(), requests[0].target.as_str()), ("GET", "/api/sync/sessions"));

        assert!(matches!(cache.refresh_index(&|| true, None), Err(StoreError::Cancelled)));
        assert!(server.take().is_empty());
        store.dispose();
    }

    #[test]
    fn a_bug_report_is_cleaned_by_the_real_redactor() {
        let crash = CrashInfo {
            r#type: "System.IO.IOException".into(),
            message: r"Could not open C:\Users\andre\AppData\Local\PitCrew\x.db (Bearer abcdefghijklmnopqrstuvwxyz012345)".into(),
            ..Default::default()
        };
        let title = BugReportBuilder::crash_title(&crash, &logging::LogRedactor, Some("andre"), Some("STATION"));
        assert!(title.contains("IOException"), "{title}");
        assert!(!title.contains("andre") && !title.contains("abcdefghijklmnop"), "{title}");
    }
}
