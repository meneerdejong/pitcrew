use super::*;
use crate::{
    championship::{
        capture::tests::{fixture, race},
        RaceCapture,
    },
    profile_sync::test_server::{Recorded, TestServer},
};
use pitcrew_core::models::RaceState;
use serde_json::{json, Value};

struct Race {
    _root: tempfile::TempDir,
    path: PathBuf,
    id: String,
    api: PitCrewApiClient,
    server: TestServer,
    cancel: AtomicBool,
}
impl Race {
    fn new() -> Self {
        let root = tempfile::tempdir().unwrap();
        let profile = root.path().join("Users/42");
        let s = fixture(&profile);
        let server = TestServer::start();
        let api = PitCrewApiClient::new();
        api.set_base_url(&server.url());
        server.push(
            200,
            r#"{"user_id":42,"username":"driver","token":"simulated"}"#,
        );
        assert!(api.login("driver", "test", None).success);
        server.take();
        Self {
            _root: root,
            path: profile.join("Championship"),
            id: s.state.season_id,
            api,
            server,
            cancel: AtomicBool::new(false),
        }
    }
    fn sync<'a>(&'a self, recording: &'a dyn Fn() -> bool) -> Sync<'a> {
        Sync {
            path: &self.path,
            api: &self.api,
            owner: 42,
            season: &self.id,
            cancel: &self.cancel,
            recording,
            language: "nl",
        }
    }
    fn current(&self) -> Snapshot {
        Snapshot::current(&self.path).unwrap().unwrap()
    }
    fn register(&self) {
        self.server.push(201, r#"{"season_id":81}"#);
        assert_eq!(self.sync(&|| true).run().unwrap(), Status::Done);
        let sent = self.server.take();
        assert_eq!(sent.len(), 1);
        assert_eq!(sent[0].target, "/api/championship/secure/seasons");
        assert!(self.current().state.server.protected);
    }
    fn race(&self, proven: bool) {
        let s = self.current();
        let mut capture = RaceCapture::for_profile(self.path.parent().unwrap().into());
        let track = "Hockenheim_GP";
        if proven {
            capture
                .frame("AMS2", 42, &race(&s, track, RaceState::NotStarted))
                .unwrap();
            assert!(capture.take_start().is_none());
            capture
                .frame("AMS2", 42, &race(&s, track, RaceState::Racing))
                .unwrap();
            assert_eq!(
                capture.take_start(),
                s.state.server.protected.then(|| (self.id.clone(), 1))
            );
            capture
                .frame("AMS2", 42, &race(&s, track, RaceState::Racing))
                .unwrap();
            assert!(capture.take_start().is_none());
        }
        capture
            .frame("AMS2", 42, &race(&s, track, RaceState::Finished))
            .unwrap();
        capture.stop().unwrap();
        assert_eq!(self.current().state.pending_rounds.len(), 1);
    }
}
fn targets(requests: &[Recorded]) -> Vec<&str> {
    requests.iter().map(|r| r.target.as_str()).collect()
}
fn body(r: &Recorded) -> Value {
    serde_json::from_slice(&r.body).unwrap()
}

#[test]
fn retry_uses_original_registration_and_result_and_resumes_after_settlement_timeout() {
    let r = Race::new();
    r.server.push(503, "{}");
    assert_eq!(r.sync(&|| false).run().unwrap(), Status::Waiting);
    let first = r.server.take();
    assert_eq!(body(&first[0])["external_ref"], r.id);
    assert_eq!(body(&first[0])["drivers"].as_array().unwrap().len(), 3);
    assert_eq!(body(&first[0])["drivers"][2]["name"], "driver");
    r.race(true); // The pending registration remains valid after offline points arrive.
    r.server.push(200, r#"{"season_id":81}"#);
    r.server.push(503, "{}");
    assert_eq!(r.sync(&|| false).run().unwrap(), Status::Waiting);
    let second = r.server.take();
    assert_eq!(second[0].body, first[0].body);
    let event = body(&second[1])["event_id"].as_str().unwrap().to_owned();
    assert!(!event.is_empty());
    assert_eq!(body(&second[1])["results"][0]["name"], "driver");
    assert_eq!(body(&second[1])["expected_revision"], 0);
    r.server.push(409, r#"{"code":"conflict"}"#);
    r.server.push(
        200,
        &json!({"rounds":[{"round_number":1,"event_id":event}]}).to_string(),
    );
    r.server.push(503, "{}");
    assert_eq!(r.sync(&|| true).run().unwrap(), Status::Waiting);
    let third = r.server.take();
    assert_eq!(third[0].body, second[1].body);
    assert!(third[1].target.ends_with("/status"));
    assert_eq!(body(&third[2]), json!({"event_id":event}));
    assert_eq!(r.current().state.pending_rounds[0].sync_state, "uploaded");
    r.server.push(200, "{}");
    assert_eq!(r.sync(&|| true).run().unwrap(), Status::Done);
    assert_eq!(
        targets(&r.server.take()),
        ["/api/championship/secure/seasons/81/rounds/1/settle"]
    );
    let saved = r.current();
    assert!(saved.state.pending_rounds.is_empty());
    assert_eq!(saved.captured_sessions, vec![42]);
    let mut again = RaceCapture::for_profile(r.path.parent().unwrap().into());
    again
        .frame(
            "AMS2",
            42,
            &race(&saved, "Hockenheim_GP", RaceState::Finished),
        )
        .unwrap();
    assert!(r.current().state.pending_rounds.is_empty());
    assert_eq!(r.sync(&|| true).run().unwrap(), Status::Done);
    assert!(r.server.take().is_empty());
}
#[test]
fn foreign_event_incomplete_field_and_unwitnessed_start_stop_at_the_expected_step() {
    let r = Race::new();
    r.register();
    r.race(false);
    r.server.push(200, "{}");
    assert_eq!(r.sync(&|| false).run().unwrap(), Status::Held(1));
    assert_eq!(
        targets(&r.server.take()),
        ["/api/championship/secure/seasons/81/rounds"]
    );
    assert_eq!(r.sync(&|| false).run().unwrap(), Status::Held(1));
    assert!(r.server.take().is_empty());
    let r = Race::new();
    r.register();
    r.race(true);
    r.server.push(409, "{}");
    r.server.push(503, "{}");
    assert_eq!(r.sync(&|| false).run().unwrap(), Status::Waiting);
    r.server.take();
    r.server.push(409, "{}");
    r.server
        .push(200, r#"{"rounds":[{"round_number":1,"event_id":"other"}]}"#);
    assert_eq!(r.sync(&|| false).run().unwrap(), Status::Conflict(1));
    assert_eq!(r.server.take().len(), 2);
    assert_eq!(r.sync(&|| false).run().unwrap(), Status::Conflict(1));
    assert!(r.server.take().is_empty());
    let r = Race::new();
    r.register();
    r.race(true);
    Snapshot::edit(&r.path, &r.id, |s| {
        s.state.pending_rounds[0].results.pop();
        Ok(true)
    })
    .unwrap();
    assert_eq!(r.sync(&|| true).run().unwrap(), Status::Incomplete(1));
    assert!(r.server.take().is_empty());
}
#[test]
fn real_start_closes_existing_book_and_completed_title_is_settled_once() {
    let r = Race::new();
    r.register();
    r.server.push(409, r#"{"code":"book_closed"}"#);
    r.server.push(201, "{}");
    assert_eq!(r.sync(&|| false).run().unwrap(), Status::Done);
    let books = r.server.take();
    assert!(
        books[0].target.ends_with("/rounds/1/book") && books[1].target.ends_with("/title-book")
    );
    assert_eq!(body(&books[0])["entrants"].as_array().unwrap().len(), 2);
    assert_eq!(r.sync(&|| false).run().unwrap(), Status::Done);
    assert!(r.server.take().is_empty());
    r.sync(&|| true).close(1);
    assert!(r.server.take()[0].target.ends_with("/rounds/1/close"));
    Snapshot::edit(&r.path, &r.id, |s| {
        s.state
            .calendar
            .iter_mut()
            .for_each(|round| round.completed = true);
        Ok(true)
    })
    .unwrap();
    r.server.push(409, r#"{"code":"title_tie"}"#);
    assert_eq!(r.sync(&|| false).run().unwrap(), Status::Tie);
    assert!(!r.current().state.server.title_settled);
    r.server.push(200, "{}");
    assert_eq!(r.sync(&|| false).run().unwrap(), Status::Done);
    assert!(r.current().state.server.title_settled);
    assert!(r
        .server
        .take()
        .iter()
        .all(|q| q.target.ends_with("/title-book/settle")));
    assert_eq!(r.sync(&|| false).run().unwrap(), Status::Done);
    assert!(r.server.take().is_empty());
}
#[test]
fn wrong_profile_stale_season_and_raced_local_season_send_nothing() {
    let r = Race::new();
    r.race(false);
    assert_eq!(r.sync(&|| true).run().unwrap(), Status::Local);
    let mut sync = r.sync(&|| true);
    sync.owner = 7;
    assert!(sync.run().is_err());
    sync.owner = 42;
    sync.season = "replaced";
    assert!(sync.run().is_err());
    let wrong = r
        .path
        .parent()
        .unwrap()
        .parent()
        .unwrap()
        .join("7/Championship");
    sync.season = &r.id;
    sync.path = &wrong;
    assert!(sync.run().is_err());
    r.cancel.store(true, Ordering::Release);
    assert!(r.sync(&|| false).run().is_err());
    assert!(r.server.take().is_empty());
}
