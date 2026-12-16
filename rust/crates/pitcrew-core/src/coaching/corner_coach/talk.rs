//! Port of `Coaching/CornerCoach.Talk.cs`.
//!
//! The driver talking to Jack about his corner work (TalkBack, the owner 23 October 2026: "I want to be able to tell
//! Jack that I want to practice a different corner. Or that there was traffic blocking me"):
//!
//!  - another corner: the one he works on rests for longer than after a fix (`SKIPPED_COOLDOWN_LAPS`), and the next
//!    one is chosen as always; a corner named by the driver is taken whatever it loses, as soon as it has a clean
//!    pass;
//!  - traffic: the corners of the last `TRAFFIC_BACK_SECONDS` do not count, also the ones measured a moment after the
//!    button (the coach measures a corner a little past its exit). A pass of the focus corner Jack already judged is
//!    taken back, and its feedback, if still waiting, is dropped.

use std::sync::Arc;

use super::focus::LIGHT_BRAKE_PERCENT;
use super::{f, CornerCoach};
use crate::coaching::coach_messages::{CoachArg, CoachMessage, CoachMode, CornerCoachOutput, GuideField, GuideNote, TurnRef};
use crate::coaching::corner_diagnosis::CornerTargets;
use crate::coaching::corner_run::{CornerMeasure, CornerRun};
use crate::coaching::session_trace::SessionTrace;
use crate::coaching::track_corner_map::TrackTurn;
use crate::coaching::track_guides::TrackGuides;

/// What came of a corner the driver asked for.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum CornerRequestResult {
    /// Jack starts on it (or on the next one): the intro is queued.
    Started,
    /// That corner has no clean pass yet to measure against: Jack starts on it once it has one.
    Waiting,
    /// It is the corner Jack works on already.
    Already,
    /// "Another corner", but nothing else is worth the work: Jack says so and asks for a number.
    NothingElse,
    /// A race (or no session): corner work is for practice.
    NotTeaching,
    /// The track's corners are not known yet.
    NoMap,
    /// Jack has asked for calm laps first.
    Calm,
    /// Too little of the session left for a new corner.
    Late,
}

/// How long nothing else starts while the corner asked for has no clean pass (laps).
pub(super) const WANTED_WAIT_LAPS: i32 = 3;
/// A corner the driver asked to leave rests this long (laps), longer than after a fix.
const SKIPPED_COOLDOWN_LAPS: i32 = 20;
/// A question this soon after the feedback on a corner is about that corner (seconds).
const JUST_JUDGED_SECONDS: f32 = 30.0;

impl<O: CornerCoachOutput> CornerCoach<O> {
    /// How far back a traffic report reaches (s): the button goes down a few seconds after the car got in the way.
    pub const TRAFFIC_BACK_SECONDS: f32 = 15.0;

    /// How far back "traffic did not hinder me" reaches (s): Jack's "that one doesn't count" comes a little after the
    /// corner.
    pub const NO_TRAFFIC_BACK_SECONDS: f32 = 30.0;

    pub(super) fn reset_talk(&mut self) {
        self.wanted_turn = None;
        self.traffic_said.clear();
    }

    /// Another corner (`wanted` none) or this one. Started, Waiting and NothingElse queue Jack's own words; for the
    /// others the caller answers.
    pub fn request_corner(&mut self, wanted: Option<&TrackTurn>) -> CornerRequestResult {
        if self.mode != CoachMode::Technique || self.trace.is_none() {
            return CornerRequestResult::NotTeaching;
        }
        let Some(map) = self.final_map() else {
            return CornerRequestResult::NoMap;
        };
        if !self.time_for_new_work() {
            return if self.hold() { CornerRequestResult::Calm } else { CornerRequestResult::Late };
        }
        let lap = self.trace_lap();
        let old = self.focus.as_ref().map(|focus| (focus.turn.clone(), focus.parts.clone()));

        if let Some(wanted) = wanted {
            let wanted = self.first_part(wanted);
            if old.as_ref().is_some_and(|old| old.0.number == wanted.number) {
                return CornerRequestResult::Already;
            }
            if let Some((_, parts)) = &old {
                self.rest(parts);
            }
            for part in self.parts_of(&wanted) {
                self.cooldown_until.remove(&part.number);
            }
            self.drop_tech_lines();
            self.out.log(&format!(
                "talk: T{} asked for{}",
                wanted.number,
                old.as_ref().map_or(String::new(), |old| format!(", T{} rests", old.0.number))
            ));
            if !self.best.contains_key(&wanted.number) {
                self.wanted_turn = Some(wanted.number);
                self.wanted_since_lap = lap;
                self.enqueue(CoachMessage::with(7, "tech-focus").add("cc_talk_waiting", vec![TurnRef::new(&wanted, &map).into()]));
                return CornerRequestResult::Waiting;
            }
            self.wanted_turn = None;
            // Asked for: said before the lines that wait, not after them
            self.choose_focus(true, Some(CoachMessage::with(7, "tech-focus")), Some(wanted));
            return CornerRequestResult::Started;
        }

        self.wanted_turn = None;
        let mut lead = CoachMessage::with(7, "tech-focus");
        if let Some((turn, parts)) = &old {
            self.rest(parts);
            for part in parts {
                self.cooldown_until.insert(part.number, lap + SKIPPED_COOLDOWN_LAPS);
            }
            if self.preferred_turn == Some(turn.number) {
                self.preferred_used = true;
            }
            lead.push("cc_talk_other", vec![TurnRef::short(turn, &map).into()]);
        }
        self.drop_tech_lines();
        self.out.log(&format!(
            "talk: another corner{}",
            old.as_ref().map_or(String::new(), |old| format!(", T{} rests {SKIPPED_COOLDOWN_LAPS} laps", old.0.number))
        ));
        let lead_id = lead.id();
        self.choose_focus(true, Some(lead.clone()), None);
        if self.focus.is_some() {
            return CornerRequestResult::Started;
        }
        // The lead-in is one message in the C#: when it is in the queue already, the line goes onto that one
        match self.pending.iter_mut().find(|m| m.id() == lead_id) {
            Some(queued) => {
                queued.push("cc_talk_none", vec![]);
            }
            None => {
                lead.push("cc_talk_none", vec![]);
                self.enqueue(lead);
            }
        }
        CornerRequestResult::NothingElse
    }

    /// The lines about the corner work that still wait, and the count-down: about the corner that was.
    fn drop_tech_lines(&mut self) {
        self.pending.retain(|m| !m.topic.starts_with("tech-"));
        self.plan = None;
        self.set_cue_window(false);
    }

    /// The driver says traffic got in the way: the corners of the last seconds do not count. Returns how many passes
    /// it took out, and the corner Jack works on when its pass was one of them.
    pub fn note_traffic(&mut self) -> (i32, Option<TrackTurn>) {
        let Some((to, lap_index)) = self.trace.as_ref().map(|trace| (trace.latest_u(), trace.lap_index())) else {
            return (0, None);
        };
        if to.is_nan() || self.track_length <= 0.0 {
            return (0, None);
        }
        let from = self.u_ago(Self::TRAFFIC_BACK_SECONDS);
        self.traffic_said.push((from, to));
        let oldest = to - 3.0 * self.track_length;
        self.traffic_said.retain(|w| w.1 >= oldest);
        // The laps it was in say nothing about consistency
        let (first_lap, last_lap) = ((from / self.track_length).floor() as i32, (to / self.track_length).floor() as i32);
        // (a stretch of seconds lies in a lap or two)
        for lap in first_lap..=last_lap.min(first_lap.saturating_add(8)) {
            self.mark_spoiled(lap);
        }
        let Some(map) = self.map.clone() else {
            return (0, None);
        };

        let mut passes = 0;
        let mut focus_turn: Option<TrackTurn> = None;
        let recent: Vec<Arc<CornerRun>> =
            self.lap_runs.range(lap_index - 1..).flat_map(|(_, per_turn)| per_turn.values().cloned()).collect();
        for run in recent {
            if run.reason_is("traffic_said") || !self.in_traffic_said(&run) {
                continue;
            }
            passes += 1;
            if run.valid() {
                self.uncount(&run);
            }
            run.valid.set(false);
            run.set_invalid_reason(Some("traffic_said"));
            if self.is_focus_part(run.turn_number) {
                focus_turn = self.focus.as_ref().map(|focus| focus.turn.clone());
                self.unjudge_focus(run.lap);
            }
        }
        // The focus corner in the stretch but not measured yet (that comes a little past its exit): named all the same
        if focus_turn.is_none() {
            if let Some(focus) = self.focus.as_ref() {
                for lap in lap_index - 1..=lap_index {
                    let in_stretch = focus.parts.iter().any(|p| {
                        let place = CornerMeasure::place(&map, p, lap);
                        place.start <= to && place.end >= from
                    });
                    if in_stretch {
                        focus_turn = Some(focus.turn.clone());
                        break;
                    }
                }
            }
        }
        if focus_turn.is_some() {
            self.pending.retain(|m| m.topic != "tech-feedback");
        }
        self.out.log(&format!(
            "talk: traffic from {} to {} m, {passes} passes out{}",
            f(from, 0),
            f(to, 0),
            focus_turn.as_ref().map_or(String::new(), |turn| format!(", focus T{}", turn.number))
        ));
        (passes, focus_turn)
    }

    /// The driver says traffic did not get in the way ("Traffic in Turn 11, so that one doesn't count" - "Traffic did
    /// not hinder me", LMU Monza 23 October): the passes Jack himself threw away as traffic in the last
    /// [`Self::NO_TRAFFIC_BACK_SECONDS`] count after all, and a pass of the corner he works on gets its feedback.
    /// Returns how many and the focus corner when it was one of them; (0, None) when there was none, then nothing is
    /// said.
    pub fn note_no_traffic(&mut self) -> (i32, Option<TrackTurn>) {
        let (Some((to, lap_index)), Some(map)) = (self.trace.as_ref().map(|trace| (trace.latest_u(), trace.lap_index())), self.map.clone())
        else {
            return (0, None);
        };
        if to.is_nan() {
            return (0, None);
        }
        let from = self.u_ago(Self::NO_TRAFFIC_BACK_SECONDS);
        let mut passes = 0;
        let mut focus_turn: Option<TrackTurn> = None;
        let mut focus_lap = i32::MIN;
        let recent: Vec<(i32, Arc<CornerRun>)> = self
            .lap_runs
            .range(lap_index - 1..)
            .flat_map(|(&lap, per_turn)| per_turn.values().map(move |run| (lap, Arc::clone(run))))
            .collect();
        for (lap, run) in recent {
            if !run.reason_is("traffic") {
                continue;
            }
            let Some(turn) = map.turn_by_number(run.turn_number) else {
                continue;
            };
            let place = CornerMeasure::place(&map, turn, run.lap);
            if place.end < from || place.start > to {
                continue;
            }
            passes += 1;
            run.valid.set(true);
            run.set_invalid_reason(None);
            let list = self.session_runs.entry(run.turn_number);
            if !list.iter().any(|r| Arc::ptr_eq(r, &run)) {
                list.push(Arc::clone(&run));
            }
            if !run.towed {
                self.add_candidate(Arc::clone(&run));
                self.condition_runs.entry(self.wet).or_default().push(Arc::clone(&run));
            }
            if let Some(focus) = self.focus.as_ref().filter(|focus| focus.parts.last().is_some_and(|p| p.number == run.turn_number)) {
                focus_turn = Some(focus.turn.clone());
                focus_lap = lap;
            }
        }
        self.out.log(&format!(
            "talk: no traffic from {} to {} m, {passes} passes counted again{}",
            f(from, 0),
            f(to, 0),
            focus_turn.as_ref().map_or(String::new(), |turn| format!(", focus T{}", turn.number))
        ));
        // The feedback the pass did not get, now
        if focus_turn.is_some() && self.mode == CoachMode::Technique && !self.hold() {
            self.focus_feedback(focus_lap);
        }
        (passes, focus_turn)
    }

    /// The run's corner lies in a stretch where the driver said a car was in the way.
    pub(super) fn in_traffic_said(&self, run: &CornerRun) -> bool {
        if self.traffic_said.is_empty() {
            return false;
        }
        let Some(map) = self.map.as_ref() else {
            return false;
        };
        let Some(turn) = map.turn_by_number(run.turn_number) else {
            return false;
        };
        let place = CornerMeasure::place(map, turn, run.lap);
        self.traffic_said.iter().any(|w| place.start <= w.1 && place.end >= w.0)
    }

    /// A pass that was counted no longer is: out of the session's runs and the bests.
    fn uncount(&mut self, run: &Arc<CornerRun>) {
        if let Some(list) = self.session_runs.get_mut(run.turn_number) {
            if let Some(at) = list.iter().position(|r| Arc::ptr_eq(r, run)) {
                list.remove(at);
            }
        }
        let mut best = None;
        let mut emptied = false;
        if let Some(candidates) = self.candidates.get_mut(run.turn_number) {
            if let Some(at) = candidates.iter().position(|r| Arc::ptr_eq(r, run)) {
                candidates.remove(at);
                if candidates.is_empty() {
                    emptied = true;
                } else {
                    best = Some(Arc::clone(Self::confirmed_best(candidates)));
                }
            }
        }
        if emptied {
            self.candidates.remove(run.turn_number);
            self.best.remove(&run.turn_number);
        } else if let Some(best) = best {
            self.best.insert(run.turn_number, best);
        }
        for kept in self.condition_runs.values_mut() {
            if let Some(at) = kept.iter().position(|r| Arc::ptr_eq(r, run)) {
                kept.remove(at);
            }
        }
    }

    /// The focus pass of this lap was judged: as if it never was.
    fn unjudge_focus(&mut self, lap: i32) {
        let Some(focus) = self.focus.as_mut().filter(|focus| focus.judged_lap == lap) else {
            return;
        };
        focus.attempts = (focus.attempts - 1).max(0);
        focus.successes = focus.successes_before;
        focus.previous_time = focus.previous_time_before;
        focus.last_feedback_key = focus.last_feedback_key_before.clone();
        focus.judged_lap = i32::MIN;
    }

    /// Where the car was `seconds` ago (unrolled distance), from the trace's own clock.
    fn u_ago(&self, seconds: f32) -> f32 {
        let Some(trace) = self.trace.as_ref() else {
            return f32::NAN;
        };
        let (now, time) = (trace.latest_u(), trace.latest_time());
        for back in [4000.0f32, 2000.0, 800.0] {
            // Up to the last point on the grid: the one at "now" itself is not recorded yet
            let Some(w) = trace.try_get_window((now - back).max(0.0), now - 2.0 * SessionTrace::STEP) else {
                continue;
            };
            for k in 0..w.count() {
                if w.time[k] >= time - seconds {
                    return w.start_u + k as f32 * SessionTrace::STEP;
                }
            }
            return w.start_u;
        }
        now - 500.0
    }

    /// The corner a question is about when none was named: the one just judged, the one worked on, the last driven.
    fn talked_about_turn(&self) -> Option<TrackTurn> {
        let now = self.trace.as_ref().map_or(0.0, |trace| trace.latest_time());
        if let Some((judged, _)) = self.last_judged.as_ref().filter(|judged| now - judged.1 <= JUST_JUDGED_SECONDS) {
            return Some(judged.clone());
        }
        if let Some(focus) = self.focus.as_ref() {
            return Some(focus.turn.clone());
        }
        let last = self.last_run.as_ref()?;
        self.map.as_ref()?.turn_by_number(last.turn_number).cloned()
    }

    /// "What about the gear?" (TalkBackAsk.Gear): the corner of the feedback just given (the question follows it, and
    /// the focus may have moved on already), else the corner worked on, else the last corner driven; with the gear at
    /// the slowest point of the best pass there and of the last one (0 when the game gives no gear). `None` without a
    /// best there.
    pub fn gear_now(&self) -> Option<(TrackTurn, i32, i32)> {
        let turn = self.talked_about_turn()?;
        let best = self.best.get(&turn.number)?;
        let last = self.session_runs(turn.number).last().map_or(0, |run| run.apex_gear);
        Some((turn, best.apex_gear, last))
    }

    // ── Questions about the driving (TalkBack.Chat, 23-24 October 2026). Jack's answers as messages; the engine says
    //    them. ──

    /// The corner being worked on (for "how am I doing?"), `None` when there is none.
    pub fn focus_line(&self) -> Option<CoachMessage> {
        let (focus, map) = (self.focus.as_ref()?, self.map.as_ref()?);
        Some(CoachMessage::with(3, "talkback").add("talk_doing_focus", vec![TurnRef::short(&focus.turn, map).into()]))
    }

    /// "Where am I losing time?": the corner that costs the most against the best pass, and why.
    pub fn where_losing(&mut self) -> CoachMessage {
        let mut m = CoachMessage::with(3, "talkback");
        let ranking = self.loss_ranking();
        let (Some((turn, loss)), Some(map)) = (ranking.first().cloned(), self.map.clone()) else {
            return m.add("talk_losing_early", vec![]);
        };
        if loss < 0.05 {
            m.push("talk_losing_none", vec![]);
        } else {
            m.push("talk_losing", vec![TurnRef::short(&turn, &map).into(), CoachArg::Seconds(loss)]);
            if let Some(why) = self.diagnose_turn(&turn).first() {
                m.push(Self::diagnosis_key(why.kind), Self::diagnosis_args(why));
            }
            let parts = self.parts_of(&turn);
            let exit_turn = parts[parts.len() - 1].number;
            if !self.options.brief && loss >= 0.12 {
                if let Some(straight_loss) = self.recent_straight_loss(exit_turn, 3) {
                    if straight_loss >= 0.08 && straight_loss >= 0.5 * loss && straight_loss < loss - 0.02 {
                        m.push("cc_straight_cost", vec![CoachArg::Seconds(straight_loss)]);
                    }
                }
            }
        }
        // His own best corners as one lap: what his laps already show is possible (CornerCoach.Combined)
        if let Some(own) = self.own_combined_worth(false) {
            m.push("talk_losing_combined", vec![CoachArg::LapTimeValue(own.lap_time), CoachArg::Seconds(own.gain())]);
        }
        // Past the driver's own best, one of two: where the fastest corners driven here are furthest ahead of his
        // best pass, else where the car itself can carry the most more (its measured limits on this track). Not with
        // short explanations: the answer is three sentences by then.
        if self.options.brief {
            return m;
        }
        if let Some((turn, seconds)) = self.field_has_most() {
            m.push("talk_losing_field", vec![TurnRef::short(&turn, &map).into(), CoachArg::Seconds(seconds)]);
        } else if let Some((turn, car_kph, own_kph, _)) = self.car_has_most() {
            m.push("talk_losing_car", vec![TurnRef::short(&turn, &map).into(), CoachArg::Kph(car_kph), CoachArg::Kph(own_kph)]);
        }
        m
    }

    /// "Where do I brake (for turn 5)?": the brake pressure of the best pass there, and the guide's brake reference or
    /// how far before the turn-in the best pass braked.
    pub fn brake_point_for(&mut self, asked: Option<&TrackTurn>) -> CoachMessage {
        let m = CoachMessage::with(3, "talkback");
        let (Some(turn), Some(map)) = (asked.cloned().or_else(|| self.talked_about_turn()), self.map.clone()) else {
            return m.add("talk_brake_which", vec![]);
        };
        let at = || -> CoachArg { TurnRef::short(&turn, &map).into() };
        let Some(best) = self.best.get(&turn.number).cloned() else {
            return m.add("talk_brake_unknown", vec![at()]);
        };
        let t = CornerTargets { turn: turn.clone(), best: Arc::clone(&best) };
        if t.flat() {
            return m.add("talk_brake_flat", vec![at()]);
        }
        let Some(bp) = t.brake_point() else {
            return m.add("talk_brake_lift", vec![at()]);
        };
        let mut m = m.add(
            if t.brake_percent() < LIGHT_BRAKE_PERCENT { "talk_brake_dab" } else { "talk_brake" },
            vec![at(), CoachArg::Percent(t.brake_percent() as f32)],
        );
        let guide = self
            .guide_turn(turn.number)
            .filter(|&corner| TrackGuides::has_note(&self.track_name, &self.track_variation, corner, GuideField::Brake));
        if let Some(corner) = guide {
            m.push(
                "cc_guide_brake",
                vec![GuideNote { track: self.track_name.clone(), variation: self.track_variation.clone(), corner, field: GuideField::Brake }
                    .into()],
            );
        } else if let Some(before) = best.turn_in.map(|ti| map.delta(bp, ti)).filter(|before| (10.0..=300.0).contains(before)) {
            m.push("talk_brake_before", vec![CoachArg::Meters((before / 5.0).round_ties_even() * 5.0)]);
        }
        m
    }

    /// "How was that lap?": the time against the best, and the corner where most of the difference went.
    pub fn lap_review(&self, lap_time: f32, best_lap: f32) -> CoachMessage {
        let m = CoachMessage::with(3, "talkback");
        if lap_time <= 0.0 {
            return m.add("talk_lap_none", vec![]);
        }
        if best_lap <= 0.0 || lap_time <= best_lap + 0.005 {
            return m.add("talk_lap_review_best", vec![CoachArg::LapTimeValue(lap_time)]);
        }
        let off = lap_time - best_lap;
        // The last lap that was measured corner by corner
        let now_lap = self.trace.as_ref().map(|trace| trace.lap_index());
        let lap = self.lap_runs.keys().copied().filter(|&k| now_lap.map_or(true, |now| k < now)).max();
        let mut worst: Option<(&TrackTurn, f32)> = None;
        if let (Some(lap), Some(map)) = (lap, self.map.as_ref()) {
            for (number, run) in self.lap_runs[&lap].iter() {
                let (Some(best), Some(turn)) = (self.best.get(&number), map.turn_by_number(number)) else {
                    continue;
                };
                let loss = run.tech_time() - best.tech_time();
                if worst.map_or(true, |w| loss > w.1) {
                    worst = Some((turn, loss));
                }
            }
        }
        if let (Some((turn, loss)), Some(map)) = (worst, self.map.as_ref()) {
            if loss >= 0.1 && loss >= off * 0.3 {
                return m.add(
                    "talk_lap_review",
                    vec![CoachArg::LapTimeValue(lap_time), CoachArg::Seconds(off), TurnRef::short(turn, map).into()],
                );
            }
        }
        m.add("talk_lap_review_spread", vec![CoachArg::LapTimeValue(lap_time), CoachArg::Seconds(off)])
    }

    /// "What should I work on?": the corner being worked on and its point; with none, Jack starts on one (his intro
    /// says the rest, so the answer is `None`).
    pub fn what_to_work_on(&mut self) -> Option<CoachMessage> {
        let mut m = CoachMessage::with(3, "talkback");
        if let (Some(focus), Some(map)) = (self.focus.as_ref(), self.map.as_ref()) {
            m.push("talk_work_on", vec![TurnRef::short(&focus.turn, map).into()]);
            let findings = self.diagnose_turn(&focus.turn);
            if let Some(why) = findings.iter().find(|x| x.kind == focus.main_kind).or(findings.first()) {
                m.push(Self::diagnosis_key(why.kind), Self::diagnosis_args(why));
            }
            return Some(m);
        }
        let result = if self.map.is_none() { CornerRequestResult::NoMap } else { self.request_corner(None) };
        if result == CornerRequestResult::Started {
            None
        } else {
            Some(m.add("talk_work_none", vec![]))
        }
    }
}
