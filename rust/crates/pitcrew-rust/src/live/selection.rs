//! Dashboard game preference. Automatic detection and manual network sources share the same reader.
use eframe::egui;
use pitcrew_services::{phrases::L, storage::LocalTelemetryStore};

const KEY: &str = "ui_game";
const GAMES: [(&str, &str); 10] = [
    ("AMS2", "Automobilista 2"),
    ("AC", "Assetto Corsa"),
    ("ACC", "Assetto Corsa Competizione"),
    ("LMU", "Le Mans Ultimate"),
    ("RR", "RaceRoom Racing Experience"),
    ("BNG", "BeamNG.drive"),
    ("DR2", "DiRT Rally 2.0"),
    ("RBR", "Richard Burns Rally"),
    ("ACR", "Assetto Corsa Rally"),
    ("ACE", "Assetto Corsa EVO"),
];

#[derive(Default, Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Selection(Option<usize>);
impl Selection {
    fn parse(value: &str) -> Self {
        Self(GAMES.iter().position(|&(code, name)| {
            code.eq_ignore_ascii_case(value) || name.eq_ignore_ascii_case(value)
        }))
    }
    pub fn load(store: &LocalTelemetryStore) -> Self {
        Self::parse(
            &store
                .get_coach_setting(KEY)
                .ok()
                .flatten()
                .unwrap_or_default(),
        )
    }
    pub fn reader(self) -> Option<&'static str> {
        self.0.map(|i| GAMES[i].1)
    }
    pub fn ui(&mut self, ui: &mut egui::Ui, store: &LocalTelemetryStore) -> Result<bool, String> {
        let old = *self;
        let auto = L::get("x.auto_detected_game");
        egui::ComboBox::from_label(L::get("x.game_connection"))
            .selected_text(self.reader().unwrap_or(&auto))
            .show_ui(ui, |ui| {
                ui.selectable_value(self, Self(None), &auto);
                for (index, (_, name)) in GAMES.iter().enumerate() {
                    ui.selectable_value(self, Self(Some(index)), *name);
                }
            });
        if old == *self {
            return Ok(false);
        }
        let code = self.0.map_or("Auto", |i| GAMES[i].0);
        if let Err(e) = store.save_coach_setting(KEY, code) {
            *self = old;
            return Err(e.to_string());
        }
        Ok(true)
    }
}
