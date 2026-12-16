//! `CornerCoach.cs`, the section "Counting down".

use super::focus::MAX_GEAR_CUES;
use super::{f, CornerCoach, CornerCoachOptions};
use crate::coaching::coach_messages::{CornerCoachOutput, CueWord};
use crate::coaching::corner_run::{CornerMeasure, Placement};
use crate::coaching::session_trace::CoachSample;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum CueStep {
    Instruction,
    Count,
    Action,
}

#[derive(Debug, Clone, Copy)]
pub(super) struct CueItem {
    pub(super) step: CueStep,
    pub(super) word: CueWord,
    /// The place in the lap it is about (brake point, turning in, throttle).
    pub(super) event_distance: f32,
    /// This many seconds before that point it has to sound.
    pub(super) lead: f32,
    /// Belongs to braking (1), turning in (2) or throttle (3); to skip when you are at it already.
    pub(super) group: i32,
    pub(super) done: bool,
}

pub(super) struct CuePlan {
    pub(super) lap: i32,
    pub(super) items: Vec<CueItem>,
    pub(super) placement: Placement,
    pub(super) last_cue_time: f32,
    pub(super) started: bool,
}

fn instruction(distance: f32, lead: f32) -> CueItem {
    // (the word of an instruction is not used: the C# leaves it at the first of the enum)
    CueItem { step: CueStep::Instruction, word: CueWord::Three, event_distance: distance, lead, group: 0, done: false }
}

fn count(word: CueWord, distance: f32, lead: f32, group: i32) -> CueItem {
    CueItem { step: CueStep::Count, word, event_distance: distance, lead, group, done: false }
}

fn action(word: CueWord, distance: f32, lead: f32, group: i32) -> CueItem {
    CueItem { step: CueStep::Action, word, event_distance: distance, lead, group, done: false }
}

/// Counting to turning in or throttle, as many counts as fit in between after the word before.
fn add_quick(
    items: &mut Vec<CueItem>,
    options: &CornerCoachOptions,
    word: CueWord,
    distance: Option<f32>,
    t_event: Option<f32>,
    t_previous: Option<f32>,
    group: i32,
) {
    let Some(d) = distance else {
        return;
    };
    let room = match (t_event, t_previous) {
        (Some(te), Some(tp)) => te - tp,
        _ => 0.0,
    };
    // The word before has to be said before the first count.
    let usable = room - options.min_cue_gap;
    let counts = if usable >= 2.0 * options.quick_count_spacing {
        2
    } else if usable >= options.quick_count_spacing {
        1
    } else {
        0
    };
    if counts >= 2 {
        items.push(count(CueWord::Two, d, 2.0 * options.quick_count_spacing, group));
    }
    if counts >= 1 {
        items.push(count(CueWord::One, d, options.quick_count_spacing, group));
    }
    if room > 0.0 && room < options.min_cue_gap && group != 1 {
        return; // falls together with the word before: do not call it as well
    }
    items.push(action(word, d, 0.0, group));
}

impl<O: CornerCoachOutput> CornerCoach<O> {
    pub(super) fn run_cues(&mut self, s: &CoachSample) {
        if self.focus.is_none() {
            self.end_plan_if_done(true);
            return;
        }
        let map = self.map_arc();
        let Some(u) = self.trace.as_ref().map(|trace| trace.latest_u()) else {
            return;
        };
        let now = self.clock;

        // First explain what we are working on, only then count down.
        if !self.focus.as_ref().is_some_and(|focus| focus.announced) {
            return;
        }

        // Which pass of the focus corner is coming?
        if self.plan.as_ref().map_or(true, |plan| u > plan.placement.seg_end) {
            self.end_plan_if_done(true);
            self.plan = None;
            let lap = (u / self.track_length).floor() as i32;
            let turn = self.focus.as_ref().map(|focus| focus.turn.clone());
            if let Some(turn) = turn {
                for l in lap..=lap + 1 {
                    let p = CornerMeasure::place(&map, &turn, l);
                    if p.seg_end > u && p.approach_start - u < 2000.0 {
                        self.plan = Some(self.build_plan(l, p));
                        break;
                    }
                }
            }
        }
        // The plan is worked on apart from the coach, and put back after the words
        let Some(mut plan) = self.plan.take() else {
            return;
        };

        // Pits, yellow flag, beside the track: then no words towards a brake point you can not reach now.
        let blocked = s.in_pit || self.yellow || s.off_track || s.wide;
        let (lift_plan, turn_number) = self
            .focus
            .as_ref()
            .map_or((false, 0), |focus| (focus.targets.brake_point().is_none() && focus.targets.lift_point().is_some(), focus.turn.number));
        let speed = s.speed.max(1.0);
        let d = map.normalize(u);

        for index in 0..plan.items.len() {
            let item = plan.items[index];
            if item.done {
                continue;
            }

            let time_to = self.time_to(item.event_distance, d, speed, u, Some(&plan.placement));
            let latency = self.options.audio_latency + self.options.cue_shift.clamp(-CornerCoachOptions::CUE_SHIFT_MOST, CornerCoachOptions::CUE_SHIFT_MOST);
            let fire_at = if item.step == CueStep::Instruction {
                let estimate = match self.focus.as_ref() {
                    Some(focus) => self.out.estimate(&focus.instruction),
                    None => 0.0,
                };
                item.lead + estimate + 0.4 + latency
            } else {
                let has_count_before = plan.items.iter().any(|i| i.step == CueStep::Count && i.group == item.group);
                item.lead + latency + if item.step == CueStep::Action && !has_count_before { self.options.reaction_lead } else { 0.0 }
            };

            if time_to > fire_at {
                continue;
            }
            plan.items[index].done = true;

            // Too late for this word: skip it instead of calling it late.
            let late = fire_at - time_to;
            if late > (if item.step == CueStep::Instruction { 0.6 } else { 0.35 }) {
                continue;
            }

            // Is the driver doing it already? Then do not call it any more. With a lift: who is off the throttle
            // already needs no "lift" any more.
            if item.group == 1 && s.brake >= 0.30 {
                continue;
            }
            if item.group == 1 && lift_plan && s.throttle < 0.5 {
                continue;
            }
            if item.group == 2 && s.steering * self.turn_in_steer_sign() >= self.steer_threshold() {
                continue;
            }
            if item.group == 3 && s.throttle >= 0.60 && s.brake < 0.05 {
                continue;
            }

            if blocked {
                continue;
            }

            if !plan.started {
                // A car right in front of you: you brake where he brakes, not where your best pass braked. Then no
                // count-down.
                if s.traffic_ahead {
                    plan.items.iter_mut().for_each(|it| it.done = true);
                    self.out.log(&format!("T{turn_number}: auto vlak voor je, geen aftellen"));
                    break;
                }
                // Calm laps asked for: no countdown to the best run's brake point (they are to brake a bit earlier)
                if self.hold() {
                    plan.items.iter_mut().for_each(|it| it.done = true);
                    self.out.log(&format!("T{turn_number}: rustige ronden, geen aftellen"));
                    break;
                }
                // A slow lap (cooling down, traffic)? Then no count-down.
                let ref_speed = self.ref_speed_at(d);
                if ref_speed > 0.0 && speed < ref_speed * 0.7 {
                    plan.items.iter_mut().for_each(|it| it.done = true);
                    self.out.log(&format!(
                        "T{turn_number}: te langzaam ({} vs {} km/h), geen aftellen",
                        f(speed * 3.6, 0),
                        f(ref_speed * 3.6, 0)
                    ));
                    break;
                }
                plan.started = true;
                self.countdown_lap = plan.lap;
                self.set_cue_window(true);
            }

            if now - plan.last_cue_time < self.options.min_cue_gap && item.step == CueStep::Count {
                continue;
            }
            plan.last_cue_time = now;

            if item.step == CueStep::Instruction {
                let lap_now = self.trace.as_ref().map(|trace| trace.lap_index());
                let mut rebuild = None;
                if let Some(focus) = self.focus.as_mut() {
                    self.out.say(&focus.instruction);
                    // The gear in the count-down MaxGearCues times at most (GearToSay): after that it goes for this
                    // corner
                    if focus.instruction.phrases.iter().any(|ph| ph.key == "cc_instr_gear") {
                        self.gear_line_lap = lap_now.unwrap_or(self.gear_line_lap);
                        focus.gear_cues += 1;
                        if focus.gear_cues >= MAX_GEAR_CUES {
                            rebuild = Some((focus.targets.clone(), focus.gear_cues));
                        }
                    }
                }
                if let Some((targets, gear_cues)) = rebuild {
                    let instruction = self.build_instruction(&targets, gear_cues);
                    self.out.prepare(&instruction);
                    if let Some(focus) = self.focus.as_mut() {
                        focus.instruction = instruction;
                    }
                }
            } else {
                self.out.cue(item.word);
            }
        }

        self.plan = Some(plan);
        self.end_plan_if_done(false);
    }

    fn end_plan_if_done(&mut self, force: bool) {
        match self.plan.as_ref() {
            Some(plan) if force || plan.items.iter().all(|i| i.done) => {
                // A moment of silence still after the last word, then the rest may go again.
                if self.cue_window && (force || self.clock - plan.last_cue_time > 0.8) {
                    self.set_cue_window(false);
                }
            }
            Some(_) => {}
            None => {
                if self.cue_window {
                    self.set_cue_window(false);
                }
            }
        }
    }

    /// Which way the wheel goes at the turn-in on the best pass. So "already steering" only counts the right way: in a
    /// chicane you are still steering the other way out of the corner before.
    fn turn_in_steer_sign(&self) -> f32 {
        let (Some(focus), Some(map)) = (self.focus.as_ref(), self.map.as_ref()) else {
            return 1.0;
        };
        let best = &focus.targets.best;
        let (Some(w), Some(ti)) = (best.window(), best.turn_in) else {
            return 1.0;
        };
        let start_d = map.normalize(w.start_u);
        let i = w.index_at(w.start_u + map.forward(start_d, ti));
        let mut total = 0.0f32;
        for j in i..w.count().min(i + 10) {
            total += w.steering[j];
        }
        if total >= 0.0 {
            1.0
        } else {
            -1.0
        }
    }

    fn steer_threshold(&self) -> f32 {
        let Some(best) = self.focus.as_ref().map(|focus| &focus.targets.best) else {
            return 0.1;
        };
        let Some(w) = best.window().filter(|_| best.turn_in.is_some()) else {
            return 0.1;
        };
        let peak = w.steering.iter().fold(0.0f32, |peak, steer| peak.max(steer.abs()));
        0.05f32.max(peak * 0.35)
    }

    fn build_plan(&self, lap: i32, placement: Placement) -> CuePlan {
        let focus = self.focus.as_ref().expect("a plan is made for the corner worked on");
        let t = &focus.targets;
        let options = &self.options;
        let mut items: Vec<CueItem> = Vec::new();

        // The time from the one point to the other on the best pass: decides how many counts fit in between.
        let ref_t = |dist: Option<f32>| dist.and_then(|d| self.ref_time(d));

        let t_brake = ref_t(t.brake_point());
        let t_lift = ref_t(t.lift_point());
        let t_turn = ref_t(t.turn_in());
        let t_power = ref_t(t.throttle_on());

        if let Some(bp) = t.brake_point() {
            items.push(instruction(bp, 3.0 * options.brake_count_spacing));
            items.push(count(CueWord::Three, bp, 3.0 * options.brake_count_spacing, 1));
            items.push(count(CueWord::Two, bp, 2.0 * options.brake_count_spacing, 1));
            items.push(count(CueWord::One, bp, options.brake_count_spacing, 1));
            items.push(action(CueWord::Brake, bp, 0.0, 1));
            add_quick(&mut items, options, CueWord::TurnIn, t.turn_in(), t_turn, t_brake, 2);
            // In a chicane the throttle after the first part is only a dab on the way to the next: no "Power!" there.
            if !focus.is_group() {
                add_quick(&mut items, options, CueWord::Power, t.throttle_on(), t_power, t_turn.or(t_brake), 3);
            }
        } else if let Some(lp) = t.lift_point() {
            items.push(instruction(lp, 2.0 * options.quick_count_spacing));
            items.push(count(CueWord::Two, lp, 2.0 * options.quick_count_spacing, 1));
            items.push(count(CueWord::One, lp, options.quick_count_spacing, 1));
            items.push(action(CueWord::Lift, lp, 0.0, 1));
            if !focus.is_group() {
                add_quick(&mut items, options, CueWord::Power, t.throttle_on(), t_power, t_lift, 3);
            }
        } else if t.linked() {
            // Linked to the corner before: no brake point, but turning in and throttle.
            let first = t.turn_in().unwrap_or(focus.turn.start);
            items.push(instruction(first, 1.5));
            if let Some(ti) = t.turn_in() {
                items.push(action(CueWord::TurnIn, ti, 0.0, 2));
            }
            if !focus.is_group() {
                add_quick(&mut items, options, CueWord::Power, t.throttle_on(), t_power, t_turn, 3);
            }
        } else {
            let start = focus.turn.start;
            items.push(instruction(start, 1.0));
            items.push(action(CueWord::Flat, start, 0.5, 0));
        }

        CuePlan { lap, items, placement, last_cue_time: f32::MIN, started: false }
    }

    /// The time on the best pass at place d (s), or `None` when it does not come there.
    fn ref_time(&self, d: f32) -> Option<f32> {
        let w = self.focus.as_ref()?.targets.best.window()?;
        let map = self.map.as_ref()?;
        let start_d = map.normalize(w.start_u);
        let u = w.start_u + map.forward(start_d, d);
        w.contains(u).then(|| w.time_at(u))
    }

    fn ref_speed_at(&self, d: f32) -> f32 {
        let (Some(w), Some(map)) = (self.focus.as_ref().and_then(|focus| focus.targets.best.window()), self.map.as_ref()) else {
            return 0.0;
        };
        let start_d = map.normalize(w.start_u);
        let u = w.start_u + map.forward(start_d, d);
        if w.contains(u) {
            w.speed[w.index_at(u)]
        } else {
            0.0
        }
    }

    /// How many seconds until you are at `event_d`. Inside the piece of your best pass that goes with the times of
    /// that pass (which knows you are going to brake), corrected for how much faster or slower you go now. Outside
    /// it: distance divided by speed.
    ///
    /// `plan`: the placement of the pass the count-down is planned for (the C# reads it from the plan in use).
    pub(super) fn time_to(&self, event_d: f32, now_d: f32, speed: f32, u: f32, plan: Option<&Placement>) -> f32 {
        let map = self.map_arc();
        let mut ahead = map.forward(now_d, event_d);
        // Ahead or already past: from the pass the plan is for (unrolled), not from half a lap. The plan is made up to
        // 2000 m before the corner, more than half of Laguna Seca's 3.6 km, and every word of the count-down was taken
        // as long past and skipped: in the practice of 21 October, replayed on 23 October, Andretti Hairpin was
        // counted down on 2 laps of 20, and the last two corners never.
        if let Some(placement) = plan {
            let apex_u = placement.apex;
            let mut event_u = apex_u + map.forward(map.normalize(apex_u), event_d);
            if event_u - apex_u > self.track_length / 2.0 {
                event_u -= self.track_length; // before the apex (brake point, turn-in)
            }
            if event_u < u {
                return -(u - event_u) / speed;
            }
            ahead = event_u - u;
        } else if ahead > self.track_length / 2.0 {
            return -(map.track_length - ahead) / speed;
        }

        let window = self.focus.as_ref().and_then(|focus| focus.targets.best.window());
        let (Some(w), Some(t_event)) = (window, self.ref_time(event_d)) else {
            return ahead / speed;
        };

        if let Some(tn) = self.ref_time(now_d).filter(|&tn| tn <= t_event) {
            let ref_speed = self.ref_speed_at(now_d).max(1.0);
            let ratio = (ref_speed / speed).clamp(0.6, 1.6);
            return (t_event - tn) * ratio;
        }

        // Still before the piece of the best pass: first drive to its start.
        let start_d = map.normalize(w.start_u);
        let to_start = map.forward(now_d, start_d);
        if to_start > ahead {
            return ahead / speed;
        }
        to_start / speed + (t_event - w.time[0])
    }

    pub(super) fn set_cue_window(&mut self, active: bool) {
        if self.cue_window == active {
            return;
        }
        self.cue_window = active;
        self.out.cue_window(active);
    }
}
