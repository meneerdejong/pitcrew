//! Disk and network work for diagnostic recording run away from the driving loop.
use crate::account::look;
use eframe::egui;
use pitcrew_core::models::TelemetryData;
use pitcrew_services::{
    api::PitCrewApiClient,
    audio::Speech,
    joins::texts::AppTexts,
    phrases::{CoachSpeech, L},
    race::{debug_recorder::AppDiagnostics, stand_ins::DebugUploadApi, DebugRecorder},
    storage::LocalTelemetryStore,
};
use std::{
    path::{Path, PathBuf},
    rc::Rc,
    sync::{
        atomic::{AtomicBool, Ordering},
        mpsc, Arc, Mutex,
    },
    thread,
    time::Duration,
};
type Packet = (Option<TelemetryData>, AppDiagnostics, Option<&'static str>);
#[derive(Default, Clone)]
pub(super) struct Tap(Arc<Mutex<Option<mpsc::SyncSender<Packet>>>>);
impl Tap {
    pub fn tick(
        &self,
        frame: Option<&TelemetryData>,
        game: Option<&'static str>,
        state: impl FnOnce() -> AppDiagnostics,
    ) {
        if let Ok(guard) = self.0.try_lock() {
            if let Some(tx) = guard.as_ref() {
                let _ = tx.try_send((frame.cloned(), state(), game));
            }
        }
    }
}

struct Upload {
    api: Arc<PitCrewApiClient>,
    user: i32,
    enabled: Arc<AtomicBool>,
}
impl DebugUploadApi for Upload {
    fn send_debug_batch(&self, key: &str, frames: &[serde_json::Value]) -> bool {
        self.enabled.load(Ordering::Acquire)
            && self.api.user_id() == Some(self.user)
            && self.api.is_logged_in()
            && self.api.send_debug_batch(key, frames)
    }
}
const SETTING: &str = "ui_debug_upload";
pub(super) struct Diagnostics {
    tap: Tap,
    dir: PathBuf,
    stop: Arc<AtomicBool>,
    upload: Arc<AtomicBool>,
    chosen: bool,
    job: Option<thread::JoinHandle<()>>,
    status: Arc<Mutex<String>>,
}
impl Diagnostics {
    pub fn new(dir: &Path, store: &LocalTelemetryStore) -> Self {
        let chosen = store
            .get_coach_setting(SETTING)
            .ok()
            .flatten()
            .is_none_or(|v| !v.eq_ignore_ascii_case("false"));
        Self {
            tap: Tap::default(),
            dir: dir.join("DebugLogs"),
            stop: Default::default(),
            upload: Default::default(),
            chosen,
            job: None,
            status: Default::default(),
        }
    }
    pub fn tap(&self) -> Tap {
        self.tap.clone()
    }
    fn start(&mut self, api: Arc<PitCrewApiClient>, store: Arc<LocalTelemetryStore>) {
        if self.job.is_some() {
            return;
        }
        self.stop.store(false, Ordering::Release);
        let user = api
            .user_id()
            .filter(|_| api.is_logged_in() && std::env::var_os("PITCREW_OFFLINE").is_none());
        self.upload
            .store(self.chosen && user.is_some(), Ordering::Release);
        let stop = self.stop.clone();
        let upload = self.upload.clone();
        let status = self.status.clone();
        let root = self.dir.clone();
        let (tx, rx) = mpsc::sync_channel::<Packet>(2);
        *self.tap.0.lock().unwrap() = Some(tx);
        self.job = Some(thread::spawn(move || {
            // The folder distinguishes rapid stop/start sequences within one clock second.
            let folder = uuid_directory(&root);
            let backend = user.map(|id| {
                Rc::new(Upload {
                    api,
                    user: id,
                    enabled: upload.clone(),
                }) as Rc<dyn DebugUploadApi>
            });
            let mut recorder = DebugRecorder::new(backend, Rc::new(AppTexts), folder.clone());
            let display = status.clone();
            recorder.on_status_message = Some(Box::new(move |line| {
                *display.lock().unwrap() = line.to_string()
            }));
            recorder.app_version = env!("CARGO_PKG_VERSION").into();
            recorder.upload_to_server = upload.load(Ordering::Acquire);
            if let Err(e) = recorder.start_recording(Some(&folder)) {
                *status.lock().unwrap() =
                    L::get_args("ui.debug.write_failed", &[e.to_string().as_str().into()]);
                return;
            }
            let mut previous = false;
            let mut prev_session = 0;
            while !stop.load(Ordering::Acquire) {
                recorder.upload_to_server = upload.load(Ordering::Acquire);
                match rx.recv_timeout(Duration::from_millis(100)) {
                    Ok((frame, mut diag, game)) => {
                        if previous != diag.shared_memory_connected {
                            previous = diag.shared_memory_connected;
                            recorder.record_event(
                                "connection",
                                &format!("Game={} connected={previous}", game.unwrap_or("")),
                            );
                        }
                        if prev_session != diag.current_session_id {
                            prev_session = diag.current_session_id;
                            recorder.record_event("session", &prev_session.to_string());
                        }
                        diag.db_path = Some(store.get_database_path());
                        diag.db_size_bytes = store.get_database_size();
                        diag.db_total_records = store.total_records();
                        diag.db_initialized = store.is_initialized();
                        diag.last_error = store.last_init_error();
                        recorder.record_frame(frame.as_ref(), diag);
                    }
                    Err(mpsc::RecvTimeoutError::Disconnected) => break,
                    Err(mpsc::RecvTimeoutError::Timeout) => (),
                }
            }
            recorder.upload_to_server = upload.load(Ordering::Acquire);
            if let Some(saved) = recorder.stop_recording() {
                *status.lock().unwrap() = L::get_args(
                    "ui.recovery.saved",
                    &[saved.to_string_lossy().as_ref().into()],
                );
            }
        }));
    }
    pub fn ui(
        &mut self,
        ui: &mut egui::Ui,
        api: &Arc<PitCrewApiClient>,
        store: &Arc<LocalTelemetryStore>,
    ) {
        if self.job.as_ref().is_some_and(|job| job.is_finished()) {
            let _ = self.job.take().unwrap().join();
            *self.tap.0.lock().unwrap() = None;
        }
        let running = self.job.is_some();
        // RecordDebugBtn (#FF6B6B) and DebugUploadCheck (amber) of the C# General tab.
        if ui
            .add_enabled_ui(!running || !self.stop.load(Ordering::Acquire), |ui| {
                look::button_sized(
                    ui,
                    L::get(if running { "ui.debug.stop" } else { "ui.debug.record" }),
                    look::CORAL,
                    egui::Color32::WHITE,
                    10.,
                    egui::vec2(10., 5.),
                )
            })
            .inner
            .on_hover_text(L::get("x.record_telemetry_diagnostics_for_trouble"))
            .clicked()
        {
            if running {
                self.stop.store(true, Ordering::Release);
            } else {
                self.start(api.clone(), store.clone());
            }
        }
        ui.add_space(3.);
        if ui
            .checkbox(
                &mut self.chosen,
                egui::RichText::new(L::get("x.upload_to_server")).size(10.).color(look::YELLOW),
            )
            .changed()
        {
            if let Err(e) =
                store.save_coach_setting(SETTING, if self.chosen { "True" } else { "False" })
            {
                self.chosen = !self.chosen;
                *self.status.lock().unwrap() = e.to_string();
            }
            self.upload.store(
                self.chosen && api.is_logged_in() && std::env::var_os("PITCREW_OFFLINE").is_none(),
                Ordering::Release,
            );
        }
        let status = self.status.lock().unwrap().clone();
        if !status.is_empty() {
            look::text(ui, status, 10., 0xCC);
        }
    }
}
fn uuid_directory(root: &Path) -> PathBuf {
    let id = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default()
        .as_nanos();
    root.join(format!("{id}-{}", std::process::id()))
}
impl Drop for Diagnostics {
    fn drop(&mut self) {
        self.upload.store(false, Ordering::Release);
        self.stop.store(true, Ordering::Release);
        *self.tap.0.lock().unwrap() = None;
        if let Some(job) = self.job.take() {
            let _ = job.join();
        }
    }
}
pub(super) fn sample(
    store: &LocalTelemetryStore,
    speech: Option<&Arc<Speech>>,
    connected: bool,
    session: i32,
    last: Option<&(String, String)>,
) -> AppDiagnostics {
    AppDiagnostics {
        current_session_id: session,
        local_record_count: store.total_records(),
        shared_memory_connected: connected,
        tts_available: speech.is_some_and(|s| s.speech_available()),
        tts_speaking: speech.is_some_and(|s| s.is_busy()),
        last_coach_message: last.map(|(_, text)| text.clone()),
        ..AppDiagnostics::default()
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn recording_without_a_game_is_written_inside_the_recording_profile() {
        let root = tempfile::tempdir().unwrap();
        let store = Arc::new(LocalTelemetryStore::new());
        assert!(store.initialize(Some(root.path().to_str().unwrap())));
        let mut recorder = Diagnostics::new(root.path(), &store);
        recorder.start(Arc::new(PitCrewApiClient::new()), store.clone());
        let tap = recorder.tap();
        tap.tick(None, None, || sample(&store, None, false, 0, None));
        std::thread::sleep(Duration::from_millis(140));
        drop(recorder);
        let folder = std::fs::read_dir(root.path().join("DebugLogs"))
            .unwrap()
            .next()
            .unwrap()
            .unwrap()
            .path();
        let output = std::fs::read_dir(folder)
            .unwrap()
            .next()
            .unwrap()
            .unwrap()
            .path();
        let rows: Vec<serde_json::Value> =
            serde_json::from_slice(&std::fs::read(output).unwrap()).unwrap();
        assert_eq!(rows.first().unwrap()["FrameType"], "header");
        assert!(rows.iter().any(|r| r["FrameType"] == "telemetry"));
        assert_eq!(rows.last().unwrap()["FrameType"], "footer");
    }
}
