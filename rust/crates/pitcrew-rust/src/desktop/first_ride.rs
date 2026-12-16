use eframe::egui;
use pitcrew_services::{
    audio::Speech,
    phrases::{CoachSpeech, L},
    storage::LocalTelemetryStore,
};
use std::sync::Arc;
const STATE: &str = "ui_first_ride";
const VOICE: &str = "ui_first_ride_voice";

pub(super) struct FirstRide {
    visible: bool,
    voice: bool,
    done: bool,
    error: Option<String>,
}
impl FirstRide {
    pub fn load(store: &LocalTelemetryStore) -> Self {
        let state = store
            .get_coach_setting(STATE)
            .ok()
            .flatten()
            .unwrap_or_default();
        let veteran = state.is_empty()
            && store
                .create_read_connection()
                .ok()
                .and_then(|db| {
                    db.query_row("SELECT EXISTS(SELECT 1 FROM sessions)", [], |r| {
                        r.get::<_, bool>(0)
                    })
                    .ok()
                })
                .unwrap_or(false);
        let mut error = None;
        if veteran {
            if let Err(e) = store.save_coach_setting(STATE, "hidden") {
                error = Some(e.to_string());
            }
        }
        Self {
            visible: !veteran && state != "hidden" && state != "done",
            voice: store.get_coach_setting(VOICE).ok().flatten().as_deref() == Some("1"),
            done: false,
            error,
        }
    }
    pub fn ui(
        &mut self,
        ui: &mut egui::Ui,
        store: &LocalTelemetryStore,
        speech: Option<&Arc<Speech>>,
        game: bool,
        focus: (bool, usize),
    ) -> bool {
        if !self.visible {
            return false;
        }
        let mut open = false;
        egui::Frame::new()
            .fill(egui::Color32::from_rgb(35, 30, 37))
            .inner_margin(10)
            .corner_radius(8)
            .show(ui, |ui| {
                ui.set_min_width(ui.available_width());
                ui.strong(
                    L::get("ui.first_ride.title")
                        .trim_start_matches(|c: char| !c.is_alphanumeric()),
                );
                ui.small(L::get("ui.first_ride.intro"));
                for (value, key) in [
                    (self.voice, "ui.first_ride.step_voice"),
                    (game, "ui.first_ride.step_game"),
                    (focus.0, "ui.first_ride.step_focus"),
                    (focus.0 && focus.1 >= 3, "ui.first_ride.step_result"),
                ] {
                    ui.small(format!(
                        "{}  {}",
                        if value { "✓" } else { "○" },
                        L::get(key)
                    ));
                }
                if self.voice && game && focus.0 && focus.1 >= 3 {
                    if !self.done {
                        match store.save_coach_setting(STATE, "done") {
                            Ok(()) => self.done = true,
                            Err(e) => self.error = Some(e.to_string()),
                        }
                    }
                    ui.label(L::get("ui.first_ride.done"));
                }
                ui.horizontal_wrapped(|ui| {
                    let available = speech.filter(|s| s.speech_available());
                    if ui
                        .add_enabled(
                            available.is_some(),
                            egui::Button::new(L::get("ui.first_ride.hear_jack")),
                        )
                        .clicked()
                    {
                        if let Some(s) = available {
                            s.preview(&L::get("ui.voice.test_jack"), "Jack", &L::lang(), None);
                            let settings = if self.done {
                                vec![(VOICE, "1")]
                            } else {
                                vec![(VOICE, "1"), (STATE, "active")]
                            };
                            match store.save_coach_settings_atomically(&settings, true) {
                                Ok(()) => self.voice = true,
                                Err(e) => self.error = Some(e.to_string()),
                            }
                        }
                    }
                    open = ui.button(L::get("ui.first_ride.open_jack")).clicked();
                    if ui.button(L::get("ui.first_ride.hide")).clicked() {
                        match store.save_coach_setting(STATE, "hidden") {
                            Ok(()) => self.visible = false,
                            Err(e) => self.error = Some(e.to_string()),
                        }
                    }
                });
                if let Some(e) = &self.error {
                    ui.label(e);
                }
            });
        open
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn first_ride_progress_stays_with_its_profile() {
        let dir = tempfile::tempdir().unwrap();
        let store = LocalTelemetryStore::new();
        assert!(store.initialize(Some(dir.path().to_str().unwrap())));
        assert!(FirstRide::load(&store).visible);
        store
            .save_coach_settings_atomically(&[(VOICE, "1"), (STATE, "active")], true)
            .unwrap();
        let next = FirstRide::load(&store);
        assert!(next.visible && next.voice);
        store.save_coach_setting(STATE, "done").unwrap();
        assert!(!FirstRide::load(&store).visible);
    }
}
