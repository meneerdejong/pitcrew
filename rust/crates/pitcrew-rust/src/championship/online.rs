mod sync;
mod tree;
pub(super) use tree::Tree;

use super::look;
use super::season::{self, Snapshot};
use eframe::egui;
use pitcrew_services::{api::PitCrewApiClient, phrases::L};
use std::{
    path::{Path, PathBuf},
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc,
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};
use sync::{Status, Sync};

#[derive(Default)]
pub(super) struct Online {
    job: Option<JoinHandle<Result<Status, String>>>,
    close_job: Option<JoinHandle<()>>,
    pending_close: Option<(String, i32)>,
    cancel: Arc<AtomicBool>,
    retry: Option<Instant>,
    observed: u64,
    was_recording: bool,
    requested: bool,
    status: Option<Result<Status, String>>,
}
impl Online {
    pub fn race_started(&mut self, start: (String, i32)) {
        self.pending_close = Some(start);
    }

    pub fn suspend(&mut self) -> bool {
        self.cancel.store(true, Ordering::Release);
        self.requested = false;
        self.pending_close = None;
        self.poll();
        self.job.is_none() && self.close_job.is_none()
    }
    fn poll(&mut self) {
        if self.close_job.as_ref().is_some_and(|job| job.is_finished()) {
            let _ = self.close_job.take().unwrap().join();
        }
        if self.job.as_ref().is_some_and(|job| job.is_finished()) {
            let result = self
                .job
                .take()
                .unwrap()
                .join()
                .unwrap_or_else(|_| Err(L::get("ui.sync.cancelled")));
            self.retry = matches!(result, Ok(Status::Waiting))
                .then(|| Instant::now() + Duration::from_secs(30));
            self.status = Some(result);
        }
    }
    pub fn tick(
        &mut self,
        path: PathBuf,
        api: &Arc<PitCrewApiClient>,
        recording: impl Fn() -> bool + Send + std::marker::Sync + 'static,
    ) {
        self.poll();
        if self.cancel.load(Ordering::Acquire) {
            if self.job.is_some() || self.close_job.is_some() {
                return;
            }
            self.cancel = Default::default();
            self.observed = 0;
        }
        let Some(owner) = api.user_id().filter(|id| {
            *id > 0
                && api.is_logged_in()
                && path.ends_with(Path::new("Users").join(id.to_string()).join("Championship"))
        }) else {
            return;
        };
        if self.close_job.is_none() {
            if let Some((season, round)) = self.pending_close.take() {
                let (api, path, cancel) = (api.clone(), path.clone(), self.cancel.clone());
                self.close_job = Some(thread::spawn(move || {
                    Sync {
                        api: &api,
                        path: &path,
                        season: &season,
                        owner,
                        cancel: &cancel,
                        recording: &|| true,
                        language: "",
                    }
                    .close(round);
                }));
            }
        }
        if self.job.is_some() {
            return;
        }
        let is_recording = recording();
        let stopped = self.was_recording && !is_recording;
        self.was_recording = is_recording;
        let version = season::revision();
        let retrying = self.retry.is_some_and(|d| Instant::now() >= d);
        if !self.requested && !retrying && !stopped && self.observed == version {
            return;
        }
        self.observed = version;
        let explicit = std::mem::take(&mut self.requested);
        match Snapshot::current(&path) {
            Ok(Some(s)) if s.active => {
                if !explicit && !retrying && self.retry.is_some() {
                    return;
                }
                self.retry = None;
                let season = s.state.season_id;
                let (api, cancel, language) = (api.clone(), self.cancel.clone(), L::lang());
                self.job = Some(thread::spawn(move || {
                    Sync {
                        api: &api,
                        path: &path,
                        season: &season,
                        owner,
                        cancel: &cancel,
                        recording: &recording,
                        language: &language,
                    }
                    .run()
                }));
            }
            Ok(_) => {
                self.retry = None;
                self.status = None;
            }
            Err(e) => {
                self.retry = None;
                self.status = Some(Err(e));
            }
        }
    }
    /// "Send championship now", next to the builder's Start button: only logged in and for a running championship.
    pub fn sync_button(&mut self, ui: &mut egui::Ui, api: &Arc<PitCrewApiClient>, current: Option<&Snapshot>) {
        if !api.is_logged_in() {
            return;
        }
        if look::tinted(
            ui,
            L::get("ui.champ.sync.now"),
            look::TEAL,
            self.job.is_none() && current.is_some_and(|s| s.active),
        )
        .clicked()
        {
            self.requested = true;
        }
        if self.job.is_some() {
            ui.spinner();
        }
    }
    /// What the last exchange with the server said (the C# ChampServerSays line).
    pub fn status(&self) -> Option<String> {
        self.status.as_ref().map(|result| match result {
            Ok(s) => s.message(),
            Err(e) => e.clone(),
        })
    }
}
impl Drop for Online {
    fn drop(&mut self) {
        self.cancel.store(true, Ordering::Release);
    }
}
#[cfg(test)]
mod tests;
