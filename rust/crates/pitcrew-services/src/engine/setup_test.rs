//! Start a test when Carlo gives advice; follow the actual car setting and its clean corner passes.
use super::{core::safe_format, CoachingEngine};
use crate::phrases::{
    dotnet::{self, FmtArg},
    L,
};
use pitcrew_core::{
    coaching::CornerRun,
    dotnet::number::custom_f32,
    models::TelemetryData,
    setup::{
        setup_catalog,
        setup_test::{CleanPass, SetupTest, TestState, Verdict},
        SetupChange, SetupParam,
    },
};
use std::sync::Arc;

#[derive(Default)]
pub(super) struct Trial {
    stint: Option<i32>,
    last_advice: u64,
    baseline: Vec<Arc<CornerRun>>,
    test: Option<SetupTest>,
    pending: Option<(&'static str, Vec<String>, f64)>,
}

fn localized_number(n: f32, format: &str) -> String {
    dotnet::format(L::culture(), format, &[n.into()]).unwrap_or_else(|_| n.to_string())
}

impl CoachingEngine {
    pub fn setup_test(&self) -> Option<&SetupTest> {
        self.setup_trial.test.as_ref()
    }

    pub(super) fn setup_test_pass(&mut self, run: &Arc<CornerRun>) {
        let Some(stint) = self.engineer.as_ref().map(|e| e.stint_number()) else {
            return;
        };
        // The coach can still disqualify an earlier pass. Keep its shared validity
        // until the instant Carlo gives the advice, just as the C# keeps the run.
        self.setup_trial.baseline.push(Arc::clone(run));
        if let (Some(test), Some(pass)) = (&mut self.setup_trial.test, CleanPass::from_run(run)) {
            test.add_run(stint, pass);
        }
    }

    fn setup_value(&self, change: &SetupChange, t: &TelemetryData) -> Option<String> {
        match change.param {
            SetupParam::BrakeBias if t.brake_bias > 0.0 => Some(custom_f32(
                if t.brake_bias <= 1.0 {
                    t.brake_bias * 100.0
                } else {
                    t.brake_bias
                },
                1,
                1,
                1,
            )),
            SetupParam::TractionControl if t.traction_control_setting > 0 => {
                Some(t.traction_control_setting.to_string())
            }
            SetupParam::Abs if t.anti_lock_setting > 0 => Some(t.anti_lock_setting.to_string()),
            _ => self
                .engineer
                .as_ref()?
                .car()?
                .current_value(change.param, change.axle)
                .map(str::to_owned),
        }
    }

    fn setup_test_verdict(&mut self, test: &SetupTest) {
        self.awareness_log(format!(
            "Carlo setup test: {:?}, {} corners, {:+.3} s a lap (noise {:.3}), {}/{} passes",
            test.verdict,
            test.corners.len(),
            test.lap_difference,
            test.lap_noise,
            test.passes_before,
            test.passes_after
        ));
        let trigger = match test.verdict {
            Verdict::Better => "ce_test_better",
            Verdict::Worse => "ce_test_worse",
            Verdict::Unclear => "ce_test_unclear",
            Verdict::TooFew => "ce_test_too_few",
            Verdict::None => return,
        };
        let args = if matches!(test.verdict, Verdict::Better | Verdict::Worse) {
            vec![localized_number(test.lap_difference.abs(), "{0:0.0#}")]
        } else {
            Vec::new()
        };
        self.setup_trial.pending = Some((trigger, args, self.wall_now() + 60.0));
    }

    fn setup_test_stint(&mut self, stint: i32, t: &TelemetryData) {
        let Some(mut test) = self.setup_trial.test.take() else {
            return;
        };
        if test.state != TestState::Done {
            if setup_catalog::is_lmu(&self.game_name) && !t.car_name.trim().is_empty() {
                let profile = self.car_profile(&self.game_name, t);
                if let Some(engineer) = &mut self.engineer {
                    engineer.set_car(profile);
                }
            }
            let previous = test.state;
            let value = self.setup_value(&test.change, t);
            match test.new_stint(stint, value.as_deref()) {
                TestState::Done => self.setup_test_verdict(&test),
                TestState::NotInCar => {
                    let before = test.value_before.clone().unwrap_or_default();
                    self.awareness_log(format!(
                        "Carlo setup test: {:?} still {before} at the start of stint {stint}",
                        test.change.param
                    ));
                    if previous != TestState::NotInCar {
                        self.setup_trial.pending =
                            Some(("ce_test_not_in", vec![before], self.wall_now() + 60.0));
                    }
                }
                TestState::Measuring => {
                    let before = test.value_before.as_deref().unwrap_or("?");
                    let after = test.value_after.as_deref().unwrap_or("?");
                    self.awareness_log(format!(
                        "Carlo setup test: measuring, {:?} {before} -> {after}",
                        test.change.param
                    ));
                    let (trigger, args) = if test.seen_changed() == Some(true) {
                        ("ce_test_seen", vec![before.into(), after.into()])
                    } else {
                        ("ce_test_start", vec![])
                    };
                    self.setup_trial.pending = Some((trigger, args, self.wall_now() + 60.0));
                }
                TestState::Waiting => {}
            }
        }
        self.setup_trial.test = Some(test);
    }

    pub(super) fn update_setup_test(&mut self, frame: &TelemetryData) {
        let Some(engineer) = self.engineer.as_ref() else {
            return;
        };
        let stint = engineer.stint_number();
        let revision = engineer.advice_revision();
        if self.setup_trial.stint != Some(stint) {
            let previous = self.setup_trial.stint.replace(stint);
            self.setup_trial.baseline.clear();
            if previous.is_some() {
                self.setup_test_stint(stint, frame);
            }
        }
        if self.setup_trial.last_advice != revision {
            self.setup_trial.last_advice = revision;
            let busy = self.setup_trial.test.as_ref().is_some_and(|test| {
                test.state == TestState::Measuring
                    || (matches!(test.state, TestState::Waiting | TestState::NotInCar)
                        && test.advice_stint == stint)
            });
            if !busy {
                if let Some(change) = self
                    .engineer
                    .as_ref()
                    .and_then(|e| e.last_advised())
                    .cloned()
                {
                    let value = self.setup_value(&change, frame);
                    let earlier: Vec<_> = self
                        .setup_trial
                        .baseline
                        .iter()
                        .filter_map(|run| CleanPass::from_run(run))
                        .collect();
                    let test = SetupTest::new(change, value.as_deref(), stint, &earlier);
                    self.awareness_log(format!(
                        "Carlo setup test: {:?} {:?} {:?}, now {}, {} passes before",
                        test.change.param,
                        test.change.axle,
                        test.change.direction,
                        value.as_deref().unwrap_or("not seen"),
                        test.passes_before
                    ));
                    self.setup_trial.test = Some(test);
                }
            }
        }
        if self
            .setup_trial
            .test
            .as_ref()
            .is_some_and(SetupTest::ready_to_judge)
        {
            let mut test = self.setup_trial.test.take().unwrap();
            test.judge();
            self.setup_test_verdict(&test);
            self.setup_trial.test = Some(test);
        }
        let Some((trigger, _, deadline)) = self.setup_trial.pending.as_ref() else {
            return;
        };
        if self.wall_now() > *deadline {
            self.setup_trial.pending = None;
            return;
        }
        if !self.carlo_enabled() || !self.can_speak(trigger) {
            return;
        }
        let (trigger, args, _) = self.setup_trial.pending.take().unwrap();
        let template = self.response("Carlo", trigger);
        if template.is_empty() {
            self.awareness_log(format!("Carlo {trigger}: no line"));
            return;
        }
        let values: Vec<FmtArg> = args.into_iter().map(Into::into).collect();
        if let Some(line) = safe_format(&template, &values).filter(|s| !s.contains('{')) {
            self.core().speak(&line, "Carlo", trigger, true);
        }
    }

    /// Localized text for the engineer's panel, followed by its per-corner evidence.
    pub fn setup_test_card(&self) -> Option<(String, String)> {
        let t = self.setup_test()?;
        let description = self.carlo_phrases().map_or_else(
            || format!("{:?}", t.change.param),
            |phrases| phrases.describe(&t.change),
        );
        let mut lines = vec![L::get_args("ui.setup_test.change", &[description.into()])];
        let before = t.value_before.as_deref().unwrap_or_default();
        let after = t.value_after.as_deref().unwrap_or_default();
        if t.state == TestState::NotInCar {
            lines.push(L::get_args("ui.setup_test.not_in", &[before.into()]));
        } else if t.state != TestState::Waiting {
            lines.push(if t.seen_changed() == Some(true) {
                L::get_args("ui.setup_test.seen", &[before.into(), after.into()])
            } else {
                L::get("ui.setup_test.unseen")
            });
        }
        let mut corners = Vec::new();
        match t.state {
            TestState::Waiting | TestState::NotInCar => lines.push(L::get_args(
                "ui.setup_test.waiting",
                &[t.passes_before.into()],
            )),
            TestState::Measuring => lines.push(L::get_args(
                "ui.setup_test.measuring",
                &[
                    t.laps_after().into(),
                    SetupTest::LAPS_TO_JUDGE.into(),
                    t.passes_after.into(),
                ],
            )),
            TestState::Done => {
                lines.push(L::get(match t.verdict {
                    Verdict::Better => "ui.setup_test.better",
                    Verdict::Worse => "ui.setup_test.worse",
                    Verdict::Unclear => "ui.setup_test.unclear",
                    _ => "ui.setup_test.too_few",
                }));
                lines.push(L::get_args(
                    "ui.setup_test.compared",
                    &[
                        t.corners.len().into(),
                        t.passes_before.into(),
                        t.passes_after.into(),
                    ],
                ));
                if t.lap_difference.is_finite() {
                    lines.push(L::get_args(
                        "ui.setup_test.difference",
                        &[
                            localized_number(t.lap_difference, "{0:+0.00;-0.00}").into(),
                            localized_number(t.lap_noise, "{0:0.00}").into(),
                        ],
                    ));
                }
                for c in &t.corners {
                    corners.push(L::get_args(
                        "ui.setup_test.corner",
                        &[
                            c.turn.into(),
                            localized_number(c.before, "{0:0.00}").into(),
                            localized_number(c.after, "{0:0.00}").into(),
                            c.passes_before.into(),
                            c.passes_after.into(),
                        ],
                    ));
                }
            }
        }
        Some((lines.join("\n"), corners.join("\n")))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{engine::TextOnlySpeech, phrases::ResponseManager};
    use pitcrew_core::{
        championship::DotNetRandom,
        models::{GameState, PitMode, SessionState},
    };
    use std::sync::{
        atomic::{AtomicU32, Ordering},
        Arc,
    };

    #[test]
    fn practice_advice_starts_a_test_and_the_next_stint_is_judged() {
        let clock = Arc::new(AtomicU32::new(0));
        let ticks = clock.clone();
        let responses = Arc::new(ResponseManager::new(DotNetRandom::new(7)));
        let mut engine = CoachingEngine::with(
            responses,
            Arc::new(TextOnlySpeech),
            Arc::new(move || f64::from(ticks.load(Ordering::Relaxed)) * 0.25),
            Some(7),
        );
        let mut frame = TelemetryData {
            game_state: GameState::IngamePlaying,
            session_state: SessionState::Practice,
            car_name: "Parity GT3".into(),
            car_class: "GT3".into(),
            track_name: "Parity circuit".into(),
            track_length: 3000.0,
            fuel_capacity: 90.0,
            brake_bias: 0.56,
            num_gears: 6,
            max_rpm: 8000.0,
            tyre_temp: [85.0; 4],
            brake_temp: [230.0; 4],
            track_temp: 28.0,
            ..Default::default()
        };
        engine.on_session_start(&frame, "Automobilista 2");
        // Four minutes of the car on track, with three completed laps and brakes that stay too cold.
        for tick in 0..=970u32 {
            clock.store(tick, Ordering::Relaxed);
            frame.laps_completed = (tick / 320) as i32;
            frame.lap_distance = (tick % 320) as f32 * 9.375;
            frame.last_lap_time = if tick >= 320 { 80.0 } else { 0.0 };
            frame.fuel_level = (50.0 - tick as f32 * 0.0078125) / 90.0;
            let braking = tick % 320 >= 120 && tick % 320 < 150;
            frame.brake = if braking { 0.9 } else { 0.0 };
            frame.speed = if braking { 45.0 } else { 60.0 };
            frame.throttle = if braking { 0.0 } else { 0.75 };
            frame.gear = 5;
            frame.rpm = 6500.0;
            engine.update_race_engineer(&frame);
            if tick % 320 == 310 {
                for turn in 1..=4 {
                    let r = CornerRun {
                        turn_number: turn,
                        lap: frame.laps_completed,
                        corner_time: 5.0 + turn as f32,
                        ..Default::default()
                    };
                    r.valid.set(true);
                    engine.setup_test_pass(&Arc::new(r));
                }
            }
        }
        let test = engine
            .setup_test()
            .expect("Carlo should have advised a change");
        assert_eq!(test.state, TestState::Waiting);
        assert_eq!(test.passes_before, 12);
        assert!(engine.setup_test_card().is_some());
        // Go through the same engine's pit exit. The anonymous car has no readable
        // value for the change; the new stint is measured anyway.
        for (i, pit) in [
            PitMode::DrivingIntoPits,
            PitMode::InPit,
            PitMode::InPit,
            PitMode::DrivingOutOfPits,
            PitMode::None,
        ]
        .into_iter()
        .enumerate()
        {
            clock.store(975 + i as u32 * 4, Ordering::Relaxed);
            frame.pit_mode = pit;
            frame.speed = if pit == PitMode::InPit { 0.0 } else { 15.0 };
            frame.brake_bias = 0.55;
            engine.update_race_engineer(&frame);
        }
        clock.store(1020, Ordering::Relaxed);
        engine.update_race_engineer(&frame);
        assert_eq!(engine.setup_test().unwrap().state, TestState::Measuring);
        for lap in 4..10 {
            for turn in 1..=4 {
                let r = CornerRun {
                    turn_number: turn,
                    lap,
                    corner_time: 4.7 + turn as f32,
                    ..Default::default()
                };
                r.valid.set(true);
                engine.setup_test_pass(&Arc::new(r));
            }
        }
        engine.update_race_engineer(&frame);
        let test = engine.setup_test().unwrap();
        assert_eq!(test.verdict, Verdict::Better);
        assert_eq!(test.passes_after, 24);
        assert_eq!(engine.setup_test_card().unwrap().1.lines().count(), 4);
    }
}
