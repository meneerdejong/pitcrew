//! Port of `CoachingEngine.Heat.cs`: Carlo on an axle that runs hot, Jack on passing traffic well.
//!
//! Carlo says it when one axle stays at 102 or more and 5 above the other for 30 s, what it does to the car, and the
//! setup step for it. "Hot" is the tyre's own when the game gives its window (`TyreWindow::axle_hot`).
//!
//! A clean pass of a car that was close in front gets a word from Jack (in a race only another class: a car of your
//! own class is a place, `RaceTactics` says that).

use pitcrew_core::coaching::{DriverNames, RaceAwareness};
use pitcrew_core::models::{PitMode, SessionState, TelemetryData};
use pitcrew_core::setup::SetupParam;

use super::core::safe_format;
use super::corner_coach::{ghosts_only, is_player};
use super::CoachingEngine;

const AXLE_HOT_GAP: f32 = 5.0;
const AXLE_HOT_SECONDS: f64 = 30.0;
const TRAFFIC_PRAISE_EVERY: f64 = 180.0;
/// Each praise doubles the wait for the next one, up to this.
const TRAFFIC_PRAISE_MAX_EVERY: f64 = 900.0;
/// "Patience, then decision" is about a car you were stuck behind; a car you drove straight past is no story.
const TRAFFIC_HELD_SECONDS: f64 = 8.0;

impl CoachingEngine {
    /// Every tick (also when someone else has the air): the smoothed axle temperatures and how long one has run hot.
    pub(super) fn track_axle_heat(&mut self, t: &TelemetryData) {
        if self.rally_mode || t.pit_mode != PitMode::None {
            self.axle_hot_since = f64::NEG_INFINITY;
            if t.pit_mode != PitMode::None {
                self.axle_hot_warned = false; // a stop: fresh tyres or a new setup
            }
            return;
        }
        let front = (t.tyre_temp[0] + t.tyre_temp[1]) / 2.0;
        let rear = (t.tyre_temp[2] + t.tyre_temp[3]) / 2.0;
        if front <= 0.0 || rear <= 0.0 {
            return; // the game gives no tyre temperatures
        }
        self.axle_front = if self.axle_front < 1.0 { front } else { self.axle_front * 0.98 + front * 0.02 };
        self.axle_rear = if self.axle_rear < 1.0 { rear } else { self.axle_rear * 0.98 + rear * 0.02 };

        let (hot, _) = self.axle_hot();
        if !hot {
            self.axle_hot_since = f64::NEG_INFINITY;
            if self.axle_front.max(self.axle_rear) < self.tyre_window.axle_cool() {
                self.axle_hot_warned = false;
            }
            return;
        }
        if self.axle_hot_since == f64::NEG_INFINITY {
            self.axle_hot_since = self.wall_now();
        }
    }

    /// (an axle is hot, it is the rear).
    fn axle_hot(&self) -> (bool, bool) {
        let rear = self.axle_rear >= self.tyre_window.axle_hot && self.axle_rear - self.axle_front >= AXLE_HOT_GAP;
        let front = self.axle_front >= self.tyre_window.axle_hot && self.axle_front - self.axle_rear >= AXLE_HOT_GAP;
        (rear || front, rear)
    }

    /// Carlo, in his tyre check: the hot axle, what it does, and (when the car has one) the anti-roll bar step.
    pub(super) fn check_axle_heat(&mut self) -> bool {
        if !self.carlo_enabled() || self.axle_hot_warned || self.axle_hot_since == f64::NEG_INFINITY {
            return false;
        }
        let (hot, rear) = self.axle_hot();
        if self.wall_now() - self.axle_hot_since < AXLE_HOT_SECONDS || !hot {
            return false;
        }

        let axle = if rear { "rear" } else { "front" };
        let trigger = format!("tyres_{axle}_hot");
        if !self.can_speak(&trigger) {
            return false;
        }
        let msg = self.response("Carlo", &trigger);
        if msg.is_empty() {
            return false;
        }

        let hot = if rear { self.axle_rear } else { self.axle_front };
        let degrees = f64::from(hot).round_ties_even() as i32;
        let gap = f64::from((self.axle_rear - self.axle_front).abs()).round_ties_even() as i32;
        let mut line = safe_format(&msg, &[degrees.into(), gap.into()]).unwrap_or(msg);
        // What to change, in the same line (a follow-up waits out Carlo's 12 s): a click softer on the hot axle
        let when = if self.session_type == SessionState::Race { "next_session" } else { "next_stop" };
        if self.engineer.as_ref().and_then(|e| e.car()).is_some_and(|car| car.has(SetupParam::AntiRollBar)) {
            let setup = self.response("Carlo", &format!("tyres_{axle}_setup_{when}"));
            if !setup.is_empty() {
                line.push(' ');
                line.push_str(&setup);
            }
        }
        if !self.speak(&line, "Carlo", &trigger) {
            return false;
        }
        self.axle_hot_warned = true;
        self.last_tyre_warning = self.wall_now();
        true
    }

    // ── Jack: passing traffic ──

    pub(super) fn update_traffic_praise(&mut self, t: &TelemetryData) {
        if self.rally_mode || self.drift_mode || ghosts_only(t) {
            return;
        }
        // Off, spinning or in contact just now: through the traffic, but not cleanly
        if RaceAwareness::is_off(t)
            || RaceAwareness::is_spinning(t)
            || t.last_collision_magnitude > 5.0 && t.last_collision_magnitude != self.last_collision_magnitude
        {
            self.last_own_moment = self.wall_now();
        }

        let now = self.coach_now();
        let Some(passed) = self.traffic_passes.update(t, now, |p| is_player(p, t)) else {
            return;
        };
        if !self.jack_enabled() {
            return;
        }
        if t.session_state == SessionState::Race && !t.car_class.is_empty() && passed.car_class == t.car_class {
            return;
        }
        if self.wall_now() - self.last_own_moment < 20.0 {
            return;
        }
        if self.traffic_passes.last_held_seconds() < TRAFFIC_HELD_SECONDS {
            return;
        }
        let wait = TRAFFIC_PRAISE_MAX_EVERY.min(TRAFFIC_PRAISE_EVERY * 2f64.powi((self.traffic_praise_count - 1).max(0)));
        if self.wall_now() - self.last_traffic_praise < wait || !self.can_speak("traffic_passed") {
            return;
        }
        // Who it was: "That's how you deal with traffic" alone left the driver guessing what it was about.
        let msg = self.response("Jack", "traffic_passed");
        if msg.is_empty() {
            return;
        }
        let line = safe_format(&msg, &[DriverNames::surname(&passed.name).into()]).unwrap_or(msg);
        if self.speak(&line, "Jack", "traffic_passed") {
            self.last_traffic_praise = self.wall_now();
            self.traffic_praise_count += 1;
        }
    }

    /// A new session: the axles and the passes start over.
    pub(super) fn reset_heat_and_traffic(&mut self) {
        self.axle_front = 0.0;
        self.axle_rear = 0.0;
        self.axle_hot_since = f64::NEG_INFINITY;
        self.axle_hot_warned = false;
        self.traffic_passes.reset();
        self.last_traffic_praise = f64::NEG_INFINITY;
        self.traffic_praise_count = 0;
    }
}
