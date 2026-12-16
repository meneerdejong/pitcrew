//! Port of `CoachingEngine.CalmMoments.cs`: layer 2 of the AI coaching in the engine (`ai::CalmMoments`). The lap's
//! facts at the lap line for Jack, Carlo's numbers when he made a strategy call, and every frame whether it is calm
//! enough for one of their AI lines. Off while the engine's `calm` is `None` (the AI tab's switch). Fred's AI lines go
//! through the commentary.

use std::sync::Arc;

use pitcrew_core::coaching::CornerDiagnosis;
use pitcrew_core::models::{PitMode, TelemetryData};
use pitcrew_core::strategy::EngineerMessage;

use crate::ai::calm_moments::{CalmMoments, CornerLoss, LapFacts};
use crate::phrases::L;

use super::CoachingEngine;

/// Seconds on a straight before it counts as one: not the short gap between two linked corners.
const STRAIGHT_SETTLE_SECONDS: f64 = 1.5;
/// Quiet after any coach line before the AI line may come.
const CALM_AFTER_LINE_SECONDS: f64 = 3.0;
/// What the line must leave before the next braking zone, besides its own length.
const BRAKE_ZONE_MARGIN_SECONDS: f64 = 1.5;

impl CoachingEngine {
    /// Jack's and Carlo's AI lines in calm moments; set by the app when the driver switches them on, `None` when off.
    pub fn calm(&self) -> Option<&Arc<CalmMoments>> {
        self.calm.as_ref()
    }

    pub fn set_calm(&mut self, calm: Option<Arc<CalmMoments>>) {
        self.calm = calm;
    }

    /// From `on_lap_completed`, after Jack's corner coach has the lap.
    pub(super) fn calm_lap_completed(&mut self, lap_time: f32, best_lap_time: f32, lap_number: i32, is_valid: bool) {
        let previous = self.calm_previous_lap;
        self.calm_previous_lap = lap_time;
        let Some(calm) = self.calm.clone() else {
            return;
        };
        if !self.jack_enabled() || self.drift_mode || self.rally_mode || lap_time <= 0.0 {
            return;
        }
        // A lap that ends in the pit lane: the line would come in the garage, if at all
        if self.latest_telemetry.as_ref().is_some_and(|t| t.pit_mode != PitMode::None) {
            return;
        }
        // The best before this lap: on_lap_completed is given the best including it
        let best_before = if best_lap_time > 0.0 && lap_time <= best_lap_time + 0.0005 { 0.0 } else { best_lap_time };
        calm.on_lap(&LapFacts {
            lap: lap_number,
            lap_time,
            valid: is_valid,
            best_lap: best_before,
            previous_lap: previous,
            offs: self.off_track_laps.contains(&(lap_number - 1)),
            corners: self.lap_corner_losses(),
            focus_corner: self.corner_coach.as_ref().and_then(|c| c.focus_turn()).map(|t| t.number),
        });
    }

    /// The corners where the lap just driven lost most against the best pass, as Jack measures them: each corner's
    /// latest pass, when it belongs to the latest lap measured.
    fn lap_corner_losses(&self) -> Vec<CornerLoss> {
        let mut losses = Vec::new();
        let Some(coach) = self.corner_coach.as_ref() else {
            return losses;
        };
        let Some(map) = coach.map() else {
            return losses;
        };
        let latest: Vec<_> =
            map.turns.iter().filter_map(|turn| coach.session_runs(turn.number).last().map(|run| (turn, run))).collect();
        let Some(lap) = latest.iter().map(|(_, run)| run.lap).max() else {
            return losses;
        };
        for (turn, run) in latest.iter().filter(|(_, run)| run.lap == lap && run.valid.get()) {
            let Some(best) = coach.best_run(turn.number).filter(|best| !Arc::ptr_eq(best, run)) else {
                continue;
            };
            let lost = run.tech_time() - best.tech_time();
            if lost < 0.05 {
                continue;
            }
            let differs = CornerDiagnosis::diagnose(&[run.as_ref()], best, turn, map)
                .iter()
                .filter(|f| f.score >= 1.0)
                .take(2)
                .map(CalmMoments::describe)
                .collect();
            losses.push(CornerLoss { corner: turn.number, name: turn.name.clone(), lost_s: lost, differs });
        }
        // OrderByDescending is a stable sort
        losses.sort_by(|a, b| b.lost_s.partial_cmp(&a.lost_s).unwrap_or(std::cmp::Ordering::Equal));
        losses.truncate(2);
        losses
    }

    /// From `flush_carlo_queue`, after Carlo said a call: a stop, fuel or the strategy (not the urgent ones: "box,
    /// box" needs no explaining). Only on track: from the garage the line would come too late.
    pub(super) fn calm_strategy_call(&mut self, message: &EngineerMessage, said: &str) {
        let Some(calm) = self.calm.as_ref() else {
            return;
        };
        if message.priority >= 3 || !matches!(message.topic.as_str(), "stop" | "fuel" | "strategy" | "raceplan") {
            return;
        }
        let Some(t) = self.latest_telemetry.as_ref().filter(|t| t.pit_mode == PitMode::None && t.speed_kph() >= 60.0) else {
            return;
        };
        let Some(snapshot) = self.engineer.as_ref().and_then(|e| e.latest_snapshot()) else {
            return;
        };
        calm.on_strategy_call(&CalmMoments::facts(snapshot, t.laps_completed, said));
    }

    /// From `analyze_telemetry` while racing: an AI line when one is ready and the moment is calm for it.
    pub(super) fn calm_tick(&mut self, t: &TelemetryData) {
        let Some(calm) = self.calm.clone() else {
            return;
        };
        // A straight: off the brake, wheel near straight, at speed
        let straight = t.brake < 0.05 && t.steering.abs() < 0.08 && t.speed_kph() > 80.0 && t.pit_mode == PitMode::None;
        if !straight {
            self.straight_since = None;
        } else if self.straight_since.is_none() {
            self.straight_since = Some(self.speech_now());
        }
        self.sync();

        let Some(line) = calm.take(|coach, seconds| self.calm_for(t, coach, seconds)) else {
            return;
        };
        let text = L::agree(&line.text);
        let mut core = self.core();
        let now = core.speech_now();
        core.last_coach_message = now;
        core.last_instruction_at = now;
        core.coach_message(&text, &line.coach);
        // Queued behind nothing (it's calm), and dropped if something still got in front for long
        if core.tts_enabled && core.tts.speech_available() {
            core.tts.speak_queued(&text, &line.coach, Some(3.0));
        }
    }

    /// Nothing else needs the air for `seconds`: the coaches have been quiet a moment, no countdown cue window, the
    /// spotter not holding the air, no car close ahead, the coach on and not asked to be quiet, and the car on a
    /// straight that lasts until the line is done.
    fn calm_for(&self, t: &TelemetryData, coach: &str, seconds: f64) -> bool {
        {
            let mut core = self.core();
            let on = if coach == "Carlo" { core.carlo_enabled } else { core.jack_enabled };
            if !on || core.current_frequency(coach) <= 0 || core.is_quiet(coach) {
                return false;
            }
            let now = core.speech_now();
            match self.straight_since {
                Some(since) if now - since >= STRAIGHT_SETTLE_SECONDS => {}
                _ => return false,
            }
            if now - core.last_coach_message < CALM_AFTER_LINE_SECONDS {
                return false;
            }
            if core.tts.running() && core.tts.is_busy() {
                return false;
            }
            if core.spotter_holding() {
                return false;
            }
        }
        let coach_ref = self.corner_coach.as_ref();
        if coach_ref.is_some_and(|c| c.cue_window_active()) || Self::traffic_ahead(t) {
            return false;
        }
        if let Some(map) = coach_ref.and_then(|c| c.map()).filter(|m| !m.turns.is_empty()) {
            if t.speed > 1.0 {
                let to_braking =
                    map.turns.iter().map(|turn| map.forward(t.lap_distance, turn.segment_start)).fold(f32::MAX, f32::min);
                if f64::from(to_braking / t.speed) < seconds + BRAKE_ZONE_MARGIN_SECONDS {
                    return false;
                }
            }
        }
        true
    }
}
