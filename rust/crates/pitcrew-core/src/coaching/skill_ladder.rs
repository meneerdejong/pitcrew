//! Port of `Coaching/SkillLadder.cs`.

use super::shared::{CornerPass, FindingKind};
use super::track_corner_map::TrackCornerMap;

/// The skill ladder from the driving research (Docs/research/driving-coaching.md, §3 and §10): a driver gets faster
/// rung by rung, and a rung is only worth coaching once the one below it holds. Late braking is the last thing to work
/// on, not the first ("lap time comes from the middle of the corner", Suellio Almeida); consistency is built at the
/// brake pedal first.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
#[repr(i32)]
pub enum SkillRung {
    /// Brake the same way every lap: the same marker, the same pressure.
    Consistency = 1,
    /// Minimum speed and rotation: how much speed the car carries through the middle of the corner.
    Rotation = 2,
    /// The line and the track: turn-in, using the width, getting back on the throttle.
    Line = 3,
    /// Trail braking: carrying the last of the brake into the corner and releasing it towards the apex.
    TrailBraking = 4,
    /// Moving the brake point: only once everything else holds.
    BrakePoint = 5,
}

/// The principle behind a rung or a fault, in PitCrew's own words. It used to carry the video moment it was learned
/// from and the dashboards linked to it; the coaches pass on what PitCrew learned, they do not point players to where
/// it was learned (owner, 14 Oct 2026). The research and its sources stay in Docs/research.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct SkillPrinciple {
    /// The explanation in the app's language (a UI string key).
    pub text_key: &'static str,
}

/// The headline of a session (research §10.3: "make the headline score about control"): how the same the brake points
/// were, how close the laps were together and how much minimum speed was left on the table, with the lap time
/// underneath.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct ControlScore {
    /// The median brake-point spread over the braked corners (m); NaN without enough passes.
    pub brake_point_spread: f32,
    /// The standard deviation of the clean laps (s); NaN with fewer than three.
    pub lap_spread: f32,
    /// How much slower than the best pass the passes were through the middle (km/h, mean over the corners); NaN
    /// without passes.
    pub min_speed_delta: f32,
    /// Corners that counted for the brake points.
    pub corners: i32,
}

/// One corner of a session for the website ([`SkillLadder::corner_table`]).
#[derive(Debug, Clone, PartialEq)]
pub struct CornerControl {
    pub turn: i32,
    pub name: Option<String>,
    pub passes: i32,
    /// How much the brake point moved (m); `None` without enough braked passes.
    pub brake_spread: Option<f32>,
    pub best_min_kph: f32,
    pub median_min_kph: f32,
    /// The typical (median) pass minus the best one (s).
    pub time_left: f32,
}

pub struct SkillLadder;

impl SkillLadder {
    /// Passes needed before the spread of a brake point says anything.
    pub const MIN_SPREAD_PASSES: usize = 4;

    /// Which rung a corner finding belongs to.
    pub fn rung_of(kind: FindingKind) -> SkillRung {
        use FindingKind::*;
        match kind {
            BrakePointVaries | BrakeTooSoft => SkillRung::Consistency,
            ApexSlow | ApexFast | BrakeTooHard | Gear | LiftTooMuch | LiftInFlat | ThrottleEarly => SkillRung::Rotation,
            GripLeftApex => SkillRung::Rotation,
            ReleaseTooEarly | GripUnusedEntry => SkillRung::TrailBraking,
            BrakeWhileTurning => SkillRung::Line, // straighten first: the line out of the corner before
            BrakeEarly | BrakeLate => SkillRung::BrakePoint,
            _ => SkillRung::Line,
        }
    }

    /// The spoken introduction of a rung (with the principle behind it): "cc_rung_consistency".
    pub fn key(rung: SkillRung) -> &'static str {
        match rung {
            SkillRung::Consistency => "cc_rung_consistency",
            SkillRung::Rotation => "cc_rung_rotation",
            SkillRung::Line => "cc_rung_line",
            SkillRung::TrailBraking => "cc_rung_trail",
            SkillRung::BrakePoint => "cc_rung_brake_point",
        }
    }

    /// The name of a rung on screen (a UI string key): "skill.rung.consistency".
    pub fn name_key(rung: SkillRung) -> &'static str {
        match rung {
            SkillRung::Consistency => "skill.rung.consistency",
            SkillRung::Rotation => "skill.rung.rotation",
            SkillRung::Line => "skill.rung.line",
            SkillRung::TrailBraking => "skill.rung.trail",
            SkillRung::BrakePoint => "skill.rung.brake_point",
        }
    }

    /// How much the brake point moves from lap to lap: the spread of the brake points of the last passes (at most
    /// eight), as a standard deviation in metres, robust against the one pass where something else happened (the
    /// median distance to the median, scaled to a standard deviation). `None` with fewer than
    /// [`Self::MIN_SPREAD_PASSES`] braked passes.
    pub fn brake_point_spread<R: CornerPass>(runs: &[R], map: &TrackCornerMap) -> Option<f32> {
        let braked: Vec<f32> = runs.iter().filter_map(|r| r.brake_point()).collect();
        let points = &braked[braked.len().saturating_sub(8)..];
        if points.len() < Self::MIN_SPREAD_PASSES {
            return None;
        }
        let reference = points[0];
        let mut offsets: Vec<f32> = points.iter().map(|&p| map.delta(reference, p)).filter(|d| d.abs() <= 120.0).collect();
        offsets.sort_by(by_value);
        if offsets.len() < Self::MIN_SPREAD_PASSES {
            return None;
        }
        let middle = median(&offsets);
        let mut deviations: Vec<f32> = offsets.iter().map(|d| (d - middle).abs()).collect();
        deviations.sort_by(by_value);
        Some(median(&deviations) * 1.4826)
    }

    /// From what spread a brake point is not yet "the same every lap" (metres). Suellio's standard is a fixed object,
    /// hit to the metre; at speed a metre is a few hundredths, so the bar rises a little with the speed at the brake
    /// point: 5 m below 140 km/h, about 7 m at 250 km/h.
    pub fn spread_threshold(entry_speed: f32) -> f32 {
        5.0f32.max(0.10 * entry_speed)
    }

    /// The principle behind a rung (Docs/research/driving-coaching.md §1, §4, §5).
    pub fn principle(rung: SkillRung) -> SkillPrinciple {
        SkillPrinciple {
            text_key: match rung {
                SkillRung::Consistency => "skill.why.consistency",
                SkillRung::Rotation => "skill.why.rotation",
                SkillRung::Line => "skill.why.line",
                SkillRung::TrailBraking => "skill.why.trail",
                SkillRung::BrakePoint => "skill.why.brake_point",
            },
        }
    }

    /// The standard deviation of the clean laps: those within 107% of the fastest (a lap with a spin says nothing
    /// about consistency). NaN with fewer than three.
    pub fn lap_spread(valid_lap_times: &[f32]) -> f32 {
        let all: Vec<f32> = valid_lap_times.iter().copied().filter(|&l| l > 10.0).collect();
        if all.len() < 3 {
            return f32::NAN;
        }
        let fastest = all.iter().copied().fold(f32::INFINITY, f32::min);
        let laps: Vec<f32> = all.into_iter().filter(|&l| l <= fastest * 1.07).collect();
        if laps.len() < 3 {
            return f32::NAN;
        }
        // The sums run in double precision, as .NET's Average and Sum over floats do
        let mean = (laps.iter().map(|&l| l as f64).sum::<f64>() / laps.len() as f64) as f32;
        let squares = laps.iter().map(|&l| ((l - mean) * (l - mean)) as f64).sum::<f64>() as f32;
        (squares / (laps.len() - 1) as f32).sqrt()
    }

    /// The turns of the valid passes in the order first seen, each with its passes in the order of their laps.
    fn by_turn<R: CornerPass>(runs: &[R]) -> Vec<(i32, Vec<&R>)> {
        let mut turns: Vec<(i32, Vec<&R>)> = Vec::new();
        for r in runs.iter().filter(|r| r.valid()) {
            match turns.iter_mut().find(|t| t.0 == r.turn_number()) {
                Some(t) => t.1.push(r),
                None => turns.push((r.turn_number(), vec![r])),
            }
        }
        for t in &mut turns {
            t.1.sort_by_key(|r| r.lap());
        }
        turns
    }

    /// The control score of a whole recorded session (the dashboard): the passes measured on the corner map, the
    /// fastest pass per corner as the reference for the minimum speed, the median pass against it.
    pub fn score<R: CornerPass>(runs: &[R], map: &TrackCornerMap, valid_lap_times: &[f32]) -> ControlScore {
        let mut spreads: Vec<f32> = Vec::new();
        let mut deltas: Vec<f32> = Vec::new();
        for (_, passes) in Self::by_turn(runs) {
            if let Some(s) = Self::brake_point_spread(&passes, map) {
                spreads.push(s);
            }
            let best = first_quickest(&passes);
            if passes.len() >= 3 && (best.braked() || best.lift_point().is_some() || best.throttle_on().is_some()) {
                let mut speeds: Vec<f32> = passes.iter().map(|r| r.min_speed_kph()).collect();
                speeds.sort_by(by_value);
                deltas.push((best.min_speed_kph() - speeds[speeds.len() / 2]).max(0.0));
            }
        }
        spreads.sort_by(by_value);
        ControlScore {
            brake_point_spread: if spreads.is_empty() { f32::NAN } else { spreads[spreads.len() / 2] },
            lap_spread: Self::lap_spread(valid_lap_times),
            min_speed_delta: if deltas.is_empty() {
                f32::NAN
            } else {
                (deltas.iter().map(|&d| d as f64).sum::<f64>() / deltas.len() as f64) as f32
            },
            corners: spreads.len() as i32,
        }
    }

    /// Per corner of a recorded session: how many clean passes, how much the brake point moved, the minimum speed of
    /// the best pass against the typical (median) one, and the time between the typical pass and the best. For the
    /// website, which cannot measure corners itself (the corner coach runs in the app).
    pub fn corner_table<R: CornerPass>(runs: &[R], map: &TrackCornerMap) -> Vec<CornerControl> {
        let mut turns = Self::by_turn(runs);
        turns.sort_by_key(|t| t.0);
        let mut table = Vec::new();
        for (turn, passes) in turns {
            let mut by_time = passes.clone();
            by_time.sort_by(|a, b| by_value(&a.tech_time(), &b.tech_time()));
            let best = by_time[0];
            let middle = by_time[by_time.len() / 2];
            let mut speeds: Vec<f32> = passes.iter().map(|r| r.min_speed_kph()).collect();
            speeds.sort_by(by_value);
            table.push(CornerControl {
                turn,
                name: map.turn_by_number(turn).and_then(|t| t.name.clone()),
                passes: passes.len() as i32,
                brake_spread: Self::brake_point_spread(&passes, map),
                best_min_kph: best.min_speed_kph(),
                median_min_kph: speeds[speeds.len() / 2],
                time_left: (middle.tech_time() - best.tech_time()).max(0.0),
            });
        }
        table
    }

    /// The rung a session's control score points at: where to start next time, and which principle to explain.
    pub fn weakest_rung(score: &ControlScore) -> SkillRung {
        if !score.brake_point_spread.is_nan() && score.brake_point_spread >= 5.0 {
            SkillRung::Consistency
        } else if score.min_speed_delta >= 2.0 {
            SkillRung::Rotation
        } else if !score.lap_spread.is_nan() && score.lap_spread > 1.0 {
            SkillRung::Consistency
        } else {
            SkillRung::Line
        }
    }
}

fn by_value(a: &f32, b: &f32) -> std::cmp::Ordering {
    a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal)
}

/// The pass with the least time, the first of them when two took as long.
fn first_quickest<'a, R: CornerPass>(passes: &[&'a R]) -> &'a R {
    let mut best = passes[0];
    for p in &passes[1..] {
        if p.tech_time() < best.tech_time() {
            best = p;
        }
    }
    best
}

fn median(sorted: &[f32]) -> f32 {
    if sorted.len() % 2 == 1 {
        sorted[sorted.len() / 2]
    } else {
        (sorted[sorted.len() / 2 - 1] + sorted[sorted.len() / 2]) / 2.0
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::coaching::shared::testing::Pass;
    use crate::coaching::track_corner_map::TrackTurn;

    fn map() -> TrackCornerMap {
        TrackCornerMap {
            track_length: 4000.0,
            turns: vec![
                TrackTurn { number: 1, name: Some("First".into()), ..Default::default() },
                TrackTurn { number: 2, ..Default::default() },
            ],
            ..Default::default()
        }
    }

    fn pass(turn: i32, lap: i32, brake_point: Option<f32>, min_kph: f32, tech_time: f32) -> Pass {
        Pass { turn_number: turn, lap, valid: true, brake_point, min_speed: min_kph / 3.6, tech_time, ..Default::default() }
    }

    #[test]
    fn a_finding_belongs_to_a_rung_and_a_rung_has_its_keys() {
        use FindingKind::*;
        assert_eq!(SkillLadder::rung_of(BrakePointVaries), SkillRung::Consistency);
        assert_eq!(SkillLadder::rung_of(BrakeTooSoft), SkillRung::Consistency);
        for kind in [ApexSlow, ApexFast, BrakeTooHard, Gear, LiftTooMuch, LiftInFlat, ThrottleEarly, GripLeftApex] {
            assert_eq!(SkillLadder::rung_of(kind), SkillRung::Rotation, "{kind:?}");
        }
        assert_eq!(SkillLadder::rung_of(ReleaseTooEarly), SkillRung::TrailBraking);
        assert_eq!(SkillLadder::rung_of(GripUnusedEntry), SkillRung::TrailBraking);
        assert_eq!(SkillLadder::rung_of(BrakeEarly), SkillRung::BrakePoint);
        assert_eq!(SkillLadder::rung_of(BrakeLate), SkillRung::BrakePoint);
        for kind in [BrakeWhileTurning, TurnInEarly, TurnInLate, ThrottleLate, ThrottleTimid, LineExitWide, ExitSlow, GripUnusedExit, LineTight] {
            assert_eq!(SkillLadder::rung_of(kind), SkillRung::Line, "{kind:?}");
        }
        assert_eq!(SkillLadder::key(SkillRung::Consistency), "cc_rung_consistency");
        assert_eq!(SkillLadder::key(SkillRung::TrailBraking), "cc_rung_trail");
        assert_eq!(SkillLadder::key(SkillRung::BrakePoint), "cc_rung_brake_point");
        assert_eq!(SkillLadder::name_key(SkillRung::Rotation), "skill.rung.rotation");
        assert_eq!(SkillLadder::name_key(SkillRung::BrakePoint), "skill.rung.brake_point");
        assert_eq!(SkillLadder::principle(SkillRung::Line).text_key, "skill.why.line");
        assert_eq!(SkillLadder::principle(SkillRung::TrailBraking).text_key, "skill.why.trail");
        assert_eq!((SkillRung::Consistency as i32, SkillRung::BrakePoint as i32), (1, 5));
    }

    #[test]
    fn the_spread_of_a_brake_point_is_robust_against_one_odd_pass() {
        let map = map();
        let runs = |points: &[f32]| -> Vec<Pass> {
            points.iter().enumerate().map(|(i, &p)| pass(1, i as i32, Some(p), 90.0, 10.0)).collect()
        };
        assert_eq!(SkillLadder::brake_point_spread(&runs(&[100.0, 102.0, 98.0]), &map), None, "three passes are too few");
        // Offsets from the first: 0, 2, -2, 4, 40 → the median is 2, the distances to it 0, 2, 2, 4, 38 → 2 × 1.4826
        let spread = SkillLadder::brake_point_spread(&runs(&[100.0, 102.0, 98.0, 104.0, 140.0]), &map).unwrap();
        assert!((spread - 2.0 * 1.4826).abs() < 1e-4, "{spread}");
        // A pass more than 120 m off is another story altogether; without it there are too few
        assert_eq!(SkillLadder::brake_point_spread(&runs(&[100.0, 102.0, 98.0, 300.0]), &map), None);
        // Only the last eight count, and a brake point just across the line is close to one just before it
        let many = runs(&[900.0, 800.0, 3998.0, 2.0, 3998.0, 2.0, 3998.0, 2.0, 3998.0, 2.0]);
        let spread = SkillLadder::brake_point_spread(&many, &map).unwrap();
        assert!((spread - 2.0 * 1.4826).abs() < 1e-4, "{spread}");
        // Passes without a brake point are left out
        let mut some = runs(&[100.0, 100.0, 100.0, 100.0]);
        some[1].brake_point = None;
        assert_eq!(SkillLadder::brake_point_spread(&some, &map), None);
        assert_eq!(SkillLadder::spread_threshold(30.0), 5.0);
        assert!((SkillLadder::spread_threshold(70.0) - 7.0).abs() < 1e-6);
    }

    #[test]
    fn the_spread_of_the_clean_laps() {
        assert!(SkillLadder::lap_spread(&[90.0, 91.0]).is_nan());
        assert!((SkillLadder::lap_spread(&[90.0, 91.0, 92.0]) - 1.0).abs() < 1e-5);
        // A lap with a spin (over 107% of the fastest) and a time that is no lap do not count
        assert!((SkillLadder::lap_spread(&[90.0, 91.0, 92.0, 120.0, 5.0]) - 1.0).abs() < 1e-5);
        assert!(SkillLadder::lap_spread(&[90.0, 91.0, 120.0]).is_nan());
    }

    #[test]
    fn the_control_score_and_the_corner_table_of_a_session() {
        let map = map();
        let mut runs = vec![
            // Turn 2 first seen, laps out of order: brake points 500, 506, 494, 512 → offsets 0, 6, -6, 12
            pass(2, 1, Some(506.0), 118.0, 8.4),
            pass(2, 0, Some(500.0), 120.0, 8.0),
            pass(2, 2, Some(494.0), 114.0, 8.2),
            pass(2, 3, Some(512.0), 116.0, 8.6),
            // Turn 1: three passes, the same brake point (too few for a spread)
            pass(1, 0, Some(100.0), 90.0, 12.5),
            pass(1, 1, Some(100.0), 96.0, 12.0),
            pass(1, 2, Some(100.0), 92.0, 12.2),
        ];
        // A pass that does not count
        runs.push(Pass { valid: false, ..pass(1, 3, Some(400.0), 150.0, 1.0) });
        let score = SkillLadder::score(&runs, &map, &[90.0, 91.0, 92.0]);
        // Turn 2: sorted offsets -6, 0, 6, 12 → median 3, distances 9, 3, 3, 9 → median 6 → 8.8956
        assert!((score.brake_point_spread - 6.0 * 1.4826).abs() < 1e-4, "{}", score.brake_point_spread);
        assert_eq!(score.corners, 1);
        assert!((score.lap_spread - 1.0).abs() < 1e-5);
        // Turn 2: best (8.0 s) 120 km/h against the median of 114, 116, 118, 120 (the upper middle: 118) → 2;
        // turn 1: best (12.0 s) 96 against 92 → 4; the mean is 3
        assert!((score.min_speed_delta - 3.0).abs() < 1e-3, "{}", score.min_speed_delta);
        assert_eq!(SkillLadder::weakest_rung(&score), SkillRung::Consistency);

        let table = SkillLadder::corner_table(&runs, &map);
        assert_eq!(table.len(), 2);
        assert_eq!((table[0].turn, table[0].name.as_deref(), table[0].passes, table[0].brake_spread), (1, Some("First"), 3, None));
        assert!((table[0].best_min_kph - 96.0).abs() < 1e-3 && (table[0].median_min_kph - 92.0).abs() < 1e-3);
        assert!((table[0].time_left - 0.2).abs() < 1e-5, "the median pass (12.2) against the best (12.0)");
        assert_eq!((table[1].turn, table[1].name.as_deref(), table[1].passes), (2, None, 4));
        assert!((table[1].brake_spread.unwrap() - 6.0 * 1.4826).abs() < 1e-4);
        assert!((table[1].time_left - 0.4).abs() < 1e-5, "the upper middle of 8.0, 8.2, 8.4, 8.6 against 8.0");

        // Nothing driven: nothing known, and the line is where to start
        let empty = SkillLadder::score(&Vec::<Pass>::new(), &map, &[]);
        assert!(empty.brake_point_spread.is_nan() && empty.lap_spread.is_nan() && empty.min_speed_delta.is_nan() && empty.corners == 0);
        assert_eq!(SkillLadder::weakest_rung(&empty), SkillRung::Line);
        let rung = |brake, laps, speed| {
            SkillLadder::weakest_rung(&ControlScore { brake_point_spread: brake, lap_spread: laps, min_speed_delta: speed, corners: 3 })
        };
        assert_eq!(rung(4.9, 0.5, 2.0), SkillRung::Rotation);
        assert_eq!(rung(f32::NAN, 1.5, 1.0), SkillRung::Consistency);
        assert_eq!(rung(2.0, 1.0, 1.9), SkillRung::Line);
    }
}
