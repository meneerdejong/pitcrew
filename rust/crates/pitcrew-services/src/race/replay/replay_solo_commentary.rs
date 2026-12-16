//! Port of `Replay/ReplaySoloCommentary.cs`.

use std::collections::HashSet;
use std::rc::Rc;

use pitcrew_core::coaching::track_history::TrackHistory;
use pitcrew_core::models::TelemetryData;

use crate::commentary::text::{self, fixed_f32};
use crate::commentary::{Air, PhraseBook, PhraseValue};

/// Replays without a named timing field still have a car or a circuit. Fred describes only available measurements
/// and supplied track background; a racing order, an overtake, a driver intention or a stage record cannot be
/// reconstructed.
pub struct ReplaySoloCommentary {
    lines: Rc<dyn PhraseBook>,
    air: Rc<dyn Air>,
    pub circuit_history_available: bool,
    focus: String,
    track: String,
    last_spoken: f64,
    braking_since: f64,
    before_brake: f32,
    last_speed: f32,
    spoken_speed: f32,
    braking: bool,
    inputs_known: bool,
    history: Vec<String>,
    used_history: HashSet<usize>,
}

/// `MathF.Round(value).ToString("0", InvariantCulture)`.
fn whole(value: f32) -> String {
    fixed_f32(value.round_ties_even(), 0, 1)
}

impl ReplaySoloCommentary {
    pub fn new(lines: Rc<dyn PhraseBook>, air: Rc<dyn Air>) -> Self {
        ReplaySoloCommentary {
            lines,
            air,
            circuit_history_available: true,
            focus: String::new(),
            track: String::new(),
            last_spoken: f64::NEG_INFINITY,
            braking_since: -1.0,
            before_brake: 0.0,
            last_speed: 0.0,
            spoken_speed: 0.0,
            braking: false,
            inputs_known: false,
            history: Vec::new(),
            used_history: HashSet::new(),
        }
    }

    pub fn reset(&mut self) {
        self.focus.clear();
        self.track.clear();
        self.last_spoken = f64::NEG_INFINITY;
        self.braking_since = -1.0;
        self.braking = false;
        self.inputs_known = false;
        self.last_speed = 0.0;
        self.spoken_speed = 0.0;
        self.history = Vec::new();
        self.used_history.clear();
    }

    /// Discard time-sensitive car observations, preserving already told circuit history across pause/seek.
    pub fn suspend(&mut self, now: f64) {
        self.focus.clear();
        self.last_spoken = now;
        self.braking_since = -1.0;
        self.braking = false;
        self.inputs_known = false;
        self.last_speed = 0.0;
        self.spoken_speed = 0.0;
    }

    pub fn observe(&mut self, t: &TelemetryData, now: f64) {
        let language = self.lines.current_language();
        let track = format!("{}|{}|{}", t.track_name, t.track_variation, language);
        if track != self.track {
            self.track = track;
            self.history = if self.circuit_history_available {
                TrackHistory::facts(&t.track_name, &t.track_variation, &language)
            } else {
                Vec::new()
            };
            self.used_history.clear();
            self.last_spoken = now; // establish the picture before starting a story
        }
        let replay = t.replay.as_ref();
        let focus = replay.map(|r| r.focus_id.as_str()).unwrap_or_default();
        if focus != self.focus {
            self.focus = focus.to_string();
            self.braking = false;
            self.inputs_known = false;
            self.braking_since = -1.0;
            self.last_speed = 0.0;
        }
        let speed_kph = t.speed_kph();
        let physics = replay.is_some_and(|r| r.vehicle_telemetry_available)
            && speed_kph.is_finite()
            && t.speed >= 0.0;
        if !physics {
            self.last_speed = 0.0;
            self.braking = false;
            self.braking_since = -1.0;
        }
        let inputs = physics && replay.is_some_and(|r| r.inputs_available) && t.brake.is_finite();
        let braking = inputs && t.brake >= 0.4;
        if braking && !self.braking && self.inputs_known {
            self.braking_since = now;
            self.before_brake = self.last_speed;
        }
        self.braking = braking;
        self.inputs_known = inputs;
        if !braking {
            self.braking_since = -1.0;
        }
        if physics {
            self.last_speed = speed_kph;
        }
        if !self.air.is_clear() || now - self.last_spoken < 30.0 {
            return;
        }
        if braking && self.braking_since >= 0.0 && self.before_brake >= 80.0 {
            let held = now - self.braking_since;
            if (0.2..=2.0).contains(&held) {
                if self.say("replay_braking", whole(self.before_brake), now) {
                    self.braking_since = -1.0;
                }
                return;
            }
        }
        if physics
            && now - self.last_spoken >= 90.0
            && speed_kph >= 80.0
            && (speed_kph - self.spoken_speed).abs() >= 20.0
        {
            if self.say("replay_speed", whole(speed_kph), now) {
                self.spoken_speed = speed_kph;
            }
            return;
        }
        if now - self.last_spoken < 100.0 {
            return;
        }
        for i in 0..self.history.len() {
            if self.used_history.contains(&i) {
                continue;
            }
            let fact = self.history[i].clone();
            if self.say("history_fact", fact, now) {
                self.used_history.insert(i);
            }
            return;
        }
    }

    fn say(&mut self, trigger: &str, value: String, now: f64) -> bool {
        let template = self.lines.random_response("Fred", trigger);
        if template.is_empty() {
            return false;
        }
        let Some(line) = text::format(&template, &[PhraseValue::Text(value)]) else {
            return false;
        };
        if !self.air.say(&line, "Fred", trigger) {
            return false;
        }
        self.last_spoken = now;
        true
    }
}
