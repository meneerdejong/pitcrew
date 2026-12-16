//! Port of `CoachingEngine.ForceFeedback.cs`: a wheel that clips (`coaching::FfbClipping`). After a lap where the
//! force feedback was past the wheel's full scale for a good part, once a session, with the corner where it clipped
//! most. Only RaceRoom gives the number, and only to a driver with a force feedback wheel.
//!
//! Carlo says it: in practice and qualifying at a quiet moment, in a race only once the flag has fallen.
//!
//! `ForceFeedbackDevices.Attached()` (DirectInput, Windows) is the engine's `force_feedback_probe`; without one the
//! answer is "unknown", as on Linux in the C#.

use pitcrew_core::models::{RaceState, SessionState, TelemetryData};

use super::core::{fixed, fixed32, percent, safe_format};
use super::CoachingEngine;

impl CoachingEngine {
    pub(super) fn reset_ffb_clipping(&mut self) {
        self.ffb_clipping.reset();
        self.ffb_signal.reset();
        self.ffb_report = None;
        self.ffb_done = false;
    }

    pub(super) fn update_ffb_clipping(&mut self, t: &TelemetryData) {
        let now = self.coach_now();
        if t.steering_force_raw.is_finite() {
            if let Some(lap) = self.ffb_signal.update(t, now) {
                self.awareness_log(lap.to_string());
            }
        }
        if self.ffb_done || !t.steering_force_output.is_finite() {
            return;
        }
        if let Some(report) = self.ffb_clipping.update(t, now) {
            self.ffb_report = Some(report);
        }
        let Some(r) = self.ffb_report.clone() else {
            return;
        };
        if !self.carlo_enabled() {
            return;
        }
        // Nothing to change in a race: after the flag
        if matches!(self.session_type, SessionState::Race | SessionState::FormationLap) && t.race_state != RaceState::Finished {
            return;
        }

        if self.force_feedback_wheel.is_none() {
            self.force_feedback_wheel = self.force_feedback_probe.as_ref().and_then(|probe| probe());
        }
        if self.force_feedback_wheel != Some(true) {
            self.ffb_done = true;
            self.awareness_log(format!(
                "Carlo ffb_clipping not said: no force feedback wheel ({} of the lap past full scale)",
                percent(r.share, 0)
            ));
            return;
        }
        let corner = self.corner_name_at(r.worst_at);
        let trigger = if corner.is_some() { "ffb_clipping_at" } else { "ffb_clipping" };
        if !self.can_speak(trigger) {
            return; // the report waits for a quiet moment
        }
        let msg = self.response("Carlo", trigger);
        let line = if msg.is_empty() {
            None
        } else {
            match &corner {
                Some(corner) => safe_format(&msg, &[corner.as_str().into()]),
                None => Some(msg),
            }
        };
        let line = line.unwrap_or_default();
        if line.is_empty() || line.contains('{') {
            self.ffb_done = true;
            self.awareness_log(format!("Carlo {trigger}: no line"));
            return;
        }
        if !self.speak(&line, "Carlo", trigger) {
            return;
        }
        self.ffb_done = true;
        self.awareness_log(format!(
            "Carlo {trigger}: the wheel clipped {} of the lap ({} s), most at {} m",
            percent(r.share, 0),
            fixed(r.seconds, "F1"),
            fixed32(r.worst_at, "F0")
        ));
    }
}
