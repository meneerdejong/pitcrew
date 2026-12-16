//! The race: the plan before the start, the sum again every lap, the stop calls, the race length and the fuel.

use super::{RaceEngineer, STOPS_PASSED_MOST};
use crate::championship::dotnet::{clamp_f32, contains_ignore_case};
use crate::setup::setup_model::SetupParam;
use super::fixed;
use crate::strategy::engineer_sample::{EngineerSample, PitPhase};
use crate::strategy::engineer_values::{EngineerMessage, EngineerOutput, EngineerValue, StopWork, TrafficRef};
use crate::strategy::race_plan::{RaceLength, WeatherForecast};
use crate::strategy::strategy_calculator::{self, PlannedStop, StopReason, StrategyInput, StrategyResult};
use crate::strategy::tyre_compounds::{self, CompoundKind};
use crate::strategy::{maxf, minf};

/// Where the others are when you come out of the pits, and roughly what that costs you.
struct RejoinForecast {
    cost: f32,
    traffic: TrafficRef,
}

/// A stop for fuel only (no tyres, no obligation, no weather).
fn fuel_only(stop: Option<&PlannedStop>) -> bool {
    stop.is_some_and(|stop| stop.reason == StopReason::Fuel && !stop.change_tyres)
}

impl<O: EngineerOutput> RaceEngineer<O> {
    pub(super) fn race_tick(&mut self, s: &EngineerSample) {
        // While the game loads or restarts a race the tank reads empty (ACC: fuel 0, engine off, for up to 75 seconds
        // after a restart, 11 November 2026). A brief made then said "0.0 litres in the tank" and planned a stop on
        // lap 1. A tank that really is empty shows while the car moves.
        // The same reading made "fuel critical, box now" and a stop for 11 litres at the moment of the restart:
        // nothing is planned or called until the tank can be read.
        let fuel_readable = s.fuel_litres >= 0.5 || s.speed > 5.0;
        if !fuel_readable {
            return;
        }
        if !self.pre_race_said && s.time - self.session_start > 9.0 {
            self.pre_race_brief(s);
        }
        if !s.race_started {
            return;
        }
        if self.race_start.is_nan() {
            self.race_start = s.time;
        }
        if !self.pre_race_said {
            self.pre_race_brief(s);
        }

        if self.race.is_none() && self.litres_per_lap() > 0.0 && s.laps_completed >= 1 {
            self.replan(s);
        }

        self.track_car_laps(s);
        self.forecast(s);
        self.weather(s);
        self.rivals(s);
        self.full_course_yellow(s);
        self.stop_calls(s);
        self.critical_fuel(s);
    }

    pub(super) fn pre_race_brief(&mut self, s: &EngineerSample) {
        self.pre_race_said = true;
        let lpl = self.litres_per_lap();

        // Already out on the grid (or on the formation lap): nothing can go in the car any more, so the plan is the
        // one with what is on board, and only when there is something to do (a stop to enter in the pit strategy,
        // fuel to save): the lights are near. AC EVO starts the race session on the grid, 16 s before the lights go
        // out, and "start with 41 litres" came during the lights with 120 on board (Spa, 22 October). Enough on
        // board: the plan follows after the first lap (replan).
        let on_grid = !s.race_started && s.in_car && s.pit == PitPhase::None;

        // Before the start: what to put in the car and what to enter in the pit strategy, whatever the tank holds
        // now.
        if !s.race_started && !on_grid {
            if self.plan.fuel_multiplier <= 0.0 || lpl <= 0.0 {
                self.out.say(EngineerMessage::new(1, "strategy", 90.0).add(
                    if self.plan.fuel_multiplier <= 0.0 { "ce_prerace_fuel_off" } else { "ce_prerace_no_data" },
                    vec![],
                ));
            } else {
                self.say_race_fuel_plan(s, true);
            }
            return;
        }

        let (total, timed) = self.race_total_laps(Some(s));
        let mut m = EngineerMessage::new(1, "strategy", 45.0);

        if self.plan.fuel_multiplier <= 0.0 || lpl <= 0.0 || total <= 0.0 {
            if on_grid {
                return;
            }
            m.push(if self.plan.fuel_multiplier <= 0.0 { "ce_prerace_fuel_off" } else { "ce_prerace_no_data" }, vec![]);
            self.out.say(m);
            return;
        }

        let plan = strategy_calculator::plan(&self.input(Some(s), total, false));
        if on_grid && plan.stops.is_empty() && plan.fuel_save_per_lap <= 0.0 {
            return;
        }
        self.spoken_known = true;
        self.spoken_stop = plan.next_stop().map(|n| n.lap);
        if plan.fuel_save_per_lap > 0.0 {
            self.last_save_lap = s.laps_completed;
        }
        m.push("ce_plan_race_intro", vec![]);
        let minutes =
            if s.session_time_remaining > 0.0 { s.session_time_remaining / 60.0 } else { self.plan.minutes as f32 };
        Self::add_distance(&mut m, total, timed, lpl, minutes);
        self.add_live_body(&mut m, &plan, s.fuel_litres);
        self.race = Some(plan);
        if self.plan.weather == WeatherForecast::RainExpected && self.plan.weather_change_lap > 0 {
            m.push("ce_plan_forecast_rain", vec![EngineerValue::LapNumber(self.plan.weather_change_lap)]);
        }
        self.out.say(m);
        self.publish(Some(s));
    }

    pub(super) fn add_distance(m: &mut EngineerMessage, total: f32, timed: bool, lpl: f32, minutes: f32) {
        if timed {
            m.push(
                "ce_plan_minutes",
                vec![EngineerValue::Minutes(minutes), EngineerValue::LapCount(total), EngineerValue::LitresPerLap(lpl)],
            );
        } else {
            m.push("ce_plan_laps", vec![EngineerValue::LapCount(total), EngineerValue::LitresPerLap(lpl)]);
        }
    }

    /// The plan with the fuel that is in the car now.
    fn add_live_body(&self, m: &mut EngineerMessage, r: &StrategyResult, fuel_on_board: f32) {
        if r.fuel_save_per_lap > 0.0 {
            m.push(
                "ce_plan_short_no_refuel",
                vec![
                    EngineerValue::Litres(r.litres_short_without_stop),
                    EngineerValue::LitresPerLap(r.fuel_save_per_lap),
                ],
            );
            return;
        }
        if r.stops.is_empty() {
            m.push(
                "ce_plan_onboard_ok",
                vec![EngineerValue::Litres(fuel_on_board), EngineerValue::Litres(maxf(0.0, r.margin_at_flag))],
            );
            m.push("ce_plan_no_stop", vec![]);
            return;
        }
        m.push("ce_plan_onboard", vec![EngineerValue::Litres(fuel_on_board)]);
        self.add_stops(m, r, false);
    }

    /// `strategy`: before the start, worded as what to enter in the pit strategy of the game.
    pub(super) fn add_stops(&self, m: &mut EngineerMessage, r: &StrategyResult, strategy: bool) {
        let first = &r.stops[0];
        if r.stops.len() == 1 {
            m.push(
                if strategy { "ce_plan_set_one_stop" } else { "ce_plan_one_stop" },
                vec![EngineerValue::LapNumber(first.lap), self.work(Some(first)).into()],
            );
        } else {
            m.push(
                if strategy { "ce_plan_set_stops" } else { "ce_plan_stops" },
                vec![
                    EngineerValue::StopCount(r.stops.len() as i32),
                    EngineerValue::LapNumber(first.lap),
                    self.work(Some(first)).into(),
                ],
            );
        }
    }

    pub(super) fn work(&self, stop: Option<&PlannedStop>) -> StopWork {
        match stop {
            None => StopWork::new(0.0, false, CompoundKind::Unknown, self.litres_per_lap()),
            Some(stop) => StopWork::new(stop.fuel_to_add, stop.change_tyres, stop.compound, self.litres_per_lap()),
        }
    }

    /// The race plan as it stands now (`None` outside a race, or before Carlo knows the length and the usage): for
    /// the driver's questions (TalkBack).
    pub fn race_plan_now(&self) -> Option<&StrategyResult> {
        if self.race_like() {
            self.race.as_ref()
        } else {
            None
        }
    }

    /// What happens at `stop`, as Carlo says it when he calls it.
    pub fn work_for(&self, stop: Option<&PlannedStop>) -> StopWork {
        self.work(stop)
    }

    fn next_stop(&self) -> Option<&PlannedStop> {
        self.race.as_ref().and_then(|r| r.next_stop())
    }

    /// Every lap: does the plan still hold? Big shifts are reported.
    pub(super) fn race_lap(&mut self, s: &EngineerSample) {
        let (leader, _) = self.leader(s, self.progress(s));
        if self.leader_trail.back().is_some_and(|last| leader < last.1) {
            self.leader_trail.clear();
        }
        self.leader_trail.push_back((s.time, leader));
        while self.leader_trail.len() > 6 {
            self.leader_trail.pop_front();
        }

        // An announced stop that was not made: the driver is staying out.
        let missed =
            self.announced_stop_lap > 0 && self.announced_stop_lap < s.lap_in_progress() && s.pit == PitPhase::None;
        let mut missed_fuel_only = false;
        if missed {
            let skipped: Option<PlannedStop> = self
                .race
                .as_ref()
                .and_then(|r| r.stops.iter().find(|x| x.lap == self.announced_stop_lap))
                .cloned();
            missed_fuel_only = skipped.is_none() || fuel_only(skipped.as_ref());
            if missed_fuel_only {
                self.staying_out = true;
            }
            // Stayed out while it rains (or dries): look again and call it again.
            // Not on the next lap, though: only once it is clearly wetter than at the last call (RAIN_RECALL_STEP). In
            // another player's Silverstone race (replayed 23 Oct 2026) the rain rose slowly, the slicks held their
            // pace until about 0.35, and "box for wets" came on seventeen laps in a row.
            if let Some(skipped) = skipped.as_ref() {
                if skipped.reason.has(StopReason::Weather) {
                    if self.dry_call_made {
                        self.dry_call_let_pass(s);
                    }
                    self.rain_call_made = false;
                    self.dry_call_made = false;
                    self.rain_recall_above = self.rain_at_call + super::tactics::RAIN_RECALL_STEP;
                }
                // A mandatory or tyre stop that was not made is still due: the plan must not slide it to the middle
                // of what is left. The third real drive: "box in lap 12", missed by one lap, and Carlo moved it to
                // lap 16 of 22.
                else if skipped.reason.has(StopReason::Mandatory | StopReason::Tyres) {
                    // Once more on this lap, and after that the driver is staying out (STOPS_PASSED_MOST)
                    self.stops_passed += 1;
                    if self.stops_passed < STOPS_PASSED_MOST {
                        self.force(s.lap_in_progress(), skipped.reason, CompoundKind::Unknown);
                    } else {
                        self.staying_out = true;
                        let text = format!(
                            "Carlo: stop passed {} times, not called again (fuel and weather keep their own calls)",
                            self.stops_passed
                        );
                        self.out.log(&text);
                    }
                }
            }
            self.announced_stop_lap = -1;
            self.box_now_lap = -1;
        }

        // The line crossed in the pit lane: the stop is being made. Its own "stop done" replans once it is over; a
        // plan made now still has the stop ahead and moved it on (28 Oct 2026, RaceRoom Imola: "New plan, we pit in
        // lap 8" while the car stood in its box for the mandatory stop).
        if s.pit != PitPhase::None {
            return;
        }

        self.replan(s);
        let Some(after) = self.race.clone() else {
            // No race length (the game gives none and the race plan is empty): "two clean laps and I will give you
            // the plan" was followed by nothing for the whole race (Assetto Corsa replays, 17 Oct). Then at least how
            // far the fuel goes.
            if !self.range_said
                && self.litres_per_lap() > 0.0
                && s.fuel_litres > 0.0
                && self.plan.fuel_multiplier > 0.0
                && self.race_total_laps(Some(s)).0 <= 0.0
            {
                self.range_said = true;
                let lpl = self.litres_per_lap();
                self.out.say(EngineerMessage::new(1, "strategy", 40.0).add(
                    "ce_fuel_range",
                    vec![EngineerValue::LitresPerLap(lpl), EngineerValue::LapCount((s.fuel_litres / lpl).floor())],
                ));
            }
            return;
        };
        let now: Option<i32> = after.next_stop().map(|n| n.lap);

        // Nothing said about the plan yet (before the start there were no numbers): now there is.
        if !self.spoken_known {
            self.spoken_known = true;
            self.spoken_stop = now;
            let mut m = EngineerMessage::new(1, "strategy", 40.0);
            m.push("ce_plan_race_intro", vec![]);
            self.add_live_body(&mut m, &after, s.fuel_litres);
            self.out.say(m);
            if after.fuel_save_per_lap > 0.0 {
                self.last_save_lap = s.laps_completed;
            }
            return;
        }

        // Stayed out for a fuel stop: that is his choice. Say once what it costs to make it like this, and then do
        // not call "box" again every lap - only when it really is gone (critical_fuel).
        if self.staying_out && fuel_only(after.next_stop()) {
            if missed {
                // What is really short to the line (without the margin), per lap.
                let lpl = self.litres_per_lap();
                let margin = maxf(0.3, self.plan.reserve_laps * 0.5) * lpl;
                let short0 = maxf(0.0, after.litres_short_without_stop - margin);
                let per_lap = short0 / maxf(after.laps_to_go, 1.0);
                let mut m = EngineerMessage::new(2, "strategy", 25.0);
                if per_lap > 0.3 * lpl {
                    // That much saving cannot be done: in after all, this lap.
                    self.staying_out = false;
                    m.push("ce_stay_out_impossible", vec![EngineerValue::LitresPerLap(per_lap)]);
                } else if short0 <= 0.05 {
                    m.push("ce_stay_out_ok", vec![]);
                } else {
                    m.push(
                        "ce_stay_out_save",
                        vec![EngineerValue::Litres(short0), EngineerValue::LitresPerLap(per_lap)],
                    );
                }
                self.out.say(m);
            }
            self.spoken_stop = now;
            self.final_stint(s, &after);
            return;
        }

        // Is the plan really different from what Carlo said? Only report it when it stays so for two laps (in a
        // timed race the distance moves with the lap time, and then you do not want a back-and-forth), unless the
        // stop is close.
        let mut differs = now.is_none() != self.spoken_stop.is_none()
            || matches!((now, self.spoken_stop), (Some(a), Some(b)) if (a - b).abs() >= 2);
        // Saving to skip the stop was offered and still does it: no "new plan, box in lap 24" over it (the Laguna
        // Seca race of 21 October had both within 80 seconds). The stop comes back once the saving can no longer
        // close the gap.
        if differs
            && self.skip_stop_offered
            && now.is_some()
            && self.spoken_stop.is_none()
            && fuel_only(after.next_stop())
            && after.litres_short_without_stop / maxf(after.laps_to_go, 1.0) <= 0.1 * self.litres_per_lap()
        {
            differs = false;
        }
        if !differs {
            self.pending_count = 0;
        } else if missed && !missed_fuel_only {
            // A mandatory or tyre stop missed: the new "box" follows by itself.
            self.spoken_stop = now;
            self.pending_count = 0;
        } else {
            self.pending_count = if self.pending_stop == now { self.pending_count + 1 } else { 1 };
            self.pending_stop = now;
            let urgent = now.is_some_and(|n| n - s.lap_in_progress() <= 2);
            // A stop more is reported quickly; a stop less only when it makes it with room (a lap of margin) and
            // stays so for three laps. Otherwise it goes back and forth in a tight race.
            let dropping = now.is_none() && self.spoken_stop.is_some();
            let ready = if dropping {
                self.pending_count >= 3 && after.margin_at_flag >= self.litres_per_lap()
            } else {
                self.pending_count >= 2 || urgent
            };
            if ready {
                self.pending_count = 0;
                self.spoken_stop = now;
                let mut m = EngineerMessage::new(2, "strategy", 25.0);
                if now.is_none() && after.fuel_save_per_lap <= 0.0 && after.laps_to_go >= 1.5 {
                    m.push(
                        if after.margin_at_flag < 0.3 * self.litres_per_lap() {
                            "ce_plan_changed_no_stop_tight"
                        } else {
                            "ce_plan_changed_no_stop"
                        },
                        vec![EngineerValue::Litres(maxf(0.0, after.margin_at_flag))],
                    );
                }
                match now {
                    None => self.announced_stop_lap = -1,
                    Some(lap) => {
                        m.push(
                            "ce_plan_changed_stop",
                            vec![EngineerValue::LapNumber(lap), self.work(after.next_stop()).into()],
                        );
                        // This is the announcement at once; not "box in lap ..." again right after it.
                        self.announced_stop_lap = lap;
                    }
                }
                if !m.phrases.is_empty() {
                    self.out.say(m);
                }
            }
        }

        self.fuel_saving(s, &after);
        self.final_stint(s, &after);
        self.in_car_adjustments(s);
    }

    pub(super) fn replan(&mut self, s: &EngineerSample) {
        let (total, _) = self.race_total_laps(Some(s));
        if total <= 0.0 || self.litres_per_lap() <= 0.0 {
            self.race = None;
            return;
        }

        if self.forced_lap > 0 && self.forced_lap < s.lap_in_progress() {
            self.forced_lap = 0;
        }
        let mut race = strategy_calculator::plan(&self.input(Some(s), total, false));

        // An announced stop (or one named in the plan) stays as long as the plan still needs a stop nearby and the
        // fuel makes it: not a different lap called every lap because the consumption wobbles a tenth. When no stop
        // is needed any more, it lapses (race_lap reports that).
        let anchor = if self.announced_stop_lap >= s.lap_in_progress() {
            self.announced_stop_lap
        } else {
            match self.spoken_stop {
                Some(spoken) if spoken >= s.lap_in_progress() => spoken,
                _ => -1,
            }
        };
        // A mandatory stop that was announced is held longer than the three laps of a fuel stop: without a fuel need
        // it is placed in the middle of what is left, and that middle slides on with every lap that is driven ("box
        // in 12" became "box in 16" at the start of lap 12 in the third real drive).
        let tolerance = if race.next_stop().is_some_and(|n| n.reason.has(StopReason::Mandatory)) { 8 } else { 3 };
        if self.forced_lap == 0 && anchor > 0 {
            if let Some((next_lap, next_reason)) = race.next_stop().map(|n| (n.lap, n.reason)) {
                if next_lap != anchor && (next_lap - anchor).abs() <= tolerance {
                    let lpl = self.litres_per_lap();
                    let reach = (s.fuel_litres - self.plan.reserve_laps * 0.5 * lpl) / lpl;
                    if anchor as f32 - self.progress(s) <= reach {
                        self.forced_lap = anchor;
                        self.forced_reason = next_reason;
                        self.forced_compound = CompoundKind::Unknown;
                        race = strategy_calculator::plan(&self.input(Some(s), total, false));
                        self.forced_lap = 0;
                        self.forced_reason = StopReason::None;
                    }
                }
            }
        }
        self.race = Some(race);
    }

    pub(super) fn progress(&self, s: &EngineerSample) -> f32 {
        if self.race_like() && !s.race_started {
            return 0.0;
        }
        let mut frac = s.lap_fraction();
        // On the grid (before the line) the distance is still at the end of the previous lap.
        if s.laps_completed == 0 && frac > 0.8 && (self.race_start.is_nan() || s.time - self.race_start < 60.0) {
            frac = 0.0;
        }
        s.laps_completed as f32 + frac
    }

    /// The race distance in laps, and whether it is a timed race. In the race itself the game knows it (laps, or the
    /// clock); before that it comes from the plan, and in a timed race from the lap time.
    pub(super) fn race_total_laps(&mut self, s: Option<&EngineerSample>) -> (f32, bool) {
        if let Some(s) = s.filter(|_| self.race_like()) {
            if s.laps_in_event > 0 {
                return (s.laps_in_event as f32, false);
            }
            // The clock has run out: what is left is the lap that is running and, in AMS2, the one after it. The
            // plan-based estimate further down does not know that time is up: on its last lap the third real drive
            // was told "box for a splash of fuel" and "fuel critical, one lap left" thirty seconds before the flag,
            // because Carlo counted one lap more.
            // The clock and the flag belong to the leader: the race ends when the leader finishes the lap after the
            // one that was running at zero, and everybody on the lead lap drives that many laps. Counting from the
            // player's own position was a lap short whenever the leader crossed the line before zero and the player
            // after it: Spa, 27 September, P5, Carlo said "15 laps, 4.5 litres to spare, push" with 104 seconds on
            // the clock; the race was 16 laps and the car took the flag with 1.0 litre. The day before at Daytona
            // (P5, "about 18 laps", 20 run) it ran dry on the last lap.
            let progress = self.progress(s);
            let (leader, laps_down) = self.leader(s, progress);
            // The plan says whether the race ends one lap after the clock. When it is not filled in (the first real
            // test race was "30 min +1 lap" with an empty plan and Carlo promised 5 litres to spare, then ran the car
            // to 0.0), plan for the extra lap: a lap of fuel too many costs a little weight, one too few a stranded
            // car.
            let extra: f32 = if self.plan.is_set() {
                if self.extra_lap_after_clock() {
                    1.0
                } else {
                    0.0
                }
            } else {
                1.0
            };
            if self.clock_seen && s.race_started && s.session_time_remaining <= 0.0 {
                if self.expiry_lap == 0 {
                    self.expiry_lap = leader.floor() as i32 + 1;
                }
                return (self.expiry_lap as f32 + extra - laps_down as f32, true);
            }
            let pace = self.race_length_pace(Some(s));
            if s.session_time_remaining > 0.0 && pace > 0.0 {
                self.clock_seen = true;
                // A leader clearly quicker than you (another class, or you are being lapped) laps you again and
                // again: your laps are counted at your own pace, up to the moment the leader takes the flag. Counted
                // as the leader's laps minus the laps you are down now, a GT3 in the LMDh-led Laguna Seca race of
                // 21 October was planned two or three laps too many: "3.5 litres short" and "new plan, box in lap 24"
                // early on, "we make the end, 3.5 litres to spare" later.
                let own = self.own_race_pace();
                let leader_pace = self.leader_pace();
                if own > 0.0 && leader_pace > 0.0 && own > leader_pace * 1.04 {
                    let leader_at_zero = leader + s.session_time_remaining / leader_pace;
                    let leader_flag_in =
                        s.session_time_remaining + (leader_at_zero.ceil() - leader_at_zero + extra) * leader_pace;
                    let frac_mine = progress - progress.floor();
                    return (progress + (frac_mine + leader_flag_in / own).ceil() - frac_mine, true);
                }
                let frac = leader - leader.floor();
                let to_go = (frac + s.session_time_remaining / pace).ceil() - frac;
                return (leader + to_go + extra - laps_down as f32, true);
            }
        }
        if !self.plan.is_set() {
            return (0.0, false);
        }
        if self.plan.length_kind == RaceLength::Laps {
            return (self.plan.laps as f32, false);
        }
        let plan_pace = self.race_length_pace(None);
        let total = if plan_pace > 0.0 {
            (self.plan.minutes as f32 * 60.0 / plan_pace).ceil() + if self.extra_lap_after_clock() { 1.0 } else { 0.0 }
        } else {
            0.0
        };
        (total, true)
    }

    /// The leader's progress in laps (laps completed plus the part of the lap driven) and how many whole laps the
    /// player is behind. Without a usable leader in the list (the player leads, no participant data, a bogus entry)
    /// it is the player's own progress.
    fn leader(&self, s: &EngineerSample, player_progress: f32) -> (f32, i32) {
        if !self.race_like() || !s.race_started || s.position <= 1 || s.track_length <= 0.0 {
            return (player_progress, 0);
        }
        for c in &s.cars {
            if c.position != 1 || c.is_player {
                continue;
            }
            let mut frac = clamp_f32(c.lap_distance / s.track_length, 0.0, 0.999);
            // On the grid (before the line) the distance is still at the end of the previous lap, as for the player.
            if c.laps_completed == 0 && frac > 0.8 && (self.race_start.is_nan() || s.time - self.race_start < 60.0) {
                frac = 0.0;
            }
            let lead = c.laps_completed as f32 + frac;
            // Behind the player (the lap counter and the distance change on different ticks at the line) or far
            // ahead: not trusted.
            if lead < player_progress || lead - player_progress > 5.0 {
                return (player_progress, 0);
            }
            return (lead, (lead - player_progress).floor() as i32);
        }
        (player_progress, 0)
    }

    /// The leader's lap time over the last laps, from where the leader was at each of the player's lap ends; 0 if
    /// unknown.
    fn leader_pace(&self) -> f32 {
        if self.leader_trail.len() < 2 {
            return 0.0;
        }
        let (t0, p0) = self.leader_trail[0];
        let (t1, p1) = self.leader_trail[self.leader_trail.len() - 1];
        if p1 - p0 >= 1.5 {
            (t1 - t0) / (p1 - p0)
        } else {
            0.0
        }
    }

    /// The lap time that decides how many laps a timed race has: the faster of the player's recent laps and the
    /// leader's pace, or, until the leader's pace is known (before the start and the first laps), the best clean lap.
    /// The median of the last five practice laps at Spa was 136 seconds because of a slow lap and the cool-down (the
    /// laps were 125), and made a 16-lap race 15; at Daytona the median of the race before (107 s, traffic) made a
    /// 20-lap race 18.
    fn race_length_pace(&self, s: Option<&EngineerSample>) -> f32 {
        let avg = self.avg_lap_time();
        let leader = if s.is_some_and(|s| s.race_started) { self.leader_pace() } else { 0.0 };
        let other = if leader > 0.0 { leader } else { self.best_lap_time() };
        if avg <= 0.0 {
            return other;
        }
        if other > 0.0 {
            minf(avg, other)
        } else {
            avg
        }
    }

    /// Your own lap time for counting your laps: the recent laps, but no slower than your best by more than 1% (a
    /// spin in the last laps would make the race a lap shorter than it is, and running dry costs more than a litre
    /// too many).
    fn own_race_pace(&self) -> f32 {
        let (avg, best) = (self.avg_lap_time(), self.best_lap_time());
        if avg <= 0.0 {
            return best;
        }
        if best > 0.0 {
            minf(avg, best * 1.01)
        } else {
            avg
        }
    }

    /// The best clean lap of this session, or of the history when this session has none yet; 0 if unknown.
    pub fn best_lap_time(&self) -> f32 {
        // `Enumerable.Min`: the lowest, a NaN below everything.
        let mine = if self.lap_times.is_empty() {
            0.0
        } else if self.lap_times.iter().any(|x| x.is_nan()) {
            f32::NAN
        } else {
            self.lap_times.iter().copied().fold(f32::INFINITY, f32::min)
        };
        let before = self.history.as_ref().map_or(0.0, |h| h.best_lap_time);
        if mine <= 0.0 {
            return before;
        }
        if before > 0.0 {
            minf(mine, before)
        } else {
            mine
        }
    }

    /// A timed race in AMS2 goes on for one more lap after the lap that is running when the clock reaches zero (the
    /// white flag lap). Both real test races did, and the second one had "30 minutes" in the plan without the extra
    /// lap: Carlo promised 6.5 litres to spare with the flag five laps away, and the car finished with 4.7. The
    /// plan's checkbox still counts for other games.
    fn extra_lap_after_clock(&self) -> bool {
        self.plan.extra_lap
            || contains_ignore_case(&self.game, "Automobilista")
            || contains_ignore_case(&self.game, "AMS2")
    }

    pub(super) fn input(&self, s: Option<&EngineerSample>, total_laps: f32, pre_race: bool) -> StrategyInput {
        let lpl = self.litres_per_lap();
        let mut dry: Vec<CompoundKind> =
            self.compounds_seen.iter().copied().filter(|c| !tyre_compounds::is_wet(*c)).collect();
        if let Some(car) = self.car.as_ref() {
            for c in &car.compounds {
                if !tyre_compounds::is_wet(*c) && !dry.contains(c) {
                    dry.push(*c);
                }
            }
        }
        let wet_now = match s {
            Some(s) => s.rain > 0.15 || tyre_compounds::is_wet(self.compound),
            None => self.plan.weather == WeatherForecast::Wet,
        };
        let live = s.filter(|_| !pre_race);

        let mut i = StrategyInput {
            total_laps,
            progress: live.map_or(0.0, |s| self.progress(s)),
            litres_per_lap: lpl,
            tank_capacity: self.capacity,
            fuel_now: live.map_or(f32::NAN, |s| s.fuel_litres),
            // Beforehand a whole lap of margin in the tank; on the way half a lap at the flag is enough to decide
            // whether a stop is needed.
            reserve_laps: if live.is_some() { maxf(0.3, self.plan.reserve_laps * 0.5) } else { self.plan.reserve_laps },
            pre_start_litres: if self.plan.formation_lap { 0.6 * lpl } else { 0.0 },
            refuelling_allowed: self.plan.refuelling_allowed,
            mandatory_stops_left: (self.plan.mandatory_stops - self.mandatory_done).max(0),
            mandatory_tyre_change: self.plan.mandatory_tyre_change,
            tyre_wear_now: live.map_or(0.0, |s| s.worst_tyre_wear()),
            tyre_wear_per_lap: self.tyre_wear_per_lap(),
            tyre_wear_limit: self.tyre_wear_limit,
            compound: self.compound,
            dry_compounds: dry,
            wet_compound: self.wet_compound_for(s.map_or(0.3, |s| s.rain)),
            wet_now,
            weather_change_lap: 0,
            turns_wet: false,
            forced_stop_lap: if pre_race { 0 } else { self.forced_lap },
            forced_stop_reason: self.forced_reason,
            forced_compound: self.forced_compound,
        };

        // The forecast only counts for the plan beforehand. In the race Carlo goes by what really falls.
        if pre_race && self.plan.weather_change_lap > 0 {
            if self.plan.weather == WeatherForecast::RainExpected {
                i.weather_change_lap = self.plan.weather_change_lap;
                i.turns_wet = true;
            }
            if self.plan.weather == WeatherForecast::DryingExpected {
                i.weather_change_lap = self.plan.weather_change_lap;
                i.turns_wet = false;
                i.wet_now = true;
            }
        }
        i
    }

    /// Light rain and the car has inters: inters. Otherwise rain tyres.
    pub(super) fn wet_compound_for(&self, rain: f32) -> CompoundKind {
        if rain < 0.35
            && (self.compounds_seen.contains(&CompoundKind::Inter)
                || self.car.as_ref().is_some_and(|car| car.compounds.contains(&CompoundKind::Inter)))
        {
            CompoundKind::Inter
        } else {
            CompoundKind::Wet
        }
    }

    /// "Box in lap 12" a few laps ahead, and "box, box" in the lap itself.
    pub(super) fn stop_calls(&mut self, s: &EngineerSample) {
        let Some(next) = self.next_stop().cloned() else { return };
        if s.pit != PitPhase::None {
            return;
        }
        if self.staying_out && fuel_only(Some(&next)) {
            return;
        }
        // The driver passed this kind of stop twice: not again, unless the weather asks for it
        if self.staying_out && self.stops_passed >= STOPS_PASSED_MOST && !next.reason.has(StopReason::Weather) {
            return;
        }
        let laps_until = next.lap - s.lap_in_progress();

        if (1..=3).contains(&laps_until)
            && self.announced_stop_lap != next.lap
            && s.lap_fraction() > 0.05
            && s.lap_fraction() < 0.7
        {
            self.announced_stop_lap = next.lap;
            self.spoken_stop = Some(next.lap);
            let work = self.work(Some(&next));
            self.out.say(
                EngineerMessage::new(2, "stop", 25.0)
                    .add("ce_box_in", vec![EngineerValue::LapNumber(next.lap), work.into()]),
            );
        }

        // Not on the grid: there the car stands just before the line, at 95% of a lap that has not begun, and games
        // that call the race started as soon as the session is live (Assetto Corsa, ACC) had "box this lap" two
        // seconds after the session began (11 November 2026). The race has to be under way: a lap done, or 45 seconds
        // of driving.
        let underway =
            s.laps_completed > 0 || (!self.race_start.is_nan() && s.time - self.race_start >= 45.0 && s.speed > 15.0);
        if laps_until == 0 && self.box_now_lap != next.lap && s.lap_fraction() > 0.35 && underway {
            self.box_now_lap = next.lap;
            self.announced_stop_lap = next.lap;

            // Would you come out in traffic now, and is it clearly better a lap later? Then stay out one more lap,
            // once.
            let now = self.forecast_rejoin(s, 0);
            if let Some(now) = now.as_ref().filter(|n| n.cost >= 1.6) {
                if !self.traffic_hold_used && self.can_wait_a_lap(s, &next) {
                    if let Some(later) = self.forecast_rejoin(s, 1).filter(|later| later.cost <= now.cost - 1.2) {
                        self.held_for_traffic = next.lap + 1;
                        self.traffic_hold_used = true;
                        self.force(next.lap + 1, next.reason, next.compound);
                        self.replan(s);
                        self.announced_stop_lap = next.lap + 1;
                        self.spoken_stop = Some(next.lap + 1);
                        let why = format!(
                            "stop a lap later for traffic: {} s lost now, {} s next lap",
                            fixed(f64::from(now.cost), 1),
                            fixed(f64::from(later.cost), 1)
                        );
                        self.log_inputs(s, &why);
                        self.out.say(
                            EngineerMessage::new(3, "stop", 15.0)
                                .add("ce_hold_traffic", vec![now.traffic.clone().into()]),
                        );
                        return;
                    }
                }
            }

            let mut m = EngineerMessage::new(3, "stop", 15.0);
            m.push("ce_box_now", vec![self.work(Some(&next)).into()]);
            let rejoin = self.rejoin_position(s);
            if rejoin > 0 {
                m.push("ce_rejoin", vec![EngineerValue::RacePosition(rejoin)]);
            }
            if let Some(now) = now.filter(|n| n.cost >= 0.8) {
                m.push("ce_rejoin_traffic", vec![now.traffic.into()]);
            }
            self.out.say(m);
        }
    }

    /// The lap each car is on and how long its last lap took.
    fn track_car_laps(&mut self, s: &EngineerSample) {
        for c in &s.cars {
            if c.name.is_empty() {
                continue;
            }
            let Some(&(laps, at, lap_time)) = self.car_laps.get(&c.name) else {
                self.car_laps.insert(c.name.clone(), (c.laps_completed, s.time, 0.0));
                continue;
            };
            if c.laps_completed == laps {
                continue;
            }
            let took = s.time - at;
            let lap = if c.laps_completed == laps + 1 && took > 10.0 && took < 1200.0 && !c.in_pit { took } else { lap_time };
            self.car_laps.insert(c.name.clone(), (c.laps_completed, s.time, lap));
        }
    }

    /// Where the others are when you come out of the pits at the end of this lap (or `later_laps` later), and roughly
    /// what that costs you: slower-class cars just ahead (you pass them on cold tyres, about a second each), a car of
    /// your own class just ahead (stuck behind it), faster-class cars arriving right behind (you give way). `None`
    /// without the field or a lap time.
    fn forecast_rejoin(&self, s: &EngineerSample, later_laps: i32) -> Option<RejoinForecast> {
        let lap = self.avg_lap_time();
        if s.cars.len() < 2 || lap <= 0.0 || s.track_length <= 0.0 {
            return None;
        }
        let speed = s.track_length / lap;
        let until_stop = (s.track_length - s.lap_distance) / speed + later_laps as f32 * lap;
        let multi = self.multiclass(s);

        let (mut slower, mut faster) = (0i32, 0i32);
        let mut slower_class = String::new();
        let mut rival: Option<String> = None;
        let mut rival_gap = f32::MAX;
        for c in &s.cars {
            if c.is_player || c.in_pit || c.name.is_empty() {
                continue;
            }
            let pace = match self.car_laps.get(&c.name) {
                Some(v) if v.2 > 0.0 => v.2,
                _ => lap,
            };
            // How far he is behind you on the track (seconds), and how that changes until you stop.
            let mut forward = (s.lap_distance - c.lap_distance) % s.track_length;
            if forward < 0.0 {
                forward += s.track_length;
            }
            let behind = forward / speed + (pace - lap) * (until_stop / lap);
            // After the stop: how far he is ahead of you (negative: behind), within half a lap either way.
            let mut ahead = self.pit_loss - behind;
            ahead -= (ahead / lap).round_ties_even() * lap;

            let same = !multi || c.car_class.is_empty() || c.car_class == self.car_class;
            if !same && pace > lap * 1.03 && ahead > 0.0 && ahead <= 4.0 {
                slower += 1;
                if slower_class.is_empty() {
                    slower_class = c.car_class.clone();
                }
            } else if same && ahead > 0.0 && ahead <= 1.5 && ahead < rival_gap {
                rival = Some(c.name.clone());
                rival_gap = ahead;
            } else if !same && pace < lap * 0.97 && ahead <= 0.0 && ahead > -1.5 {
                faster += 1;
            }
        }
        let cost = slower as f32 * 0.9 + if rival.is_some() { 1.5 } else { 0.0 } + faster as f32 * 0.5;
        Some(RejoinForecast {
            cost,
            traffic: TrafficRef { slower, slower_class, rival: if slower == 0 { rival } else { None } },
        })
    }

    /// Can the stop wait one lap: not for rain, enough fuel for this lap and the next with a little margin, the tyres
    /// stay within their limit, and the race is not nearly over.
    fn can_wait_a_lap(&mut self, s: &EngineerSample, next: &PlannedStop) -> bool {
        if next.reason.has(StopReason::Weather) {
            return false;
        }
        let laps_of_fuel = self.fuel.laps_till_empty(s.fuel_litres);
        if laps_of_fuel >= 0.0 && laps_of_fuel < (1.0 - s.lap_fraction()) + 1.3 {
            return false;
        }
        if self.tyre_wear_per_lap() > 0.0
            && s.worst_tyre_wear() + 1.2 * self.tyre_wear_per_lap() > self.tyre_wear_limit
        {
            return false;
        }
        self.race_total_laps(Some(s)).0 - self.progress(s) > 3.0
    }

    /// More than one class in the field (and we know our own).
    fn multiclass(&self, s: &EngineerSample) -> bool {
        if self.car_class.is_empty() {
            return false;
        }
        let mut classes: Vec<&str> = Vec::new();
        for c in &s.cars {
            if !c.car_class.is_empty() && !classes.contains(&c.car_class.as_str()) {
                classes.push(&c.car_class);
            }
        }
        classes.len() >= 2
    }

    /// Where you come back after the stop: everyone who drives less than the time loss behind you goes past. In a
    /// race with more classes only your own class, and the place in that class.
    fn rejoin_position(&self, s: &EngineerSample) -> i32 {
        if s.cars.len() < 2 || s.position <= 0 || self.avg_lap_time() <= 0.0 || s.track_length <= 0.0 {
            return 0;
        }
        let speed = s.track_length / self.avg_lap_time();
        let me = s.laps_completed as f32 * s.track_length + s.lap_distance;
        let multi = self.multiclass(s);
        let my_place = if multi {
            1 + s
                .cars
                .iter()
                .filter(|c| !c.is_player && c.car_class == self.car_class && c.position > 0 && c.position < s.position)
                .count() as i32
        } else {
            s.position
        };
        let mut passing = 0;
        for c in &s.cars {
            if c.is_player || c.in_pit || (multi && c.car_class != self.car_class) {
                continue;
            }
            let gap = (me - (c.laps_completed as f32 * s.track_length + c.lap_distance)) / speed; // >0: behind us
            if gap > 0.0 && gap < self.pit_loss {
                passing += 1;
            }
        }
        my_place + passing
    }

    fn critical_fuel(&mut self, s: &EngineerSample) {
        let lpl = self.litres_per_lap();
        if self.critical_said || lpl <= 0.0 || s.pit != PitPhase::None || !self.plan.refuelling_allowed {
            return;
        }
        let laps_left = s.fuel_litres / lpl;
        let to_go = self.race_total_laps(Some(s)).0 - self.progress(s);
        if laps_left < 1.3 && to_go > laps_left + 0.1 {
            self.critical_said = true;
            self.out.say(
                EngineerMessage::new(3, "fuel", 10.0).add("ce_fuel_critical", vec![EngineerValue::LapCount(laps_left)]),
            );
        }
    }

    /// Only just not enough: save. When the shortage is small and refuelling is allowed, saving is cheaper than a
    /// stop - Carlo offers that.
    fn fuel_saving(&mut self, s: &EngineerSample, r: &StrategyResult) {
        let lpl = self.litres_per_lap();
        let to_go = r.laps_to_go;
        if lpl <= 0.0 || to_go < 2.0 {
            return;
        }

        if r.fuel_save_per_lap > 0.0 && s.laps_completed - self.last_save_lap >= 5 {
            self.last_save_lap = s.laps_completed;
            self.out.say(EngineerMessage::new(1, "fuel", 30.0).add(
                "ce_fuel_save",
                vec![
                    EngineerValue::Litres(r.litres_short_without_stop),
                    EngineerValue::LitresPerLap(r.fuel_save_per_lap),
                ],
            ));
            return;
        }

        // Only a stop for fuel, and only a little short.
        let only_fuel = r.stops.len() == 1
            && r.stops[0].reason == StopReason::Fuel
            && self.plan.mandatory_stops <= self.mandatory_done;
        let per_lap = r.litres_short_without_stop / maxf(to_go, 1.0);
        if only_fuel
            && !self.skip_stop_offered
            && to_go >= 5.0
            && r.litres_short_without_stop > 0.0
            && per_lap <= 0.08 * lpl
        {
            self.skip_stop_offered = true;
            self.out.say(EngineerMessage::new(1, "fuel", 30.0).add(
                "ce_fuel_skip_stop",
                vec![EngineerValue::Litres(r.litres_short_without_stop), EngineerValue::LitresPerLap(per_lap)],
            ));
        }
    }

    /// One line with the inputs of a strategy statement, so a wrong call can be explained afterwards.
    pub(super) fn log_inputs(&mut self, s: &EngineerSample, why: &str) {
        let (total, timed) = self.race_total_laps(Some(s));
        let (leader, down) = self.leader(s, self.progress(s));
        let f = |v: f32, decimals: usize| fixed(f64::from(v), decimals);
        let next = match self.next_stop() {
            Some(n) => format!("ronde {} +{} l", n.lap, f(n.fuel_to_add, 0)),
            None => "geen".to_owned(),
        };
        let text = format!(
            "{}: ronde {} van {}{}, tank {} l, {} l/ronde, gemiddelde ronde {} s, tempo voor de lengte {} s, P{}, \
             leider op {}{}, tijd over {} s, plan {}, volgende stop {}",
            why,
            s.lap_in_progress(),
            f(total, 1),
            if timed { " (tijdrace)" } else { "" },
            f(s.fuel_litres, 1),
            f(self.litres_per_lap(), 2),
            f(self.avg_lap_time(), 1),
            f(self.race_length_pace(Some(s)), 1),
            s.position,
            f(leader, 2),
            if down > 0 { format!(" ({down} ronde(n) achter)") } else { String::new() },
            f(s.session_time_remaining, 0),
            self.plan.describe(),
            next
        );
        self.out.log(&text);
    }

    pub(super) fn final_stint(&mut self, s: &EngineerSample, r: &StrategyResult) {
        let lpl = self.litres_per_lap();
        if self.push_said || !r.stops.is_empty() || lpl <= 0.0 || self.forced_lap >= s.lap_in_progress() {
            return;
        }
        if s.rain >= 0.12 && !tyre_compounds::is_wet(self.compound) {
            return;
        }
        if r.laps_to_go > 5.0 || r.laps_to_go < 1.5 {
            return;
        }
        if r.margin_at_flag < 0.5 * lpl {
            return;
        }
        if !r.tyre_wear_at_flag.is_nan() && r.tyre_wear_at_flag > self.tyre_wear_limit {
            return;
        }
        self.push_said = true;
        let why = format!(
            "final push ({} l spare, {} laps to go)",
            fixed(f64::from(r.margin_at_flag), 1),
            fixed(f64::from(r.laps_to_go), 1)
        );
        self.log_inputs(s, &why);
        self.out
            .say(EngineerMessage::new(1, "strategy", 30.0).add("ce_final_push", vec![EngineerValue::Litres(r.margin_at_flag)]));
    }

    /// In the race only what is adjustable in the car itself can be changed: brake bias, TC, ABS, engine braking.
    /// Only on clear evidence, and not too often.
    fn in_car_adjustments(&mut self, s: &EngineerSample) {
        if s.laps_completed < 3 || s.laps_completed - self.last_in_car_lap < 8 {
            return;
        }
        let advice = self.analyse_for_race(s);
        let in_car = advice.changes.into_iter().find(|c| {
            c.severity >= 2
                && matches!(
                    c.param,
                    SetupParam::BrakeBias | SetupParam::TractionControl | SetupParam::Abs | SetupParam::EngineBraking
                )
        });
        let Some(in_car) = in_car else { return };
        self.last_in_car_lap = s.laps_completed;
        self.out.say(EngineerMessage::new(1, "incar", 30.0).add(
            "ce_incar",
            vec![EngineerValue::SymptomRef(in_car.clone()), EngineerValue::ChangeRef(in_car)],
        ));
    }
}
