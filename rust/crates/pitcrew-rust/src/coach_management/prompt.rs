//! The "System prompt" sub-tab of Coach Beheer (MainWindow.xaml CoachPromptPanel, MainWindow.xaml.cs LoadPromptForLanguage,
//! SaveCoachPromptIfChanged, CoachPromptReset_Click): per coach and language the prompt the AI chat starts from. The
//! user's own is kept under `{coach}_system_prompt` (Dutch) or `{coach}_system_prompt_{lang}`, only when it differs
//! from the default; empty means the default.
use super::*;
use crate::coach_controls::style;
use pitcrew_services::ai::AiChatService;

/// The C# order of the language buttons.
pub(super) const LANGS: [&str; 11] = ["nl", "en", "de", "fr", "es", "it", "pl", "ko", "ru", "pt", "ja"];

pub(super) fn key(coach: &str, lang: &str) -> String {
    let persona = coach.to_lowercase();
    if lang == "nl" {
        format!("{persona}_system_prompt")
    } else {
        format!("{persona}_system_prompt_{lang}")
    }
}
fn stored(store: &LocalTelemetryStore, coach: &str, lang: &str) -> String {
    store.get_coach_setting(&key(coach, lang)).ok().flatten().unwrap_or_default()
}
/// Give the AI the user's own prompts of this language (C# LoadCustomPromptsForLanguage): empty restores the default.
pub fn apply(store: &LocalTelemetryStore, ai: &AiChatService, lang: &str) {
    for coach in data::COACHES {
        ai.set_custom_prompt(coach, &stored(store, coach, lang));
    }
}

#[derive(Default)]
pub(super) struct Prompt {
    lang: String,
    text: String,
    /// The coach, language and text the box was filled with: only a change from it is saved.
    shown: Option<(String, String, String)>,
    source: String,
    /// The language whose prompts were last given to the AI.
    applied: String,
}
impl Prompt {
    fn load(&mut self, store: &LocalTelemetryStore, ai: &AiChatService, coach: &str) {
        if self.lang.is_empty() {
            self.lang = L::lang();
        }
        let custom = stored(store, coach, &self.lang);
        let upper = self.lang.to_uppercase();
        if custom.is_empty() {
            self.text = ai.get_default_prompt_in(coach, &self.lang);
            self.source = L::get_args(
                if self.text.is_empty() { "ui.coach.prompt_source_none" } else { "ui.coach.prompt_source_default" },
                &[upper.into()],
            );
        } else {
            self.text = custom;
            self.source = L::get_args("ui.coach.prompt_source_custom", &[upper.into()]);
        }
        self.shown = Some((coach.to_owned(), self.lang.clone(), self.text.clone()));
    }
    /// Keep the prompt in the box when it changed (the AutoSave of the C#). Returns the status line, if any.
    pub(super) fn flush(&mut self, store: &LocalTelemetryStore, ai: &AiChatService) -> Option<String> {
        let (coach, lang, before) = self.shown.clone()?;
        if before == self.text {
            return None;
        }
        self.shown = Some((coach.clone(), lang.clone(), self.text.clone()));
        let default = ai.get_default_prompt_in(&coach, &lang);
        let custom = self.text != default && !self.text.is_empty();
        let value = if custom { self.text.as_str() } else { "" };
        if stored(store, &coach, &lang) == value {
            return None;
        }
        if let Err(e) = store.save_coach_setting(&key(&coach, &lang), value) {
            return Some(L::get_args("ui.coach.save_error", &[e.to_string().into()]));
        }
        if lang == L::lang() {
            ai.set_custom_prompt(&coach, value);
        }
        self.source = L::get_args(
            if custom { "ui.coach.prompt_source_custom" } else { "ui.coach.prompt_source_default" },
            &[lang.to_uppercase().into()],
        );
        Some(L::get("ui.coach.saved_local"))
    }
    /// The AI has the prompts of the app's language (once per language, and after a change of it).
    pub(super) fn sync(&mut self, store: &LocalTelemetryStore, ai: &AiChatService) {
        let lang = L::lang();
        if self.applied != lang {
            apply(store, ai, &lang);
            self.applied = lang;
        }
    }
    pub(super) fn ui(&mut self, ui: &mut egui::Ui, store: &LocalTelemetryStore, ai: &AiChatService, coach: &str, status: &mut String) {
        if self.shown.as_ref().is_none_or(|(c, l, _)| c != coach || *l != self.lang) {
            if let Some(s) = self.flush(store, ai) {
                *status = s;
            }
            self.load(store, ai, coach);
        }
        ui.horizontal(|ui| {
            style::header(ui, L::get("x.system_prompt_2"));
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                style::text(ui, L::get_args("ui.coach.char_count", &[self.text.chars().count().into()]), 9., 0x50);
                ui.add_space(8.);
                style::text(ui, self.source.clone(), 9., 0x50);
            });
        });
        let mut lang = self.lang.clone();
        ui.horizontal_wrapped(|ui| {
            ui.spacing_mut().item_spacing.x = 3.;
            for code in LANGS {
                if style::chip(ui, code.to_uppercase(), lang == code, style::tint(style::RED, 0x30), 9., (8, 4)) {
                    lang = code.to_owned();
                }
            }
        });
        if lang != self.lang {
            if let Some(s) = self.flush(store, ai) {
                *status = s;
            }
            self.lang = lang;
            self.load(store, ai, coach);
        }
        ui.add_space(4.);
        let edit = egui::Frame::new().fill(style::white(0x15)).inner_margin(egui::Margin::symmetric(10, 8)).show(ui, |ui| {
            egui::ScrollArea::vertical().id_salt("coach-prompt").max_height(200.).show(ui, |ui| {
                ui.add(
                    egui::TextEdit::multiline(&mut self.text)
                        .frame(false)
                        .font(egui::FontId::proportional(11.))
                        .desired_rows(7)
                        .desired_width(f32::INFINITY),
                )
            })
            .inner
        });
        if edit.inner.lost_focus() {
            if let Some(s) = self.flush(store, ai) {
                *status = s;
            }
        }
        ui.add_space(6.);
        if style::button(ui, L::get("x.reset_to_default"), style::white(0x40), style::white(0xAA), 9., true).clicked() {
            match store.save_coach_setting(&key(coach, &self.lang), "") {
                Ok(()) => {
                    if self.lang == L::lang() {
                        ai.set_custom_prompt(coach, "");
                    }
                    self.load(store, ai, coach);
                    *status = L::get("ui.coach.reset_default");
                }
                Err(e) => *status = L::get_args("ui.coach.save_error", &[e.to_string().into()]),
            }
        }
    }
}
