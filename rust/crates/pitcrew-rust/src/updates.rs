mod bundle;
mod protocol;
#[cfg(test)]
mod tests;
pub use bundle::identity;
use eframe::egui;
use pitcrew_services::phrases::L;
use protocol::{Check, Offer, Source};
use std::{
    path::{Path, PathBuf},
    sync::{
        atomic::{AtomicBool, AtomicU8, Ordering},
        Arc,
    },
    thread::JoinHandle,
    time::Duration,
};
enum Completed {
    Checked(Check),
    Saved(PathBuf),
}
struct Operation {
    cancel: Arc<AtomicBool>,
    percent: Arc<AtomicU8>,
    download: bool,
    handle: JoinHandle<Result<Completed, String>>,
}
pub struct Updates {
    root: PathBuf,
    source: Source,
    status: String,
    offer: Option<Offer>,
    task: Option<Operation>,
}
impl Updates {
    pub fn new(root: &Path) -> Self {
        let loaded = std::fs::read(root.join("rust-release-source.json"))
            .ok()
            .and_then(|b| serde_json::from_slice(&b).ok());
        let source = loaded.unwrap_or_else(|| Source {
            base: option_env!("PITCREW_RUST_RELEASE_BASE")
                .unwrap_or("")
                .into(),
            public_key: option_env!("PITCREW_RUST_RELEASE_PUBLIC_KEY")
                .unwrap_or("")
                .into(),
        });
        Self {
            root: root.into(),
            source,
            status: String::new(),
            offer: None,
            task: None,
        }
    }
    fn begin(&mut self, folder: Option<PathBuf>) {
        if self.task.is_some() {
            return;
        }
        let source = self.source.clone();
        let root = self.root.clone();
        let offer = self.offer.clone();
        let download = folder.is_some();
        let cancel = Arc::new(AtomicBool::new(false));
        let c = cancel.clone();
        let percent = Arc::new(AtomicU8::new(0));
        let p = percent.clone();
        let handle = std::thread::spawn(move || {
            let target = bundle::target();
            let version = env!("CARGO_PKG_VERSION");
            match folder {
                None => {
                    protocol::check(&source, target, version, &root, &c).map(Completed::Checked)
                }
                Some(folder) => protocol::download(
                    &source,
                    &offer.ok_or_else(protocol::rejected)?,
                    target,
                    version,
                    &root,
                    &folder,
                    &c,
                    &p,
                )
                .map(Completed::Saved),
            }
        });
        if !download {
            self.offer = None;
        }
        self.status.clear();
        self.task = Some(Operation {
            cancel,
            percent,
            download,
            handle,
        });
    }
    pub fn ui(&mut self, ui: &mut egui::Ui) {
        if self.task.as_ref().is_some_and(|o| o.handle.is_finished()) {
            let o = self.task.take().unwrap();
            let stopped = o.cancel.load(Ordering::Acquire);
            self.status = match o.handle.join() {
                Ok(Ok(Completed::Saved(path))) => L::get_args(
                    "ui.linux.signed_downloaded",
                    &[path.display().to_string().into()],
                ),
                _ if stopped => L::get("ui.lang.install_cancelled"),
                Ok(Ok(Completed::Checked(Check::None))) => L::get("ui.rust_update.unpublished"),
                Ok(Ok(Completed::Checked(Check::Current))) => L::get("ui.rust_update.current"),
                Ok(Ok(Completed::Checked(Check::Available(offer)))) => {
                    let text = L::get_args(
                        "ui.update.new_version",
                        &[offer.version().into(), env!("CARGO_PKG_VERSION").into()],
                    );
                    self.offer = Some(offer);
                    text
                }
                Ok(Err(e)) => e,
                Err(_) => L::get("ui.linux.signed_failed"),
            };
        }
        ui.strong(format!(
            "{} {} · {}",
            crate::NAME,
            env!("CARGO_PKG_VERSION"),
            bundle::target()
        ));
        let mut changed = false;
        ui.add_enabled_ui(self.task.is_none(), |ui| {
            egui::Grid::new("rust_release_source").show(ui, |ui| {
                ui.label(L::get("ui.rust_update.source"));
                changed |= ui
                    .add(egui::TextEdit::singleline(&mut self.source.base).desired_width(420.))
                    .changed();
                ui.end_row();
                ui.label(L::get("ui.rust_update.public_key"));
                changed |= ui
                    .add(
                        egui::TextEdit::singleline(&mut self.source.public_key).desired_width(420.),
                    )
                    .changed();
                ui.end_row();
            });
            if changed {
                self.status.clear();
                self.offer = None;
                if let Err(e) = crate::resources::save_setting(
                    &self.root,
                    "rust-release-source.json",
                    &serde_json::to_string(&self.source).expect("source"),
                ) {
                    self.status = e.to_string();
                }
            }
            if self.source.base.is_empty() {
                ui.label(L::get("ui.rust_update.no_source"));
            } else if self.source.public_key.is_empty() {
                ui.label(L::get("ui.linux.signed_no_key"));
            } else if !self.source.valid(bundle::target()) {
                ui.label(L::get("ui.rust_update.rejected"));
            }
            ui.horizontal_wrapped(|ui| {
                if ui
                    .add_enabled(
                        self.source.valid(bundle::target()),
                        egui::Button::new(L::get("ui.linux.signed_check")),
                    )
                    .clicked()
                {
                    self.begin(None);
                }
                if self.offer.is_some() && ui.button(L::get("ui.linux.signed_download")).clicked() {
                    if let Some(folder) = rfd::FileDialog::new()
                        .set_title(L::get("ui.linux.update_choose_folder"))
                        .pick_folder()
                    {
                        self.begin(Some(folder));
                    }
                }
            });
        });
        if let Some(op) = &self.task {
            ui.horizontal(|ui| {
                ui.spinner();
                if op.download {
                    ui.label(L::get_args(
                        "ui.linux.signed_progress",
                        &[i32::from(op.percent.load(Ordering::Relaxed)).into()],
                    ));
                }
                if ui.button(L::get("x.cancel")).clicked() {
                    op.cancel.store(true, Ordering::Release);
                }
            });
            ui.ctx().request_repaint_after(Duration::from_millis(100));
        }
        if !self.status.is_empty() {
            ui.label(&self.status);
        }
    }
}
impl Drop for Updates {
    fn drop(&mut self) {
        if let Some(op) = self.task.take() {
            op.cancel.store(true, Ordering::Release);
            let _ = op.handle.join();
        }
    }
}
