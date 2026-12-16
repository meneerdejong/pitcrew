mod board;
mod community;
mod dataset;
mod model;
mod download;
mod picker;
mod progress;
mod record;
mod sound;
mod train;

use crate::coach_controls::style;
use community::{Card, Remote, Share};
use dataset::{language, Project};
use eframe::egui;
use pitcrew_services::{api::PitCrewApiClient, audio::Speech, phrases::L};
use record::MIN_TAKES;
use sound::{Player, Recording, Take};
use std::{
    io,
    path::{Path, PathBuf},
    sync::{atomic::Ordering, mpsc, Arc},
    time::Duration,
};
use train::{Action, Inputs, Job};

fn t(id: &str) -> String {
    L::get(&format!("ui.voicelab.{id}"))
}
fn fmt(id: &str, args: &[String]) -> String {
    let mut msg = t(id);
    for (i, v) in args.iter().enumerate() {
        msg = msg.replace(&format!("{{{i}}}"), v);
    }
    msg
}

enum Outcome {
    Cards(Page, io::Result<board::Listing>),
    Sample(PathBuf),
    Installed(String),
    Exported(PathBuf),
    Trained,
    Setup,
    Shared,
    Deleted(String),
}
#[derive(Default, Copy, Clone, PartialEq, Eq)]
enum Page {
    #[default]
    Start,
    Record,
    Train,
    Use,
    Share,
    Community,
}

#[derive(Default)]
pub struct VoiceLab {
    page: Page,
    lang: String,
    folder: Option<PathBuf>,
    project: Option<Project>,
    recording: Option<Recording>,
    microphones: record::Microphones,
    pc_check: train::PcCheck,
    auto_stop: bool,
    recording_since: Option<std::time::Instant>,
    break_hinted: bool,
    take: Option<Take>,
    player: Option<Player>,
    editing: Option<String>,
    last: Option<usize>,
    message: String,
    description: String,
    consent: bool,
    pending: Option<mpsc::Receiver<io::Result<Outcome>>>,
    online: bool,
    job: Option<Job>,
    progress: progress::Progress,
    preview: Option<progress::Preview>,
    board: board::Board,
    confirm: Option<i32>,
    account: Option<i32>,
    picker: picker::Picker,
    last_language: String,
    server: String,
    auto_resume: bool,
    /// The Voice Lab window is open (C# VoiceLabWindow): the context and account it was opened with draw it each frame.
    open: bool,
    window: Option<(egui::Context, Arc<PitCrewApiClient>)>,
    /// What the "Select .onnx file" import of the Voices & texts tab said.
    import_status: String,
}

impl VoiceLab {
    fn work(&mut self, online: bool, f: impl FnOnce() -> io::Result<Outcome> + Send + 'static) {
        let (tx, rx) = mpsc::channel();
        self.pending = Some(rx);
        self.online = online;
        std::thread::spawn(move || {
            let _ = tx.send(f());
        });
    }
    fn play(&mut self, file: &Path) {
        self.player = None;
        match Player::play(file) {
            Ok(v) => self.player = Some(v),
            Err(e) => self.message = e.to_string(),
        }
    }
    fn reset_project(&mut self) {
        self.recording = None;
        self.player = None;
        self.take = None;
        self.project = None;
        self.progress = progress::Progress::default();
        self.recording_since = None;
        self.break_hinted = false;
        self.last = None;
        self.editing = None;
        self.board.reset();
        self.confirm = None;
        self.consent = false;
        self.message.clear();
    }
    fn action(&mut self, which: Action, p: &Project, folder: &Path, root: &Path) {
        if which == Action::Train {
            self.progress = progress::Progress::default();
            if let Err(e) = p.training_list() {
                self.message = e.to_string();
                return;
            }
        }
        let run = Job::new(which);
        let data = Inputs::from(p, folder.into(), p.line().text.clone());
        let dest = root.join("Voices");
        self.job = Some(run.clone());
        self.message = if which == Action::Export {
            t("exporting")
        } else {
            String::new()
        };
        self.work(false, move || {
            let outcome = data.run(&run)?;
            Ok(match (which, outcome) {
                (Action::Export, Some(f)) => Outcome::Exported(model::install(&f, &dest)?),
                (Action::Train, _) => Outcome::Trained,
                (Action::Setup, _) => Outcome::Setup,
                _ => return Err(io::Error::other("Piper")),
            })
        })
    }
    pub fn tick(
        &mut self,
        visible: bool,
        driving: bool,
        api: &PitCrewApiClient,
        root: &Path,
        speech: Option<&Arc<Speech>>,
    ) {
        // The lab lives in its own window: it records and plays while that window is open, not while a settings tab is.
        let _ = visible;
        if self.open && self.window.as_ref().is_none_or(|(_, a)| !std::ptr::eq(Arc::as_ptr(a), api)) {
            self.open = false;
        }
        let visible = self.open;
        if self.account != api.user_id() || self.server != api.base_url() {
            self.server = api.base_url();
            self.account = api.user_id();
            self.picker = picker::Picker::for_user(self.account);
            self.last_language.clear();
            self.board.reset();
            self.confirm = None;
            self.consent = false;
            self.description.clear();
            self.message.clear();
            if self.online {
                self.pending = None;
                self.online = false;
            }
            self.recording = None;
            self.take = None;
            self.player = None;
        }
        self.picker.poll(root, speech.map(Arc::as_ref));
        let current = L::lang();
        if self.last_language != current {
            if let Some(s) = speech {
                model::apply(s, root, &self.picker.profile(root), &current);
            }
            self.last_language = current;
        }
        if !visible {
            self.recording = None;
            self.player = None;
        }
        if self.player.as_ref().is_some_and(Player::finished) {
            self.player = None;
        }
        self.poll_recording();
        self.poll_preview(driving);
        if driving {
            if let Some(j) = self.job.as_ref().filter(|j| j.action == Action::Train) {
                if !j.stop.swap(true, Ordering::AcqRel) {
                    self.auto_resume = true;
                }
            }
        }
        let result = match self.pending.as_ref().map(|r| r.try_recv()) {
            Some(Ok(v)) => Some(v),
            Some(Err(mpsc::TryRecvError::Disconnected)) => Some(Err(io::Error::other("Voice Lab"))),
            _ => None,
        };
        if let Some(result) = result {
            self.pending = None;
            self.online = false;
            let job = self.job.take();
            let paused = job.as_ref().is_some_and(|j| j.stop.load(Ordering::Acquire));
            let action = job.as_ref().map(|j| j.action);
            if action == Some(Action::Train) {
                self.progress = progress::Progress::default();
            }
            match result {
                Ok(Outcome::Cards(page, result)) => {
                    if self.page == page {
                        self.board.receive(result);
                    }
                }
                Ok(Outcome::Sample(f)) => {
                    if visible && matches!(self.page, Page::Share | Page::Community) {
                        self.play(&f);
                    }
                }
                Ok(Outcome::Installed(name)) => self.message = fmt("installed", &[name]),
                Ok(Outcome::Exported(file)) => {
                    if let Some(p) = self.project.as_mut() {
                        p.voice_id = file.file_stem().and_then(|id| id.to_str()).map(str::to_owned);
                        self.message = match p.save_meta() {
                            Ok(()) => String::new(),
                            Err(e) => e.to_string(),
                        };
                    }
                }
                Ok(Outcome::Setup) => {
                    self.pc_check.refresh();
                    self.message = t("setup_done");
                }
                Ok(Outcome::Trained) if paused => {
                    self.message = t(if self.auto_resume {
                        "train_paused_driving"
                    } else {
                        "train_paused"
                    })
                }
                Ok(Outcome::Trained) => self.message = t("train_finished"),
                Ok(Outcome::Shared) => {
                    self.message = t("shared");
                    self.board.reset();
                    self.consent = false;
                }
                Ok(Outcome::Deleted(name)) => {
                    self.message = fmt("deleted", &[name]);
                    self.board.reset();
                    self.confirm = None;
                }
                Err(_) if paused && action == Some(Action::Train) => {
                    self.message = t(if self.auto_resume {
                        "train_paused_driving"
                    } else {
                        "train_paused"
                    });
                }
                Err(e) => {
                    self.auto_resume = false;
                    self.message = match action {
                        Some(Action::Train) if e.to_string() == "out_of_memory" => t("train_oom"),
                        Some(Action::Train) => fmt("train_error", &[e.to_string()]),
                        Some(Action::Export) => fmt("export_failed", &[e.to_string()]),
                        _ => e.to_string(),
                    };
                }
            }
        }
        if self.auto_resume && !driving && self.pending.is_none() && self.preview.is_none() {
            self.auto_resume = false;
            if let Some(p) = self.project.take() {
                self.action(
                    Action::Train,
                    &p,
                    &self.folder.clone().unwrap_or_else(|| root.join("VoiceLab")),
                    root,
                );
                self.project = Some(p);
            }
        }
        self.window(root, driving, speech);
    }

    /// Open the Voice Lab window (the "Open the Voice Lab" button of Voices & texts).
    pub fn open(&mut self, ctx: &egui::Context, api: &Arc<PitCrewApiClient>) {
        self.open = true;
        self.board.reset();
        self.confirm = None;
        self.microphones.refresh();
        self.pc_check.refresh();
        self.window = Some((ctx.clone(), api.clone()));
        ctx.request_repaint();
    }
    /// Draw the open Voice Lab window: its own viewport, or a window inside PitCrew where there are no viewports.
    fn window(&mut self, root: &Path, driving: bool, speech: Option<&Arc<Speech>>) {
        if !self.open {
            return;
        }
        let Some((ctx, api)) = self.window.clone() else { return };
        let title = t("title");
        let close = ctx.show_viewport_immediate(
            egui::ViewportId::from_hash_of("pitcrew-voice-lab"),
            egui::ViewportBuilder::default()
                .with_title(title.clone())
                .with_inner_size([760., 640.])
                .with_min_inner_size([480., 360.]),
            |ctx, class| {
                if class == egui::ViewportClass::Embedded {
                    let mut open = true;
                    egui::Window::new(title.clone())
                        .open(&mut open)
                        .default_size([700., 560.])
                        .show(ctx, |ui| self.ui(ui, root, &api, driving, speech));
                    !open
                } else {
                    egui::CentralPanel::default().show(ctx, |ui| self.ui(ui, root, &api, driving, speech));
                    ctx.input(|i| i.viewport().close_requested())
                }
            },
        );
        if close {
            self.open = false;
            self.recording_since = None;
            self.break_hinted = false;
            if self.recording.take().is_some() {
                self.message.clear();
            }
            self.player = None;
        }
    }

    pub fn coach_voice_card(&mut self, ui: &mut egui::Ui, root: &Path, coach: usize, speech: Option<&Arc<Speech>>) {
        let name = ["Jack", "Carlo", "Fred"][coach.min(2)];
        style::header(ui, L::get("x.voice_per_coach"));
        style::text(ui, L::get_args("ui.coach.choose_voice", &[name.into()]), 10., 0x80);
        ui.add_space(4.);
        let lang = L::lang();
        ui.horizontal_wrapped(|ui| {
            let width = (ui.available_width() - 90.).max(80.);
            self.picker.combo(ui, root, &lang, coach, speech.map(Arc::as_ref), width, true);
            if style::button(ui, L::get("x.test_voice"), style::TEAL, egui::Color32::BLACK, 10., speech.is_some()).clicked() {
                if let Some(s) = speech {
                    let line = match name {
                        "Carlo" => "ui.voice.test_carlo",
                        "Fred" => "ui.voice.test_fred",
                        _ => "ui.voice.test_jack",
                    };
                    s.preview(&L::get(line), name, &lang, None);
                }
            }
        });
        self.picker.status(ui, coach, &lang);
    }
    /// The Voices & texts tab's "CUSTOM VOICE" card: open the Voice Lab, or import a Piper .onnx model of your own.
    pub fn custom_voice_card(&mut self, ui: &mut egui::Ui, root: &Path, api: &Arc<PitCrewApiClient>) {
        style::header(ui, L::get("x.custom_voice"));
        style::text(ui, L::get("ui.voicelab.open_hint"), 10., 0x80);
        ui.add_space(6.);
        if style::button(ui, L::get("ui.voicelab.open"), style::RED, egui::Color32::WHITE, 11., true).clicked() {
            self.open(ui.ctx(), api);
        }
        ui.add_space(10.);
        style::text(ui, L::get("x.import_your_own_piper_onnx_voice_model"), 9., 0x60);
        ui.add_space(2.);
        if style::grey(ui, L::get("x.select_onnx_file"), 9., true).clicked() {
            if let Some(file) = rfd::FileDialog::new()
                .set_title(L::get("ui.lang.select_voice_file"))
                .add_filter("Piper ONNX", &["onnx"])
                .pick_file()
            {
                self.import_status = match model::install(&file, &root.join("Voices")) {
                    Ok(path) => L::get_args(
                        "ui.lang.voice_imported",
                        &[path.file_stem().unwrap_or_default().to_string_lossy().into_owned().into()],
                    ),
                    Err(e) => L::get_args("ui.voice.import_unusable", &[e.to_string().into()]),
                };
            }
        }
        if !self.import_status.is_empty() {
            style::text(ui, self.import_status.clone(), 9., 0x60);
        }
    }

    pub fn ui(
        &mut self,
        ui: &mut egui::Ui,
        root: &Path,
        api: &Arc<PitCrewApiClient>,
        driving: bool,
        speech: Option<&Arc<Speech>>,
    ) {
        let mut folder = self.folder.clone().unwrap_or_else(|| root.join("VoiceLab"));
        if self.lang.is_empty() {
            self.lang = language(&L::lang()).0.into();
        }
        ui.heading(t("title"));
        let idle = self.pending.is_none() && self.preview.is_none() && !self.auto_resume;
        ui.add_enabled_ui(idle, |ui| {
            ui.horizontal_wrapped(|ui| {
                ui.label(t("language"));
                let old = self.lang.clone();
                egui::ComboBox::from_id_salt("lab-lang")
                    .selected_text(
                        crate::resources::LANGUAGES
                            .iter()
                            .find(|l| l.0 == self.lang)
                            .map_or("English", |l| l.1),
                    )
                    .show_ui(ui, |ui| {
                        for &(code, name) in crate::resources::LANGUAGES {
                            if dataset::LANGS.iter().any(|l| l.0 == code) {
                                ui.selectable_value(&mut self.lang, code.into(), name);
                            }
                        }
                    });
                if old != self.lang {
                    self.reset_project();
                }
                if ui.button(L::get("ui.linux.choose_folder")).clicked() {
                    if let Some(dir) = rfd::FileDialog::new().pick_folder() {
                        folder = dir;
                        self.folder = Some(folder.clone());
                        self.reset_project();
                    }
                }
            })
        });
        if self.project.is_none() {
            match Project::open(
                folder.join("projects").join(&self.lang),
                &self.lang,
                t("default_name"),
            ) {
                Ok(p) => {
                    self.auto_stop = record::auto_stop(&folder);
                    self.project = Some(p);
                }
                Err(e) => {
                    ui.label(e.to_string());
                    return;
                }
            }
        }
        let mut p = self.project.take().unwrap();
        let old_page = self.page;
        ui.horizontal_wrapped(|ui| {
            for (page, key) in [
                (Page::Start, "tab_start"),
                (Page::Record, "tab_record"),
                (Page::Train, "tab_train"),
                (Page::Use, "tab_use"),
                (Page::Share, "tab_share"),
                (Page::Community, "tab_community"),
            ] {
                ui.selectable_value(&mut self.page, page, t(key));
            }
        });
        if self.page != old_page {
            self.recording = None;
            self.take = None;
            self.player = None;
            self.editing = None;
            self.board.reset();
            self.confirm = None;
            self.message.clear();
        }
        ui.separator();
        egui::ScrollArea::vertical()
            .id_salt("voice-lab")
            .show(ui, |ui| {
                match self.page {
                    Page::Start => {
                        ui.heading(t("start_heading"));
                        ui.label(t("start_intro"));
                        ui.label(t("name_label"));
                        if ui
                            .add_enabled(
                                idle,
                                egui::TextEdit::singleline(&mut p.name).char_limit(64),
                            )
                            .changed()
                        {
                            if let Err(e) = p.save_meta() {
                                self.message = e.to_string();
                            }
                        }
                        ui.weak(t("name_hint"));
                        self.room_ui(ui, idle);
                        ui.label(t("mic_tips"));
                        ui.strong(t("check_heading"));
                        let installed = train::ready(&folder);
                        let suitable = self.pc_check.show(ui, &folder, installed);
                        ui.label(t(if installed {
                            "check_setup_done"
                        } else {
                            "check_setup_needed"
                        }));
                        if !installed && ui
                            .add_enabled(
                                idle && self.recording.is_none() && !driving && suitable,
                                egui::Button::new(t("setup_button")),
                            )
                            .clicked()
                        {
                            self.action(Action::Setup, &p, &folder, root);
                        }
                        ui.weak(p.dir.display().to_string());
                    }
                    Page::Record => self.record_ui(ui, &mut p, idle, &folder),
                    Page::Train => {
                        ui.heading(t("train_heading"));
                        ui.label(fmt(
                            "train_intro",
                            &[p.recorded.len().to_string(), MIN_TAKES.to_string()],
                        ));
                        let ready = train::ready(&folder);
                        let resume = train::checkpoint(&p.dir);
                        let training = self.job.as_ref().filter(|j| j.action == Action::Train);
                        let can_preview = idle || (training.is_some() && self.preview.is_none());
                        if !ready {
                            ui.label(t("train_need_setup"));
                        } else if p.recorded.len() < MIN_TAKES && !resume {
                            ui.label(fmt(
                                "train_need_takes",
                                &[(MIN_TAKES - p.recorded.len()).to_string()],
                            ));
                        } else {
                            self.progress.show(ui, &p.dir, training, self.auto_resume, resume);
                        }
                        ui.weak(t("train_tips"));
                        if ui
                            .add_enabled(
                                ready && idle && !driving && p.recorded.len() >= MIN_TAKES,
                                egui::Button::new(t(if resume {
                                    "train_resume"
                                } else {
                                    "train_start"
                                })),
                            )
                            .clicked()
                        {
                            self.action(Action::Train, &p, &folder, root);
                        }
                        if ui
                            .add_enabled(
                                ready && can_preview && resume && !driving,
                                egui::Button::new(t("listen_now")),
                            )
                            .clicked()
                        {
                            self.preview(&p, &folder);
                        }
                    }
                    Page::Use => {
                        ui.heading(t("use_heading"));
                        ui.label(t("use_intro"));
                        if self.job.as_ref().is_some_and(|j| j.action == Action::Train) {
                            ui.label(t("export_pause_first"));
                        }
                        if ui
                            .add_enabled(
                                idle && train::ready(&folder)
                                    && train::checkpoint(&p.dir)
                                    && !driving,
                                egui::Button::new(t("export_button")),
                            )
                            .clicked()
                        {
                            self.action(Action::Export, &p, &folder, root);
                        }
                        if let Some(path) = p.voice_id.as_deref()
                            .and_then(|id| board::installed(root, &p.lang, id))
                        {
                            ui.label(fmt("exported", std::slice::from_ref(&p.name)));
                            self.use_buttons(ui, root, &p.lang, &path, speech);
                        }
                        self.choices(ui, root, speech);
                    }
                    Page::Share | Page::Community => {
                        self.community_ui(ui, &p, api, &folder, root, idle, speech)
                    }
                }
                if let Some(j) = &self.job {
                    if self.page != Page::Train || j.action != Action::Train {
                        let status = j.status.lock().unwrap().clone();
                        let percent = status["percent"].as_f64().or_else(|| {
                            Some(status["step"].as_f64()? * 100. / status["total"].as_f64()?)
                        });
                        if let Some(n) = percent {
                            ui.add(
                                egui::ProgressBar::new((n / 100.).clamp(0., 1.) as f32)
                                    .show_percentage(),
                            );
                        } else {
                            ui.spinner();
                        }
                    }
                    if j.stop.load(Ordering::Acquire) {
                        ui.label(t("pausing"));
                    } else if ui.button(t("pause")).clicked() {
                        j.stop.store(true, Ordering::Release);
                        self.auto_resume = false;
                    }
                } else if self.pending.is_some() {
                    ui.spinner();
                }
                if !self.message.is_empty() {
                    ui.label(&self.message);
                }
            });
        self.project = Some(p);
        if self.recording.is_some()
            || self.player.is_some()
            || self.pending.is_some()
            || self.preview.is_some()
            || !idle
        {
            ui.ctx().request_repaint_after(Duration::from_millis(100));
        }
    }
    fn choices(&mut self, ui: &mut egui::Ui, root: &Path, speech: Option<&Arc<Speech>>) {
        ui.label(t("use_for"));
        let lang = self.lang.clone();
        for i in 0..3 {
            ui.horizontal_wrapped(|ui| {
                ui.label(["Jack", "Carlo", "Fred"][i]);
                self.picker.combo(ui, root, &lang, i, speech.map(Arc::as_ref), 260., false);
            });
        }
    }
}
impl Drop for VoiceLab {
    fn drop(&mut self) {
        if let Some(j) = &self.job {
            j.stop.store(true, Ordering::Release);
        }
    }
}
