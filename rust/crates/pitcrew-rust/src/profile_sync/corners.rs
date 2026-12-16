//! Jack's session report is sent once per profile and app run, either by the
//! completed-session upload or when the driver opens a previously synced session.
use super::check_profile_store;
use pitcrew_services::{
    api::{CornerCoachPayload, PitCrewApiClient},
    storage::LocalTelemetryStore,
};
use std::{
    collections::HashSet,
    path::{Path, PathBuf},
    sync::{Mutex, MutexGuard},
};

#[derive(Default)]
struct State {
    suspended: bool,
    active: HashSet<i32>,
    sent: HashSet<i32>,
}

pub(crate) struct CornerReports {
    root: PathBuf,
    owner: Option<i32>,
    state: Mutex<State>,
}

// A panicking analysis worker must still release its profile for logout.
struct Attempt<'a> {
    reports: &'a CornerReports,
    server: i32,
}

impl Drop for Attempt<'_> {
    fn drop(&mut self) {
        self.reports.state().active.remove(&self.server);
    }
}

impl CornerReports {
    pub(crate) fn new(root: &Path, owner: Option<i32>) -> Self {
        Self {
            root: root.into(),
            owner,
            state: Mutex::default(),
        }
    }

    fn state(&self) -> MutexGuard<'_, State> {
        self.state
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
    }

    /// Retire pending work before switching credentials or deleting account/session data.
    pub(crate) fn hold(&self, changing: bool) -> bool {
        let mut state = self.state();
        state.suspended = changing;
        !changing || state.active.is_empty()
    }

    pub(crate) fn send(
        &self,
        store: &LocalTelemetryStore,
        api: &PitCrewApiClient,
        local: i32,
        server: i32,
        cancelled: impl Fn() -> bool,
    ) {
        let Some(owner) = self.owner else { return };
        let eligible = || {
            !cancelled()
                && check_profile_store(&self.root, store, api, owner).is_ok()
                && local > 0
                && server > 0
                && store.current_session_id() != local
                && store.get_server_session_id(local).ok() == Some(server)
        };
        {
            let mut state = self.state();
            if state.suspended || state.sent.contains(&server) || !state.active.insert(server) {
                return;
            }
        }
        let _attempt = Attempt {
            reports: self,
            server,
        };
        if !eligible() {
            return;
        }
        let Some(figures) = CornerCoachPayload::build(store, local) else {
            return;
        };
        if eligible()
            && !self.state().suspended
            && api
                .post_json_payload(&format!("/api/session/{server}/corner-coach"), &figures)
                .0
        {
            self.state().sent.insert(server);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::profile_sync::{test_server::TestServer, tests::signed_in};
    use pitcrew_core::coaching::{TrackCornerMap, TrackTurn};
    use pitcrew_services::storage::telemetry_models::TelemetryRecord;
    use std::sync::atomic::AtomicBool;

    #[test]
    fn completion_and_opening_jack_retry_the_same_report_once_per_profile() {
        let directory = tempfile::tempdir().unwrap();
        let server = TestServer::start();
        let api = signed_in(&server);
        let db = crate::account::store_for(directory.path(), &api).unwrap();
        let reports = CornerReports::new(directory.path(), api.user_id());
        let local = db
            .start_session(
                "Test Circuit",
                "Test GT",
                "Practice",
                Some("GP"),
                Some("GT3"),
                1000.,
                Some("AMS2"),
                None,
                None,
                None,
                None,
            )
            .unwrap();
        let turn = |number, apex| TrackTurn {
            number,
            start: apex - 60.,
            apex,
            end: apex + 60.,
            segment_start: apex - 100.,
            ..Default::default()
        };
        db.save_coach_track_map(
            "AMS2",
            "Test Circuit",
            "GP",
            &TrackCornerMap {
                track_length: 1000.,
                turns: vec![turn(1, 270.), turn(2, 740.)],
                ..Default::default()
            },
        );
        for i in 0..201 {
            let distance = (i % 50) as f32 * 20.;
            db.save_telemetry(&TelemetryRecord {
                lap: i / 50,
                lap_distance: distance,
                lap_time: distance / 30.,
                speed: 30.,
                throttle: 0.7,
                gear: 3,
                ..Default::default()
            })
            .unwrap();
        }
        db.save_lap_time(1, 33.3, None, None, None, true).unwrap();
        db.end_session().unwrap();
        server.push(201, r#"{"session_id":65}"#);
        server.push(200, r#"{"count":201}"#);
        server.push(200, "{}");
        server.push(200, "{}");
        server.push(503, "{}");
        let uploaded = super::super::upload_at(
            directory.path(),
            &db,
            &api,
            42,
            &AtomicBool::new(false),
            &reports,
            |_| {},
        )
        .unwrap();
        assert_eq!(uploaded.frames, 201);
        let requests = server.take();
        let routes: Vec<_> = requests.iter().map(|r| r.target.as_str()).collect();
        assert_eq!(
            routes,
            [
                "/api/sessions",
                "/api/telemetry/batch",
                "/api/laptimes",
                "/api/sync/session/65/complete",
                "/api/session/65/corner-coach"
            ]
        );
        let attempted = requests.last().unwrap();
        let data: serde_json::Value = serde_json::from_str(&attempted.text()).unwrap();
        assert_eq!(data["turns"].as_array().unwrap().len(), 2);
        assert!(data["corners"].as_array().is_some_and(|v| !v.is_empty()));
        assert!(data["heat"]["tyre_hot"].is_number());
        assert_eq!(attempted.method, "POST");
        assert!(attempted.header("Authorization").is_some());

        let other = CornerReports::new(directory.path(), Some(777));
        other.send(&db, &api, local, 65, || false);
        reports.send(&db, &api, local, 66, || false);
        reports.send(&db, &api, local, 65, || true);
        assert!(reports.hold(true));
        reports.send(&db, &api, local, 65, || false);
        assert!(server.take().is_empty());
        reports.hold(false);
        reports.send(&db, &api, local, 65, || false);
        reports.send(&db, &api, local, 65, || false);
        let retries = server.take();
        assert_eq!(retries.len(), 1);
        assert_eq!(retries[0].target, attempted.target);
        assert_eq!(retries[0].text(), attempted.text());
    }
}
