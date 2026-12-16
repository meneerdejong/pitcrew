//! Port of `Experiments/ExperimentRunner.cs`.
//!
//! The passes come from Jack's `CornerCoachEvent::RunMeasured` (the C# event `CornerCoach.RunMeasured`), as the
//! `Arc<CornerRun>` that event carries. Times are seconds since 1970 (UTC), given by the caller. Where the C# keeps a
//! reference to the map's `TrackTurn`, this keeps a copy of the turn.

use super::definition::ExperimentDefinition;
use super::stats::ExperimentStats;
use super::variants::{ExperimentMeasures, ExperimentVariants};
use crate::coaching::corner_diagnosis::by_value;
use crate::coaching::{CornerRun, SkillLadder, TrackCornerMap, TrackTurn};
use std::collections::{HashMap, HashSet};
use std::sync::Arc;
use std::time::{SystemTime, UNIX_EPOCH};

/// What happened in a proef after a pass; the coach turns it into a line (CoachingEngine.Experiment).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub enum ExperimentEventKind {
    /// The corner is chosen. [`ExperimentEvent::next`] is `None` when reference passes come first.
    CornerChosen,
    /// The usual way through is known ([`ExperimentEvent::value`]: km/h, or metres from the apex).
    ReferenceDone,
    /// A pass counted for the variant that was asked.
    Counted,
    /// A pass counted, but for the other variant than the one asked.
    CountedOther,
    /// A pass that was neither variant clearly.
    Unclear,
    /// A pass that did not count (traffic, off, a lap that was too slow, ...).
    NotCounted,
    /// A lap of the score proef is in ([`ExperimentEvent::value`]: the brake point spread so far, m).
    LapDone,
    Done,
}

#[derive(Debug, Clone, PartialEq)]
pub struct ExperimentEvent {
    pub kind: ExperimentEventKind,
    pub variant: Option<String>,
    pub next: Option<String>,
    pub turn: Option<TrackTurn>,
    /// NaN when the event has no number.
    pub value: f32,
    pub count_a: i32,
    pub count_b: i32,
    pub reason: Option<String>,
}

impl ExperimentEvent {
    /// An event of this kind with nothing else filled in (the defaults of the C# record).
    pub fn new(kind: ExperimentEventKind) -> Self {
        Self { kind, variant: None, next: None, turn: None, value: f32::NAN, count_a: 0, count_b: 0, reason: None }
    }
}

/// One measure of a finished proef: the medians of both variants and their difference with its noise.
#[derive(Debug, Clone, PartialEq)]
pub struct ExperimentMeasureResult {
    pub measure: String,
    pub a: f32,
    pub b: f32,
    pub difference: f32,
    pub noise: f32,
    pub clear: bool,
}

/// A finished proef, as it goes to the card and the server.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct ExperimentOutcome {
    pub slug: String,
    pub turn_number: i32,
    pub start_variant: String,
    pub passes_a: i32,
    pub passes_b: i32,
    pub primary: Option<ExperimentMeasureResult>,
    pub measures: Vec<ExperimentMeasureResult>,
    /// The score proef: the median brake point spread over the braking corners (m).
    pub score: Option<f32>,
    /// The score proef: at least half the braking corners under Jack's threshold.
    pub target_met: Option<bool>,
    pub corners: i32,
    /// The score proef: braking corners under Jack's threshold.
    pub corners_under: i32,
    pub driven_at_utc: f64,
}

impl ExperimentOutcome {
    /// The variant that came out ahead for this driver, or `None` when the difference was not clear.
    pub fn better<'a>(&self, definition: &'a ExperimentDefinition) -> Option<&'a str> {
        let p = self.primary.as_ref().filter(|p| p.clear)?;
        if !definition.has_variants() {
            return None;
        }
        let b_ahead = if ExperimentMeasures::higher_is_better(&p.measure) { p.difference > 0.0 } else { p.difference < 0.0 };
        Some(definition.variants[if b_ahead { 1 } else { 0 }].as_str())
    }
}

/// Runs a proef on the passes Jack measures (CornerCoach.RunMeasured), following Fase 0 (Docs/experiments/FASE-0.md):
/// one corner, the variants lap by lap, starting with the variant the app drew for this driver, each pass sorted by
/// what the driver did. A pass of the other variant counts for that one; the next one asked is always the variant
/// with fewer passes, so a lap that went wrong is simply driven again. Done when both have
/// [`ExperimentDefinition::min_passes_each`].
///
/// The score proef (the same brake point) takes every braking corner, lap after lap, and is done after that many
/// laps. No speech and no clock here: the coach says what the events mean, and the caller gives the time.
pub struct ExperimentRunner {
    def: ExperimentDefinition,
    a: Vec<Arc<CornerRun>>,
    b: Vec<Arc<CornerRun>>,
    reference: Vec<Arc<CornerRun>>,
    /// Per turn, in the order the turns were first seen (as the C# dictionary is walked).
    scan: Vec<(i32, Vec<Arc<CornerRun>>)>,
    scan_lap: i32,
    /// Per turn, in the order the turns were first seen.
    braked: Vec<(i32, Vec<Arc<CornerRun>>)>,
    lap_turns: HashMap<i32, HashSet<i32>>,
    laps_done: i32,
    last_lap: i32,
    usual: f32,
    start_variant: String,
    started_utc: f64,
    turn: Option<TrackTurn>,
    next: Option<String>,
    outcome: Option<ExperimentOutcome>,
}

impl ExperimentRunner {
    /// Passes driven the usual way first, for a proef that compares with the usual (apex speed, throttle).
    pub const REFERENCE_PASSES: usize = 2;
    /// A deliberate pass "three km/h faster" counts from this much over the usual speed at the slowest point.
    pub const FASTER_FROM_KPH: f32 = 2.0;
    /// A pass the usual way is within this much of the usual speed.
    pub const USUAL_WITHIN_KPH: f32 = 1.5;
    /// Earlier or later on the throttle than usual by this much (m) is the variant.
    pub const THROTTLE_SHIFT_METRES: f32 = 5.0;

    /// `started_utc`: when the proef began; `None` for now.
    pub fn new(definition: ExperimentDefinition, start_with_b: bool, started_utc: Option<f64>) -> Self {
        let start_variant =
            if definition.has_variants() { definition.variants[if start_with_b { 1 } else { 0 }].clone() } else { String::new() };
        Self {
            next: (!start_variant.is_empty()).then(|| start_variant.clone()),
            start_variant,
            started_utc: started_utc
                .unwrap_or_else(|| SystemTime::now().duration_since(UNIX_EPOCH).map_or(0.0, |since| since.as_secs_f64())),
            def: definition,
            a: Vec::new(),
            b: Vec::new(),
            reference: Vec::new(),
            scan: Vec::new(),
            scan_lap: i32::MIN,
            braked: Vec::new(),
            lap_turns: HashMap::new(),
            laps_done: 0,
            last_lap: i32::MIN,
            usual: f32::NAN,
            turn: None,
            outcome: None,
        }
    }

    pub fn definition(&self) -> &ExperimentDefinition {
        &self.def
    }

    pub fn start_variant(&self) -> &str {
        &self.start_variant
    }

    pub fn started_utc(&self) -> f64 {
        self.started_utc
    }

    /// The corner of the proef, once chosen (not for the score proef).
    pub fn turn(&self) -> Option<&TrackTurn> {
        self.turn.as_ref()
    }

    /// The variant asked for the next pass; `None` while the corner or the usual is not known yet.
    pub fn next(&self) -> Option<&str> {
        self.next.as_deref()
    }

    pub fn count_a(&self) -> i32 {
        self.a.len() as i32
    }

    pub fn count_b(&self) -> i32 {
        self.b.len() as i32
    }

    pub fn laps_done(&self) -> i32 {
        self.laps_done
    }

    pub fn usual(&self) -> f32 {
        self.usual
    }

    pub fn done(&self) -> bool {
        self.outcome.is_some()
    }

    pub fn outcome(&self) -> Option<&ExperimentOutcome> {
        self.outcome.as_ref()
    }

    pub fn is_score(&self) -> bool {
        !self.def.has_variants()
    }

    fn needs_reference(&self) -> bool {
        matches!(self.def.detector.as_str(), "apex_speed" | "throttle_timing")
    }

    fn waiting_for_reference(&self) -> bool {
        self.needs_reference() && self.reference.len() < Self::REFERENCE_PASSES
    }

    /// An event of the proef on its corner, with the counts as they stand.
    fn event(&self, kind: ExperimentEventKind) -> ExperimentEvent {
        ExperimentEvent {
            next: self.next.clone(),
            turn: self.turn.clone(),
            count_a: self.count_a(),
            count_b: self.count_b(),
            ..ExperimentEvent::new(kind)
        }
    }

    /// A pass Jack measured, live. `counted`: he counted it (valid, no traffic in the way, no incident).
    pub fn on_run(&mut self, run: &Arc<CornerRun>, counted: bool, map: &TrackCornerMap, now_utc: f64) -> Vec<ExperimentEvent> {
        let mut events = Vec::new();
        if self.done() || map.provisional {
            return events;
        }
        if self.is_score() {
            self.on_score_run(run, counted, map, now_utc, &mut events);
            return events;
        }

        if self.turn.is_none() {
            self.turn = Self::choose_from_map(&self.def, map).or_else(|| self.choose_from_runs(run, counted, map));
            let Some(number) = self.turn.as_ref().map(|t| t.number) else {
                return events;
            };
            if self.waiting_for_reference() {
                self.next = None;
            }
            events.push(ExperimentEvent { count_a: 0, count_b: 0, ..self.event(ExperimentEventKind::CornerChosen) });
            // A pass of this corner before it was chosen was not driven for the proef
            if run.turn_number == number {
                return events;
            }
        }
        if Some(run.turn_number) != self.turn.as_ref().map(|t| t.number) {
            return events;
        }

        if !counted {
            events.push(ExperimentEvent { reason: run.invalid_reason(), ..self.event(ExperimentEventKind::NotCounted) });
            return events;
        }

        if self.waiting_for_reference() {
            self.reference.push(Arc::clone(run));
            if self.reference.len() == Self::REFERENCE_PASSES {
                let usual: Vec<f32> = if self.def.detector == "apex_speed" {
                    self.reference.iter().map(|r| r.min_speed_kph()).collect()
                } else {
                    self.reference.iter().filter_map(|r| ExperimentVariants::throttle_from_apex(r, map)).collect()
                };
                self.usual = ExperimentStats::median(&usual);
                if self.usual.is_nan() {
                    self.reference.clear(); // no throttle point found: drive the usual passes again
                    return events;
                }
                self.next = Some(self.start_variant.clone());
                events.push(ExperimentEvent {
                    value: self.usual,
                    count_a: 0,
                    count_b: 0,
                    ..self.event(ExperimentEventKind::ReferenceDone)
                });
            }
            return events;
        }

        let Some(did) = self.classify(run, map) else {
            events.push(ExperimentEvent { value: self.lever(run, map), ..self.event(ExperimentEventKind::Unclear) });
            return events;
        };
        let asked = self.next.clone().unwrap_or_else(|| self.start_variant.clone());
        let (variant_a, variant_b) = (self.def.variants[0].clone(), self.def.variants[1].clone());
        if did == variant_a {
            self.a.push(Arc::clone(run));
        } else {
            self.b.push(Arc::clone(run));
        }
        let need = self.def.min_passes_each;
        let (count_a, count_b) = (self.count_a(), self.count_b());
        if count_a >= need && count_b >= need {
            self.next = None;
            self.outcome = Some(self.finish(now_utc));
            events.push(ExperimentEvent { variant: Some(did), ..self.event(ExperimentEventKind::Done) });
            return events;
        }
        self.next = Some(if count_a >= need {
            variant_b
        } else if count_b >= need || count_a < count_b {
            variant_a
        } else if count_b < count_a || did == variant_a {
            variant_b
        } else {
            variant_a
        });
        let kind = if did == asked { ExperimentEventKind::Counted } else { ExperimentEventKind::CountedOther };
        events.push(ExperimentEvent { value: self.lever(run, map), variant: Some(did), ..self.event(kind) });
        events
    }

    /// Which variant the pass was, or `None` when neither clearly.
    fn classify(&self, run: &CornerRun, map: &TrackCornerMap) -> Option<String> {
        let variants = &self.def.variants;
        match self.def.detector.as_str() {
            "brake_style" => ExperimentVariants::brake_style(run, map).map(str::to_owned),
            "apex_speed" => {
                let d = run.min_speed_kph() - self.usual;
                if d >= Self::FASTER_FROM_KPH {
                    Some(variants[1].clone())
                } else if d.abs() <= Self::USUAL_WITHIN_KPH {
                    Some(variants[0].clone())
                } else {
                    None
                }
            }
            "throttle_timing" => {
                let at = ExperimentVariants::throttle_from_apex(run, map)?;
                let d = at - self.usual;
                // variants: late (A), early (B)
                if d <= -Self::THROTTLE_SHIFT_METRES {
                    Some(variants[1].clone())
                } else if d >= Self::THROTTLE_SHIFT_METRES {
                    Some(variants[0].clone())
                } else {
                    None
                }
            }
            _ => None,
        }
    }

    /// What the driver changed in this pass, for the line: km/h against the usual, metres of throttle against the
    /// usual, metres of brake past the turn-in. NaN when it does not apply.
    pub fn lever(&self, run: &CornerRun, map: &TrackCornerMap) -> f32 {
        match self.def.detector.as_str() {
            "apex_speed" => run.min_speed_kph() - self.usual,
            "throttle_timing" => ExperimentVariants::throttle_from_apex(run, map).map_or(f32::NAN, |at| at - self.usual),
            "brake_style" => match (run.brake_release, run.turn_in) {
                (Some(release), Some(turn_in)) => map.delta(turn_in, release),
                _ => f32::NAN,
            },
            _ => f32::NAN,
        }
    }

    /// The corner by what the map shows: the slowest braking corner, or the one before the longest straight.
    fn choose_from_map(def: &ExperimentDefinition, map: &TrackCornerMap) -> Option<TrackTurn> {
        let braked = Self::candidates(map);
        // The first of equals, as `OrderBy(...).First()` gives it.
        let chosen = match def.corners.as_str() {
            "one_slow" => braked.iter().copied().reduce(|best, i| {
                if by_value(&map.turns[i].min_speed_kph, &map.turns[best].min_speed_kph).is_lt() {
                    i
                } else {
                    best
                }
            }),
            "one_onto_straight" => braked.iter().copied().reduce(|best, i| {
                if by_value(&Self::straight_after(map, i), &Self::straight_after(map, best)).is_gt() {
                    i
                } else {
                    best
                }
            }),
            _ => None,
        };
        chosen.map(|i| map.turns[i].clone())
    }

    /// The hardest braking corner (most speed lost on the brakes), from the first lap with most braking corners
    /// measured.
    fn choose_from_runs(&mut self, run: &Arc<CornerRun>, counted: bool, map: &TrackCornerMap) -> Option<TrackTurn> {
        if self.def.corners != "one_heavy_braking" {
            return None;
        }
        let candidates = Self::candidates(map);
        if run.lap != self.scan_lap {
            let lap: Vec<&Arc<CornerRun>> =
                self.scan.iter().flat_map(|(_, runs)| runs).filter(|r| r.lap == self.scan_lap).collect();
            if lap.len() >= (candidates.len() / 2).max(2) {
                let lost = |r: &CornerRun| r.entry_speed - r.min_speed;
                // The first of equals, as `OrderByDescending(...).First()` gives it.
                let hardest = lap.iter().copied().reduce(|best, r| if by_value(&lost(r), &lost(best)).is_gt() { r } else { best });
                let turn = hardest.and_then(|h| candidates.iter().find(|&&i| map.turns[i].number == h.turn_number));
                if let Some(&i) = turn {
                    return Some(map.turns[i].clone());
                }
            }
            self.scan.clear();
            self.scan_lap = run.lap;
        }
        if counted && run.braked() && candidates.iter().any(|&i| map.turns[i].number == run.turn_number) {
            Self::list_of(&mut self.scan, run.turn_number).push(Arc::clone(run));
        }
        None
    }

    /// The list of a turn in a per-turn store, made when it is not there yet.
    fn list_of(store: &mut Vec<(i32, Vec<Arc<CornerRun>>)>, turn: i32) -> &mut Vec<Arc<CornerRun>> {
        let at = match store.iter().position(|(number, _)| *number == turn) {
            Some(at) => at,
            None => {
                store.push((turn, Vec::new()));
                store.len() - 1
            }
        };
        &mut store[at].1
    }

    /// Braking corners on their own (as indices into the map's turns): a chicane's parts and linked corners leave
    /// out, unless nothing else is left.
    fn candidates(map: &TrackCornerMap) -> Vec<usize> {
        let braked: Vec<usize> = (0..map.turns.len()).filter(|&i| map.turns[i].braked).collect();
        let single: Vec<usize> = braked
            .iter()
            .copied()
            .filter(|&i| {
                let t = &map.turns[i];
                !t.linked && !t.grouped_with_next && t.group_size <= 1
            })
            .collect();
        if single.is_empty() {
            braked
        } else {
            single
        }
    }

    fn straight_after(map: &TrackCornerMap, turn: usize) -> f32 {
        let next = &map.turns[(turn + 1) % map.turns.len()];
        map.forward(map.turns[turn].end, next.start)
    }

    fn on_score_run(&mut self, run: &Arc<CornerRun>, counted: bool, map: &TrackCornerMap, now_utc: f64, events: &mut Vec<ExperimentEvent>) {
        let candidates: HashSet<i32> = map.turns.iter().filter(|t| t.braked).map(|t| t.number).collect();
        if candidates.is_empty() {
            return;
        }
        if run.lap > self.last_lap
            && self.last_lap != i32::MIN
            && self.lap_turns.get(&self.last_lap).is_some_and(|turns| turns.len() * 2 >= candidates.len())
        {
            self.laps_done += 1;
            let (spread, _, _) = self.spread(map);
            if self.laps_done >= self.def.min_passes_each {
                let outcome = self.finish_score(map, now_utc);
                events.push(ExperimentEvent {
                    value: outcome.score.unwrap_or(f32::NAN),
                    count_a: self.laps_done,
                    ..ExperimentEvent::new(ExperimentEventKind::Done)
                });
                self.outcome = Some(outcome);
                return;
            }
            events.push(ExperimentEvent {
                value: spread,
                count_a: self.laps_done,
                ..ExperimentEvent::new(ExperimentEventKind::LapDone)
            });
        }
        self.last_lap = self.last_lap.max(run.lap);
        if !counted || !run.braked() || !candidates.contains(&run.turn_number) {
            return;
        }
        Self::list_of(&mut self.braked, run.turn_number).push(Arc::clone(run));
        self.lap_turns.entry(run.lap).or_default().insert(run.turn_number);
    }

    /// The median brake point spread over the braking corners that have enough passes (NaN before four), how many
    /// corners that is, and how many of those are under Jack's threshold.
    fn spread(&self, map: &TrackCornerMap) -> (f32, i32, i32) {
        let mut spreads = Vec::new();
        let mut under = 0;
        for (_, passes) in &self.braked {
            let Some(s) = SkillLadder::brake_point_spread(passes, map) else { continue };
            spreads.push(s);
            // the threshold takes the speed at the brake point in m/s (5 m below 140 km/h, about 7 m at 250 km/h)
            let entry = ExperimentStats::median(&passes.iter().map(|p| p.entry_speed).collect::<Vec<f32>>());
            if s < SkillLadder::spread_threshold(entry) {
                under += 1;
            }
        }
        let spread = if spreads.is_empty() { f32::NAN } else { ExperimentStats::median(&spreads) };
        (spread, spreads.len() as i32, under)
    }

    fn finish_score(&self, map: &TrackCornerMap, now_utc: f64) -> ExperimentOutcome {
        let (spread, corners, under) = self.spread(map);
        ExperimentOutcome {
            slug: self.def.slug.clone(),
            passes_a: self.laps_done,
            corners,
            corners_under: under,
            driven_at_utc: now_utc,
            score: (!spread.is_nan()).then_some(spread),
            target_met: (corners > 0).then_some(under * 2 >= corners),
            ..Default::default()
        }
    }

    fn finish(&self, now_utc: f64) -> ExperimentOutcome {
        let mut results = Vec::new();
        for m in &self.def.measures {
            let values = |runs: &[Arc<CornerRun>]| -> Vec<f32> {
                runs.iter().map(|r| ExperimentMeasures::value(m, r)).filter(|v| v.is_finite()).collect()
            };
            let (va, vb) = (values(&self.a), values(&self.b));
            if let Some(e) = ExperimentStats::compare(&va, &vb) {
                results.push(ExperimentMeasureResult {
                    measure: m.clone(),
                    a: ExperimentStats::median(&va),
                    b: ExperimentStats::median(&vb),
                    difference: e.difference,
                    noise: e.noise,
                    clear: e.clear(),
                });
            }
        }
        ExperimentOutcome {
            slug: self.def.slug.clone(),
            turn_number: self.turn.as_ref().map_or(0, |t| t.number),
            start_variant: self.start_variant.clone(),
            passes_a: self.count_a(),
            passes_b: self.count_b(),
            primary: results.iter().find(|r| self.def.measures.first().is_some_and(|first| r.measure == *first)).cloned(),
            measures: results,
            corners: 1,
            driven_at_utc: now_utc,
            ..Default::default()
        }
    }
}

#[cfg(test)]
mod tests {
    //! The runner on made-up passes of a made-up track: the checks of the C# `tools/proef-run --check`, with its own
    //! expectations, and the same runner behind Jack's real corner coach as that tool sets it up.
    use super::*;
    use crate::coaching::coach_messages::{CoachMessage, CoachMode, CornerCoachOutput, CueWord};
    use crate::coaching::coach_replay::testing as practice;
    use crate::coaching::{CornerCoach, CornerCoachEvent};
    use ExperimentEventKind as Kind;

    const NOW: f64 = 1_793_188_800.0; // 28 October 2026 12:00 UTC

    /// A 3 km lap with three braking corners: T1 slow, T2 the hardest braking, T3 before the longest straight.
    fn map() -> TrackCornerMap {
        let turn = |number: i32, segment_start: f32, min_speed_kph: f32| TrackTurn {
            number,
            segment_start,
            start: segment_start + 100.0,
            apex: segment_start + 150.0,
            end: segment_start + 200.0,
            min_speed_kph,
            braked: true,
            ..Default::default()
        };
        TrackCornerMap {
            track_length: 3000.0,
            turns: vec![turn(1, 200.0, 60.0), turn(2, 700.0, 90.0), turn(3, 1100.0, 110.0)],
            ..Default::default()
        }
    }

    fn def(slug: &str, detector: &str, corners: &str, variants: &[&str], measures: &[&str], min: i32) -> ExperimentDefinition {
        ExperimentDefinition {
            slug: slug.to_owned(),
            detector: detector.to_owned(),
            corners: corners.to_owned(),
            variants: variants.iter().map(|v| v.to_string()).collect(),
            measures: measures.iter().map(|m| m.to_string()).collect(),
            min_passes_each: min,
            ..Default::default()
        }
    }

    /// The C# tool's `Pass` with its defaults.
    #[derive(Clone, Copy)]
    struct Pass {
        turn: i32,
        lap: i32,
        release: f32,
        min_kph: f32,
        throttle_at: f32,
        tech: f32,
        entry: f32,
    }

    fn pass(turn: i32, lap: i32) -> Pass {
        Pass { turn, lap, release: 0.0, min_kph: 80.0, throttle_at: 0.0, tech: 5.0, entry: 200.0 }
    }

    impl Pass {
        fn run(self) -> Arc<CornerRun> {
            let at = (self.turn - 1) as f32 * 500.0;
            let run = CornerRun {
                turn_number: self.turn,
                lap: self.lap,
                brake_point: Some(300.0 + at - 100.0),
                peak_brake: 1.0,
                turn_in: Some(300.0 + at),
                brake_release: Some(300.0 + at + self.release),
                apex_point: 350.0 + at,
                throttle_on: Some(350.0 + at + self.throttle_at),
                min_speed: self.min_kph / 3.6,
                entry_speed: self.entry / 3.6,
                corner_time: self.tech,
                exit_time: 0.0,
                ..Default::default()
            };
            run.valid.set(true);
            Arc::new(run)
        }
    }

    fn kinds(events: &[ExperimentEvent]) -> Vec<Kind> {
        events.iter().map(|e| e.kind).collect()
    }

    #[test]
    fn trail_or_straight_on_the_hardest_braking_corner() {
        let map = map();
        let definition = def("trail-or-straight", "brake_style", "one_heavy_braking", &["straight", "trail"], &["tech_time"], 3);
        let mut trail = ExperimentRunner::new(definition, false, Some(NOW));
        assert_eq!((trail.start_variant(), trail.next(), trail.started_utc()), ("straight", Some("straight"), NOW));
        assert!(!trail.is_score() && trail.turn().is_none());
        assert!(trail.on_run(&Pass { entry: 150.0, ..pass(1, 1) }.run(), true, &map, NOW).is_empty());
        trail.on_run(&Pass { entry: 260.0, ..pass(2, 1) }.run(), true, &map, NOW); // the most speed lost on the brakes
        trail.on_run(&Pass { entry: 180.0, ..pass(3, 1) }.run(), true, &map, NOW);
        let chosen = trail.on_run(&pass(1, 2).run(), true, &map, NOW);
        assert_eq!(trail.turn().map(|t| t.number), Some(2), "the hardest braking corner is chosen after a lap");
        assert_eq!(kinds(&chosen), [Kind::CornerChosen]);
        assert_eq!((chosen[0].next.as_deref(), chosen[0].turn.as_ref().map(|t| t.number)), (Some("straight"), Some(2)));
        assert_eq!(trail.next(), Some("straight"), "the first variant is the one drawn (A)");

        let e1 = trail.on_run(&Pass { release: -5.0, tech: 5.2, ..pass(2, 2) }.run(), true, &map, NOW);
        assert_eq!(kinds(&e1), [Kind::Counted]);
        assert_eq!((trail.count_a(), trail.next()), (1, Some("trail")), "a straight pass counts for straight, next is trail");
        assert_eq!((e1[0].variant.as_deref(), e1[0].next.as_deref(), e1[0].count_a, e1[0].count_b, e1[0].value), (Some("straight"), Some("trail"), 1, 0, -5.0));
        let e2 = trail.on_run(&Pass { release: -2.0, tech: 5.2, ..pass(2, 3) }.run(), true, &map, NOW);
        assert_eq!(kinds(&e2), [Kind::CountedOther], "asked trail, drove straight: counted for straight");
        assert_eq!((trail.count_a(), trail.next()), (2, Some("trail")), "trail asked again");
        let e3 = trail.on_run(&Pass { release: 5.0, ..pass(2, 4) }.run(), true, &map, NOW);
        assert_eq!(kinds(&e3), [Kind::Unclear], "released 5 m past the turn-in is neither");
        assert_eq!((trail.next(), e3[0].value, e3[0].count_a), (Some("trail"), 5.0, 2));
        let not_counted = Pass { release: 20.0, tech: 5.0, ..pass(2, 5) }.run();
        not_counted.set_invalid_reason(Some("traffic"));
        let e4 = trail.on_run(&not_counted, false, &map, NOW);
        assert_eq!(kinds(&e4), [Kind::NotCounted], "a pass Jack did not count does not count");
        assert_eq!((trail.count_b(), e4[0].reason.as_deref(), e4[0].value.is_nan()), (0, Some("traffic"), true));
        assert!(trail.on_run(&Pass { release: 20.0, ..pass(1, 5) }.run(), true, &map, NOW).is_empty(), "a pass of another corner does nothing");
        for (i, tech) in [5.0, 4.98, 5.01].into_iter().enumerate() {
            trail.on_run(&Pass { release: 20.0, tech, ..pass(2, 6 + i as i32) }.run(), true, &map, NOW);
        }
        assert_eq!((trail.count_a(), trail.count_b(), trail.next()), (2, 3, Some("straight")), "the trail side is full: the rest is straight");
        let last = trail.on_run(&Pass { release: -5.0, tech: 5.21, ..pass(2, 9) }.run(), true, &map, NOW + 60.0);
        assert!(trail.done() && kinds(&last) == [Kind::Done], "done with three of each");
        assert_eq!((last[0].variant.as_deref(), last[0].next.as_deref(), last[0].count_a, last[0].count_b), (Some("straight"), None, 3, 3));
        assert_eq!(trail.next(), None);

        let o = trail.outcome().unwrap();
        let p = o.primary.as_ref().unwrap();
        assert!(p.clear && p.difference < -0.15, "trail 0.2 s quicker with a spread of 0.01: {} ± {}", p.difference, p.noise);
        assert_eq!(o.better(trail.definition()), Some("trail"));
        assert_eq!((p.measure.as_str(), p.a, p.b), ("tech_time", 5.2, 5.0));
        assert_eq!((o.slug.as_str(), o.turn_number, o.start_variant.as_str(), o.passes_a, o.passes_b), ("trail-or-straight", 2, "straight", 3, 3));
        assert_eq!((o.corners, o.score, o.target_met, o.driven_at_utc, o.measures.len()), (1, None, None, NOW + 60.0, 1));
        assert!(trail.on_run(&Pass { release: 20.0, ..pass(2, 10) }.run(), true, &map, NOW).is_empty(), "after the end nothing more happens");
    }

    #[test]
    fn apex_speed_on_the_slowest_corner_after_two_usual_passes() {
        let map = map();
        let mut apex = ExperimentRunner::new(def("apex-speed", "apex_speed", "one_slow", &["normal", "faster"], &["tech_time"], 2), true, Some(NOW));
        assert_eq!(apex.start_variant(), "faster");
        let c = apex.on_run(&pass(3, 1).run(), true, &map, NOW);
        assert_eq!(apex.turn().map(|t| t.number), Some(1), "the slowest corner is chosen from the map");
        assert!(kinds(&c) == [Kind::CornerChosen] && c[0].next.is_none(), "usual passes first");
        assert!(apex.on_run(&Pass { min_kph: 60.0, ..pass(1, 1) }.run(), true, &map, NOW).is_empty());
        let ref_done = apex.on_run(&Pass { min_kph: 61.0, ..pass(1, 2) }.run(), true, &map, NOW);
        assert_eq!(kinds(&ref_done), [Kind::ReferenceDone]);
        assert!((apex.usual() - 60.5).abs() < 0.01 && apex.next() == Some("faster"), "the usual is known and the drawn variant (B) is asked");
        assert_eq!((ref_done[0].value, ref_done[0].next.as_deref()), (apex.usual(), Some("faster")));
        apex.on_run(&Pass { min_kph: 63.0, ..pass(1, 3) }.run(), true, &map, NOW);
        assert_eq!((apex.count_b(), apex.next()), (1, Some("normal")), "2.5 km/h over the usual counts as faster");
        apex.on_run(&Pass { min_kph: 59.5, ..pass(1, 4) }.run(), true, &map, NOW);
        assert_eq!(apex.count_a(), 1, "1 km/h under the usual counts as the usual");
        let mid = apex.on_run(&Pass { min_kph: 62.2, ..pass(1, 5) }.run(), true, &map, NOW);
        assert_eq!(kinds(&mid), [Kind::Unclear], "1.7 km/h over is neither");
        assert!((mid[0].value - 1.7).abs() < 0.01);
    }

    #[test]
    fn throttle_timing_before_the_longest_straight() {
        let map = map();
        let definition = def("throttle-timing", "throttle_timing", "one_onto_straight", &["late", "early"], &["exit_speed", "tech_time"], 2);
        let mut thr = ExperimentRunner::new(definition, false, Some(NOW));
        thr.on_run(&pass(1, 1).run(), true, &map, NOW);
        assert_eq!(thr.turn().map(|t| t.number), Some(3), "the corner before the longest straight is chosen");
        thr.on_run(&Pass { throttle_at: 10.0, ..pass(3, 1) }.run(), true, &map, NOW);
        thr.on_run(&Pass { throttle_at: 12.0, ..pass(3, 2) }.run(), true, &map, NOW);
        assert_eq!(thr.usual(), 11.0);
        thr.on_run(&Pass { throttle_at: 20.0, ..pass(3, 3) }.run(), true, &map, NOW);
        assert_eq!((thr.count_a(), thr.next()), (1, Some("early")), "9 m later than usual counts as late");
        thr.on_run(&Pass { throttle_at: 3.0, ..pass(3, 4) }.run(), true, &map, NOW);
        assert_eq!(thr.count_b(), 1, "8 m earlier than usual counts as early");

        // No throttle point in the usual passes: they are driven again
        let definition = def("throttle-timing", "throttle_timing", "one_onto_straight", &["late", "early"], &["exit_speed"], 2);
        let mut none = ExperimentRunner::new(definition, false, Some(NOW));
        none.on_run(&pass(1, 1).run(), true, &map, NOW);
        let coasting = |lap: i32| {
            let mut run = CornerRun::clone(&pass(3, lap).run());
            run.throttle_on = None;
            Arc::new(run)
        };
        assert!(none.on_run(&coasting(1), true, &map, NOW).is_empty());
        assert!(none.on_run(&coasting(2), true, &map, NOW).is_empty());
        assert!(none.usual().is_nan() && none.next().is_none());
        none.on_run(&Pass { throttle_at: 10.0, ..pass(3, 3) }.run(), true, &map, NOW);
        let again = none.on_run(&Pass { throttle_at: 12.0, ..pass(3, 4) }.run(), true, &map, NOW);
        assert_eq!((kinds(&again), none.usual()), (vec![Kind::ReferenceDone], 11.0));
    }

    #[test]
    fn the_same_brake_point_over_every_braking_corner() {
        let map = map();
        let definition = def("same-brake-point", "brake_point_spread", "braked", &[], &["brake_point_spread"], 5);
        let mut score = ExperimentRunner::new(definition, false, Some(NOW));
        assert!(score.is_score() && score.start_variant().is_empty() && score.next().is_none());
        let spread_for = [0.0f32, 2.0, -1.0, 1.0, -2.0, 0.0];
        let mut laps = Vec::new();
        for lap in 1..=6 {
            for turn in 1..=3 {
                // brake points within a couple of metres in T1 and T2, all over the place in T3
                let mut run = CornerRun::clone(&pass(turn, lap).run());
                let shift = spread_for[lap as usize - 1];
                run.brake_point = run.brake_point.map(|p| p + if turn == 3 { shift * 12.0 } else { shift });
                run.brake_release = None;
                run.turn_in = None;
                run.throttle_on = None;
                run.corner_time = 5.0;
                laps.extend(score.on_run(&Arc::new(run), true, &map, NOW));
            }
        }
        // A lap is in when the next one starts: the fifth with the first pass of the sixth lap.
        assert_eq!(kinds(&laps), [Kind::LapDone, Kind::LapDone, Kind::LapDone, Kind::LapDone, Kind::Done]);
        assert_eq!(laps.iter().map(|e| e.count_a).collect::<Vec<_>>(), [1, 2, 3, 4, 5]);
        assert!(laps[..3].iter().all(|e| e.value.is_nan()), "no spread before four passes of a corner");
        assert!(laps[3].value.is_finite());
        assert!(score.on_run(&pass(1, 7).run(), true, &map, NOW + 5.0).is_empty());
        assert!(score.done() && score.laps_done() == 5, "the score proef is done after its laps: {}", score.laps_done());
        let o = score.outcome().unwrap();
        assert_eq!((o.target_met, o.corners_under, o.corners), (Some(true), 2, 3), "two of three corners under the mark: {:?}", o.score);
        assert!((o.score.unwrap() - 1.4826).abs() < 1e-3, "the middle corner's spread: 1 m either way");
        assert_eq!(laps[4].value, o.score.unwrap());
        assert_eq!((o.passes_a, o.passes_b, o.primary.as_ref(), o.driven_at_utc), (5, 0, None, NOW));
        assert_eq!(o.better(score.definition()), None);
    }

    #[test]
    fn a_provisional_map_is_waited_for() {
        let mut wait = ExperimentRunner::new(def("trail-or-straight", "brake_style", "one_slow", &["straight", "trail"], &["tech_time"], 3), false, Some(NOW));
        let provisional = TrackCornerMap { provisional: true, ..map() };
        assert!(wait.on_run(&pass(1, 1).run(), true, &provisional, NOW).is_empty() && wait.turn().is_none());
        // Without a start time the proef begins now
        let fresh = ExperimentRunner::new(ExperimentDefinition::default(), false, None);
        assert!(fresh.started_utc() > 1.7e9);
    }

    #[test]
    fn chicanes_and_linked_corners_are_left_out_unless_nothing_else_is_left() {
        let mut map = map();
        // The slowest corner is part of a chicane: the next slowest on its own is taken.
        map.turns[0].group_size = 2;
        map.turns[0].grouped_with_next = true;
        map.turns[2].linked = true;
        let definition = || def("x", "brake_style", "one_slow", &["straight", "trail"], &["tech_time"], 3);
        let mut runner = ExperimentRunner::new(definition(), false, Some(NOW));
        runner.on_run(&pass(3, 1).run(), true, &map, NOW);
        assert_eq!(runner.turn().map(|t| t.number), Some(2));
        // Only parts of chicanes and linked corners: the slowest of them all.
        map.turns[1].linked = true;
        let mut runner = ExperimentRunner::new(definition(), false, Some(NOW));
        runner.on_run(&pass(3, 1).run(), true, &map, NOW);
        assert_eq!(runner.turn().map(|t| t.number), Some(1));
        // No braking corner at all: no proef yet
        for turn in &mut map.turns {
            turn.braked = false;
        }
        let mut runner = ExperimentRunner::new(definition(), false, Some(NOW));
        assert!(runner.on_run(&pass(3, 1).run(), true, &map, NOW).is_empty() && runner.turn().is_none());
    }

    /// Jack says nothing here: only the proef matters (the C# tool's `QuietOutput`).
    struct QuietOutput;

    impl CornerCoachOutput for QuietOutput {
        fn estimate(&mut self, _message: &CoachMessage) -> f32 {
            2.0
        }
        fn prepare(&mut self, _message: &CoachMessage) {}
        fn say(&mut self, _message: &CoachMessage) {}
        fn cue(&mut self, _word: CueWord) {}
        fn cue_window(&mut self, _active: bool) {}
        fn map_ready(&mut self, _map: &TrackCornerMap) {}
        fn log(&mut self, _text: &str) {}
    }

    // As `tools/proef-run` plays a session: Jack's real corner coach measures the passes, the runner follows them
    // through his `RunMeasured` events. The laps are the made-up practice of the corner coach's tests (three braking
    // corners, the medium one taken carefully on every other lap), so both variants of the apex-speed proef come by.
    #[test]
    fn the_runner_follows_the_passes_jack_measures() {
        let definition = def("apex-speed", "apex_speed", "one_slow", &["normal", "faster"], &["tech_time", "min_speed"], 3);
        let mut runner = ExperimentRunner::new(definition, false, Some(NOW));
        let mut coach = CornerCoach::new(QuietOutput);
        coach.start_session(3000.0, Some(practice::map()), CoachMode::Technique, None);
        let (mut clock, mut seen, mut events) = (0.0f32, 0, Vec::new());
        for lap in 0..12 {
            for s in practice::lap(16.9, 17.3, 19.5, 1.0, lap % 2 == 1) {
                clock += 1.0 / s.speed.max(1.0);
                coach.update(&s, false, Some(clock));
                for event in coach.take_events() {
                    let CornerCoachEvent::RunMeasured { run, counted } = event else { continue };
                    seen += 1;
                    let map = coach.map().expect("a pass was measured on a map").clone();
                    events.extend(runner.on_run(&run, counted, &map, NOW + f64::from(clock)));
                }
            }
        }
        assert!(seen >= 30, "every pass of three corners over twelve laps: {seen}");
        assert_eq!(events[0].kind, Kind::CornerChosen);
        // The made-up map has no speeds, so the first braking corner is the "slowest".
        assert_eq!(runner.turn().map(|t| t.number), Some(1));
        assert_eq!(events[1].kind, Kind::ReferenceDone, "{:?}", kinds(&events));
        assert!((runner.usual() - 72.0).abs() < 3.0, "the slow corner is taken at 20 m/s: {}", runner.usual());
        // The driver does the same every lap in that corner: every pass is the usual one, never the faster one.
        assert!(events[2..].iter().all(|e| matches!(e.kind, Kind::Counted | Kind::CountedOther)), "{:?}", kinds(&events));
        assert!(runner.count_a() >= 8 && runner.count_b() == 0 && !runner.done());
        assert_eq!(runner.next(), Some("faster"), "the side with fewer passes is asked");
    }
}
