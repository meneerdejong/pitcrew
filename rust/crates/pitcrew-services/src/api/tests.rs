//! Behaviour tests of the server connection against the loopback test server: what each status code does, the
//! retries, the batches and their order. (What the requests look like is the golden tour's, `tour.rs`.)

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use super::session_deletion::SessionDeletionStore;
use super::test_server::TestServer;
use super::*;

const LOGIN: &str = r#"{"token":"tok-test-1","username":"ann","user_id":7,"display_name":"Ann"}"#;

/// A client logged in at a fresh test server, with the events it raised.
fn logged_in() -> (TestServer, PitCrewApiClient, Arc<Mutex<Vec<ApiEvent>>>) {
    let server = TestServer::start();
    let api = PitCrewApiClient::new();
    api.set_base_url(&server.url());
    let events = Arc::new(Mutex::new(Vec::new()));
    let seen = events.clone();
    api.on_event(move |event| seen.lock().unwrap().push(event.clone()));
    server.push(200, LOGIN);
    assert!(api.login("ann", "pw", None).success);
    server.take();
    events.lock().unwrap().clear();
    (server, api, events)
}

fn folder(name: &str) -> std::path::PathBuf {
    let folder = std::env::temp_dir().join(format!("pitcrew-api-test-{}-{name}", std::process::id()));
    let _ = std::fs::remove_dir_all(&folder);
    std::fs::create_dir_all(&folder).unwrap();
    folder
}

#[test]
fn a_login_that_fails_says_why() {
    let server = TestServer::start();
    let api = PitCrewApiClient::new();
    api.set_base_url(&server.url());

    server.push(401, r#"{"error":"Invalid credentials"}"#);
    let result = api.login("ann", "wrong", None);
    assert!(!result.success);
    assert_eq!(result.error.as_deref(), Some("Invalid credentials"));
    assert!(!api.is_logged_in());

    server.push(200, "<html>502</html>");
    let result = api.login("ann", "pw", None);
    assert_eq!(result.error.as_deref(), Some("Server returned HTML instead of JSON (server may be down or returning an error page)"));

    server.push(200, r#"{"username":"ann"}"#);
    assert_eq!(api.login("ann", "pw", None).error.as_deref(), Some("Login failed"));

    let cancel = AtomicBool::new(true);
    assert_eq!(api.login("ann", "pw", Some(&cancel)).error.as_deref(), Some("The operation was canceled."));
    assert_eq!(server.take().len(), 3, "a cancelled login asks nothing");

    // No server at all: the error is the connection's, and nothing panics
    let closed = PitCrewApiClient::new();
    closed.set_base_url("http://127.0.0.1:1");
    assert!(!closed.login("ann", "pw", None).success);
    assert!(!closed.test_connection());
    assert_eq!(closed.get_json_with_status("/api/x").0, 0);
}

#[test]
fn a_401_ends_the_login_and_tells_an_expired_token_from_a_vanished_account() {
    let (server, api, events) = logged_in();
    server.push(401, r#"{"error":"Token expired"}"#);
    assert_eq!(api.get_stats(), None);
    assert!(!api.is_logged_in());
    assert_eq!(api.username(), None);
    assert_eq!(*events.lock().unwrap(), [ApiEvent::TokenExpired, ApiEvent::LoginStatusChanged(false)]);

    let (server, api, events) = logged_in();
    assert!(api.capability_auth().is_some());
    server.push(401, r#"{"error":"gone","code":"account_gone"}"#);
    assert_eq!(api.get_profile(), None);
    assert!(!api.is_logged_in());
    assert!(api.capability_auth().is_none());
    assert_eq!(*events.lock().unwrap(), [ApiEvent::AccountGone, ApiEvent::LoginStatusChanged(false)]);

    // A 401 for another token than the login's (the setup-capability cache's old account) changes nothing
    let (server, api, events) = logged_in();
    server.push(401, r#"{"error":"Token expired"}"#);
    let car = pitcrew_core::setup::SetupCapabilityCar { game: "AMS2".into(), car: "x".into(), car_class: "y".into() };
    assert_eq!(api.setup_capabilities(&server.url(), "tok-old", &car, None, None), None);
    assert!(api.is_logged_in());
    assert!(events.lock().unwrap().is_empty());
    for status in [400, 413, 422] {
        server.push(status, "{}");
        assert!(api.setup_capabilities(&server.url(), "tok-old", &car, None, None).unwrap().rejected);
    }

    // Signalling revokes only the identity it authenticated
    api.invalidate_session(Some("tok-other"));
    assert!(api.is_logged_in());
    api.invalidate_session(Some("tok-test-1"));
    assert!(!api.is_logged_in());
}

#[test]
fn a_session_the_driver_deleted_is_not_uploaded_again() {
    let (server, api, _) = logged_in();
    let session = SyncSession { track: "Spa".into(), car: "963".into(), session_type: "Race".into(), ..Default::default() };

    // 410: the tombstone of a deleted session
    server.push(410, r#"{"error":"deleted"}"#);
    let result = api.create_session(&session, Some("c-1"), None);
    assert!(!result.success);
    assert_eq!(result.error.as_deref(), Some(PitCrewApiClient::SESSION_DELETED));
    server.push(410, r#"{"error":"deleted"}"#);
    let sync = api.sync_session(&session, &[], &[], None).unwrap();
    assert_eq!(sync.error.as_deref(), Some("SESSION_DELETED"));
    assert_eq!(server.take().len(), 2, "nothing follows a refused session");

    // Another refusal carries the server's own words, or the app's
    server.push(400, r#"{"error":"track is required"}"#);
    assert_eq!(api.create_session(&session, None, None).error.as_deref(), Some("track is required"));
    server.push(500, "{}");
    assert_eq!(api.create_session(&session, None, None).error.as_deref(), Some("Failed to create the session"));

    // A 404 with the route's own error while frames or laps go up: gone on the server. A plain 404 page is not.
    let lap = SyncLapTime { local_id: 1, lap_number: 1, lap_time: 80.0, valid: true, ..Default::default() };
    server.push_with(404, &[("Content-Type", "text/html")], b"<html>Not Found</html>");
    assert!(!api.send_lap_time(50, &lap));
    assert!(!api.was_deleted_on_server(50));
    server.push(404, r#"{"error":"Session not found"}"#);
    assert!(!api.send_lap_time(50, &lap));
    assert!(api.was_deleted_on_server(50));
    assert!(!api.was_deleted_on_server(51));

    let frame = TelemetryPayload { lap: 1, ..Default::default() };
    server.push(404, r#"{"error":"Session not found"}"#);
    assert_eq!(api.send_telemetry_batch(51, std::slice::from_ref(&frame), None), Ok(false));
    assert!(api.was_deleted_on_server(51));

    // The acknowledgement must count what was sent
    server.push(200, r#"{"count":2}"#);
    assert_eq!(api.send_telemetry_batch(52, std::slice::from_ref(&frame), None), Ok(false));
    server.push(200, r#"{"count":1}"#);
    assert_eq!(api.send_telemetry_batch(52, std::slice::from_ref(&frame), None), Ok(true));
    server.push(200, r#"{"success":true}"#);
    assert_eq!(api.send_telemetry_batch(52, std::slice::from_ref(&frame), None), Ok(true), "an older server counts nothing");
    server.push(200, "[]");
    assert_eq!(api.send_telemetry_batch(52, &[frame], None), Ok(false));

    // An older server without the completion route still completes
    server.push(404, "<html>");
    assert_eq!(api.complete_session_upload(52, None), Ok(true));
    server.push(500, "{}");
    assert_eq!(api.complete_session_upload(52, None), Ok(false));
}

#[test]
fn deleting_a_session_tells_gone_from_a_server_that_cannot_delete() {
    let (server, api, _) = logged_in();
    server.push(200, r#"{"success":true}"#);
    assert_eq!(api.delete_session(5, None), Ok((200, None)));
    server.push(404, r#"{"error":"Session not found"}"#);
    assert_eq!(api.delete_session(5, None), Ok((404, Some("Session not found".to_string()))));
    server.push_with(404, &[("Content-Type", "text/html")], b"<html>Not Found</html>");
    assert_eq!(api.delete_session(5, None), Ok((501, Some("server".to_string()))));
    server.push(409, r#"{"error":"busy"}"#);
    assert_eq!(api.delete_session(5, None), Ok((409, Some("busy".to_string()))));
    let cancel = AtomicBool::new(true);
    assert_eq!(api.delete_session(5, Some(&cancel)), Err(Cancelled));
    server.take();

    struct Store {
        recording: i32,
        deleted: Mutex<Vec<i32>>,
    }
    impl SessionDeletionStore for Store {
        fn local_session_id_for_server(&self, server_id: i32) -> Option<i32> {
            (server_id == 900).then_some(9)
        }
        fn get_server_session_id(&self, local_id: i32) -> i32 {
            if local_id == 9 { 900 } else { 0 }
        }
        fn current_session_id(&self) -> i32 {
            self.recording
        }
        fn delete_session(&self, local_id: i32) {
            self.deleted.lock().unwrap().push(local_id);
        }
    }
    let store = Store { recording: 3, deleted: Mutex::new(Vec::new()) };
    let run = |local, on_server| SessionDeletion::delete(&api, &store, local, on_server, None).unwrap();

    assert_eq!(run(0, 0).outcome, Outcome::NotFound);
    assert_eq!(run(3, 0).outcome, Outcome::Recording);
    // Only on this PC: no request
    assert!(run(4, 0).success());
    assert!(server.take().is_empty());
    // The server copy first; found by either id
    let result = run(0, 900);
    assert_eq!(result.outcome, Outcome::Deleted);
    assert_eq!(result.message(&DefaultHost), "Session deleted.");
    assert_eq!(server.take()[0].target, "/api/sessions/900");
    // Already gone on the server is what was asked; the server failing deletes nothing
    server.push(404, r#"{"error":"Session not found"}"#);
    assert!(run(9, 0).success());
    server.push(404, r#"{"error":"Session not found"}"#);
    assert_eq!(run(0, 901).outcome, Outcome::NotFound);
    server.push(500, r#"{"error":"database"}"#);
    let failed = run(9, 0);
    assert_eq!(failed.outcome, Outcome::ServerFailed);
    assert_eq!(failed.message(&DefaultHost), "The server could not delete the session (database). Nothing has been deleted; try again later.");
    server.push_with(404, &[("Content-Type", "text/html")], b"<html>");
    assert_eq!(run(9, 0).error.as_deref(), Some("server"));
    assert_eq!(*store.deleted.lock().unwrap(), [4, 9, 9]);

    api.logout();
    assert_eq!(run(9, 0).outcome, Outcome::NeedsLogin);
    assert!(run(4, 0).success(), "a session that was never synced needs no login");
}

#[test]
fn a_sync_sends_frames_in_batches_of_2000_before_the_laps() {
    let (server, api, _) = logged_in();
    let rows: Vec<SyncTelemetry> = (1..=4500).rev().map(|id| SyncTelemetry { local_id: id, lap: 1, ..Default::default() }).collect();
    let laps: Vec<SyncLapTime> =
        (1..=3).map(|n| SyncLapTime { local_id: n, lap_number: n, lap_time: 80.0 + n as f32, valid: true, ..Default::default() }).collect();
    let session = SyncSession { client_session_id: "c-9".into(), track: "Spa".into(), ..Default::default() };

    server.push(200, r#"{"session_id":77}"#);
    for count in [2000, 2000, 500] {
        server.push(200, &format!(r#"{{"count":{count}}}"#));
    }
    server.push(200, "{}");
    server.push(500, "{}"); // the second lap fails: it is not marked, the third still goes
    let result = api.sync_session(&session, &rows, &laps, None).unwrap();
    assert!(result.success);
    assert_eq!((result.server_session_id, result.telemetry_synced, result.lap_times_synced), (77, 4500, 2));
    assert_eq!(result.synced_lap_ids, [1, 3]);

    let requests = server.take();
    let targets: Vec<&str> = requests.iter().map(|r| r.target.as_str()).collect();
    assert_eq!(
        targets,
        [
            "/api/sessions",
            "/api/telemetry/batch",
            "/api/telemetry/batch",
            "/api/telemetry/batch",
            "/api/laptimes",
            "/api/laptimes",
            "/api/laptimes"
        ]
    );
    // Each batch holds its rows in the order of their ids, under a key of its own
    let mut keys = Vec::new();
    for (request, size) in requests[1..4].iter().zip([2000usize, 2000, 500]) {
        assert_eq!(request.header("Content-Encoding"), Some("gzip"));
        let body: serde_json::Value = serde_json::from_str(&request.text()).unwrap();
        assert_eq!(body["session_id"], 77);
        assert_eq!(body["data"].as_array().unwrap().len(), size);
        keys.push(body["client_batch_id"].as_str().unwrap().to_string());
    }
    assert!(keys[0] != keys[1] && keys[1] != keys[2]);
    assert!(keys.iter().all(|k| k.len() == 64));

    // A batch that fails stops the sync before the laps
    server.push(200, r#"{"session_id":78}"#);
    server.push(503, "{}");
    let result = api.sync_session(&session, &rows[..10], &laps, None).unwrap();
    assert!(!result.success);
    assert_eq!(result.server_session_id, 78);
    assert_eq!(result.error.as_deref(), Some("Telemetry upload interrupted"));
    assert_eq!(server.take().len(), 2);

    // Rows without their ids cannot be a batch
    assert!(api.prepare_telemetry_batch(1, &[SyncTelemetry::default()]).is_err());
    assert!(api.prepare_telemetry_batch(1, &[]).is_err());
    let twice = [SyncTelemetry { local_id: 4, ..Default::default() }, SyncTelemetry { local_id: 4, ..Default::default() }];
    assert!(api.prepare_telemetry_batch(1, &twice).is_err());
    // The same rows give the same body and key again (a retry is the same request)
    let first = api.prepare_telemetry_batch(77, &rows[..3]).unwrap();
    assert_eq!(first, api.prepare_telemetry_batch(77, &rows[..3]).unwrap());

    // Not logged in: nothing is sent
    api.logout();
    assert_eq!(api.sync_session(&session, &rows[..1], &laps, None).unwrap().error.as_deref(), Some("Not logged in"));
    assert!(!api.send_lap_time(1, &laps[0]));
    assert!(server.take().is_empty());
}

#[test]
fn the_sync_reads_are_spaced_and_a_429_waits_for_retry_after() {
    let (server, api, _) = logged_in();
    // Two reads in a row: the second waits until 350 ms after the first
    let start = Instant::now();
    assert!(api.pull_sessions(None).is_some());
    assert!(api.pull_lap_times(4, None).is_some());
    assert!(start.elapsed() >= Duration::from_millis(340), "{:?}", start.elapsed());

    // 429 with Retry-After: waited, asked again, twice at most
    server.push_with(429, &[("Retry-After", "1")], b"{}");
    server.push(200, r#"{"sessions":[]}"#);
    let start = Instant::now();
    assert_eq!(api.pull_sessions(None), Some(serde_json::json!({ "sessions": [] })));
    assert!(start.elapsed() >= Duration::from_millis(1000));
    assert_eq!(server.take().len(), 4);

    for _ in 0..3 {
        server.push_with(429, &[("Retry-After", "0")], b"{}");
    }
    assert_eq!(api.pull_telemetry(4, 0, 200, None, None), None, "the third 429 is the answer");
    assert_eq!(server.take().len(), 3);

    // Without Retry-After the wait is 65 s: a cancel ends it
    server.push(429, "{}");
    let cancel = Arc::new(AtomicBool::new(false));
    let setter = cancel.clone();
    let thread = std::thread::spawn(move || {
        std::thread::sleep(Duration::from_millis(700));
        setter.store(true, Ordering::SeqCst);
    });
    let start = Instant::now();
    assert_eq!(api.pull_sessions(Some(&cancel)), None);
    assert!(start.elapsed() < Duration::from_secs(10));
    thread.join().unwrap();
    assert_eq!(server.take().len(), 1);
}

#[test]
fn report_stays_with_the_login_and_server_that_authorized_it() {
    let (server, api, _) = logged_in();
    let other = TestServer::start();
    let auth = api.capability_auth().unwrap();
    let payload = BugReportPayload::default();
    api.set_base_url(&other.url());
    assert_eq!(api.submit_bug_report_as(&auth, &payload, None).error, BugReportSendError::Cancelled);
    assert!(other.take().is_empty());
    api.set_base_url(&server.url());
    api.logout();
    server.push(200, LOGIN);
    assert!(api.login("ann", "pw", None).success);
    server.take();
    assert_eq!(api.submit_bug_report_as(&auth, &payload, None).error, BugReportSendError::Cancelled);
    assert!(server.take().is_empty());
}

#[test]
fn corner_passes_and_bug_reports_by_status() {
    let (server, api, _) = logged_in();
    let pass = [CornerPassData { lap_number: 1, corner_number: 2, ..Default::default() }];
    for (status, expected) in [
        (200, CornerUpload::Sent),
        (400, CornerUpload::Refused),
        (404, CornerUpload::Refused),
        (413, CornerUpload::Refused),
        (429, CornerUpload::Failed),
        (500, CornerUpload::Failed),
    ] {
        server.push(status, "{}");
        assert_eq!(api.send_corner_passes(9, &pass), expected, "{status}");
    }

    let payload = BugReportPayload::default();
    for (status, expected) in [
        (404, BugReportSendError::NotSupported),
        (405, BugReportSendError::NotSupported),
        (429, BugReportSendError::RateLimited),
        (413, BugReportSendError::TooLarge),
        (500, BugReportSendError::Server),
    ] {
        server.push(status, "{}");
        let result = api.submit_bug_report(&payload, None);
        assert!(!result.success);
        assert_eq!((result.error, result.status_code), (expected, status as i32));
    }
    let cancel = AtomicBool::new(true);
    assert_eq!(api.submit_bug_report(&payload, Some(&cancel)).error, BugReportSendError::Cancelled);

    // The room passwords
    server.push(403, "{}");
    assert_eq!(api.unlock_voice_channel(1, "x"), RoomAccess::WrongPassword);
    server.push(429, "{}");
    assert_eq!(api.join_team_room("a", "x").access, RoomAccess::TooManyTries);
    server.push(500, "{}");
    assert_eq!(api.get_public_room().access, RoomAccess::Failed);
    server.push(409, r#"{"error":"name taken"}"#);
    assert_eq!(api.create_voice_channel("a", None), (None, Some("name taken".to_string())));
    server.push(500, "{}");
    assert_eq!(api.create_voice_channel("a", None), (None, Some("HTTP 500".to_string())));

    // An account that is deleted later, a wrong password
    server.push(403, r#"{"error":"Wrong password"}"#);
    let wrong = api.delete_account("x");
    assert!(!wrong.success && wrong.wrong_password);
    assert_eq!(wrong.error.as_deref(), Some("Wrong password"));
    server.push(202, r#"{"completed":false}"#);
    let later = api.delete_account("pw");
    assert!(later.success && !later.completed);
}

#[test]
fn answers_are_read_as_the_app_reads_them() {
    let (server, api, _) = logged_in();
    server.push(
        200,
        r#"{"success":true,"update_available":true,"latest_version":"0.8.9","download_url":"https://pitcrewdrive.nl/d.msi","mandatory":true,"sha256":"ab"}"#,
    );
    let update = api.check_for_update().unwrap();
    assert!(update.update_available && update.mandatory);
    assert_eq!(update.latest_version, "0.8.9");
    assert_eq!(update.download_url.as_deref(), Some("https://pitcrewdrive.nl/d.msi"));
    assert_eq!(update.sha256.as_deref(), Some("ab"));
    assert_eq!(update.release_notes, None);
    server.push(200, r#"{"success":false}"#);
    assert_eq!(api.check_for_update(), None);
    // An untrusted download address asks nothing
    assert_eq!(api.download_update(&format!("{}/d.msi", server.url()), "PitCrew.msi", None, Some(&"0".repeat(64))), None);
    server.take();
    assert!(server.take().is_empty());

    server.push(200, r#"{"success":true,"ratings":{"safety_rating":3.42,"safety_class":"A","total_xp":1200,"total_laps":88}}"#);
    let ratings = api.get_ratings().unwrap();
    assert_eq!((ratings.safety_rating, ratings.safety_class.as_str(), ratings.total_xp, ratings.total_laps), (3.42, "A", 1200, 88));
    assert_eq!(ratings.xp_level, "Rookie");
    server.push(200, r#"{"success":true,"ratings":{"total_xp":"many"}}"#);
    assert_eq!(api.get_ratings(), None);

    server.push(200, r#"{"best_lap":{"lap_time":83.457}}"#);
    assert_eq!(api.get_other_players_best_lap("Spa", "963"), Some(83.457));
    server.push(200, r#"{"best_lap":null}"#);
    assert_eq!(api.get_other_players_best_lap("Spa", "963"), None);

    server.push(200, r#"{"benchmark":{"p50":84.1}}"#);
    assert_eq!(api.get_track_benchmark("Spa", "963", ""), Some(serde_json::json!({ "p50": 84.1 })));
    server.push(200, r#"{"entry":{},"lap":[]}"#);
    assert_eq!(api.get_reference_lap("AMS2", "Spa", "GP", "963"), None, "a lap that is no object is none");

    server.push(
        200,
        r#"{"success":true,"race_channel_id":12,"pitcrew_users_in_race":[{"user_id":9,"ams2_player_name":"Bob","username":"bob"}]}"#,
    );
    let race = api.update_race_presence("Ann", "Spa", "Race", &["Ann", "Bob"], None).unwrap();
    assert_eq!(race.race_channel_id, Some(12));
    assert_eq!(race.pit_crew_users, [RaceUser { user_id: 9, ams_name: "Bob".into(), username: "bob".into() }]);

    server.push(
        200,
        r#"{"conversations":[{"id":4,"other_user":{"id":9,"username":"bob"},"last_message":"hoi","unread_count":2},{"id":5,"name":null}]}"#,
    );
    let conversations = api.get_conversations().unwrap();
    assert_eq!(serde_json::Value::from(conversations[0].clone()), serde_json::json!({
        "id": 4, "other_user_id": 9, "partner_name": "bob", "last_message": "hoi", "unread_count": 2
    }));
    assert_eq!(serde_json::Value::from(conversations[1].clone()), serde_json::json!({
        "id": 5, "partner_name": "Groep", "last_message": "", "unread_count": 0
    }));
    server.push(200, r#"{"messages":[{"sender_id":7,"sender_name":"ann","body":"hoi","created_at":"x"},{"sender_id":9,"body":"hé"}]}"#);
    let messages = api.get_messages(4).unwrap();
    assert_eq!(messages[0]["is_mine"], true);
    assert_eq!(messages[1]["is_mine"], false);
    server.push(200, r#"{"relationships":[{"user_id":9,"type":"friend","online":true,"note":null}]}"#);
    assert_eq!(
        serde_json::Value::from(api.get_relationships().unwrap().remove(0)),
        serde_json::json!({ "user_id": 9, "type": "friend", "online": "True", "note": "" })
    );
    server.push(200, r#"{"success":true,"ice_servers":[{"urls":["stun:stun.example.org:3478","turn:turn.example.org:3478"],"username":"u","credential":"c"}]}"#);
    assert_eq!(api.get_ice_config().unwrap().len(), 2);
}

#[cfg(windows)]
#[test]
fn credentials_are_saved_without_the_plain_token_and_read_back() {
    let (_server, api, _) = logged_in();
    let dir = folder("credentials");
    let file = dir.join("credentials.json");
    api.save_credentials(&file).unwrap();
    let text = std::fs::read_to_string(&file).unwrap();
    assert!(!text.contains("tok-test-1"), "the token is encrypted on disk");
    assert!(text.contains("\"username\":\"ann\"") && text.contains("\"user_id\":7"));

    let other = PitCrewApiClient::new();
    assert!(other.load_credentials(&file));
    assert_eq!(other.auth_token().as_deref(), Some("tok-test-1"));
    assert_eq!(other.username().as_deref(), Some("ann"));
    assert_eq!(other.user_id(), Some(7));
    assert_eq!(other.base_url(), api.base_url(), "plain http is kept for this PC only");

    // A file of before the encryption: read, and encrypted from then on. A plain-http server elsewhere is not kept.
    std::fs::write(&file, r#"{"base_url":"http://example.test","username":"bob","token":"tok-plain-2","user_id":8}"#).unwrap();
    let old = PitCrewApiClient::new();
    assert!(old.load_credentials(&file));
    assert_eq!(old.auth_token().as_deref(), Some("tok-plain-2"));
    assert_eq!(old.base_url(), "https://api.pitcrewdrive.nl");
    assert!(!std::fs::read_to_string(&file).unwrap().contains("tok-plain-2"));

    std::fs::write(&file, r#"{"username":"bob"}"#).unwrap();
    assert!(!PitCrewApiClient::new().load_credentials(&file));
    std::fs::write(&file, "not json").unwrap();
    assert!(!PitCrewApiClient::new().load_credentials(&file));
    assert!(!PitCrewApiClient::new().load_credentials(&dir.join("none.json")));
    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn the_reference_lap_is_fetched_once_and_stored() {
    let (server, api, _) = logged_in();
    let dir = folder("reference");
    let store = ReferenceLapStore::new(Some(&dir));
    assert!(!store.available());
    assert!(store.all().is_empty());

    // The server has none: asked once, not again within two hours
    server.push(404, r#"{"error":"none"}"#);
    assert!(!store.sync(&api, "AMS2", "Spa", "GP", "Porsche 963"));
    assert!(!store.sync(&api, "ams2", "SPA", "gp", "porsche 963"));
    assert_eq!(server.take().len(), 1);
    // Nothing to ask without a track or a car, or without a login
    assert!(!store.sync(&api, "AMS2", " ", "GP", "Porsche 963"));
    assert!(!store.sync(&api, "AMS2", "Spa", "GP", ""));
    assert!(server.take().is_empty());

    // The car limits need no login; a failure is not asked again either
    server.push(500, "{}");
    assert!(!store.sync_car_limits(&api));
    assert!(!store.sync_car_limits(&api));
    let requests = server.take();
    assert_eq!(requests.len(), 1);
    assert_eq!(requests[0].target, "/api/reference/car-limits");

    api.logout();
    let fresh = ReferenceLapStore::new(Some(&dir));
    assert!(!fresh.sync(&api, "AMS2", "Monza", "GP", "Porsche 963"));
    assert!(server.take().is_empty());
    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn friends_and_teams_fail_quietly() {
    let server = TestServer::start();
    let url = server.url();
    let social = SocialClient::new(move || url.clone(), || None);

    server.push(200, r#"{"friends":[{"user_id":9,"username":"bob","is_online":1},{"user_id":10,"username":"cy","is_online":false}]}"#);
    let friends = social.friends().unwrap();
    assert_eq!(friends.len(), 2);
    assert!(friends[0].online && !friends[1].online);
    assert_eq!(server.take()[0].header("Authorization"), None, "no token: no header");

    server.push(500, r#"{"error":"down"}"#);
    assert_eq!(social.friends(), None);
    server.push(200, "not json");
    assert_eq!(social.friends(), None);
    server.push_with(200, &[], b"");
    assert_eq!(social.friends(), Some(Vec::new()), "an empty answer is an empty object");

    server.push(409, r#"{"error":"name_taken"}"#);
    assert_eq!(social.create_team("a", "b"), "name_taken");
    server.push(500, r#"[]"#);
    assert_eq!(social.create_team("a", "b"), "failed");

    server.push(
        200,
        r#"{"player":{"id":9,"username":"bob","created_at":"2026-01-01","relation":"friend","sessions_hidden":true,
            "stats":{"safety_rating":3.456,"total_laps":120,"total_distance_km":1234.5,"xp_level":"Pro"},"teams":[{"name":"Rood"}]}}"#,
    );
    let page = social.player(9).unwrap();
    assert_eq!((page.id, page.name.as_str(), page.relation.as_str(), page.sessions_hidden), (9, "bob", "friend", true));
    assert_eq!(
        page.stats.unwrap(),
        [("rating".to_string(), "3.46".to_string()), ("laps".to_string(), "120".to_string()), ("distance".to_string(), "1234".to_string())]
    );
    assert_eq!(page.teams, Some(vec!["Rood".to_string()]));
    assert_eq!(page.presets, None);

    server.push(200, r#"{"show":{"stats":true,"teams":false,"presets":1}}"#);
    let show = social.my_privacy().unwrap();
    assert_eq!((show["stats"], show["teams"], show["presets"]), (true, false, false));
}

#[test]
fn track_verdict_sync_keeps_valid_layouts_and_reuses_the_fresh_index() {
    let dir = folder("track-verdicts");
    let store = super::reference_lap::ReferenceLapStore::new(Some(&dir));
    let api = PitCrewApiClient::new();
    let server = TestServer::start();
    api.set_base_url(&server.url());
    server.push(200, r#"{"layouts":[{"game":"AC","track":"Spa","variation":"GP","file":"ac/spa.json","data":{"bins":[1,2]}},{"track":"missing data","file":"ignored.json"}]}"#);
    assert!(store.sync_track_limits(&api));
    assert!(!store.sync_track_limits(&api));
    let requests = server.take();
    assert_eq!(requests.len(), 1);
    let read = |file| serde_json::from_str::<serde_json::Value>(
        &std::fs::read_to_string(dir.join("track-limits").join(file)).unwrap()).unwrap();
    assert_eq!(read("ac/spa.json")["bins"], serde_json::json!([1,2]));
    assert_eq!(read("index.json")["layouts"].as_array().unwrap().len(), 1);
    std::fs::remove_dir_all(dir).unwrap();
}
