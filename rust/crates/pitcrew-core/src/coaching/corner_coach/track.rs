//! `CornerCoach.cs`, the section "The whole track and the fastest driver (8 October 2026)".

use std::sync::Arc;

use super::focus::{add_worth, plan_args, plan_key, snake, Focus};
use super::{f, sum, CornerCoach, CornerCoachEvent};
use crate::coaching::coach_messages::{CoachArg, CoachMessage, CornerCoachOutput, GuideField, GuideNote, TurnRef};
use crate::coaching::corner_diagnosis::{CornerDiagnosis, CornerFinding, CornerTargets, FindingKind};
use crate::coaching::corner_run::{CornerMeasure, CornerRun};
use crate::coaching::session_trace::{CoachSample, SessionTrace};
use crate::coaching::skill_ladder::SkillLadder;
use crate::coaching::track_corner_map::{TrackCornerMap, TrackTurn};
use crate::coaching::track_guides::TrackGuides;
use crate::coaching::track_overview::TrackOverview;

impl<O: CornerCoachOutput> CornerCoach<O> {
    /// A pass of the fastest driver counts as quicker than yours from this much (seconds, all parts together).
    pub const RIVAL_MIN_GAP: f32 = 0.1;

    /// A rival line's key: its "your own" form when the fastest lap is the player's own, its "_ref" form when the
    /// comparison is the reference lap of the fast group ("the fast laps are two tenths quicker here").
    fn rival_line(&self, key: &str) -> String {
        if self.rival_is_own {
            format!("{key}_own")
        } else if self.rival_is_group {
            format!("{key}_ref")
        } else {
            key.to_string()
        }
    }

    /// Builds the overview for the map in use when it is not there yet; false until the map is final (or when the
    /// map has no overview).
    pub(super) fn ensure_overview(&mut self) -> bool {
        let Some(map) = self.final_map() else {
            return false;
        };
        if self.overview_for != Some(self.map_id) {
            self.overview_for = Some(self.map_id);
            self.overview = TrackOverview::build(Some(&map));
            if let Some(overview) = &self.overview {
                self.out.log(&format!("overzicht: {}", overview.describe(&map)));
            }
        }
        self.overview.is_some()
    }

    /// The lap at a glance (sequences, the key corner, the exits that count); `None` until the map is final.
    pub fn overview(&mut self) -> Option<&TrackOverview> {
        if self.ensure_overview() {
            self.overview.as_ref()
        } else {
            None
        }
    }

    /// How much a corner (or chicane, by its exit) weighs when choosing what to work on: see TrackOverview.Weight.
    pub(super) fn weight_of(&mut self, first: &TrackTurn) -> f32 {
        if !self.ensure_overview() {
            return 1.0;
        }
        let (Some(map), Some(overview)) = (self.map.as_ref(), self.overview.as_ref()) else {
            return 1.0;
        };
        self.parts_of(first)
            .iter()
            .filter_map(|part| map.index_of_number(part.number))
            .map(|index| overview.weight(map, index))
            .fold(f32::NEG_INFINITY, f32::max)
    }

    /// The fastest valid lap on record here with this car, whoever drove it (from the server): lap distance, time,
    /// inputs and position, in the order driven. Jack compares your corners with it: where he brakes, how fast he
    /// goes through, where his line is, when he is back on the power.
    ///
    /// `own`: the fastest lap is the player's own (an earlier session): Jack says "your own fastest lap", not "the
    /// fastest lap, by André de Jong" (Kansai practice, 15 October).
    /// `group`: the lap is the reference lap of the fast group here (the archive's night, 1 November 2026): Jack says
    /// "the fast laps", not a name; the corner lines against it are the same.
    pub fn set_rival(&mut self, name: &str, lap_time: f32, lap: &[CoachSample], own: bool, group: bool) {
        // An empty lap: no fastest lap in these conditions, so no comparison at all.
        self.rival_name = if lap.is_empty() { None } else { Some(name.to_string()) };
        self.rival_is_own = own;
        self.rival_is_group = group && !own;
        self.rival_lap_time = lap_time;
        self.rival_lap = if lap.is_empty() { None } else { Some(lap.to_vec()) };
        self.rival_for = None;
        self.rival.clear();
        self.out.log(&format!(
            "snelste ronde: {name}{} {} ({} punten)",
            if group { " (referentie)" } else { "" },
            f(lap_time, 3),
            lap.len()
        ));
    }

    /// Jack compares with the reference lap of the fast group (`set_rival` with group), not with one driver's lap.
    pub fn rival_is_group(&self) -> bool {
        self.rival_name.is_some() && self.rival_is_group
    }

    /// The fastest driver's pass of a corner, measured like yours; `None` without one or before the map is final.
    pub fn rival_run(&mut self, turn: i32) -> Option<Arc<CornerRun>> {
        if self.rival_lap.is_none() || self.final_map().is_none() {
            return None;
        }
        if self.rival_for != Some(self.map_id) {
            self.measure_rival();
        }
        self.rival.get(&turn).cloned()
    }

    /// The lap three times in a row through a trace of its own, every corner measured in the middle one: a corner
    /// whose brake point lies before the line, or whose straight runs past it, is then whole.
    fn measure_rival(&mut self) {
        self.rival_for = Some(self.map_id);
        self.rival.clear();
        let map = self.map_arc();
        let mut trace = SessionTrace::new(self.track_length);
        if let Some(lap) = &self.rival_lap {
            for _ in 0..3 {
                for s in lap {
                    trace.add(s);
                }
            }
        }
        for turn in &map.turns {
            if let Some(run) = CornerMeasure::measure(&trace, &map, turn, 1, "rival").filter(|run| run.valid()) {
                self.rival.insert(turn.number, Arc::new(run));
            }
        }
        self.out.log(&format!("snelste ronde gemeten: {} van {} bochten", self.rival.len(), map.turns.len()));
    }

    /// How many corners the lap has, as Jack numbers them: with the circuit's own numbers the highest one. "Here's
    /// the lap in one go: 10 corners. The most important corner is the last one: turn 11" (Laguna Seca, 21 October):
    /// the map has ten corners because the circuit's turn 1 is a flat kink, and the numbers go to 11.
    pub(super) fn spoken_turn_count(map: &TrackCornerMap) -> i32 {
        let count = map.turns.len() as i32;
        if map.turns.iter().any(|t| t.official.is_some()) {
            count.max(map.turns.iter().map(|t| t.label()).max().unwrap_or(count))
        } else {
            count
        }
    }

    /// Once per track while the app runs, in practice at a lap line: how many corners, which ones come in one go, the
    /// corner onto the longest straight, the turn that sets it up, and whose lap Jack
    /// compares with.
    pub(super) fn brief_track(&mut self) -> bool {
        if self.options.brief {
            return false; // short explanations: no overview of the lap
        }
        if !self.ensure_overview() || !self.time_for_new_work() {
            return false;
        }
        let map = self.map_arc();
        let Some(overview) = self.overview.clone() else {
            return false;
        };
        if !self.overview_said.insert(format!("{}/{}", f(map.track_length, 0), map.turns.len())) {
            return false;
        }

        // Short: it is heard while driving, and the whole overview in one go was "too long" (voice note, 9 Oct 2026:
        // ten corners, the chain, the last corner, the one before it and the record lap took about 40 seconds). The
        // corner count and the one thing that matters most; the sequence and the setup turn come up when
        // Jack works on them (cc_ov_setup_hint, cc_ov_setup_focus), and the record lap is a message of its own.
        let mut msg = CoachMessage::with(3, "tech-overview");
        msg.push("cc_ov_intro", vec![Self::spoken_turn_count(&map).into()]); // as the turns are numbered (cc_map_built says the same)
        if let Some(key) = overview.key_turn {
            // Keep the phrase key so drivers' edited lines still apply.
            msg.push("cc_ov_last", vec![TurnRef::new(&map.turns[key], &map).into(), CoachArg::Meters(TrackOverview::straight_after(&map, key))]);
        } else if let Some(&(turn, straight)) = overview.key_exits.first() {
            msg.push("cc_ov_exit", vec![TurnRef::short(&map.turns[turn], &map).into(), CoachArg::Meters(straight)]);
        }
        self.enqueue(msg);
        if let Some(name) = self.rival_name.clone().filter(|_| self.rival_lap_time > 0.0) {
            let key = self.rival_line("cc_ov_rival");
            self.enqueue(
                CoachMessage::with(2, "tech-overview-rival").add(key, vec![name.into(), CoachArg::LapTimeValue(self.rival_lap_time)]),
            );
        }
        // And one sentence on what is possible here, the nearest first: your own best corners together or the fastest
        // corners driven here (CornerCoach.Combined), else what the car itself can do when that is clearly more
        // (CornerCoach.CarLap)
        let possible = match self.combined_lap_line() {
            Some(line) => Some(line),
            None => self.car_lap_line(),
        };
        if let Some(possible) = possible {
            self.enqueue(possible);
        }
        true
    }

    /// The track (and layout) the coach is on, for the track guide's notes and the circuit's own corner numbers (set
    /// by the engine).
    pub fn track_name(&self) -> &str {
        &self.track_name
    }

    pub fn set_track_name(&mut self, name: &str) {
        self.track_name = name.to_string();
        self.apply_official_numbers();
    }

    pub fn track_variation(&self) -> &str {
        &self.track_variation
    }

    pub fn set_track_variation(&mut self, variation: &str) {
        self.track_variation = variation.to_string();
        self.apply_official_numbers();
    }

    fn apply_official_numbers(&mut self) {
        if let Some(map) = self.map.as_mut() {
            Arc::make_mut(map).apply_official_numbers(&self.track_name, &self.track_variation);
        }
        self.refresh_turns();
    }

    /// The turns the coach holds as copies (the C# holds the turn objects of the map) take the map's numbers again.
    fn refresh_turns(&mut self) {
        let Some(map) = self.map.clone() else {
            return;
        };
        let fresh = |turn: &mut TrackTurn| {
            if let Some(now) = map.turn_by_number(turn.number) {
                *turn = now.clone();
            }
        };
        if let Some(focus) = self.focus.as_mut() {
            fresh(&mut focus.turn);
            fresh(&mut focus.targets.turn);
            focus.parts.iter_mut().for_each(fresh);
        }
        if let Some(judged) = self.last_judged.as_mut() {
            fresh(&mut judged.0);
        }
        self.fixed_turns.iter_mut().for_each(|fixed| fresh(&mut fixed.0));
    }

    /// The map the coach works with, numbered as the circuit numbers its corners (TrackTurn.Official).
    pub(super) fn use_map(&mut self, map: Option<Arc<TrackCornerMap>>) {
        self.map = map;
        self.map_id += 1;
        if let Some(map) = self.map.as_mut().filter(|_| !self.track_name.is_empty()) {
            let numbered = Arc::make_mut(map).apply_official_numbers(&self.track_name, &self.track_variation);
            let turns = map.turns.len();
            self.out.log(&format!("officiele nummers: {numbered} van {turns} bochten"));
        }
    }

    /// The track guide's corner number for one of the map's turns, or `None`: the map numbers its own turns, so they
    /// are matched to the guide's corners by order, direction and speed (TrackGuides.AlignTurns), once per map and
    /// track.
    pub fn guide_turn(&mut self, turn_number: i32) -> Option<i32> {
        let map = self.map.clone()?;
        if self.track_name.is_empty() {
            return None;
        }
        let kept = self
            .guide_turns
            .as_ref()
            .is_some_and(|kept| kept.0 == self.map_id && kept.1 == self.track_name && kept.2 == self.track_variation);
        if !kept {
            let corners = TrackGuides::align_turns(&self.track_name, &self.track_variation, &map.turns, map.track_length);
            self.guide_turns = Some((self.map_id, self.track_name.clone(), self.track_variation.clone(), corners));
        }
        self.guide_turns.as_ref().and_then(|kept| kept.3.get(&turn_number).copied())
    }

    /// The track guide's note that fits what is wrong in the focus corner: the brake reference for a braking problem,
    /// the apex for the line and minimum speed, the exit for the way out (owner, 14 Oct 2026: the guides are there
    /// for the coaches to use when they react to the driving). Once per corner and note in a session; when the guide
    /// has no such note, its usual mistake. In the player's language, or not at all.
    pub(super) fn add_guide_note(&mut self, intro: &mut CoachMessage, turn: &TrackTurn, main: Option<FindingKind>) {
        let Some(kind) = main.filter(|_| !self.track_name.is_empty()) else {
            return;
        };
        let field = match kind {
            FindingKind::BrakeEarly
            | FindingKind::BrakeLate
            | FindingKind::BrakePointVaries
            | FindingKind::BrakeTooSoft
            | FindingKind::BrakeTooHard
            | FindingKind::ReleaseTooEarly
            | FindingKind::GripUnusedEntry => GuideField::Brake,
            FindingKind::ApexSlow
            | FindingKind::ApexFast
            | FindingKind::LineApexWide
            | FindingKind::LineEntryInside
            | FindingKind::TurnInEarly
            | FindingKind::TurnInLate
            | FindingKind::BrakeWhileTurning
            | FindingKind::GripLeftApex
            | FindingKind::LineTight => GuideField::Apex,
            FindingKind::ExitSlow
            | FindingKind::ThrottleEarly
            | FindingKind::ThrottleLate
            | FindingKind::ThrottleTimid
            | FindingKind::LineExitInside
            | FindingKind::LineExitWide
            | FindingKind::GripUnusedExit => GuideField::Exit,
            _ => return,
        };
        let Some(corner) = self.guide_turn(turn.number) else {
            return;
        };
        let mut field = field;
        if !TrackGuides::has_note(&self.track_name, &self.track_variation, corner, field) {
            if !TrackGuides::has_note(&self.track_name, &self.track_variation, corner, GuideField::Mistakes) {
                return;
            }
            field = GuideField::Mistakes;
        }
        if !self.guide_notes_said.insert((corner, field)) {
            return;
        }
        intro.push(
            format!("cc_guide_{}", format!("{field:?}").to_lowercase()),
            vec![GuideNote { track: self.track_name.clone(), variation: self.track_variation.clone(), corner, field }.into()],
        );
    }

    /// The place of the focus corner on the lap: the key corner (said once a session), the preceding corner that
    /// sets it up, and for an entry or line fault in the key corner, that it starts in the one before.
    pub(super) fn add_track_context(&mut self, intro: &mut CoachMessage, parts: &[TrackTurn], main: Option<FindingKind>, loss: f32) {
        let exit_turn = parts[parts.len() - 1].number;
        if loss >= 0.12 {
            if let Some(straight_loss) = self.recent_straight_loss(exit_turn, 3) {
                if straight_loss >= 0.08 && straight_loss >= 0.5 * loss && straight_loss < loss - 0.02 {
                    intro.push("cc_straight_cost", vec![CoachArg::Seconds(straight_loss)]);
                }
            }
        }

        if !self.ensure_overview() {
            return;
        }
        let map = self.map_arc();
        let Some((key, setup)) = self.overview.as_ref().and_then(|ov| ov.key_turn.map(|key| (key, ov.setup_turn))) else {
            return;
        };
        let key = &map.turns[key];
        let setup = setup.map(|index| &map.turns[index]);
        let holds = |turn: &TrackTurn| parts.iter().any(|p| p.number == turn.number);
        if holds(key) {
            if !self.key_turn_said {
                self.key_turn_said = true;
                intro.push("cc_ov_last_focus", vec![]);
            }
            if let Some(setup) = setup.filter(|setup| !holds(setup)) {
                if matches!(
                    main,
                    Some(
                        FindingKind::LineEntryInside
                            | FindingKind::TurnInEarly
                            | FindingKind::TurnInLate
                            | FindingKind::LineApexWide
                            | FindingKind::ApexSlow
                    )
                ) {
                    intro.push("cc_ov_setup_hint", vec![TurnRef::short(setup, &map).into(), TurnRef::short(key, &map).into()]);
                }
            }
        } else if let Some(setup) = setup.filter(|setup| holds(setup)) {
            intro.push("cc_ov_setup_focus", vec![TurnRef::short(setup, &map).into(), TurnRef::short(key, &map).into()]);
        }
    }

    /// When the fastest driver is quicker through the focus corner than your best: by how much, and the biggest thing
    /// he does differently, unless that is what was just said about your own best.
    pub(super) fn add_rival_context(&mut self, intro: &mut CoachMessage, parts: &[TrackTurn], said: Option<FindingKind>) {
        let Some(name) = self.rival_name.clone() else {
            return;
        };
        let Some(gap) = self.rival_gap(parts).filter(|&gap| gap >= Self::RIVAL_MIN_GAP) else {
            return;
        };
        intro.push(self.rival_line("cc_rv_gap"), vec![name.into(), CoachArg::Seconds(gap)]);
        // Not how he brakes: the count-in that follows takes your own best as the target, and "On the fastest lap
        // it's 100 percent" followed by "Brake with 50 percent pedal" in one message was two targets at once (voice
        // note, 9 Oct 2026, Hockenheim T2: "that was bad advice"). His brake point and pressure are for a focus on
        // his pass (ChooseRivalFocus).
        let finding = self
            .rival_findings(&parts[0])
            .into_iter()
            .find(|x| Some(x.kind) != said && !matches!(x.kind, FindingKind::BrakeTooSoft | FindingKind::BrakeEarly));
        if let Some(finding) = finding {
            if let Some(key) = Self::rival_key(finding.kind) {
                intro.push(key, Self::diagnosis_args(&finding));
            }
        }
    }

    /// Your best through all parts minus the fastest driver's; `None` when a part has no pass of either.
    fn rival_gap(&mut self, parts: &[TrackTurn]) -> Option<f32> {
        let mut gap = 0.0f32;
        for p in parts {
            let rival = self.rival_run(p.number)?;
            let mine = self.best.get(&p.number)?;
            gap += mine.tech_time() - rival.tech_time();
        }
        Some(gap)
    }

    /// What your last passes do differently from the fastest driver's, biggest first, for the faults Jack can name.
    fn rival_findings(&mut self, turn: &TrackTurn) -> Vec<CornerFinding> {
        let Some(rival) = self.rival_run(turn.number) else {
            return Vec::new();
        };
        let runs = self.session_runs(turn.number);
        let recent: Vec<&CornerRun> = runs[runs.len().saturating_sub(3)..].iter().map(|r| r.as_ref()).collect();
        if recent.is_empty() {
            return Vec::new();
        }
        CornerDiagnosis::diagnose(&recent, &rival, turn, &self.map_arc())
            .into_iter()
            .filter(|x| Self::rival_key(x.kind).is_some())
            .collect()
    }

    /// The line for a difference with the fastest driver ("he brakes 12 metres later"), or `None` for one not worth
    /// naming.
    pub fn rival_key(kind: FindingKind) -> Option<String> {
        match kind {
            FindingKind::BrakeEarly
            | FindingKind::BrakeTooSoft
            | FindingKind::ReleaseTooEarly
            | FindingKind::TurnInEarly
            | FindingKind::TurnInLate
            | FindingKind::ApexSlow
            | FindingKind::ThrottleLate
            | FindingKind::ThrottleTimid
            | FindingKind::LineEntryInside
            | FindingKind::LineApexWide
            | FindingKind::LineExitInside
            | FindingKind::LineExitWide
            | FindingKind::LiftTooMuch
            | FindingKind::LiftInFlat
            | FindingKind::Gear
            | FindingKind::ExitSlow => Some(format!("cc_rv_{}", snake(kind))),
            _ => None,
        }
    }

    /// Every corner is within a few hundredths of your own best: work on the one where the fastest driver gains most
    /// (weighted like the own ranking), with his pass as the target, except his brake point (braking later is the
    /// last rung of the ladder; the line says how much later he brakes). False when there is no such corner; the
    /// lead-in is only taken when the corner is announced with it.
    pub(super) fn choose_rival_focus(&mut self, announce: bool, lead_in: &mut Option<CoachMessage>, lap: i32) -> bool {
        let (Some(name), Some(map)) = (self.rival_name.clone(), self.map.clone()) else {
            return false;
        };
        // "Close to your best everywhere" only means something after a few laps (or with passes from earlier
        // sessions): after one lap your best is the lap you just drove.
        if self.completed_laps < 4 && !self.has_history() {
            return false;
        }
        let mut chosen: Option<(TrackTurn, f32, Vec<CornerFinding>)> = None;
        let mut chosen_score = 0.0f32;
        for turn in &map.turns {
            if turn.group_part > 1 {
                continue;
            }
            if self.cooldown_until.get(&turn.number).is_some_and(|&until| lap < until) {
                continue;
            }
            if !self.best.contains_key(&turn.number) {
                continue;
            }
            let parts = self.parts_of(turn);
            let Some(gap) = self.rival_gap(&parts).filter(|&gap| gap >= Self::RIVAL_MIN_GAP) else {
                continue;
            };
            let findings = self.rival_findings(turn);
            if findings.is_empty() {
                continue;
            }
            let score = gap * self.weight_of(turn);
            if score > chosen_score {
                chosen = Some((turn.clone(), gap, findings));
                chosen_score = score;
            }
        }
        let Some((turn, gap, findings)) = chosen else {
            return false;
        };

        let Some(rival) = self.rival_run(turn.number) else {
            return false;
        };
        let own = Arc::clone(&self.best[&turn.number]);
        let main = findings[0].clone();
        let targets = CornerTargets { turn: turn.clone(), best: if main.kind == FindingKind::BrakeEarly { own } else { Arc::clone(&rival) } };
        let parts = self.parts_of(&turn);
        let rung = SkillLadder::rung_of(main.kind);
        let runs = self.session_runs(turn.number);
        let problem_runs = runs[runs.len().saturating_sub(3)..].to_vec();
        let mut focus = Focus::new(
            turn.clone(),
            parts.clone(),
            targets.clone(),
            gap,
            sum(parts.iter().map(|p| self.best.get(&p.number).map_or(0.0, |b| b.tech_time()))),
            problem_runs,
            self.build_instruction(&targets, 0),
            rung,
            main.kind,
        );
        focus.previous_time = self.last_pass_time(&parts);
        focus.rival = true;
        self.raise(CornerCoachEvent::FocusChosen { turn: turn.number, kind: main.kind, rung });
        let seen=self.session_runs(turn.number);
        self.raise(CornerCoachEvent::FocusEvidence(super::FocusEvidence{
            turn:turn.number,label:turn.label(),kind:main.kind,rung,loss:gap,
            rival:self.rival_name.clone(),ref_lap:rival.lap,from_history:false,ref_seconds:focus.best_at_start,
            clean:seen.iter().filter(|r| r.valid()).count(),passes:seen.len(),
        }));
        self.plan = None;
        self.countdown_lap = i32::MIN;
        self.rung = Some(rung);
        self.out.prepare(&focus.instruction);
        self.out.log(&format!(
            "focus tegen {name}: T{} {}s; {}",
            turn.number,
            f(gap, 3),
            findings
                .iter()
                .take(3)
                .map(|x| format!("{:?} {}/{} ({})", x.kind, f(x.value, 0), f(x.reference, 0), f(x.score, 1)))
                .collect::<Vec<_>>()
                .join(", ")
        ));
        if !announce {
            focus.announced = true;
            self.focus = Some(focus);
            return true;
        }

        let mut intro = lead_in.take().unwrap_or_else(|| CoachMessage::with(3, "tech-focus"));
        focus.intro_id = intro.id();
        self.focus = Some(focus);
        intro.push(self.rival_line("cc_rv_focus"), vec![TurnRef::new(&turn, &map).into(), name.into(), CoachArg::Seconds(gap)]);
        if let Some(key) = Self::rival_key(main.kind) {
            intro.push(key, Self::diagnosis_args(&main));
        }
        add_worth(&mut intro, &main, gap);
        self.add_track_context(&mut intro, &parts, Some(main.kind), 0.0);
        let intros = self.focus_intros;
        self.focus_intros += 1;
        if intros < 2 || !targets.flat() && targets.brake_point().is_none() {
            intro.push(plan_key(&targets, self.options.countdown_enabled), plan_args(&targets));
        }
        self.enqueue(intro);
        true
    }
}
