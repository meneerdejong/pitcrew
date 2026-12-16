//! Specialized race results have their own external reference. Only an acknowledged
//! server reply can clear the row from the original profile's upload queue.
use pitcrew_services::{
    api::PitCrewApiClient,
    phrases::L,
    storage::{LocalTelemetryStore, StoreResult},
};
use serde_json::Value;

pub(super) fn upload(
    store: &LocalTelemetryStore,
    api: &PitCrewApiClient,
    check: impl Fn() -> Result<(), String>,
) -> Result<usize, String> {
    let mut count = 0;
    let mut failed = false;
    let mut send = |path: &str,
                    id: &str,
                    payload: Value,
                    mark: fn(&LocalTelemetryStore, &str) -> StoreResult<()>|
     -> Result<(), String> {
        check()?;
        let (ok, result) = api.post_json_payload(path, &payload);
        check()?;
        if ok && result.as_ref().and_then(|r| r["success"].as_bool()) == Some(true) {
            mark(store, id).map_err(|e| e.to_string())?;
            count += 1;
        } else {
            failed = true;
        }
        Ok(())
    };
    for run in store.get_unsynced_drift_runs().map_err(|e| e.to_string())? {
        send(
            "/api/drift/runs",
            &run.external_ref,
            run.to_upload_payload(),
            LocalTelemetryStore::mark_drift_run_synced,
        )?;
    }
    for run in store
        .get_unsynced_destruction_runs()
        .map_err(|e| e.to_string())?
    {
        send(
            "/api/destruction/runs",
            &run.external_ref,
            run.to_upload_payload(),
            LocalTelemetryStore::mark_destruction_run_synced,
        )?;
    }
    for stage in store
        .get_unsynced_rally_stages()
        .map_err(|e| e.to_string())?
    {
        send(
            "/api/rally/stages",
            &stage.external_ref,
            stage.to_upload_payload(),
            LocalTelemetryStore::mark_rally_stage_synced,
        )?;
    }
    if failed {
        Err(L::get("ui.sync.runs_pending"))
    } else {
        Ok(count)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use pitcrew_services::storage::{
        drift::DriftRunRecord,
        modes::{DestructionRunRecord, RallyStageRecord},
    };
    #[test]
    fn retries_only_unacknowledged_runs_with_the_same_external_reference() {
        let server = super::super::test_server::TestServer::start();
        let root = tempfile::tempdir().unwrap();
        let api = super::super::tests::signed_in(&server);
        let store = crate::account::store_for(root.path(), &api).unwrap();
        store
            .save_drift_run(&DriftRunRecord {
                external_ref: "drift-fixture".into(),
                ..Default::default()
            })
            .unwrap();
        store
            .save_destruction_run(&DestructionRunRecord {
                external_ref: "destruction-fixture".into(),
                ..Default::default()
            })
            .unwrap();
        store
            .save_rally_stage(&RallyStageRecord {
                external_ref: "rally-fixture".into(),
                ..Default::default()
            })
            .unwrap();
        server.push(200, r#"{"success":true}"#);
        server.push(503, "{}");
        server.push(200, r#"{"success":true}"#);
        assert!(upload(&store, &api, || Ok(())).is_err());
        assert!(store.get_unsynced_drift_runs().unwrap().is_empty());
        assert!(store.get_unsynced_rally_stages().unwrap().is_empty());
        let again = store.get_unsynced_destruction_runs().unwrap();
        assert_eq!(again.len(), 1);
        let reference = again[0].external_ref.clone();
        let first = server.take();
        assert_eq!(first.len(), 3);
        assert!(upload(&store, &api, || Err("cancelled".into())).is_err());
        assert!(server.take().is_empty());
        server.push(200, r#"{"success":true}"#);
        assert_eq!(upload(&store, &api, || Ok(())).unwrap(), 1);
        let sent = server.take();
        assert_eq!(sent.len(), 1);
        assert!(String::from_utf8_lossy(&sent[0].body).contains(&reference));
        assert!(store.get_unsynced_destruction_runs().unwrap().is_empty());
    }
}
