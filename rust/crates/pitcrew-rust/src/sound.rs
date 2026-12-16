//! The audio endpoints and volumes of the Sound tab (MainWindow.xaml "TAB 4: Sound"): the coaches' volume and output in
//! the TTS column, the microphone, speaker and voice-chat volumes in the voice-chat column. Saved per profile in
//! `sound.json`. Older versions shared a single output for the coaches and voice chat.
mod probe;
use crate::coach_controls::style::{self, white};
use eframe::egui::{self, RichText};
use pitcrew_services::{
    audio::routing::{self, Endpoint, Level, Settings},
    phrases::L,
};
use std::{
    path::{Path, PathBuf},
    thread::JoinHandle,
    time::Duration,
};

pub struct Sound {
    probes: probe::Tests,
    profile: PathBuf,
    values: Settings,
    inputs: Vec<Endpoint>,
    outputs: Vec<Endpoint>,
    loading: Option<JoinHandle<Result<(Vec<Endpoint>, Vec<Endpoint>), String>>>,
    searched: bool,
    error: Option<String>,
}
impl Sound {
    pub fn load(profile: &Path) -> Self {
        let loaded = match std::fs::read(profile.join("sound.json")) {
            Ok(bytes) => serde_json::from_slice::<serde_json::Value>(&bytes).and_then(|mut data| {
                // A missing field is legacy. An explicit null means use the OS default.
                if let Some(fields) = data.as_object_mut() {
                    let old = fields.get("output").cloned().unwrap_or_default();
                    fields.entry("tts_output").or_insert(old);
                }
                serde_json::from_value::<Settings>(data)
            }).map_err(|e| e.to_string()),
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(Settings::default()),
            Err(e) => Err(e.to_string()),
        };
        let (values, error) = match loaded {
            Ok(v) => (v, None),
            Err(e) => (Settings::default(), Some(e)),
        };
        let mut values = values;
        for value in values.speed.iter_mut().chain(values.pitch.iter_mut()) {
            *value = (*value).clamp(50, 150);
        }
        values.apply();
        Self { probes: Default::default(), profile: profile.to_owned(), values, error, inputs: vec![], outputs: vec![], loading: None, searched: false }
    }
    fn refresh(&mut self) {
        if self.loading.is_none() {
            self.searched = true;
            self.loading = Some(std::thread::spawn(routing::devices));
        }
    }
    /// Collect the device search; the first time the page is shown it starts one.
    fn poll(&mut self, ui: &egui::Ui) {
        if !self.searched {
            self.refresh();
        }
        if self.loading.as_ref().is_some_and(|t| t.is_finished()) {
            match self.loading.take().unwrap().join() {
                Ok(Ok((inputs, outputs))) => {
                    self.inputs = inputs;
                    self.outputs = outputs;
                    self.error = None;
                }
                Ok(Err(e)) => self.error = Some(e),
                Err(_) => self.error = Some(L::get("ui.sound.stalled")),
            }
        }
        if self.loading.is_some() {
            ui.ctx().request_repaint_after(Duration::from_millis(100));
        }
    }
    /// A device combo as wide as the column; opening it searches the devices again (C# DropDownOpened).
    fn list(&mut self, ui: &mut egui::Ui, id: &str, kind: Level, width: f32) {
        let ready = self.loading.is_none() && self.error.is_none();
        let default = L::get("ui.linux.default_device");
        let (current, items) = match kind {
            Level::Mic => (&mut self.values.input, &self.inputs),
            Level::Chat => (&mut self.values.output, &self.outputs),
            Level::Coach => (&mut self.values.tts_output, &self.outputs),
        };
        let name = current.as_ref().map(|e| e.name.clone()).unwrap_or_else(|| default.clone());
        let open = style::combo(id, name, width)
            .show_ui(ui, |ui| {
                ui.selectable_value(current, None, &default);
                for e in items {
                    ui.selectable_value(current, Some(e.clone()), &e.name);
                }
            })
            .inner
            .is_some();
        if ready && current.as_ref().is_some_and(|p| !items.iter().any(|e| e.id == p.id)) {
            style::text(ui, L::get("ui.sound.missing_device"), 9., 0x60);
        }
        let flag = egui::Id::new(("sound-list-open", id));
        let was = ui.data(|d| d.get_temp::<bool>(flag).unwrap_or(false));
        if open && !was {
            self.refresh();
        }
        ui.data_mut(|d| d.insert_temp(flag, open));
    }
    fn percent(ui: &mut egui::Ui, value: &mut f32, max: i32, shown: bool) {
        let mut percent = ((*value * 100.).round() as i32).clamp(0, max);
        let text = if shown { format!("{percent}%") } else { String::new() };
        if style::slider(ui, "", 0., &mut percent, 0..=max, 1., text, if shown { 30. } else { 0. }) {
            *value = percent as f32 / 100.;
        }
    }
    fn label(ui: &mut egui::Ui, key: &str, size: f32, alpha: u8) {
        ui.label(RichText::new(L::get(key)).size(size).color(white(alpha)));
    }
    fn commit(&mut self, ui: &mut egui::Ui, before: Settings) {
        if before != self.values {
            match crate::resources::save_setting(&self.profile, "sound.json", &serde_json::to_string(&self.values).expect("audio preferences")) {
                Ok(()) => self.values.apply(),
                Err(e) => {
                    self.values = before;
                    self.error = Some(e.to_string());
                }
            }
        }
        if let Some(error) = &self.error {
            style::colored(ui, error.clone(), 9., style::RED);
        }
    }
    /// The middle voice card changes only the currently selected coach.
    pub fn voice_controls(&mut self, ui:&mut egui::Ui, coach:usize) {
        let before = self.values.clone();
        ui.add_space(8.);
        let slider = |ui:&mut egui::Ui, key:&str, percent:&mut i32| {
            let shown = format!("{percent}%");
            style::slider(ui, &L::get(key), 76., percent, 50..=150, 1., shown, 34.)
        };
        slider(ui, "x.speed", &mut self.values.speed[coach]);
        slider(ui, "x.pitch", &mut self.values.pitch[coach]);
        self.commit(ui,before);
    }

    /// The TTS column: "TTS volume" (0-200 %) and "TTS audio output".
    pub fn tts_ui(&mut self, ui: &mut egui::Ui) {
        self.poll(ui);
        let before = self.values.clone();
        Self::label(ui, "x.tts_volume", 10., 0x80);
        Self::percent(ui, &mut self.values.tts_volume, 200, true);
        ui.add_space(6.);
        Self::label(ui, "x.tts_audio_output", 10., 0x80);
        let width = ui.available_width();
        self.list(ui, "tts-output", Level::Coach, width);
        ui.add_space(6.);
        self.commit(ui, before);
    }
    pub fn stop_tests(&mut self) {
        self.probes.stop();
    }
    pub fn testing_mic(&self) -> bool {
        self.probes.mic()
    }
    /// The voice-chat column: microphone, speaker and the two volumes (0-100 %).
    pub fn chat_ui(&mut self, ui: &mut egui::Ui, idle: bool) {
        self.poll(ui);
        let before = self.values.clone();
        let width = ui.available_width();
        Self::label(ui, "x.microphone", 10., 0x80);
        self.list(ui, "chat-input", Level::Mic, width);
        ui.horizontal_wrapped(|ui| self.probes.control(ui, true, idle));
        ui.add_space(4.);
        Self::label(ui, "x.speaker", 10., 0x80);
        self.list(ui, "chat-output", Level::Chat, width);
        ui.horizontal_wrapped(|ui| self.probes.control(ui, false, idle));
        ui.add_space(6.);
        Self::label(ui, "x.input_volume", 9., 0x60);
        Self::percent(ui, &mut self.values.input_volume, 100, false);
        Self::label(ui, "x.output_volume", 9., 0x60);
        Self::percent(ui, &mut self.values.output_volume, 100, false);
        if self.loading.is_some() {
            ui.spinner();
        }
        self.commit(ui, before);
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn sound_preferences_remain_bound_to_the_profile() {
        let a = tempfile::tempdir().unwrap();
        let b = tempfile::tempdir().unwrap();
        let mut cfg = Settings::default();
        cfg.output = Some(Endpoint { name: "Headset".into(), id: "wasapi:fixture".into() });
        cfg.tts_volume = 0.25;
        cfg.speed[1] = 95;
        cfg.pitch[2] = 135;
        crate::resources::save_setting(a.path(), "sound.json", &serde_json::to_string(&cfg).unwrap()).unwrap();
        assert_eq!(Sound::load(a.path()).values, cfg);
        assert_eq!(Sound::load(b.path()).values, Settings::default());
    }
    #[test]
    fn shared_legacy_output_migrates_but_explicit_default_survives_reload() {
        let dir = tempfile::tempdir().unwrap();
        crate::resources::save_setting(dir.path(), "sound.json",
            r#"{"output":{"id":"alsa:1","name":"USB"}}"#).unwrap();
        let mut cfg = Sound::load(dir.path()).values;
        assert!(cfg.output.is_some());
        assert_eq!(cfg.output, cfg.tts_output);
        cfg.tts_output = None;
        crate::resources::save_setting(dir.path(), "sound.json", &serde_json::to_string(&cfg).unwrap()).unwrap();
        assert_eq!(Sound::load(dir.path()).values, cfg);
    }
}
