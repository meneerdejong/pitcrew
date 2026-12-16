//! Port of `CloudSessionCache.cs`.
//!
//! Shared Windows/Linux policy: sync the small index and laps; cache samples only on explicit demand.
//!
//! The C# is asynchronous (`Task`, `CancellationToken`, `SemaphoreSlim`); this port blocks, asks `cancelled` where the
//! C# looks at its token, and takes what it needs of `PitCrewApiClient` as [`CloudSessionApi`]. The texts of the
//! exceptions are the keys of the localized texts (the localization is not ported yet).

use super::dotnet::{StoreError, StoreResult};
use super::local_telemetry_store::LocalTelemetryStore;
use serde_json::{json, Value as Json};
use std::sync::{Condvar, Mutex};
use std::time::Duration;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct CloudDownloadProgress {
    pub completed_sessions: i32,
    pub received_frames: i32,
}

/// What the cache needs of `PitCrewApiClient`. Each call gives the body of the answer, or `None` when the server
/// could not be asked (the C# `JsonElement?`), and `Err(StoreError::Cancelled)` when cancelled.
pub trait CloudSessionApi {
    fn is_logged_in(&self) -> bool;
    /// `PullSessionsAsync`.
    fn pull_sessions(&self, cancelled: &dyn Fn() -> bool) -> StoreResult<Option<Json>>;
    /// `PullLapTimesAsync`.
    fn pull_lap_times(&self, server_session_id: i32, cancelled: &dyn Fn() -> bool) -> StoreResult<Option<Json>>;
    /// `PullTelemetryAsync`.
    fn pull_telemetry(
        &self,
        server_session_id: i32,
        offset: i32,
        limit: i32,
        cancelled: &dyn Fn() -> bool,
        after_id: Option<i64>,
    ) -> StoreResult<Option<Json>>;
}

/// The `SemaphoreSlim` that limits how many sessions download at once.
pub struct DownloadGate {
    free: Mutex<usize>,
    released: Condvar,
}

impl DownloadGate {
    pub fn new(count: usize) -> Self {
        DownloadGate { free: Mutex::new(count), released: Condvar::new() }
    }

    /// `WaitAsync(token)`.
    fn wait(&self, cancelled: &dyn Fn() -> bool) -> StoreResult<()> {
        let mut free = self.free.lock().unwrap_or_else(|p| p.into_inner());
        loop {
            if cancelled() {
                return Err(StoreError::Cancelled);
            }
            if *free > 0 {
                *free -= 1;
                return Ok(());
            }
            free = self.released.wait_timeout(free, Duration::from_millis(50)).unwrap_or_else(|p| p.into_inner()).0;
        }
    }

    fn release(&self) {
        *self.free.lock().unwrap_or_else(|p| p.into_inner()) += 1;
        self.released.notify_one();
    }
}

fn download_failed() -> StoreError {
    StoreError::InvalidOperation("ui.sync.download_failed".to_string())
}

/// `TryGetProperty`: an exception on anything but an object.
fn try_get_property<'a>(element: &'a Json, name: &str) -> StoreResult<Option<&'a Json>> {
    match element {
        Json::Object(map) => Ok(map.get(name)),
        _ => Err(StoreError::InvalidOperation(format!(
            "The requested operation requires an element of type 'Object', but the target element has another type ('{name}')."
        ))),
    }
}

/// `body.TryGetProperty(name, out array) && array.ValueKind == Array`, else the download failed.
fn array_of<'a>(body: Option<&'a Json>, name: &str) -> StoreResult<&'a Json> {
    let body = body.ok_or_else(download_failed)?;
    match try_get_property(body, name)? {
        Some(array) if array.is_array() => Ok(array),
        _ => Err(download_failed()),
    }
}

pub struct CloudSessionCache<'a> {
    store: &'a LocalTelemetryStore,
    api: &'a dyn CloudSessionApi,
    store_gate: &'a Mutex<()>,
    downloads: &'a DownloadGate,
}

impl<'a> CloudSessionCache<'a> {
    pub fn new(
        store: &'a LocalTelemetryStore,
        api: &'a dyn CloudSessionApi,
        store_gate: &'a Mutex<()>,
        downloads: &'a DownloadGate,
    ) -> Self {
        CloudSessionCache { store, api, store_gate, downloads }
    }

    /// The C# `Read` and `Write`: the store under the caller's lock, not at all when cancelled.
    fn gated<T>(&self, cancelled: &dyn Fn() -> bool, work: impl FnOnce() -> StoreResult<T>) -> StoreResult<T> {
        let _gate = self.store_gate.lock().unwrap_or_else(|p| p.into_inner());
        if cancelled() {
            return Err(StoreError::Cancelled);
        }
        work()
    }

    pub fn refresh_index(
        &self,
        cancelled: &dyn Fn() -> bool,
        mut progress: Option<&mut dyn FnMut(i32)>,
    ) -> StoreResult<i32> {
        let check = || if cancelled() { Err(StoreError::Cancelled) } else { Ok(()) };
        let response = self.api.pull_sessions(cancelled)?;
        check()?;
        let sessions = array_of(response.as_ref(), "sessions")?;
        let mut count = 0;
        for session in sessions.as_array().into_iter().flatten() {
            let local_id = self.gated(cancelled, || self.store.refresh_cloud_session_metadata(session))?;
            if local_id <= 0 {
                continue; // Locally recorded/legacy data is never replaced by a cloud copy.
            }
            let server_id = super::local_telemetry_store::json_get_int32(
                try_get_property(session, "id")?
                    .ok_or_else(|| StoreError::Format("The given key was not present in the dictionary.".to_string()))?,
            )?;
            let laps = self.api.pull_lap_times(server_id, cancelled)?;
            check()?;
            let array = array_of(laps.as_ref(), "laps")?;
            self.gated(cancelled, || self.store.insert_pulled_lap_times(local_id, array, false, true))?;
            count += 1;
            if let Some(progress) = progress.as_mut() {
                progress(count);
            }
        }
        Ok(count)
    }

    pub fn ensure_session(
        &self,
        local_id: i32,
        progress: Option<&mut dyn FnMut(CloudDownloadProgress)>,
        cancelled: &dyn Fn() -> bool,
    ) -> StoreResult<()> {
        self.downloads.wait(cancelled)?;
        let done = self.ensure_session_inside(local_id, progress, cancelled);
        self.downloads.release();
        done
    }

    fn ensure_session_inside(
        &self,
        local_id: i32,
        mut progress: Option<&mut dyn FnMut(CloudDownloadProgress)>,
        cancelled: &dyn Fn() -> bool,
    ) -> StoreResult<()> {
        let check = || if cancelled() { Err(StoreError::Cancelled) } else { Ok(()) };
        let (server_id, managed, complete) = self.gated(cancelled, || self.store.get_cloud_download_state(local_id))?;
        if !managed || complete {
            return Ok(());
        }
        if !self.api.is_logged_in() {
            return Err(StoreError::InvalidOperation("ui.sync.login_first".to_string()));
        }
        // Reuse cursor-repair safety for old offset-only partial downloads, only when the session is opened.
        let metadata = json!({ "id": server_id });
        let cursor = self.gated(cancelled, || self.store.prepare_session_pull(&metadata))?;
        let mut cursor_after_id = cursor.3;
        let (mut offset, mut received) = (cursor.1, 0);
        let mut after_id: Option<i64> = cursor_after_id.or(if offset == 0 { Some(0) } else { None });
        loop {
            let response = self.api.pull_telemetry(server_id, offset, 1000, cancelled, after_id)?;
            check()?;
            let array = array_of(response.as_ref(), "telemetry")?;
            let body = response.as_ref().ok_or_else(download_failed)?;
            let count = array.as_array().map_or(0, Vec::len) as i32;
            after_id = match try_get_property(body, "next_after_id")? {
                Some(next @ Json::Number(_)) => Some(next.as_i64().ok_or_else(|| {
                    StoreError::Format("One of the identified items was in an invalid format.".to_string())
                })?),
                _ => None,
            };
            let more = match try_get_property(body, "has_more")? {
                None => false,
                Some(Json::Bool(has_more)) => *has_more,
                Some(_) => {
                    return Err(StoreError::InvalidOperation(
                        "The requested operation requires an element of type 'Boolean'.".to_string(),
                    ))
                }
            };
            if more && (count == 0 || matches!((after_id, cursor_after_id), (Some(next), Some(last)) if next <= last)) {
                return Err(download_failed());
            }
            self.gated(cancelled, || self.store.insert_pulled_telemetry(local_id, array, Some(offset), after_id))?;
            offset += count;
            received += count;
            if let Some(progress) = progress.as_mut() {
                progress(CloudDownloadProgress { completed_sessions: 0, received_frames: received });
            }
            cursor_after_id = after_id;
            if !more {
                break;
            }
        }
        let laps = self.api.pull_lap_times(server_id, cancelled)?;
        check()?;
        let lap_array = array_of(laps.as_ref(), "laps")?;
        self.gated(cancelled, || self.store.insert_pulled_lap_times(local_id, lap_array, true, false))?;
        if let Some(progress) = progress.as_mut() {
            progress(CloudDownloadProgress { completed_sessions: 1, received_frames: received });
        }
        Ok(())
    }

    /// Every session of the index, one after the other.
    pub fn download_all(
        &self,
        mut progress: Option<&mut dyn FnMut(CloudDownloadProgress)>,
        cancelled: &dyn Fn() -> bool,
    ) -> StoreResult<()> {
        let (mut completed, mut frames) = (0, 0);
        let ids: Vec<i32> =
            self.gated(cancelled, || Ok(self.store.get_all_sessions()?.iter().map(|s| s.id).collect()))?;
        for id in ids {
            let mut current_frames = 0;
            self.ensure_session(
                id,
                Some(&mut |p: CloudDownloadProgress| {
                    current_frames = p.received_frames;
                    if let Some(progress) = progress.as_mut() {
                        progress(CloudDownloadProgress {
                            completed_sessions: completed + p.completed_sessions,
                            received_frames: frames + current_frames,
                        });
                    }
                }),
                cancelled,
            )?;
            if current_frames > 0 {
                completed += 1;
            }
            frames += current_frames;
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::storage::dotnet::new_guid_n;
    use std::cell::RefCell;

    /// A server with one session of five frames, given out two at a time.
    struct FakeApi {
        logged_in: bool,
        calls: RefCell<Vec<String>>,
    }

    impl CloudSessionApi for FakeApi {
        fn is_logged_in(&self) -> bool {
            self.logged_in
        }
        fn pull_sessions(&self, _: &dyn Fn() -> bool) -> StoreResult<Option<Json>> {
            self.calls.borrow_mut().push("sessions".to_string());
            Ok(Some(json!({ "sessions": [{
                "id": 700, "track_name": "Cloudring", "car_name": "Cloud Car", "session_type": "Race",
                "started_at": "2020-03-01T10:00:00Z", "total_telemetry": 5
            }] })))
        }
        fn pull_lap_times(&self, id: i32, _: &dyn Fn() -> bool) -> StoreResult<Option<Json>> {
            self.calls.borrow_mut().push(format!("laps {id}"));
            Ok(Some(json!({ "laps": [
                { "lap_number": 1, "lap_time": 81.25, "valid": true, "timestamp": "2020-03-01T10:01:22Z" }
            ] })))
        }
        fn pull_telemetry(
            &self,
            id: i32,
            offset: i32,
            limit: i32,
            _: &dyn Fn() -> bool,
            after_id: Option<i64>,
        ) -> StoreResult<Option<Json>> {
            self.calls.borrow_mut().push(format!("telemetry {id} {offset} {limit} {after_id:?}"));
            let from = after_id.unwrap_or(0);
            let frames: Vec<Json> = (from + 1..=5)
                .take(2)
                .map(|n| json!({ "timestamp": format!("2020-03-01T10:00:0{n}Z"), "lap": 0, "lap_distance": n as f64 * 10.0 }))
                .collect();
            let last = from + frames.len() as i64;
            Ok(Some(json!({ "telemetry": frames, "next_after_id": last, "has_more": last < 5 })))
        }
    }

    #[test]
    fn the_index_comes_first_and_the_frames_when_a_session_is_opened() {
        let folder = std::env::temp_dir().join(format!("pitcrew-rust-cloud-{}", new_guid_n()));
        std::fs::create_dir_all(&folder).unwrap();
        let store = LocalTelemetryStore::new();
        assert!(store.initialize(Some(&folder.to_string_lossy())));
        let api = FakeApi { logged_in: true, calls: RefCell::new(Vec::new()) };
        let (gate, downloads) = (Mutex::new(()), DownloadGate::new(1));
        let cache = CloudSessionCache::new(&store, &api, &gate, &downloads);
        let never = || false;

        let mut seen = Vec::new();
        assert_eq!(cache.refresh_index(&never, Some(&mut |n| seen.push(n))).unwrap(), 1);
        assert_eq!(seen, vec![1]);
        let local = store.get_local_session_id_by_server_id(700).unwrap();
        assert!(local > 0);
        assert_eq!(store.get_lap_times_for_session(local).unwrap().len(), 1);
        assert_eq!(store.get_cloud_download_state(local).unwrap(), (700, true, false));
        // A second look at the index does not double the laps
        assert_eq!(cache.refresh_index(&never, None).unwrap(), 1);
        assert_eq!(store.get_lap_times_for_session(local).unwrap().len(), 1);

        api.calls.borrow_mut().clear();
        let mut progress = Vec::new();
        cache.download_all(Some(&mut |p: CloudDownloadProgress| progress.push((p.completed_sessions, p.received_frames))), &never).unwrap();
        assert_eq!(progress, vec![(0, 2), (0, 4), (0, 5), (1, 5)]);
        assert_eq!(
            *api.calls.borrow(),
            vec![
                "telemetry 700 0 1000 Some(0)",
                "telemetry 700 2 1000 Some(2)",
                "telemetry 700 4 1000 Some(4)",
                "laps 700"
            ]
        );
        assert_eq!(store.get_cloud_download_state(local).unwrap(), (700, true, true));
        assert_eq!(store.get_pull_offset(local).unwrap(), 5);
        // Complete: opening it again asks the server nothing
        api.calls.borrow_mut().clear();
        cache.ensure_session(local, None, &never).unwrap();
        assert!(api.calls.borrow().is_empty());

        // Cancelled before it starts, and the gate is free again afterwards
        assert!(matches!(cache.refresh_index(&|| true, None), Err(StoreError::Cancelled)));
        assert!(matches!(cache.ensure_session(local, None, &|| true), Err(StoreError::Cancelled)));
        cache.ensure_session(local, None, &never).unwrap();
        store.dispose();
        let _ = std::fs::remove_dir_all(&folder);
    }

    #[test]
    fn a_download_needs_a_login_and_an_answer() {
        let folder = std::env::temp_dir().join(format!("pitcrew-rust-cloud-{}", new_guid_n()));
        std::fs::create_dir_all(&folder).unwrap();
        let store = LocalTelemetryStore::new();
        assert!(store.initialize(Some(&folder.to_string_lossy())));
        let api = FakeApi { logged_in: true, calls: RefCell::new(Vec::new()) };
        let (gate, downloads) = (Mutex::new(()), DownloadGate::new(1));
        CloudSessionCache::new(&store, &api, &gate, &downloads).refresh_index(&|| false, None).unwrap();
        let local = store.get_local_session_id_by_server_id(700).unwrap();

        let logged_out = FakeApi { logged_in: false, calls: RefCell::new(Vec::new()) };
        let cache = CloudSessionCache::new(&store, &logged_out, &gate, &downloads);
        match cache.ensure_session(local, None, &|| false) {
            Err(StoreError::InvalidOperation(key)) => assert_eq!(key, "ui.sync.login_first"),
            other => panic!("{other:?}"),
        }
        assert!(matches!(array_of(None, "laps"), Err(StoreError::InvalidOperation(_))));
        assert!(matches!(array_of(Some(&json!({ "laps": 3 })), "laps"), Err(StoreError::InvalidOperation(_))));
        assert!(matches!(array_of(Some(&json!([1])), "laps"), Err(StoreError::InvalidOperation(_))));
        store.dispose();
        let _ = std::fs::remove_dir_all(&folder);
    }
}