//! `CornerCoach.cs`, the section "Focus: the corner we are working on".

use std::sync::Arc;

use super::{f, sum, CornerCoach, CornerCoachEvent};
use crate::coaching::coach_messages::{CoachArg, CoachMessage, CoachPhrase, CornerCoachOutput, TurnRef};
use crate::coaching::corner_diagnosis::{by_value, CornerDiagnosis, CornerFinding, CornerTargets, FindingKind};
use crate::coaching::corner_run::CornerRun;
use crate::coaching::corner_time_model::CornerTimeModel;
use crate::coaching::skill_ladder::{SkillLadder, SkillRung};
use crate::coaching::track_corner_map::TrackTurn;

pub(super) struct Focus {
    /// The corner, or with a chicane the first part: there lies the brake point and there the count-down goes to.
    pub(super) turn: TrackTurn,
    /// All parts: the corner itself, or the parts of the chicane in order.
    pub(super) parts: Vec<TrackTurn>,
    pub(super) targets: CornerTargets,
    pub(super) initial_loss: f32,
    pub(super) best_at_start: f32,
    pub(super) problem_runs: Vec<Arc<CornerRun>>,
    pub(super) instruction: CoachMessage,
    pub(super) attempts: i32,
    pub(super) successes: i32,
    /// The message that announces this corner; until that is said no count-down.
    pub(super) intro_id: i32,
    pub(super) announced: bool,
    /// What the feedback before was about, so as not to say the same every lap.
    pub(super) last_feedback_key: String,
    /// How often the count-down named the gear for this corner (`MAX_GEAR_CUES`).
    pub(super) gear_cues: i32,
    /// The feedback after a pass named the gear for this corner already (once is enough).
    pub(super) gear_noted: bool,
    /// The time of the try before (all parts together).
    pub(super) previous_time: Option<f32>,
    /// Tries that did not count (off the track, over the line).
    pub(super) spoiled: i32,
    /// The lap of the last pass judged, and the counts from before it (a traffic report takes it back).
    pub(super) judged_lap: i32,
    pub(super) successes_before: i32,
    pub(super) previous_time_before: Option<f32>,
    pub(super) last_feedback_key_before: String,
    /// The rung this corner is worked on for, and the finding that put it there.
    pub(super) rung: SkillRung,
    pub(super) main_kind: FindingKind,
    /// Worked on against the fastest driver's pass, not your own best: your own corners were all close to it.
    pub(super) rival: bool,
}

impl Focus {
    pub(super) fn is_group(&self) -> bool {
        self.parts.len() > 1
    }

    /// A focus as the C# object initialiser leaves the rest.
    #[allow(clippy::too_many_arguments)]
    pub(super) fn new(
        turn: TrackTurn,
        parts: Vec<TrackTurn>,
        targets: CornerTargets,
        initial_loss: f32,
        best_at_start: f32,
        problem_runs: Vec<Arc<CornerRun>>,
        instruction: CoachMessage,
        rung: SkillRung,
        main_kind: FindingKind,
    ) -> Self {
        Self {
            turn,
            parts,
            targets,
            initial_loss,
            best_at_start,
            problem_runs,
            instruction,
            attempts: 0,
            successes: 0,
            intro_id: 0,
            announced: false,
            last_feedback_key: String::new(),
            gear_cues: 0,
            gear_noted: false,
            previous_time: None,
            spoiled: 0,
            judged_lap: i32::MIN,
            successes_before: 0,
            previous_time_before: None,
            last_feedback_key_before: String::new(),
            rung,
            main_kind,
            rival: false,
        }
    }
}

/// How often the gear goes into the count-down for one focus corner. The gear is a cue, not the time itself: across
/// all drivers on the server (23 Oct 2026, 1,407 corners where one driver used two neighbouring gears) the higher gear
/// was quicker in 75 % of them, but at the same apex speed only in 45 % (median +0.03 s); its passes carried 6.7 km/h
/// more through the apex. And repeated gear advice annoys (8 Oct): the owner's 89 replayed sessions had 18 with more
/// than one gear line per five laps when it was twice per corner plus every slower pass.
pub(super) const MAX_GEAR_CUES: i32 = 1;

/// One line about the gear per this many laps, all corners together: "I almost get annoyed about getting the same
/// advice over and over" (8 Oct), the rule tools/eval checks. Once per corner still made 16 of the owner's 89 replayed
/// sessions break it, a new corner each time.
const GEAR_LINE_LAPS: i32 = 5;

/// Less brake than this is a dab on the pedal, no percentage to name.
pub(super) const LIGHT_BRAKE_PERCENT: i32 = 35;

/// `BrakeEarly` → `brake_early`.
pub(super) fn snake(kind: FindingKind) -> String {
    let name = format!("{kind:?}");
    let mut out = String::new();
    for (i, c) in name.chars().enumerate() {
        if i > 0 && c.is_uppercase() {
            out.push('_');
        }
        out.extend(c.to_lowercase());
    }
    out
}

pub(super) fn plan_key(t: &CornerTargets, countdown: bool) -> String {
    let key = if t.brake_point().is_some() && t.brake_percent() < LIGHT_BRAKE_PERCENT {
        "cc_plan_dab"
    } else if t.brake_point().is_some() {
        "cc_plan_brake"
    } else if t.lift_point().is_some() {
        "cc_plan_lift"
    } else if t.linked() {
        "cc_plan_linked"
    } else {
        "cc_plan_flat"
    };
    if countdown { key.into() } else { format!("{key}_quiet") }
}

pub(super) fn plan_args(t: &CornerTargets) -> Vec<CoachArg> {
    if t.brake_point().is_some() {
        vec![CoachArg::Percent(t.brake_percent() as f32)]
    } else {
        Vec::new()
    }
}

/// What the named difference is worth by the corner formula ("worth about a tenth"), when it is worth saying. The
/// measured loss of the corner (`loss`) is already in the intro; this is what fixing this one thing brings
/// (CornerTimeModel). Never more than the loss, and "that's most of it" when it is close to it: "a tenth a lap"
/// followed by "about two tenths" contradicted itself (replay of Cascavel, 23 Oct).
pub(super) fn add_worth(intro: &mut CoachMessage, finding: &CornerFinding, loss: f32) {
    let Some(s) = finding.seconds.filter(|&s| s >= CornerTimeModel::WORTH) else {
        return;
    };
    if loss > 0.0 && s >= 0.8 * loss {
        intro.push("cc_worth_most", vec![]);
    } else {
        intro.push("cc_worth", vec![CoachArg::Seconds(s)]);
    }
}

type PartFinding = (TrackTurn, CornerFinding);

impl<O: CornerCoachOutput> CornerCoach<O> {
    /// What is wrong in a corner (or chicane), with a brake point that moves from lap to lap in front: on the skill
    /// ladder that comes before anything measured against the best pass.
    pub(super) fn ladder_findings(&self, first: &TrackTurn) -> Vec<PartFinding> {
        let mut list = self.diagnose_parts(first);
        if let (Some(best), Some(map)) = (self.best.get(&first.number).filter(|b| b.braked()), self.map.as_ref()) {
            if let Some(spread) = SkillLadder::brake_point_spread(self.session_runs(first.number), map) {
                let threshold = SkillLadder::spread_threshold(best.entry_speed);
                if spread >= threshold {
                    list.insert(
                        0,
                        (first.clone(), CornerFinding::new(FindingKind::BrakePointVaries, spread, threshold, spread / threshold)),
                    );
                }
            }
        }
        list
    }

    /// Loss per corner, with the parts of a chicane together as one piece of work, in the name of the first part.
    ///
    /// A chicane is one corner to drive: the line through the first part decides the second, and the throttle only
    /// comes after the last. Jack took the middle of Les Combes as a corner of its own ("Turn 6. Just a lift.") and
    /// counted down to a lift in the middle of the chicane, while you were still coming off the brake there (Spa, 1
    /// October).
    pub(super) fn grouped_ranking(&mut self) -> Vec<(TrackTurn, f32)> {
        let Some(map) = self.map.clone() else {
            return Vec::new();
        };
        let mut list: Vec<(TrackTurn, f32, f32)> = Vec::new();
        for turn in &map.turns {
            if turn.group_part > 1 {
                continue; // counts with the first part
            }
            let mut total = 0.0f32;
            let mut any = false;
            for part in self.parts_of(turn) {
                if let Some(l) = self.recent_loss(part.number, 3) {
                    total += l;
                    any = true;
                }
            }
            if any {
                let weight = self.weight_of(turn);
                list.push((turn.clone(), total, total * weight));
            }
        }
        list.sort_by(|a, b| by_value(&b.2, &a.2));
        list.into_iter().map(|x| (x.0, x.1)).collect()
    }

    /// What goes differently than on your best pass, for a corner or a whole chicane. Of the later parts of a chicane
    /// only what really happens there (speed, line, exit, throttle): braking and turning in belong to the first part.
    pub(super) fn diagnose_parts(&self, first: &TrackTurn) -> Vec<PartFinding> {
        let mut result: Vec<PartFinding> = Vec::new();
        let parts = self.parts_of(first);
        for finding in self.diagnose_turn(&parts[0]) {
            result.push((parts[0].clone(), finding));
        }
        for i in 1..parts.len() {
            for finding in self.diagnose_turn(&parts[i]) {
                if matches!(finding.kind, FindingKind::ApexSlow | FindingKind::LineApexWide | FindingKind::ExitSlow)
                    || (finding.kind == FindingKind::ThrottleLate && i == parts.len() - 1)
                {
                    result.push((parts[i].clone(), finding));
                }
            }
        }
        result.sort_by(|a, b| by_value(&b.1.score, &a.1.score));
        result
    }

    /// What the tyres say about the fault named first: a slower apex with grip to spare is commitment, with the same
    /// grip a tighter line; braking that ends before the turn shows as the car coasting; a slow exit as grip left
    /// unused. Owner, 26 Oct: the driver has to know whether it is the line, the brake point or the technique. `None`
    /// when the tyres add nothing.
    pub fn grip_why<'a>(main: &CornerFinding, all: impl IntoIterator<Item = &'a CornerFinding>) -> Option<&'a CornerFinding> {
        all.into_iter().find(|finding| CornerDiagnosis::grip_partners(finding.kind).contains(&main.kind))
    }

    /// A finding in a later part of the chicane, with that part named to it.
    fn part_phrase(&self, part: &TrackTurn, finding: &CornerFinding) -> CoachPhrase {
        let at: CoachArg = TurnRef::short(part, &self.map_arc()).into();
        match finding.kind {
            FindingKind::ApexSlow => CoachPhrase::new("cc_diag_part_slow", vec![at, CoachArg::Kph(finding.value)]),
            FindingKind::LineApexWide => CoachPhrase::new("cc_diag_part_wide", vec![at, CoachArg::Meters(finding.value)]),
            FindingKind::ExitSlow => CoachPhrase::new("cc_diag_part_exit_slow", vec![at, CoachArg::Kph(finding.value)]),
            _ => CoachPhrase::new("cc_diag_part_power_late", vec![at, CoachArg::Meters(finding.value)]),
        }
    }

    /// `wanted`: the corner the driver asked for (TalkBack, CornerCoach.Talk): no ranking, whatever it loses.
    pub(super) fn choose_focus(&mut self, announce: bool, lead_in: Option<CoachMessage>, wanted: Option<TrackTurn>) {
        let map = self.map_arc();
        let lap = self.trace_lap();
        let mut lead_in = lead_in;
        let mut wanted = wanted;

        // On a provisional map the numbering can still change: name no corner yet.
        // Just before the end of the session no new homework any more.
        let ranking: Vec<(TrackTurn, f32)> = if map.provisional || !self.time_for_new_work() {
            Vec::new()
        } else {
            self.grouped_ranking()
                .into_iter()
                .filter(|x| self.cooldown_until.get(&x.0.number).map_or(true, |&until| lap >= until))
                .collect()
        };
        if !self.time_for_new_work() {
            if let Some(lead_in) = lead_in {
                self.enqueue(lead_in);
            }
            return;
        }

        // The corner the driver asked for, as soon as it has a clean pass to measure against; until then nothing else
        // starts
        if let (None, Some(w), false) = (&wanted, self.wanted_turn, map.provisional) {
            match map.turn_by_number(w).filter(|wt| self.best.contains_key(&wt.number)) {
                Some(wt) => {
                    wanted = Some(wt.clone());
                    self.wanted_turn = None;
                }
                None if lap - self.wanted_since_lap <= super::talk::WANTED_WAIT_LAPS => {
                    if let Some(lead_in) = lead_in {
                        self.enqueue(lead_in);
                    }
                    return;
                }
                None => self.wanted_turn = None,
            }
        }
        if let Some(wanted) = wanted.filter(|w| !map.provisional && self.best.contains_key(&w.number)) {
            let wanted_findings = self.ladder_findings(&wanted);
            let wanted_loss = sum(self.parts_of(&wanted).iter().map(|p| self.recent_loss(p.number, 3).unwrap_or(0.0)));
            let wanted_rung = wanted_findings.iter().map(|x| SkillLadder::rung_of(x.1.kind)).min();
            self.start_focus(&wanted, 0.0f32.max(wanted_loss), wanted_findings, wanted_rung, false, announce, lead_in, true);
            return;
        }

        if ranking.is_empty() {
            if !self.learning_said && self.completed_laps >= 1 && announce {
                self.learning_said = true;
                self.enqueue(CoachMessage::with(1, "tech-learning").add("cc_learning", vec![]));
            }
            if let Some(lead_in) = lead_in {
                self.enqueue(lead_in);
            }
            return;
        }

        // The skill ladder (Docs/research/driving-coaching.md §10): of the corners where time goes, the lowest rung
        // that does not hold yet. A brake point that moves from lap to lap before minimum speed, minimum speed before
        // the line, the line before trail braking, and moving the brake point last ("late braking should be the last
        // skill you work on"). Loss without a cause to point at (traffic, a gust) is no lesson.
        let least = self.options.min_focus_loss;
        let candidates: Vec<(TrackTurn, f32, Vec<PartFinding>)> = ranking
            .iter()
            .take(6)
            .filter(|x| x.1 >= least && self.best.contains_key(&x.0.number))
            .map(|x| (x.0.clone(), x.1, self.ladder_findings(&x.0)))
            .filter(|c| !c.2.is_empty())
            .collect();
        let rung: Option<SkillRung> = candidates.iter().flat_map(|c| c.2.iter()).map(|x| SkillLadder::rung_of(x.1.kind)).min();
        let on_rung =
            |c: &(TrackTurn, f32, Vec<PartFinding>)| rung.is_some_and(|r| c.2.iter().any(|x| SkillLadder::rung_of(x.1.kind) == r));
        // Spaced review: the corner from last time first, if it still has something on this rung.
        let mut chosen = match self.preferred_turn {
            Some(pref) if !self.preferred_used => candidates.iter().find(|c| c.0.number == pref && on_rung(c)),
            _ => None,
        };
        let review = chosen.is_some();
        if review {
            self.preferred_used = true;
        } else {
            chosen = candidates.iter().find(|c| on_rung(c));
        }
        let (turn, loss) = match chosen {
            Some(c) => (c.0.clone(), c.1),
            None => ranking[0].clone(),
        };
        if loss < least || !self.best.contains_key(&turn.number) {
            // Close to your own best everywhere: the next step is what the fastest driver here does better.
            if loss < least && self.choose_rival_focus(announce, &mut lead_in, lap) {
                return;
            }
            // Not after a lap or two without earlier sessions: then "within a tenth of your best" is just the lap you
            // drove (Laguna Seca practice, replayed 8 October: said at the end of the second lap).
            if lap - self.all_good_said_lap >= 10 && loss < least && (self.completed_laps >= 4 || self.has_history()) {
                self.all_good_said_lap = lap;
                let msg = lead_in.unwrap_or_else(|| CoachMessage::with(2, "tech-focus"));
                self.enqueue(msg.add("cc_all_good", vec![]));
            } else if let Some(lead_in) = lead_in {
                self.enqueue(lead_in);
            }
            return;
        }

        let findings = match chosen {
            Some(c) => c.2.clone(),
            None => self.ladder_findings(&turn),
        };
        self.start_focus(&turn, loss, findings, rung, review, announce, lead_in, false);
    }

    /// Work on this corner now: the targets from its best pass, and (with `announce`) the intro.
    /// `chosen_by_driver`: asked for by the driver: "Turn 5 it is", also when it is close to the best already.
    #[allow(clippy::too_many_arguments)]
    fn start_focus(
        &mut self,
        turn: &TrackTurn,
        loss: f32,
        ladder_findings: Vec<PartFinding>,
        rung: Option<SkillRung>,
        review: bool,
        announce: bool,
        lead_in: Option<CoachMessage>,
        chosen_by_driver: bool,
    ) {
        let map = self.map_arc();
        let best = Arc::clone(&self.best[&turn.number]);
        let parts = self.parts_of(turn);
        let runs = self.session_runs(turn.number);
        let problems: Vec<Arc<CornerRun>> = runs[runs.len().saturating_sub(3)..].iter().filter(|r| !Arc::ptr_eq(r, &best)).cloned().collect();
        // What belongs to the rung first; the rest (a later rung) only says something after the corner, if it still
        // plays.
        let mut findings = ladder_findings;
        findings.sort_by(|a, b| {
            let on = |x: &PartFinding| if rung.is_some_and(|r| SkillLadder::rung_of(x.1.kind) == r) { 0 } else { 1 };
            on(a).cmp(&on(b)).then(by_value(&b.1.score, &a.1.score))
        });
        CornerDiagnosis::grip_after_partner(&mut findings, |x| &x.1);
        let main_kind = findings.first().map(|x| x.1.kind);
        let focus_rung = main_kind.map_or(SkillRung::Line, SkillLadder::rung_of);
        let targets = CornerTargets { turn: turn.clone(), best: Arc::clone(&best) };
        // The intro below names the gear when that is the finding: then the count-down leaves it out for this corner.
        // The count-down was built before the intro counted as the gear line, so both said it sixteen seconds apart
        // (Cascavel qualifying, night of 28 Nov 2026: "Take it in fourth gear" and then "Brake 70 percent. Fourth
        // gear.").
        let gear_cues = if announce && main_kind == Some(FindingKind::Gear) { MAX_GEAR_CUES } else { 0 };

        let instruction = self.build_instruction(&targets, gear_cues);
        let mut focus = Focus::new(
            turn.clone(),
            parts.clone(),
            targets.clone(),
            loss,
            best.tech_time(),
            problems,
            instruction,
            focus_rung,
            main_kind.unwrap_or(FindingKind::ExitSlow),
        );
        focus.gear_cues = gear_cues;
        focus.previous_time = self.last_pass_time(&parts);
        self.raise(CornerCoachEvent::FocusChosen { turn: turn.number, kind: focus.main_kind, rung: focus_rung });
        let seen=self.session_runs(turn.number);
        self.raise(CornerCoachEvent::FocusEvidence(super::FocusEvidence{
            turn:turn.number,label:turn.label(),kind:focus.main_kind,rung:focus_rung,loss,
            rival:None,ref_lap:best.lap,from_history:best.source!="session",ref_seconds:best.tech_time(),
            clean:seen.iter().filter(|r| r.valid()).count(),passes:seen.len(),
        }));
        self.plan = None;
        // A pass of the new corner is judged after its own count-down, not after the last one of the corner before (a
        // corner asked for on the radio was judged on the pass driven just before: "you were 9 metres late" for a
        // pass Jack never called)
        self.countdown_lap = i32::MIN;
        self.out.prepare(&focus.instruction);
        // A new rung: say what it is about and why (research §10.2 one focus, §10.4 the principle). Going up is
        // progress.
        let previous_rung = self.rung;
        let new_rung = previous_rung != Some(focus_rung);
        self.rung = Some(focus_rung);
        self.out.log(&format!(
            "focus: rung {focus_rung:?}{}, T{}{} verlies {}s; {}",
            if new_rung { format!(" (was {})", previous_rung.map_or("-".to_string(), |r| format!("{r:?}"))) } else { String::new() },
            turn.number,
            if parts.len() > 1 { format!("-T{} (chicane)", parts[parts.len() - 1].number) } else { String::new() },
            f(loss, 3),
            findings
                .iter()
                .take(3)
                .map(|x| format!("T{} {:?} {}/{} ({})", x.0.number, x.1.kind, f(x.1.value, 0), f(x.1.reference, 0), f(x.1.score, 1)))
                .collect::<Vec<_>>()
                .join(", ")
        ));

        if !announce {
            focus.announced = true;
            self.focus = Some(focus);
            return;
        }

        let mut intro = lead_in.unwrap_or_else(|| CoachMessage::with(3, "tech-focus"));
        focus.intro_id = intro.id();
        self.focus = Some(focus);
        // Short explanations (Options.Brief): the corner, the one thing and the plan; none of the background.
        let brief = self.options.brief;
        // Back on a rung from earlier this session (a brake point that wanders again): straight to the corner.
        if !brief && new_rung && self.rungs_introduced.insert(focus_rung) && !self.qualifying {
            if previous_rung.is_some_and(|was| focus_rung > was) {
                intro.push("cc_rung_up", vec![]);
            }
            intro.push(SkillLadder::key(focus_rung), vec![]);
        }
        // Spaced review: "last time we worked on this one" before the corner itself.
        if review && !self.qualifying && !brief {
            intro.push("cc_review_last", vec![]);
        }
        if chosen_by_driver {
            intro.push(
                if loss >= self.options.min_focus_loss { "cc_focus_chosen" } else { "cc_focus_chosen_close" },
                vec![TurnRef::new(turn, &map).into(), CoachArg::Seconds(loss)],
            );
        } else {
            intro.push("cc_focus", vec![TurnRef::new(turn, &map).into(), CoachArg::Seconds(loss)]);
        }
        // One thing at a time: the rest comes after the corner, if it still plays then.
        if let Some((part, finding)) = findings.first() {
            if part.number == turn.number {
                intro.push(Self::diagnosis_key(finding.kind), Self::diagnosis_args(finding));
            } else {
                intro.phrases.push(self.part_phrase(part, finding));
            }
            if finding.kind == FindingKind::Gear {
                self.gear_line_lap = self.trace.as_ref().map_or(self.gear_line_lap, |t| t.lap_index());
            }
            if !brief {
                add_worth(&mut intro, finding, loss);
                let same_part = findings.iter().filter(|x| x.0.number == part.number).map(|x| &x.1);
                if let Some(why) = Self::grip_why(finding, same_part) {
                    intro.push(Self::diagnosis_key(why.kind), Self::diagnosis_args(why));
                }
            }
        }
        if !brief {
            self.add_track_context(&mut intro, &parts, main_kind, loss);
            self.add_guide_note(&mut intro, turn, main_kind);
            self.add_rival_context(&mut intro, &parts, main_kind);
        }
        // How the count-down goes he only has to explain a few times (with short explanations: once).
        let intros = self.focus_intros;
        self.focus_intros += 1;
        if intros < (if brief { 1 } else { 2 }) || !targets.flat() && targets.brake_point().is_none() {
            intro.push(plan_key(&targets, self.options.countdown_enabled), plan_args(&targets));
        }
        self.enqueue(intro);
    }

    /// The time of the last whole, counted pass (all parts together), or `None`.
    pub(super) fn last_pass_time(&self, parts: &[TrackTurn]) -> Option<f32> {
        self.lap_runs.keys().rev().find_map(|&lap| self.pass_runs(lap, parts)).map(|runs| sum(runs.iter().map(|r| r.tech_time())))
    }

    /// The passes of all parts in this lap, when they are all there and count; otherwise `None`.
    pub(super) fn pass_runs(&self, lap: i32, parts: &[TrackTurn]) -> Option<Vec<Arc<CornerRun>>> {
        let per_turn = self.lap_runs.get(&lap)?;
        let mut runs = Vec::new();
        for part in parts {
            let r = per_turn.get(part.number).filter(|r| r.valid())?;
            let counted = self.session_runs.get(part.number)?;
            if !counted.iter().any(|c| Arc::ptr_eq(c, r)) {
                return None;
            }
            runs.push(Arc::clone(r));
        }
        Some(runs)
    }

    pub(super) fn build_instruction(&self, t: &CornerTargets, gear_cues: i32) -> CoachMessage {
        let mut msg = CoachMessage::with(9, "instruction");
        msg.timed = true;
        let turn: CoachArg = TurnRef::short(&t.turn, &self.map_arc()).into();
        if t.brake_point().is_some() && t.brake_percent() < LIGHT_BRAKE_PERCENT {
            msg.push("cc_instr_dab", vec![turn]);
        } else if t.brake_point().is_some() {
            msg.push("cc_instr_brake", vec![turn, CoachArg::Percent(t.brake_percent() as f32)]);
        } else if t.lift_point().is_some() {
            msg.push("cc_instr_lift", vec![turn]);
        } else if t.linked() {
            msg.push("cc_instr_linked", vec![turn]);
        } else {
            msg.push("cc_instr_flat", vec![turn]);
        }
        if self.gear_to_say(t) && gear_cues < MAX_GEAR_CUES {
            msg.push("cc_instr_gear", vec![CoachArg::GearNo(t.best.apex_gear)]);
        }
        msg
    }

    pub(super) fn gear_line_allowed(&self) -> bool {
        self.trace.as_ref().map_or(true, |t| t.lap_index() - self.gear_line_lap >= GEAR_LINE_LAPS)
    }

    /// The gear of the pass to match goes into the countdown when the last pass was in another gear (and at most
    /// `MAX_GEAR_CUES` times per corner). Monza, 23 Oct 2026: a best ever through turn 6 in third instead of the usual
    /// second, and the driver asked "What about the gear?"; the countdown only gave the brake pressure.
    pub(super) fn gear_to_say(&self, t: &CornerTargets) -> bool {
        t.best.apex_gear > 0
            && self.gear_line_allowed()
            && self
                .session_runs(t.turn.number)
                .iter()
                .rev()
                .find(|r| !Arc::ptr_eq(r, &t.best) && r.apex_gear > 0)
                .is_some_and(|last| (last.apex_gear - t.best.apex_gear).abs() == 1)
    }

    pub fn diagnosis_key(kind: FindingKind) -> String {
        format!("cc_diag_{}", snake(kind))
    }

    pub fn gain_key(kind: FindingKind) -> String {
        format!("cc_gain_{}", snake(kind))
    }

    pub fn diagnosis_args(finding: &CornerFinding) -> Vec<CoachArg> {
        match finding.kind {
            FindingKind::BrakeTooSoft | FindingKind::BrakeTooHard => {
                vec![CoachArg::Percent(finding.value), CoachArg::Percent(finding.reference)]
            }
            FindingKind::ApexSlow | FindingKind::ApexFast | FindingKind::ExitSlow => vec![CoachArg::Kph(finding.value)],
            FindingKind::LiftTooMuch => vec![CoachArg::Percent(finding.reference)],
            FindingKind::BrakeWhileTurning => Vec::new(),
            FindingKind::LiftInFlat | FindingKind::ThrottleEarly => Vec::new(),
            FindingKind::Gear => vec![CoachArg::GearNo(finding.reference as i32), CoachArg::GearNo(finding.value as i32)],
            FindingKind::GripLeftApex | FindingKind::GripUnusedEntry | FindingKind::GripUnusedExit => {
                vec![CoachArg::Percent(finding.value)]
            }
            _ => vec![CoachArg::Meters(finding.value)],
        }
    }

    /// Done with this corner (or chicane): leave all parts alone for a while.
    pub(super) fn rest(&mut self, parts: &[TrackTurn]) {
        let until = self.trace_lap() + self.options.cooldown_laps;
        for part in parts {
            self.cooldown_until.insert(part.number, until);
        }
        self.focus = None;
        self.plan = None;
    }
}
