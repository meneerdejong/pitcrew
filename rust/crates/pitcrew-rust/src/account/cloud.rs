//! One cancellable job per profile. Regular sync uploads finished drives, requests analysis
//! and refreshes the cloud index. Opening a session fetches its own telemetry on demand.
use crate::profile_sync::{self, corners::CornerReports, UploadProgress};
use eframe::egui;
use pitcrew_services::api::PitCrewApiClient;
use pitcrew_services::logging::LogRedactor;
use pitcrew_services::phrases::L;
use pitcrew_services::storage::cloud_session_cache::{
    CloudDownloadProgress, CloudSessionCache, DownloadGate,
};
use pitcrew_services::storage::sync_safety::CloudSessionSummary;
use pitcrew_services::storage::{LocalTelemetryStore, StoreError};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread;

enum Action {
    Synchronize(Arc<CornerReports>),
    Offline,
    Index,
    /// Account screen, local id from the index.
    Download(i32),
    /// Coach dashboard, server id from this driver's selection.
    Open(i32),
}

#[derive(Clone, Copy)]
enum Progress {
    Upload(usize, usize),
    Index(i32),
    Download(CloudDownloadProgress),
}

impl Progress {
    fn message(self, finished: bool) -> String {
        match self {
            Self::Upload(sessions, frames) => {
                L::get_args("ui.sync.upload_progress", &[sessions.into(), frames.into()])
            }
            Self::Index(n) => {
                let key = if finished {
                    "ui.sync.index_ready"
                } else {
                    "ui.sync.index_progress"
                };
                L::get_args(key, &[n.into()])
            }
            Self::Download(p) => {
                let key = if finished {
                    "ui.sync.cache_complete"
                } else {
                    "ui.sync.cache_progress"
                };
                L::get_args(
                    key,
                    &[p.completed_sessions.into(), p.received_frames.into()],
                )
            }
        }
    }
}

fn run(
    root: &Path,
    store: &LocalTelemetryStore,
    api: &PitCrewApiClient,
    owner: i32,
    cancel: &AtomicBool,
    action: Action,
    mut publish: impl FnMut(Progress),
) -> Result<String, String> {
    profile_sync::check_profile_store(root, store, api, owner)?;
    let cancelled =
        || cancel.load(Ordering::Acquire) || !api.is_logged_in() || api.user_id() != Some(owner);
    if cancelled() {
        return Err(L::get("ui.sync.cancelled"));
    }
    // This profile has a single desktop sync worker. The store itself serializes access with the live recorder.
    let gate = Mutex::new(());
    let downloads = DownloadGate::new(1);
    let cache = CloudSessionCache::new(store, api, &gate, &downloads);
    let error = |error: StoreError| match error {
        StoreError::Cancelled => L::get("ui.sync.cancelled"),
        StoreError::InvalidOperation(key) if key.starts_with("ui.") => L::get(&key),
        _ => L::get_args(
            "ui.sync.pull_error",
            &[LogRedactor::redact_secrets(Some(&error.message())).into()],
        ),
    };
    let check = || {
        if cancelled() {
            Err(L::get("ui.sync.cancelled"))
        } else {
            Ok(())
        }
    };
    // A second PC may know the driver's track/car combos before the local index.
    // Only the account's own index can map that remote number to a local session.
    let action = if let Action::Open(server) = action {
        if server <= 0 {
            return Err(L::get("ui.sync.download_failed"));
        }
        let local = if let Some(id) = store.local_session_id_for_server(server) {
            id
        } else {
            publish(Progress::Index(0));
            cache
                .refresh_index(&cancelled, Some(&mut |n| publish(Progress::Index(n))))
                .map_err(error)?;
            check()?;
            store
                .local_session_id_for_server(server)
                .ok_or_else(|| L::get("ui.sync.download_failed"))?
        };
        Action::Download(local)
    } else {
        action
    };
    let mut messages = Vec::new();
    let mut waits = false;
    let mut upload_failed = false;
    if let Action::Synchronize(reports) = &action {
        let uploaded = profile_sync::upload_at(root, store, api, owner, cancel, reports, |p| {
            waits = p.current_waits;
            publish(Progress::Upload(p.sessions, p.frames));
        });
        check()?;
        match uploaded {
            Ok(p) => upload_summary(&p, &mut messages),
            Err(message) => {
                upload_failed = true;
                messages.push(message);
            }
        }
        // Match the desktop clients: a previously deferred analysis can now have all its laps.
        let analysis = api.run_analysis_all();
        check()?;
        if let Some(done) = analysis.filter(|r| r.analyzed > 0) {
            messages.push(L::get_args(
                "ui.sync.sessions_analyzed",
                &[done.analyzed.into()],
            ));
        }
    }

    if !matches!(action, Action::Download(_)) {
        publish(Progress::Index(0));
        check()?;
        let index = cache.refresh_index(&cancelled, Some(&mut |n| publish(Progress::Index(n))));
        check()?;
        match index {
            Err(e) => {
                messages.push(error(e));
                return Err(messages.join("\n"));
            }
            Ok(count) if !matches!(action, Action::Offline) => {
                if count > 0 || matches!(action, Action::Index) {
                    messages.push(Progress::Index(count).message(true));
                }
                if waits {
                    messages.push(L::get("ui.sync.current_waits"));
                }
                if messages.is_empty() {
                    messages.push(L::get("ui.sync.up_to_date"));
                }
                let summary = messages.join("\n");
                return if upload_failed {
                    Err(summary)
                } else {
                    Ok(summary)
                };
            }
            Ok(_) => {}
        }
    }

    let mut downloaded = Progress::Download(CloudDownloadProgress {
        completed_sessions: 0,
        received_frames: 0,
    });
    publish(downloaded);
    check()?;
    let mut progress = |p| {
        downloaded = Progress::Download(p);
        publish(downloaded);
    };
    if let Action::Download(id) = action {
        cache
            .ensure_session(id, Some(&mut progress), &cancelled)
            .map_err(error)?;
        check()?;
        Ok(downloaded.message(true))
    } else {
        cache
            .download_all(Some(&mut progress), &cancelled)
            .map_err(error)?;
        check()?;
        Ok(L::get("ui.sync.offline_ready"))
    }
}

fn upload_summary(p: &UploadProgress, messages: &mut Vec<String>) {
    if p.sessions > 0 || p.frames > 0 || p.laps > 0 {
        messages.push(L::get_args(
            "ui.sync.upload_done",
            &[p.sessions.into(), p.frames.into(), p.laps.into()],
        ));
    }
}

struct Job {
    dashboard: Option<i32>,
    cancel: Arc<AtomicBool>,
    progress: Arc<Mutex<Progress>>,
    owner: i32,
    worker: thread::JoinHandle<Result<String, String>>,
}

#[derive(Default)]
pub(super) struct CloudPage {
    root: PathBuf,
    /// A failed or cancelled transfer resumes only if the driver asks.
    retry: Option<(i32, String)>,
    owner: Option<i32>,
    rows: Option<Vec<CloudSessionSummary>>,
    selected: Option<i32>,
    job: Option<Job>,
    status: Option<Result<String, String>>,
    changed: bool,
}

impl CloudPage {
    pub(super) fn new(root: &Path) -> Self {
        let mut page = Self::default();
        page.root = root.to_path_buf();
        page
    }

    pub fn busy(&self) -> bool {
        self.job.is_some()
    }

    pub fn take_changes(&mut self) -> bool {
        std::mem::take(&mut self.changed)
    }

    pub fn poll(&mut self, api: &PitCrewApiClient, switching: bool) {
        let owner = api.user_id().filter(|_| api.is_logged_in() && !switching);
        if self.owner != owner {
            if let Some(job) = &self.job {
                job.cancel.store(true, Ordering::Release);
            }
            self.owner = owner;
            self.retry = None;
            self.selected = None;
            self.rows = None;
            self.status = None;
            self.changed = false;
        }
        if self
            .job
            .as_ref()
            .is_some_and(|job| job.worker.is_finished())
        {
            let job = self.job.take().unwrap();
            let result = job.worker.join();
            if owner == Some(job.owner) && !switching {
                let result = result.unwrap_or_else(|_| Err(L::get("ui.sync.download_failed")));
                if let Some(id) = job.dashboard {
                    self.retry = result.as_ref().err().map(|message| (id, message.clone()));
                }
                self.status = Some(result);
                // A failed or cancelled transfer may have committed successful pages or complete summaries.
                self.rows = None;
                self.changed = true;
            }
        }
    }

    pub(super) fn synchronize(
        &mut self,
        store: &Arc<LocalTelemetryStore>,
        api: &Arc<PitCrewApiClient>,
        reports: &Arc<CornerReports>,
    ) {
        self.start(
            store.clone(),
            api.clone(),
            Action::Synchronize(reports.clone()),
        );
    }

    fn start(
        &mut self,
        store: Arc<LocalTelemetryStore>,
        api: Arc<PitCrewApiClient>,
        action: Action,
    ) {
        let Some(owner) = self.owner else { return };
        if self.busy() || api.user_id() != Some(owner) || !api.is_logged_in() {
            return;
        }
        let dashboard = if let Action::Open(server) = action {
            Some(server)
        } else {
            None
        };
        let cancel = Arc::new(AtomicBool::new(false));
        let progress = Arc::new(Mutex::new(match action {
            Action::Synchronize(_) => Progress::Upload(0, 0),
            Action::Index | Action::Offline => Progress::Index(0),
            Action::Download(_) | Action::Open(_) => Progress::Download(CloudDownloadProgress {
                completed_sessions: 0,
                received_frames: 0,
            }),
        }));
        let flag = cancel.clone();
        let latest = progress.clone();
        let root = self.root.clone();
        let worker = thread::spawn(move || {
            run(&root, &store, &api, owner, &flag, action, |p| {
                *latest
                    .lock()
                    .unwrap_or_else(std::sync::PoisonError::into_inner) = p;
            })
        });
        self.job = Some(Job {
            dashboard,
            owner,
            cancel,
            progress,
            worker,
        });
        self.status = None;
    }

    pub(super) fn dashboard(
        &mut self,
        ui: &mut egui::Ui,
        store: &Arc<LocalTelemetryStore>,
        api: &Arc<PitCrewApiClient>,
        server: i32,
        allowed: bool,
    ) {
        if let Some(job) = &self.job {
            let mine = job.dashboard == Some(server);
            ui.label(L::get(if mine {
                "ui.sync.open_session"
            } else {
                "ui.sync.already_running"
            }));
            job.progress_ui(ui, mine);
            return;
        }
        if let Some((_, message)) = self.retry.as_ref().filter(|(id, _)| *id == server) {
            super::look::colored(ui, message, 10., super::look::CORAL);
            if !ui
                .add_enabled(
                    allowed,
                    egui::Button::new(L::get("ui.sync.download_telemetry")),
                )
                .clicked()
            {
                return;
            }
        }
        if allowed && self.owner.is_some() {
            self.start(store.clone(), api.clone(), Action::Open(server));
        }
        ui.label(L::get("ui.sync.open_session"));
        if let Some(job) = &self.job {
            job.progress_ui(ui, true);
        }
    }

    pub fn ui(
        &mut self,
        ui: &mut egui::Ui,
        store: &Arc<LocalTelemetryStore>,
        api: &Arc<PitCrewApiClient>,
    ) {
        super::look::sub(ui, 0., L::get("ui.sync.cloud_sessions"));
        if let Some(job) = &self.job {
            job.progress_ui(ui, true);
            return;
        }
        if self.rows.is_none() {
            match store.pending_cloud_sessions() {
                Ok(list) => {
                    self.selected = self
                        .selected
                        .filter(|id| list.iter().any(|s| s.local_id == *id))
                        .or_else(|| list.first().map(|s| s.local_id));
                    self.rows = Some(list);
                }
                Err(error) => {
                    self.status = Some(Err(LogRedactor::redact_secrets(Some(&error.message()))));
                    self.rows = Some(vec![]);
                }
            }
        }
        ui.scope(|ui| {
            if small(ui, L::get("ui.sync.refresh_list")).clicked() {
                self.start(store.clone(), api.clone(), Action::Index);
                return;
            }
            if small(ui, L::get("ui.sync.download_all")).clicked() {
                self.start(store.clone(), api.clone(), Action::Offline);
                return;
            }
            if let Some(rows) = &self.rows {
                if !rows.is_empty() {
                    ui.horizontal_wrapped(|ui| {
                        let label = |row: &CloudSessionSummary| {
                            format!(
                                "{} · {} · {} · {}",
                                row.started_at, row.game, row.track, row.car
                            )
                        };
                        egui::ComboBox::from_id_salt("cloud-session")
                            .width(ui.available_width().min(480.0))
                            .selected_text(
                                rows.iter()
                                    .find(|r| Some(r.local_id) == self.selected)
                                    .map(label)
                                    .unwrap_or_default(),
                            )
                            .show_ui(ui, |ui| {
                                for row in rows {
                                    ui.selectable_value(
                                        &mut self.selected,
                                        Some(row.local_id),
                                        label(row),
                                    );
                                }
                            });
                    });
                    if small(ui, L::get("ui.sync.download_telemetry")).clicked() {
                        if let Some(id) = self.selected {
                            self.start(store.clone(), api.clone(), Action::Download(id));
                        }
                    }
                }
            }
        });
        if let Some(status) = &self.status {
            let (message, color) = match status {
                Ok(value) => (value, super::look::TEAL),
                Err(message) => (message, super::look::CORAL),
            };
            super::look::colored(ui, message, 10., color);
        }
    }
}

impl Job {
    fn progress_ui(&self, ui: &mut egui::Ui, cancellable: bool) {
        ui.ctx()
            .request_repaint_after(std::time::Duration::from_millis(100));
        ui.horizontal_wrapped(|ui| {
            ui.spinner();
            ui.label(
                self.progress
                    .lock()
                    .unwrap_or_else(std::sync::PoisonError::into_inner)
                    .message(false),
            );
            if cancellable && small(ui, L::get("x.cancel")).clicked() {
                self.cancel.store(true, Ordering::Release);
            }
        });
    }
}

/// The C# 10-point buttons of the sync column (Background #40FFFFFF, padding 10,6).
fn small(ui: &mut egui::Ui, text: String) -> egui::Response {
    super::look::button_sized(
        ui,
        text,
        super::look::white(0x40),
        egui::Color32::WHITE,
        10.,
        egui::vec2(10., 6.),
    )
}

impl Drop for CloudPage {
    fn drop(&mut self) {
        if let Some(job) = self.job.take() {
            job.cancel.store(true, Ordering::Release);
            let _ = job.worker.join();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::profile_sync::test_server::TestServer;

    fn login(server: &TestServer, id: i32) -> PitCrewApiClient {
        // Load strings before running jobs that report localized progress and errors.
        // Another test can initialize them between the upload and assertion.
        static STRINGS: std::sync::Once = std::sync::Once::new();
        STRINGS.call_once(|| crate::resources::initialize_tool_language("en"));
        let api = PitCrewApiClient::new();
        api.set_base_url(&server.url());
        server.push(
            200,
            &format!(r#"{{"user_id":{id},"username":"test","token":"test-only"}}"#),
        );
        assert!(api.login("test", "test", None).success);
        server.take();
        api
    }

    const INDEX: &str = r#"{"sessions":[{"id":91,"track_name":"Spa","car_name":"GT","session_type":"Race","started_at":"2020-03-01T10:00:00Z"}]}"#;
    const LAPS: &str = r#"{"laps":[{"lap_number":1,"lap_time":80,"valid":true,"timestamp":"2020-03-01T10:01:20Z"}]}"#;

    #[test]
    fn normal_sync_runs_analysis_after_local_laps_then_pulls_only_the_cloud_index() {
        let temp = tempfile::tempdir().unwrap();
        let server = TestServer::start();
        let api = login(&server, 42);
        let store = super::super::store_for(temp.path(), &api).unwrap();
        let cancel = AtomicBool::new(false);
        let reports = Arc::new(CornerReports::new(temp.path(), Some(42)));
        let record = || {
            store
                .start_session(
                    "Assen",
                    "P2",
                    "Practice",
                    None,
                    None,
                    4500.,
                    Some("AMS2"),
                    None,
                    None,
                    None,
                    None,
                )
                .unwrap()
        };
        record();
        assert!(store.save_telemetry(&Default::default()).unwrap() > 0);
        store
            .save_lap_time(1, 84.50, None, None, None, true)
            .unwrap();
        store.end_session().unwrap();
        server.push(201, r#"{"session_id":97}"#);
        server.push(200, r#"{"count":1}"#);
        server.push(200, "{}");
        server.push(200, "{}");
        server.push(200, r#"{"analyzed":1}"#);
        server.push(200, INDEX);
        server.push(200, LAPS);
        let mut stages = Vec::new();
        run(
            temp.path(),
            &store,
            &api,
            42,
            &cancel,
            Action::Synchronize(reports.clone()),
            |p| stages.push(p),
        )
        .unwrap();
        assert!(stages.iter().any(|p| matches!(p, Progress::Upload(1, 1))));
        assert!(matches!(stages.last(), Some(Progress::Index(1))));
        assert_eq!(
            server
                .take()
                .iter()
                .map(|r| r.target.as_str())
                .collect::<Vec<_>>(),
            [
                "/api/sessions",
                "/api/telemetry/batch",
                "/api/laptimes",
                "/api/sync/session/97/complete",
                "/api/analysis/run-all",
                "/api/sync/sessions",
                "/api/sync/session/91/laps",
            ]
        );
        assert_eq!(store.pending_cloud_sessions().unwrap().len(), 1);
        let id = record();
        server.push(200, "{}");
        server.push(200, r#"{"sessions":[]}"#);
        let message = run(
            temp.path(),
            &store,
            &api,
            42,
            &cancel,
            Action::Synchronize(reports.clone()),
            |_| {},
        )
        .unwrap();
        assert_eq!(message, L::get("ui.sync.current_waits"));
        assert_eq!(store.current_session_id(), id);
        assert_eq!(server.take().len(), 2);

        let stopped = run(
            temp.path(),
            &store,
            &api,
            42,
            &cancel,
            Action::Synchronize(reports),
            |_| {
                cancel.store(true, Ordering::Release);
            },
        );
        assert!(stopped.is_err());
        assert!(server.take().is_empty());
    }

    #[test]
    fn failed_upload_retains_the_batch_and_reports_the_error_even_when_index_refresh_succeeds() {
        let temp = tempfile::tempdir().unwrap();
        let server = TestServer::start();
        let api = login(&server, 42);
        let db = super::super::store_for(temp.path(), &api).unwrap();
        let reports = Arc::new(CornerReports::new(temp.path(), Some(42)));
        let id = db
            .start_session(
                "Assen",
                "P2",
                "Practice",
                None,
                None,
                4500.,
                Some("AMS2"),
                None,
                None,
                None,
                None,
            )
            .unwrap();
        assert!(db.save_telemetry(&Default::default()).unwrap() > 0);
        db.end_session().unwrap();
        server.push(201, r#"{"session_id":97}"#);
        server.push(200, r#"{"count":0}"#);
        server.push(200, "{}");
        server.push(200, INDEX);
        server.push(200, LAPS);
        let err = run(
            temp.path(),
            &db,
            &api,
            42,
            &AtomicBool::new(false),
            Action::Synchronize(reports),
            |_| {},
        )
        .unwrap_err();
        assert!(
            err.contains(&L::get_args("ui.sync.batch_failed", &[id.into()])),
            "{err}"
        );
        assert!(db.has_pending_telemetry_batches().unwrap());
        assert_eq!(db.pending_cloud_sessions().unwrap().len(), 1);
    }

    #[test]
    fn offline_button_refreshes_summaries_and_resumes_partial_telemetry_without_uploading() {
        let temp = tempfile::tempdir().unwrap();
        let server = TestServer::start();
        let api = login(&server, 42);
        let store = super::super::store_for(temp.path(), &api).unwrap();
        let cancel = AtomicBool::new(false);
        server.push(200, INDEX);
        server.push(200, LAPS);
        server.push(200, r#"{"telemetry":[{"timestamp":"2020-03-01T10:00:01Z","lap":1,"lap_distance":10}],"next_after_id":17,"has_more":true}"#);
        assert!(run(
            temp.path(),
            &store,
            &api,
            42,
            &cancel,
            Action::Offline,
            |p| {
                if matches!(p, Progress::Download(d) if d.received_frames == 1) {
                    cancel.store(true, Ordering::Release);
                }
            }
        )
        .is_err());
        let id = store.pending_cloud_sessions().unwrap()[0].local_id;
        assert_eq!(store.get_pull_offset(id).unwrap(), 1);
        assert_eq!(server.take().len(), 3);
        cancel.store(false, Ordering::Release);
        server.push(200, INDEX);
        server.push(200, LAPS);
        server.push(200, r#"{"telemetry":[{"timestamp":"2020-03-01T10:00:02Z","lap":1,"lap_distance":20}],"next_after_id":26,"has_more":false}"#);
        server.push(200, LAPS);
        let done = run(
            temp.path(),
            &store,
            &api,
            42,
            &cancel,
            Action::Offline,
            |_| {},
        )
        .unwrap();
        assert_eq!(done, L::get("ui.sync.offline_ready"));
        let calls = server.take();
        assert_eq!(
            calls[2].target,
            "/api/sync/session/91/telemetry?offset=1&limit=1000&after_id=17"
        );
        assert!(calls.iter().all(|c| c.method == "GET"));
        assert!(store.pending_cloud_sessions().unwrap().is_empty());
        assert_eq!(
            store.get_cloud_download_state(id).unwrap(),
            (91, true, true)
        );
    }

    #[test]
    fn only_a_selected_session_downloads_and_cancellation_resumes_at_the_saved_cursor() {
        let temp = tempfile::tempdir().unwrap();
        let server = TestServer::start();
        let api = login(&server, 42);
        let store = super::super::store_for(temp.path(), &api).unwrap();
        let cancel = AtomicBool::new(false);
        let laps = r#"{"laps":[{"lap_number":1,"lap_time":80,"valid":true,"timestamp":"2020-03-01T10:01:20Z"}]}"#;
        server.push(200,r#"{"sessions":[{"id":91,"track_name":"Spa","car_name":"GT","session_type":"Race","started_at":"2020-03-01T10:00:00Z"},{"id":92,"track_name":"Assen","car_name":"P2","session_type":"Practice","started_at":"2020-04-02T10:00:00Z"}]}"#);
        server.push(200, laps);
        server.push(200, laps);
        run(
            temp.path(),
            &store,
            &api,
            42,
            &cancel,
            Action::Index,
            |_| {},
        )
        .unwrap();
        assert_eq!(
            server
                .take()
                .iter()
                .map(|r| r.target.as_str())
                .collect::<Vec<_>>(),
            [
                "/api/sync/sessions",
                "/api/sync/session/91/laps",
                "/api/sync/session/92/laps"
            ]
        );
        let list = store.pending_cloud_sessions().unwrap();
        assert_eq!(
            list.iter().map(|s| s.track.as_str()).collect::<Vec<_>>(),
            ["Assen", "Spa"]
        );
        let id = list[1].local_id;
        assert_eq!(store.get_pull_offset(id).unwrap(), 0);
        server.push(200, r#"{"telemetry":[{"timestamp":"2020-03-01T10:00:01Z","lap":1,"lap_distance":10}],"next_after_id":17,"has_more":true}"#);
        assert!(run(
            temp.path(),
            &store,
            &api,
            42,
            &cancel,
            Action::Download(id),
            |progress| {
                if let Progress::Download(p) = progress {
                    if p.received_frames == 1 {
                        cancel.store(true, Ordering::Release);
                    }
                }
            }
        )
        .is_err());
        assert_eq!(
            store.get_cloud_download_state(id).unwrap(),
            (91, true, false)
        );
        assert_eq!(store.get_pull_offset(id).unwrap(), 1);
        assert_eq!(
            server.take()[0].target,
            "/api/sync/session/91/telemetry?offset=0&limit=1000&after_id=0"
        );
        cancel.store(false, Ordering::Release);
        drop(store);
        let reopened = super::super::store_for(temp.path(), &api).unwrap();
        server.push(200, r#"{"telemetry":[{"timestamp":"2020-03-01T10:00:02Z","lap":1,"lap_distance":20}],"next_after_id":26,"has_more":false}"#);
        server.push(200, laps);
        run(
            temp.path(),
            &reopened,
            &api,
            42,
            &cancel,
            Action::Download(id),
            |_| {},
        )
        .unwrap();
        assert_eq!(
            server
                .take()
                .iter()
                .map(|r| r.target.as_str())
                .collect::<Vec<_>>(),
            [
                "/api/sync/session/91/telemetry?offset=1&limit=1000&after_id=17",
                "/api/sync/session/91/laps"
            ]
        );
        assert_eq!(
            reopened.get_cloud_download_state(id).unwrap(),
            (91, true, true)
        );
        assert_eq!(reopened.pending_cloud_sessions().unwrap()[0].track, "Assen");
        assert_eq!(reopened.pending_cloud_sessions().unwrap().len(), 1);
        run(
            temp.path(),
            &reopened,
            &api,
            42,
            &cancel,
            Action::Download(id),
            |_| {},
        )
        .unwrap();
        assert!(server.take().is_empty());
    }

    #[test]
    fn dashboard_missing_index_maps_own_server_id_then_resumes_only_its_partial_download() {
        let temp = tempfile::tempdir().unwrap();
        let server = TestServer::start();
        let api = login(&server, 42);
        let db = super::super::store_for(temp.path(), &api).unwrap();
        let cancel = AtomicBool::new(false);
        server.push(200, INDEX);
        server.push(200, LAPS);
        server.push(200, r#"{"telemetry":[{"timestamp":"2020-03-01T10:00:01Z","lap":1,"lap_distance":10}],"next_after_id":17,"has_more":true}"#);
        assert!(
            run(temp.path(), &db, &api, 42, &cancel, Action::Open(91), |p| {
                if matches!(p, Progress::Download(d) if d.received_frames==1) {
                    cancel.store(true, Ordering::Release);
                }
            })
            .is_err()
        );
        let local = db.local_session_id_for_server(91).unwrap();
        assert_ne!(local, 91);
        assert_eq!(db.get_pull_offset(local).unwrap(), 1);
        assert_eq!(server.take().len(), 3);
        cancel.store(false, Ordering::Release);
        server.push(200, r#"{"telemetry":[{"timestamp":"2020-03-01T10:00:02Z","lap":1,"lap_distance":20}],"next_after_id":26,"has_more":false}"#);
        server.push(200, LAPS);
        run(
            temp.path(),
            &db,
            &api,
            42,
            &cancel,
            Action::Open(91),
            |_| {},
        )
        .unwrap();
        let calls = server.take();
        assert_eq!(calls.len(), 2);
        assert_eq!(
            calls[0].target,
            "/api/sync/session/91/telemetry?offset=1&limit=1000&after_id=17"
        );
        assert_eq!(
            db.get_cloud_download_state(local).unwrap(),
            (91, true, true)
        );
        run(
            temp.path(),
            &db,
            &api,
            42,
            &cancel,
            Action::Open(91),
            |_| {},
        )
        .unwrap();
        assert!(server.take().is_empty());
        // The server's id may equal a local id. Never resolve a missing one by its number alone.
        server.push(200, r#"{"sessions":[]}"#);
        assert!(run(
            temp.path(),
            &db,
            &api,
            42,
            &cancel,
            Action::Open(local),
            |_| {}
        )
        .is_err());
        assert_eq!(server.take().len(), 1);
    }

    #[test]
    fn another_account_cannot_query_or_write_the_original_profile() {
        let temp = tempfile::tempdir().unwrap();
        let server = TestServer::start();
        let old_api = login(&server, 42);
        let new_api = login(&server, 13);
        let store = super::super::store_for(temp.path(), &old_api).unwrap();
        let cancel = AtomicBool::new(false);
        assert!(run(
            temp.path(),
            &store,
            &new_api,
            13,
            &cancel,
            Action::Index,
            |_| {}
        )
        .is_err());
        assert!(run(
            temp.path(),
            &store,
            &new_api,
            42,
            &cancel,
            Action::Download(1),
            |_| {}
        )
        .is_err());
        let mut page = CloudPage::default();
        page.owner = Some(42);
        page.selected = Some(4);
        page.status = Some(Ok("old profile".into()));
        page.poll(&new_api, false);
        assert_eq!(page.owner, Some(13));
        assert!(page.selected.is_none() && page.status.is_none());
        assert!(server.take().is_empty());
    }
}
