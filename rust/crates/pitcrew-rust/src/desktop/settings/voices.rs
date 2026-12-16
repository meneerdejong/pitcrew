//! TAB 3: Voices & texts (MainWindow.xaml "TAB 3: Coach Beheer"): the bar with the coach and the sub-tabs, then the
//! chosen part. The TTS part is three cards side by side: the language and its pack, the chosen coach's voice, your own
//! voice (the Voice Lab is its own window in the C#, VoiceLabWindow, and here too). The save status is at the bottom.
use super::*;
use crate::coach_controls::style;
use crate::coach_management::Page;

impl Desktop {
    pub(in crate::desktop) fn settings_voices(&mut self, ui: &mut egui::Ui) {
        self.management.ui(ui, &self.store, &self.responses, self.speech.as_ref(), &self.account.api, &self.ai.service);
        if self.management.page() == Page::Tts {
            let coach = self.management.coach_index();
            style::ruled_columns(ui, 3, false, |cols| {
                let [language, voice, own] = cols else { return };
                style::card(language, (12, 10), |ui| {
                    self.management.language_card(ui, &self.store, &self.responses, &self.account.api, &self.worker.packs)
                });
                style::card(voice, (12, 10), |ui| {
                    self.voice_lab.coach_voice_card(ui, &self.root, coach, self.speech.as_ref());
                    self.sound.voice_controls(ui, coach);
                });
                style::card(own, (12, 10), |ui| self.voice_lab.custom_voice_card(ui, &self.root, &self.account.api));
            });
            ui.add_space(8.);
            ui.label(RichText::new(L::get("x.cloud_tts_elevenlabs_custom_api_settings")).size(9.).italics().color(style::white(0x50)));
        }
        self.management.status_ui(ui);
        if let Some(lang) = self.management.activate.take() {
            self.switch_language(&lang);
        }
        if let Some(error) = &self.error {
            style::colored(ui, error.clone(), 9., RED);
        }
    }

    /// Switch the app to another language: the interface, the coaches' texts, the voices, the language pack, the AI's
    /// prompts (C# CoachingLang_Changed).
    fn switch_language(&mut self, lang: &str) {
        match resources::set_language(&self.root, lang, &self.responses) {
            Ok(()) => {
                if let Some(s) = &self.speech {
                    s.set_language(lang);
                }
                crate::coach_management::packs::refresh(&self.worker.packs, &profile_root(&self.root, self.profile), &self.store, &self.responses);
                self.sessions.reload_text();
                self.error = None;
            }
            Err(e) => self.error = Some(e.to_string()),
        }
    }
}
