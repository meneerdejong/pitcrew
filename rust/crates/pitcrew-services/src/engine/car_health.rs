//! Port of `CoachingEngine.CarHealth.cs`: Carlo on the car's health (`coaching::CarHealth`): a puncture or a lost
//! wheel and heavy damage at once, the rest in its turn. In AMS2, LMU and RaceRoom, the games whose damage is known;
//! elsewhere the general damage line stays.

use pitcrew_core::models::{SessionState, TelemetryData};

use super::awareness::fmt_arg;
use super::core::safe_format;
use super::CoachingEngine;

impl CoachingEngine {
    pub(super) fn reset_car_health(&mut self, game_name: &str) {
        self.car_health.reset();
        self.car_health_on = matches!(game_name, "Automobilista 2" | "Le Mans Ultimate" | "RaceRoom Racing Experience");
        // LMU only gives dents as aero damage; per-part damage (0..1) is AMS2's and RaceRoom's.
        self.car_health.damage_per_part = matches!(game_name, "Automobilista 2" | "RaceRoom Racing Experience");
    }

    pub(super) fn update_car_health(&mut self, t: &TelemetryData) {
        if !self.car_health_on || self.rally_mode || self.drift_mode {
            return;
        }
        let now = self.coach_now();
        let calls = self.car_health.update(t, now, t.session_state == SessionState::Race);
        for call in calls {
            let line = self.response("Carlo", &call.trigger);
            let text = if line.is_empty() {
                None
            } else if call.args.is_empty() {
                Some(line)
            } else {
                safe_format(&line, &call.args.iter().map(fmt_arg).collect::<Vec<_>>())
            };
            let text = text.unwrap_or_default();
            if text.is_empty() || text.contains('{') {
                self.awareness_log(format!("Carlo {}: no line ({})", call.trigger, call.why));
                continue;
            }
            let spoken = self.core().speak_awareness(&text, "Carlo", &call.trigger, call.urgent);
            self.awareness_log(format!(
                "Carlo {}{}{}: {}",
                call.trigger,
                if call.urgent { " (urgent)" } else { "" },
                if spoken { "" } else { " not spoken" },
                call.why
            ));
        }
    }
}
