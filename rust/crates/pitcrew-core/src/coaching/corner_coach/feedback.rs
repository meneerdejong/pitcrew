//! `CornerCoach.cs`, the sections "Feedback right after the corner" and "Personal best: where did the time come
//! from".

use std::sync::Arc;

use super::focus::{LIGHT_BRAKE_PERCENT, MAX_GEAR_CUES};
use super::{f, sum, CornerCoach};
use crate::coaching::coach_messages::{CoachArg, CoachMessage, CoachMode, CoachPhrase, CornerCoachOutput, TurnRef};
use crate::coaching::corner_diagnosis::{by_value, CornerDiagnosis, CornerFinding, CornerTargets, FindingKind};
use crate::coaching::corner_run::CornerRun;
use crate::coaching::skill_ladder::SkillRung;
use crate::coaching::track_corner_map::{TrackCornerMap, TrackTurn};

fn phrase(key: &str) -> CoachPhrase {
    CoachPhrase::new(key, Vec::new())
}

impl<O: CornerCoachOutput> CornerCoach<O> {
    /// Faster through the slowest point by at least this much (km/h) before the exit check looks at the throttle.
    pub const EXIT_CHECK_KPH: f32 = 2.0;
    /// Full throttle this much later (metres) gives the extra speed back.
    pub const EXIT_CHECK_METRES: f32 = 10.0;

    pub(super) fn focus_feedback(&mut self, lap: i32) {
        let map = self.map_arc();
        // All parts of this pass, counted. A part that does not count (off the track, over the line, traffic) has
        // been explained or logged already; then no feedback on the rest.
        let Some(parts) = self.focus.as_ref().map(|focus| focus.parts.clone()) else {
            return;
        };
        let Some(runs) = self.pass_runs(lap, &parts) else {
            return;
        };
        // The focus is worked on apart from the coach until it is put back (or left to rest)
        let Some(mut focus) = self.focus.take() else {
            return;
        };
        let run = Arc::clone(&runs[0]);
        let t = focus.targets.clone();
        let best = Arc::clone(&t.best);
        // As it was before this pass: undone when the driver says there was traffic (UnjudgeFocus)
        focus.judged_lap = lap;
        focus.successes_before = focus.successes;
        focus.previous_time_before = focus.previous_time;
        focus.last_feedback_key_before = focus.last_feedback_key.clone();
        focus.attempts += 1;
        self.last_judged = Some((focus.turn.clone(), self.trace.as_ref().map_or(0.0, |trace| trace.latest_time())));

        let before_of = |coach: &Self, part: &TrackTurn| coach.best_before.get(&(lap, part.number)).cloned().flatten();
        let mine = sum(runs.iter().map(|r| r.tech_time()));
        let mut best_time = 0.0f32;
        let mut had_best = true;
        for (i, r) in runs.iter().enumerate() {
            let before = before_of(self, &focus.parts[i]);
            if before.is_none() {
                had_best = false;
            }
            best_time += before.map_or(r.tech_time(), |b| b.tech_time());
        }
        let loss = mine - best_time;
        let new_best = !had_best || loss < 0.0;

        // What was hit and what was not, in the order of the corner: first the first part (braking, turning in), then
        // the later parts of a chicane (speed and line there), the throttle at the end.
        let mut hits: Vec<CoachPhrase> = Vec::new();
        let mut misses: Vec<CoachPhrase> = Vec::new();
        let brake_lesson = matches!(focus.rung, SkillRung::Consistency | SkillRung::BrakePoint);
        self.check_marks(&run, &t, !focus.is_group(), brake_lesson, &mut hits, &mut misses);
        let last_part = focus.parts[focus.parts.len() - 1].clone();
        if focus.is_group() {
            let exit_best = before_of(self, &last_part);
            self.exit_check(&runs[runs.len() - 1], exit_best.as_deref(), &mut misses);
        } else {
            self.exit_check(&run, Some(&best), &mut misses);
        }
        for i in 1..runs.len() {
            let part_best = before_of(self, &focus.parts[i]);
            self.check_part(&focus.parts[i], &runs[i], part_best.as_deref(), i == runs.len() - 1, &mut misses);
        }
        // One gear up or down from the pass measured against: said first, as the reason for a new best or as the
        // first miss when it cost time, once per corner (see GearToSay and MaxGearCues for why not more). Two gears
        // apart is another line through the corner more than a gear choice (Cascavel replay, 23 Oct: "third, your
        // best was in fifth" every lap).
        let best_before = before_of(self, &focus.parts[0]).unwrap_or_else(|| Arc::clone(&best));
        let gear_before = if new_best { best_before.apex_gear } else { best.apex_gear };
        let other_gear = !focus.gear_noted
            && self.gear_line_allowed()
            && run.apex_gear > 0
            && gear_before > 0
            && (run.apex_gear - gear_before).abs() == 1;
        if other_gear && !new_best && loss > 0.1 {
            misses.insert(0, CoachPhrase::new("cc_fb_gear_other", vec![CoachArg::GearNo(run.apex_gear), CoachArg::GearNo(gear_before)]));
            focus.gear_noted = true;
            self.gear_line_lap = lap;
        }

        // On the consistency rung a pass is good when the marker is hit (and the pressure, if that was the point),
        // not when it is quick: "consistency first, speed later". Three in a row before it counts as done.
        let consistency = focus.rung == SkillRung::Consistency;
        let success = if consistency {
            hits.iter().any(|h| h.key == "cc_fb_hit_brake")
                && (focus.main_kind != FindingKind::BrakeTooSoft || hits.iter().any(|h| h.key == "cc_fb_hit_pressure"))
        } else if focus.rival {
            new_best && had_best
        } else {
            new_best || loss <= 0.05f32.max(focus.initial_loss * 0.35)
        };
        focus.successes = if success { focus.successes + 1 } else { 0 };

        let turn_ref = TurnRef::short(&focus.turn, &map);
        let mut msg = CoachMessage::with(6, "tech-feedback");
        msg.about = Some(turn_ref.clone());
        // A single-skill drill hides the time (research §10.2): at the brake marker only the marker counts.
        if new_best && had_best && !consistency {
            msg.push("cc_fb_new_best", vec![turn_ref.clone().into(), CoachArg::Seconds(-loss)]);
            if other_gear {
                msg.push("cc_fb_gear_better", vec![CoachArg::GearNo(run.apex_gear), CoachArg::GearNo(gear_before)]);
                focus.gear_noted = true;
                self.gear_line_lap = lap;
            }
            for h in hits.iter().take(if other_gear { 1 } else { 2 }) {
                msg.phrases.push(h.clone());
            }
        } else if misses.is_empty() {
            // All points hit and still time lost: then it lies somewhere else (speed through the apex, line, exit).
            // Say that, not only "good".
            let other: Option<CornerFinding> = if loss > 0.08 && !focus.is_group() && !consistency {
                let allowed = self.gear_line_allowed();
                CornerDiagnosis::diagnose(&[run.as_ref()], &best, &focus.turn, &map)
                    .into_iter()
                    .find(|x| x.kind != FindingKind::Gear || allowed)
            } else {
                None
            };
            match other {
                Some(other) => {
                    msg.push("cc_fb_marks_but", vec![turn_ref.clone().into()]);
                    msg.push(Self::diagnosis_key(other.kind), Self::diagnosis_args(&other));
                    if other.kind == FindingKind::Gear {
                        self.gear_line_lap = lap;
                    }
                }
                None => {
                    msg.push("cc_fb_all_hit", vec![turn_ref.clone().into()]);
                    if loss > 0.02 && !consistency {
                        msg.push("cc_fb_time_off", vec![CoachArg::Seconds(loss)]);
                    }
                }
            }
        } else {
            if let Some(hit) = hits.first() {
                msg.phrases.push(hit.clone());
            }
            msg.phrases.push(misses[0].clone());
            if consistency {
            } else if let Some(prev) = focus.previous_time {
                let vs_prev = prev - mine;
                if vs_prev >= 0.05 {
                    msg.push("cc_fb_time_better", vec![CoachArg::Seconds(vs_prev)]);
                } else if loss > 0.02 {
                    msg.push("cc_fb_time_off", vec![CoachArg::Seconds(loss)]);
                }
            } else if loss > 0.02 {
                msg.push("cc_fb_time_off", vec![CoachArg::Seconds(loss)]);
            }
        }
        focus.previous_time = Some(mine);

        // The same remark as last time? Then shorter: "still" and the point.
        let main_key = msg
            .phrases
            .iter()
            .find(|ph| !ph.key.starts_with("cc_fb_hit_") && ph.key != "cc_fb_marks_but" && ph.key != "cc_fb_brake_later_ok")
            .map_or(String::new(), |ph| ph.key.clone());
        if !main_key.is_empty() && main_key == focus.last_feedback_key {
            let main = msg.phrases.iter().find(|ph| ph.key == main_key).cloned();
            msg.phrases.clear();
            msg.push("cc_fb_still", vec![]);
            msg.phrases.extend(main);
        }
        focus.last_feedback_key = main_key;

        self.out.log(&format!(
            "feedback T{}{}: verlies {}s, raak {}, mis {}, reeks {}",
            focus.turn.number,
            if focus.is_group() { format!("-T{}", last_part.number) } else { String::new() },
            f(loss, 3),
            hits.len(),
            misses.len(),
            focus.successes
        ));

        // The corner is done: say what goes well now, and on to the next.
        if focus.successes >= (if consistency { 3 } else { 2 }) {
            let now_good = self.session_runs(focus.turn.number);
            let now_good = &now_good[now_good.len().saturating_sub(2)..];
            // The quicker of the two; the earlier one when they are as quick
            let mut better = Arc::clone(&now_good[0]);
            for r in &now_good[1..] {
                if r.tech_time() < better.tech_time() {
                    better = Arc::clone(r);
                }
            }
            let mut recent = 0.0f32;
            let mut any_recent = false;
            for part in &focus.parts {
                if let Some(l) = self.recent_loss(part.number, 2) {
                    recent += l;
                    any_recent = true;
                }
            }
            let mut gained = focus.initial_loss - 0.0f32.max(if any_recent { recent } else { loss });
            // Against the fastest driver: what you took off your own best, not the gap to him.
            if focus.rival {
                gained = focus.best_at_start - sum(focus.parts.iter().map(|p| self.best.get(&p.number).map_or(0.0, |b| b.tech_time())));
            }

            let mut praise = CoachMessage::with(7, "tech-feedback");
            praise.push("cc_fixed", vec![TurnRef::new(&focus.turn, &map).into(), CoachArg::Seconds(0.05f32.max(gained))]);
            // The new best in another gear that finishes the corner: its feedback above is not said, so the gear goes
            // here
            let gear_said = other_gear && new_best;
            if gear_said {
                praise.push("cc_fb_gear_better", vec![CoachArg::GearNo(run.apex_gear), CoachArg::GearNo(gear_before)]);
                self.gear_line_lap = lap;
            }
            let reasons: Vec<CornerFinding> = if focus.problem_runs.is_empty() {
                Vec::new()
            } else {
                let problems: Vec<&CornerRun> = focus.problem_runs.iter().map(|r| r.as_ref()).collect();
                CornerDiagnosis::diagnose(&problems, &better, &focus.turn, &map)
            };
            if focus.main_kind == FindingKind::BrakePointVaries {
                praise.push(Self::gain_key(FindingKind::BrakePointVaries), vec![]);
            }
            // A gear line only within GearLineLaps, and not twice
            let allowed = self.gear_line_allowed();
            let room = (if focus.main_kind == FindingKind::BrakePointVaries { 1i32 } else { 2 }) - (if gear_said { 1 } else { 0 });
            for g in reasons.iter().filter(|g| g.kind != FindingKind::Gear || !gear_said && allowed).take(room.max(0) as usize) {
                praise.push(Self::gain_key(g.kind), Self::diagnosis_args(g));
                if g.kind == FindingKind::Gear {
                    self.gear_line_lap = lap;
                }
            }

            self.fixed_turns.push((focus.turn.clone(), 0.05f32.max(gained)));
            self.rest(&focus.parts);
            if self.time_for_new_work() {
                self.choose_focus(true, Some(praise.add("cc_next", vec![])), None);
            } else {
                self.enqueue(praise);
            }
            return;
        }

        // Tried too often: let it rest for a while.
        if focus.attempts >= self.options.max_attempts {
            let move_on = CoachMessage::with(6, "tech-feedback").add("cc_move_on", vec![TurnRef::new(&focus.turn, &map).into()]);
            self.rest(&focus.parts);
            if self.time_for_new_work() {
                self.choose_focus(true, Some(move_on), None);
            } else {
                self.enqueue(move_on);
            }
            return;
        }

        // A new (confirmed) best pass: the targets move along.
        // And the gear goes into the countdown, or out of it, as the last passes change.
        let now_best = self.best.get(&focus.turn.number).filter(|now| !focus.rival && !Arc::ptr_eq(now, &focus.targets.best)).cloned();
        let best_moved = now_best.is_some();
        if let Some(now_best) = now_best {
            focus.targets = CornerTargets { turn: focus.turn.clone(), best: now_best };
        }
        let gear_wanted = self.gear_to_say(&focus.targets) && focus.gear_cues < MAX_GEAR_CUES;
        if best_moved || gear_wanted != focus.instruction.phrases.iter().any(|ph| ph.key == "cc_instr_gear") {
            focus.instruction = self.build_instruction(&focus.targets, focus.gear_cues);
            self.out.prepare(&focus.instruction);
        }

        self.focus = Some(focus);
        self.enqueue(msg);
    }

    /// Brake point, pedal pressure, turning in and throttle against the targets from your best pass.
    ///
    /// Braking later than the target is only a fault when it costs the corner (less speed through the apex, later on
    /// the throttle, time lost), just as in the diagnosis. Jack said "You braked 20 metres late" and right after it
    /// "You've fixed turn 17, you're braking 25 metres later now" (Spa, 1 October): later braking that works is a
    /// gain, no miss.
    fn check_marks(
        &self,
        run: &CornerRun,
        t: &CornerTargets,
        throttle: bool,
        brake_lesson: bool,
        hits: &mut Vec<CoachPhrase>,
        misses: &mut Vec<CoachPhrase>,
    ) {
        let map = self.map_arc();
        let best = &t.best;
        let check = |hits: &mut Vec<CoachPhrase>,
                     misses: &mut Vec<CoachPhrase>,
                     item: &str,
                     target: Option<f32>,
                     actual: Option<f32>,
                     tolerance: f32,
                     early_is_good: bool| {
            let (Some(target), Some(actual)) = (target, actual) else {
                return;
            };
            let d = map.delta(target, actual);
            if d.abs() > 60.0 {
                return; // another pattern, no miss of a few metres
            }
            if d.abs() <= tolerance || (early_is_good && d < 0.0) {
                hits.push(phrase(&format!("cc_fb_hit_{item}")));
            } else {
                misses.push(CoachPhrase::new(
                    if d < 0.0 { format!("cc_fb_{item}_early") } else { format!("cc_fb_{item}_late") },
                    vec![CoachArg::Meters(d.abs())],
                ));
            }
        };

        if let Some(tb) = t.brake_point() {
            if let Some(d) = run.brake_point.map(|rb| map.delta(tb, rb)).filter(|d| d.abs() <= 60.0) {
                if d.abs() <= 8.0f32.max(0.15 * best.entry_speed) {
                    hits.push(phrase("cc_fb_hit_brake"));
                }
                // Earlier on the brakes is only a miss when the brake point is the lesson or it cost the corner, as
                // later is: "brake later" is the last rung of the ladder, and slower drivers brake where the fastest
                // do (pace research, 23 Oct 2026). Otherwise nothing: the marker is not the point of this corner.
                else if d < 0.0 && !brake_lesson && !self.costs_the_corner(run, best) {
                }
                // "Wait for my call" only when Jack counts down to the brake point
                else if d < 0.0 {
                    misses.push(CoachPhrase::new(
                        if self.options.countdown_enabled { "cc_fb_brake_early" } else { "cc_fb_brake_early_quiet" },
                        vec![CoachArg::Meters(-d)],
                    ));
                } else if self.costs_the_corner(run, best) {
                    misses.push(CoachPhrase::new("cc_fb_brake_late", vec![CoachArg::Meters(d)]));
                } else {
                    hits.insert(0, CoachPhrase::new("cc_fb_brake_later_ok", vec![CoachArg::Meters(d)]));
                }
            }
            // Where the quick passes' pressures spread wide, the pressure is not the lesson: no praise, no
            // correction.
            let pressure = best.pressure();
            if run.braked() && !pressure.is_some_and(|band| !band.matters()) {
                let dp = pressure.map_or(run.peak_brake - best.peak_brake, |band| band.distance(run.peak_brake));
                let used = CoachArg::Percent((run.peak_brake * 20.0).round_ties_even() * 5.0);
                if dp.abs() <= (if pressure.is_some() { 0.0 } else { 0.10 }) {
                    hits.push(phrase("cc_fb_hit_pressure"));
                } else if t.brake_percent() < LIGHT_BRAKE_PERCENT && dp > 0.0 {
                    misses.push(CoachPhrase::new("cc_fb_pressure_dab", vec![used]));
                }
                // Harder than the best run is only wrong when it costs the corner, as with braking later: a later
                // stop needs more pressure. Spa replay, 17 Oct: "three tenths quicker at La Source, you're braking 30
                // metres later now", and nine seconds later "Same again. Too much brake, 100 percent. Aim for 80
                // percent."
                else if dp > 0.0 && !self.costs_the_corner(run, best) {
                    hits.push(phrase("cc_fb_hit_pressure"));
                } else {
                    misses.push(CoachPhrase::new(
                        if dp < 0.0 { "cc_fb_pressure_soft" } else { "cc_fb_pressure_hard" },
                        vec![used, CoachArg::Percent(t.brake_percent() as f32)],
                    ));
                }
            }
        } else if t.flat() {
            if run.braked() || run.min_throttle < 0.8 {
                misses.push(phrase("cc_fb_lifted"));
            } else {
                hits.push(phrase("cc_fb_hit_flat"));
            }
        }

        check(hits, misses, "turnin", t.turn_in(), run.turn_in, 6.0f32.max(0.12 * best.min_speed), false);
        if !throttle {
            return;
        }
        if run.throttle_lifted && !best.throttle_lifted {
            misses.push(phrase("cc_fb_throttle_lifted"));
        } else {
            // Earlier on the throttle without having to come back off it is just right.
            check(hits, misses, "throttle", t.throttle_on(), run.throttle_on, 8.0f32.max(0.15 * best.min_speed), true);
        }
    }

    /// More speed through the slowest point than the best pass, but full throttle more than 10 m later: the speed
    /// carried in is given back on the exit. In the pace research (23 Oct 2026) only about 30 % of extra minimum speed
    /// was still there 150 m later, because drivers who carried more speed got to full throttle later. Said instead of
    /// a plain "throttle late", since it is the same lap and the reason matters: the same speed is fine when the power
    /// comes as early.
    fn exit_check(&self, run: &CornerRun, best: Option<&CornerRun>, misses: &mut Vec<CoachPhrase>) {
        let Some((more, later)) = best.and_then(|best| Self::gave_speed_back(run, best, &self.map_arc())) else {
            return;
        };
        misses.retain(|m| m.key != "cc_fb_throttle_late" && m.key != "cc_diag_part_power_late");
        misses.insert(0, CoachPhrase::new("cc_fb_exit_check", vec![CoachArg::Kph(more), CoachArg::Meters(later)]));
    }

    /// (km/h faster through the slowest point, metres later to full throttle) when a pass carried more speed than the
    /// best one and gave it back on the exit; `None` otherwise. Full throttle where both passes have it, else the
    /// first throttle.
    pub fn gave_speed_back(run: &CornerRun, best: &CornerRun, map: &TrackCornerMap) -> Option<(f32, f32)> {
        let more = (run.min_speed - best.min_speed) * 3.6;
        if more < Self::EXIT_CHECK_KPH {
            return None;
        }
        let later = match (run.full_throttle, best.full_throttle, run.throttle_on, best.throttle_on) {
            (Some(rf), Some(bf), _, _) => map.delta(bf, rf),
            (_, _, Some(rt), Some(bt)) => map.delta(bt, rt),
            _ => return None,
        };
        if later <= Self::EXIT_CHECK_METRES || later > 60.0 {
            return None;
        }
        Some((more, later))
    }

    /// Did braking later cost the corner: less speed through the apex, or later on the throttle? Time alone does not
    /// say that: it can lie somewhere else in the corner too.
    fn costs_the_corner(&self, run: &CornerRun, best: &CornerRun) -> bool {
        if (run.min_speed - best.min_speed) * 3.6 < -3.0 {
            return true;
        }
        if (run.exit_speed - best.exit_speed) * 3.6 < -3.0 {
            return true;
        }
        if run.straight_loss(best) >= 0.06 {
            return true;
        }
        match (best.throttle_on, run.throttle_on, self.map.as_ref()) {
            (Some(bt), Some(rt), Some(map)) => map.delta(bt, rt) > 10.0,
            _ => false,
        }
    }

    /// A later part of a chicane: speed through that part and the line there, against the best pass of that part;
    /// with the last part the throttle too. No brake point and no turning in: the first part decides those.
    fn check_part(&self, part: &TrackTurn, run: &CornerRun, best: Option<&CornerRun>, last: bool, misses: &mut Vec<CoachPhrase>) {
        let Some(best) = best else {
            return;
        };
        let map = self.map_arc();
        let at = || -> CoachArg { TurnRef::short(part, &map).into() };
        let d_apex = (run.min_speed - best.min_speed) * 3.6;
        if d_apex < -(3.0f32.max(best.min_speed * 3.6 * 0.03)) {
            misses.push(CoachPhrase::new("cc_diag_part_slow", vec![at(), CoachArg::Kph(-d_apex)]));
        } else if let Some(wide) = CornerDiagnosis::line_offset(run, best, best.apex_point, part, &map).filter(|&wide| wide > 1.5) {
            misses.push(CoachPhrase::new("cc_diag_part_wide", vec![at(), CoachArg::Meters(wide)]));
        }
        if let (true, Some(bt), Some(rt)) = (last, best.throttle_on, run.throttle_on) {
            let d = map.delta(bt, rt);
            if d > 8.0f32.max(0.15 * best.min_speed) && d <= 60.0 {
                misses.push(CoachPhrase::new("cc_diag_part_power_late", vec![at(), CoachArg::Meters(d)]));
            }
        }
    }

    // ═══════════════════════════════════════════════════════════════
    // Personal best: where did the time come from
    // ═══════════════════════════════════════════════════════════════

    /// After every timed lap. At a new record Jack says in which corner the time came from and what you did
    /// differently there.
    pub fn on_lap_time(&mut self, lap_time: f32, valid: bool, personal_best: bool) {
        // How long a lap takes now: the median of the last three, without outliers (a lap with a pit stop or a trip
        // off does not count). For the clock at the end of the session.
        if lap_time > 10.0 && valid {
            self.clean_laps.push(lap_time);
        }
        self.check_memory_best(lap_time, valid && lap_time > 10.0);
        if lap_time > 10.0 {
            let best = if self.recent_laps.is_empty() { lap_time } else { self.recent_laps.iter().copied().fold(f32::INFINITY, f32::min) };
            if lap_time < best * 1.15 {
                self.recent_laps.push(lap_time);
                if self.recent_laps.len() > 3 {
                    self.recent_laps.remove(0);
                }
                let mut sorted = self.recent_laps.clone();
                sorted.sort_by(by_value);
                self.lap_estimate = sorted[sorted.len() / 2];
            }
        }

        let (Some(map), Some(trace)) = (self.map.as_ref(), self.trace.as_ref()) else {
            return;
        };
        if !valid || !personal_best {
            return;
        }

        // The app sometimes reports the lap just before we are over the line; from the distance we see which lap it
        // was.
        let d = map.normalize(trace.latest_u());
        let lap = if d > self.track_length / 2.0 { trace.lap_index() } else { trace.lap_index() - 1 };

        // The last corners of the lap are only measured once the stretch after them is past.
        self.pending_personal_best = Some((lap, lap_time));
    }

    pub(super) fn explain_personal_best(&mut self, lap: i32, lap_time: f32) {
        if let (Some((prev_lap, _)), true) = (self.last_personal_best, self.mode == CoachMode::Technique) {
            let map = self.map_arc();
            // The corner that gained the most; the first one measured of two that gained as much
            let mut gain: Option<(Arc<CornerRun>, Arc<CornerRun>, f32)> = None;
            if let (Some(before), Some(now)) = (self.lap_runs.get(&prev_lap), self.lap_runs.get(&lap)) {
                for r in now.values().filter(|r| r.valid()) {
                    let Some(old) = before.get(r.turn_number).filter(|old| old.valid()) else {
                        continue;
                    };
                    let gained = old.segment_time - r.segment_time;
                    if gain.as_ref().map_or(true, |g| by_value(&gained, &g.2).is_gt()) {
                        gain = Some((Arc::clone(r), Arc::clone(old), gained));
                    }
                }
            }
            if let Some((run, old, gained)) = gain.filter(|g| g.2 >= 0.05) {
                if let Some(turn) = map.turn_by_number(run.turn_number) {
                    let mut msg = CoachMessage::with(5, "tech-pb");
                    msg.push("cc_pb_where", vec![TurnRef::new(turn, &map).into(), CoachArg::Seconds(gained)]);
                    let why = CornerDiagnosis::diagnose(&[old.as_ref()], &run, turn, &map);
                    if let Some(first) = why.first() {
                        msg.push(Self::gain_key(first.kind), Self::diagnosis_args(first));
                    }
                    self.enqueue(msg);
                }
            }
        }
        self.last_personal_best = Some((lap, lap_time));
    }
}
