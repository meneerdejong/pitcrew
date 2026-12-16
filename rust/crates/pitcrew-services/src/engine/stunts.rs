//! Port of `CoachingEngine.Stunts.cs`: Jack in the destruction mode (monster trucks) and the rally mode. As with
//! drift the count decides what happened; here only whether it is worth saying. The ordinary cooldowns hold.
//!
//! `RallyMode` is the engine's public `rally_mode`: a stage, not a circuit. Sliding on gravel is the technique, not a
//! mistake, a stage is driven once, and there is no field for Fred. Of the driving warnings damage, hits and brake
//! temperature remain.

use pitcrew_core::destruction::{StuntEvent, StuntEventKind};
use pitcrew_core::rally::{CarCondition, RallyEvent, RallyEventKind, RallyStageTracker, StageState};

use crate::phrases::dotnet::FmtArg;

use super::core::{format_or_template, safe_format};
use super::CoachingEngine;

// A combo under this score is no news.
const STUNT_COMBO_WORTH_MENTIONING: f32 = 3000.0;
// A hit on another car from this much damage (BeamNG's unit; heavy is 5000) is worth a "that one is flat".
const STUNT_HIT_WORTH_MENTIONING: f32 = 3000.0;
// One kilometre against the same kilometre of your best run: news only from this much. Measured on 30 September
// (Alsace Forêt, 4 runs): the ordinary spread per kilometre is 1-2 s; a mistake costs 7-14.
const RALLY_SECTOR_LOSS_WORTH_MENTIONING: f32 = 3.0;
const RALLY_SECTOR_GAIN_WORTH_MENTIONING: f32 = 2.0;
// Timed by PitCrew itself (BeamNG): standing still this soon after a hit is a crash, not a finish.
const RALLY_CRASH_STOP_SECONDS: f32 = 10.0;

fn seconds(s: f32) -> i32 {
    (s.abs().round_ties_even() as i32).max(1)
}

impl CoachingEngine {
    pub fn on_stunt_event(&mut self, e: &StuntEvent) {
        self.pump();
        if !self.destruction_mode {
            return;
        }
        let trigger = match e.kind {
            // What you do to the other cars first: that is what the mode is about
            StuntEventKind::Wreck => "stunt_wreck",
            StuntEventKind::Crush if e.value >= STUNT_HIT_WORTH_MENTIONING => "stunt_hit",
            StuntEventKind::Backflip | StuntEventKind::Frontflip | StuntEventKind::BarrelRoll => "stunt_flip",
            StuntEventKind::BigAir => "stunt_big_air",
            StuntEventKind::ComboBanked if e.points >= STUNT_COMBO_WORTH_MENTIONING => "stunt_combo",
            StuntEventKind::CrashLanding | StuntEventKind::Rollover => "stunt_crash",
            StuntEventKind::PartLost => "stunt_part_lost",
            _ => return,
        };
        if !self.can_speak(trigger) {
            return;
        }
        let message = self.response("Jack", trigger);
        if message.is_empty() {
            return;
        }
        self.speak(&message, "Jack", trigger);
    }

    /// A destruction run was saved: Jack says so for a new record, or when cars were wrecked.
    pub fn on_destruction_run_finished(&mut self, new_best: bool, cars_wrecked: i32) {
        self.pump();
        if !self.destruction_mode {
            return;
        }
        let trigger = if new_best {
            "destruction_new_best"
        } else if cars_wrecked > 0 {
            "destruction_run_wrecks"
        } else {
            ""
        };
        if trigger.is_empty() || !self.can_speak(trigger) {
            return;
        }
        let message = self.response("Jack", trigger);
        if message.is_empty() {
            return;
        }
        let line = safe_format(&message, &[cars_wrecked.into()]).unwrap_or(message);
        self.speak(&line, "Jack", trigger);
    }

    /// `tracker`: the stage after this event (times, reference, the state of the car). `pacenote`: the co-driver's
    /// last note (BeamNG rally mission), empty without one. It is read out before the corner, and standing still no
    /// new one comes: after an off it is the corner where it happened.
    pub fn on_rally_event(&mut self, e: &RallyEvent, tracker: &RallyStageTracker, pacenote: &str) {
        self.pump();
        let has_note = !crate::phrases::dotnet::is_blank(pacenote);
        let stats = tracker.stats();
        let delta_to_best = stats.delta_to_best;
        if e.kind == RallyEventKind::StageStarted {
            self.rally_sector_deltas.clear();
        }
        // Against the average of the earlier kilometres of this stage (0 for the first): a kilometre is only news
        // when it differs from your pace on this stage.
        let mut sector_vs_pace = f32::NAN;
        if e.kind == RallyEventKind::Split && !e.sector_delta.is_nan() {
            let average = if self.rally_sector_deltas.is_empty() {
                0.0
            } else {
                // Enumerable.Average of floats: summed as doubles
                (self.rally_sector_deltas.iter().map(|&d| f64::from(d)).sum::<f64>() / self.rally_sector_deltas.len() as f64) as f32
            };
            sector_vs_pace = e.sector_delta - average;
            self.rally_sector_deltas.push(e.sector_delta);
        }
        let crash_stop = e.kind == RallyEventKind::StageFinished
            && !tracker.game_timed()
            && !tracker.last_hit_time().is_nan()
            && tracker.time() - tracker.last_hit_time() < RALLY_CRASH_STOP_SECONDS;
        let trigger = match e.kind {
            RallyEventKind::StageFinished if crash_stop => return,
            RallyEventKind::StageFinished if !delta_to_best.is_nan() && delta_to_best < 0.0 => "rally_stage_best",
            RallyEventKind::StageFinished if stats.worst_sector_loss >= RALLY_SECTOR_LOSS_WORTH_MENTIONING => "rally_stage_done_where",
            RallyEventKind::StageFinished => "rally_stage_done",
            RallyEventKind::Split
                if e.sector_delta >= RALLY_SECTOR_LOSS_WORTH_MENTIONING && sector_vs_pace >= RALLY_SECTOR_LOSS_WORTH_MENTIONING =>
            {
                "rally_split_loss"
            }
            RallyEventKind::Split
                if e.sector_delta <= -RALLY_SECTOR_GAIN_WORTH_MENTIONING && sector_vs_pace <= -RALLY_SECTOR_GAIN_WORTH_MENTIONING =>
            {
                "rally_split_gain"
            }
            RallyEventKind::BackOnTheRoad => {
                if has_note {
                    "rally_back_on_road_note"
                } else {
                    "rally_back_on_road"
                }
            }
            RallyEventKind::Recovered => {
                if has_note {
                    "rally_recovered_note"
                } else {
                    "rally_recovered"
                }
            }
            // Only under way: "bring it to the finish" after the finish is nonsense (BeamNG, 30 September).
            RallyEventKind::ConditionWorse
                if tracker.condition() == CarCondition::Critical && tracker.phase() == StageState::Running =>
            {
                "rally_car_critical"
            }
            _ => return,
        };
        if !self.can_speak(trigger) {
            return;
        }
        // The state of the car is the engineer's: Carlo says it (he watches the damage on a stage).
        let coach = if trigger == "rally_car_critical" { "Carlo" } else { "Jack" };
        if coach == "Carlo" && !self.carlo_enabled() {
            return;
        }
        let message = self.response(coach, trigger);
        if message.is_empty() {
            return;
        }
        // {0} the kilometre, {1} whole seconds.
        let message = match trigger {
            "rally_split_loss" | "rally_split_gain" => {
                format_or_template(&message, &[FmtArg::from(e.value as i32), seconds(e.sector_delta).into()])
            }
            "rally_stage_done_where" => {
                format_or_template(&message, &[stats.worst_sector_km.into(), seconds(stats.worst_sector_loss).into()])
            }
            "rally_back_on_road_note" | "rally_recovered_note" => format_or_template(&message, &[pacenote.trim().into()]),
            _ => message,
        };
        self.speak(&message, coach, trigger);
    }
}
