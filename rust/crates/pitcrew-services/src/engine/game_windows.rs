//! Port of `CoachingEngine.GameWindows.cs`: the car's own temperature windows. Carlo's limits for tyres and brakes are
//! a guess for the car; RaceRoom gives the window of the car's tyre and brakes itself. When it does, Carlo's warnings,
//! his answer to "how are the brakes" and his setup advice in the pits use that window, and the log says which
//! numbers came from the game ("Awareness" lines).

use pitcrew_core::models::TelemetryData;
use pitcrew_core::setup::{heat_colors, BrakeWindow, TyreWindow};

use super::core::fixed32;
use super::CoachingEngine;

fn joined(values: &[f32]) -> String {
    values.iter().map(|v| fixed32(*v, "R")).collect::<Vec<_>>().join("/")
}

impl CoachingEngine {
    pub(super) fn reset_game_windows(&mut self) {
        self.tyre_window = TyreWindow::DEFAULT;
        self.tyre_window_is_default = true;
        self.game_tyre_window = None;
        self.game_brake_window = None;
        self.brake_window_from_game = None;
    }

    /// Every tick: a window the game gives replaces the general limits, and again when it changes (another tyre).
    pub(super) fn adopt_game_windows(&mut self, t: &TelemetryData) {
        if let Some(tyres) = t.tyre_temp_window.filter(|w| self.game_tyre_window != Some(*w)) {
            self.game_tyre_window = Some(tyres);
            if let Some(w) = TyreWindow::from_game(Some(&tyres)) {
                self.tyre_window = w;
                self.tyre_window_is_default = false;
                self.awareness_log(format!(
                    "Carlo tyre window from the game {}/{}/{}: cold under {}, axle hot from {}, overheating over {}",
                    fixed32(tyres[0], "F0"),
                    fixed32(tyres[1], "F0"),
                    fixed32(tyres[2], "F0"),
                    fixed32(w.cold, "F0"),
                    fixed32(w.axle_hot, "F0"),
                    fixed32(w.overheating, "F0")
                ));
            } else {
                self.awareness_log(format!("Carlo tyre window from the game not used: {}", joined(&tyres)));
            }
        }
        if let Some(brakes) = t.brake_temp_window.filter(|w| self.game_brake_window != Some(*w)) {
            self.game_brake_window = Some(brakes);
            if let Some(w) = BrakeWindow::from_game(self.brake_window.carbon, Some(&brakes)) {
                self.brake_window = w;
                self.brake_window_from_game = Some(w);
                self.awareness_log(format!(
                    "Carlo brake window from the game {}/{}/{}: cold under {}, hot from {}, danger over {}",
                    fixed32(brakes[0], "F0"),
                    fixed32(brakes[1], "F0"),
                    fixed32(brakes[2], "F0"),
                    fixed32(w.cold, "F0"),
                    fixed32(w.hot, "F0"),
                    fixed32(w.danger, "F0")
                ));
            } else {
                self.awareness_log(format!("Carlo brake window from the game not used: {}", joined(&brakes)));
            }
        }
        // The setup advice in the pits judges the brakes by the car's profile, which can be made after the first frame
        if let Some(from_game) = self.brake_window_from_game {
            if let Some(car) = self.engineer.as_mut().and_then(|e| e.car_mut()) {
                if car.game_brakes != Some(from_game) {
                    car.game_brakes = Some(from_game);
                }
            }
        }
        // The HUD and the panels colour the temperatures against the same windows Carlo talks from
        heat_colors::set_tyres(self.tyre_window);
        heat_colors::set_brakes(self.brake_window);
    }
}
