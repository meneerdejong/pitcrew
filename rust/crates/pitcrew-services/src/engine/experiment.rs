//! Port of `CoachingEngine.Experiment.cs`: the proef of the week. When the driver joined this week's proef, Jack runs
//! it in a practice, qualifying or time trial. He picks the corner, says which variant comes next, says after each
//! pass what it was, and at the end what came out of it. Meanwhile his own corner work waits (like for calm laps).
//! The measuring is `ExperimentRunner`; the app saves and sends the outcome (`EngineEvent::ExperimentDone`).

use std::sync::Arc;

use pitcrew_core::coaching::{CoachMode, CornerRun};
use pitcrew_core::experiments::{
    ExperimentDefinition, ExperimentEvent, ExperimentEventKind, ExperimentMeasures, ExperimentRunner, ExperimentWeek,
};
use pitcrew_core::models::TelemetryData;

use crate::phrases::corner_coach_phrases::custom_f32;
use crate::phrases::dotnet::FmtArg;
use crate::phrases::{CornerCoachPhrases, L};

use super::coaching_engine::Deferred;
use super::core::{fixed32, round_to, safe_format, EngineEvent, MIN_MESSAGE_INTERVAL};
use super::corner_coach::corner_mode_for;
use super::CoachingEngine;

/// A line of the proef has to wait at most this long for the air to be clear; after that it is dropped.
const EXPERIMENT_LINE_WAIT_SECONDS: i32 = 20;

fn metres(m: f32) -> String {
    L::count("speech.meters", round_to(f64::from(m), 1), &[custom_f32(m, "0.#").into()])
}

/// The usual way through, as Jack says it: the speed at the slowest point, or where the throttle comes on.
fn usual_text(definition: &ExperimentDefinition, value: f32) -> String {
    if definition.detector == "apex_speed" {
        L::count("speech.kph", f64::from(value).round_ties_even(), &[custom_f32(value, "0").into()])
    } else if value >= 0.0 {
        L::get_args("speech.after_apex", &[metres(value).into()])
    } else {
        L::get_args("speech.before_apex", &[metres(-value).into()])
    }
}

/// A difference in the unit of its measure: seconds, km/h or (for grip) a percentage is not said, only the size.
fn difference_text(measure: &str, size: f32) -> String {
    match ExperimentMeasures::unit(measure) {
        "s" => L::count("speech.seconds", round_to(f64::from(size), 2), &[custom_f32(size, "0.00").into()]),
        "km/h" => L::count("speech.kph", round_to(f64::from(size), 1), &[custom_f32(size, "0.#").into()]),
        _ => custom_f32(size, "0.0"),
    }
}

impl CoachingEngine {
    /// The proef running now, or `None`.
    pub fn experiment(&self) -> Option<&ExperimentRunner> {
        self.experiment.as_ref()
    }

    /// The game of the session, for the outcome.
    pub fn game_name(&self) -> &str {
        &self.game_name
    }

    pub fn track_name_now(&self) -> &str {
        &self.track_name
    }

    pub fn car_name_now(&self) -> &str {
        &self.car_name
    }

    /// This week's proef and whether the driver joined it; `start_with_b` is the variant the app drew for this driver
    /// this week. Takes effect at the next session start.
    pub fn set_experiment(&mut self, week: Option<ExperimentWeek>, joined: bool, start_with_b: bool) {
        self.experiment_week = week;
        self.experiment_joined = joined;
        self.experiment_start_with_b = start_with_b;
        if !joined {
            self.experiment = None;
        }
    }

    /// While a proef runs, Jack's own corner work waits.
    pub(super) fn experiment_holds(&self) -> bool {
        self.experiment.as_ref().is_some_and(|e| !e.done())
    }

    /// From `on_session_start`, after the corner coach started: a new proef when this session can run one.
    pub(super) fn start_experiment(&mut self, t: &TelemetryData) {
        self.experiment = None;
        let Some(week) = self.experiment_week.as_ref().filter(|w| self.experiment_joined && w.experiment.can_run()) else {
            return;
        };
        if self.drift_mode || self.rally_mode || self.destruction_mode || corner_mode_for(t.session_state) != CoachMode::Technique {
            return;
        }
        let now = self.wall_now();
        if !week.is_on(now) {
            return;
        }
        let runner = ExperimentRunner::new(week.experiment.clone(), self.experiment_start_with_b, Some(now));
        self.sync_log(format!("Experiment: {} started, first {}", week.experiment.slug, runner.start_variant()));
        self.experiment = Some(runner);
    }

    /// Jack's opening line when a proef runs: instead of his usual session intro.
    pub(super) fn say_experiment_intro(&mut self) -> bool {
        let (Some(runner), Some(week)) = (self.experiment.as_ref(), self.experiment_week.as_ref()) else {
            return false;
        };
        let trigger = if runner.is_score() { "exp_intro_score" } else { "exp_intro" };
        let title = week.text("title").to_string();
        self.say_experiment(trigger, &[title.into()]);
        true
    }

    /// Every pass Jack measured live (the corner coach's `RunMeasured`).
    pub(super) fn on_experiment_run(&mut self, run: &Arc<CornerRun>, counted: bool) {
        let Some(map) = self.corner_coach.as_ref().and_then(|c| c.map()).cloned() else {
            return;
        };
        let now = self.wall_now();
        let Some(week) = self.experiment_week.clone() else {
            return;
        };
        let Some(runner) = self.experiment.as_mut().filter(|r| !r.done()) else {
            return;
        };
        let events = runner.on_run(run, counted, &map, now);
        for e in events {
            self.sync_log(format!(
                "Experiment: {:?} T{} lap {} {} -> {} ({}/{}) {}",
                e.kind,
                run.turn_number,
                run.lap,
                e.variant.as_deref().unwrap_or(""),
                e.next.as_deref().unwrap_or(""),
                e.count_a,
                e.count_b,
                fixed32(e.value, "F2")
            ));
            self.say_experiment_event(&e, &week);
            let done = (e.kind == ExperimentEventKind::Done)
                .then(|| self.experiment.as_ref().and_then(|r| r.outcome().cloned()))
                .flatten();
            let mut core = self.core();
            core.emit(EngineEvent::Experiment(e));
            if let Some(outcome) = done {
                core.emit(EngineEvent::ExperimentDone(outcome));
            }
        }
    }

    fn say_experiment_event(&mut self, e: &ExperimentEvent, week: &ExperimentWeek) {
        let label = |variant: &Option<String>| variant.as_ref().map(|v| week.label(v)).unwrap_or_default();
        let corner = e.turn.as_ref().map(CornerCoachPhrases::short_name).unwrap_or_default();
        let Some(runner) = self.experiment.as_ref() else {
            return;
        };
        let (trigger, values): (&str, Vec<FmtArg>) = match e.kind {
            ExperimentEventKind::CornerChosen if e.next.is_none() => ("exp_corner_reference", vec![corner.into()]),
            ExperimentEventKind::CornerChosen => ("exp_corner", vec![corner.into(), label(&e.next).into()]),
            ExperimentEventKind::ReferenceDone => {
                ("exp_reference_done", vec![usual_text(runner.definition(), e.value).into(), label(&e.next).into()])
            }
            ExperimentEventKind::Counted => ("exp_counted", vec![label(&e.variant).into(), label(&e.next).into()]),
            ExperimentEventKind::CountedOther => ("exp_counted_other", vec![label(&e.variant).into(), label(&e.next).into()]),
            ExperimentEventKind::Unclear => ("exp_unclear", vec![label(&e.next).into()]),
            ExperimentEventKind::NotCounted if e.reason.as_deref() != Some("pit") => ("exp_not_counted", vec![label(&e.next).into()]),
            ExperimentEventKind::LapDone if !e.value.is_nan() => ("exp_lap_spread", vec![metres(e.value).into()]),
            ExperimentEventKind::Done => {
                let Some(o) = runner.outcome() else {
                    return;
                };
                if runner.is_score() {
                    let trigger = if o.target_met == Some(true) { "exp_done_score_met" } else { "exp_done_score_missed" };
                    (trigger, vec![metres(o.score.unwrap_or(0.0)).into()])
                } else {
                    match (o.better(runner.definition()), o.primary.as_ref()) {
                        (Some(better), Some(p)) => (
                            "exp_done_clear",
                            vec![week.label(better).into(), difference_text(&p.measure, p.difference.abs()).into()],
                        ),
                        _ => ("exp_done_unclear", vec![]),
                    }
                }
            }
            _ => return,
        };
        self.say_experiment(trigger, &values);
    }

    /// A line of the proef. It waits for the air to be clear (no count-down, no spotter, the usual gap between
    /// lines), but not for the cooldown of its own kind: after every pass there is a line, and that is the point.
    fn say_experiment(&mut self, trigger: &str, values: &[FmtArg]) {
        let template = self.response("Jack", trigger);
        if template.is_empty() {
            return;
        }
        let Some(text) = safe_format(&template, values).filter(|text| !text.is_empty()) else {
            return;
        };
        self.defer(0.0, Deferred::ExperimentLine { text, trigger: trigger.to_string(), waited: 0 });
    }

    /// One look of the waiting line (the C# task's loop, a second apart).
    pub(super) fn experiment_line_due(&mut self, text: String, trigger: String, waited: i32) {
        self.sync();
        let clear = {
            let mut core = self.core();
            !core.cue_window_holds() && !core.spotter_holding() && core.speech_now() - core.last_coach_message >= MIN_MESSAGE_INTERVAL / 2.0
        };
        if clear {
            self.core().speak(&text, "Jack", &trigger, true);
        } else if waited < EXPERIMENT_LINE_WAIT_SECONDS {
            self.defer(1.0, Deferred::ExperimentLine { text, trigger, waited: waited + 1 });
        }
    }
}
