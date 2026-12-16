//! Port of `CoachingEngine.SessionWatches.cs`: lines judged over laps, once a session each. Carlo on a car that
//! bottoms out lap after lap, Jack on a driver who keeps locking up or sliding off in the rain, and Carlo on a Le
//! Mans Ultimate Hypercar that keeps locking its fronts and on a hybrid braking with a full battery. The judging is
//! in the core (`session_watches`); here the line waits its turn in the ordinary pacing (`can_speak`), up to
//! [`WATCH_LINE_SECONDS`].

use pitcrew_core::coaching::BatteryFullWatch;
use pitcrew_core::models::TelemetryData;

use crate::phrases::dotnet::FmtArg;

use super::core::{fixed32, format_or_template, percent};
use super::CoachingEngine;

/// A watch's line not said within this long is let go (the moment has passed).
const WATCH_LINE_SECONDS: f64 = 60.0;

pub(super) struct WatchLine {
    coach: &'static str,
    trigger: &'static str,
    since: f64,
    why: String,
    args: Vec<FmtArg>,
}

impl CoachingEngine {
    pub(super) fn reset_session_watches(&mut self, game_name: &str, car_class: &str) {
        self.bottoming_watch.reset();
        self.wet_watch.reset();
        self.hypercar_lockup_watch.reset(game_name, car_class);
        self.battery_full_watch.reset(game_name);
        self.watch_lines.clear();
    }

    pub(super) fn update_session_watches(&mut self, t: &TelemetryData) {
        // a stage is all bumps and gravel
        if self.rally_mode {
            return;
        }
        let since = self.speech_now();
        if self.bottoming_watch.update(t) {
            let why = format!(
                "{} of the last lap at speed below 5 mm ride height, two laps in a row",
                percent(f64::from(self.bottoming_watch.last_lap_share()), 1)
            );
            self.watch_lines.push(WatchLine { coach: "Carlo", trigger: "suspension_bottoming", since, why, args: vec![] });
        }
        if self.wet_watch.update(t) {
            let why = format!("rain: {}", self.wet_watch.last_lap());
            self.watch_lines.push(WatchLine { coach: "Jack", trigger: "wet_adaptation", since, why, args: vec![] });
        }
        if self.hypercar_lockup_watch.update(t) {
            let watch = &self.hypercar_lockup_watch;
            let migration = watch.migration();
            let bias = watch.front_bias_percent();
            let line = if migration > 0.01 {
                WatchLine {
                    coach: "Carlo",
                    trigger: "brake_bias_front_lockup_migration",
                    since,
                    why: format!(
                        "Hypercar front lock-ups, {}, bias {} % front, migration {}",
                        watch.last_lap(),
                        fixed32(bias, "F1"),
                        fixed32(migration, "F1")
                    ),
                    args: vec![bias.into(), migration.into()],
                }
            } else {
                WatchLine {
                    coach: "Carlo",
                    trigger: "brake_bias_front_lockup",
                    since,
                    why: format!(
                        "Hypercar front lock-ups, {}, bias {} % front, {}",
                        watch.last_lap(),
                        fixed32(bias, "F1"),
                        if migration < 0.0 { "migration unknown" } else { "no migration" }
                    ),
                    args: vec![bias.into()],
                }
            };
            self.watch_lines.push(line);
        }
        if self.battery_full_watch.update(t) {
            let watch = &self.battery_full_watch;
            let map = watch.motor_map();
            let (full, zones) = (watch.last_lap_full_zones(), watch.last_lap_zones());
            let why = format!(
                "battery at {} or more in {full} of {zones} braking zones, two laps in a row, {}",
                percent(f64::from(BatteryFullWatch::FULL_AT), 0),
                if map < 0 { "motor map unknown".to_string() } else { format!("motor map {map}") }
            );
            let line = if map >= 0 {
                WatchLine { coach: "Carlo", trigger: "hybrid_battery_full_map", since, why, args: vec![full.into(), zones.into(), map.into()] }
            } else {
                WatchLine { coach: "Carlo", trigger: "hybrid_battery_full", since, why, args: vec![full.into(), zones.into()] }
            };
            self.watch_lines.push(line);
        }
        if self.watch_lines.is_empty() {
            return;
        }

        let now = self.speech_now();
        self.watch_lines.retain(|w| !(now - w.since > WATCH_LINE_SECONDS));
        // Every pass takes the first line out or stops.
        let i = 0;
        while i < self.watch_lines.len() {
            let (coach, trigger) = (self.watch_lines[i].coach, self.watch_lines[i].trigger);
            // Jack working corner by corner: his general tips stay silent (as the coasting tip does).
            // And none of them in a race (SessionPolicy)
            if coach == "Jack" && (self.corner_coach_teaching() || self.racing_now()) {
                self.watch_lines.remove(i);
                continue;
            }
            if !self.can_speak(trigger) {
                return;
            }
            let text = self.response(coach, trigger);
            let w = self.watch_lines.remove(i);
            if text.is_empty() {
                continue;
            }
            let text = if w.args.is_empty() { text } else { format_or_template(&text, &w.args) };
            let spoken = self.speak(&text, coach, trigger);
            self.awareness_log(format!("{coach} {trigger}{}: {}", if spoken { "" } else { " not spoken" }, w.why));
            return;
        }
    }
}
