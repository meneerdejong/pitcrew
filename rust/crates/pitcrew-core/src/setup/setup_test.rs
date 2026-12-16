//! Carlo's test of a setup change. A corner contributes only when both stints
//! have enough clean passes; fuel, tyres and track evolution set the noise floor.
use super::SetupChange;
use crate::{coaching::CornerRun, experiments::ExperimentStats};
use std::collections::{BTreeMap, HashSet};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TestState {
    Waiting,
    NotInCar,
    Measuring,
    Done,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Verdict {
    None,
    Better,
    Worse,
    Unclear,
    TooFew,
}

#[derive(Debug, Clone, Copy)]
pub struct ComparedCorner {
    pub turn: i32,
    pub before: f32,
    pub after: f32,
    pub passes_before: usize,
    pub passes_after: usize,
    pub noise: f32,
}

#[derive(Clone, Copy, Debug)]
pub struct CleanPass {
    turn: i32,
    lap: i32,
    seconds: f32,
}

impl CleanPass {
    pub fn from_run(run: &CornerRun) -> Option<Self> {
        let seconds = run.tech_time();
        (run.valid.get() && run.turn_number > 0 && seconds.is_finite() && seconds > 0.0).then_some(
            Self {
                turn: run.turn_number,
                lap: run.lap,
                seconds,
            },
        )
    }
}

#[derive(Debug)]
pub struct SetupTest {
    pub change: SetupChange,
    pub value_before: Option<String>,
    pub value_after: Option<String>,
    pub state: TestState,
    pub verdict: Verdict,
    pub advice_stint: i32,
    pub after_stint: i32,
    before: BTreeMap<i32, Vec<f32>>,
    after: BTreeMap<i32, Vec<f32>>,
    laps: HashSet<i32>,
    pub passes_before: usize,
    pub passes_after: usize,
    pub corners: Vec<ComparedCorner>,
    pub lap_difference: f32,
    pub lap_noise: f32,
}

fn clean(value: Option<&str>) -> Option<String> {
    value
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_owned)
}

impl SetupTest {
    pub const LAPS_TO_JUDGE: usize = 6;
    pub fn new(
        change: SetupChange,
        value: Option<&str>,
        stint: i32,
        earlier: &[CleanPass],
    ) -> Self {
        let mut test = Self {
            change,
            value_before: clean(value),
            value_after: None,
            state: TestState::Waiting,
            verdict: Verdict::None,
            advice_stint: stint,
            after_stint: -1,
            before: BTreeMap::new(),
            after: BTreeMap::new(),
            laps: HashSet::new(),
            passes_before: 0,
            passes_after: 0,
            corners: Vec::new(),
            lap_difference: f32::NAN,
            lap_noise: f32::NAN,
        };
        for &pass in earlier {
            test.add_run(stint, pass);
        }
        test
    }

    pub fn add_run(&mut self, stint: i32, pass: CleanPass) {
        match self.state {
            TestState::Waiting | TestState::NotInCar => {
                self.before.entry(pass.turn).or_default().push(pass.seconds);
                self.passes_before += 1;
            }
            TestState::Measuring if stint == self.after_stint => {
                self.after.entry(pass.turn).or_default().push(pass.seconds);
                self.passes_after += 1;
                self.laps.insert(pass.lap);
            }
            _ => {}
        }
    }

    pub fn new_stint(&mut self, stint: i32, value: Option<&str>) -> TestState {
        if stint <= self.advice_stint || self.state == TestState::Done {
            return self.state;
        }
        if self.state == TestState::Measuring {
            self.judge();
        } else {
            let value = clean(value);
            if self
                .value_before
                .as_ref()
                .zip(value.as_ref())
                .is_some_and(|(a, b)| a.eq_ignore_ascii_case(b))
            {
                self.state = TestState::NotInCar;
            } else {
                self.value_after = value;
                self.after_stint = stint;
                self.state = TestState::Measuring;
            }
        }
        self.state
    }

    pub fn seen_changed(&self) -> Option<bool> {
        Some(
            !self
                .value_before
                .as_ref()?
                .eq_ignore_ascii_case(self.value_after.as_ref()?),
        )
    }
    pub fn laps_after(&self) -> usize {
        self.laps.len()
    }
    pub fn ready_to_judge(&self) -> bool {
        self.state == TestState::Measuring && self.laps_after() >= Self::LAPS_TO_JUDGE
    }

    pub fn judge(&mut self) {
        self.corners = self
            .after
            .iter()
            .filter_map(|(&turn, after)| {
                let before = self.before.get(&turn)?;
                let effect = ExperimentStats::compare_min(before, after, 3)?;
                Some(ComparedCorner {
                    turn,
                    before: ExperimentStats::median(before),
                    after: ExperimentStats::median(after),
                    passes_before: before.len(),
                    passes_after: after.len(),
                    noise: effect.noise,
                })
            })
            .collect();
        self.state = TestState::Done;
        if self.corners.len() < 3 {
            self.verdict = Verdict::TooFew;
            return;
        }
        self.lap_difference = self
            .corners
            .iter()
            .map(|c| f64::from(c.after - c.before))
            .sum::<f64>() as f32;
        let noise2 = self
            .corners
            .iter()
            .map(|c| f64::from(c.noise * c.noise))
            .sum::<f64>() as f32;
        let floor = 0.004
            * self
                .corners
                .iter()
                .map(|c| f64::from(c.before))
                .sum::<f64>() as f32;
        self.lap_noise = (noise2 + floor * floor).sqrt();
        self.verdict = if self.lap_difference.abs() < 2.0 * self.lap_noise {
            Verdict::Unclear
        } else if self.lap_difference < 0.0 {
            Verdict::Better
        } else {
            Verdict::Worse
        };
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        championship::DotNetRandom,
        setup::{Adjust, Axle, SetupParam, Symptom},
    };

    fn anti_roll_bar() -> SetupChange {
        SetupChange {
            param: SetupParam::AntiRollBar,
            axle: Axle::Front,
            direction: Adjust::Down,
            why: Symptom::ExitWheelspin,
            evidence: 1.0,
            severity: 2,
            current: None,
            verified: false,
            spots: Vec::new(),
        }
    }

    #[test]
    fn seeded_stints_match_the_csharp_medians_noise_and_verdicts() {
        let mut rng = DotNetRandom::new(7);
        let mut pass = |lap, turn, shift| {
            let time = (4 + turn) as f32 + shift + (rng.next_double() - 0.5) as f32 * 0.1;
            let run = CornerRun {
                turn_number: turn,
                lap,
                corner_time: time,
                ..Default::default()
            };
            run.valid.set(true);
            CleanPass::from_run(&run).unwrap()
        };
        let mut lines = Vec::new();
        for shift in [-0.15, 0.15, 0.0, -0.01] {
            let mut earlier = Vec::new();
            for lap in 0..3 {
                for turn in 1..=4 {
                    earlier.push(pass(lap, turn, 0.0));
                }
            }
            let mut trial = SetupTest::new(anti_roll_bar(), Some("P5"), 0, &earlier);
            for lap in 3..6 {
                for turn in 1..=4 {
                    trial.add_run(0, pass(lap, turn, 0.0));
                }
            }
            assert_eq!(trial.new_stint(1, Some("P4")), TestState::Measuring);
            assert_eq!(trial.seen_changed(), Some(true));
            for lap in 10..16 {
                for turn in 1..=4 {
                    trial.add_run(1, pass(lap, turn, shift));
                }
            }
            assert!(trial.ready_to_judge());
            trial.judge();
            lines.push(format!(
                "{:?} {:.6} {:.6}",
                trial.verdict, trial.lap_difference, trial.lap_noise
            ));
            for c in &trial.corners {
                lines.push(format!(
                    "{} {:.6} {:.6} {:.6}",
                    c.turn, c.before, c.after, c.noise
                ));
            }
        }
        assert_eq!(
            lines,
            include_str!("testdata/setup_test_golden.txt")
                .lines()
                .collect::<Vec<_>>()
        );
    }

    #[test]
    fn unchanged_settings_and_short_or_invalid_runs_remain_inconclusive() {
        let run = CornerRun {
            turn_number: 1,
            lap: 3,
            corner_time: 5.0,
            ..Default::default()
        };
        run.valid.set(false);
        assert!(CleanPass::from_run(&run).is_none());
        run.valid.set(true);
        let pass = CleanPass::from_run(&run).unwrap();
        let mut trial = SetupTest::new(anti_roll_bar(), Some(" P5 "), 0, &[pass]);
        assert_eq!(trial.new_stint(1, Some("p5 ")), TestState::NotInCar);
        trial.add_run(1, pass);
        assert_eq!(trial.passes_before, 2);
        assert_eq!(trial.new_stint(2, None), TestState::Measuring);
        assert_eq!(trial.seen_changed(), None);
        trial.add_run(1, pass);
        assert_eq!(trial.passes_after, 0);
        trial.add_run(2, pass);
        assert!(!trial.ready_to_judge());
        assert_eq!(trial.new_stint(3, None), TestState::Done);
        assert_eq!(trial.verdict, Verdict::TooFew);
        assert!(trial.lap_difference.is_nan());
    }
}
