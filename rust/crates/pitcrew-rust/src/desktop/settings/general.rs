//! TAB 1: General (MainWindow.xaml "TAB 1: General (the HUD, help, the games)").
//! Left: HUD & WINDOW (always on top, text size, lap delta mode, mode), HELP (report a bug) and DEBUG TOOLS (track
//! measurements, diagnostic recording). Right: GAMES (BeamNG, Assetto Corsa, the rally games) and the licence.
//! PitCrew RUST adds the separate HUD window, the mini HUD and the HUD size to HUD & WINDOW, its own updates to HELP
//! and the game connection to GAMES.
use super::*;
use crate::account::look;

impl Desktop {
    pub(in crate::desktop) fn settings_general(&mut self, ui: &mut egui::Ui) {
        look::page(ui, |ui| {
            look::columns(ui, |ui, column| {
                if column == 0 {
                    self.general_left(ui);
                } else {
                    self.general_games(ui);
                }
            });
        });
    }

    fn general_left(&mut self, ui: &mut egui::Ui) {
        let s = self.worker.snapshot.lock().unwrap_or_else(std::sync::PoisonError::into_inner).clone();
        look::header(ui, L::get("ui.settings.hud_window"), look::RED);
        if ui
            .checkbox(&mut self.topmost, RichText::new(L::get("x.always_on_top")).size(11.).color(Color32::WHITE))
            .changed()
        {
            ui.ctx().send_viewport_cmd(egui::ViewportCommand::WindowLevel(window_level(self.topmost)));
            if let Err(e) = resources::save_setting(&self.root, "topmost", if self.topmost { "1" } else { "0" }) {
                self.error = Some(e.to_string());
            }
        }
        self.overlays.settings(ui, &self.root, false);
        if let Err(e) = self.scale.settings(ui, &self.store) {
            self.error = Some(e);
        }
        self.references.ui(ui, &self.store, &self.worker.reference, &self.account.api, s.live.frame.as_ref().map_or("", |f| f.track.as_str()));
        look::sub(ui, 8., L::get("x.mode"));
        if self.mode.picker(ui) {
            self.apply_hud_mode();
        }
        if let Some(error) = &s.mode_error {
            look::colored(ui, error, 10., look::CORAL);
        }
        if let Some(error) = &self.error {
            look::colored(ui, error, 10., look::CORAL);
        }

        look::header_at(ui, 16., L::get("ui.settings.help"), look::RED);
        if look::button_sized(ui, L::get("bug.button"), look::white(0x40), Color32::WHITE, 10., egui::vec2(10., 5.))
            .on_hover_text(L::get("bug.button_tooltip")).clicked() {
            self.reports.open(ui.ctx());
        }
        ui.add_space(6.);
        egui::CollapsingHeader::new(RichText::new(L::get("ui.update.title")).size(9.).strong().color(look::TEAL))
            .id_salt("rust-updates")
            .show(ui, |ui| self.updates.ui(ui));

        look::header_at(ui, 12., L::get("x.debug_tools"), look::YELLOW);
        if look::button_sized(ui, L::get("track.measure.title"), look::RED, Color32::WHITE, 10., egui::vec2(10., 5.)).clicked() {
            crate::measurements::open(ui.ctx());
        }
        ui.add_space(6.);
        self.worker.diagnostics.ui(ui, &self.account.api, &self.store);
    }

    fn general_games(&mut self, ui: &mut egui::Ui) {
        look::header(ui, L::get("ui.settings.games"), look::RED);
        // PitCrew RUST: which game to read (on Linux the games run through Proton and are not always recognised).
        match self.worker.game_choice.ui(ui, &self.store) {
            Ok(true) => {
                let _ = self.worker.stop.send(WorkerCommand::SelectGame(self.worker.game_choice));
            }
            Err(e) => {
                look::colored(ui, e, 10., look::CORAL);
            }
            _ => {}
        }
        ui.add_space(8.);
        let idle = self.worker.snapshot.lock().unwrap_or_else(std::sync::PoisonError::into_inner).session_id == 0;
        if let Some(port) = ui.add_enabled_ui(idle, |ui| self.integrations.ui(ui, &self.root)).inner {
            let _ = self.worker.stop.send(WorkerCommand::DirtPort(port));
        }
        ui.add_space(16.);
        look::text(ui, L::get("ui.rust.license"), 9., 0x80);
    }
}
