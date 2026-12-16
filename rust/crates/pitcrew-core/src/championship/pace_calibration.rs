//! Port of `Championship/PaceCalibration.cs`.

/// How lap time follows the AI's skill in one session: each AI driver's median clean lap against the skill AMS2 was
/// given, as a straight line in percent of the session's median AI lap. Within one session the track, the car, the
/// weather and AMS2's own opponent slider are the same for everyone, so only the skills differ.
/// [`skill_for`](Self::skill_for) turns a lap time back into a skill: what a player's pace is worth as an AI (the
/// offline league's profile, tools/league-sim), or what the log says a race skill gives (tools/champ-sim --ai-laps).
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct PaceLine {
    /// The session's median AI lap (s): the zero of the line.
    pub reference: f64,
    /// Percent slower than the reference at skill 0.
    pub intercept: f64,
    /// Percent of lap time per 1.0 of skill (negative: more skill, faster).
    pub slope: f64,
    pub r2: f64,
    pub drivers: usize,
}

impl PaceLine {
    /// Below this many percent per 1.0 of skill the line says nothing about skill (0.05 % per 0.1).
    pub const MIN_SLOPE: f64 = 0.5;

    /// Percent slower than the reference for this skill.
    pub fn percent_at(&self, skill: f64) -> f64 {
        self.intercept + self.slope * skill
    }

    /// The skill whose lap time this is; `None` when the line is too flat to tell.
    pub fn skill_for(&self, lap_time: f64) -> Option<f64> {
        if self.slope.abs() < Self::MIN_SLOPE {
            None
        } else {
            Some(((lap_time / self.reference - 1.0) * 100.0 - self.intercept) / self.slope)
        }
    }
}

/// The line through the AI drivers of one session (each its skill and median clean lap); `None` below three drivers
/// or when they all have the same skill.
pub fn fit(drivers: &[(f64, f64)]) -> Option<PaceLine> {
    let d: Vec<(f64, f64)> = drivers.iter().copied().filter(|(skill, median_lap)| *median_lap > 0.0 && !skill.is_nan()).collect();
    if d.len() < 3 {
        return None;
    }
    let reference = median(&d.iter().map(|x| x.1).collect::<Vec<_>>());
    let xs: Vec<f64> = d.iter().map(|x| x.0).collect();
    let ys: Vec<f64> = d.iter().map(|x| (x.1 / reference - 1.0) * 100.0).collect();
    let n = d.len() as f64;
    let mx = xs.iter().sum::<f64>() / n;
    let my = ys.iter().sum::<f64>() / n;
    let sxx: f64 = xs.iter().map(|x| (x - mx) * (x - mx)).sum();
    let sxy: f64 = xs.iter().zip(&ys).map(|(x, y)| (x - mx) * (y - my)).sum();
    let syy: f64 = ys.iter().map(|y| (y - my) * (y - my)).sum();
    if sxx <= 0.0 {
        return None;
    }
    let slope = sxy / sxx;
    let r2 = if syy > 0.0 { sxy * sxy / (sxx * syy) } else { 0.0 };
    Some(PaceLine { reference, intercept: my - slope * mx, slope, r2, drivers: d.len() })
}

pub fn median(values: &[f64]) -> f64 {
    let mut v = values.to_vec();
    v.sort_by(f64::total_cmp);
    if v.is_empty() {
        f64::NAN
    } else if v.len() % 2 == 1 {
        v[v.len() / 2]
    } else {
        (v[v.len() / 2 - 1] + v[v.len() / 2]) / 2.0
    }
}

/// Lap-to-lap scatter that one slow lap does not blow up: the median distance from the median, scaled to a standard
/// deviation (1.4826).
pub fn robust_spread(values: &[f64]) -> f64 {
    if values.len() < 2 {
        return 0.0;
    }
    let m = median(values);
    1.4826 * median(&values.iter().map(|x| (x - m).abs()).collect::<Vec<_>>())
}

/// The share of his median a clean lap may be slower by, when the caller has no other idea.
pub const CLEAN_WITHIN: f64 = 0.02;

/// A driver's clean laps for pace: not marked (invalid, pit, incident) and within this share of his median. Each lap
/// its time and whether it is marked.
pub fn clean(laps: &[(f64, bool)], within: f64) -> Vec<f64> {
    let unmarked: Vec<f64> = laps.iter().filter(|(time, marked)| !marked && *time > 0.0).map(|(time, _)| *time).collect();
    if unmarked.is_empty() {
        return unmarked;
    }
    let m = median(&unmarked);
    unmarked.into_iter().filter(|t| *t <= m * (1.0 + within)).collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::championship::dotnet::DotNetRandom;

    fn near(a: f64, b: f64) -> bool {
        (a - b).abs() <= 1e-9 * b.abs().max(1.0)
    }

    /// The nine drivers of the C# reference run: a 100 s lap, 1 % per 0.1 of skill, 0.3 s of noise from `new Random(11)`.
    fn drivers(rng: &mut DotNetRandom) -> Vec<(f64, f64)> {
        (0..9)
            .map(|i| {
                let skill = 0.3 + i as f64 * 0.05;
                (skill, 100.0 * (1.0 - 0.1 * (skill - 0.5)) + (rng.next_double() - 0.5) * 0.3)
            })
            .collect()
    }

    // Expected: the C# PaceCalibration on the same drivers (.NET 10)
    #[test]
    fn the_line_through_a_session_is_the_csharp_one() {
        let d = drivers(&mut DotNetRandom::new(11));
        let line = fit(&d).unwrap();
        assert!(near(line.reference, 99.9017128874323), "{}", line.reference);
        assert!(near(line.intercept, 4.986947604624787), "{}", line.intercept);
        assert!(near(line.slope, -9.78655663092294), "{}", line.slope);
        assert!(near(line.r2, 0.9946630086321028), "{}", line.r2);
        assert_eq!(line.drivers, 9);
        assert!(near(line.skill_for(99.3).unwrap(), 0.5711153259428872));
        assert!(near(line.percent_at(0.4), 1.0723249522556113));

        let laps: Vec<f64> = d.iter().map(|x| x.1).collect();
        assert!(near(median(&laps), 99.9017128874323));
        assert!(near(median(&laps[..4]), 101.17527311065945));
        assert!(near(robust_spread(&laps), 1.609146267332637));
        let marked: Vec<(f64, bool)> = laps.iter().enumerate().map(|(i, v)| (*v, i == 2)).collect();
        assert_eq!(clean(&marked, CLEAN_WITHIN).len(), 7);
    }

    // tools/league-sim, "pace": the line through exact lap times gives the skill back
    #[test]
    fn exact_laps_give_the_skill_back() {
        let (base, slope_per_tenth) = (100.0, -1.0);
        let lap = |skill: f64| base * (1.0 + slope_per_tenth / 100.0 * (skill - 0.5) * 10.0);
        let exact: Vec<(f64, f64)> = (0..8).map(|i| 0.3 + i as f64 * 0.05).map(|k| (k, lap(k))).collect();
        let line = fit(&exact).unwrap();
        // In percent of the session's median lap, not of the 100 s base
        let expected = slope_per_tenth * base / line.reference;
        assert!((line.slope / 10.0 - expected).abs() < 1e-6 && line.r2 > 0.999999);
        assert!((line.skill_for(lap(0.47)).unwrap() - 0.47).abs() < 1e-6);
    }

    #[test]
    fn no_line_without_enough_to_go_on() {
        assert_eq!(fit(&[(0.3, 100.0), (0.5, 99.0)]), None);
        assert_eq!(fit(&[(0.5, 100.0), (0.5, 99.0), (0.5, 98.0)]), None, "all the same skill");
        // A driver without a lap or without a skill is no driver
        assert_eq!(fit(&[(0.3, 100.0), (0.5, 99.0), (0.7, 0.0), (f64::NAN, 98.0)]), None);
        let flat = fit(&[(0.3, 100.0), (0.5, 100.0), (0.7, 100.0)]).unwrap();
        assert_eq!((flat.slope, flat.r2, flat.skill_for(100.0)), (0.0, 0.0, None));
    }

    #[test]
    fn medians_spread_and_clean_laps() {
        assert!(median(&[]).is_nan());
        assert_eq!((median(&[3.0]), median(&[4.0, 1.0, 3.0]), median(&[4.0, 1.0, 3.0, 2.0])), (3.0, 3.0, 2.5));
        assert_eq!((robust_spread(&[]), robust_spread(&[5.0])), (0.0, 0.0));
        // One slow lap does not blow the scatter up
        assert!((robust_spread(&[100.0, 100.2, 99.8, 100.1, 130.0]) - 1.4826 * 0.1).abs() < 1e-9);
        let laps = [(100.0, false), (100.5, false), (103.0, false), (99.0, true), (0.0, false), (100.2, false)];
        assert_eq!(clean(&laps, CLEAN_WITHIN), [100.0, 100.5, 100.2]);
        assert_eq!(clean(&laps, 0.05), [100.0, 100.5, 103.0, 100.2]);
        assert!(clean(&[(100.0, true)], CLEAN_WITHIN).is_empty());
    }
}
