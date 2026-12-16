//! Coach Beheer, the settings tab "Voices & texts" (MainWindow.xaml "TAB 3: Coach Beheer"): one bar with the coach on
//! the left (Jack, Carlo, Fred) and what of him on the right (TTS voice, response templates, system prompt, the night's
//! proposals), the chosen part below it and the save status at the bottom. The TTS part's language card is here; its
//! voice and own-voice cards are the Voice Lab's (`voice_lab.rs`).
mod data;
mod night;
pub(crate) mod packs;
pub(crate) mod prompt;
mod proposal_ui;
mod review;
mod templates;
pub(crate) mod updates;
#[cfg(test)]
mod tests;
use crate::coach_controls::style;
use eframe::egui::{self, Color32, RichText};
use pitcrew_services::{
    ai::AiChatService,
    analysis::NightProposalSet,
    api::PitCrewApiClient,
    audio::Speech,
    phrases::{ResponseManager, L},
    storage::LocalTelemetryStore,
};
use std::{
    collections::BTreeMap,
    path::PathBuf,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc, Mutex,
    },
    thread::JoinHandle,
    time::{Duration, Instant},
};

/// The sub-tabs in the C# order of the bar (CoachSubTts, CoachSubResponses, CoachSubPrompt, CoachSubProposals).
#[derive(Clone, Copy, PartialEq, Eq)]
pub enum Page {
    Tts,
    Texts,
    Prompt,
    Night,
}
/// The languages the server has packs for (MainWindow.xaml.cs ServerPackLanguages); the others are complete in the app.
const SERVER_PACKS: [&str; 5] = ["nl", "de", "fr", "es", "it"];
struct Download {
    lang: String,
    cancel: Arc<AtomicBool>,
    progress: Arc<Mutex<(i32, String)>>,
    task: JoinHandle<data::Result<bool>>,
}
pub struct Management {
    /// A language the user chose in the language card: the desktop switches the app to it.
    pub activate: Option<String>,
    updates: updates::Updates,
    review: Option<review::Batch>,
    submission: Option<(Arc<AtomicBool>, JoinHandle<data::Result<usize>>)>,
    profile: PathBuf,
    page: Page,
    coach: String,
    lang: String,
    lang_picked: bool,
    trigger: String,
    query: String,
    draft: String,
    catalogue: Option<Arc<templates::Catalogue>>,
    focus_line: Option<usize>,
    edited: Option<Instant>,
    drafts: BTreeMap<String, String>,
    status: String,
    pack_status: String,
    nights: Option<(PathBuf, Vec<NightProposalSet>)>,
    choices: data::Decisions,
    install: Option<Download>,
    confirm_delete: bool,
    pack_info: Vec<(String, i32, Option<String>, i32)>,
    prompt: prompt::Prompt,
}
impl Management {
    pub fn new(profile: PathBuf, store: &LocalTelemetryStore, r: &ResponseManager) -> Self {
        data::load(store, r);
        let mut s = Self {
            activate: None,
            updates: Default::default(),
            review: None,
            submission: None,
            profile,
            page: Page::Tts,
            coach: "Jack".into(),
            lang: r.current_language(),
            lang_picked: false,
            trigger: String::new(),
            query: String::new(),
            draft: String::new(),
            catalogue: None,
            focus_line: None,
            edited: None,
            drafts: store
                .get_coach_setting("ui_coach_drafts")
                .ok()
                .flatten()
                .and_then(|v| serde_json::from_str(&v).ok())
                .unwrap_or_default(),
            status: String::new(),
            pack_status: String::new(),
            nights: None,
            choices: Default::default(),
            install: None,
            confirm_delete: false,
            pack_info: store.get_cached_language_packs().unwrap_or_default(),
            prompt: Default::default(),
        };
        s.select(r);
        s
    }
    pub fn finish_edits(&mut self, store: &LocalTelemetryStore, r: &ResponseManager) {
        self.flush(store, r);
    }
    /// The coach the bar has chosen (0 Jack, 1 Carlo, 2 Fred).
    pub fn coach_index(&self) -> usize {
        data::COACHES.iter().position(|c| *c == self.coach).unwrap_or(0)
    }
    pub fn page(&self) -> Page {
        self.page
    }
    fn draft_key(&self) -> String {
        format!("{}/{}/{}", self.coach, self.lang, self.trigger)
    }
    fn select(&mut self, r: &ResponseManager) {
        let triggers = r.get_trigger_types(&self.coach);
        if !triggers.contains(&self.trigger) {
            self.trigger = triggers.first().cloned().unwrap_or_default();
        }
        self.catalogue = None;
        self.load_draft(r);
    }
    fn load_draft(&mut self, r: &ResponseManager) {
        self.focus_line = None;
        self.draft = self
            .drafts
            .get(&self.draft_key())
            .cloned()
            .unwrap_or_else(|| data::effective(r, &self.coach, &self.lang, &self.trigger).join("\n"));
    }
    fn flush(&mut self, store: &LocalTelemetryStore, r: &ResponseManager) {
        if self.edited.take().is_none() {
            return;
        }
        let key = self.draft_key();
        match data::set(store, r, &self.coach, &self.lang, &self.trigger, &self.draft) {
            Ok(true) => {
                self.catalogue = None;
                self.drafts.remove(&key);
                self.status = L::get("ui.coach.saved_local");
            }
            result => {
                self.drafts.insert(key, self.draft.clone());
                self.status = result
                    .err()
                    .unwrap_or_else(|| L::get_args("ui.coach.responses_refused", &[(&self.trigger).into()]));
            }
        }
        if let Err(e) = store.save_coach_setting("ui_coach_drafts", &serde_json::to_string(&self.drafts).expect("strings")) {
            self.status = e.to_string();
        }
    }
    pub fn tick(&mut self, store: &LocalTelemetryStore, r: &ResponseManager, active: &packs::Active, changing: bool) -> bool {
        if changing || self.edited.is_some_and(|t| t.elapsed() >= Duration::from_millis(600)) {
            self.flush(store, r);
        }
        if let Some((flag, task)) = &self.submission {
            if changing {
                flag.store(true, Ordering::Release);
            }
            if task.is_finished() {
                let (_, task) = self.submission.take().unwrap();
                self.status = match task.join() {
                    Ok(Ok(n)) => {
                        self.review = None;
                        L::get_args("ui.coach.responses_submitted", &[n.into()])
                    }
                    Ok(Err(e)) => e,
                    Err(_) => L::get("ui.coach.review_failed"),
                };
            } else if changing {
                return false;
            }
        }
        if let Some(job) = &self.install {
            if changing {
                job.cancel.store(true, Ordering::Release);
            }
            if !job.task.is_finished() {
                return !changing;
            }
            let job = self.install.take().unwrap();
            self.pack_status = match job.task.join() {
                Ok(Ok(true)) => {
                    packs::refresh(active, &self.profile, store, r);
                    self.pack_info = store.get_cached_language_packs().unwrap_or_default();
                    L::get_args("ui.lang.activated", &[language_name(&job.lang).into()])
                }
                _ if job.cancel.load(Ordering::Acquire) => L::get("ui.lang.install_cancelled"),
                Ok(Err(e)) => L::get_args("ui.lang.error", &[e.into()]),
                _ => L::get("ui.lang.pack_download_failed"),
            };
        }
        true
    }
    /// The bar: the coach chips, a rule, the sub-tab chips and the status line (C# Grid.Row 0 of TabContent3).
    fn bar(&mut self, ui: &mut egui::Ui, store: &LocalTelemetryStore, r: &ResponseManager, ai: &AiChatService) {
        let mut coach = self.coach.clone();
        let mut page = self.page;
        // The badge belongs to the whole coach bar. Load the two sources once before the page is opened.
        if self.nights.is_none() {
            self.reload_nights(store);
        }
        ui.horizontal_wrapped(|ui| {
            ui.spacing_mut().item_spacing.x = 4.;
            for (name, icon) in [("Jack", "🏎"), ("Carlo", "🔧"), ("Fred", "🎙")] {
                if style::chip(ui, format!("{icon} {name}"), coach == name, style::tint(style::TEAL, 0x30), 11., (12, 6)) {
                    coach = name.to_owned();
                }
            }
            ui.add_space(8.);
            let (rect, _) = ui.allocate_exact_size(egui::vec2(1., 22.), egui::Sense::hover());
            ui.painter().rect_filled(rect, 0., style::white(0x30));
            ui.add_space(8.);
            for (p, key) in [
                (Page::Tts, "x.tts_voice"),
                (Page::Texts, "x.response_templates"),
                (Page::Prompt, "x.system_prompt"),
                (Page::Night, "x.night_proposals"),
            ] {
                let caption = if p == Page::Night { self.proposals_label() } else { L::get(key) };
                if style::chip(ui, caption, page == p, style::tint(style::RED, 0x30), 10., (10, 5)) {
                    page = p;
                }
            }
        });
        ui.add_space(10.);
        if page != self.page || coach != self.coach {
            self.flush(store, r);
            if let Some(s) = self.prompt.flush(store, ai) {
                self.status = s;
            }
            if page == Page::Texts && !self.lang_picked {
                self.lang = r.current_language();
            }
            if page != self.page {
                self.status.clear();
                if page == Page::Night {
                    // A new file may have arrived while another page was open.
                    self.nights = None;
                }
            }
            self.page = page;
            if coach != self.coach || page == Page::Texts {
                self.coach = coach;
                self.select(r);
            }
        }
    }
    /// The page minus the TTS cards, which the desktop lays out with the Voice Lab's (see `settings/voices.rs`).
    pub fn ui(
        &mut self,
        ui: &mut egui::Ui,
        store: &Arc<LocalTelemetryStore>,
        r: &ResponseManager,
        speech: Option<&Arc<Speech>>,
        api: &Arc<PitCrewApiClient>,
        ai: &AiChatService,
    ) {
        self.prompt.sync(store, ai);
        self.bar(ui, store, r, ai);
        match self.page {
            Page::Tts => {}
            Page::Texts => {
                self.texts(ui, store, r, speech);
                self.review_controls(ui, store, r, api);
            }
            Page::Prompt => {
                let coach = self.coach.clone();
                self.prompt.ui(ui, store, ai, &coach, &mut self.status);
            }
            Page::Night => {
                style::text(ui, L::get("ui.coach.proposals_intro"), 11., 0xB0);
                ui.add_space(6.);
                self.proposals(ui, store, r, speech);
            }
        }
    }
    /// The save status under the page (C# CoachSaveStatus), teal.
    pub fn status_ui(&self, ui: &mut egui::Ui) {
        if !self.status.is_empty() {
            ui.add_space(8.);
            style::colored(ui, self.status.clone(), 10., style::TEAL);
        }
    }
    fn preview(&mut self, speech: Option<&Arc<Speech>>, store: &LocalTelemetryStore, coach: &str, lang: &str, trigger: &str, text: &str) {
        if let Some(s) = speech {
            let path = packs::recording(&self.profile, store, lang, coach, trigger, text);
            s.preview(text, coach, lang, path.as_deref());
        }
    }
    /// Response templates: the language buttons, the search, then the chosen trigger's lines.
    fn texts(&mut self, ui: &mut egui::Ui, store: &LocalTelemetryStore, r: &ResponseManager, speech: Option<&Arc<Speech>>) {
        let mut lang = self.lang.clone();
        ui.horizontal_wrapped(|ui| {
            ui.spacing_mut().item_spacing.x = 3.;
            for code in prompt::LANGS {
                if style::chip(ui, code.to_uppercase(), lang == code, style::tint(style::RED, 0x30), 9., (8, 4)) {
                    lang = code.to_owned();
                }
            }
        });
        if lang != self.lang {
            self.flush(store, r);
            self.lang = lang;
            self.lang_picked = true;
            self.select(r);
            self.status.clear();
        }
        ui.add_space(4.);
        ui.add(
            egui::TextEdit::singleline(&mut self.query)
                .hint_text(RichText::new(L::get("x.search_templates")).color(style::white(0x60)))
                .font(egui::FontId::proportional(11.))
                .desired_width(f32::INFINITY),
        );
        ui.add_space(4.);
        self.editor(ui,store,r,speech);
    }
    fn review_controls(&mut self, ui: &mut egui::Ui, store: &LocalTelemetryStore, r: &ResponseManager, api: &Arc<PitCrewApiClient>) {
        ui.add_space(6.);
        if self.submission.is_some() {
            ui.spinner();
            return;
        }
        if style::grey(ui, L::get("x.sync_responses"), 10., api.is_logged_in() && !self.updates.busy())
            .on_disabled_hover_text(L::get(if api.is_logged_in() { "ui.coach.syncing_responses" } else { "ui.coach.login_to_sync" }))
            .clicked()
        {
            self.flush(store, r);
            self.request_updates(r, api, self.lang.clone(), true);
        }
        ui.add_space(4.);
        if style::grey(ui, L::get("ui.coach.review_prepare"), 10., api.is_logged_in())
            .on_disabled_hover_text(L::get("ui.coach.login_to_sync"))
            .clicked()
        {
            self.flush(store, r);
            if self.drafts.is_empty() {
                match review::prepare(&self.profile, store, r) {
                    Ok(batch) => {
                        self.review = batch;
                        self.status = L::get(if self.review.is_some() { "ui.coach.review_preview" } else { "ui.coach.review_none" });
                    }
                    Err(e) => self.status = e,
                }
            } else {
                self.status = L::get_args("ui.coach.responses_refused", &[(&self.trigger).into()]);
            }
        }
        let Some(batch) = &self.review else { return };
        egui::ScrollArea::vertical().id_salt("review_lines").max_height(160.).show_rows(ui, 20., batch.lines.len(), |ui, range| {
            for row in &batch.lines[range] {
                style::text(ui, format!("{} · {} · {} · {}", row.coach, row.lang, row.trigger_type, row.response_text), 10., 0xC0);
            }
        });
        let id = batch.id.clone();
        ui.horizontal_wrapped(|ui| {
            if style::grey(ui, L::get("ui.coach.review_cancel"), 10., true).clicked() {
                match review::discard(&self.profile, &id) {
                    Ok(true) => {
                        self.review = None;
                        self.status = L::get("ui.coach.review_cancelled");
                    }
                    Ok(false) => self.status = L::get("ui.coach.review_cannot_cancel"),
                    Err(e) => self.status = e,
                }
                return;
            }
            if style::button(ui, L::get("ui.coach.review_send"), style::RED, Color32::WHITE, 10., api.is_logged_in()).clicked() {
                let flag = Arc::new(AtomicBool::new(false));
                let cancel = flag.clone();
                let dir = self.profile.clone();
                let api = api.clone();
                self.submission = Some((flag, std::thread::spawn(move || review::submit(&dir, &id, &api, &cancel))));
            }
        });
    }
    /// The TTS part's first card (C#: the coaching language and its voice pack): the language combo switches the app at
    /// once; the pack (the server's translations) is a download on top of it, with a delete once it is there.
    pub fn language_card(&mut self, ui: &mut egui::Ui, store: &Arc<LocalTelemetryStore>, r: &ResponseManager, api: &Arc<PitCrewApiClient>, active: &packs::Active) {
        style::header(ui, L::get("x.language"));
        let current = L::lang();
        let mut lang = current.clone();
        style::combo("coaching-language", language_name(&current), ui.available_width()).show_ui(ui, |ui| {
            for (code, name) in crate::resources::LANGUAGES {
                ui.selectable_value(&mut lang, code.to_string(), *name);
            }
        });
        if lang != current {
            self.activate = Some(lang.clone());
            self.pack_status.clear();
            self.confirm_delete = false;
        }
        ui.add_space(6.);
        style::text(ui, L::get("ui.lang.voice_default"), 10., 0x80);
        let installed = self.pack_info.iter().find(|p| p.0 == lang).cloned();
        let server = SERVER_PACKS.contains(&lang.as_str());
        let info = if lang == "en" {
            L::get("ui.lang.english_default")
        } else if !server {
            L::get("ui.lang.pack_builtin")
        } else if let Some((_, v, _, n)) = &installed {
            L::get_args("ui.lang.pack_installed_detail", &[(*v).into(), (*n).into()])
        } else {
            L::get("ui.lang.pack_not_installed")
        };
        style::colored(ui, info, 10., style::TEAL);
        ui.add_space(6.);
        if let Some(d) = &self.install {
            let (percent, message) = d.progress.lock().unwrap_or_else(std::sync::PoisonError::into_inner).clone();
            ui.add(egui::ProgressBar::new((percent.clamp(0, 100) as f32) / 100.).desired_height(6.).fill(style::TEAL));
            style::text(ui, message, 9., 0x60);
            if style::grey(ui, L::get("x.cancel"), 10., true).clicked() {
                d.cancel.store(true, Ordering::Release);
            }
            ui.ctx().request_repaint_after(Duration::from_millis(200));
            return;
        }
        ui.horizontal_wrapped(|ui| {
            if lang != "en" && server && installed.is_none() && style::button(ui, L::get("ui.lang.download_pack"), style::PURPLE, Color32::WHITE, 10., true).clicked() {
                if api.is_logged_in() {
                    let cancel = Arc::new(AtomicBool::new(false));
                    let c = cancel.clone();
                    let progress = Arc::new(Mutex::new((0, L::get("ui.lang.downloading_pack"))));
                    let report = progress.clone();
                    let store = store.clone();
                    let api = api.clone();
                    let code = lang.clone();
                    let dir = self.profile.clone();
                    let task = std::thread::spawn(move || {
                        packs::install(&dir, &store, &code, &api, &c, &mut |percent, message| {
                            *report.lock().unwrap_or_else(std::sync::PoisonError::into_inner) = (percent, message.to_owned())
                        })
                    });
                    self.install = Some(Download { lang: lang.clone(), cancel, progress, task });
                    self.pack_status.clear();
                } else {
                    self.pack_status = L::get("ui.lang.login_for_pack");
                }
            }
            if installed.is_some() && lang != "en" {
                if self.confirm_delete {
                    if style::button(ui, L::get("x.delete"), style::RED, Color32::WHITE, 10., true).clicked() {
                        self.pack_status = match packs::delete(&self.profile, store, &lang) {
                            Ok(()) => {
                                packs::refresh(active, &self.profile, store, r);
                                self.pack_info = store.get_cached_language_packs().unwrap_or_default();
                                L::get_args("ui.lang.deleted_kept", &[language_name(&lang).into()])
                            }
                            Err(e) => L::get_args("ui.lang.error", &[e.into()]),
                        };
                        self.confirm_delete = false;
                    }
                    if style::grey(ui, L::get("x.cancel"), 10., true).clicked() {
                        self.confirm_delete = false;
                    }
                } else if style::grey(ui, L::get("x.delete"), 10., true).clicked() {
                    self.confirm_delete = true;
                }
            }
        });
        if self.confirm_delete {
            style::text(ui, L::get_args("ui.lang.delete_confirm", &[language_name(&lang).into()]), 9., 0xC0);
        }
        if !self.pack_status.is_empty() {
            style::text(ui, self.pack_status.clone(), 9., 0x60);
        }
    }
}
/// A language's own name ("Nederlands"), as the language combo shows it.
fn language_name(code: &str) -> String {
    crate::resources::LANGUAGES.iter().find(|(c, _)| *c == code).map_or_else(|| code.to_owned(), |(_, n)| (*n).to_owned())
}
impl Drop for Management {
    fn drop(&mut self) {
        if let Some((c, t)) = self.submission.take() {
            c.store(true, Ordering::Release);
            let _ = t.join();
        }
        if let Some(d) = self.install.take() {
            d.cancel.store(true, Ordering::Release);
            let _ = d.task.join();
        }
    }
}
