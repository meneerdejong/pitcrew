//! Upload completed sessions from one signed-in profile. The desktop holds the
//! original API client and store until a job finishes; cancellation never changes
//! their identity. Persistent batch keys make acknowledgement loss retryable.

mod special;
pub(crate) mod corners;

use pitcrew_services::api::{CornerUpload, PitCrewApiClient};
use pitcrew_services::logging::LogRedactor;
use pitcrew_services::phrases::L;
use pitcrew_services::storage::{LocalTelemetryStore, StoreError};
use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct UploadProgress {
    pub sessions: usize,
    pub frames: usize,
    pub laps: usize,
    pub corner_passes: usize,
    pub special_runs: usize,
    pub current_waits: bool,
}

pub(crate) fn check_profile_store(
    root: &Path,
    store: &LocalTelemetryStore,
    api: &PitCrewApiClient,
    user_id: i32,
) -> Result<(), String> {
    let expected = crate::account::profile_dir(root, api)?.join("telemetry.db");
    if user_id > 0
        && api.is_logged_in()
        && api.user_id() == Some(user_id)
        && store.is_initialized()
        && PathBuf::from(store.get_database_path()) == expected
    {
        Ok(())
    } else {
        Err(L::get("ui.sync.login_first"))
    }
}

pub(crate) fn reset_at(root:&Path,store:&LocalTelemetryStore,api:&PitCrewApiClient,user_id:i32)->Result<bool,String>{
    check_profile_store(root,store,api,user_id)?;
    store.reset_sync_status_when_idle().map_err(|e|e.to_string())
}

pub(crate) fn upload_at(
    root: &Path,
    store: &LocalTelemetryStore,
    api: &PitCrewApiClient,
    user_id: i32,
    cancel: &AtomicBool,
    reports: &corners::CornerReports,
    mut publish: impl FnMut(&UploadProgress),
) -> Result<UploadProgress, String> {
    let account = || {
        if user_id > 0 && api.is_logged_in() && api.user_id() == Some(user_id) {
            Ok(())
        } else {
            Err(L::get("ui.sync.login_first"))
        }
    };
    let check = || {
        if cancel.load(Ordering::Acquire) {
            Err(L::get("ui.sync.cancelled"))
        } else {
            account()
        }
    };
    check()?;
    check_profile_store(root, store, api, user_id)?;
    let db = |error: StoreError| LogRedactor::redact_secrets(Some(&error.message()));
    let failure = |id: i32| L::get_args("ui.sync.batch_failed", &[id.into()]);
    let cancelled = |_| L::get("ui.sync.cancelled");
    let mut progress = UploadProgress {
        current_waits: store.current_session_id() > 0,
        ..Default::default()
    };
    publish(&progress);
    let candidates = store.closed_uploads().map_err(db)?;
    let new: HashMap<_, _> = store
        .get_unsynced_sessions()
        .map_err(db)?
        .into_iter()
        .map(|s| (s.local_id, s))
        .collect();
    let mut first_error = None;
    let mut transferred = HashSet::new();
    'session: for (id, mut server_id, already_synced) in candidates {
        check()?;
        if server_id == 0 {
            let Some(session) = new.get(&id) else {
                continue;
            };
            let result = api
                .sync_session(session, &[], &[], Some(cancel))
                .map_err(cancelled)?;
            check()?;
            if result.error.as_deref() == Some(PitCrewApiClient::SESSION_DELETED) {
                store.forget_server_copy(id).map_err(db)?;
                continue;
            }
            if !result.success || result.server_session_id <= 0 {
                first_error.get_or_insert_with(|| {
                    result
                        .error
                        .map(|e| LogRedactor::redact_secrets(Some(&e)))
                        .unwrap_or_else(|| L::get("ui.api.create_session_failed"))
                });
                continue;
            }
            server_id = result.server_session_id;
            store.store_server_session_id(id, server_id).map_err(db)?;
        }
        loop {
            check()?;
            let batch = store
                .try_get_telemetry_upload_batch(
                    id,
                    server_id,
                    PitCrewApiClient::TELEMETRY_BATCH_SIZE as i32,
                    |server, rows| {
                        api.prepare_telemetry_batch(server, &rows)
                            .map_err(StoreError::Format)
                    },
                )
                .map_err(db)?;
            let Some(batch) = batch else {
                break;
            };
            if batch.row_ids.is_empty() || batch.server_id != server_id {
                return Err(failure(id));
            }
            check()?;
            let accepted = api
                .send_prepared_telemetry_batch(&batch, Some(cancel))
                .map_err(cancelled)?;
            account()?;
            if !accepted {
                if api.was_deleted_on_server(server_id) {
                    store.forget_server_copy(id).map_err(db)?;
                } else {
                    first_error.get_or_insert_with(|| failure(id));
                }
                continue 'session;
            }
            store
                .complete_telemetry_upload_batch(id, &batch)
                .map_err(db)?;
            progress.frames += batch.row_ids.len();
            publish(&progress);
        }
        check()?;
        if !already_synced {
            store.mark_session_synced(id, server_id).map_err(db)?;
            progress.sessions += 1;
            publish(&progress);
        }

        for lap in store.get_unsynced_lap_times(id).map_err(db)? {
            check()?;
            let accepted = api.send_lap_time(server_id, &lap);
            account()?;
            // A response already received still belongs to this store when the
            // user cancels. Persist it before examining the user-cancel flag.
            if accepted {
                store.mark_lap_times_synced(&[lap.local_id]).map_err(db)?;
                progress.laps += 1;
                publish(&progress);
            } else if api.was_deleted_on_server(server_id) {
                store.forget_server_copy(id).map_err(db)?;
                continue 'session;
            } else {
                first_error
                    .get_or_insert_with(|| L::get_args("ui.sync.resume_failed", &[id.into()]));
                continue 'session;
            }
        }
        loop {
            check()?;
            let passes = store.get_unsynced_corner_passes(id, 100).map_err(db)?;
            if passes.is_empty() {
                break;
            }
            let (ids, data): (Vec<_>, Vec<_>) = passes.into_iter().unzip();
            let response = api.send_corner_passes(server_id, &data);
            account()?;
            match response {
                CornerUpload::Failed => {
                    first_error.get_or_insert_with(|| failure(id));
                    continue 'session;
                }
                CornerUpload::Refused => {
                    store.mark_all_corner_passes_synced(id).map_err(db)?;
                    break;
                }
                CornerUpload::Sent => {
                    store.mark_corner_passes_synced(&ids).map_err(db)?;
                    progress.corner_passes += ids.len();
                    publish(&progress);
                }
            }
        }
        transferred.insert((id, server_id));
    }

    for (id, server_id) in store.get_ready_upload_completions().map_err(db)? {
        check()?;
        if !transferred.contains(&(id, server_id)) {
            continue;
        }
        let accepted = api
            .complete_session_upload(server_id, Some(cancel))
            .map_err(cancelled)?;
        account()?;
        if accepted {
            store
                .mark_upload_completion_sent(id, server_id)
                .map_err(db)?;
            reports.send(store, api, id, server_id, || cancel.load(Ordering::Acquire));
        } else {
            first_error.get_or_insert_with(|| L::get_args("ui.sync.resume_failed", &[id.into()]));
        }
    }
    check()?;
    match special::upload(store,api,check){
        Ok(n)=>{progress.special_runs=n;publish(&progress);}
        Err(error)=>{first_error.get_or_insert(error);}
    }
    first_error.map_or(Ok(progress), Err)
}

// The API parity suite's scripted loopback HTTP server, shared with the desktop integration tests.
#[cfg(test)]
#[allow(dead_code)]
#[path = "../../pitcrew-services/src/api/test_server.rs"]
pub(crate) mod test_server;

#[cfg(test)]
mod tests {
    use super::*;
    use pitcrew_services::storage::telemetry_models::TelemetryRecord;
    use test_server::TestServer;

    pub(super) fn signed_in(server: &TestServer) -> PitCrewApiClient {
        let api = PitCrewApiClient::new();
        api.set_base_url(&server.url());
        server.push(
            200,
            r#"{"user_id":42,"username":"driver","token":"test-only"}"#,
        );
        assert!(api.login("driver", "test", None).success);
        server.take();
        api
    }
    fn store(root: &Path, api: &PitCrewApiClient) -> std::sync::Arc<LocalTelemetryStore> {
        crate::account::store_for(root, api).unwrap()
    }
    fn record(store: &LocalTelemetryStore) -> i32 {
        let id = store
            .start_session(
                "Spa",
                "GT",
                "Practice",
                None,
                None,
                7000.0,
                Some("AMS2"),
                None,
                None,
                None,
                None,
            )
            .unwrap();
        assert!(store.save_telemetry(&TelemetryRecord::default()).unwrap() > 0);
        store
            .save_lap_time(1, 111.25, None, None, None, true)
            .unwrap();
        id
    }

    #[test]
    fn resetting_sync_rechecks_the_current_account_and_never_resets_a_live_recording() {
        let temp=tempfile::tempdir().unwrap();
        let server=TestServer::start();
        let api=signed_in(&server);
        let db=store(temp.path(),&api);
        let id=record(&db);
        db.mark_session_synced(id,123).unwrap();
        assert!(!reset_at(temp.path(),&db,&api,42).unwrap());
        db.end_session().unwrap();
        assert!(reset_at(temp.path(),&db,&api,99).is_err());
        assert_eq!(db.get_all_server_session_ids().unwrap().into_iter().collect::<Vec<_>>(),[123]);
        assert!(reset_at(temp.path(),&db,&api,42).unwrap());
        assert!(db.get_all_server_session_ids().unwrap().is_empty());
        assert_eq!(db.get_unsynced_sessions().unwrap()[0].local_id,id);
    }

    #[test]
    fn pending_batch_retries_the_identical_payload_before_laps_and_completion() {
        let temp = tempfile::tempdir().unwrap();
        let server = TestServer::start();
        let api = signed_in(&server);
        let db = store(temp.path(), &api);
        let id = record(&db);
        db.end_session().unwrap();
        let cancel = AtomicBool::new(false);
        let reports = corners::CornerReports::new(temp.path(), Some(42));
        server.push(201, r#"{"session_id":97}"#);
        server.push(200, r#"{"count":0}"#);
        assert!(upload_at(temp.path(), &db, &api, 42, &cancel, &reports, |_| {}).is_err());
        let first = server.take();
        assert_eq!(
            first.iter().map(|r| r.target.as_str()).collect::<Vec<_>>(),
            ["/api/sessions", "/api/telemetry/batch"]
        );
        assert_eq!(db.get_server_session_id(id).unwrap(), 97);
        assert!(db.has_pending_telemetry_batches().unwrap());
        drop(db);
        let db = store(temp.path(), &api);
        server.push(200, r#"{"count":1}"#);
        let counts = upload_at(temp.path(), &db, &api, 42, &cancel, &reports, |_| {}).unwrap();
        assert_eq!((counts.sessions, counts.frames, counts.laps), (1, 1, 1));
        let retries = server.take();
        assert_eq!(
            retries
                .iter()
                .map(|r| r.target.as_str())
                .collect::<Vec<_>>(),
            [
                "/api/telemetry/batch",
                "/api/laptimes",
                "/api/sync/session/97/complete"
            ]
        );
        assert_eq!(first[1].text(), retries[0].text());
        assert_eq!(db.get_sync_stats().unwrap().unsynced_telemetry, 0);
        assert!(!db.has_pending_telemetry_batches().unwrap());
        assert_eq!(
            upload_at(temp.path(), &db, &api, 42, &cancel, &reports, |_| {}).unwrap(),
            UploadProgress::default()
        );
        assert!(server.take().is_empty());
    }

    #[test]
    fn skips_live_anonymous_and_other_profiles_and_resumes_after_the_last_frame() {
        let temp = tempfile::tempdir().unwrap();
        let server = TestServer::start();
        let api = signed_in(&server);
        let anonymous = store(temp.path(), &PitCrewApiClient::new());
        record(&anonymous);
        anonymous.end_session().unwrap();
        let db = store(temp.path(), &api);
        record(&db);
        let cancel = AtomicBool::new(false);
        let reports = corners::CornerReports::new(temp.path(), Some(42));
        assert!(upload_at(temp.path(), &anonymous, &api, 42, &cancel, &reports, |_| {}).is_err());
        assert!(upload_at(temp.path(), &db, &api, 43, &cancel, &reports, |_| {}).is_err());
        assert!(
            upload_at(temp.path(), &db, &api, 42, &cancel, &reports, |_| {})
                .unwrap()
                .current_waits
        );
        assert!(server.take().is_empty());

        db.end_session().unwrap();
        server.push(201, r#"{"session_id":35}"#);
        server.push(200, r#"{"count":1}"#);
        assert!(upload_at(temp.path(), &db, &api, 42, &cancel, &reports, |p| {
            if p.frames == 1 {
                cancel.store(true, Ordering::Release);
            }
        })
        .is_err());
        assert_eq!(server.take().len(), 2);
        cancel.store(false, Ordering::Release);
        let result = upload_at(temp.path(), &db, &api, 42, &cancel, &reports, |_| {}).unwrap();
        assert_eq!((result.sessions, result.frames, result.laps), (1, 0, 1));
        assert_eq!(
            server
                .take()
                .iter()
                .map(|r| r.target.as_str())
                .collect::<Vec<_>>(),
            ["/api/laptimes", "/api/sync/session/35/complete"]
        );
    }

    #[test]
    fn a_session_deleted_online_stays_only_in_the_profile() {
        let temp = tempfile::tempdir().unwrap();
        let server = TestServer::start();
        let api = signed_in(&server);
        let db = store(temp.path(), &api);
        record(&db);
        db.end_session().unwrap();
        server.push(410, r#"{"error":"deleted"}"#);
        let cancel = AtomicBool::new(false);
        let reports = corners::CornerReports::new(temp.path(), Some(42));
        assert_eq!(
            upload_at(temp.path(), &db, &api, 42, &cancel, &reports, |_| {})
                .unwrap()
                .sessions,
            0
        );
        assert_eq!(server.take().len(), 1);
        assert_eq!(db.get_all_sessions().unwrap().len(), 1);
        upload_at(temp.path(), &db, &api, 42, &cancel, &reports, |_| {}).unwrap();
        assert!(server.take().is_empty());
    }
}
