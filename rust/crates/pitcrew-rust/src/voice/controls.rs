//! The shared microphone controls in Community → Voice and Settings → Sound.
use super::*;
use pitcrew_services::api::TeamRoomMemory;

const MODE: &str = "ui_audio_mode";
const MUTED: &str = "ui_voice_muted_users";

impl MicMode {
    fn parse(value: &str) -> Self {
        match value {
            "mute" => Self::Mute,
            "open" | "openmic" => Self::OpenMic,
            _ => Self::PushToTalk,
        }
    }

    fn key(self) -> &'static str {
        match self {
            Self::Mute => "mute",
            Self::PushToTalk => "ptt",
            Self::OpenMic => "openmic",
        }
    }

    pub(super) fn caption(self) -> String {
        L::get(match self {
            Self::Mute => "x.mute",
            Self::PushToTalk => "x.push_to_talk",
            Self::OpenMic => "x.open_mic",
        })
    }
}

impl Voice {
    pub(super) fn restore(&mut self, store: &LocalTelemetryStore) {
        let read = |key: &str| store.get_coach_setting(key).ok().flatten();
        self.mode = MicMode::parse(&read(MODE).unwrap_or_default());
        self.saved_mode = self.mode;
        self.auto_race = read(race::PREF).is_some_and(|v| v.eq_ignore_ascii_case("true"));
        self.muted = read(MUTED)
            .unwrap_or_default()
            .split(',')
            .filter_map(|s| s.trim().parse::<i32>().ok().filter(|&id| id > 0))
            .collect();
        let memory = TeamRoomMemory::new(read, |_, _| {});
        self.last_name = memory.last_name().unwrap_or_default();
        self.last_team = memory.load();
    }

    pub(super) fn remember(&mut self, store: &LocalTelemetryStore, name: String, password: String) {
        // Keep name and user-encrypted password together. A failed encryption must
        // never associate a previous room's password with a new room name.
        let mut settings = Vec::new();
        let protected = TeamRoomMemory::new(
            |_| None,
            |key, value| {
                settings.push((key.to_owned(), value.to_owned()));
            },
        )
        .save(&name, &password)
        .is_ok();
        let values = settings
            .iter()
            .map(|(k, v)| (k.as_str(), v.as_str()))
            .collect::<Vec<_>>();
        if !protected || store.save_experiment_settings_atomically(&values).is_err() {
            self.message = Some("ui.voice.room_failed");
        }
        self.last_name = name.clone();
        self.last_team = Some((name, password));
    }

    pub(super) fn mute_peer(&mut self, store: &LocalTelemetryStore, id: i32, mute: bool) {
        if id <= 0 {
            return;
        }
        if mute {
            self.muted.insert(id);
        } else {
            self.muted.remove(&id);
        }
        if let Some(session) = &self.session {
            session.mute_peer(id, mute);
        }
        let ids = self
            .muted
            .iter()
            .map(i32::to_string)
            .collect::<Vec<_>>()
            .join(",");
        if store.save_coach_setting(MUTED, &ids).is_err() {
            self.message = Some("ui.voice.room_failed");
        }
    }

    fn select_mode(&mut self, store: &LocalTelemetryStore, mode: MicMode, persist: bool) {
        self.mode = mode;
        self.ptt = false;
        self.held = None;
        self.message = None;
        self.apply_mode();
        if persist {
            self.saved_mode = mode;
            if store.save_coach_setting(MODE, mode.key()).is_err() {
                self.message = Some("ui.voice.room_failed");
            }
        }
    }

    fn toggle(&mut self, store: &LocalTelemetryStore) {
        let mode = match (self.mode, self.saved_mode) {
            (MicMode::Mute, MicMode::OpenMic) => MicMode::OpenMic,
            (MicMode::Mute, _) => MicMode::PushToTalk,
            _ => MicMode::Mute,
        };
        self.select_mode(store, mode, false);
    }

    pub(crate) fn race_setting(&mut self, ui: &mut egui::Ui, store: &LocalTelemetryStore) {
        let mut selected = self.auto_race;
        let enabled = self.bound.is_some() && !self.blocked;
        let check = ui.add_enabled(
            enabled,
            egui::Checkbox::new(
                &mut selected,
                egui::RichText::new(L::get("ui.voice.auto_race"))
                    .size(10.)
                    .color(white(0xcc)),
            ),
        );
        if check.changed() && enabled {
            if store
                .save_coach_settings_atomically(
                    &[(race::PREF, if selected { "True" } else { "False" })],
                    true,
                )
                .is_ok()
            {
                self.auto_race = selected;
            } else {
                self.message = Some("ui.voice.room_failed");
            }
        }
    }

    pub(crate) fn transmitting(&self) -> bool {
        self.session.is_some() && (self.mode == MicMode::OpenMic || self.ptt || self.held.is_some())
    }

    pub(crate) fn audio_controls(&mut self, ui: &mut egui::Ui, store: &LocalTelemetryStore) {
        ui.horizontal_wrapped(|ui| {
            let mut mode = self.mode;
            egui::ComboBox::from_id_salt("voice-mode")
                .selected_text(style::text(mode.caption(), 10., Color32::WHITE))
                .show_ui(ui, |ui| {
                    for m in [MicMode::Mute, MicMode::PushToTalk, MicMode::OpenMic] {
                        ui.selectable_value(&mut mode, m, m.caption());
                    }
                });
            if mode != self.mode {
                self.select_mode(store, mode, true);
            }
            let muted = self.mode == MicMode::Mute;
            let fill = if muted {
                Color32::from_rgba_unmultiplied(0xE0, 0x40, 0x40, 0xC0)
            } else {
                white(0x30)
            };
            if style::button(ui, if muted { "🔇" } else { "🎤" }, 14., fill, (8., 3.))
                .on_hover_text(L::get(if muted {
                    "ui.voice.mic_off_tip"
                } else {
                    "ui.voice.mic_on_tip"
                }))
                .clicked()
            {
                self.toggle(store);
            }
        });
        if let Some(key) = self.message {
            style::label(ui, L::get(key), 10., style::alpha(RED, 0xC0));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn local_settings_restore_the_selected_mode_and_muted_users_only_for_that_driver() {
        let dir = tempfile::tempdir().unwrap();
        let db = LocalTelemetryStore::new();
        assert!(db.initialize(dir.path().to_str()));
        let mut panel = Voice::default();
        panel.select_mode(&db, MicMode::OpenMic, true);
        panel.toggle(&db);
        assert!(panel.mode == MicMode::Mute);
        panel.toggle(&db);
        assert!(panel.mode == MicMode::OpenMic);
        panel.mute_peer(&db, 13, true);
        panel.mute_peer(&db, 37, true);
        panel.mute_peer(&db, 13, false);
        let mut restored = Voice::default();
        restored.restore(&db);
        assert!(restored.mode == MicMode::OpenMic);
        assert_eq!(restored.muted.into_iter().collect::<Vec<_>>(), [37]);
        let other = tempfile::tempdir().unwrap();
        let db = LocalTelemetryStore::new();
        assert!(db.initialize(other.path().to_str()));
        panel.restore(&db);
        assert!(panel.mode == MicMode::PushToTalk);
        assert!(panel.muted.is_empty());
    }
}
