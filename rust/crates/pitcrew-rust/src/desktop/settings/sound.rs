//! TAB 4: Sound (MainWindow.xaml "TAB 4: Sound (the coaches' voices out, voice chat in and out)"): three columns with a
//! rule between them. TTS SETTINGS (the voice coach on or off, its volume and output, the game sound lower while a coach
//! speaks), VOICE CHAT AUDIO (microphone, speaker, volumes), WHERE YOUR VOICE GOES (the talk routes, the speech model,
//! the buttons, "Hey Jack" and the voice notes).
use super::*;
use crate::coach_controls::style;

impl Desktop {
    pub(in crate::desktop) fn settings_sound(&mut self, ui: &mut egui::Ui) {
        let session = self.worker.snapshot.lock().unwrap_or_else(std::sync::PoisonError::into_inner).session_id;
        let profile = profile_root(&self.root, self.profile);
        style::ruled_columns(ui, 3, true, |cols| {
            let [tts, chat, route] = cols else { return };
            tts.add_space(0.);
            style::header(tts, L::get("x.tts_settings"));
            self.tts_switch(tts);
            tts.add_space(4.);
            self.sound.tts_ui(tts);
            self.ducker.ui(tts);

            style::header(chat, L::get("x.voice_chat_audio"));
            self.voice.audio_controls(chat, &self.store);
            let idle = !self.voice.transmitting() && !self.voice.microphone_busy()
                && !self.radio.microphone_busy() && !self.hotkeys.microphone_busy()
                && self.account.pending.is_none() && !self.account.delete_requested();
            self.sound.chat_ui(chat, idle);
            self.voice.race_setting(chat, &self.store);

            self.hotkeys.routes_ui(route, &self.store);
            // The speech model is only needed when the coaches listen, for the game's chat, or for "Hey Jack"
            let show_model = matches!(self.hotkeys.route(), 2 | 3) || self.wake.enabled();
            let commands = (self.account.pending.is_none() && !self.account.delete_requested()
                && self.account.api.user_id() == self.profile).then_some(&self.worker.stop);
            route.push_id(("radio", self.profile), |ui| {
                self.radio.ui(ui, session, &self.root, show_model, commands);
            });
            self.hotkeys.buttons_ui(route, &self.store);
            self.wake.ui(route, &self.store);
            self.hotkeys.notes_ui(route, &profile);
        });
    }

    /// "Voice coach (TTS)": the coaches speak or stay silent (the `mute` file of the data folder).
    fn tts_switch(&mut self, ui: &mut egui::Ui) {
        let mut voice_on = self.speech.is_some() && !self.muted;
        if ui
            .add_enabled(
                self.speech.is_some(),
                egui::Checkbox::new(&mut voice_on, RichText::new(L::get("x.voice_coach_tts")).size(11.).color(Color32::WHITE)),
            )
            .changed()
        {
            match resources::save_setting(&self.root, "mute", if voice_on { "0" } else { "1" }) {
                Ok(()) => {
                    self.muted = !voice_on;
                    if let Some(s) = &self.speech {
                        s.set_muted(self.muted);
                    }
                }
                Err(e) => self.error = Some(e.to_string()),
            }
        }
        if let Some(error) = self.speech.as_ref().and_then(|s| s.last_error()) {
            style::colored(ui, error, 9., RED);
        }
    }
}
