//! The weather, tactics against the other cars, and a stop under full course yellow.

use super::{RaceEngineer, DRY_CALLS_MAX, DRY_RECALL_LAPS};
use crate::championship::dotnet::contains_ignore_case;
use crate::strategy::engineer_sample::{EngineerSample, PitPhase};
use crate::strategy::engineer_values::{EngineerMessage, EngineerOutput, EngineerValue, StopWork};
use crate::strategy::race_plan::WeatherForecast;
use crate::strategy::strategy_calculator::StopReason;
use crate::strategy::tyre_compounds::{self, CompoundKind};

/// How much wetter it must get before Carlo calls for wets again after the driver stayed out (rain 0..1).
pub(super) const RAIN_RECALL_STEP: f32 = 0.1;

/// Rain (0..1) from which Carlo calls for wets this lap (`RAIN_HEAVY`), next lap (`RAIN_FRONT`, or `RAIN_DAMP` when
/// it rose by `RAIN_RISING` in 45 s or more); on wets, below `RAIN_DRY` for three minutes he calls the slicks. The
/// talk-back answer to "wets or slicks?" uses the same limits ([`rain_limits_for`]), so it never says other than his
/// call.
pub const RAIN_HEAVY: f32 = 0.25;
pub const RAIN_FRONT: f32 = 0.12;
pub const RAIN_DAMP: f32 = 0.04;
pub const RAIN_RISING: f32 = 0.03;
pub const RAIN_DRY: f32 = 0.02;

/// The rain limits of one game (see `RAIN_HEAVY`...).
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct RainLimits {
    pub heavy: f32,
    pub front: f32,
    pub damp: f32,
    pub dry: f32,
}

pub const DEFAULT_RAIN: RainLimits = RainLimits { heavy: RAIN_HEAVY, front: RAIN_FRONT, damp: RAIN_DAMP, dry: RAIN_DRY };

/// AMS2 gives light rain as 0.2 and puts it on as steps (0.2, 0.4, 0.6, 0.8). In 66 races of other players
/// (27 Oct 2026), on the tyres they started on, the slicks were as fast as their own dry laps up to 0.25 (0.0 to
/// +0.7 %, 100 laps) and 2.5 to 3.7 % slower above it. The default limits called for wets from 0.12, and from 0.04
/// when it rose: in 17 of the 30 races where it rose like that the rain never went past 0.2, and most of those calls
/// were not taken (a stop costs 25-60 s). Here the rising rain has no limit of its own: it goes past `front` first.
pub const AMS2_RAIN: RainLimits = RainLimits { heavy: 0.40, front: 0.25, damp: 0.25, dry: RAIN_DRY };

pub fn rain_limits_for(game: Option<&str>) -> RainLimits {
    match game {
        Some(game) if contains_ignore_case(game, "Automobilista") || contains_ignore_case(game, "AMS2") => AMS2_RAIN,
        _ => DEFAULT_RAIN,
    }
}

impl<O: EngineerOutput> RaceEngineer<O> {
    // ── Weather ──

    pub(super) fn forecast(&mut self, s: &EngineerSample) {
        if self.forecast_warned
            || self.plan.weather != WeatherForecast::RainExpected
            || self.plan.weather_change_lap <= 0
        {
            return;
        }
        if tyre_compounds::is_wet(self.compound) {
            return;
        }
        if s.lap_in_progress() == self.plan.weather_change_lap - 2 && s.lap_fraction() > 0.2 {
            self.forecast_warned = true;
            self.out.say(EngineerMessage::new(1, "weather", 30.0).add("ce_forecast_soon", vec![]));
        }
    }

    pub(super) fn weather(&mut self, s: &EngineerSample) {
        self.rain_history.push_back((s.time, s.rain));
        while self.rain_history.front().is_some_and(|first| s.time - first.0 > 90.0) {
            self.rain_history.pop_front();
        }
        let old = match self.rain_history.front() {
            Some(first) if s.time - first.0 >= 45.0 => first.1,
            _ => s.rain,
        };
        let rising = s.rain - old;
        let to_go = self.race_total_laps(Some(s)).0 - self.progress(s);
        let on_wets = tyre_compounds::is_wet(self.compound);

        let limits = rain_limits_for(Some(&self.game));
        if !on_wets && !self.rain_call_made && s.pit == PitPhase::None && to_go >= 2.0 && s.rain >= self.rain_recall_above
        {
            let heavy = s.rain >= limits.heavy;
            let front = s.rain >= limits.front || (s.rain >= limits.damp && rising >= RAIN_RISING);
            if heavy || front {
                self.rain_call_made = true;
                self.rain_at_call = s.rain;
                self.dry_from = f32::NAN;
                let lap = if heavy && s.lap_fraction() < 0.7 { s.lap_in_progress() } else { s.lap_in_progress() + 1 };
                self.force(lap, StopReason::Weather, self.wet_compound_for(s.rain));
                self.replan(s);
                let work = match self.stop_at(lap) {
                    Some(work) => work,
                    None => StopWork::new(0.0, true, self.wet_compound_for(s.rain), self.litres_per_lap()),
                };
                if lap == s.lap_in_progress() {
                    self.box_now_lap = lap;
                }
                self.announced_stop_lap = lap;
                self.spoken_stop = Some(lap);
                self.out.say(
                    EngineerMessage::new(if heavy { 3 } else { 2 }, "stop", 20.0)
                        .add(if heavy { "ce_rain_box_now" } else { "ce_rain_front" }, vec![work.into()]),
                );
            }
        }

        if on_wets {
            if s.rain < limits.dry {
                if self.dry_from.is_nan() {
                    self.dry_from = s.time;
                }
            } else {
                self.dry_from = f32::NAN;
            }

            if !self.dry_call_made
                && !self.dry_from.is_nan()
                && s.time - self.dry_from > 180.0
                && to_go >= 3.0
                && s.pit == PitPhase::None
                && s.lap_in_progress() >= self.dry_recall_lap
            {
                self.dry_call_made = true;
                let lap = s.lap_in_progress() + 1;
                self.force(lap, StopReason::Weather, CompoundKind::Unknown);
                self.forced_compound = self.best_dry_for_rest();
                self.replan(s);
                let work = match self.stop_at(lap) {
                    Some(work) => work,
                    None => StopWork::new(0.0, true, self.forced_compound, self.litres_per_lap()),
                };
                self.announced_stop_lap = lap;
                self.spoken_stop = Some(lap);
                self.out.say(EngineerMessage::new(2, "stop", 20.0).add("ce_drying", vec![work.into()]));
            }
        }
    }

    /// What happens at the planned stop on `lap`, when the plan has one there.
    fn stop_at(&self, lap: i32) -> Option<StopWork> {
        let stop = self.race.as_ref()?.stops.iter().find(|x| x.lap == lap)?;
        Some(self.work(Some(stop)))
    }

    /// The driver let a call for slicks pass: again after `DRY_RECALL_LAPS`, and after `DRY_CALLS_MAX` not at all
    /// (his choice).
    pub(super) fn dry_call_let_pass(&mut self, s: &EngineerSample) {
        self.dry_calls_let_pass += 1;
        self.dry_recall_lap =
            if self.dry_calls_let_pass >= DRY_CALLS_MAX { i32::MAX } else { s.lap_in_progress() + DRY_RECALL_LAPS };
    }

    fn best_dry_for_rest(&self) -> CompoundKind {
        let dry: Vec<CompoundKind> =
            self.compounds_seen.iter().copied().filter(|c| !tyre_compounds::is_wet(*c)).collect();
        if dry.is_empty() {
            return CompoundKind::Unknown;
        }
        if dry.contains(&CompoundKind::Soft) {
            CompoundKind::Soft
        } else {
            dry[0]
        }
    }

    pub(super) fn force(&mut self, lap: i32, reason: StopReason, compound: CompoundKind) {
        self.forced_lap = lap;
        self.forced_reason = reason;
        self.forced_compound = compound;
    }

    // ── Tactics against others ──

    pub(super) fn rivals(&mut self, s: &EngineerSample) {
        if s.cars.is_empty() || self.avg_lap_time() <= 0.0 || s.track_length <= 0.0 || s.position <= 0 {
            return;
        }
        let speed = s.track_length / self.avg_lap_time();
        let me = s.laps_completed as f32 * s.track_length + s.lap_distance;

        for c in &s.cars {
            if c.is_player || c.name.is_empty() {
                continue;
            }
            let was = self.car_in_pit.get(&c.name).copied().unwrap_or(false);
            self.car_in_pit.insert(c.name.clone(), c.in_pit);
            if !c.in_pit {
                self.car_before.insert(c.name.clone(), (c.position, s.position));
            }
            if !c.in_pit || was || s.pit != PitPhase::None {
                continue;
            }
            if s.time - self.last_rival_call < 60.0 {
                continue;
            }

            // Ahead or behind is decided by where he was before he boxed: from the pit entry on the order shuffles,
            // and a leader who boxes drops behind the player in the very sample that tells us he boxed (Carlo called
            // that "behind us has boxed for the undercut" and sent the player in a lap early, the second real drive).
            let (before_pos, before_my_pos) = self.car_before.get(&c.name).copied().unwrap_or((c.position, s.position));
            let gap = (((c.laps_completed as f32 * s.track_length + c.lap_distance) - me) / speed).abs();
            let next = self.race.as_ref().and_then(|r| r.next_stop()).map(|n| (n.lap, n.reason));

            if before_pos == before_my_pos - 1 && gap < 5.0 && next.is_none_or(|(lap, _)| lap > s.lap_in_progress()) {
                self.last_rival_call = s.time;
                self.out.say(
                    EngineerMessage::new(1, "rival", 10.0)
                        .add("ce_rival_ahead_pitted", vec![EngineerValue::DriverName(c.name.clone())]),
                );
            } else if let Some((_, next_reason)) = next.filter(|(lap, _)| {
                before_pos == before_my_pos + 1 && gap < 5.0 && (1..=3).contains(&(lap - s.lap_in_progress()))
            }) {
                self.last_rival_call = s.time;
                let lap = if s.lap_fraction() < 0.5 { s.lap_in_progress() } else { s.lap_in_progress() + 1 };
                // `StopReason.Tyres | (next.Reason & StopReason.Fuel)`
                let reason =
                    if next_reason.has(StopReason::Fuel) { StopReason::Tyres | StopReason::Fuel } else { StopReason::Tyres };
                self.force(lap, reason, CompoundKind::Unknown);
                self.replan(s);
                if lap == s.lap_in_progress() {
                    self.box_now_lap = lap;
                }
                self.announced_stop_lap = lap;
                self.spoken_stop = Some(lap);
                let work = match self.stop_at(lap) {
                    Some(work) => work,
                    None => self.work(None),
                };
                self.out.say(EngineerMessage::new(2, "stop", 15.0).add(
                    if lap == s.lap_in_progress() { "ce_rival_undercut_now" } else { "ce_rival_undercut_next" },
                    vec![EngineerValue::DriverName(c.name.clone()), work.into()],
                ));
            }
        }
    }

    pub(super) fn full_course_yellow(&mut self, s: &EngineerSample) {
        if !s.full_course_yellow {
            self.fcy_called = false;
            return;
        }
        if self.fcy_called || !s.pits_open || s.pit != PitPhase::None {
            return;
        }
        let Some((next_lap, next_reason)) = self.race.as_ref().and_then(|r| r.next_stop()).map(|n| (n.lap, n.reason))
        else {
            // The C# works out the laps to go before it looks at the stop.
            let _ = self.race_total_laps(Some(s));
            return;
        };
        let to_go = self.race_total_laps(Some(s)).0 - self.progress(s);
        if next_lap - s.lap_in_progress() > 5 || to_go < 3.0 {
            return;
        }

        self.fcy_called = true;
        let lap = if s.lap_fraction() < 0.7 { s.lap_in_progress() } else { s.lap_in_progress() + 1 };
        self.force(lap, next_reason, CompoundKind::Unknown);
        self.replan(s);
        if lap == s.lap_in_progress() {
            self.box_now_lap = lap;
        }
        self.announced_stop_lap = lap;
        self.spoken_stop = Some(lap);
        let work = match self.stop_at(lap) {
            Some(work) => work,
            None => self.work(None),
        };
        self.out.say(
            EngineerMessage::new(3, "stop", 12.0)
                .add(if lap == s.lap_in_progress() { "ce_fcy_box_now" } else { "ce_fcy_box_next" }, vec![work.into()]),
        );
    }
}
