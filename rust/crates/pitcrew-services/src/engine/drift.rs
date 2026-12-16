//! Port of `CoachingEngine.Drift.cs`: Jack as drift coach. The `DriftScorer` decides what happened; here only whether
//! it is worth saying. The ordinary cooldowns (`can_speak`) hold here too, so Jack does not comment on every chain.
//!
//! `DriftMode` and `DestructionMode` are the engine's public `drift_mode` and `destruction_mode`.

use pitcrew_core::drift::{DriftEvent, DriftEventKind};

use super::CoachingEngine;

// Chains under this score are too small to say something about.
const DRIFT_CHAIN_WORTH_MENTIONING: f32 = 800.0;
const DRIFT_MULTIPLIER_WORTH_MENTIONING: f32 = 2.0;
// Room to the wall (m) under which a near miss is worth saying.
const DRIFT_NEAR_MISS_WORTH_MENTIONING: f32 = 0.4;

impl CoachingEngine {
    /// `e`: the event from the scorer. `chains_banked_this_run`: the chains banked in this run, after this event.
    pub fn on_drift_event(&mut self, e: &DriftEvent, chains_banked_this_run: i32) {
        self.pump();
        if !self.drift_mode || self.destruction_mode {
            return;
        }
        let trigger = match e.kind {
            // The first chain of a run is always "the best"; only after that a record is news.
            DriftEventKind::NewBestChain if chains_banked_this_run > 1 && e.points >= DRIFT_CHAIN_WORTH_MENTIONING => {
                "drift_new_best"
            }
            DriftEventKind::ChainBanked if e.points >= DRIFT_CHAIN_WORTH_MENTIONING && e.value >= 2.0 => "drift_chain_banked",
            DriftEventKind::DirectionChange if e.multiplier >= DRIFT_MULTIPLIER_WORTH_MENTIONING => "drift_good_transition",
            DriftEventKind::ChainLostSpin if e.points >= DRIFT_CHAIN_WORTH_MENTIONING => "drift_chain_lost_spin",
            DriftEventKind::ChainLostHit if e.points >= DRIFT_CHAIN_WORTH_MENTIONING => "drift_chain_lost_hit",
            DriftEventKind::ThrottleLifted => "drift_throttle_lift",
            // Only the really tight ones: 40 cm past a wall is news, 50 is not.
            DriftEventKind::NearMiss if e.value <= DRIFT_NEAR_MISS_WORTH_MENTIONING => "drift_near_miss",
            DriftEventKind::Tandem => "drift_tandem",
            DriftEventKind::Full360 => "drift_360",
            DriftEventKind::PartLost => "drift_part_lost",
            DriftEventKind::ChainLostCrash => "drift_crash",
            DriftEventKind::AngleTooShallow => "drift_angle_shallow",
            DriftEventKind::AngleTooDeep => "drift_angle_deep",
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
}
