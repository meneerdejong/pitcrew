mod models;
mod analysis;
mod profile;
use crate::account::look;
use eframe::egui::{self, Color32, RichText};
use pitcrew_services::ai::{AiChatService, AiModelCatalog, SystemProcessRunner};
use pitcrew_services::joins::texts::AppTexts;
use pitcrew_services::phrases::L;
use pitcrew_services::race::RaceDataSummarizer;
use pitcrew_services::storage::LocalTelemetryStore;
use std::path::PathBuf;
use std::rc::Rc;
use std::sync::{mpsc, Arc};
use std::thread;

pub struct AiPanel {
    profile: profile::Profile,
    models: models::Catalog,
    analysis:analysis::Analysis,
    vision:bool,
    pub cloud:crate::cloud_voice::Form,
    pub(crate) service: Arc<AiChatService>,
    file: PathBuf,
    provider: String,
    model: String,
    endpoint: String,
    key: String,
    persona: &'static str,
    question: String,
    waiting: Option<mpsc::Receiver<String>>,
    saved: Option<std::time::Instant>,
    error: Option<String>,
}

impl AiPanel {
    pub fn new(folder: PathBuf,speech:Option<Arc<pitcrew_services::audio::Speech>>) -> Self {
        let service = Arc::new(AiChatService::with(
            Arc::new(AppTexts),
            Arc::new(SystemProcessRunner),
        ));
        let file = folder.join("ai-settings.json");
        if let Some(path) = file.to_str() {
            service.load_settings(path);
        }
        let vision=crate::game_window::opted_in(&folder);
        let cloud=crate::cloud_voice::Form::new(service.clone(),folder,speech);
        Self {
            profile: Default::default(),
            models: Default::default(),
            analysis:Default::default(),
            vision,
            cloud,
            provider: service.provider(),
            model: service.model(),
            endpoint: service.ollama_url(),
            service,
            file,
            key: String::new(),
            persona: "Jack",
            question: String::new(),
            waiting: None,
            saved: None,
            error: None,
        }
    }

    fn persist(&mut self, changed_key: bool) {
        let before = (self.service.provider(), self.service.model());
        let key = changed_key.then_some(self.key.as_str());
        let local = self.provider == AiModelCatalog::OLLAMA;
        self.service.configure(
            &self.provider,
            key,
            local.then_some(&self.endpoint),
            local.then_some(&self.model),
            if !local && self.model == AiModelCatalog::default_model(&self.provider) {
                Some("")
            } else {
                Some(&self.model)
            },
        );
        if changed_key {
            self.models.invalidate();
            self.key.clear();
        }
        self.error = self
            .service
            .save_settings(&self.file.to_string_lossy(), self.service.loaded_coach_voices().as_ref())
            .err();
        if self.error.is_none() && before != (self.service.provider(), self.service.model()) {
            self.saved = Some(std::time::Instant::now());
        }
    }

    pub fn ui(&mut self, ui: &mut egui::Ui, store: &Arc<LocalTelemetryStore>) {
        if let Some(rx) = &self.waiting {
            match rx.try_recv() {
                Ok(answer) => {
                    // Successful answers are already in the service's persona history.
                    let saved = self
                        .service
                        .history(self.persona)
                        .last()
                        .is_some_and(|last| last.content == answer);
                    self.error = (!saved).then_some(answer);
                    self.waiting = None;
                }
                Err(mpsc::TryRecvError::Disconnected) => {
                    self.error = Some(L::get("ui.ai.analysis_failed"));
                    self.waiting = None;
                }
                Err(mpsc::TryRecvError::Empty) => (),
            }
        }
        look::columns(ui, |ui, column| {
            if column == 0 {
                self.settings_ui(ui);
            } else {
                self.actions_ui(ui, store);
            }
        });
    }

    fn save(&mut self) -> bool {
        self.error = self
            .service
            .save_settings(&self.file.to_string_lossy(), self.service.loaded_coach_voices().as_ref())
            .err();
        self.error.is_none()
    }

    /// The C# AI SETTINGS column: provider, key, Ollama address, model, the two AI uses while driving, the usage.
    fn settings_ui(&mut self, ui: &mut egui::Ui) {
        look::header(ui, L::get("x.ai_settings"), look::RED);
        let busy = self.waiting.is_some() || self.analysis.busy();
        ui.add_enabled_ui(!busy, |ui| {
            look::text(ui, L::get("x.ai_provider"), 10., 0x80);
            ui.add_space(2.);
            let choices = [
                ("none", L::get("x.none_rule_based_coach_only")),
                ("openai", "OpenAI (GPT)".into()),
                ("anthropic", "Anthropic (Claude)".into()),
                ("gemini", L::get("x.google_gemini")),
                ("openrouter", "OpenRouter".into()),
                (AiModelCatalog::CODEX, L::get("ui.ai.provider_codex")),
                (AiModelCatalog::ANTIGRAVITY, L::get("ui.ai.provider_antigravity")),
                ("ollama", L::get("ui.ai.provider_local")),
            ];
            let old = self.provider.clone();
            egui::ComboBox::from_id_salt("provider")
                .width(ui.available_width())
                .selected_text(
                    choices
                        .iter()
                        .find(|(id, _)| *id == self.provider)
                        .map_or(self.provider.as_str(), |(_, s)| s.as_str()),
                )
                .show_ui(ui, |ui| {
                    for (id, name) in &choices {
                        ui.selectable_value(&mut self.provider, id.to_string(), name);
                    }
                });
            if self.saved.is_some_and(|at| at.elapsed().as_secs() < 4) && self.error.is_none() && old == self.provider {
                let name = if self.provider == "none" {
                    L::get("ui.ai.provider_none")
                } else {
                    choices.iter().find(|(id, _)| *id == self.provider).map_or_else(||self.provider.clone(), |(_, label)| label.clone())
                };
                let model = self.service.model();
                let label = if model.is_empty() || self.provider == "none" {name} else {format!("{name} · {model}")};
                look::colored(ui, L::get_args("ui.ai.settings_saved", &[label.into()]), 10., look::TEAL);
            }
            if old != self.provider {
                self.key.clear();
                self.model = if self.provider == "ollama" {
                    self.service.ollama_model()
                } else {
                    AiModelCatalog::default_model(&self.provider).to_string()
                };
                self.persist(false);
            }
            if self.provider == "openrouter" {
                look::text(ui, L::get("ui.ai.openrouter_hint"), 9., 0x50);
            }
            ui.add_space(6.);
            look::text(ui, L::get("x.api_key"), 10., 0x80);
            ui.add_space(2.);
            let keyless = matches!(self.provider.as_str(), "ollama" | "none")
                || AiModelCatalog::is_cli(&self.provider);
            let response = ui.add_enabled(
                !keyless,
                look::field(&mut self.key).password(true).id(crate::desktop::vr_password_id(ui)),
            );
            if response.lost_focus() && !self.key.is_empty() {
                self.persist(true);
            }
            if !keyless && self.service.has_api_key() && self.key.is_empty() && self.service.provider() == self.provider {
                look::text(ui, L::get("ui.ai.key_stored"), 9., 0x50);
            }
            ui.add_space(6.);
            if self.provider == "ollama" {
                look::text(ui, L::get("ui.linux.ollama_url"), 10., 0x80);
                ui.add_space(2.);
                let response = ui.add(look::field(&mut self.endpoint));
                if response.changed() {
                    self.persist(false);
                }
                if response.lost_focus() {
                    self.models.invalidate();
                }
                ui.add_space(6.);
            }
            if self.provider != "none" {
                look::text(ui, L::get("ui.ai.model"), 10., 0x80);
                ui.add_space(2.);
                if self.models.ui(ui, &self.service, &mut self.model) {
                    self.persist(false);
                }
            }
        });
        // PitCrew RUST: Gemini may look at the game window.
        if self.provider == "gemini"
            && ui
                .checkbox(&mut self.vision, white(L::get("ui.ai.gemini_game_window"), 10.))
                .changed()
        {
            if let Some(root) = self.file.parent() {
                if let Err(e) = crate::game_window::set_opt_in(root, self.vision) {
                    self.vision = !self.vision;
                    self.error = Some(e.to_string());
                }
            }
        }
        let hint = |ui: &mut egui::Ui, key: &str| {
            ui.horizontal(|ui| {
                ui.add_space(20.);
                ui.set_max_width(280.);
                look::text(ui, L::get(key), 9., 0x50);
            });
            ui.add_space(4.);
        };
        let mut calm = self.service.calm_lines();
        if ui.checkbox(&mut calm, white(L::get("ui.ai.calm_lines"), 10.)).changed() {
            self.service.set_calm_lines(calm);
            if !self.save() {
                self.service.set_calm_lines(!calm);
            }
        }
        hint(ui, "ui.ai.calm_lines_hint");
        let mut radio = self.service.talk_back_ai();
        if ui.checkbox(&mut radio, white(L::get("ui.ai.talkback_ai"), 10.)).changed() {
            self.service.set_talk_back_ai(radio);
            if !self.save() {
                self.service.set_talk_back_ai(!radio);
            }
        }
        hint(ui, "ui.ai.talkback_ai_hint");
        let usage = self.service.usage();
        ui.scope(|ui| {
            ui.set_max_width(280.);
            look::text(
                ui,
                if usage.requests() == 0 {
                    L::get("ui.ai.usage_none")
                } else {
                    L::get_args(
                        "ui.ai.usage",
                        &[usage.requests().into(), usage.tokens_in().into(), usage.tokens_out().into()],
                    )
                },
                9.,
                0x50,
            );
        });
        if let Some(error) = &self.error {
            look::colored(ui, error, 10., look::CORAL);
        }
    }

    /// The C# AI ACTIONS column: the direct analysis, then the cloud voices. PitCrew RUST adds a chat with the
    /// coaches between them.
    fn actions_ui(&mut self, ui: &mut egui::Ui, store: &Arc<LocalTelemetryStore>) {
        look::header(ui, L::get("x.ai_actions"), look::RED);
        self.profile.refresh(store);
        ui.add_enabled_ui(self.waiting.is_none(), |ui| {
            self.analysis.ui(ui, store, &self.service, &self.profile);
        });
        self.profile.ui(ui, store, self.service.is_configured());
        if self.provider != "none" {
            self.chat_ui(ui, store);
        }
        look::rule(ui, 12., 12.);
        look::header(ui, L::get("x.tts_engine"), look::RED);
        self.cloud.ui(ui);
        ui.add_space(6.);
        ui.label(
            RichText::new(L::get("x.piper_settings_are_under_coach_settings"))
                .size(9.)
                .italics()
                .color(look::white(0x50)),
        );
    }

    fn chat_ui(&mut self, ui: &mut egui::Ui, store: &Arc<LocalTelemetryStore>) {
        let busy = self.waiting.is_some() || self.analysis.busy();
        ui.add_space(8.);
        ui.horizontal(|ui| {
            for who in profile::COACHES {
                ui.add_enabled_ui(!busy, |ui| {
                    ui.selectable_value(&mut self.persona, who, RichText::new(who).size(10.));
                });
            }
        });
        egui::ScrollArea::vertical()
            .id_salt("ai_chat")
            .max_height(155.0)
            .stick_to_bottom(true)
            .show(ui, |ui| {
                for turn in self.service.history(self.persona) {
                    if turn.role == "assistant" {
                        ui.label(RichText::new(self.persona).size(10.).strong().color(look::TEAL));
                    }
                    let text = if turn.role == "user" && turn.content.ends_with(pitcrew_services::ai::CoachTools::PLAN_INSTRUCTION) {
                        L::get("x.direct_ai_analysis")
                    } else {
                        turn.content
                    };
                    look::text(ui, text, 10., 0xCC);
                }
            });
        ui.horizontal(|ui| {
            let width = (ui.available_width() - 70.).max(80.);
            let field = ui.add(look::field(&mut self.question).desired_width(width));
            let enter = field.lost_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter));
            let enabled = !busy && self.service.is_configured() && !self.question.trim().is_empty();
            let send = ui
                .add_enabled_ui(enabled, |ui| look::button(ui, L::get("x.send"), look::RED, Color32::WHITE))
                .inner
                .clicked();
            if send || (enter && enabled) {
                self.error = None;
                let message = std::mem::take(&mut self.question);
                let service = self.service.clone();
                let store = store.clone();
                let persona = self.persona;
                let context = self.profile.context(persona);
                let lang = L::lang();
                let (tx, rx) = mpsc::sync_channel(1);
                self.waiting = Some(rx);
                thread::spawn(move || {
                    let summary = context.unwrap_or_else(|| RaceDataSummarizer::new(store, Rc::new(AppTexts)).get_persona_context(persona));
                    let _ = tx.send(service.chat(persona, &message, Some(&summary), Some(&lang)));
                });
            }
            if self.waiting.is_some() {
                ui.spinner();
            }
        });
    }
}

fn white(text: String, size: f32) -> RichText {
    RichText::new(text).size(size).color(Color32::WHITE)
}
