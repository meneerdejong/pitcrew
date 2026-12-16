//! Port of `Coaching/CornerCoach.Limit.cs`.
//!
//! Jack against the car itself (10 November 2026). Everything else he says compares the driver with his own best pass,
//! so a driver who never trusts the car in a fast corner never hears it: his best is as careful as the rest. Here he
//! holds the session's corners against what the car can do ([`CarLimit`](crate::coaching::CarLimit), measured over
//! every PitCrew driver who drove it; [`LimitUse`] for how):
//!  - once a session in a practice, after enough laps: the kind of corner where the driver uses clearly less of the
//!    car than in the others, with the corner to start with, or the brakes when the corners are used and they are not;
//!  - a session later, when that share went up: how much grip he found;
//!  - when every kind of corner is used alike: that the time left is in the line and the exits.
//!
//! Dry running only, and not in qualifying (no homework there).

use std::sync::Arc;

use super::CornerCoach;
use crate::coaching::car_limits::CarLimit;
use crate::coaching::coach_messages::{CoachArg, CoachMessage, CoachMode, CornerCoachOutput, TurnRef};
use crate::coaching::corner_run::CornerRun;
use crate::coaching::limit_use::{LimitUse, LimitVerdict, LimitVerdictKind};
use crate::coaching::shared::GripBand;

fn band_word(band: GripBand) -> &'static str {
    match band {
        GripBand::Slow => "slow",
        GripBand::Medium => "medium",
        GripBand::Fast => "fast",
        _ => "braking",
    }
}

impl<O: CornerCoachOutput> CornerCoach<O> {
    /// Completed laps before Jack looks at the car's limit: every corner needs a handful of passes.
    pub const LIMIT_MIN_LAPS: i32 = 6;

    /// The share has to move this many points before the same kind of corner is spoken of again.
    pub const LIMIT_PROGRESS_POINTS: f32 = 3.0;

    pub(super) fn reset_limit(&mut self) {
        self.limit_said = false;
        self.limit_wet = false;
        self.limit_logged = String::new();
    }

    /// How the session stands against the car right now (for the log, the tools and the wrap).
    pub fn limit_verdict_now(&self) -> LimitVerdict {
        if self.limit_wet || self.wet {
            return LimitVerdict::nothing();
        }
        let runs: Vec<&[Arc<CornerRun>]> = self.session_runs.values().map(|list| list.as_slice()).collect();
        LimitUse::judge(self.car_limit.as_deref(), &runs)
    }

    /// At a lap line in a practice: the verdict, once, when there is one and there is time for it.
    pub(super) fn brief_limit(&mut self) {
        self.limit_wet |= self.wet; // a session with rain in it mixes two grips: nothing about the car's limit then
        let Some(car) = self.car_limit.clone() else {
            return;
        };
        if self.limit_said || self.mode != CoachMode::Technique || self.qualifying || self.limit_wet {
            return;
        }
        if self.completed_laps < Self::LIMIT_MIN_LAPS || self.final_map().is_none() || !self.time_for_new_work() {
            return;
        }
        let verdict = self.limit_verdict_now();
        let log = verdict.to_string();
        if log != self.limit_logged {
            self.out.log(&format!(
                "grens van de auto ({}, {} rijders): {log}",
                if car.from_class { format!("klasse {}", car.class) } else { car.car.clone() },
                car.drivers
            ));
            self.limit_logged = log;
        }
        let Some(msg) = self.limit_message(&verdict, false) else {
            return;
        };
        self.limit_said = true;
        self.enqueue(msg);
    }

    /// The line for a verdict, or `None` when there is nothing (new) to say. Remembers what was said for this car
    /// while the app runs: the same band at about the same share is not said again, a share that went up is progress.
    fn limit_message(&mut self, verdict: &LimitVerdict, wrap: bool) -> Option<CoachMessage> {
        let car = self.car_limit.clone()?;
        let key = format!("{}\n{}", car.game, if car.from_class { format!("class {}", car.class) } else { car.car.clone() });
        let mut msg = CoachMessage::with(3, "tech-limit");
        msg.max_delay = 240.0;

        // What was weak the last time and is clearly better now is progress, whatever today's verdict is (also when
        // that kind of corner is no longer the weak one: the driver should hear that it worked).
        let before = self.limit_said_for.get(&key).copied();
        if let Some((kind, band, percent)) = before.filter(|b| matches!(b.0, LimitVerdictKind::CornersWeak | LimitVerdictKind::BrakingWeak)) {
            let now = verdict.relative_percent(band).round_ties_even();
            if !now.is_nan() {
                if now - percent >= Self::LIMIT_PROGRESS_POINTS {
                    msg.push(
                        format!("cc_limit_progress_{}", band_word(band)),
                        vec![CoachArg::Percent(percent), CoachArg::Percent(now.min(100.0))],
                    );
                    self.limit_said_for.insert(key, (kind, band, now));
                    return Some(msg);
                }
                // The same kind of corner, about as far off as before: said already.
                if verdict.kind == kind && verdict.band == band {
                    return None;
                }
            }
        }
        if verdict.kind == LimitVerdictKind::None {
            return None;
        }
        if verdict.kind == LimitVerdictKind::AllUsed && before.is_some_and(|b| b.0 == LimitVerdictKind::AllUsed) {
            return None;
        }
        let band = verdict.band;
        let percent = verdict.percent.round_ties_even();

        match verdict.kind {
            LimitVerdictKind::CornersWeak => {
                let wings = band == GripBand::Fast && car.has_downforce() == Some(true);
                msg.push(
                    if wings { "cc_limit_fast_aero".to_string() } else { format!("cc_limit_{}", band_word(band)) },
                    vec![CoachArg::Percent(percent)],
                );
                if !wrap {
                    if let (Some(map), Some(weakest)) = (self.map.as_ref(), LimitUse::weakest_corner(verdict, band)) {
                        if let Some(turn) = map.turn_by_number(weakest.turn) {
                            msg.push("cc_limit_corner", vec![TurnRef::short(turn, map).into()]);
                        }
                    }
                }
            }
            LimitVerdictKind::BrakingWeak => {
                let gain = car.brake_aero_gain();
                let aero = !gain.is_nan() && gain >= CarLimit::AERO_CAR_FROM;
                msg.push(if aero { "cc_limit_braking_aero" } else { "cc_limit_braking" }, vec![CoachArg::Percent(percent)]);
            }
            LimitVerdictKind::AllUsed => {
                msg.push("cc_limit_all", vec![]);
            }
            _ => return None,
        }
        self.limit_said_for.insert(key, (verdict.kind, band, percent));
        Some(msg)
    }

    /// For the wrap at the end of a session in which the verdict was not said yet: the same line, without the corner.
    pub(super) fn add_limit_wrap(&mut self, msg: &mut CoachMessage) {
        self.limit_wet |= self.wet;
        if self.limit_said || self.car_limit.is_none() || self.qualifying || self.limit_wet || self.completed_laps < Self::LIMIT_MIN_LAPS {
            return;
        }
        let verdict = self.limit_verdict_now();
        let Some(line) = self.limit_message(&verdict, true) else {
            return;
        };
        self.limit_said = true;
        msg.phrases.extend(line.phrases);
    }
}
